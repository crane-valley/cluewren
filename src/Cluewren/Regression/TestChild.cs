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
    readonly FileStream _log;
    readonly Guid _trial;
    readonly LineReader _lines;
    readonly MessageOrder _order;
    readonly Task _diagnostics;
    Task<byte[]?>? _read;
    Task? _write;
    int _permission;
    int? _awaiting;
    bool _disposed;
    bool _failedWrite;

    TestChild(WindowsContainer process, FileStream claim, string folder, Guid trial, int requestId, FileStream log)
    {
        _process = process;
        _folder = folder;
        _claim = claim;
        _trial = trial;
        _lines = new LineReader(process.Output, 65536);
        _order = new MessageOrder(trial, requestId);
        _log = log;
        _diagnostics = Task.Run(DrainErrors);
    }

    public static void RetireLeftovers(LocalFolder runs)
    {
        foreach (var path in Directory.EnumerateDirectories(runs.Root))
        {
            var name = Path.GetFileName(path);
            if (!Guid.TryParseExact(name, "D", out var id) || id.ToString("D") != name)
                continue;
            try
            {
                using var folder = new LocalFolder(path);
                using var claim = folder.OpenExclusive(WindowsContainer.ClaimFile);
                if (claim == null || claim.Length != 0) continue;
                if (Directory.Exists(Path.Combine(path, "work")))
                    folder.Child("work");
                WindowsContainer.Release(claim, folder.Root);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or TestError)
            {
                // Never retire a profile through a link, an unverified path or a live parent's claim.
            }
        }
    }

    public static TestChild Start(string project, LocalFolder trial, Guid id, int requestId, string? junit,
        CancellationToken ct)
    {
        var spec = new ChildSpec(ChildRuntime.Dotnet(),
            Path.Combine(ChildRuntime.MaterializeForTest(), "Cluewren.TestChild.dll"), trial.Root, 1024L * 1024 * 1024);
        ct.ThrowIfCancellationRequested();
        var claim = WindowsContainer.Claim(trial.Root);
        WindowsContainer? process = null;
        TestChild? child = null;
        try
        {
            process = WindowsContainer.Start(spec, contained: true, requireCpuCeiling: true);
            // No source is loaded before the first request. The real lowbox token includes inherited group grants.
            TestAccess.Verify(process, spec, project, junit, ct);
            using var work = new LocalFolder(trial.Child("work"));
            FileStream log;
            try { log = work.Create("compiler.log", privateReport: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new TestError(Reason.OutputError, "Cannot create compiler diagnostics.", e);
            }
            child = new TestChild(process, claim, trial.Root, id, requestId, log);
            try { child.Write(new { type = "regression-v1", trialId = id, requestId }); }
            catch (IOException e) { throw new TestError(Reason.ChildExit, "The test process did not start.", e); }
            return child;
        }
        catch (Exception failure)
        {
            if (child != null)
                child.Dispose();
            else
            {
                try { process?.Dispose(); }
                finally
                {
                    if (!WindowsContainer.TryRelease(claim, trial.Root))
                        throw new TestError(Reason.CleanupError, "Could not retire the test container.", failure);
                }
            }
            throw;
        }
    }

    void DrainErrors()
    {
        var buffer = new byte[4096];
        int remaining = 65536;
        int length;
        IOException? failure = null;
        while ((length = _process.Error.Read(buffer)) > 0)
        {
            if (remaining == 0 || failure != null) continue;
            var count = Math.Min(remaining, length);
            try { _log.Write(buffer, 0, count); }
            catch (IOException e) { failure = e; }
            remaining -= count;
        }
        if (failure != null)
            throw new TestError(Reason.OutputError, "Cannot save compiler diagnostics.", failure);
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
        if (_write != null)
        {
            // A cancellation can interrupt the wait after a complete reply has entered the pipe.
            // Settle it under the cleanup deadline before reading the child's next request.
            await _write.WaitAsync(ct);
            _write = null;
        }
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
        ct.ThrowIfCancellationRequested();
        int seq = _awaiting!.Value;
        _permission = permission;
        _awaiting = null;
        try
        {
            _write = Task.Run(() => Write(new { trialId = _trial, seq, permissionGeneration = permission, payload }));
            await _write.WaitAsync(ct);
            _write = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            _failedWrite = true;
            _process.Kill();
            throw;
        }
    }

    public CleanupReport? ReceivedCleanup { get; private set; }

    public async Task<CleanupReport> Finish(CancellationToken ct)
    {
        await Reply(3, null, ct);
        var message = await Receive(ct);
        TestError.Require(message.Kind == "cleanupCompleted");
        var report = ReceivedCleanup = message.Body<CleanupReport>();
        _read = Task.Run(Read);
        TestError.Require(await _read.WaitAsync(ct) == null);
        _read = null;
        await _diagnostics.WaitAsync(ct);
        uint status;
        while (!_process.TryExitCode(out status))
            await Task.Delay(10, ct);
        TestError.Require(status == 0, Reason.ChildExit);
        return report;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _process.Kill();
        Task[] tasks = [_diagnostics, _read ?? Task.CompletedTask, _write ?? Task.CompletedTask];
        bool exited = false, retired = false;
        try { Task.WaitAll(tasks, 1500); }
        catch (AggregateException) { }
        finally
        {
            // Closing stderr early must not release the exclusive log handle while the harness is alive.
            // Leave time to restore the editor even when Windows is slow to terminate the child.
            try { exited = _process.Close(1500); }
            finally
            {
                try { _log.Dispose(); }
                finally
                {
                    if (exited) retired = WindowsContainer.TryRelease(_claim, _folder);
                    else _claim.Dispose();
                }
            }
        }
        if (!retired || !tasks.All(t => t.IsCompleted))
            throw new TestError(Reason.CleanupError, "Could not retire the test container.");
    }
}
