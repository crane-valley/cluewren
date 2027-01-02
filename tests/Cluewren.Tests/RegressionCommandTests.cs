using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;
using Cluewren.Kit;
using Cluewren.Regression;

namespace Cluewren.Tests;

public sealed class RegressionCommandTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("cw-command-").FullName;
    string Project => Path.Combine(_root, "project");
    string Suite => Path.Combine(Project, "CluewrenTests", "suite.json");
    string Xml => Path.Combine(_root, "output", "report.xml");
    string Harness => Path.Combine(Project, "CluewrenTests", "chest", "harness.cs.txt");
    readonly StringWriter _output = new();
    readonly StringWriter _error = new();
    readonly FakeEditor _editor = new();

    public RegressionCommandTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Harness)!);
        Directory.CreateDirectory(Path.GetDirectoryName(Xml)!);
        File.WriteAllText(Suite, RegressionSuiteTests.Manifest);
        File.WriteAllText(Harness, RegressionChildTests.Source);
    }

    public void Dispose() => Directory.Delete(_root, true);

    Task<int> Invoke(params string[] flags) => InvokeWith(_editor, flags);

    Task<int> InvokeWith(FakeEditor editor, params string[] flags) => TestCommand.Run(["--project", Project, .. flags], _output, _error,
        editor.Cancel.Token, (_, _, access) =>
        {
            editor.ConnectionDeadline = access;
            editor.Connections++;
            return Task.FromResult<ITestEditor>(editor);
        });

    JsonElement Report()
    {
        var id = _output.ToString().Split(Environment.NewLine)[0].Split('=')[1];
        var path = Path.Combine(Project, ".cluewren", "runs", Guid.Parse(id).ToString(), "results.json");
        return JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(path));
    }

    [Test]
    [Arguments(true, false, false)]
    [Arguments(false, false, true)]
    [Arguments(true, true, true)]
    public void Cleanup_does_not_change_the_first_suite_stop(bool interruptFirst, bool alreadyLate, bool expectedTimeout)
    {
        using var cancel = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource();
        using var suite = new SuiteCancellation(cancel.Token, timeout.Token, alreadyLate ? long.MinValue : long.MaxValue);
        bool? atStop = null;
        using var observed = suite.Token.Register(() => atStop = suite.Expiration.IsCancellationRequested);
        (interruptFirst ? cancel : timeout).Cancel();
        Assert.True(suite.IsCancellationRequested);
        Assert.Equal(expectedTimeout, atStop);
        (interruptFirst ? timeout : cancel).Cancel();
        Assert.Equal(expectedTimeout, suite.Expiration.IsCancellationRequested);
    }

    [Test]
    [Arguments("--project duplicate")]
    [Arguments("--repeat 0")]
    [Arguments("--repeat 101")]
    [Arguments("--repeat 2 --repeat 3")]
    [Arguments("--case chest --case chest")]
    [Arguments("--case chest --repeat 2 --case chest")]
    [Arguments("--case chest --case Chest")]
    [Arguments("--case chest --case")]
    [Arguments("--case chest --case --plan")]
    [Arguments("--retry-from")]
    [Arguments("--retry-from ../results.json")]
    [Arguments("--retry-from 00000000-0000-0000-0000-000000000000")]
    [Arguments("--retry-from 00000000000000000000000000000001")]
    [Arguments("--case chest --retry-from 00000000-0000-0000-0000-000000000001")]
    [Arguments("--retry-from 00000000-0000-0000-0000-000000000001 --list")]
    [Arguments("--retry-from 00000000-0000-0000-0000-000000000001 --retry-from 00000000-0000-0000-0000-000000000002")]
    [Arguments("--list --case chest --case door")]
    [Arguments("--list --case chest")]
    [Arguments("--list --junit anything")]
    [Arguments("--list --plan")]
    [Arguments("--plan --plan")]
    [Arguments("--plan --junit anything")]
    [Arguments("--expect-plan")]
    [Arguments("--expect-plan abc")]
    [Arguments("--expect-plan 000000000000000000000000000000000000000000000000000000000000000G")]
    [Arguments("--plan --expect-plan 0000000000000000000000000000000000000000000000000000000000000000")]
    [Arguments("--suite-timeout-seconds 599")]
    [Arguments("--suite-timeout-seconds 86401")]
    [Arguments("--repeat 1e0")]
    [Arguments("--unsupported")]
    public async Task Invalid_commands_never_connect(string command)
    {
        Assert.Equal(2, await Invoke(command.Split(' ')));
        Assert.StartsWith("invalid_arguments:", _error.ToString());
        Assert.Equal(0, _editor.Connections);
        Assert.False(Directory.Exists(Path.Combine(Project, ".cluewren")));
    }

    [Test]
    [Arguments("--suite-timeout 900", "Unknown option --suite-timeout.")]
    [Arguments("--repeat 2 --repeat 3", "Give --repeat only once.")]
    [Arguments("--case chest --case --plan", "--case is missing its value.")]
    [Arguments("--junit", "--junit is missing its value.")]
    public void A_refused_option_is_named(string command, string why) =>
        Assert.StartsWith(why, Assert.ThrowsExactly<TestError>(() => TestOptions.Parse(command.Split(' '))).Detail);

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_relative_project_is_rejected_even_without_a_duplicate_option()
    {
        Assert.Equal(2, await TestCommand.Run(["--project", ".", "--list"], _output, _error, default));
        Assert.StartsWith("invalid_path:", _error.ToString());
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task An_unknown_case_is_rejected_before_connecting()
    {
        Assert.Equal(2, await Invoke("--case", "nobody"));
        Assert.StartsWith("invalid_suite:", _error.ToString());
        Assert.Equal(0, _editor.Connections);
        Assert.False(Directory.Exists(Path.Combine(Project, ".cluewren")));
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_missing_selection_does_not_run_the_other_requested_cases()
    {
        Assert.Equal(2, await Invoke("--case", "chest", "--case", "missing", "--junit", Xml));
        Assert.StartsWith("invalid_suite:", _error.ToString());
        Assert.Equal(0, _editor.Connections);
        Assert.False(Directory.Exists(Path.Combine(Project, ".cluewren")));
        Assert.Equal("invalid_suite", (string?)Assert.Single(XDocument.Load(Xml).Descendants("error")).Attribute("type"));
    }

    [Test]
    public async Task A_selection_cannot_exceed_the_attempt_limit()
    {
        var flags = Enumerable.Range(0, 101).SelectMany(i => new[] { "--case", $"case-{i}" }).ToArray();
        Assert.Equal(2, await Invoke(flags));
        Assert.StartsWith("invalid_arguments:", _error.ToString());
        Assert.Equal(0, _editor.Connections);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Listing_does_not_compile_or_start_a_run()
    {
        File.WriteAllText(Harness, "not C#");
        Assert.Equal(0, await Invoke("--list"));
        Assert.Equal("chest", _output.ToString().Trim());
        Assert.Equal(0, _editor.Connections);
        Assert.False(Directory.Exists(Path.Combine(Project, ".cluewren")));
    }

    async Task<JsonElement> Preview(params string[] flags)
    {
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await Invoke(["--plan", .. flags]));
        var result = JsonSerializer.Deserialize<JsonElement>(_output.ToString());
        _output.GetStringBuilder().Clear();
        return result;
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Plan_uses_the_selected_cases_and_budget_without_running_code()
    {
        File.WriteAllText(Harness, "private input, not C#");
        var plan = await Preview("--case", "chest", "--repeat", "2");
        Assert.Equal(1, plan.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("chest", Assert.Single(plan.GetProperty("caseIds").EnumerateArray()).GetString());
        Assert.Equal(2, plan.GetProperty("attemptCount").GetInt32());
        Assert.Equal(2, plan.GetProperty("repeat").GetInt32());
        Assert.Equal(1130, plan.GetProperty("suiteTimeoutSeconds").GetInt32());
        Assert.Matches("^[0-9a-f]{64}$", plan.GetProperty("planSha256").GetString());
        Assert.DoesNotContainSubstring("private", plan.GetRawText());
        Assert.DoesNotContainSubstring("project", plan.GetRawText());
        Assert.Equal(plan.GetRawText(), (await Preview("--repeat", "2")).GetRawText());
        Assert.Equal(0, _editor.Connections);
        Assert.False(Directory.Exists(Path.Combine(Project, ".cluewren")));
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("--repeat 2 --suite-timeout-seconds 1129")]
    [Arguments("--case missing")]
    public async Task Plan_applies_the_execution_limits(string command)
    {
        Assert.Equal(2, await Invoke(["--plan", .. command.Split(' ')]));
        Assert.StartsWith("invalid_suite:", _error.ToString());
        Assert.Equal("", _output.ToString());
        Assert.Equal(0, _editor.Connections);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Plan_preserves_suite_order_and_distinguishes_cases_with_identical_budgets()
    {
        var suite = TestSuite.Parse(File.ReadAllBytes(Suite));
        var chest = suite.Cases[0];
        var door = chest with { Id = "door" };
        File.WriteAllBytes(Suite, JsonSerializer.SerializeToUtf8Bytes(suite with { Cases = [door, chest] }, TestJson.Format));
        var folder = Directory.CreateDirectory(Path.Combine(Project, "CluewrenTests", "door"));
        File.Copy(Harness, Path.Combine(folder.FullName, "harness.cs.txt"));
        var plan = await Preview("--repeat", "50");
        Assert.Equal(["door", "chest"], plan.GetProperty("caseIds").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(100, plan.GetProperty("attemptCount").GetInt32());
        Assert.Equal(38860, plan.GetProperty("suiteTimeoutSeconds").GetInt32());
        var single = await Preview("--case", "door");
        Assert.Equal(2, await Invoke("--case", "chest", "--expect-plan", single.GetProperty("planSha256").GetString()!));
        File.AppendAllText(Harness, " ");
        Assert.Equal(2, await Invoke("--case", "door", "--expect-plan", single.GetProperty("planSha256").GetString()!));
        Assert.Equal(2, await Invoke("--plan", "--repeat", "51"));
        Assert.Equal(0, _editor.Connections);
        Assert.False(Directory.Exists(Path.Combine(Project, ".cluewren")));
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Selected_cases_control_the_plan_budget_and_order_on_every_pass()
    {
        var suite = TestSuite.Parse(File.ReadAllBytes(Suite));
        var chest = suite.Cases[0];
        var door = chest with { Id = "door", TimeoutSeconds = 15 };
        var skipped = chest with { Id = "other", TimeoutSeconds = 300 };
        File.WriteAllBytes(Suite, JsonSerializer.SerializeToUtf8Bytes(suite with { Cases = [door, skipped, chest] }, TestJson.Format));
        foreach (var test in new[] { door, skipped })
        {
            var folder = Directory.CreateDirectory(Path.Combine(Project, "CluewrenTests", test.Id));
            File.Copy(Harness, Path.Combine(folder.FullName, "harness.cs.txt"));
        }
        string[] selection = ["--case", "chest", "--repeat", "2", "--case", "door"];
        var plan = await Preview(selection);
        Assert.Equal(["chest", "door"], plan.GetProperty("caseIds").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(4, plan.GetProperty("attemptCount").GetInt32());
        Assert.Equal(1840, plan.GetProperty("suiteTimeoutSeconds").GetInt32());
        var digest = plan.GetProperty("planSha256").GetString()!;
        Assert.Equal(2, await Invoke("--case", "door", "--case", "chest", "--repeat", "2", "--expect-plan", digest));
        Assert.Equal(2, await Invoke("--case", "chest", "--case", "door", "--repeat", "51"));
        Assert.Equal(2, await Invoke([.. selection, "--suite-timeout-seconds", "1839"]));
        Assert.Equal(0, _editor.Connections);
        Assert.False(Directory.Exists(Path.Combine(Project, ".cluewren")));
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("source")]
    [Arguments("library")]
    [Arguments("manifest")]
    [Arguments("repeat")]
    [Arguments("timeout")]
    public async Task Plan_guard_rejects_a_change_before_starting_a_run(string change)
    {
        var plan = await Preview();
        string[] flags = [];
        switch (change)
        {
            case "source": File.AppendAllText(Harness, " "); break;
            case "library": File.WriteAllText(Path.Combine(Path.GetDirectoryName(Harness)!, "lib.cs.txt"), " "); break;
            case "manifest": File.AppendAllText(Suite, " "); break;
            case "repeat": flags = ["--repeat", "2"]; break;
            case "timeout": flags = ["--suite-timeout-seconds", "1800"]; break;
        }
        Assert.Equal(2, await Invoke(["--expect-plan", plan.GetProperty("planSha256").GetString()!, .. flags]));
        Assert.StartsWith("invalid_suite:", _error.ToString());
        Assert.Equal(0, _editor.Connections);
        Assert.False(Directory.Exists(Path.Combine(Project, ".cluewren")));
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_missing_retry_report_is_identified_without_creating_a_directory()
    {
        Assert.Equal(2, await Invoke("--retry-from", Guid.NewGuid().ToString(), "--plan"));
        Assert.StartsWith("invalid_result:", _error.ToString());
        Assert.Contains("results.json", _error.ToString());
        Assert.DoesNotContainSubstring(Project, _error.ToString());
        Assert.Equal(0, _editor.Connections);
        Assert.False(Directory.Exists(Path.Combine(Project, ".cluewren")));
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_retry_uses_a_new_plan_and_leaves_the_original_run_intact()
    {
        Assert.Equal(1, await InvokeWith(new FakeEditor { FailFirst = true }, "--repeat", "2"));
        var report = Report();
        var run = report.GetProperty("runId").GetString()!;
        Assert.Equal(JsonValueKind.Null, report.GetProperty("retryFrom").ValueKind);
        var file = Path.Combine(Project, ".cluewren", "runs", run, "results.json");
        var original = File.ReadAllText(file);
        var retry = await Preview("--retry-from", run);
        Assert.Equal((await Preview("--case", "chest")).GetRawText(), retry.GetRawText());
        Assert.Equal(0, _editor.Connections);
        Assert.Equal(2, await Invoke("--retry-from", run, "--expect-plan", report.GetProperty("planSha256").GetString()!));
        Assert.Equal(0, _editor.Connections);
        var digest = retry.GetProperty("planSha256").GetString()!;
        Assert.Equal(0, await Invoke("--retry-from", run.ToUpperInvariant(), "--expect-plan", digest, "--junit", Xml));
        Assert.Equal(1, _editor.Connections);
        var second = Report();
        Assert.NotEqual(run, second.GetProperty("runId").GetString());
        Assert.Equal(run, second.GetProperty("retryFrom").GetString());
        Assert.DoesNotContainSubstring(run, File.ReadAllText(Xml));
        Assert.DoesNotContainSubstring(run, _output.ToString());
        Assert.DoesNotContainSubstring(run, _error.ToString());
        Assert.Equal(digest, second.GetProperty("planSha256").GetString());
        Assert.Single(second.GetProperty("attempts").EnumerateArray());
        Assert.Equal("written", second.GetProperty("junit").GetString());
        Assert.Equal(original, File.ReadAllText(file));
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_retry_records_its_immediate_source_even_if_the_editor_cannot_connect()
    {
        Assert.Equal(1, await InvokeWith(new FakeEditor { FailFirst = true }));
        var first = Report().GetProperty("runId").GetString()!;
        _output.GetStringBuilder().Clear();
        Assert.Equal(1, await InvokeWith(new FakeEditor { FailFirst = true }, "--retry-from", first));
        var second = Report().GetProperty("runId").GetString()!;
        _output.GetStringBuilder().Clear();
        JsonElement checkpoint = default;
        int code = await TestCommand.Run(["--project", Project, "--retry-from", second], _output, _error,
            default, (_, _, _) =>
            {
                checkpoint = Report();
                throw new TestError(Reason.ConnectionError);
            });

        Assert.Equal(2, code);
        Assert.False(checkpoint.GetProperty("complete").GetBoolean());
        Assert.Equal(second, checkpoint.GetProperty("retryFrom").GetString());
        var report = Report();
        Assert.True(report.GetProperty("complete").GetBoolean());
        Assert.Equal(second, report.GetProperty("retryFrom").GetString());
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Plan_guard_accepts_the_same_inputs_and_explicit_timeout()
    {
        var plan = await Preview("--suite-timeout-seconds", "1500");
        Assert.Equal(1500, plan.GetProperty("suiteTimeoutSeconds").GetInt32());
        var digest = plan.GetProperty("planSha256").GetString()!;
        Assert.Equal(0, await Invoke("--expect-plan", digest, "--suite-timeout-seconds", "1500"));
        Assert.Equal(1, _editor.Connections);
        var report = Report();
        Assert.True(report.GetProperty("complete").GetBoolean());
        Assert.Equal(digest, report.GetProperty("planSha256").GetString());
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task An_unpinned_run_records_the_plan_only_in_the_local_report()
    {
        var plan = await Preview();
        var digest = plan.GetProperty("planSha256").GetString()!;
        Assert.Equal(0, await Invoke("--junit", Xml));
        Assert.Equal(digest, Report().GetProperty("planSha256").GetString());
        Assert.DoesNotContainSubstring(digest, File.ReadAllText(Xml));
        Assert.DoesNotContainSubstring(digest, _output.ToString());
        Assert.DoesNotContainSubstring(digest, _error.ToString());
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Early_failure_produces_a_safe_suite_error_and_never_overwrites()
    {
        File.WriteAllText(Suite, "bad <local> text");
        Assert.Equal(2, await Invoke("--junit", Xml));
        var report = File.ReadAllText(Xml);
        Assert.DoesNotContainSubstring("local", report);
        Assert.Equal("__suite__", XDocument.Parse(report).Descendants("testcase").Single().Attribute("name")!.Value);
        Assert.Equal(2, await Invoke("--junit", Xml));
        Assert.Equal(report, File.ReadAllText(Xml));
        Assert.Equal(2, await Invoke("--junit", Path.Combine(Project, "out.xml")));
        Assert.False(File.Exists(Path.Combine(Project, "out.xml")));
        Assert.Equal(2, await Invoke("--junit", Path.Combine(_root, "out.xml")));
        Assert.False(File.Exists(Path.Combine(_root, "out.xml")));
    }

    [Test, RequiresWindows(windows11X64: true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task The_local_report_identifies_a_refused_inherited_grant_without_exposing_it_in_xml()
    {
        var output = new DirectoryInfo(Path.GetDirectoryName(Xml)!);
        var security = output.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-15-2-1"),
            FileSystemRights.ReadData, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly,
            AccessControlType.Allow));
        output.SetAccessControl(security);
        Assert.Equal(2, await Invoke("--junit", Xml));
        var attempt = Report().GetProperty("attempts")[0];
        Assert.Equal("isolation_error", attempt.GetProperty("reason").GetString());
        Assert.Contains(output.FullName, attempt.GetProperty("detail").GetString());
        Assert.Contains(output.FullName, _error.ToString());
        Assert.DoesNotContainSubstring(output.FullName, File.ReadAllText(Xml));
        Assert.True(new FileInfo(Xml).GetAccessControl().AreAccessRulesProtected);
        Assert.Equal(0, _editor.Starts);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Navigation_is_available_for_choosing_inputs_but_not_for_evidence()
    {
        var source = RegressionChildTests.Source
            .Replace("0)]);", "0)], UseNavigation: true);")
            .Replace("Options(string item, TestSample sample) =>",
                "Options(string item, TestSample sample, TestNavigation? navigation) => " +
                "navigation is not { Context: \"corridor\", Pose.YawDegrees: 90 } ? throw new System.Exception() :");
        File.WriteAllText(Harness, source);
        Assert.Equal(0, await Invoke());
        var report = Report().GetRawText();
        Assert.Contains("lastAppliedFrame", report);
        Assert.DoesNotContainSubstring("corridor", report);
        Assert.DoesNotContainSubstring("yawDegrees", report);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_cancelled_repeat_does_not_count_as_a_different_game_result()
    {
        _editor.Change = () =>
        {
            if (_editor.Starts == 2) _editor.Mode = "cancel";
        };
        Assert.Equal(130, await Invoke("--repeat", "2"));
        var report = Report();
        Assert.Equal("passed", report.GetProperty("attempts")[0].GetProperty("status").GetString());
        Assert.Equal("cancelled", report.GetProperty("attempts")[1].GetProperty("status").GetString());
        Assert.Empty(report.GetProperty("inconsistentCases").EnumerateArray());
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("unavailable")]
    [Arguments("premature")]
    public async Task Bad_checks_get_a_private_diagnostic_without_stopping_the_next_attempt(string problem)
    {
        _editor.Mode = problem;
        if (problem == "premature")
            File.WriteAllText(Harness, RegressionChildTests.Source.Replace("return CheckState.Pending;", "return CheckState.Met;"));
        Assert.Equal(2, await Invoke("--repeat", "2", "--junit", Xml));
        var attempts = Report().GetProperty("attempts").EnumerateArray().ToArray();
        Assert.Equal(2, attempts.Length);
        var xml = File.ReadAllText(Xml);
        Assert.DoesNotContainSubstring(Project, xml);
        Assert.All(attempts, entry =>
        {
            Assert.Equal("kit_exception", entry.GetProperty("reason").GetString());
            var log = entry.GetProperty("diagnostics").GetString()!;
            Assert.Equal($".cluewren/runs/{entry.GetProperty("trialId").GetGuid():D}/work/compiler.log", log);
            Assert.Contains(problem == "premature" ? "Check answered Met before the interaction chest had an outcome"
                : "while the read state has no value", File.ReadAllText(Path.Combine(Project, log)));
            Assert.DoesNotContainSubstring(Path.GetFileName(log), xml);
        });
        Assert.Equal(2, _editor.Starts);
        Assert.Equal(2, _editor.Verified);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Repeating_does_not_erase_a_failure_or_reload_the_harness()
    {
        _editor.Change = () => File.WriteAllText(Harness, "not C#");
        _editor.FailFirst = true;
        int code = await Invoke("--junit", Xml, "--repeat", "2");
        Assert.True(code == 1, $"{code} {_output} {_error}");
        var report = Report();
        Assert.True(report.GetProperty("complete").GetBoolean());
        Assert.Equal(1, report.GetProperty("exitCode").GetInt32());
        Assert.Equal("chest", report.GetProperty("inconsistentCases")[0].GetString());
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Xml))),
            report.GetProperty("junitSha256").GetString());
        var xml = XDocument.Load(Xml);
        Assert.Single(xml.Descendants("failure"));
        Assert.Empty(xml.Descendants("error"));
        Assert.DoesNotContainSubstring(Project, xml.ToString());
        Assert.Equal(2, _editor.Starts);
        Assert.Equal(2, _editor.Frozen);
        Assert.Equal(2, _editor.Restored);
        Assert.True(_editor.Disposed);
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("success", 0, "passed")]
    [Arguments("initial", 3, "inconclusive")]
    [Arguments("disconnect", 2, "error")]
    [Arguments("internal-cancel", 2, "error")]
    [Arguments("cancel", 130, "cancelled")]
    [Arguments("teardown", 2, "error")]
    [Arguments("dispose", 2, "passed")]
    public async Task Runtime_results_include_cleanup_and_connection_failures(string mode, int expected, string status)
    {
        _editor.Mode = mode;
        if (mode == "teardown")
            File.WriteAllText(Harness, RegressionChildTests.Source.Replace("public override TestDefinition",
                "public override void Teardown() => throw new Exception(); public override TestDefinition"));
        int code = await Invoke("--junit", Xml);
        Assert.True(code == expected, $"{code} {_output} {_error}");
        var report = Report();
        Assert.Equal(expected, report.GetProperty("exitCode").GetInt32());
        var attempt = report.GetProperty("attempts")[0];
        Assert.Equal(status, attempt.GetProperty("status").GetString());
        if (mode == "initial")
        {
            Assert.Equal("notEvaluated", attempt.GetProperty("items")[1].GetProperty("state").GetString());
            Assert.Equal("ready", attempt.GetProperty("items")[1].GetProperty("blockedBy").GetString());
        }
        if (mode == "dispose")
            Assert.Single(XDocument.Load(Xml).Descendants("error"));
        Assert.Equal(1, _editor.Frozen);
        Assert.Equal(1, _editor.Restored);
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("missed-fault", "scenario_timeout,target_mismatch")]
    [Arguments("received-fault", "target_mismatch")]
    public async Task Freeze_confirms_a_fault_even_if_the_original_answer_missed_its_deadline(string mode, string reasons)
    {
        _editor.Mode = mode;
        Assert.Equal(2, await Invoke("--repeat", "2", "--junit", Xml));
        var attempts = Report().GetProperty("attempts");
        Assert.Equal("target_mismatch", attempts[0].GetProperty("reason").GetString());
        Assert.Equal(reasons, string.Join(",", attempts[0].GetProperty("reasons").EnumerateArray().Select(r => r.GetString())));
        Assert.Equal("notRun", attempts[1].GetProperty("status").GetString());
        Assert.Equal(1, _editor.Frozen);
        Assert.Equal(1, _editor.Restored);
        Assert.Equal(1, _editor.Verified);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_compiler_failure_reports_a_private_log_and_restores_the_editor_for_the_next_attempt()
    {
        File.WriteAllText(Harness, "invalid source text");
        Assert.Equal(2, await Invoke("--repeat", "2", "--junit", Xml));
        var attempts = Report().GetProperty("attempts").EnumerateArray().ToArray();
        Assert.Equal(2, attempts.Length);
        Assert.All(attempts, attempt =>
        {
            Assert.Equal("compile_error", attempt.GetProperty("reason").GetString());
            string log = attempt.GetProperty("diagnostics").GetString()!;
            Assert.Equal($".cluewren/runs/{attempt.GetProperty("trialId").GetGuid():D}/work/compiler.log", log);
            Assert.Contains("CS", File.ReadAllText(Path.Combine(Project, log)));
            Assert.Contains(log, _error.ToString());
        });
        Assert.DoesNotContainSubstring("compiler.log", File.ReadAllText(Xml));
        Assert.Equal(0, _editor.Starts);
        Assert.Equal(2, _editor.Verified);
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("describe", "describe_exception", 0)]
    [Arguments("option", "kit_exception", 2)]
    public async Task Null_harness_results_are_reported_and_do_not_poison_the_next_trial(
        string member, string reason, int starts)
    {
        var text = RegressionChildTests.Source;
        if (member == "describe")
        {
            int start = text.IndexOf("Describe() =>", StringComparison.Ordinal);
            int end = text.IndexOf("public override CheckState", StringComparison.Ordinal);
            text = text[..start] + "Describe() => null!; " + text[end..];
        }
        else
            text = text.Replace("[TestInput.Key(\"e\", item == \"open\" ? \"chest\" : \"exit\")]", "[null!]");
        File.WriteAllText(Harness, text);
        Assert.Equal(2, await Invoke("--repeat", "2"));
        var attempts = Report().GetProperty("attempts").EnumerateArray().ToArray();
        Assert.All(attempts, attempt => Assert.Equal(reason, attempt.GetProperty("reason").GetString()));
        Assert.Equal(starts, _editor.Starts);
        Assert.Equal(2, _editor.Verified);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_definition_that_differs_from_the_plan_says_where()
    {
        File.WriteAllText(Harness, RegressionChildTests.Source.Replace("TestItem.Given(\"open\"", "TestItem.Given(\"private-diagnostic\""));
        Assert.Equal(2, await Invoke("--junit", Xml));
        const string detail = "Item 2 of the harness must be 'open', as in suite.json.";
        var attempt = Report().GetProperty("attempts")[0];
        Assert.Equal("definition_mismatch", attempt.GetProperty("reason").GetString());
        Assert.Equal(detail, attempt.GetProperty("detail").GetString());
        Assert.Contains($"chest: {detail}", _error.ToString());
        Assert.DoesNotContainSubstring("private-diagnostic", $"{Report()} {_error} {_output} {File.ReadAllText(Xml)}");
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task The_text_of_a_harness_exception_stays_in_the_private_log()
    {
        File.WriteAllText(Harness, RegressionChildTests.Source.Replace("if (item == \"ready\")",
            "if (item == \"ready\") throw new Exception(\"private diagnostic\"); if (item == \"ready\")"));
        Assert.Equal(2, await Invoke("--junit", Xml));
        var log = Report().GetProperty("attempts")[0].GetProperty("diagnostics").GetString()!;
        Assert.Contains("kit_exception: ready: Exception: private diagnostic", File.ReadAllText(Path.Combine(Project, log)));
        Assert.DoesNotContainSubstring("private diagnostic", $"{Report()} {_error} {_output} {File.ReadAllText(Xml)}");
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Oversized_input_stops_the_suite_and_still_runs_teardown()
    {
        File.WriteAllText(Harness, RegressionChildTests.Source
            .Replace("TestInput.Key(\"e\",", "TestInput.Key(new string('a', 70000),")
            .Replace("public override TestDefinition",
                "public override void Teardown() => throw new Exception(); public override TestDefinition"));

        Assert.Equal(2, await Invoke("--repeat", "2"));
        var attempts = Report().GetProperty("attempts");
        Assert.Equal("forbidden_operation", attempts[0].GetProperty("reason").GetString());
        Assert.Equal(1, attempts[0].GetProperty("cleanup").GetProperty("teardownErrors").GetInt32());
        Assert.Equal("notRun", attempts[1].GetProperty("status").GetString());
        Assert.Equal(1, _editor.Restored);
    }

    [Test, RequiresWindows(windows11X64: true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task A_suite_deadline_during_preparation_is_not_a_user_interrupt()
    {
        using var project = new LocalFolder(Project);
        var files = new SuiteFiles(project);
        var attempt = files.Suite.Select("chest", 1, null).Attempts.Single();
        using var folder = project.NewDirectory(attempt.Id);
        var expiry = new CancellationToken(canceled: true);
        _editor.Mode = "before-timeout";
        var runner = new TrialRunner(_editor, await _editor.Initialize(default, _editor.Cancel.Token), Project, null, files);
        var outcome = await runner.Run(attempt, folder, 1, expiry, expiry);
        Assert.Equal(Reason.SuiteTimeout, outcome.Result.Primary);
        Assert.Equal(Verdict.Error, outcome.Result.Verdict);
        Assert.Equal(0, _editor.Starts);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_cancelled_before_request_still_reconciles_the_prepared_editor()
    {
        _editor.Mode = "before-cancel";
        Assert.Equal(130, await Invoke("--repeat", "2", "--junit", Xml));
        Assert.Equal(0, _editor.Starts);
        Assert.Equal(0, _editor.Restored);
        Assert.Equal(1, _editor.Verified);
        Assert.True(_editor.InterruptedBefore);
        Assert.Empty(Report().GetProperty("suiteErrors").EnumerateArray());
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("start-cancel", 130, "cancelled", 0)]
    [Arguments("close-cancel", 130, "passed", 1)]
    [Arguments("close-timeout", 2, "error", 1)]
    public async Task Recovery_preserves_the_first_verdict_and_stops_the_remaining_attempts(
        string mode, int expected, string status, int freezes)
    {
        _editor.Mode = mode;
        Assert.Equal(expected, await Invoke("--repeat", "2", "--junit", Xml));
        var result = Report();
        var attempts = result.GetProperty("attempts");
        Assert.Equal(status, attempts[0].GetProperty("status").GetString());
        Assert.Equal("notRun", attempts[1].GetProperty("status").GetString());
        Assert.DoesNotContainSubstring("preparation_timeout", result.ToString());
        Assert.Equal(freezes, _editor.Frozen);
        Assert.Equal(1, _editor.Restored);
        Assert.Equal(1, _editor.Verified);
        Assert.Single(XDocument.Load(Xml).Descendants("skipped"));
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("freeze-error", "Cleanup failed while freezing the game.")]
    [Arguments("freeze-report", "Cleanup failed while freezing the game.")]
    [Arguments("close-timeout", "Cleanup failed while stopping play.")]
    [Arguments("verify-error", "Cleanup failed while checking the editor state.")]
    [Arguments("recovery-errors", "Cleanup failed while freezing the game.")]
    [Arguments("start-error", "Initial isolation check failed.")]
    public async Task Cleanup_diagnostics_identify_the_first_failure_without_copying_exception_text(
        string mode, string detail)
    {
        _editor.Mode = mode;
        Assert.Equal(2, await Invoke("--repeat", "2", "--junit", Xml));
        var report = Report();
        var attempts = report.GetProperty("attempts");
        Assert.Equal("error", attempts[0].GetProperty("status").GetString());
        Assert.Equal(mode == "start-error" ? "isolation_error" : "cleanup_error",
            attempts[0].GetProperty("reason").GetString());
        Assert.Contains("cleanup_error", attempts[0].GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(detail, attempts[0].GetProperty("detail").GetString());
        Assert.Contains(detail, _error.ToString());
        Assert.Equal("notRun", attempts[1].GetProperty("status").GetString());
        Assert.Equal(1, _editor.Restored);
        Assert.Equal(1, _editor.Verified);
        var xml = XDocument.Load(Xml);
        Assert.Single(xml.Descendants("error"));
        Assert.Single(xml.Descendants("skipped"));
        Assert.DoesNotContainSubstring("private diagnostic", $"{report} {_error} {_output} {xml}");
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task An_external_file_winning_the_report_race_is_left_intact()
    {
        _editor.Change = () => File.WriteAllText(Xml, "unrelated");
        Assert.Equal(2, await Invoke("--junit", Xml));
        var result = Report();
        Assert.Equal("failed", result.GetProperty("junit").GetString());
        Assert.Equal(2, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("unrelated", File.ReadAllText(Xml));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Xml)!));
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task The_first_on_disk_state_is_incomplete_until_the_run_closes()
    {
        JsonElement snapshot = default;
        _editor.Change = () => snapshot = Report();
        Assert.Equal(0, await Invoke());
        Assert.False(snapshot.GetProperty("complete").GetBoolean());
        Assert.Equal(JsonValueKind.Null, snapshot.GetProperty("exitCode").ValueKind);
        Assert.Equal("running", snapshot.GetProperty("attempts")[0].GetProperty("status").GetString());
        Assert.True(Report().GetProperty("complete").GetBoolean());
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_local_editor_initialization_timeout_does_not_expire_the_suite_budget()
    {
        _editor.Mode = "initialize-timeout";
        Assert.Equal(2, await Invoke("--junit", Xml));
        var report = Report();
        Assert.False(report.GetProperty("interrupted").GetBoolean());
        var errors = report.GetProperty("suiteErrors").EnumerateArray();
        Assert.Equal("preparation_timeout", Assert.Single(errors).GetString());
        Assert.Equal("preparation_timeout", (string?)Assert.Single(XDocument.Load(Xml).Descendants("error")).Attribute("type"));
        Assert.Equal(0, _editor.Starts);
        Assert.True(_editor.Disposed);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_cancelled_initialization_finishes_without_starting_a_trial()
    {
        _editor.Mode = "initialize-cancel-clean";
        Assert.Equal(130, await Invoke("--repeat", "2", "--junit", Xml));
        var report = Report();
        Assert.True(report.GetProperty("interrupted").GetBoolean());
        Assert.Empty(report.GetProperty("suiteErrors").EnumerateArray());
        Assert.All(report.GetProperty("attempts").EnumerateArray(), attempt =>
        {
            Assert.Equal("notRun", attempt.GetProperty("status").GetString());
            Assert.Equal("cancelled", attempt.GetProperty("reason").GetString());
        });
        Assert.Equal(0, _editor.Starts);
        Assert.True(_editor.Disposed);
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("initialize-error", "connection_error")]
    [Arguments("initialize-cancel", "cancelled")]
    [Arguments("initialize-cancel-timeout", "cancelled")]
    public async Task Shutdown_errors_do_not_mask_the_original_reason(string mode, string reason)
    {
        _editor.Mode = mode;
        Assert.Equal(2, await Invoke("--junit", Xml));
        var report = Report();
        Assert.True(report.GetProperty("complete").GetBoolean());
        Assert.Equal(reason, report.GetProperty("attempts")[0].GetProperty("reason").GetString());
        Assert.Equal(mode is "initialize-cancel" or "initialize-cancel-timeout", report.GetProperty("interrupted").GetBoolean());
        var errors = report.GetProperty("suiteErrors").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains("cleanup_error", errors);
        if (mode == "initialize-error")
            Assert.Equal("connection_error", errors[0]);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Broken_console_pipes_do_not_prevent_a_final_report()
    {
        _editor.Change = () => { _output.Dispose(); _error.Dispose(); };
        Assert.Equal(2, await Invoke("--repeat", "2", "--junit", Xml));
        Assert.Equal(2, _editor.Starts);
        var xml = XDocument.Load(Xml);
        Assert.Contains(xml.Descendants("testcase"), item => (string?)item.Attribute("name") == "__suite__" &&
            (string?)item.Element("error")?.Attribute("type") == "output_error");
        var report = Report();
        Assert.True(report.GetProperty("complete").GetBoolean());
        Assert.Equal(2, report.GetProperty("exitCode").GetInt32());
        Assert.Equal("output_error", Assert.Single(report.GetProperty("suiteErrors").EnumerateArray()).GetString());
        Assert.Equal("passed", report.GetProperty("attempts")[0].GetProperty("status").GetString());
        Assert.Equal("written", report.GetProperty("junit").GetString());
        Assert.True(_editor.Disposed);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_reader_can_hold_an_intermediate_snapshot_briefly()
    {
        Task? release = null;
        _editor.Change = () =>
        {
            var id = Report().GetProperty("runId").GetGuid();
            var path = Path.Combine(Project, ".cluewren", "runs", id.ToString(), "results.json");
            var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            release = Task.Run(async () =>
            {
                using (reader) await Task.Delay(350);
            });
        };
        var exit = await Invoke();
        if (release != null) await release;
        Assert.NotNull(release);
        Assert.Equal(0, exit);
        Assert.True(Report().GetProperty("complete").GetBoolean());
    }

    sealed class FakeEditor : ITestEditor
    {
        public readonly CancellationTokenSource Cancel = new();
        public CancellationToken Lost => CancellationToken.None;
        public CancellationToken ConnectionDeadline;
        public int Connections, Starts, Frozen, Restored, Verified;
        public Action? Change;
        public bool FailFirst, Disposed, InterruptedBefore;
        public string Mode = "success";
        long? _release;
        Applied? _last;
        bool _state, _navigation;
        readonly Dictionary<string, TestOutcome> _outcomes = [];

        public Task<TestBaseline> Initialize(CancellationToken acquisition, CancellationToken ct)
        {
            Assert.Equal(ConnectionDeadline, acquisition);
            Assert.NotEqual(acquisition, ct);
            if (Mode == "initialize-error") throw new IOException("Editor disconnected.");
            if (Mode == "initialize-timeout") throw new OperationCanceledException();
            if (Mode is "initialize-cancel" or "initialize-cancel-timeout" or "initialize-cancel-clean")
            {
                Cancel.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            return Task.FromResult(new TestBaseline("game", "6000.7.0f1", "1", "baseline", "hook", "getter", [],
                [RegressionJudgeTests.Scene with { Path = "Assets/Chest.unity" }]));
        }

        public Task Before(Guid id, CancellationToken ct)
        {
            if (Mode == "before-cancel") Cancel.Cancel();
            return ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask;
        }

        public Task Start(Guid id, TestDescription definition, CancellationToken ct)
        {
            Starts++;
            if (Mode == "start-error") throw new TestError(Reason.IsolationError, "Initial isolation check failed.");
            if (Mode == "start-cancel")
            {
                Cancel.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            _last = null;
            _release = null;
            _state = Mode == "initial";
            _navigation = definition.Definition.UseNavigation;
            _outcomes.Clear();
            Change?.Invoke();
            return Task.CompletedTask;
        }

        public Task<GateReleased> Release(Guid id, CancellationToken ct)
        {
            _release = 2;
            return Task.FromResult(new GateReleased(id, 2));
        }

        public Task<Applied> Apply(ApplyInput operation, CancellationToken ct)
        {
            var key = operation.Input.InteractionKey!;
            _state = key == "chest" || !FailFirst || Starts > 1;
            string outcome = key == "chest" ? "opened" : _state ? "passed" : "locked";
            _outcomes.Add(key, new(operation.OperationId, operation.MinApplyFrame, outcome));
            _last = new(operation.TrialId, operation.OperationId, operation.MinApplyFrame, operation.MinApplyFrame + 1);
            return Task.FromResult(_last);
        }

        public Task<EditorObservation> Sample(Guid id, long minFrame, CancellationToken ct)
        {
            if (Mode == "missed-fault") throw new TestError(Reason.ScenarioTimeout);
            if (Mode == "received-fault") throw new TestError(Reason.TargetMismatch);
            if (Mode == "disconnect") throw new GameDisconnectedException("closed");
            if (Mode == "internal-cancel") throw new OperationCanceledException();
            if (Mode == "cancel")
            {
                Cancel.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            bool? value = Mode == "unavailable" ? null : _state;
            var sample = new TestSample(id, minFrame, _release, _last?.OperationId,
                _last?.CompletedFrame, new() { ["state"] = JsonSerializer.SerializeToElement(value) }, new(_outcomes));
            var hint = _navigation && _release != null ? new TestNavigation("corridor", new(1, 2, 3, 90)) : null;
            return Task.FromResult(new EditorObservation(sample, hint));
        }

        public Task<Reason?> Freeze(Guid id, CancellationToken ct)
        {
            Frozen++;
            if (Mode is "freeze-error" or "recovery-errors") throw new TestError(Reason.CleanupError, "private diagnostic");
            if (Mode == "freeze-report") return Task.FromResult<Reason?>(Reason.CleanupError);
            return Task.FromResult<Reason?>(Mode is "missed-fault" or "received-fault" ? Reason.TargetMismatch : null);
        }

        public Task Stop(Guid id, CancellationToken ct)
        {
            Restored++;
            if (Mode == "close-cancel") Cancel.Cancel();
            if (Mode is "close-timeout" or "recovery-errors" or "start-error")
                throw new OperationCanceledException("private diagnostic");
            return Task.CompletedTask;
        }
        public Task Verify(Guid id, bool interruptedBefore, CancellationToken ct)
        {
            InterruptedBefore = interruptedBefore;
            Verified++;
            if (Mode is "verify-error" or "recovery-errors") throw new TestError(Reason.CleanupError, "private diagnostic");
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            Cancel.Dispose();
            if (Mode == "initialize-cancel-timeout") throw new OperationCanceledException("Finish timed out.");
            if (Mode is "dispose" or "initialize-error" or "initialize-cancel") throw new TestError(Reason.CleanupError);
            return ValueTask.CompletedTask;
        }
    }
}
