using System.Runtime.Versioning;
using System.Text.Json;
using Cluewren.Bridge;
using Cluewren.Kit;
using static Cluewren.Regression.TestError;

namespace Cluewren.Regression;

public sealed record TestBaseline(string Project, string EngineVersion, string PluginVersion, string BaselineHash,
    string HookHash, string GetterHash, Dictionary<string, string> SourceHashes, SceneContract[] Scenes);

public interface ITestEditor : IAsyncDisposable
{
    CancellationToken Lost { get; }
    Task<TestBaseline> Initialize(CancellationToken ct);
    Task Before(Guid id, CancellationToken ct);
    Task Start(Guid id, TestDescription definition, CancellationToken ct);
    Task<GateReleased> Release(Guid id, CancellationToken ct);
    Task<Applied> Apply(ApplyInput operation, CancellationToken ct);
    Task<TestSample> Sample(Guid id, long minFrame, CancellationToken ct);
    Task Freeze(Guid id, CancellationToken ct);
    Task Stop(Guid id, CancellationToken ct);
    Task Verify(Guid id, CancellationToken ct);
}

[SupportedOSPlatform("windows")]
public sealed class UnityTestEditor : ITestEditor
{
    sealed record Status(string State, string Id);
    sealed record Verified(string BaselineHash);
    readonly BridgeServer _server;
    readonly BridgeLink _link;
    readonly TestLease _lease;
    readonly CancellationTokenSource _expired = new();
    readonly CancellationTokenSource _closing = new();
    readonly Task _watch;
    readonly Task _replies;
    long _lastReply;
    long _transitionUntil;
    int _generation;
    long _pulse;
    string? _baseline;
    bool _acquired;

    UnityTestEditor(BridgeServer server, BridgeLink link, TestLease lease)
    {
        _server = server;
        _link = link;
        _lease = lease;
        _generation = Volatile.Read(ref link.Generation);
        Validate();
        _lastReply = Environment.TickCount64;
        _watch = Task.Run(Watch);
        _replies = Task.Run(Replies);
    }

    public CancellationToken Lost => _expired.Token;

    public static async Task<ITestEditor> Connect(string project, Guid runId, CancellationToken ct)
    {
        var secret = Handshake.NewSecret();
        var server = await BridgeServer.StartAsync(secret, ProjectScope.ExactlyAt(project), TimeSpan.FromSeconds(180));
        TestLease? lease = null;
        try
        {
            lease = await TestLease.Acquire(Rendezvous.DefaultFolder, server.Scope, runId, server.Url, secret, ct);
            var link = await server.NextLinkAsync(ct);
            while (Volatile.Read(ref link.Generation) == 0)
                await Task.Delay(10, ct);
            return new UnityTestEditor(server, link, lease);
        }
        catch
        {
            try { await server.DisposeAsync(); }
            finally { lease?.Dispose(); }
            throw;
        }
    }

    void Validate()
    {
        _lease.Verify();
        var hello = _link.Hello;
        Require(_link.Engine == "unity" && !_link.WithoutEditor && _link.Features.Contains("regression-v1") &&
            hello.GetProperty("regression_editor").GetString() == _lease.Editor.EditorId &&
            hello.GetProperty("regression_run").GetString() == _lease.RunId.ToString() &&
            hello.GetProperty("plugin_version").GetString() == _lease.Editor.PluginVersion &&
            hello.GetProperty("engine_version").GetString() == _lease.Editor.EngineVersion, Reason.IncompatiblePlugin);
    }

    async Task Watch()
    {
        long next = 0;
        try
        {
            while (!_closing.IsCancellationRequested)
            {
                long now = Environment.TickCount64;
                long transition = Interlocked.Read(ref _transitionUntil);
                var generation = Volatile.Read(ref _link.Generation);
                if (_link.Closed != null || transition > 0 && now >= transition)
                    break;
                if (generation != _generation)
                {
                    if (transition == 0) break;
                    Validate();
                    Interlocked.Exchange(ref _lastReply, now);
                    _generation = generation;
                }
                if (_link.Suspended)
                {
                    if (transition == 0) break;
                }
                else
                {
                    if (now - Interlocked.Read(ref _lastReply) >= 10000)
                        break;
                    if (now >= next)
                    {
                        long pulse = Interlocked.Increment(ref _pulse);
                        _link.Send(json =>
                        {
                            json.WriteString("type", "regressionHeartbeat");
                            json.WriteString("runId", _lease.RunId);
                            json.WriteNumber("pulse", pulse);
                        });
                        next = now + 2000;
                    }
                }
                await Task.Delay(100, _closing.Token);
            }
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { return; }
        catch (Exception) { }
        if (!_closing.IsCancellationRequested)
            await _expired.CancelAsync();
    }

    async Task Replies()
    {
        long last = 0;
        try
        {
            await foreach (var frame in _link.Messages.ReadAllAsync(_closing.Token))
            {
                using (frame)
                {
                    var root = frame.RootElement;
                    if (!root.TryGetProperty("type", out var kind) || !kind.ValueEquals("regressionHeartbeat"))
                        continue;
                    long pulse = root.GetProperty("pulse").GetInt64();
                    if (root.GetProperty("runId").GetGuid() != _lease.RunId ||
                        pulse <= last || pulse > Interlocked.Read(ref _pulse))
                        break;
                    last = pulse;
                    if (Environment.TickCount64 - Interlocked.Read(ref _lastReply) >= 10000 &&
                        Volatile.Read(ref _link.Generation) == _generation)
                        break;
                    Interlocked.Exchange(ref _lastReply, Environment.TickCount64);
                }
            }
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { return; }
        catch (Exception) { }
        if (!_closing.IsCancellationRequested)
            await _expired.CancelAsync();
    }

    async Task<T> Request<T>(string action, object payload, CancellationToken ct, int seconds = 360)
    {
        Require(!Lost.IsCancellationRequested, Reason.ConnectionError);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Lost);
        try
        {
            using var answer = await _link.RequestAsync("regression." + action, writer =>
            {
                writer.WriteString("runId", _lease.RunId);
                writer.WritePropertyName("payload");
                JsonSerializer.Serialize(writer, payload, TestJson.Format);
            }, TimeSpan.FromSeconds(seconds), stop.Token);
            return TestJson.Read<T>(TestJson.Utf8.GetBytes(answer.Result.GetRawText()), Reason.ProtocolError);
        }
        catch (GameException e)
        {
            var reason = e.Message switch
            {
                "profile_unavailable" => Reason.ProfileUnavailable,
                "persistence_error" => Reason.PersistenceError,
                "scene_changed" => Reason.SceneChanged,
                "target_mismatch" => Reason.TargetMismatch,
                "registry_mismatch" => Reason.RegistryMismatch,
                "getter_error" => Reason.GetterError,
                "invalid_result" => Reason.InvalidResult,
                "baseline_changed" => Reason.BaselineChanged,
                "refresh_failed" => Reason.RefreshFailed,
                "gate_error" => Reason.GateError,
                "editor_busy" => Reason.EditorBusy,
                "apply_failed" => Reason.ApplyFailed,
                _ => Reason.ProtocolError,
            };
            throw new TestError(reason, action, e);
        }
        catch (Exception e) when (e is GameDisconnectedException || e is OperationCanceledException && Lost.IsCancellationRequested)
        {
            throw new TestError(Reason.ConnectionError, action, e);
        }
    }

    async Task Change(string action, Guid id, object payload, string expected, int seconds, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        long until = Environment.TickCount64 + seconds * 1000L;
        Interlocked.Exchange(ref _transitionUntil, until);
        try
        {
            var ct = limit.Token;
            try
            {
                var accepted = await Request<Status>(action, new { id, until, payload }, ct, 5);
                Require(accepted.Id == id.ToString() && accepted.State == "accepted", Reason.ProtocolError);
            }
            catch (TestError e) when (e.Reason == Reason.ConnectionError && _link.Closed == null && !Lost.IsCancellationRequested)
            {
                // An accepted request can trigger a domain reload before its acknowledgement leaves the editor.
            }
            while (true)
            {
                await Task.Delay(100, ct);
                var result = await Request<Status>("status", new { id, action }, ct);
                Require(result.Id == id.ToString(), Reason.ProtocolError);
                if (result.State == expected)
                    break;
                Require(result.State == "running", Reason.ProtocolError);
            }
            Validate();
            _generation = Volatile.Read(ref _link.Generation);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TestError(action == "refresh" ? Reason.RefreshFailed : Reason.PreparationTimeout, action);
        }
        finally { Interlocked.Exchange(ref _transitionUntil, 0); }
    }

    public async Task<TestBaseline> Initialize(CancellationToken ct)
    {
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var check = await Request<Status>("acquire", new { }, deadline.Token);
            Require(check.State == "ready" && check.Id == _lease.RunId.ToString(), Reason.ProfileUnavailable);
            _acquired = true;
        }
        await Change("refresh", Guid.NewGuid(), new { }, "completed", 180, ct);
        using var baseline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        baseline.CancelAfter(TimeSpan.FromSeconds(60));
        var data = await Request<TestBaseline>("baseline", new { }, baseline.Token);
        static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        Require(data.EngineVersion == _lease.Editor.EngineVersion && data.PluginVersion == _lease.Editor.PluginVersion &&
            Hash(data.BaselineHash) && Hash(data.HookHash) && Hash(data.GetterHash) && data.SourceHashes.Count > 0 &&
            data.SourceHashes.Values.All(Hash) && data.Scenes.Length > 0, Reason.BaselineChanged);
        _baseline = data.BaselineHash;
        return data;
    }

    public async Task Before(Guid id, CancellationToken ct)
    {
        Validate();
        var state = await Request<Verified>("before", new { id }, ct);
        Require(state.BaselineHash == _baseline, Reason.BaselineChanged);
    }

    public Task Start(Guid id, TestDescription definition, CancellationToken ct) =>
        Change("start", id, definition, "held", 120, ct);

    public Task<GateReleased> Release(Guid id, CancellationToken ct) => Request<GateReleased>("release", new { id }, ct);
    public Task<Applied> Apply(ApplyInput operation, CancellationToken ct) => Request<Applied>("apply", operation, ct);
    public Task<TestSample> Sample(Guid id, long minFrame, CancellationToken ct) =>
        Request<TestSample>("sample", new { id, minFrame }, ct);

    public async Task Freeze(Guid id, CancellationToken ct)
    {
        var result = await Request<Status>("freeze", new { id }, ct);
        Require(result.Id == id.ToString() && result.State == "frozen", Reason.CleanupError);
    }

    public Task Stop(Guid id, CancellationToken ct) => Change("stop", id, new { }, "restored", 30, ct);

    public async Task Verify(Guid id, CancellationToken ct)
    {
        var state = await Request<Verified>("verify", new { id }, ct);
        Require(state.BaselineHash == _baseline, Reason.BaselineChanged);
        Validate();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_acquired)
            {
                var ack = await Request<Status>("finish", new { }, CancellationToken.None, 5);
                Require(ack.State == "finished" && ack.Id == _lease.RunId.ToString(), Reason.CleanupError);
            }
        }
        finally
        {
            try
            {
                await _closing.CancelAsync();
                await Task.WhenAll(_watch, _replies);
                await _server.DisposeAsync();
            }
            finally
            {
                _closing.Dispose();
                _expired.Dispose();
                _lease.Dispose();
            }
        }
    }
}
