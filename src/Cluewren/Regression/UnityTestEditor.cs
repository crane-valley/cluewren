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
    Task<TestBaseline> Initialize(CancellationToken acquisition, CancellationToken ct);
    Task Before(Guid id, CancellationToken ct);
    Task Start(Guid id, TestDescription definition, CancellationToken ct);
    Task<GateReleased> Release(Guid id, CancellationToken ct);
    Task<Applied> Apply(ApplyInput operation, CancellationToken ct);
    Task<EditorObservation> Sample(Guid id, long minFrame, CancellationToken ct);
    Task<Reason?> Freeze(Guid id, CancellationToken ct);
    Task Stop(Guid id, CancellationToken ct);
    Task Verify(Guid id, bool interruptedBefore, CancellationToken ct);
}

[SupportedOSPlatform("windows")]
public sealed class UnityTestEditor : ITestEditor
{
    sealed record Status(string State, string Id);
    sealed record FinishReply(string State, string Id, string? Failure = null);
    sealed record Verified(string BaselineHash);
    sealed record Frozen(string State, string Id, string Failure);
    readonly BridgeServer _server;
    readonly BridgeLink _link;
    readonly TestLease _lease;
    readonly CancellationTokenSource _expired = new();
    readonly CancellationTokenSource _closing = new();
    readonly Task _watch;
    readonly Task _replies;
    readonly Lock _state = new();
    long _lastReply;
    long _transitionUntil;
    int _generation;
    long _pulse;
    string? _baseline;
    bool _interruptedAcquire;
    int _finishSeconds;
    long _finishRefreshBy;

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

    public static Task<ITestEditor> Connect(string project, Guid runId, CancellationToken ct) =>
        Connect(Rendezvous.DefaultFolder, project, runId, ct);

    public static async Task<ITestEditor> Connect(string root, string project, Guid runId, CancellationToken ct)
    {
        var secret = Handshake.NewSecret();
        var server = await BridgeServer.StartAsync(secret, ProjectScope.ExactlyAt(project), TimeSpan.FromSeconds(180));
        TestLease? lease = null;
        try
        {
            lease = await TestLease.Acquire(root, server.Scope, runId, server.Url, secret, ct);
            var link = await server.NextLinkAsync(ct);
            Require(link.Closed == null, Reason.ConnectionError);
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
        var plugin = _link.Plugin;
        var hello = plugin.Hello;
        bool Match(string name, string value) => hello.ValueKind == JsonValueKind.Object &&
            hello.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && field.ValueEquals(value);
        Require(plugin.Engine == "unity" && !plugin.WithoutEditor && plugin.Features.Contains("regression-v1") &&
            Match("regression_editor", _lease.Editor.EditorId) &&
            Match("regression_run", _lease.RunId.ToString()) &&
            Match("plugin_version", _lease.Editor.PluginVersion) &&
            Match("engine_version", _lease.Editor.EngineVersion), Reason.IncompatiblePlugin);
    }

    // Call only while holding _state. A domain reload can outlast the normal ten-second heartbeat.
    void CheckLink()
    {
        // Resume publishes the new generation before clearing Suspended.
        bool suspended = _link.Suspended;
        var generation = Volatile.Read(ref _link.Generation);
        Require(_link.Closed == null, Reason.ConnectionError);
        if (suspended || generation != _generation)
            Require(Environment.TickCount64 < _transitionUntil, Reason.ConnectionError);
        if (generation != _generation)
        {
            Validate();
            _lastReply = Environment.TickCount64;
            _generation = generation;
        }
        Require(suspended || Environment.TickCount64 - _lastReply < 10000, Reason.ConnectionError);
    }

    async Task Watch()
    {
        long next = 0;
        try
        {
            while (!_closing.IsCancellationRequested)
            {
                long now = Environment.TickCount64;
                lock (_state)
                {
                    CheckLink();
                    if (!_link.Suspended && now >= next)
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
                        pulse <= 0 || pulse < last || pulse > Interlocked.Read(ref _pulse))
                        break;
                    // An in-flight heartbeat can be replayed on resume. It must not extend the lease twice.
                    if (pulse == last) continue;
                    last = pulse;
                    lock (_state)
                    {
                        CheckLink();
                        _lastReply = Environment.TickCount64;
                    }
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
        lock (_state) CheckLink();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Lost);
        try
        {
            using var answer = await _link.RequestAsync("regression." + action, writer =>
            {
                writer.WriteString("runId", _lease.RunId);
                writer.WritePropertyName("payload");
                JsonSerializer.Serialize(writer, payload, TestJson.Format);
            }, TimeSpan.FromSeconds(seconds), stop.Token);
            // A complete disconnect and resume can fit between two iterations of Watch.
            lock (_state) CheckLink();
            var result = answer.Result;
            Require(result.ValueKind != JsonValueKind.Undefined, Reason.ProtocolError);
            return TestJson.Read<T>(TestJson.Utf8.GetBytes(result.GetRawText()), Reason.ProtocolError);
        }
        catch (GameException e)
        {
            throw new TestError(EditorError(e.Message), action, e);
        }
        catch (Exception e) when (e is GameDisconnectedException || e is OperationCanceledException && Lost.IsCancellationRequested)
        {
            throw new TestError(Reason.ConnectionError, action, e);
        }
    }

    static Reason EditorError(string? code) => code switch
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
        "preparation_timeout" => Reason.PreparationTimeout,
        "gate_error" => Reason.GateError,
        "editor_busy" => Reason.EditorBusy,
        "apply_failed" => Reason.ApplyFailed,
        _ => Reason.ProtocolError,
    };

    async Task Change(string action, Guid id, object payload, string expected, int seconds, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        long until = Environment.TickCount64 + seconds * 1000L;
        // A start that reaches its deadline can still be reloading when recovery asks Unity to stop.
        // Reserve that window up front so Watch cannot expire the session before the finally block.
        lock (_state) _transitionUntil = action == "start" ? until + 30000 : until;
        bool complete = false;
        bool CanPoll(TestError error) => error.Reason == Reason.ConnectionError && _link.Closed == null &&
            !Lost.IsCancellationRequested;
        try
        {
            var ct = limit.Token;
            async Task Send()
            {
                while (_link.Suspended)
                {
                    Require(_link.Closed == null && !Lost.IsCancellationRequested, Reason.ConnectionError);
                    await Task.Delay(50, ct);
                }
                lock (_state) CheckLink();
                try
                {
                    var accepted = await Request<Status>(action, new { id, until, payload }, ct, 5);
                    Require(accepted.Id == id.ToString() && accepted.State == "accepted", Reason.ProtocolError);
                }
                catch (TestError e) when (CanPoll(e))
                {
                    // A slow main thread or a reload can lose the acknowledgement. BridgeLink maps
                    // per-request timeouts to a disconnect, so poll status until the phase deadline.
                }
            }
            await Send();
            while (true)
            {
                await Task.Delay(100, ct);
                Require(_link.Closed == null && !Lost.IsCancellationRequested, Reason.ConnectionError);
                if (_link.Suspended) continue;
                Status result;
                try { result = await Request<Status>("status", new { id, action }, ct, 3); }
                catch (TestError e) when (CanPoll(e)) { continue; }
                Require(result.Id == id.ToString(), Reason.ProtocolError);
                if (result.State == expected)
                    break;
                if (action == "stop" && result.State == "notStarted")
                    await Send();
                else
                    Require(result.State == "running", Reason.ProtocolError);
            }
            lock (_state)
            {
                CheckLink();
                Require(!_link.Suspended, Reason.ConnectionError);
                Validate();
                complete = true;
                _transitionUntil = 0;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TestError(action switch
            {
                "refresh" => Reason.RefreshFailed,
                "stop" => Reason.CleanupError,
                _ => Reason.PreparationTimeout,
            }, action);
        }
        finally
        {
            // Unity can still reload after a failed or cancelled import. Keep the original deadline.
            if (!complete && action == "refresh")
                _finishRefreshBy = until;
            else if (!complete)
                lock (_state) _transitionUntil = Math.Min(_transitionUntil, Environment.TickCount64 + 30000);
        }
    }

    public async Task<TestBaseline> Initialize(CancellationToken acquisition, CancellationToken ct)
    {
        acquisition.ThrowIfCancellationRequested();
        Status check;
        try { check = await Request<Status>("acquire", new { }, acquisition); }
        catch (OperationCanceledException) when (acquisition.IsCancellationRequested)
        {
            // Unity may already own the run while its acknowledgement is still in flight.
            _interruptedAcquire = true;
            _finishSeconds = 30;
            throw;
        }
        catch (TestError e) when (e.Reason == Reason.ProtocolError && e.InnerException is not GameException)
        {
            // A malformed success reply cannot tell us whether the editor claimed the run.
            _finishSeconds = 5;
            throw;
        }
        _finishSeconds = 5;
        Require(check.State == "ready" && check.Id == _lease.RunId.ToString(), Reason.ProfileUnavailable);
        await Change("refresh", Guid.NewGuid(), new { }, "completed", 180, ct);
        // Finish waits for any baseline scan in progress and rechecks the default save location itself.
        _finishSeconds = 60;
        using var baseline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        baseline.CancelAfter(TimeSpan.FromSeconds(60));
        var data = await Request<TestBaseline>("baseline", new { }, baseline.Token);
        static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        Require(data.EngineVersion == _lease.Editor.EngineVersion && data.PluginVersion == _lease.Editor.PluginVersion &&
            Hash(data.BaselineHash) && Hash(data.HookHash) && Hash(data.GetterHash) && data.SourceHashes is { Count: > 0 } &&
            data.SourceHashes.Values.All(Hash) && data.Scenes is { Length: > 0 } && data.Scenes.All(scene => scene != null), Reason.BaselineChanged);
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
    public Task<EditorObservation> Sample(Guid id, long minFrame, CancellationToken ct) =>
        Request<EditorObservation>("sample", new { id, minFrame }, ct);

    public async Task<Reason?> Freeze(Guid id, CancellationToken ct)
    {
        var result = await Request<Frozen>("freeze", new { id }, ct);
        Require(result.Id == id.ToString() && result.State == "frozen", Reason.CleanupError);
        return result.Failure == "" ? null : EditorError(result.Failure);
    }

    public Task Stop(Guid id, CancellationToken ct) => Change("stop", id, new { }, "restored", 30, ct);

    public async Task Verify(Guid id, bool interruptedBefore, CancellationToken ct)
    {
        var state = await Request<Verified>("verify", new { id, interruptedBefore }, ct);
        Require(state.BaselineHash == _baseline, Reason.BaselineChanged);
        Validate();
    }

    async Task<FinishReply?> Finish(bool refreshing, CancellationToken ct)
    {
        if (!refreshing)
            return await Request<FinishReply>("finish", new { interruptedAcquire = _interruptedAcquire }, ct, _finishSeconds);

        // A reload can keep the request id and lose the reply. Retry the same run on the new
        // connection without shortening a slow finish on an uninterrupted connection.
        int generation = Volatile.Read(ref _link.Generation);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reply = Request<FinishReply>("finish", new { interruptedRefresh = true }, attempt.Token, 60);
        while (!reply.IsCompleted && generation == Volatile.Read(ref _link.Generation))
            await Task.WhenAny(reply, Task.Delay(100));
        if (!reply.IsCompleted)
            await attempt.CancelAsync();
        try { return await reply; }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_finishSeconds > 0)
            {
                bool refreshing = _finishRefreshBy != 0;
                long remaining = refreshing ? _finishRefreshBy - Environment.TickCount64 : _finishSeconds * 1000L;
                Require(remaining > 0, Reason.CleanupError);
                using var cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds(remaining));
                while (true)
                {
                    if (refreshing && _link.Suspended)
                    {
                        Require(_link.Closed == null && !Lost.IsCancellationRequested, Reason.ConnectionError);
                        await Task.Delay(100, cleanup.Token);
                        continue;
                    }
                    FinishReply? ack;
                    try { ack = await Finish(refreshing, cleanup.Token); }
                    catch (TestError e) when (refreshing && !cleanup.IsCancellationRequested &&
                        _link.Closed == null && !Lost.IsCancellationRequested &&
                        e.Reason is Reason.EditorBusy or Reason.ConnectionError)
                    {
                        await Task.Delay(100, cleanup.Token);
                        continue;
                    }
                    if (ack == null) continue;
                    Require(ack.Id == _lease.RunId.ToString() &&
                        (ack.State == "finished" || _interruptedAcquire && ack.State == "notAcquired"), Reason.CleanupError);
                    if (ack.Failure != null)
                        throw new TestError(EditorError(ack.Failure));
                    break;
                }
            }
        }
        catch (OperationCanceledException e)
        {
            throw new TestError(Reason.CleanupError, "Editor shutdown timed out.", e);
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
