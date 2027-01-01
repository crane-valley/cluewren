using System.Text.Json;

namespace Cluewren.Regression;

public enum Verdict { NotRun, Running, Passed, Failed, Inconclusive, Cancelled, Error }

public enum Reason
{
    None, Satisfied, Mismatch, InitialState, Blocked, Unknown, ScenarioTimeout, Cancelled,
    CompileError, DescribeException, DefinitionMismatch, InvalidScene, NoPolicy, InvalidReadId, GetterError,
    KitException, ObservationError, InvalidArguments, InvalidSuite, KitMismatch, InvalidPath, UnsupportedPlatform,
    EditorBusy, EditorNotFound, AmbiguousEditor, IncompatiblePlugin, ProfileUnavailable, RefreshFailed,
    PersistenceError, SceneChanged, RegistryMismatch, TargetMismatch, BaselineChanged, IsolationError,
    ConnectionError, GateError, PreparationTimeout, SuiteTimeout, OutputError, ForbiddenOperation, DirectWrite,
    InvalidResult, ChildExit, TeardownError, CleanupError, Interrupted, ProtocolError, ApplyFailed
}

public static class Results
{
    public static string Name(Verdict verdict) => JsonNamingPolicy.CamelCase.ConvertName(verdict.ToString());
    public static string Code(this Reason reason) => JsonNamingPolicy.SnakeCaseLower.ConvertName(reason.ToString());

    public static Verdict Classify(this Reason reason) => reason switch
    {
        Reason.Satisfied => Verdict.Passed,
        Reason.Mismatch => Verdict.Failed,
        Reason.InitialState or Reason.Blocked or Reason.Unknown or Reason.ScenarioTimeout => Verdict.Inconclusive,
        Reason.Cancelled => Verdict.Cancelled,
        _ => Verdict.Error,
    };

    public static bool Stop(this Reason reason) => reason switch
    {
        Reason.CompileError or Reason.DescribeException or Reason.DefinitionMismatch or Reason.InvalidScene or
        Reason.NoPolicy or Reason.InvalidReadId or Reason.GetterError or Reason.KitException or
        Reason.ObservationError => false,
        _ => reason.Classify() is Verdict.Error or Verdict.Cancelled,
    };

    internal static string[] InconsistentCases(IEnumerable<(string CaseId, Verdict Verdict)> trials) =>
        trials.Where(t => t.Verdict is Verdict.Passed or Verdict.Failed or Verdict.Inconclusive)
            .GroupBy(t => t.CaseId, t => t.Verdict).Where(group => group.Distinct().Count() > 1)
            .Select(group => group.Key).ToArray();

    public static int Exit(IEnumerable<Verdict> trials, bool interrupted, bool suiteError)
    {
        var counts = trials.ToHashSet();
        if (suiteError || counts.Count == 0 || counts.Any(v => !Enum.IsDefined(v)) ||
            counts.Contains(Verdict.Error) || counts.Contains(Verdict.Running) ||
            !interrupted && (counts.Contains(Verdict.NotRun) || counts.Contains(Verdict.Cancelled)))
            return 2;
        if (interrupted)
            return 130;
        if (counts.Contains(Verdict.Failed))
            return 1;
        return counts.Contains(Verdict.Inconclusive) ? 3 : 0;
    }

    public static Reason? Timeout(long now, long observation, long individual, Reason failure)
    {
        if (now < Math.Min(observation, individual))
            return null;
        return observation <= individual ? Reason.ScenarioTimeout : failure;
    }
}

// The first observation closes the trial. Later errors can still make it unsafe to continue.
public sealed class TrialResult
{
    readonly List<Reason> _reasons = [];

    public IReadOnlyList<Reason> Reasons => _reasons;
    public Reason Primary => _reasons.Count == 0 ? Reason.InvalidResult : _reasons.MaxBy(Priority);
    public Verdict Verdict => Primary.Classify();
    public bool Stop => _reasons.Count == 0 || _reasons.Any(r => r.Stop());

    static int Priority(Reason reason) => reason.Classify() == Verdict.Error ? reason.Stop() ? 3 : 2 : 1;

    public void Record(Reason reason)
    {
        if (reason == Reason.None || !Enum.IsDefined(reason))
            reason = Reason.InvalidResult;
        if (!_reasons.Contains(reason))
            _reasons.Add(reason);
    }

    public void Cleanup(CleanupReport report)
    {
        if (report.ObservationErrors < 0 || report.TeardownErrors < 0 || report.DirectWrites < 0)
            Record(Reason.InvalidResult);
        if (report.ObservationErrors > 0)
            Record(Reason.ObservationError);
        if (report.TeardownErrors > 0)
            Record(Reason.TeardownError);
        if (report.DirectWrites > 0)
            Record(Reason.DirectWrite);
        if (!report.CleanupOk)
            Record(Reason.CleanupError);
    }
}

public sealed record CleanupReport(int ObservationErrors, int TeardownErrors, int DirectWrites, bool CleanupOk);
