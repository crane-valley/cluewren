using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Cluewren.Bridge;
using Cluewren.Kit;

namespace Cluewren.Tests;

public sealed class FakePlugin : IAsyncDisposable
{
    public ClientWebSocket Socket { get; } = new();

    public string Session { get; private set; } = "";

    public static Dictionary<string, object?> Hello(byte[] secret, byte[] nonce, string project, string? resume = null,
        string? engine = null, long? received = 0, string host = "editor") => new()
    {
        ["type"] = "hello",
        ["protocol"] = BridgeServer.Protocol,
        ["nonce"] = Convert.ToBase64String(nonce),
        ["engine"] = engine,
        ["host"] = host,
        ["project_dir"] = project,
        ["mac"] = Convert.ToBase64String(Handshake.ProveHello(secret, nonce, project)),
        ["resume"] = resume,
        ["received"] = resume is null ? null : received,
    };

    public static async Task<FakePlugin> ConnectAsync(string url, byte[] secret, string project, string? resume = null,
        string? engine = null, long? received = 0, string host = "editor")
    {
        var (plugin, proof) = await BeginAsync(url, secret, project, resume, engine, received, host);
        await plugin.ConfirmAsync(proof);
        return plugin;
    }

    public static async Task<(FakePlugin Plugin, byte[] Proof)> BeginAsync(string url, byte[] secret, string project,
        string? resume = null, string? engine = null, long? received = 0, string host = "editor",
        Action<Dictionary<string, object?>>? configure = null)
    {
        var plugin = new FakePlugin();
        await plugin.Socket.ConnectAsync(new Uri(url), default);
        var nonce = Handshake.NewNonce();
        var hello = Hello(secret, nonce, project, resume, engine, received, host);
        configure?.Invoke(hello);
        await plugin.SendAsync(hello);
        using var welcome = await plugin.ReceiveAsync();
        var root = welcome.RootElement;
        Assert.True("welcome" == root.GetProperty("type").GetString(), root.GetRawText());
        var brainNonce = root.GetProperty("nonce").GetBytesFromBase64();
        Assert.True(Handshake.Verify(secret, Handshake.BrainRole, nonce, brainNonce,
            root.GetProperty("proof").GetBytesFromBase64()));
        plugin.Session = root.GetProperty("session").GetString()!;
        var proof = Handshake.Prove(secret, Handshake.PluginRole, nonce, brainNonce);
        return (plugin, proof);
    }

    public Task ConfirmAsync(byte[] proof) => SendAsync(new { type = "proof", proof = Convert.ToBase64String(proof) });

    public sealed record Refusal(string Code, string Message, WebSocketCloseStatus? Close);

    public static async Task<Refusal> RefusedAsync(string url, object hello)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(url), default);
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(hello), WebSocketMessageType.Text, true, default);
        return await RefusalAsync(socket);
    }

    public static async Task<Refusal> RefusalAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[64 * 1024];
        var result = await socket.ReceiveAsync(buffer, timeout.Token);
        using var reply = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count));
        var root = reply.RootElement;
        Assert.True("error" == root.GetProperty("type").GetString(), root.GetRawText());
        var (code, message) = (root.GetProperty("code").GetString()!, root.GetProperty("message").GetString()!);
        var closed = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, closed.MessageType);
        Assert.Equal((WebSocketCloseStatus.PolicyViolation, code), (closed.CloseStatus, closed.CloseStatusDescription));
        return new Refusal(code, message, closed.CloseStatus);
    }

    public Task SendAsync(object frame) =>
        Socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text, true, default);

    public async Task<JsonDocument> ReceiveAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[64 * 1024];
        var result = await Socket.ReceiveAsync(buffer, timeout.Token);
        return JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count));
    }

    public async Task AnswerNextAsync(object result)
    {
        using var request = await ReceiveAsync();
        await SendAsync(new Dictionary<string, object?>
        {
            ["type"] = "response",
            ["id"] = request.RootElement.GetProperty("id").GetInt64(),
            ["ok"] = true,
            ["result"] = result,
            ["t"] = 1.5,
        });
    }

    public ValueTask DisposeAsync()
    {
        Socket.Dispose();
        return default;
    }
}

public sealed class BridgeServerTests : IDisposable
{
    static readonly byte[] Secret = Handshake.NewSecret();

    readonly string _project = Directory.CreateTempSubdirectory("cluewren-project").FullName;

    Task<BridgeServer> StartAsync(TimeSpan? resumeWindow = null) =>
        BridgeServer.StartAsync(Secret, ProjectScope.Related(_project), resumeWindow);

    public void Dispose() => Directory.Delete(_project, true);

    [Test]
    public async Task Refuses_browser_origin()
    {
        await using var server = await StartAsync();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", "https://example.invalid");
        var refused = await Assert.ThrowsExactlyAsync<WebSocketException>(() => socket.ConnectAsync(new Uri(server.Url), default));
        Assert.Contains("403", refused.Message);
    }

    [Test]
    public async Task Binds_loopback_only()
    {
        await using var server = await StartAsync();
        Assert.True(IPAddress.IsLoopback(IPAddress.Parse(new Uri(server.Url).Host)));
    }

    [Test, NotInParallel]
    [Arguments(true, "Kestrel:Endpoints:Other:Url=http://127.0.0.1:{taken}")]
    [Arguments(false, "Kestrel:Endpoints:Other:Url=http://127.0.0.1:{taken}")]
    [Arguments(true, "Kestrel:EndpointDefaults:Protocols=Http2")]
    [Arguments(false, "Kestrel:EndpointDefaults:Protocols=Http2")]
    [Arguments(true, "AllowedHosts=example.com")]
    [Arguments(false, "AllowedHosts=example.com")]
    [Arguments(false, "ASPNETCORE_URLS=http://127.0.0.1:{taken} ASPNETCORE_PREFERHOSTINGURLS=true")]
    public async Task Settings_of_the_working_folder_and_the_environment_do_not_reach_the_bridge(bool file, string given)
    {
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var settings = given.Replace("{taken}", ((IPEndPoint)taken.LocalEndpoint).Port.ToString()).Split(' ')
            .Select(setting => setting.Split('=')).ToDictionary(pair => pair[0], pair => pair[1]);
        var before = Environment.CurrentDirectory;
        var held = settings.Keys.Select(name => name.Replace(":", "__"))
            .ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            if (file)
                await File.WriteAllTextAsync(Path.Combine(_project, "appsettings.json"), JsonSerializer.Serialize(settings));
            else
                foreach (var (name, value) in settings)
                    Environment.SetEnvironmentVariable(name.Replace(":", "__"), value);
            Environment.CurrentDirectory = _project;
            await using var server = await StartAsync();
            await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Assert.Null((await server.NextLinkAsync(wait.Token)).Closed);
        }
        finally
        {
            Environment.CurrentDirectory = before;
            foreach (var (name, value) in held)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Test]
    public async Task Plugin_with_wrong_secret_gets_no_link()
    {
        await using var server = await StartAsync();
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(server.Url), default);
        var nonce = Handshake.NewNonce();
        await Send(socket, FakePlugin.Hello(Secret, nonce, _project));
        using var welcome = await Receive(socket);
        var brainNonce = welcome.RootElement.GetProperty("nonce").GetBytesFromBase64();
        var wrong = Handshake.Prove(Handshake.NewSecret(), Handshake.PluginRole, nonce, brainNonce);
        await Send(socket, new { type = "proof", proof = Convert.ToBase64String(wrong) });
        Assert.Equal("proof", (await FakePlugin.RefusalAsync(socket)).Code);
        using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await server.NextLinkAsync(wait.Token));
    }

    [Test]
    public async Task Reflected_brain_proof_is_refused()
    {
        await using var server = await StartAsync();
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(server.Url), default);
        await Send(socket, FakePlugin.Hello(Secret, Handshake.NewNonce(), _project));
        using var welcome = await Receive(socket);
        await Send(socket, new { type = "proof", proof = welcome.RootElement.GetProperty("proof").GetString() });
        Assert.Equal("proof", (await FakePlugin.RefusalAsync(socket)).Code);
    }

    Dictionary<string, object?> Hello(Action<Dictionary<string, object?>> change)
    {
        var hello = FakePlugin.Hello(Secret, Handshake.NewNonce(), _project);
        change(hello);
        return hello;
    }

    static async Task AssertRefusedAsync(BridgeServer server, string code, object hello)
    {
        var refusal = await FakePlugin.RefusedAsync(server.Url, hello);
        Assert.True(code == refusal.Code, $"{JsonSerializer.Serialize(hello)}: {refusal.Code} ({refusal.Message})");
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, refusal.Close);
        using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await server.NextLinkAsync(wait.Token));
    }

    [Test]
    public async Task A_first_frame_that_is_no_hello_with_a_nonce_is_refused_as_hello()
    {
        await using var server = await StartAsync();
        await AssertRefusedAsync(server, "hello", new { type = "hello", protocol = BridgeServer.Protocol });
        await AssertRefusedAsync(server, "hello", Hello(hello => hello["type"] = "proof"));
        await AssertRefusedAsync(server, "hello", Hello(hello => hello.Remove("type")));
        await AssertRefusedAsync(server, "hello", Hello(hello => hello["nonce"] = Convert.ToBase64String(new byte[16])));
        await AssertRefusedAsync(server, "hello", Hello(hello => hello["nonce"] = "not base64"));
        await AssertRefusedAsync(server, "hello", new[] { "hello" });
    }

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    [Arguments(null)]
    public async Task A_hello_of_another_protocol_is_refused_as_protocol_whatever_else_it_carries(int? protocol)
    {
        void Change(Dictionary<string, object?> hello)
        {
            if (protocol is null)
                hello.Remove("protocol");
            else
                hello["protocol"] = protocol;
        }
        await using var server = await StartAsync();
        await AssertRefusedAsync(server, "protocol", Hello(Change));
        await AssertRefusedAsync(server, "protocol", Hello(hello =>
        {
            Change(hello);
            hello.Remove("mac");
        }));
    }

    [Test]
    public async Task A_hello_without_a_valid_mac_over_its_project_is_refused_as_not_authenticated()
    {
        await using var server = await StartAsync();
        await AssertRefusedAsync(server, "not_authenticated", Hello(hello => hello.Remove("mac")));
        await AssertRefusedAsync(server, "not_authenticated", Hello(hello => hello.Remove("project_dir")));
        await AssertRefusedAsync(server, "not_authenticated", Hello(hello => hello["mac"] = "not base64"));
        await AssertRefusedAsync(server, "not_authenticated",
            FakePlugin.Hello(Handshake.NewSecret(), Handshake.NewNonce(), _project));
        await AssertRefusedAsync(server, "not_authenticated", Hello(hello => hello["project_dir"] = _project + "2"));
    }

    [Test]
    public async Task An_authenticated_hello_for_a_path_the_scope_does_not_admit_is_refused_as_project()
    {
        var other = Directory.CreateTempSubdirectory("cluewren-other").FullName;
        try
        {
            await using var server = await StartAsync();
            await AssertRefusedAsync(server, "project", FakePlugin.Hello(Secret, Handshake.NewNonce(), other));
            await AssertRefusedAsync(server, "project", FakePlugin.Hello(Secret, Handshake.NewNonce(), "Foo"));
            await AssertRefusedAsync(server, "project",
                FakePlugin.Hello(Secret, Handshake.NewNonce(), Path.Combine(_project, "missing")));
        }
        finally
        {
            Directory.Delete(other, true);
        }
    }

    [Test]
    public async Task A_selected_host_is_required_again_after_reload()
    {
        await using var server = await BridgeServer.StartAsync(Secret, ProjectScope.Related(_project), requiredHost: "editor");
        var first = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        await server.NextLinkAsync();
        await first.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "reload", default);
        await ProjectBindingTests.DrainAsync(first.Socket);
        await first.DisposeAsync();

        var refusal = await FakePlugin.RefusedAsync(server.Url,
            FakePlugin.Hello(Secret, Handshake.NewNonce(), _project, first.Session, host: "game"));
        Assert.Equal("host", refusal.Code);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, refusal.Close);
        await using var second = await FakePlugin.ConnectAsync(server.Url, Secret, _project, first.Session);
        Assert.Equal(first.Session, second.Session);
    }

    [Test]
    public async Task A_resume_of_a_session_of_another_engine_is_refused_as_resume()
    {
        await using var server = await StartAsync();
        var first = await FakePlugin.ConnectAsync(server.Url, Secret, _project, engine: "godot");
        await server.NextLinkAsync();
        await first.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "reload", default);
        await ProjectBindingTests.DrainAsync(first.Socket);
        await first.DisposeAsync();

        var refusal = await FakePlugin.RefusedAsync(server.Url,
            FakePlugin.Hello(Secret, Handshake.NewNonce(), _project, first.Session, "unity"));
        Assert.Equal("resume", refusal.Code);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, refusal.Close);
        await using var second = await FakePlugin.ConnectAsync(server.Url, Secret, _project, first.Session, "godot");
        Assert.Equal(first.Session, second.Session);
    }

    [Test]
    public async Task The_welcome_carries_the_brains_version_and_no_features()
    {
        await using var server = await StartAsync();
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(server.Url), default);
        await Send(socket, FakePlugin.Hello(Secret, Handshake.NewNonce(), _project));
        using var welcome = await Receive(socket);
        var root = welcome.RootElement;
        Assert.Equal("welcome", root.GetProperty("type").GetString());
        Assert.NotEqual("", BridgeServer.Version);
        Assert.Equal(BridgeServer.Version, root.GetProperty("brain_version").GetString());
        Assert.False(root.TryGetProperty("features", out _));
    }

    [Test]
    public async Task Once_an_editor_is_expected_only_its_project_is_admitted_of_those_the_first_scope_took()
    {
        var games = Directory.CreateTempSubdirectory("cluewren-games").FullName;
        try
        {
            var foo = Directory.CreateDirectory(Path.Combine(games, "Foo")).FullName;
            var bar = Directory.CreateDirectory(Path.Combine(games, "Bar")).FullName;
            var related = ProjectScope.Related(games);
            await using var server = await BridgeServer.StartAsync(Secret, related);
            await using (await FakePlugin.ConnectAsync(server.Url, Secret, bar))
                await server.NextLinkAsync();

            server.Expect(ProjectScope.ExactlyThe(related.Admit(foo)!));
            Assert.True(server.Scope.Exact);
            Assert.Equal(foo, server.Scope.Folder);
            foreach (var other in new[] { bar, games })
            {
                var refusal = await FakePlugin.RefusedAsync(server.Url, FakePlugin.Hello(Secret, Handshake.NewNonce(), other));
                Assert.Equal("project", refusal.Code);
                Assert.Contains($"{foo} exactly", refusal.Message);
            }
            await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, foo);
            Assert.True((await server.NextLinkAsync()).Project!.Holds(foo));
            Assert.Equal([$"{bar}: another project", $"{games}: another project"], server.Refused);
        }
        finally
        {
            Directory.Delete(games, true);
        }
    }

    [Test]
    public async Task Request_gets_its_answer()
    {
        await using var server = await StartAsync();
        await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var asked = link.RequestAsync("pose");
        await plugin.AnswerNextAsync(new { yaw = 90 });
        using var answer = await asked;
        Assert.Equal(90, answer.Result.GetProperty("yaw").GetInt32());
        Assert.Equal(1.5, answer.GameTime);
    }

    [Test]
    public async Task An_answer_survives_the_frames_after_it()
    {
        await using var server = await StartAsync();
        await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var first = link.RequestAsync("pose");
        await plugin.AnswerNextAsync(new { yaw = 1111 });
        using var answer = await first;
        var second = link.RequestAsync("pose");
        await plugin.AnswerNextAsync(new { yaw = 2222 });
        using var later = await second;
        Assert.Equal(1111, answer.Result.GetProperty("yaw").GetInt32());
        Assert.Equal(2222, later.Result.GetProperty("yaw").GetInt32());
    }

    [Test]
    public async Task Error_answer_raises_game_exception()
    {
        await using var server = await StartAsync();
        await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var asked = link.RequestAsync("pose");
        using var request = await plugin.ReceiveAsync();
        await plugin.SendAsync(new Dictionary<string, object?>
        {
            ["type"] = "response",
            ["id"] = request.RootElement.GetProperty("id").GetInt64(),
            ["ok"] = false,
            ["status"] = 409,
            ["error"] = "no player",
        });
        var failed = await Assert.ThrowsExactlyAsync<GameException>(() => asked);
        Assert.Equal(409, failed.Status);
    }

    [Test]
    public async Task Disconnect_fails_waiting_requests()
    {
        await using var server = await StartAsync();
        await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var asked = link.RequestAsync("pose");
        await plugin.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", default);
        await Assert.ThrowsExactlyAsync<GameDisconnectedException>(() => asked);
    }

    [Test]
    public async Task Script_reload_keeps_the_session_and_its_requests()
    {
        await using var server = await StartAsync();
        var first = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var original = link.Hello;
        await first.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "reload", default);
        await first.DisposeAsync();

        var asked = link.RequestAsync("pose");
        await using var second = await ResumeAsync(server.Url, first.Session, _project);
        Assert.Equal(first.Session, second.Session);
        await second.AnswerNextAsync(new { yaw = 1 });
        using var answer = await asked;
        Assert.Equal(1, answer.Result.GetProperty("yaw").GetInt32());
        Assert.Equal(JsonValueKind.Null, original.GetProperty("resume").ValueKind);
        Assert.Equal(first.Session, link.Hello.GetProperty("resume").GetString());
    }

    [Test]
    [Arguments("active")]
    [Arguments("suspended-again")]
    [Arguments("expired")]
    public async Task A_delayed_resume_cannot_replace_a_new_generation_or_revive_an_expired_session(string state)
    {
        bool expire = state == "expired";
        await using var server = await StartAsync(expire ? TimeSpan.FromSeconds(2) : null);
        await using var first = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        await first.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "reload", default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var (candidate, proof) = await BeginResume(0);
        await using var delayed = candidate;
        await using var winner = expire ? null : await ResumeAsync(server.Url, first.Session, _project);
        if (winner == null)
            await link.Messages.Completion.WaitAsync(timeout.Token);
        else
            await CheckOwner(winner);

        if (state == "suspended-again")
        {
            await winner!.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "reload", timeout.Token);
            var (current, nextProof) = await BeginResume(1);
            await using var next = current;
            await ConfirmRejected();
            await next.ConfirmAsync(nextProof);
            await CheckOwner(next);
        }
        else
        {
            await ConfirmRejected();
            if (winner != null)
                await CheckOwner(winner);
        }

        async Task<(FakePlugin, byte[])> BeginResume(long received)
        {
            while (true)
            {
                var pending = await FakePlugin.BeginAsync(server.Url, Secret, _project, first.Session, received: received);
                if (pending.Plugin.Session == first.Session)
                    return pending;
                await pending.Plugin.DisposeAsync();
                await Task.Delay(10, timeout.Token);
            }
        }

        async Task ConfirmRejected()
        {
            await delayed.ConfirmAsync(proof);
            var rejected = await delayed.Socket.ReceiveAsync(new byte[256], timeout.Token);
            Assert.Equal(WebSocketMessageType.Close, rejected.MessageType);
            Assert.Equal(WebSocketCloseStatus.NormalClosure, rejected.CloseStatus);
        }

        async Task CheckOwner(FakePlugin owner)
        {
            var request = link.RequestAsync("pose", ct: timeout.Token);
            await owner.AnswerNextAsync(new { yaw = 7 });
            using var reply = await request;
            Assert.Equal(7, reply.Result.GetProperty("yaw").GetInt32());
        }
    }

    [Test]
    public async Task A_reload_that_loses_its_close_frame_keeps_the_session()
    {
        await using var server = await StartAsync();
        var first = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var asked = link.RequestAsync("pose");
        first.Socket.Abort();
        await first.DisposeAsync();

        await using var second = await ResumeAsync(server.Url, first.Session, _project);
        await second.AnswerNextAsync(new { yaw = 2 });
        using var answer = await asked;
        Assert.Equal(2, answer.Result.GetProperty("yaw").GetInt32());
    }

    [Test]
    public async Task A_request_cancelled_before_dispatch_never_reaches_the_game()
    {
        await using var server = await StartAsync();
        await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => link.RequestAsync("cancelled", ct: stopped.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => link.RequestWithinAsync("cancelled", ct: stopped.Token));
        link.Post("keep");
        using var next = await plugin.ReceiveAsync();
        Assert.Equal("keep", next.RootElement.GetProperty("op").GetString());
        Assert.Equal(1, next.RootElement.GetProperty("id").GetInt64());
    }

    [Test]
    [Arguments("success", 0)]
    [Arguments("error", 0)]
    [Arguments("late", 0)]
    [Arguments("success", 1)]
    public async Task A_resume_cannot_go_back_before_a_response(string reply, long received)
    {
        await using var server = await StartAsync();
        await using var first = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        using var cancelled = new CancellationTokenSource();
        var firstAnswer = link.RequestAsync("apply", ct: cancelled.Token);
        Assert.Equal(1, await NextIdAsync(first));
        if (reply == "late")
        {
            cancelled.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => firstAnswer);
        }
        await first.SendAsync(new { type = "response", id = 1, ok = reply != "error", result = new { } });
        if (reply == "error")
            await Assert.ThrowsExactlyAsync<GameException>(() => firstAnswer);
        if (reply == "success")
            (await firstAnswer).Dispose();

        var secondAnswer = link.RequestAsync("pose");
        Assert.Equal(2, await NextIdAsync(first));
        await first.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "reload", default);
        await using var resumed = await ResumeAsync(server.Url, first.Session, _project, received);
        if (received == 0)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var closed = await resumed.Socket.ReceiveAsync(new byte[1024], limit.Token);
            Assert.Equal(WebSocketMessageType.Close, closed.MessageType);
            await Assert.ThrowsExactlyAsync<GameDisconnectedException>(() => secondAnswer.WaitAsync(limit.Token));
            return;
        }
        Assert.Equal(2, await NextIdAsync(resumed));
        await resumed.SendAsync(new { type = "response", id = 2, ok = true, result = new { } });
        using var answer = await secondAnswer;
        using var drained = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (link.QueuedBytes != 0)
            await Task.Delay(5, drained.Token);
    }

    [Test]
    [Arguments(null)]
    [Arguments(-1L)]
    [Arguments(2L)]
    public async Task A_resume_without_a_valid_position_cannot_silently_discard_a_request(long? received)
    {
        await using var server = await StartAsync();
        await using var first = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var pending = link.RequestAsync("pose");
        using var frame = await first.ReceiveAsync();
        await first.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "reload", default);
        await using var invalid = await ResumeAsync(server.Url, first.Session, _project, received);
        await Assert.ThrowsExactlyAsync<GameDisconnectedException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Test]
    [Arguments("type")]
    [Arguments("absent")]
    [Arguments("text-id")]
    [Arguments("negative")]
    [Arguments("ahead")]
    [Arguments("escape")]
    [Arguments("cancelled-handler")]
    [Arguments("oversized")]
    [Arguments("handler")]
    public async Task A_failed_receiver_cannot_leave_a_waiting_request_on_an_unowned_link(string source)
    {
        await using var server = await StartAsync();
        await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var request = link.RequestAsync("pose");
        using var message = await plugin.ReceiveAsync();
        if (source is "handler" or "cancelled-handler")
        {
            link.Event += _ => throw (source == "handler"
                ? new InvalidOperationException("Cannot process the event.") : new OperationCanceledException());
            await plugin.SendAsync(new { type = "events", events = new[] { new { kind = "example" } } });
        }
        else if (source == "oversized")
        {
            var frame = new byte[16 << 20];
            frame.AsSpan().Fill((byte)' ');
            "{}"u8.CopyTo(frame);
            await plugin.Socket.SendAsync(frame, WebSocketMessageType.Text, false, default);
            await plugin.Socket.SendAsync(" "u8.ToArray(), WebSocketMessageType.Text, true, default);
        }
        else if (source == "absent")
            await plugin.SendAsync(new { type = "response", ok = true });
        else if (source == "text-id")
            await plugin.SendAsync(new { type = "response", id = "1", ok = true });
        else if (source is "negative" or "ahead")
            await plugin.SendAsync(new { type = "response", id = source == "negative" ? -1 : 2, ok = true });
        else if (source == "escape")
            await plugin.Socket.SendAsync(Encoding.UTF8.GetBytes("""{"type":"\ud800"}"""),
                WebSocketMessageType.Text, true, default);
        else
            await plugin.SendAsync(new { type = 42 });
        await Assert.ThrowsExactlyAsync<GameDisconnectedException>(() => request.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Test]
    public async Task Link_closes_when_the_plugin_never_comes_back()
    {
        await using var server = await StartAsync(TimeSpan.FromMilliseconds(100));
        var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var asked = link.RequestAsync("pose");
        await plugin.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "reload", default);
        await plugin.DisposeAsync();
        await Assert.ThrowsExactlyAsync<GameDisconnectedException>(() => asked);
    }

    static readonly string Megabyte = new('x', 1 << 20);

    [Test]
    public async Task A_plugin_that_does_not_read_leaves_a_bounded_queue_on_the_link()
    {
        await using var server = await StartAsync();
        await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var (posted, refusalsInARow) = (0, 0);
        while (refusalsInARow < 10)
        {
            if (link.TryPost("note", json => json.WriteString("text", Megabyte)))
            {
                Assert.True(++posted < 64);
                refusalsInARow = 0;
            }
            else
            {
                refusalsInARow++;
                await Task.Delay(20);
            }
        }
        Assert.InRange(link.QueuedBytes, 1, 16 * 1024 * 1024);
        var queued = link.QueuedBytes;
        await Assert.ThrowsExactlyAsync<GameDisconnectedException>(
            () => link.RequestWithinAsync("note", json => json.WriteString("text", Megabyte)).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(queued, link.QueuedBytes);
        link.Post("release_all");
        Assert.True(link.QueuedBytes > queued);
    }

    [Test]
    public async Task A_resume_that_needs_requests_no_longer_kept_is_refused_and_the_link_closes()
    {
        await using var server = await StartAsync();
        var first = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var reading = Task.Run(async () =>
        {
            var buffer = new byte[1 << 16];
            for (var messages = 0; messages < 40;)
                if ((await first.Socket.ReceiveAsync(buffer, default)).EndOfMessage)
                    messages++;
        });
        for (var i = 0; i < 40; i++)
            while (!link.TryPost("note", json => json.WriteString("text", Megabyte)))
                await Task.Delay(5);
        await reading.WaitAsync(TimeSpan.FromSeconds(60));
        first.Socket.Abort();
        await first.DisposeAsync();

        await using var second = await ResumeAsync(server.Url, first.Session, _project);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var closed = await second.Socket.ReceiveAsync(new byte[1024], patience.Token);
        Assert.Equal(WebSocketMessageType.Close, closed.MessageType);
        Assert.Contains("no longer kept", link.Closed);
    }

    [Test]
    public async Task A_lost_connection_that_does_not_come_back_says_the_game_or_editor_may_have_crashed()
    {
        await using var server = await StartAsync(TimeSpan.FromMilliseconds(50));
        await using var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        plugin.Socket.Abort();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (link.Closed is null)
        {
            Assert.True(DateTime.UtcNow < deadline, "the link never closed");
            await Task.Delay(20);
        }
        Assert.Equal("the connection was lost and didn't come back: the game or the editor may have crashed or been closed", link.Closed);
    }

    static async Task<long> NextIdAsync(FakePlugin plugin)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var whole = new MemoryStream();
        var buffer = new byte[1 << 16];
        while (true)
        {
            var read = await plugin.Socket.ReceiveAsync(buffer, patience.Token);
            whole.Write(buffer, 0, read.Count);
            if (read.EndOfMessage)
                break;
        }
        using var frame = JsonDocument.Parse(whole.ToArray());
        return frame.RootElement.GetProperty("id").GetInt64();
    }

    [Test]
    [Arguments(1)]
    [Arguments(6)]
    public async Task A_resume_cut_off_again_keeps_the_order_and_skips_what_the_plugin_has(int received)
    {
        await using var server = await StartAsync();
        var first = await FakePlugin.ConnectAsync(server.Url, Secret, _project);
        var link = await server.NextLinkAsync();
        var large = new string('x', 3 << 20);
        for (var i = 0; i < 8; i++)
            link.Post("note", json => json.WriteString("text", large));
        for (var id = 1; id <= 6; id++)
            Assert.Equal(id, await NextIdAsync(first));
        first.Socket.Abort();
        await first.DisposeAsync();

        var second = await ResumeAsync(server.Url, first.Session, _project);
        Assert.Equal(1, await NextIdAsync(second));
        second.Socket.Abort();
        await second.DisposeAsync();

        await using var third = await ResumeAsync(server.Url, first.Session, _project, received);
        for (var id = received + 1; id <= 8; id++)
            Assert.Equal(id, await NextIdAsync(third));
    }

    static async Task<FakePlugin> ResumeAsync(string url, string session, string project, long? received = 0)
    {
        for (var i = 0; i < 200; i++)
        {
            var plugin = await FakePlugin.ConnectAsync(url, Secret, project, resume: session, received: received);
            if (plugin.Session == session)
                return plugin;
            await plugin.DisposeAsync();
            await Task.Delay(10);
        }
        throw new TimeoutException("the session was never resumable");
    }

    static Task Send(ClientWebSocket socket, object frame) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text, true, default);

    static async Task<JsonDocument> Receive(ClientWebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        var result = await socket.ReceiveAsync(buffer, timeout.Token);
        return JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count));
    }
}
