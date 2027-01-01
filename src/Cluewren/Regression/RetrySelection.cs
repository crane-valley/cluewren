using System.Text.Json.Serialization;
using Cluewren.Bridge;

namespace Cluewren.Regression;

internal static class RetrySelection
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
    sealed record Source(int SchemaVersion, Guid RunId, string Project, string Mode, bool Complete, bool Interrupted,
        string[] SuiteErrors, int? ExitCode, string PlanSha256, int SuiteTimeoutSeconds, Dictionary<string, string?> InputHashes,
        Dictionary<string, int> Counts, string[] InconsistentCases, Row[] Attempts, Guid? RetryFrom = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
    sealed record Row(Guid TrialId, string CaseId, int Number, string Status, string Reason, Check[] Items);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
    sealed record Check(string Id, string State);

    static Reason CheckOutcome(TestCase test, Check[] checks)
    {
        TestError.Require(checks.All(c => c != null) && checks.Select(c => c.Id).SequenceEqual(test.Items));
        Reason? reason = null;
        for (int i = 0; i < checks.Length; i++)
        {
            var state = checks[i].State;
            if (reason != null) TestError.Require(state == "notEvaluated");
            else if (state == "notEvaluated") reason = Reason.ScenarioTimeout;
            else if (state != "met" || i == checks.Length - 1) reason = TrialJudge.TerminalReason(test.Role(i), state);
        }
        return reason ?? throw new TestError(Reason.InvalidResult);
    }

    static byte[] ReadReport(LocalFolder project, Guid runId)
    {
        try
        {
            using var home = new LocalFolder(project.Child(".cluewren"));
            using var runs = new LocalFolder(home.Child("runs"));
            using var folder = new LocalFolder(runs.Child(runId.ToString("D")));
            return folder.Read("results.json", 16 << 20)!;
        }
        catch (Exception e) when (e is TestError or IOException or UnauthorizedAccessException)
        {
            throw new TestError(Reason.InvalidResult,
                "Cannot read results.json. Check the run ID and use a local file of at most 16 MiB without links.", e);
        }
    }

    static bool SameProject(LocalFolder project, string recorded)
    {
        if (project.Root == recorded) return true;
        if (!project.Root.Equals(recorded, StringComparison.OrdinalIgnoreCase)) return false;
        using var original = new LocalFolder(recorded);
        return ProjectScope.KeyOf(original.Root) is { } key && key == ProjectScope.KeyOf(project.Root);
    }

    internal static string[] Read(LocalFolder project, Guid runId, SuiteFiles files)
    {
        var report = TestJson.Read<Source>(ReadReport(project, runId));
        TestError.Require(report.SchemaVersion == 1 && report.RunId == runId && SameProject(project, report.Project) &&
            report.Mode == "stateless" && report.Complete && !report.Interrupted && report.SuiteErrors.Length == 0 &&
            report.ExitCode is 0 or 1 or 3, Reason.InvalidResult,
            "Choose a complete run in this project without interruptions or execution errors.");
        TestError.Require(report.RetryFrom != Guid.Empty && report.RetryFrom != runId);
        var attempts = report.Attempts;
        TestError.Require(attempts.Length is > 0 and <= TestSuite.MaxAttempts && attempts.All(a => a != null));
        var first = attempts.TakeWhile(a => a.Number == 1).Select(a => a.CaseId).ToArray();
        TestError.Require(first.Length > 0 && attempts.Length % first.Length == 0);
        var previous = files.Suite.SelectCases(first, attempts.Length / first.Length, report.SuiteTimeoutSeconds);
        TestError.Require(previous.Preview(files).PlanSha256 == report.PlanSha256 &&
            report.InputHashes.Count == files.Hashes.Count &&
            files.Hashes.All(p => report.InputHashes.TryGetValue(p.Key, out var hash) && hash == p.Value),
            Reason.InvalidSuite, "The run does not match the current test inputs and plan.");

        var counts = Enum.GetValues<Verdict>().ToDictionary(Results.Name, _ => 0);
        var verdicts = new Verdict[attempts.Length];
        HashSet<Guid> trials = [Guid.Empty, runId];
        HashSet<string> retry = [];
        for (int i = 0; i < attempts.Length; i++)
        {
            var row = attempts[i];
            var planned = previous.Attempts[i];
            TestError.Require(trials.Add(row.TrialId) && row.CaseId == planned.Test.Id && row.Number == planned.Number);
            var reason = CheckOutcome(planned.Test, row.Items);
            var verdict = reason.Classify();
            TestError.Require(row.Reason == reason.Code() && row.Status == Results.Name(verdict));
            counts[row.Status]++;
            verdicts[i] = verdict;
            if (verdict != Verdict.Passed) retry.Add(row.CaseId);
        }
        TestError.Require(Results.Exit(verdicts, false, false) == report.ExitCode && counts.Count == report.Counts.Count &&
            counts.All(p => report.Counts.TryGetValue(p.Key, out int n) && n == p.Value));
        var inconsistent = Results.InconsistentCases(attempts.Select((row, i) => (row.CaseId, verdicts[i])));
        TestError.Require(report.InconsistentCases.SequenceEqual(inconsistent));
        TestError.Require(retry.Count > 0, Reason.InvalidResult, "This run has no failed or inconclusive cases.");
        return first.Where(retry.Contains).ToArray();
    }
}
