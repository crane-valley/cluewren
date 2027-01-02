using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Cluewren.Bridge;

namespace Cluewren.Regression;

public sealed record TestOptions(string Project, bool List, IReadOnlyList<string> CaseIds, int Repeat, int? Timeout, string? Junit,
    bool Plan = false, string? ExpectedPlan = null)
{
    internal Guid? RetryFrom { get; init; }

    public static TestOptions Parse(string[] args)
    {
        var options = new Dictionary<string, string>();
        var ids = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            if (flag is not ("--list" or "--project" or "--case" or "--repeat" or "--suite-timeout-seconds"
                    or "--junit" or "--plan" or "--expect-plan" or "--retry-from"))
                throw new TestError(Reason.InvalidArguments, $"Unknown option {flag}. See cluewren test --help.");
            if (options.ContainsKey(flag))
                throw new TestError(Reason.InvalidArguments, $"Give {flag} only once.");
            if (flag is "--list" or "--plan")
                options[flag] = "";
            else
            {
                TestError.Require(++i < args.Length && !string.IsNullOrWhiteSpace(args[i]) &&
                    !args[i].StartsWith("--", StringComparison.Ordinal), Reason.InvalidArguments, $"{flag} is missing its value.");
                if (flag == "--case")
                {
                    TestError.Require(TestSuite.Id(args[i]), Reason.InvalidArguments, "Invalid case ID.");
                    TestError.Require(ids.Count < TestSuite.MaxAttempts && !ids.Contains(args[i]),
                        Reason.InvalidArguments, "Specify up to 100 distinct case IDs.");
                    ids.Add(args[i]);
                }
                else options[flag] = args[i];
            }
        }
        int? Number(string flag, int min, int max)
        {
            if (!options.TryGetValue(flag, out string? value))
                return null;
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                && number >= min && number <= max)
                return number;
            throw new TestError(Reason.InvalidArguments, $"{flag} requires an integer from {min} to {max}.");
        }
        bool list = options.ContainsKey("--list");
        TestError.Require(!list || (ids.Count == 0 && options.Keys.All(k => k is "--list" or "--project")), Reason.InvalidArguments,
            "--list accepts only --project.");
        Guid? retry = null;
        if (options.TryGetValue("--retry-from", out var source))
        {
            if (ids.Count != 0 || source.Length != 36 || !Guid.TryParseExact(source, "D", out var id) || id == Guid.Empty)
                throw new TestError(Reason.InvalidArguments, "Use --retry-from with one run ID and omit --case.");
            retry = id;
        }
        bool plan = options.ContainsKey("--plan");
        var expected = options.GetValueOrDefault("--expect-plan");
        TestError.Require(!plan || (expected == null && !options.ContainsKey("--junit")), Reason.InvalidArguments,
            "--plan cannot be combined with --junit or --expect-plan.");
        TestError.Require(expected == null || (expected.Length == 64 && expected.All(char.IsAsciiHexDigitLower)),
            Reason.InvalidArguments, "Use the lowercase planSha256 value from test --plan.");
        return new(options.GetValueOrDefault("--project", Environment.CurrentDirectory), list, ids,
            Number("--repeat", 1, 100) ?? 1, Number("--suite-timeout-seconds", 600, 86400),
            options.GetValueOrDefault("--junit"), plan, expected) { RetryFrom = retry };
    }
}

// Cleanup can extend past the deadline. Publish the stop reason before waking any waiters.
public sealed class SuiteCancellation : IDisposable
{
    readonly CancellationTokenSource _stop = new(), _expired = new();
    readonly CancellationTokenRegistration _interrupt, _timeout;
    int _claimed;

    public SuiteCancellation(CancellationToken interrupt, CancellationToken timeout, long deadline)
    {
        _timeout = timeout.Register(() => Stop(true));
        _interrupt = interrupt.Register(() => Stop(timeout.IsCancellationRequested || Environment.TickCount64 >= deadline));
    }

    void Stop(bool expired)
    {
        if (Interlocked.Exchange(ref _claimed, 1) != 0) return;
        if (expired) _expired.Cancel();
        _stop.Cancel();
    }

    public CancellationToken Token => _stop.Token;
    public CancellationToken Expiration => _expired.Token;
    public bool IsCancellationRequested => _stop.IsCancellationRequested;

    public void Dispose()
    {
        _interrupt.Dispose();
        _timeout.Dispose();
        _stop.Dispose();
        _expired.Dispose();
    }
}

public static class TestCommand
{
    public static async Task<int> Run(string[] args, TextWriter output, TextWriter error, CancellationToken cancellation,
        Func<string, Guid, CancellationToken, Task<ITestEditor>>? connect = null)
    {
        try
        {
            var options = TestOptions.Parse(args);
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new TestError(Reason.UnsupportedPlatform, "Tests require Windows 11 x64.");
            using var project = new LocalFolder(options.Project);
            using var junit = options.Junit == null ? null : new JunitOutput(options.Junit, project);
            return await Execute(options, project, junit, output, error, cancellation, connect ?? UnityTestEditor.Connect);
        }
        catch (Exception e)
        {
            TryWrite(error, e is TestError known ? known.Message : "invalid_path: Could not open the project or report directory.");
            return 2;
        }
    }

    static bool TryWrite(TextWriter writer, string line)
    {
        try
        {
            writer.WriteLine(line);
            writer.Flush();
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    static async Task<int> Execute(TestOptions options, LocalFolder project, JunitOutput? junit, TextWriter output,
        TextWriter error, CancellationToken cancellation, Func<string, Guid, CancellationToken, Task<ITestEditor>> connect)
    {
        TestJournal? journal = null;
        LocalFolder? aggregate = null;
        Reason? fatal = null, cleanup = null;
        CancellationToken suiteDeadline = default;
        var ioFailure = Reason.OutputError;
        var interrupted = false;
        var stopReason = Reason.None;
        try
        {
            var files = new SuiteFiles(project);
            if (options.List)
            {
                foreach (var test in files.Suite.Cases)
                    TestError.Require(TryWrite(output, test.Id), Reason.OutputError);
                return 0;
            }
            var cases = options.RetryFrom is { } run ? RetrySelection.Read(project, run, files) : options.CaseIds;
            var plan = files.Suite.SelectCases(cases, options.Repeat, options.Timeout);
            var preview = plan.Preview(files);
            if (options.Plan)
            {
                TestError.Require(TryWrite(output, JsonSerializer.Serialize(preview, TestJson.Format)), Reason.OutputError);
                return 0;
            }
            TestError.Require(options.ExpectedPlan == null || preview.PlanSha256 == options.ExpectedPlan,
                Reason.InvalidSuite, "The test inputs or execution settings changed. Check test --plan again.");
            long deadline = Environment.TickCount64 + plan.Seconds * 1000L;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(plan.Seconds));
            using var suite = new SuiteCancellation(cancellation, budget.Token, deadline);
            suiteDeadline = suite.Expiration;
            using var home = new LocalFolder(project.Child(".cluewren", true));
            if (!File.Exists(Path.Combine(home.Root, ".gitignore")))
            {
                try
                {
                    using var ignore = home.Create(".gitignore");
                    ignore.Write("*\n"u8);
                }
                catch (IOException e) when ((e.HResult & 0xffff) is 80 or 183 && File.Exists(Path.Combine(home.Root, ".gitignore")))
                {
                    // Another command created the project-local ignore file first.
                }
            }
            using var runs = new LocalFolder(home.Child("runs", true));
            LocalFolder.Full(Path.Combine(runs.Root, new string('f', 36), new string('f', 32) + ".tmp"));
            TestChild.RetireLeftovers(runs);
            var id = Guid.NewGuid();
            aggregate = runs.NewDirectory(id);
            journal = new TestJournal(plan, files, preview.PlanSha256, project.Root, id, aggregate)
            {
                RetryFrom = options.RetryFrom,
                JunitStatus = junit == null ? "notRequested" : "pending",
            };
            TestError.Require(TryWrite(output, $"CLUEWREN_RUN_ID={id:D}"), Reason.OutputError);
            journal.SaveCheckpoint();

            ioFailure = Reason.ConnectionError;
            using var access = CancellationTokenSource.CreateLinkedTokenSource(suite.Token);
            access.CancelAfter(TimeSpan.FromSeconds(60));
            ITestEditor editor;
            try { editor = await connect(project.Root, id, access.Token); }
            catch (OperationCanceledException) when (!suite.IsCancellationRequested)
            {
                throw new TestError(Reason.EditorNotFound, "Use a plugin build with regression support and start Unity with -CluewrenConnect -CluewrenRegression.");
            }
            try
            {
                try { journal.Baseline = await editor.Initialize(access.Token, suite.Token); }
                catch (OperationCanceledException) when (!suite.IsCancellationRequested)
                {
                    throw new TestError(Reason.PreparationTimeout);
                }
                ioFailure = Reason.OutputError;
                var runner = new TrialRunner(editor, journal.Baseline, project.Root, junit?.Directory, files);
                int index = 0;
                foreach (var entry in journal.Trials)
                {
                    suite.Token.ThrowIfCancellationRequested();
                    TestError.Require(!editor.Lost.IsCancellationRequested, Reason.ConnectionError);
                    TestError.Require(deadline - Environment.TickCount64 >= (entry.Attempt.Test.Budget + 60) * 1000L,
                        Reason.SuiteTimeout);
                    using var folder = runs.NewDirectory(entry.Attempt.Id);
                    entry.Begin();
                    journal.SaveCheckpoint();
                    var execution = await runner.Run(entry.Attempt, folder, ++index, suite.Token, suiteDeadline);
                    entry.Complete(execution);
                    journal.SaveCheckpoint();
                    if (execution.Detail is { } detail && !TryWrite(error, $"{entry.Attempt.Test.Id}: {detail}"))
                        journal.AddError(Reason.OutputError);
                    if (entry.Diagnostics is { } log && !TryWrite(error, $"See {log} for {entry.Attempt.Test.Id}."))
                        journal.AddError(Reason.OutputError);
                    if (!TryWrite(output,
                        $"{entry.Attempt.Test.Id} #{entry.Attempt.Number} {Results.Name(entry.Verdict)} ({entry.Reason.Code()})"))
                        journal.AddError(Reason.OutputError);
                    if (execution.Result.Stop)
                    {
                        stopReason = execution.Result.Primary;
                        break;
                    }
                }
            }
            finally
            {
                try { await editor.DisposeAsync(); }
                catch (Exception e)
                {
                    cleanup = e is TestError problem ? problem.Reason : Reason.CleanupError;
                    TryWrite(error, $"{cleanup.Value.Code()}: Editor shutdown failed.");
                }
            }
            if ((!suite.IsCancellationRequested && Environment.TickCount64 >= deadline) || suiteDeadline.IsCancellationRequested)
                throw new TestError(Reason.SuiteTimeout);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested && !suiteDeadline.IsCancellationRequested)
        {
            interrupted = true;
        }
        catch (Exception e)
        {
            fatal = e switch
            {
                TestError known => known.Reason,
                OperationCanceledException => Reason.SuiteTimeout,
                IOException or UnauthorizedAccessException => ioFailure,
                _ => Reason.ProtocolError,
            };
            TryWrite(error, e is TestError problem ? problem.Message : fatal.Value.Code());
        }

        interrupted |= cancellation.IsCancellationRequested;
        try
        {
            if (journal != null)
            {
                journal.Interrupted = interrupted;
                if (fatal.HasValue)
                    journal.AddError(fatal.Value);
                if (cleanup.HasValue)
                    journal.AddError(cleanup.Value);
                foreach (var entry in journal.Trials)
                {
                    if (entry.Verdict == Verdict.Running)
                    {
                        var failed = new TrialResult();
                        failed.Record(fatal ?? (interrupted ? Reason.Cancelled : Reason.Interrupted));
                        entry.Complete(new(failed, [], 0, null, null));
                    }
                    entry.NotRun(fatal ?? (interrupted ? Reason.Cancelled :
                        stopReason != Reason.None ? stopReason : cleanup ?? Reason.Interrupted));
                }
                if (!TryWrite(output, string.Join(" ", journal.Counts.Select(c => $"{c.Key}={c.Value}"))) ||
                    (journal.Inconsistent.Length > 0 && !TryWrite(output, "Mixed results for " + string.Join(", ", journal.Inconsistent))))
                {
                    journal.AddError(Reason.OutputError);
                    TryWrite(error, "output_error: Cannot write the run summary.");
                }
                try { journal.SaveCheckpoint(); }
                catch (TestError)
                {
                    journal.AddError(Reason.OutputError);
                    TryWrite(error, "output_error: Cannot save intermediate results.");
                }
            }
            if (junit != null)
            {
                try
                {
                    junit.Publish(journal, journal == null ? fatal : null);
                    if (journal != null)
                        journal.JunitStatus = "written";
                }
                catch (Exception)
                {
                    TryWrite(error, "output_error: Cannot publish JUnit XML.");
                    if (journal != null)
                    {
                        journal.JunitStatus = "failed";
                        journal.AddError(Reason.OutputError);
                    }
                }
            }
            if (journal == null)
                return 2;
            try { journal.Save(complete: true); }
            catch (TestError)
            {
                TryWrite(error, "output_error: Cannot finalize results.json. Disregard any XML from this run.");
                return 2;
            }
            return journal.Exit;
        }
        finally { aggregate?.Dispose(); }
    }
}
