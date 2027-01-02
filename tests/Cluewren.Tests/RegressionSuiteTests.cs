using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Cluewren.Kit;
using Cluewren.Mcp;
using Cluewren.Regression;

namespace Cluewren.Tests;

sealed class RequiresWindowsAttribute(bool windows11X64 = false) : SkipConditionAttribute
{
    public override string? GetSkipReason()
    {
        if (!OperatingSystem.IsWindows()) return "Requires Windows.";
        if (windows11X64 && (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64))
            return "The test command requires Windows 11 x64.";
        return null;
    }
}

public sealed class RegressionSuiteTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("cw-tests-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    internal static string Manifest => """
        {"schemaVersion":1,"kitVersion":"VERSION","profile":"stateless","cases":[
            {"id":"chest","timeoutSeconds":45,"initial":"ready","preconditions":["open"],"expectation":"exit"}
        ]}
        """.Replace("VERSION", PlaytestRun.KitVersion);

    static TestSuite Parse(string json) => TestSuite.Parse(Encoding.UTF8.GetBytes(json));

    [Test]
    [Arguments("\"initial\":", "\"budget\":900,\"initial\":")]
    [Arguments("\"initial\":", "\"items\":null,\"initial\":")]
    [Arguments("\"cases\":", "\"other\":null,\"cases\":")]
    [Arguments("\"cases\":", "\"cases\":[],\"case\\u0073\":")]
    [Arguments("\"cases\":", "\"Cases\":")]
    [Arguments("\"stateless\"", "\"normal\"")]
    [Arguments("\"open\"", "\"exit\"")]
    [Arguments("\"open\"", "null")]
    [Arguments("\"open\"", "\"com1\"")]
    [Arguments("\"open\"", "\"two--words\"")]
    [Arguments("\"open\"", "\"escape\\n\"")]
    [Arguments("\"ready\"", "null")]
    [Arguments("45", "45.0")]
    [Arguments("45", "45e0")]
    [Arguments("45", "0")]
    [Arguments("45", "301")]
    [Arguments("45", "\"45\"")]
    [Arguments("45", "/* a comment */ 45")]
    [Arguments("\"exit\"}", "\"exit\",}")]
    [Arguments("\"initial\":\"ready\",", "")]
    public void Invalid_input_is_rejected_before_connecting(string from, string to)
    {
        var error = Assert.ThrowsExactly<TestError>(() => Parse(Manifest.Replace(from, to)));
        Assert.Equal(Reason.InvalidSuite, error.Reason);
    }

    [Test]
    [Arguments("\"initial\":", "\"budget\":900,\"initial\":", "$.cases[0].budget")]
    [Arguments("45", "\"45\"", "$.cases[0].timeoutSeconds")]
    [Arguments("\"ready\"", "null", "$.cases[0].initial")]
    [Arguments("\"initial\":\"ready\",", "\"initial\":\"ready\",\"initial\":\"ready\",", "initial")]
    [Arguments("\"initial\":\"ready\",", "", "$.cases[0] has no initial")]
    [Arguments("\"profile\":\"stateless\",", "", "has no profile")]
    [Arguments("\"chest\"", "\"Chest\"", "device name, in id.")]
    [Arguments("\"ready\"", "\"two--words\"", "in initial.")]
    [Arguments("\"open\"", "\"com1\"", "in preconditions[0].")]
    [Arguments("\"exit\"", "\"escape\\n\"", "in expectation.")]
    [Arguments("\"open\"", "\"exit\"", "Case 1: exit is used twice")]
    [Arguments("45", "301", "Case 1: timeoutSeconds must be 1 to 300.")]
    public void Invalid_input_is_named(string from, string to, string named) =>
        Assert.Contains(named, Assert.ThrowsExactly<TestError>(() => Parse(Manifest.Replace(from, to))).Detail);

    [Test]
    public void Every_case_is_checked_before_selection()
    {
        var suite = Parse(Manifest);
        Assert.ThrowsExactly<TestError>(() => Parse(Manifest.Replace(PlaytestRun.KitVersion, "old")));
        Assert.ThrowsExactly<TestError>(() => Parse(Manifest + " {}"));
        Assert.ThrowsExactly<TestError>(() => Parse("\uFEFF" + Manifest));
        var invalid = suite with { Cases = [suite.Cases[0], suite.Cases[0]] };
        Assert.Contains("Case 2: an earlier case has the id chest too",
            Assert.ThrowsExactly<TestError>(() => Parse(JsonSerializer.Serialize(invalid, TestJson.Format))).Detail);
        Assert.ThrowsExactly<TestError>(() => Parse(JsonSerializer.Serialize(suite with { Cases = [] }, TestJson.Format)));
        Assert.ThrowsExactly<TestError>(() => Parse(JsonSerializer.Serialize(suite with { Cases = [null!] }, TestJson.Format)));
        Assert.False(TestSuite.Id(new string('a', 49)));
        Assert.True(TestSuite.Id(new string('a', 48)));
    }

    [Test]
    public void Budget_includes_recovery_for_every_attempt_and_a_final_reserve()
    {
        var suite = Parse(Manifest);
        Assert.Equal(4210, suite.Select(null, 10, null).Seconds);
        Assert.ThrowsExactly<TestError>(() => suite.Select("chest", 10, 4209));
        Assert.ThrowsExactly<TestError>(() => suite.Select("Chest", 1, null));
        var both = suite with { Cases = [suite.Cases[0], suite.Cases[0] with { Id = "door" }] };
        var attempts = both.Select(null, 2, null).Attempts;
        Assert.Equal(["chest1", "door1", "chest2", "door2"], attempts.Select(a => a.Test.Id + a.Number));
        Assert.Equal(4, attempts.DistinctBy(a => a.Id).Count());
        Assert.ThrowsExactly<TestError>(() => both.Select(null, 51, null));
        var selected = both.SelectCases(["door", "chest"], 2, null).Attempts;
        Assert.Equal(["door1", "chest1", "door2", "chest2"], selected.Select(a => a.Test.Id + a.Number));
        Assert.Equal(4, selected.DistinctBy(a => a.Id).Count());
        Assert.ThrowsExactly<TestError>(() => both.SelectCases(["chest", "chest"], 1, null));
        Assert.Equal(100, both.SelectCases(["chest", "door"], 50, null).Attempts.Length);
    }

    string Fixture()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "CluewrenTests", "chest"));
        File.WriteAllText(Path.Combine(folder.Parent!.FullName, "suite.json"), Manifest);
        var harness = Path.Combine(folder.FullName, "harness.cs.txt");
        File.WriteAllText(harness, "a\r\nb\n");
        return harness;
    }

    [Test, RequiresWindows]
    public void An_open_empty_directory_cannot_be_replaced_until_the_snapshot_releases_it()
    {
        var original = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        var moved = Path.Combine(_root, "moved");
        using (var folder = new LocalFolder(_root))
        {
            Assert.Equal(original, folder.Child("empty"));
            Assert.Equal(original, folder.Child("empty"));
            Assert.Throws<IOException>(() => Directory.Move(original, moved));
        }
        Directory.Move(original, moved);
    }

    [Test, RequiresWindows]
    public void Each_checkpoint_reflects_the_latest_attempts_and_suite_state()
    {
        Fixture();
        using var project = new LocalFolder(_root);
        using var directory = new LocalFolder(project.Child("run", true));
        var files = new SuiteFiles(project);
        var plan = files.Suite.Select(null, 4, null);
        var journal = new TestJournal(plan, files, new string('a', 64), _root, Guid.NewGuid(), directory);

        void Check(bool complete = false)
        {
            if (complete) journal.Save(complete: true);
            else journal.SaveCheckpoint();
            using var report = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.Root, "results.json")));
            var root = report.RootElement;
            Assert.Equal(complete, root.GetProperty("complete").GetBoolean());
            Assert.Equal(journal.Id, root.GetProperty("runId").GetGuid());
            Assert.Equal(JsonSerializer.Serialize(journal.Trials.Select(t => t.Report()), TestJson.Format),
                root.GetProperty("attempts").GetRawText());
            Assert.Equal(JsonSerializer.Serialize(journal.Counts), root.GetProperty("counts").GetRawText());
            Assert.Equal(JsonSerializer.Serialize(journal.Inconsistent), root.GetProperty("inconsistentCases").GetRawText());
            Assert.Equal(JsonSerializer.Serialize(journal.Errors.Select(e => e.Code())), root.GetProperty("suiteErrors").GetRawText());
            Assert.Equal(journal.Interrupted, root.GetProperty("interrupted").GetBoolean());
            Assert.Equal(journal.JunitStatus, root.GetProperty("junit").GetString());
            Assert.Equal(complete ? journal.Exit : (int?)null, root.GetProperty("exitCode").Deserialize<int?>());
        }

        Check();
        var first = journal.Trials[0];
        first.Begin();
        Check();
        var result = new TrialResult();
        result.Record(Reason.Mismatch);
        ItemEvidence item = new(new("ready", "met", 1, null), null);
        var execution = new TrialExecution(result, [item], 1, "Scene", null, "line 1\n\"second\" <&>");
        first.Complete(execution);
        Check();
        first.Complete(execution with { Seconds = 2, Detail = "updated", Evidence = [] });
        Check();
        var passed = new TrialResult();
        passed.Record(Reason.Satisfied);
        journal.Trials[1].Complete(new(passed, [item], 3, null, new(0, 0, 0, true)));
        journal.Trials[2].Begin();
        Check();
        journal.Trials[2].Complete(execution with { Detail = new string('x', 256_000) });
        journal.Trials[3].NotRun(Reason.SuiteTimeout);
        journal.Interrupted = true;
        Check();
        journal.AddError(Reason.OutputError);
        journal.JunitStatus = "failed";
        Check();
        Check(complete: true);
    }

    [Test, RequiresWindows]
    public void A_failed_checkpoint_keeps_the_previous_report_and_a_full_save_reads_the_current_evidence()
    {
        Fixture();
        using var project = new LocalFolder(_root);
        using var directory = new LocalFolder(project.Child("run", true));
        var files = new SuiteFiles(project);
        var plan = files.Suite.Select(null, 2, null);
        var journal = new TestJournal(plan, files, new string('a', 64), _root, Guid.NewGuid(), directory);
        var path = Path.Combine(directory.Root, "results.json");
        var result = new TrialResult();
        result.Record(Reason.Satisfied);
        var sample = new TestSample(plan.Attempts[0].Id, 1, null, null, null,
            new() { ["score"] = JsonSerializer.SerializeToElement(1) }, new());
        ItemEvidence item = new(new("ready", "met", 1, null), sample);
        journal.Trials[0].Complete(new(result, [item], 1, "Scene", null));
        journal.SaveCheckpoint();
        var previous = File.ReadAllBytes(path);
        journal.Trials[1].Complete(new(result, [], double.NaN, null, null));
        var error = Assert.ThrowsExactly<TestError>(() => journal.SaveCheckpoint());
        Assert.Equal(Reason.OutputError, error.Reason);
        Assert.Equal(previous, File.ReadAllBytes(path));
        Assert.Empty(Directory.EnumerateFiles(directory.Root, "*.tmp"));

        journal.Trials[1].Complete(new(result, [], 2, null, null));
        journal.SaveCheckpoint();
        void Check(int score)
        {
            using var report = JsonDocument.Parse(File.ReadAllBytes(path));
            var attempts = report.RootElement.GetProperty("attempts");
            Assert.Equal(2, attempts[1].GetProperty("seconds").GetInt32());
            var saved = attempts[0].GetProperty("items")[0].GetProperty("sample");
            Assert.Equal(score, saved.GetProperty("values").GetProperty("score").GetInt32());
        }
        Check(1);
        sample.Values["score"] = JsonSerializer.SerializeToElement(2);
        journal.Save();
        Check(2);
        sample.Values["score"] = JsonSerializer.SerializeToElement(3);
        journal.Save(complete: true);
        Check(3);
    }

    [Test, RequiresWindows]
    public void Snapshot_preserves_bytes_and_the_absence_of_a_library()
    {
        var harness = Fixture();
        using var root = new LocalFolder(_root);
        var snapshot = new SuiteFiles(root);
        File.WriteAllText(harness, "changed");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(harness)!, "lib.cs.txt"), "new");
        using var run = new LocalFolder(root.Child("attempt", true));
        snapshot.CopyTo("chest", run);
        Assert.Equal("a\r\nb\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(run.Root, "harness.cs")));
        Assert.False(File.Exists(Path.Combine(run.Root, "lib.cs")));
        Assert.Null(snapshot.Hashes["chest/lib.cs.txt"]);
        Assert.Equal(64, snapshot.Hashes["chest/harness.cs.txt"]!.Length);
        Assert.Same(snapshot.Hashes, snapshot.Hashes);
        var hashes = Assert.IsAssignableFrom<IDictionary<string, string?>>(snapshot.Hashes);
        Assert.ThrowsExactly<NotSupportedException>(() => hashes["suite.json"] = null);
    }

    [Test, RequiresWindows]
    public void An_optional_library_cannot_conceal_invalid_input()
    {
        var harness = Fixture();
        using var root = new LocalFolder(_root);
        var lib = Path.Combine(Path.GetDirectoryName(harness)!, "lib.cs.txt");
        foreach (byte[] bytes in new byte[][] { [0xff], [0xef, 0xbb, 0xbf, 97], new byte[1048577] })
        {
            File.WriteAllBytes(lib, bytes);
            var error = Assert.ThrowsExactly<TestError>(() => new SuiteFiles(root));
            Assert.Equal(Reason.InvalidSuite, error.Reason);
            Assert.Contains("chest/lib.cs.txt", error.Detail);
        }
        File.Delete(lib);
        File.Move(harness, Path.Combine(Path.GetDirectoryName(harness)!, "HARNESS.cs.txt"));
        Assert.Equal(Reason.InvalidPath, Assert.ThrowsExactly<TestError>(() => new SuiteFiles(root)).Reason);
    }

    [Test, RequiresWindows]
    public void Test_files_over_the_total_are_refused_with_the_file_that_passed_it()
    {
        File.Delete(Fixture());
        var tests = Path.Combine(_root, "CluewrenTests");
        var suite = Parse(Manifest);
        var cases = Enumerable.Range(1, 16).Select(n => suite.Cases[0] with { Id = $"case-{n}" }).ToArray();
        File.WriteAllBytes(Path.Combine(tests, "suite.json"), JsonSerializer.SerializeToUtf8Bytes(suite with { Cases = cases }, TestJson.Format));
        foreach (var test in cases)
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(tests, test.Id)).FullName, "harness.cs.txt"), new byte[1 << 20]);
        using var root = new LocalFolder(_root);
        var error = Assert.ThrowsExactly<TestError>(() => new SuiteFiles(root));
        Assert.Equal(Reason.InvalidSuite, error.Reason);
        Assert.Equal("The test files have more than 16 MiB in total, counted up to case-16/harness.cs.txt.", error.Detail);
    }

    [Test, RequiresWindows]
    [Arguments(@"C:\dir\..\test")]
    [Arguments(@"C:\data.\test")]
    [Arguments(@"C:\local\con.xml")]
    [Arguments(@"C:\local\foo:stream")]
    [Arguments(@"\\server\share")]
    [Arguments(@"\\?\C:\foo")]
    public void Noncanonical_paths_are_not_followed(string path) =>
        Assert.Equal(Reason.InvalidPath, Assert.ThrowsExactly<TestError>(() => LocalFolder.Full(path)).Reason);

    [Test]
    public void Empty_or_partial_execution_and_prior_errors_cannot_turn_green()
    {
        Assert.Equal(2, Results.Exit([], false, false));
        Assert.Equal(2, Results.Exit([Verdict.Passed, Verdict.NotRun], false, false));
        Assert.Equal(2, Results.Exit([Verdict.Running], true, false));
        Assert.Equal(2, Results.Exit([Verdict.Error, Verdict.Cancelled], true, false));
        Assert.Equal(2, Results.Exit([Verdict.Passed], true, true));
        Assert.Equal(130, Results.Exit([Verdict.Failed, Verdict.NotRun], true, false));
        Assert.Equal(1, Results.Exit([Verdict.Failed, Verdict.Passed, Verdict.Inconclusive], false, false));
        Assert.Equal(3, Results.Exit([Verdict.Inconclusive, Verdict.Passed], false, false));
        Assert.Equal(0, Results.Exit([Verdict.Passed], false, false));
        var result = new TrialResult();
        result.Record(Reason.Mismatch);
        result.Record(Reason.Cancelled);
        Assert.Equal(Verdict.Failed, result.Verdict);
        result.Cleanup(new(1, 0, 0, true));
        Assert.Equal(Reason.ObservationError, result.Primary);
        Assert.Equal(Verdict.Error, result.Verdict);
        Assert.True(result.Stop);
        var recoverable = new TrialResult();
        recoverable.Record(Reason.CompileError);
        Assert.False(recoverable.Stop);
        result.Cleanup(new(0, 1, 0, true));
        Assert.True(result.Stop);
        Assert.Equal(Reason.TeardownError, result.Primary);
        recoverable.Cleanup(new(0, 1, 0, true));
        Assert.True(recoverable.Stop);
        Assert.Equal(Reason.TeardownError, recoverable.Primary);
        Assert.Contains(Reason.CompileError, recoverable.Reasons);
        Assert.Contains(Reason.Mismatch, result.Reasons);
    }

    [Test]
    [Arguments(Reason.GateError)]
    [Arguments(Reason.ConnectionError)]
    public void Expiration_at_the_observation_boundary_is_inconclusive(Reason reason)
    {
        Assert.Null(Results.Timeout(99, 100, 100, reason));
        Assert.Equal(Reason.ScenarioTimeout, Results.Timeout(100, 100, 100, reason));
        Assert.Equal(Reason.ScenarioTimeout, Results.Timeout(110, 100, 105, reason));
        Assert.Equal(reason, Results.Timeout(110, 100, 99, reason));
    }
}
