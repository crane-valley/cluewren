using System.Text.Json;
using System.Text.Json.Nodes;
using Cluewren.Regression;

namespace Cluewren.Tests;

public sealed class RegressionRetryTests : IDisposable
{
    readonly string _project = Directory.CreateTempSubdirectory("cw-retry-").FullName;
    readonly Guid _id = Guid.NewGuid();
    string Runs => Path.Combine(_project, ".cluewren", "runs");
    string Report => Path.Combine(Runs, _id.ToString(), "results.json");
    string[] Retry => ["--retry-from", _id.ToString()];

    public void Dispose() => Directory.Delete(_project, true);

    async Task<string> Preview(params string[] selection)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = await TestCommand.Run(["--project", _project, "--plan", .. selection], output, error, default);
        Assert.True(code == 0, error.ToString());
        return output.ToString();
    }

    async Task WriteRun(params Reason[] outcomes)
    {
        string[] ids = ["chest", "door", "bridge"];
        var root = Directory.CreateDirectory(Path.Combine(_project, "CluewrenTests")).FullName;
        var suite = TestSuite.Parse(TestJson.Utf8.GetBytes(RegressionSuiteTests.Manifest));
        var cases = ids.Select(id => suite.Cases[0] with { Id = id }).ToArray();
        File.WriteAllBytes(Path.Combine(root, "suite.json"),
            JsonSerializer.SerializeToUtf8Bytes(suite with { Cases = cases }, TestJson.Format));
        foreach (var id in ids)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, id));
            File.WriteAllText(Path.Combine(folder.FullName, "harness.cs.txt"), "private text");
        }
        var preview = await Preview("--case", "bridge", "--case", "door", "--case", "chest",
            "--repeat", "2", "--suite-timeout-seconds", "4000");
        var hash = JsonNode.Parse(preview)!["planSha256"]!.GetValue<string>();
        using var project = new LocalFolder(_project);
        var files = new SuiteFiles(project);
        var plan = files.Suite.SelectCases(["bridge", "door", "chest"], 2, 4000);
        using var directory = new LocalFolder(Directory.CreateDirectory(Path.GetDirectoryName(Report)!).FullName);
        var journal = new TestJournal(plan, files, hash, project.Root, _id, directory);
        for (int i = 0; i < journal.Trials.Length; i++)
        {
            var result = new TrialResult();
            var outcome = outcomes.ElementAtOrDefault(i);
            result.Record(outcome == Reason.None ? Reason.Satisfied : outcome);
            ItemEvidence ready = new(new("ready", "met", 1, null), null);
            ItemEvidence open = new(new("open", "met", 2, null), null);
            ItemEvidence[] evidence = outcome switch
            {
                Reason.InitialState => [new(new("ready", "unknown", null, null), null)],
                Reason.Blocked => [ready, new(new("open", "mismatch", 2, null), null)],
                Reason.Unknown => [ready, new(new("open", "unknown", null, null), null)],
                Reason.ScenarioTimeout => [ready, open],
                Reason.Mismatch => [ready, open, new(new("exit", "mismatch", 3, null), null)],
                _ => [ready, open, new(new("exit", "met", 3, null), null)],
            };
            journal.Trials[i].Complete(new(result, evidence, 1, null, null, "private diagnostic"));
        }
        journal.Save(complete: true);
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Retry_accepts_older_reports_and_does_not_need_the_source_of_its_source()
    {
        await WriteRun(Reason.Mismatch);
        var report = JsonNode.Parse(File.ReadAllText(Report))!.AsObject();
        report.Remove("retryFrom");
        File.WriteAllText(Report, report.ToJsonString());
        var plan = await Preview(Retry);
        report["retryFrom"] = Guid.NewGuid();
        File.WriteAllText(Report, report.ToJsonString());
        Assert.Equal(plan, await Preview(Retry));
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_different_spelling_of_the_same_Windows_folder_can_retry()
    {
        await WriteRun(Reason.Mismatch);
        var alternate = Path.Combine(Path.GetDirectoryName(_project)!, Path.GetFileName(_project).ToUpperInvariant());
        if (!Directory.Exists(alternate))
            alternate = (char.IsUpper(_project[0]) ? char.ToLowerInvariant(_project[0]) : char.ToUpperInvariant(_project[0])) + _project[1..];
        Assert.NotEqual(_project, alternate);
        var output = new StringWriter();
        var error = new StringWriter();
        int code = await TestCommand.Run(["--project", alternate, "--plan", .. Retry], output, error, default);
        Assert.True(code == 0, error.ToString());
        Assert.Equal(await Preview("--case", "bridge"), output.ToString());
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task Retry_keeps_the_original_selection_order_and_each_case_once()
    {
        await WriteRun(Reason.Satisfied, Reason.Satisfied, Reason.Mismatch, Reason.Blocked, Reason.Satisfied, Reason.Mismatch);
        Assert.Equal(await Preview("--case", "bridge", "--case", "chest"), await Preview(Retry));
        Assert.Equal(await Preview("--case", "bridge", "--case", "chest", "--repeat", "50", "--suite-timeout-seconds", "40000"),
            await Preview([.. Retry, "--repeat", "50", "--suite-timeout-seconds", "40000"]));
        await Rejected([.. Retry, "--repeat", "51"]);
        await Rejected([.. Retry, "--suite-timeout-seconds", "1129"]);
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments(Reason.ScenarioTimeout)]
    [Arguments(Reason.Unknown)]
    [Arguments(Reason.Blocked)]
    [Arguments(Reason.InitialState)]
    public async Task An_inconclusive_attempt_still_counts_after_the_case_passes(Reason reason)
    {
        await WriteRun(Reason.Satisfied, reason);
        Assert.Equal(await Preview("--case", "door"), await Preview(Retry));
    }

    [Test, RequiresWindows(windows11X64: true)]
    public async Task A_retry_checks_the_order_of_mixed_verdicts_but_also_retries_consistent_failures()
    {
        await WriteRun(Reason.Satisfied, Reason.Mismatch, Reason.Mismatch,
            Reason.Blocked, Reason.Mismatch, Reason.Satisfied);
        Assert.Equal(await Preview("--case", "bridge", "--case", "door", "--case", "chest"), await Preview(Retry));
        var report = JsonNode.Parse(File.ReadAllText(Report))!;
        Assert.Equal(["bridge", "chest"], report["inconsistentCases"]!.AsArray().Select(id => id!.GetValue<string>()));
        report["inconsistentCases"] = new JsonArray("chest", "bridge");
        File.WriteAllText(Report, report.ToJsonString());
        await Rejected(Retry);
    }

    async Task Rejected(params string[] flags)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        bool connected = false;
        Assert.Equal(2, await TestCommand.Run(["--project", _project, .. flags], output, error, default, (_, _, _) =>
        {
            connected = true;
            throw new InvalidOperationException();
        }));
        Assert.False(connected);
        Assert.Equal("", output.ToString());
        Assert.DoesNotContainSubstring("private", error.ToString());
        Assert.DoesNotContainSubstring(_project, error.ToString());
        Assert.Equal([_id.ToString()], Directory.GetDirectories(Runs).Select(Path.GetFileName));
    }

    [Test, RequiresWindows(windows11X64: true)]
    [Arguments("selfRetry")]
    [Arguments("emptyRetry")]
    [Arguments("invalidRetry")]
    [Arguments("passed")]
    [Arguments("error")]
    [Arguments("complete")]
    [Arguments("interrupted")]
    [Arguments("runId")]
    [Arguments("project")]
    [Arguments("suiteErrors")]
    [Arguments("exitCode")]
    [Arguments("counts")]
    [Arguments("noSummary")]
    [Arguments("noMixedCases")]
    [Arguments("otherCase")]
    [Arguments("duplicateCase")]
    [Arguments("nullCase")]
    [Arguments("case")]
    [Arguments("order")]
    [Arguments("round")]
    [Arguments("last")]
    [Arguments("null")]
    [Arguments("status")]
    [Arguments("reason")]
    [Arguments("skipped")]
    [Arguments("check")]
    [Arguments("missing")]
    [Arguments("outcome")]
    [Arguments("duplicateTrial")]
    [Arguments("timeout")]
    [Arguments("digest")]
    [Arguments("hash")]
    [Arguments("changed")]
    [Arguments("duplicate")]
    [Arguments("tooLarge")]
    public async Task Invalid_retries_never_start_a_new_run(string change)
    {
        await WriteRun(change switch { "passed" => Reason.Satisfied, "error" => Reason.CompileError, _ => Reason.Mismatch });
        var text = File.ReadAllText(Report);
        var data = JsonNode.Parse(text)!;
        var attempts = data["attempts"]!.AsArray();
        switch (change)
        {
            case "complete": data[change] = false; break;
            case "interrupted": data[change] = true; break;
            case "runId": data[change] = Guid.NewGuid(); break;
            case "selfRetry": data["retryFrom"] = _id; break;
            case "emptyRetry": data["retryFrom"] = Guid.Empty; break;
            case "invalidRetry": data["retryFrom"] = new JsonArray(_id.ToString()); break;
            case "project": data[change] = _project + "_other"; break;
            case "suiteErrors": data[change]!.AsArray().Add("cleanup_error"); break;
            case "exitCode": data[change] = 0; break;
            case "counts": data[change]!["passed"] = 6; break;
            case "noSummary": data.AsObject().Remove("inconsistentCases"); break;
            case "noMixedCases": data["inconsistentCases"] = new JsonArray(); break;
            case "otherCase": data["inconsistentCases"] = new JsonArray("door"); break;
            case "duplicateCase": data["inconsistentCases"] = new JsonArray("bridge", "bridge"); break;
            case "nullCase": data["inconsistentCases"]![0] = null; break;
            case "case": attempts[0]!["caseId"] = "missing"; break;
            case "order": attempts[4]!["caseId"] = "chest"; break;
            case "round": attempts[3]!["number"] = 1; break;
            case "last": attempts.RemoveAt(5); break;
            case "null": attempts[2] = null; break;
            case "status": attempts[0]!["status"] = "passed"; break;
            case "reason": attempts[0]!["reason"] = "satisfied"; break;
            case "skipped": attempts[0]!["items"]![0]!["state"] = "notEvaluated"; break;
            case "check": attempts[3]!["items"]![1]!["id"] = "other"; break;
            case "missing": attempts[0]!["items"]!.AsArray().RemoveAt(2); break;
            case "outcome": attempts[0]!["items"]![2]!["state"] = "met"; break;
            case "duplicateTrial": attempts[2]!["trialId"] = attempts[1]!["trialId"]!.DeepClone(); break;
            case "timeout": data["suiteTimeoutSeconds"] = 4001; break;
            case "digest": data["planSha256"] = new string('a', 64); break;
            case "hash": data["inputHashes"]!["suite.json"] = new string('a', 64); break;
            case "changed": File.AppendAllText(Path.Combine(_project, "CluewrenTests", "door", "harness.cs.txt"), "edit"); break;
        }
        if (change == "tooLarge")
        {
            using var file = File.OpenWrite(Report);
            file.SetLength((16 << 20) + 1);
        }
        else File.WriteAllText(Report, change == "duplicate" ? "{\"complete\":false," + text[1..] : data.ToJsonString());
        await Rejected(Retry);
    }
}
