using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Cluewren.Mcp;
using Cluewren.Regression;

namespace Cluewren.Tests;

sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute(bool windows11X64 = false) => Skip = SkipReason(windows11X64);

    internal static string? SkipReason(bool windows11X64)
    {
        if (!OperatingSystem.IsWindows()) return "Requires Windows.";
        if (windows11X64 && (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64))
            return "The test command requires Windows 11 x64.";
        return null;
    }
}

sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute(bool windows11X64 = false) => Skip = WindowsFactAttribute.SkipReason(windows11X64);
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

    [Theory]
    [InlineData("\"initial\":", "\"budget\":900,\"initial\":")]
    [InlineData("\"initial\":", "\"items\":null,\"initial\":")]
    [InlineData("\"cases\":", "\"other\":null,\"cases\":")]
    [InlineData("\"cases\":", "\"cases\":[],\"case\\u0073\":")]
    [InlineData("\"cases\":", "\"Cases\":")]
    [InlineData("\"stateless\"", "\"normal\"")]
    [InlineData("\"open\"", "\"exit\"")]
    [InlineData("\"open\"", "null")]
    [InlineData("\"open\"", "\"com1\"")]
    [InlineData("\"open\"", "\"two--words\"")]
    [InlineData("\"open\"", "\"escape\\n\"")]
    [InlineData("\"ready\"", "null")]
    [InlineData("45", "45.0")]
    [InlineData("45", "45e0")]
    [InlineData("45", "0")]
    [InlineData("45", "301")]
    [InlineData("45", "\"45\"")]
    [InlineData("45", "/* a comment */ 45")]
    [InlineData("\"exit\"}", "\"exit\",}")]
    [InlineData("\"initial\":\"ready\",", "")]
    public void Invalid_input_is_rejected_before_connecting(string from, string to)
    {
        var error = Assert.Throws<TestError>(() => Parse(Manifest.Replace(from, to)));
        Assert.Equal(Reason.InvalidSuite, error.Reason);
    }

    [Fact]
    public void Every_case_is_checked_before_selection()
    {
        var suite = Parse(Manifest);
        Assert.Throws<TestError>(() => Parse(Manifest.Replace(PlaytestRun.KitVersion, "old")));
        Assert.Throws<TestError>(() => Parse(Manifest + " {}"));
        Assert.Throws<TestError>(() => Parse("\uFEFF" + Manifest));
        var invalid = suite with { Cases = [suite.Cases[0], suite.Cases[0]] };
        Assert.Throws<TestError>(() => Parse(JsonSerializer.Serialize(invalid, TestJson.Format)));
        Assert.Throws<TestError>(() => Parse(JsonSerializer.Serialize(suite with { Cases = [] }, TestJson.Format)));
        Assert.Throws<TestError>(() => Parse(JsonSerializer.Serialize(suite with { Cases = [null!] }, TestJson.Format)));
        Assert.False(TestSuite.Id(new string('a', 49)));
        Assert.True(TestSuite.Id(new string('a', 48)));
    }

    [Fact]
    public void Budget_includes_recovery_for_every_attempt_and_a_final_reserve()
    {
        var suite = Parse(Manifest);
        Assert.Equal(4210, suite.Select(null, 10, null).Seconds);
        Assert.Throws<TestError>(() => suite.Select("chest", 10, 4209));
        Assert.Throws<TestError>(() => suite.Select("Chest", 1, null));
        var both = suite with { Cases = [suite.Cases[0], suite.Cases[0] with { Id = "door" }] };
        var attempts = both.Select(null, 2, null).Attempts;
        Assert.Equal(["chest1", "door1", "chest2", "door2"], attempts.Select(a => a.Test.Id + a.Number));
        Assert.Equal(4, attempts.DistinctBy(a => a.Id).Count());
        Assert.Throws<TestError>(() => both.Select(null, 51, null));
        var selected = both.SelectCases(["door", "chest"], 2, null).Attempts;
        Assert.Equal(["door1", "chest1", "door2", "chest2"], selected.Select(a => a.Test.Id + a.Number));
        Assert.Equal(4, selected.DistinctBy(a => a.Id).Count());
        Assert.Throws<TestError>(() => both.SelectCases(["chest", "chest"], 1, null));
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

    [WindowsFact]
    public void An_open_empty_directory_cannot_be_replaced_until_the_snapshot_releases_it()
    {
        var original = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        var moved = Path.Combine(_root, "moved");
        using (var folder = new LocalFolder(_root))
        {
            Assert.Equal(original, folder.Child("empty"));
            Assert.Equal(original, folder.Child("empty"));
            Assert.ThrowsAny<IOException>(() => Directory.Move(original, moved));
        }
        Directory.Move(original, moved);
    }

    [WindowsFact]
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
        Assert.Throws<NotSupportedException>(() => hashes["suite.json"] = null);
    }

    [WindowsFact]
    public void An_optional_library_cannot_conceal_invalid_input()
    {
        var harness = Fixture();
        using var root = new LocalFolder(_root);
        var lib = Path.Combine(Path.GetDirectoryName(harness)!, "lib.cs.txt");
        foreach (byte[] bytes in new byte[][] { [0xff], [0xef, 0xbb, 0xbf, 97], new byte[1048577] })
        {
            File.WriteAllBytes(lib, bytes);
            Assert.Equal(Reason.InvalidSuite, Assert.Throws<TestError>(() => new SuiteFiles(root)).Reason);
        }
        File.Delete(lib);
        File.Move(harness, Path.Combine(Path.GetDirectoryName(harness)!, "HARNESS.cs.txt"));
        Assert.Equal(Reason.InvalidPath, Assert.Throws<TestError>(() => new SuiteFiles(root)).Reason);
    }

    [WindowsTheory]
    [InlineData(@"C:\dir\..\test")]
    [InlineData(@"C:\data.\test")]
    [InlineData(@"C:\local\con.xml")]
    [InlineData(@"C:\local\foo:stream")]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\?\C:\foo")]
    public void Noncanonical_paths_are_not_followed(string path) =>
        Assert.Equal(Reason.InvalidPath, Assert.Throws<TestError>(() => LocalFolder.Full(path)).Reason);

    [Fact]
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

    [Theory]
    [InlineData(Reason.GateError)]
    [InlineData(Reason.ConnectionError)]
    public void Expiration_at_the_observation_boundary_is_inconclusive(Reason reason)
    {
        Assert.Null(Results.Timeout(99, 100, 100, reason));
        Assert.Equal(Reason.ScenarioTimeout, Results.Timeout(100, 100, 100, reason));
        Assert.Equal(Reason.ScenarioTimeout, Results.Timeout(110, 100, 105, reason));
        Assert.Equal(reason, Results.Timeout(110, 100, 99, reason));
    }
}
