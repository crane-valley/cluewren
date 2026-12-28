using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Cluewren.Bridge;

namespace Cluewren.Regression;

public sealed record TestOptions(string Project, bool List, string? Case, int Repeat, int? Timeout, string? Junit)
{
    public static TestOptions Parse(string[] args)
    {
        var options = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            if (flag is not ("--list" or "--project" or "--case" or "--repeat" or "--suite-timeout-seconds" or "--junit")
                || options.ContainsKey(flag))
                throw new TestError(Reason.InvalidArguments, "Unknown or repeated option.");
            if (flag == "--list")
                options[flag] = "";
            else
            {
                TestError.Require(++i < args.Length && !string.IsNullOrWhiteSpace(args[i]) &&
                    !args[i].StartsWith("--", StringComparison.Ordinal), Reason.InvalidArguments, "Missing option value.");
                options[flag] = args[i];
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
        TestError.Require(!list || options.Keys.All(k => k is "--list" or "--project"), Reason.InvalidArguments,
            "--list accepts only --project.");
        var id = options.GetValueOrDefault("--case");
        TestError.Require(id == null || TestSuite.Id(id), Reason.InvalidArguments, "Invalid case ID.");
        return new(options.GetValueOrDefault("--project", Environment.CurrentDirectory), list, id,
            Number("--repeat", 1, 100) ?? 1, Number("--suite-timeout-seconds", 600, 86400), options.GetValueOrDefault("--junit"));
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
            error.WriteLine(e is TestError known ? known.Message : "invalid_path: Could not open the project or report directory.");
            return 2;
        }
    }

    [SupportedOSPlatform("windows")]
    static async Task<int> Execute(TestOptions options, LocalFolder project, JunitOutput? junit, TextWriter output,
        TextWriter error, CancellationToken cancellation, Func<string, Guid, CancellationToken, Task<ITestEditor>> connect)
    {
        TestJournal? journal = null;
        LocalFolder? aggregate = null;
        Reason? fatal = null;
        var interrupted = false;
        var stopReason = Reason.None;
        try
        {
            var files = new SuiteFiles(project);
            if (options.List)
            {
                foreach (var test in files.Suite.Cases)
                    output.WriteLine(test.Id);
                return 0;
            }
            var plan = files.Suite.Select(options.Case, options.Repeat, options.Timeout);
            using var suite = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            suite.CancelAfter(TimeSpan.FromSeconds(plan.Seconds));
            long deadline = Environment.TickCount64 + plan.Seconds * 1000L;
            using var home = new LocalFolder(project.Child(".cluewren", true));
            if (!File.Exists(Path.Combine(home.Root, ".gitignore")))
            {
                using var ignore = home.Create(".gitignore");
                ignore.Write("*\n"u8);
            }
            using var runs = new LocalFolder(home.Child("runs", true));
            LocalFolder.Full(Path.Combine(runs.Root, new string('f', 36), "work", "compiler.log"));
            TestChild.RetireLeftovers(runs);
            var id = Guid.NewGuid();
            aggregate = runs.NewDirectory(id);
            output.WriteLine($"CLUEWREN_RUN_ID={id:D}");
            output.Flush();
            journal = new TestJournal(plan, files, project.Root, id, aggregate)
            {
                JunitStatus = junit == null ? "notRequested" : "pending",
            };
            journal.Save();

            using var access = CancellationTokenSource.CreateLinkedTokenSource(suite.Token);
            access.CancelAfter(TimeSpan.FromSeconds(60));
            ITestEditor editor;
            try { editor = await connect(project.Root, id, access.Token); }
            catch (OperationCanceledException) when (!suite.IsCancellationRequested)
            {
                throw new TestError(Reason.EditorNotFound, "Use a plugin build with regression support and start Unity with -CluewrenConnect -CluewrenRegression.");
            }
            await using (editor)
            {
                journal.Baseline = await editor.Initialize(suite.Token);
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
                    journal.Save();
                    var execution = await runner.Run(entry.Attempt, folder, ++index, suite.Token);
                    entry.Complete(execution);
                    if (entry.Reason is Reason.CompileError or Reason.DescribeException)
                        error.WriteLine($"See .cluewren/runs/{entry.Attempt.Id:D}/work/compiler.log for {entry.Attempt.Test.Id}.");
                    output.WriteLine($"{entry.Attempt.Test.Id} #{entry.Attempt.Number} {Results.Name(entry.Verdict)} ({entry.Reason.Code()})");
                    journal.Save();
                    if (execution.Result.Stop)
                    {
                        stopReason = execution.Result.Primary;
                        break;
                    }
                }
            }
            if (Environment.TickCount64 >= deadline)
                throw new TestError(Reason.SuiteTimeout);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            interrupted = true;
        }
        catch (Exception e)
        {
            fatal = e switch
            {
                TestError known => known.Reason,
                OperationCanceledException => Reason.SuiteTimeout,
                IOException or UnauthorizedAccessException => Reason.OutputError,
                _ => Reason.ProtocolError,
            };
            error.WriteLine(e is TestError problem ? problem.Message : fatal.Value.Code());
        }

        interrupted |= cancellation.IsCancellationRequested;
        try
        {
            if (journal != null)
            {
                journal.Interrupted = interrupted;
                if (fatal.HasValue)
                    journal.Errors.Add(fatal.Value);
                foreach (var entry in journal.Trials)
                {
                    if (entry.Verdict == Verdict.Running)
                    {
                        var failed = new TrialResult();
                        failed.Record(fatal ?? Reason.Interrupted);
                        entry.Complete(new(failed, [], 0, null, null));
                    }
                    entry.NotRun(fatal ?? (interrupted ? Reason.Cancelled : stopReason));
                }
                try { journal.Save(); }
                catch (TestError)
                {
                    if (!journal.Errors.Contains(Reason.OutputError))
                        journal.Errors.Add(Reason.OutputError);
                    error.WriteLine("output_error: Cannot save intermediate results.");
                }
            }
            if (junit != null)
            {
                try
                {
                    junit.Publish(journal, fatal);
                    if (journal != null)
                        journal.JunitStatus = "written";
                }
                catch (Exception)
                {
                    error.WriteLine("output_error: Cannot publish JUnit XML.");
                    if (journal != null)
                    {
                        journal.JunitStatus = "failed";
                        journal.Errors.Add(Reason.OutputError);
                    }
                }
            }
            if (journal == null)
                return 2;
            output.WriteLine(string.Join(" ", journal.Counts.Select(c => $"{c.Key}={c.Value}")));
            if (journal.Inconsistent.Length > 0)
                output.WriteLine("Mixed results for " + string.Join(", ", journal.Inconsistent));
            try { journal.Save(complete: true); }
            catch (TestError)
            {
                error.WriteLine("output_error: Cannot finalize results.json. Disregard any XML from this run.");
                return 2;
            }
            return journal.Exit;
        }
        finally { aggregate?.Dispose(); }
    }
}
