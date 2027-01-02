using System.Diagnostics;
using System.Runtime.Versioning;
using Cluewren.Kit;

namespace Cluewren.Regression;

public sealed record TrialExecution(TrialResult Result, IReadOnlyList<ItemEvidence> Evidence, double Seconds,
    string? StartMap, CleanupReport? ChildCleanup, string? Detail = null);

[SupportedOSPlatform("windows")]
public sealed class TrialRunner(ITestEditor editor, TestBaseline baseline, string project, string? junit, SuiteFiles files)
{
    static CancellationTokenSource Limit(CancellationToken token, int milliseconds)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(Math.Max(1, milliseconds));
        return linked;
    }

    public async Task<TrialExecution> Run(Attempt attempt, LocalFolder folder, int request, CancellationToken token,
        CancellationToken suiteDeadline)
    {
        var watch = Stopwatch.StartNew();
        TestChild? child = null;
        TrialJudge? judge = null;
        CleanupReport? cleanup = null;
        var result = new TrialResult();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, editor.Lost);
        bool prepared = false, interruptedBefore = false, started = false, observing = false;
        string? scene = null;
        long end = long.MaxValue;
        string? detail = null;
        CancellationToken observationToken = default;
        try
        {
            using (var before = Limit(linked.Token, 60000))
                await editor.Before(attempt.Id, before.Token);
            prepared = true;
            using (var compile = Limit(linked.Token, 60000))
            {
                try { files.CopyTo(attempt.Test.Id, folder); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw new TestError(Reason.OutputError, "Cannot copy the test inputs.", e);
                }
                try { child = TestChild.Start(project, folder, attempt.Id, request, junit, compile.Token); }
                catch (Exception e) when (e is not (TestError or OperationCanceledException))
                {
                    throw new TestError(Reason.IsolationError, "Failed to start a contained test.", e);
                }
                var message = await child.Receive(compile.Token);
                var description = message.Preparation(out var failure) ?? throw new TestError(failure);
                judge = new TrialJudge(attempt, description, baseline.Scenes);
                result = judge.Result;
                scene = description.StartMap;
                compile.Token.ThrowIfCancellationRequested();
                started = true;
                using var start = Limit(linked.Token, 120000);
                await editor.Start(attempt.Id, description, start.Token);
            }
            observing = true;
            end = Environment.TickCount64 + attempt.Test.TimeoutSeconds * 1000L;
            using var observation = Limit(linked.Token, attempt.Test.TimeoutSeconds * 1000);
            observationToken = observation.Token;
            await child.Reply(1, null, observationToken);
            await Observe(child, judge, attempt.Id, end, observationToken);
        }
        catch (OperationCanceledException)
        {
            // Cancellation can win the reply race after Unity has already recorded a prepared trial.
            interruptedBefore = !prepared && !editor.Lost.IsCancellationRequested;
            result.Record(editor.Lost.IsCancellationRequested ? Reason.ConnectionError :
                suiteDeadline.IsCancellationRequested ? Reason.SuiteTimeout :
                token.IsCancellationRequested ? Reason.Cancelled :
                !observing ? Reason.PreparationTimeout :
                observationToken.IsCancellationRequested || Environment.TickCount64 >= end ? Reason.ScenarioTimeout :
                Reason.ConnectionError);
        }
        catch (Exception e)
        {
            result.Record(Failure(e));
            detail = Detail(e);
        }
        finally
        {
            void RecoveryFailure(Exception error, string operation, CancellationToken deadline = default)
            {
                if (error is not OperationCanceledException)
                    result.Record(Failure(error));
                result.Record(Reason.CleanupError);
                detail ??= error is OperationCanceledException && deadline.IsCancellationRequested
                    ? $"Cleanup timed out while {operation}."
                    : $"Cleanup failed while {operation}.";
            }

            // Each step gets the time left from the same close instant, even after Ctrl+C.
            using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (observing)
            {
                using var release = Limit(closing.Token, 5000);
                try
                {
                    if (await editor.Freeze(attempt.Id, release.Token) is { } failure)
                    {
                        result.Record(failure);
                        if (failure == Reason.CleanupError)
                            detail ??= "Cleanup failed while freezing the game.";
                    }
                }
                catch (Exception e) { RecoveryFailure(e, "freezing the game", release.Token); }
            }
            if (child != null)
            {
                using var finishing = Limit(closing.Token, 5000);
                try
                {
                    if (!child.AwaitingReply)
                    {
                        var late = await child.Receive(finishing.Token);
                        try
                        {
                            if (observing && judge != null && judge.Phase != TestPhase.Closed)
                                judge.ValidateLate(late);
                            else
                            {
                                TestError.Require(!observing && judge == null);
                                if (late.Preparation(out var failure) is { } pending)
                                    Definitions.Match(attempt.Test, pending, baseline.Scenes);
                                else
                                    result.Record(failure);
                            }
                        }
                        catch (TestError e)
                        {
                            // A complete envelope still has an acknowledgement slot for the stop signal.
                            result.Record(e.Reason);
                            detail ??= Detail(e);
                        }
                    }
                    await child.Finish(finishing.Token);
                }
                catch (Exception e) { RecoveryFailure(e, "finishing the test process", finishing.Token); }
                cleanup = child.ReceivedCleanup;
                if (cleanup != null)
                {
                    result.Cleanup(cleanup);
                    if (!cleanup.CleanupOk)
                        detail ??= "The test process reported incomplete cleanup.";
                }
                try { child.Dispose(); }
                catch (Exception e) { RecoveryFailure(e, "closing the test process"); }
            }
            if (started)
            {
                try { await editor.Stop(attempt.Id, closing.Token); }
                catch (Exception e) { RecoveryFailure(e, "stopping play", closing.Token); }
            }
            if (closing.IsCancellationRequested)
            {
                result.Record(Reason.CleanupError);
                detail ??= "Cleanup exceeded the time limit.";
            }
            if (prepared || interruptedBefore)
            {
                using var check = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try { await editor.Verify(attempt.Id, interruptedBefore, check.Token); }
                catch (Exception e) { RecoveryFailure(e, "checking the editor state", check.Token); }
            }
        }
        return new(result, judge?.Evidence ?? [], watch.Elapsed.TotalSeconds, scene, cleanup, detail);
    }

    static string? Detail(Exception e) => e is TestError
    {
        Reason: Reason.IsolationError or Reason.CleanupError or Reason.DefinitionMismatch or Reason.InvalidScene or
            Reason.InvalidReadId or Reason.ForbiddenOperation or Reason.InvalidResult,
        Detail.Length: > 0
    } problem ? problem.Detail[..Math.Min(512, problem.Detail.Length)] : null;

    public static Reason Failure(Exception e) => e switch
    {
        TestError failure => failure.Reason,
        InvalidDataException => Reason.InvalidResult,
        EndOfStreamException => Reason.ChildExit,
        OperationCanceledException => Reason.PreparationTimeout,
        GameDisconnectedException => Reason.ConnectionError,
        _ => Reason.ProtocolError,
    };

    static async Task<T> WaitFor<T>(Func<CancellationToken, Task<T>> call, int ms, long end,
        Reason failure, CancellationToken token)
    {
        long individual = Environment.TickCount64 + ms;
        using var limit = Limit(token, ms);
        try
        {
            var result = await call(limit.Token);
            token.ThrowIfCancellationRequested();
            if (Results.Timeout(Environment.TickCount64, end, individual, failure) is { } timeout)
                throw new TestError(timeout);
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TestError(!limit.IsCancellationRequested ? Reason.ConnectionError :
                end <= individual ? Reason.ScenarioTimeout : failure);
        }
    }

    async Task Observe(TestChild child, TrialJudge judge, Guid id, long end, CancellationToken ct)
    {
        while (judge.Phase != TestPhase.Closed)
        {
            var message = await child.Receive(ct);
            if (Environment.TickCount64 >= end || ct.IsCancellationRequested)
            {
                judge.ValidateLate(message);
                ct.ThrowIfCancellationRequested();
                throw new TestError(Reason.ScenarioTimeout);
            }
            object? answer = null;
            switch (message.Kind)
            {
                case "sample":
                    message.Body<EmptyRequest>();
                    judge.CanSample();
                    var observed = await editor.Sample(id, judge.NextFrame, ct);
                    answer = judge.Pin(observed.Sample, observed.Navigation);
                    break;
                case "discard":
                    judge.Discard(message.Body<SampleDiscard>().SampleId);
                    break;
                case "input":
                    var operation = judge.Begin(message.Body<TestInput>());
                    judge.Applied(await WaitFor(t => editor.Apply(operation, t),
                        5000 + operation.Input.HoldMs, end, Reason.ConnectionError, ct));
                    break;
                case "initialChecked":
                    judge.Notify(message.Kind, message.Body<ItemReport>());
                    judge.Release(await WaitFor(t => editor.Release(id, t), 5000, end, Reason.GateError, ct));
                    break;
                case "itemFinalized":
                    judge.Notify(message.Kind, message.Body<ItemReport>());
                    break;
                case "terminal":
                    judge.Terminal(message.Body<TerminalReport>());
                    return;
                default:
                    throw new TestError(Reason.ForbiddenOperation);
            }
            await child.Reply(judge.Phase == TestPhase.Initial ? 1 : 2, answer, ct);
        }
    }
}
