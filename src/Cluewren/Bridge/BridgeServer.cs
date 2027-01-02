using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Cluewren.Bridge;

public sealed class BridgeServer : IAsyncDisposable
{
    public const int Protocol = 2;
    public const string NotAuthenticated = "not authenticated";

    public static string Version { get; } = typeof(BridgeServer).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    const int MaxHelloBytes = 64 * 1024;
    const int MaxHandshakes = 8;
    const int MaxRefusals = 8;
    const int MaxRefusedChars = 260;

    // Unity closes with this code when it reloads scripts on entering play mode, and comes back with the same session.

    readonly byte[] _secret;
    readonly TimeSpan _resumeWindow;
    readonly string? _requiredHost;
    readonly WebApplication _app;
    readonly Dictionary<string, BridgeLink> _sessions = new();
    readonly Channel<BridgeLink> _connected = Channel.CreateUnbounded<BridgeLink>();
    readonly CancellationTokenSource _stopping = new();
    readonly List<string> _refused = [];
    int _handshakes;

    BridgeServer(byte[] secret, ProjectScope scope, TimeSpan resumeWindow, WebApplication app, string? requiredHost)
    {
        _secret = secret;
        _scope = scope;
        _resumeWindow = resumeWindow;
        _requiredHost = requiredHost;
        _app = app;
    }

    public string Url { get; private set; } = "";

    volatile ProjectScope _scope;

    public ProjectScope Scope => _scope;

    // Once an editor is invited the run is that editor's project and no other: an editor of another project inside the
    // folder the agent works in is refused like any other. The server owns the new scope from here on.
    public void Expect(ProjectScope chosen) => Interlocked.Exchange(ref _scope, chosen).Dispose();

    public IReadOnlyList<string> Refused
    {
        get
        {
            lock (_refused)
                return [.. _refused];
        }
    }

    public event Action<string>? Refusing;

    // The server owns the scope from this call on, also when it fails to start: the caller gets nothing to dispose.
    public static async Task<BridgeServer> StartAsync(byte[] secret, ProjectScope scope, TimeSpan? resumeWindow = null,
        string? requiredHost = null)
    {
        WebApplication? app = null;
        try
        {
            // The other builders read appsettings.json in the agent's working folder and the environment: either could
            // add an address, change the protocol or refuse 127.0.0.1 as a host.
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.Services.AddRoutingCore();
            builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            app = builder.Build();
            var server = new BridgeServer(secret, scope, resumeWindow ?? TimeSpan.FromSeconds(90), app, requiredHost);
            app.UseWebSockets();
            app.Map("/v1/bridge", server.HandleAsync);
            await app.StartAsync().ConfigureAwait(false);
            var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            server.Url = $"ws://127.0.0.1:{new Uri(address).Port}/v1/bridge";
            return server;
        }
        catch
        {
            try
            {
                if (app is not null)
                    await app.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                scope.Dispose();
            }
            throw;
        }
    }

    public ValueTask<BridgeLink> NextLinkAsync(CancellationToken ct = default) => _connected.Reader.ReadAsync(ct);

    async Task HandleAsync(HttpContext context)
    {
        // A page in any browser on this machine is loopback too, but browsers always send Origin on a WebSocket.
        var remote = context.Connection.RemoteIpAddress;
        if (context.Request.Headers.ContainsKey(HeaderNames.Origin) || remote is null || !IPAddress.IsLoopback(remote))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (Interlocked.Increment(ref _handshakes) > MaxHandshakes)
        {
            Interlocked.Decrement(ref _handshakes);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        WebSocket accepted;
        try
        {
            accepted = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Decrement(ref _handshakes);
            throw;
        }
        using var socket = accepted;
        (BridgeLink Link, JsonDocument Hello)? attached;
        try
        {
            attached = await AuthenticateAsync(socket).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _handshakes);
        }
        if (attached is not { } welcomed)
            return;
        var (link, hello) = welcomed;
        using (hello)
        {
            WebSocketCloseStatus? status;
            try
            {
                status = await link.PumpAsync(socket, _stopping.Token).ConfigureAwait(false);
            }
            catch
            {
                // A frame decoder or event listener failed. No pump remains to settle pending requests.
                lock (_sessions) End(link, "the bridge could not process a message");
                throw;
            }
            int generation;
            lock (_sessions)
            {
                if (link.Closed != null) return;
                // A domain reload can tear the socket down before the 1012 close frame gets out.
                if (status == WebSocketCloseStatus.NormalClosure)
                {
                    End(link, $"the plugin disconnected ({socket.CloseStatusDescription})");
                    return;
                }
                generation = link.Generation;
                link.Suspended = true;
            }
            _ = ExpireAsync(link, generation);
        }
    }

    async Task ExpireAsync(BridgeLink link, int generation)
    {
        try
        {
            await Task.Delay(_resumeWindow, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        lock (_sessions)
            if (link.Generation == generation && link.Suspended)
                End(link, "the connection was lost and didn't come back: the game or the editor may have crashed or been closed");
    }

    // Called under the session lock, never during socket I/O.
    void End(BridgeLink link, string why)
    {
        if (!_sessions.Remove(link.Session)) return;
        link.Close(why);
        link.Project?.Dispose();
    }

    async Task<(BridgeLink Link, JsonDocument Hello)?> AuthenticateAsync(WebSocket socket)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        JsonDocument? hello = null;
        VerifiedFolder? opened = null;
        var kept = false;
        try
        {
            var (first, tooLarge) = await ReceiveHelloAsync(socket, deadline.Token).ConfigureAwait(false);
            if (tooLarge)
            {
                await RefuseAsync(socket, "hello", "hello too large", deadline.Token, "an editor whose hello was too large")
                    .ConfigureAwait(false);
                return null;
            }
            hello = first;
            if (hello is null)
                return null;
            var root = hello.RootElement;
            if (!IsHello(root) || !TryNonce(root, "nonce", out var pluginNonce))
            {
                await RefuseAsync(socket, "hello", "expected a hello", deadline.Token, "a peer that sent no hello")
                    .ConfigureAwait(false);
                hello.Dispose();
                return null;
            }
            if (!SpeaksProtocol(root))
            {
                await RefuseAsync(socket, "protocol", $"this cluewren speaks protocol {Protocol}", deadline.Token,
                    $"an editor whose Cluewren plugin doesn't speak protocol {Protocol}: install the plugin of this release")
                    .ConfigureAwait(false);
                hello.Dispose();
                return null;
            }
            // Until its mac is checked the peer may be another user's process, which reaches this port but can't read
            // the invite: nothing it sent touches the file system or a message before that.
            if (!TryText(root, "project_dir", out var project) || !TryBytes(root, "mac", out var mac)
                || !Handshake.VerifyHello(_secret, pluginNonce, project, mac))
            {
                await RefuseAsync(socket, "not_authenticated", NotAuthenticated, deadline.Token, "an editor that did not authenticate")
                    .ConfigureAwait(false);
                hello.Dispose();
                return null;
            }
            if (!ProjectScope.IsLocalPath(project))
            {
                await RefuseAsync(socket, "project", @"the project folder isn't a full local path (like C:\Games\Foo)", deadline.Token,
                    $"{Shown(project)}: not a full local path").ConfigureAwait(false);
                hello.Dispose();
                return null;
            }
            if ((opened = Scope.Admit(project)) is not { } verified)
            {
                await RefuseAsync(socket, "project", $"this agent's run is for another project: {Scope.Described}", deadline.Token,
                    $"{Shown(project)}: another project").ConfigureAwait(false);
                hello.Dispose();
                return null;
            }

            if (_requiredHost is not null && (!TryText(root, "host", out var host) || host != _requiredHost))
            {
                var reason = $"this run needs {EditorAdvert.Target(_requiredHost)}";
                await RefuseAsync(socket, "host", reason, deadline.Token, reason).ConfigureAwait(false);
                hello.Dispose();
                return null;
            }

            BridgeLink? resumable = null;
            int generation = 0;
            if (root.TryGetProperty("resume", out var resume) && resume.GetString() is { } id)
            {
                lock (_sessions)
                {
                    if (_sessions.TryGetValue(id, out var found) && found.Suspended)
                    {
                        resumable = found;
                        generation = found.Generation;
                    }
                }
            }
            if (resumable is not null
                && (EngineOf(root) != resumable.Engine || resumable.Project is not { } held || !held.Is(verified)))
            {
                await RefuseAsync(socket, "resume", "the session it resumes is of another project or engine", deadline.Token,
                    $"{Shown(project)}: resumed a session of another project or engine").ConfigureAwait(false);
                hello.Dispose();
                return null;
            }
            var session = resumable?.Session ?? $"local-{Guid.NewGuid():N}";
            var brainNonce = Handshake.NewNonce();
            var proof = Handshake.Prove(_secret, Handshake.BrainRole, pluginNonce, brainNonce);
            await SendWelcomeAsync(socket, session, brainNonce, proof, deadline.Token).ConfigureAwait(false);

            using var answer = await BridgeLink.ReceiveAsync(socket, deadline.Token).ConfigureAwait(false);
            if (answer is null || !IsProof(answer.RootElement, pluginNonce, brainNonce))
            {
                await RefuseAsync(socket, "proof", "bad proof", deadline.Token, $"{Shown(project)}: failed the proof")
                    .ConfigureAwait(false);
                hello.Dispose();
                return null;
            }

            if (resumable is not null)
            {
                var plugin = new BridgeLink.PluginInfo(root);
                long last = root.TryGetProperty("received", out var received) && received.ValueKind == JsonValueKind.Number
                    && received.TryGetInt64(out var seen) ? seen : -1;
                const string gone = "the game resumed with an invalid position or missed requests no longer kept";
                bool gap = false;
                // While waiting for proof this generation could expire, resume, or even suspend again.
                lock (_sessions)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (resumable.Closed == null && resumable.Suspended && resumable.Generation == generation)
                    {
                        if (resumable.Resume(plugin, last))
                            return (resumable, hello);
                        End(resumable, gone);
                        gap = true;
                    }
                }
                if (gap)
                    Note($"{Shown(project)}: {gone}");
                // The plugin has already been welcomed. A stale connection never ends the current owner.
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "resume refused", deadline.Token)
                    .ConfigureAwait(false);
                hello.Dispose();
                return null;
            }
            var link = new BridgeLink(session, root) { Project = verified };
            lock (_sessions)
            {
                deadline.Token.ThrowIfCancellationRequested();
                _sessions.Add(session, link);
                kept = true;
                if (!_connected.Writer.TryWrite(link))
                {
                    End(link, "the editor's hand-over to the run didn't finish");
                    hello.Dispose();
                    return null;
                }
            }
            return (link, hello);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or JsonException
                                      or InvalidOperationException)
        {
            hello?.Dispose();
            return null;
        }
        finally
        {
            if (!kept)
                opened?.Dispose();
        }
    }

    static bool IsHello(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("type", out var type) && type.ValueEquals("hello");

    static bool SpeaksProtocol(JsonElement hello) =>
        hello.TryGetProperty("protocol", out var protocol) && protocol.TryGetInt32(out var version) && version == Protocol;

    bool IsProof(JsonElement root, byte[] pluginNonce, byte[] brainNonce) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("type", out var type) && type.ValueEquals("proof")
        && TryBytes(root, "proof", out var proof)
        && Handshake.Verify(_secret, Handshake.PluginRole, pluginNonce, brainNonce, proof);

    static string EngineOf(JsonElement hello) =>
        hello.TryGetProperty("engine", out var engine) && engine.ValueKind == JsonValueKind.String
        && engine.GetString() is { Length: > 0 } name ? name.ToLowerInvariant() : "unity";

    static string Shown(string folder) => folder.Length > MaxRefusedChars ? folder[..MaxRefusedChars] : folder;

    static bool TryText(JsonElement root, string name, out string text)
    {
        text = "";
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return false;
        text = value.GetString()!;
        return true;
    }

    static bool TryNonce(JsonElement root, string name, out byte[] nonce) =>
        TryBytes(root, name, out nonce) && nonce.Length == Handshake.NonceBytes;

    static bool TryBytes(JsonElement root, string name, out byte[] bytes)
    {
        bytes = [];
        return root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.TryGetBytesFromBase64(out bytes!);
    }

    static async Task SendWelcomeAsync(WebSocket socket, string session, byte[] nonce, byte[] proof, CancellationToken ct)
    {
        var frame = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["type"] = "welcome",
            ["role"] = "service",
            ["session"] = session,
            ["brain_version"] = Version,
            ["nonce"] = Convert.ToBase64String(nonce),
            ["proof"] = Convert.ToBase64String(proof),
        });
        await socket.SendAsync(frame, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    static async Task<(JsonDocument? Hello, bool TooLarge)> ReceiveHelloAsync(WebSocket socket, CancellationToken ct)
    {
        // One byte past the limit, so that a hello of exactly the limit whose last fragment is empty still fits.
        var buffer = new byte[MaxHelloBytes + 1];
        var used = 0;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(used), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return (null, false);
            used += result.Count;
            if (used > MaxHelloBytes)
                return (null, true);
            if (result.EndOfMessage)
                return (JsonDocument.Parse(buffer.AsMemory(0, used)), false);
        }
    }

    // The plugin shows a text of its own for the code: before the proof it has no reason to show what this side wrote.
    async Task RefuseAsync(WebSocket socket, string code, string message, CancellationToken ct, string noted)
    {
        Note(noted);
        var frame = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["type"] = "error",
            ["code"] = code,
            ["message"] = message,
        });
        await socket.SendAsync(frame, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        // The code is the close's reason too: Godot's socket drops a text frame that arrives in the same poll as the close.
        await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, code, ct).ConfigureAwait(false);
    }

    void Note(string refusal)
    {
        lock (_refused)
        {
            if (_refused.Count >= MaxRefusals || _refused.Contains(refusal))
                return;
            _refused.Add(refusal);
        }
        Refusing?.Invoke(refusal);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
            lock (_sessions)
                foreach (var link in _sessions.Values.ToArray())
                    End(link, "the agent service stopped");
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _scope.Dispose();
            _stopping.Dispose();
        }
    }
}
