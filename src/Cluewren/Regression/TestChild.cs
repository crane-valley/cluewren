using System.Buffers;
using System.Runtime.Versioning;
using System.Text.Json;
using Cluewren.Kit;
using Cluewren.Sandbox;

namespace Cluewren.Regression;

[SupportedOSPlatform("windows")]
public sealed class TestChild : IDisposable
{
    const int ExitWait = 1500;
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
    bool _pipeFailed;

    TestChild(WindowsContainer process, FileStream claim, string folder, Guid trial, int requestId, FileStream log)
    {
        _process = process;
        _folder = folder;
        _claim = claim;
        _trial = trial;
        _lines = new LineReader(process.Output, 65536);
        _order = new MessageOrder(trial, requestId);
        _log = log;
        // Stderr stays open until the child exits, which itself needs a pool worker to send the final reply.
        _diagnostics = Task.Factory.StartNew(DrainErrors, CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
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
            child.Write(new { type = "regression-v1", trialId = id, requestId });
            return child;
        }
        catch (Exception failure)
        {
            if (child != null)
                child.Dispose();
            else
                Retire(process, claim, trial.Root, null, failure);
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
        try
        {
            _process.Input.Write(bytes);
            _process.Input.WriteByte((byte)'\n');
            _process.Input.Flush();
        }
        catch (IOException e) { throw new TestError(Reason.ChildExit, "The test process closed its input.", e); }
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
        TestError.Require(!_pipeFailed, Reason.CleanupError);
        TestError.Require(_awaiting == null);
        try
        {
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // Without an accepted envelope there is no sequence number for a teardown reply.
            _pipeFailed = true;
            _process.Kill();
            throw;
        }
    }

    public async Task Reply(int permission, object? payload, CancellationToken ct)
    {
        TestError.Require(_awaiting != null && permission >= _permission && permission <= 3 && !_pipeFailed);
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
            _pipeFailed = true;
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
        try { Task.WaitAll(tasks, ExitWait); }
        catch (AggregateException) { }
        finally { Retire(_process, _claim, _folder, _log); }
        if (!tasks.All(t => t.IsCompleted))
            throw new TestError(Reason.CleanupError, "Could not close the test pipes.");
    }

    static void Retire(WindowsContainer? process, FileStream claim, string folder, FileStream? log,
        Exception? failure = null)
    {
        // Keep the marker for the next run unless the process has actually exited.
        bool exited = false, retired = false;
        try { exited = process == null || process.Close(ExitWait); }
        finally
        {
            try { log?.Dispose(); }
            finally
            {
                if (exited) retired = WindowsContainer.TryRelease(claim, folder);
                else claim.Dispose();
            }
        }
        if (!retired)
            throw new TestError(Reason.CleanupError, "Could not retire the test container.", failure);
    }
}
