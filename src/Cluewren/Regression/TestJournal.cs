using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using Cluewren.Bridge;
using Cluewren.Mcp;

namespace Cluewren.Regression;

public sealed class TrialEntry(Attempt attempt)
{
    public Attempt Attempt => attempt;
    public Verdict Verdict { get; private set; } = Verdict.NotRun;
    public Reason Reason { get; private set; } = Reason.None;
    public TrialExecution? Execution { get; private set; }
    public string? Diagnostics => Execution?.Result.Reasons.Any(r => r is
        Reason.CompileError or Reason.DescribeException or Reason.KitException or Reason.TeardownError or Reason.ChildExit) == true
        ? $".cluewren/runs/{attempt.Id:D}/work/compiler.log" : null;

    public void NotRun(Reason reason)
    {
        if (Verdict == Verdict.NotRun)
        {
            _checkpoint = null;
            Reason = reason;
        }
    }

    public void Begin()
    {
        _checkpoint = null;
        Verdict = Verdict.Running;
    }

    public void Complete(TrialExecution execution)
    {
        _checkpoint = null;
        Execution = execution;
        Reason = execution.Result.Primary;
        Verdict = execution.Result.Verdict;
    }

    const int MaxCheckpointBytes = 16 * 1024 * 1024 / TestSuite.MaxAttempts;
    // The enclosing report and its attempts array consume two levels of the JSON depth limit.
    static readonly JsonSerializerOptions EntryFormat = new(TestJson.Format) { MaxDepth = TestJson.Format.MaxDepth - 2 };
    static readonly EncodedReport TooLarge = new([]);
    EncodedReport? _checkpoint;

    internal object Checkpoint()
    {
        if (Verdict == Verdict.Running || ReferenceEquals(_checkpoint, TooLarge)) return Report();
        if (_checkpoint != null) return _checkpoint;

        var snapshot = new EncodedReport(JsonSerializer.SerializeToUtf8Bytes(Report(), EntryFormat));
        _checkpoint = snapshot.Bytes.Length <= MaxCheckpointBytes ? snapshot : TooLarge;
        return snapshot;
    }

    [JsonConverter(typeof(ReportConverter))]
    sealed record EncodedReport(byte[] Bytes);

    sealed class ReportConverter : JsonConverter<EncodedReport>
    {
        public override EncodedReport Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, EncodedReport report, JsonSerializerOptions options) =>
            writer.WriteRawValue(report.Bytes, skipInputValidation: true);
    }

    public object Report()
    {
        var test = attempt.Test;
        var evidence = Execution?.Evidence ?? [];
        var blocking = evidence.LastOrDefault(e => e.Item.State != "met")?.Item.Id;
        return new
        {
            trialId = attempt.Id, caseId = test.Id, attempt.Number, status = Results.Name(Verdict),
            reason = Reason.Code(), reasons = Execution?.Result.Reasons.Select(r => r.Code()),
            diagnostics = Diagnostics, detail = Execution?.Detail,
            seconds = Execution?.Seconds, startMap = Execution?.StartMap, cleanup = Execution?.ChildCleanup,
            items = test.Items.Select((id, index) =>
            {
                var e = evidence.ElementAtOrDefault(index);
                return new
                {
                    id, state = e?.Item.State ?? "notEvaluated", e?.Item.SampleId, e?.Item.OperationId,
                    e?.Sample, blockedBy = e == null ? blocking : null, reason = e == null ? Reason.Code() : null,
                };
            }),
        };
    }
}

public sealed class TestJournal(TestPlan plan, SuiteFiles files, string planSha256, string project, Guid runId,
    LocalFolder aggregate)
{
    readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    public Guid Id => runId;
    public TestBaseline? Baseline { get; set; }
    public TrialEntry[] Trials { get; } = plan.Attempts.Select(a => new TrialEntry(a)).ToArray();
    readonly List<Reason> _errors = [];
    public IReadOnlyList<Reason> Errors => _errors;
    public void AddError(Reason reason)
    {
        if (!_errors.Contains(reason)) _errors.Add(reason);
    }
    public bool Interrupted { get; set; }
    public string JunitStatus { get; set; } = "notRequested";
    public string? JunitSha256 { get; internal set; }
    public int Exit => Results.Exit(Trials.Select(t => t.Verdict), Interrupted, Errors.Count > 0);
    public string[] Inconsistent => Trials.Where(t => t.Verdict is Verdict.Passed or Verdict.Failed or Verdict.Inconclusive)
        .GroupBy(t => t.Attempt.Test.Id).Where(group => group.Select(t => t.Verdict).Distinct().Count() > 1)
        .Select(group => group.Key).ToArray();

    public Dictionary<string, int> Counts => Enum.GetValues<Verdict>()
        .ToDictionary(Results.Name, v => Trials.Count(t => t.Verdict == v));

    public void Save(bool complete = false) => Write(complete, reuse: false);

    // Between checkpoints the runner only changes trials through Begin, Complete and NotRun.
    public void SaveCheckpoint() => Write(complete: false, reuse: Trials.Length > 1);

    void Write(bool complete, bool reuse)
    {
        try
        {
            var data = new
            {
                schemaVersion = 1, runId, complete, startedUtc = _started, updatedUtc = DateTimeOffset.UtcNow,
                os = Environment.OSVersion.VersionString, cliVersion = BridgeServer.Version, kitVersion = PlaytestRun.KitVersion,
                project, mode = "stateless", git = "unknown", baseline = Baseline, inputHashes = files.Hashes,
                planSha256, suiteTimeoutSeconds = plan.Seconds,
                attempts = reuse ? Trials.Select(t => t.Checkpoint()) : Trials.Select(t => t.Report()),
                counts = Counts,
                suiteErrors = Errors.Select(e => e.Code()), interrupted = Interrupted, inconsistentCases = Inconsistent,
                junit = JunitStatus, junitSha256 = JunitSha256, exitCode = complete ? (int?)Exit : null,
            };
            AtomicReport.Write(aggregate, "results.json", true, stream =>
                JsonSerializer.Serialize(stream, data, TestJson.Format));
        }
        catch (Exception e)
        {
            throw new TestError(Reason.OutputError, "Cannot update results.json.", e);
        }
    }
}

static class AtomicReport
{
    public static void Write(LocalFolder folder, string name, bool replace, Action<Stream> write)
    {
        LocalFolder.CheckPart(name);
        var file = LocalFolder.Full(Path.Combine(folder.Root, name));
        var random = Guid.NewGuid().ToString("N") + ".tmp";
        var temp = LocalFolder.Full(Path.Combine(folder.Root, random));
        var owned = false;
        try
        {
            using (var stream = folder.Create(random, privateReport: true))
            {
                owned = true;
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            var until = Environment.TickCount64 + 2000;
            while (true)
            {
                try { File.Move(temp, file, replace); owned = false; return; }
                // A scanner can briefly hold the temporary file or an existing report without FILE_SHARE_DELETE.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException &&
                    (e.HResult & 0xffff) is 5 or 32 or 33 && Environment.TickCount64 < until)
                {
                    Thread.Sleep(25);
                }
            }
        }
        finally
        {
            if (owned)
            {
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Keep the primary publication error if cleanup also fails.
                }
            }
        }
    }
}

public sealed class JunitOutput : IDisposable
{
    readonly LocalFolder _parent;
    readonly string _name;
    public string Directory => _parent.Root;

    public JunitOutput(string path, LocalFolder project)
    {
        path = LocalFolder.Full(path);
        _name = Path.GetFileName(path);
        var key = ProjectScope.KeyOf(project.Root) ?? throw new TestError(Reason.InvalidPath);
        LocalFolder.CheckPart(_name);
        var parent = Path.GetDirectoryName(path) ?? throw new TestError(Reason.InvalidPath);
        LocalFolder.Full(Path.Combine(parent, new string('x', 32) + ".tmp"));
        _parent = new LocalFolder(parent, key);
        try
        {
            TestError.Require(!project.HasAncestor(parent) && parent != Path.GetPathRoot(parent), Reason.InvalidPath,
                "Use a dedicated JUnit directory outside the game and its ancestors.");
            TestError.Require(!System.IO.Directory.EnumerateFileSystemEntries(parent, _name).Any(), Reason.InvalidPath,
                "JUnit output already exists. Choose a new filename.");
        }
        catch { _parent.Dispose(); throw; }
    }

    public void Publish(TestJournal? journal, Reason? error = null)
    {
        TrialEntry[] trials = journal?.Trials ?? [];
        var problem = error ?? journal?.Errors.FirstOrDefault();
        if ((problem == null || problem == Reason.None) && journal?.Interrupted == true)
            problem = Reason.Cancelled;
        if (problem == null || problem == Reason.None)
            problem = trials.All(t => t.Verdict == Verdict.NotRun) ? Reason.InvalidResult : null;
        using var hash = SHA256.Create();
        AtomicReport.Write(_parent, _name, false, stream =>
        {
            using var output = new CryptoStream(stream, hash, CryptoStreamMode.Write, leaveOpen: true);
            using var xml = XmlWriter.Create(output, new XmlWriterSettings { Encoding = TestJson.Utf8, Indent = true });
            xml.WriteStartElement("testsuite");
            xml.WriteAttributeString("name", "Cluewren");
            void Count(string name, int count) => xml.WriteAttributeString(name, XmlConvert.ToString(count));
            Count("tests", trials.Length + (problem.HasValue ? 1 : 0));
            Count("failures", trials.Count(t => t.Verdict == Verdict.Failed));
            Count("errors", trials.Count(t => t.Verdict is Verdict.Error or Verdict.Inconclusive
                or Verdict.Cancelled or Verdict.Running) + (problem.HasValue ? 1 : 0));
            Count("skipped", trials.Count(t => t.Verdict == Verdict.NotRun));
            void Item(string id, Verdict verdict, Reason reason, double seconds)
            {
                xml.WriteStartElement("testcase");
                xml.WriteAttributeString("name", id);
                xml.WriteAttributeString("classname", "Cluewren");
                xml.WriteAttributeString("time", seconds.ToString("0.000000", CultureInfo.InvariantCulture));
                if (verdict != Verdict.Passed)
                {
                    xml.WriteStartElement(verdict switch
                    {
                        Verdict.Failed => "failure",
                        Verdict.NotRun => "skipped",
                        _ => "error",
                    });
                    xml.WriteAttributeString("type", reason.Code());
                    xml.WriteAttributeString("message", reason.Code());
                    xml.WriteEndElement();
                }
                xml.WriteEndElement();
            }
            foreach (var entry in trials)
            {
                var test = entry.Attempt;
                TestError.Require(TestSuite.Id(test.Test.Id));
                Item(test.Test.Id + "#" + XmlConvert.ToString(test.Number), entry.Verdict, entry.Reason,
                    entry.Execution?.Seconds ?? 0);
            }
            if (problem is { } issue)
                Item("__suite__", Verdict.Error, issue, 0);
            xml.WriteEndElement();
        });
        if (journal != null)
            journal.JunitSha256 = Convert.ToHexStringLower(hash.Hash!);
    }

    public void Dispose() => _parent.Dispose();
}
