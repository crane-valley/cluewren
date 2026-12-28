using System.Buffers;
using System.Runtime.Versioning;
using System.Text.Json;
using Cluewren.Kit;
using Cluewren.Sandbox;

namespace Cluewren.Regression;

[SupportedOSPlatform("windows")]
public sealed class TestChild : IDisposable
{
    readonly WindowsContainer _process;
    readonly string _folder;
    readonly FileStream _claim;
    readonly Guid _trial;
    readonly LineReader _lines;
    readonly MessageOrder _order;
    readonly Task _diagnostics;
    Task<byte[]?>? _read;
    int _permission;
    int? _awaiting;
    bool _disposed;
    bool _failedWrite;

    TestChild(WindowsContainer process, FileStream claim, string folder, Guid trial, int requestId)
    {
        _process = process;
        _folder = folder;
        _claim = claim;
        _trial = trial;
        _lines = new LineReader(process.Output, 65536);
        _order = new MessageOrder(trial, requestId);
        _diagnostics = Task.Run(DrainErrors);
    }

    public static TestChild Start(string project, LocalFolder trial, Guid id, int requestId, string? junit,
        CancellationToken ct)
    {
        var spec = new ChildSpec(ChildRuntime.Dotnet(),
            Path.Combine(ChildRuntime.MaterializeForTest(), "Cluewren.Child.dll"), trial.Root, 1024L * 1024 * 1024);
        var claim = WindowsContainer.Claim(trial.Root);
        WindowsContainer? process = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            process = WindowsContainer.Start(spec, contained: true, requireCpuCeiling: true);
            // No source is loaded before the first request. The real lowbox token includes inherited group grants.
            TestAccess.Verify(process, spec, project, junit, ct);
            var child = new TestChild(process, claim, trial.Root, id, requestId);
            child.Write(new { type = "regression-v1", trialId = id, requestId });
            return child;
        }
        catch
        {
            process?.Dispose();
            WindowsContainer.Release(claim, trial.Root);
            throw;
        }
    }

    void DrainErrors()
    {
        using var log = new FileStream(Path.Combine(_folder, "work", "compiler.log"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        var buffer = new byte[4096];
        int remaining = 65536;
        int length;
        while ((length = _process.Error.Read(buffer)) > 0)
        {
            var count = Math.Min(remaining, length);
            log.Write(buffer, 0, count);
            remaining -= count;
        }
    }

    void Write(object message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, TestJson.Format);
        TestError.Require(bytes.Length <= 65536);
        _process.Input.Write(bytes);
        _process.Input.WriteByte((byte)'\n');
        _process.Input.Flush();
    }

    byte[]? Read()
    {
        if (_lines.Next() is not { } line)
            return null;
        try { return line.Rented.AsSpan(0, line.Length).ToArray(); }
        finally { ArrayPool<byte>.Shared.Return(line.Rented); }
    }

    public bool AwaitingReply => _awaiting != null;

    public async Task<ChildMessage> Receive(CancellationToken ct)
    {
        TestError.Require(_awaiting == null && !_failedWrite);
        _read ??= Task.Run(Read);
        var bytes = await _read.WaitAsync(ct);
        _read = null;
        if (bytes == null)
            throw new TestError(Reason.ChildExit);
        var message = _order.Accept(bytes, _permission);
        _awaiting = message.Seq;
        return message;
    }

    public async Task Reply(int permission, object? payload, CancellationToken ct)
    {
        TestError.Require(_awaiting != null && permission >= _permission && permission <= 3 && !_failedWrite);
        int seq = _awaiting!.Value;
        _permission = permission;
        _awaiting = null;
        try
        {
            await Task.Run(() => Write(new { trialId = _trial, seq, permissionGeneration = permission, payload })).WaitAsync(ct);
        }
        catch
        {
            _failedWrite = true;
            _process.Kill();
            throw;
        }
    }

    public async Task<CleanupReport> Finish(CancellationToken ct)
    {
        await Reply(3, null, ct);
        var message = await Receive(ct);
        TestError.Require(message.Kind == "cleanupCompleted");
        var report = message.Body<CleanupReport>();
        TestError.Require(await Task.Run(Read).WaitAsync(ct) == null);
        await _diagnostics.WaitAsync(ct);
        TestError.Require(await Task.Run(() => _process.ExitedCleanly(5000)).WaitAsync(ct), Reason.ChildExit);
        return report;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _process.Dispose();
        if (!WindowsContainer.TryRelease(_claim, _folder))
            throw new TestError(Reason.CleanupError, "Could not retire the test container.");
    }
}
