using System.Buffers;
using System.Reflection;
using System.Text.Json;
using Cluewren.Kit;

namespace Cluewren.Sandbox.TestChild;

sealed class TestRunner(JsonElement init, LineReader input, LineWriter output)
{
    static readonly JsonSerializerOptions Format = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    readonly string _trial = init.GetProperty("trialId").GetString()!;
    readonly int _request = init.GetProperty("requestId").GetInt32();
    int _seq, _permission;
    bool _stop;
    int _observationErrors;
    RegressionHarness? _harness;

    void Send(string kind, object payload)
    {
        var message = new
        {
            version = 1, trialId = _trial, requestId = _request, seq = checked(++_seq), kind,
            permissionGeneration = _permission, payload,
        };
        output.Write(message, static (writer, m) =>
        {
            foreach (var field in JsonSerializer.SerializeToElement(m, Format).EnumerateObject())
                field.WriteTo(writer);
        });
    }

    JsonElement Ask(string kind, object payload)
    {
        Send(kind, payload);
        if (input.Next() is not { } line)
            throw new EndOfStreamException();
        try
        {
            using var document = JsonDocument.Parse(line.Rented.AsMemory(0, line.Length));
            var ack = document.RootElement;
            if (ack.GetProperty("seq").GetInt32() != _seq || ack.GetProperty("trialId").GetString() != _trial)
                throw new InvalidDataException();
            _permission = ack.GetProperty("permissionGeneration").GetInt32();
            _stop = _permission == 3;
            return ack.GetProperty("payload").Clone();
        }
        finally { ArrayPool<byte>.Shared.Return(line.Rented); }
    }

    static void Tell(string what, Exception e)
    {
        if (e is TargetInvocationException { InnerException: { } inner })
            e = inner;
        Console.Error.WriteLine($"{what}: {e.GetType().Name}: {Fmt.Cut(e.Message, 1000)}");
    }

    void Fault(string reason) => Ask("terminal", new { endKind = "fault", reasonCode = reason, item = (object?)null });

    public int Run()
    {
        bool teardownAttempted = false;
        int Teardown()
        {
            if (teardownAttempted || _harness == null) return 0;
            teardownAttempted = true;
            try { _harness.Teardown(); return 0; }
            catch (Exception e)
            {
                Tell("teardown_error", e);
                return 1;
            }
        }

        try
        {
            TestDescription? description = null;
            string reason = "compile_error";
            try
            {
                var type = TestCompiler.Compile();
                if (type != null)
                {
                    reason = "describe_exception";
                    _harness = (RegressionHarness)Activator.CreateInstance(type)!;
                    var map = _harness.StartMap;
                    var definition = _harness.Describe();
                    if (definition?.Reads == null || definition.Items == null ||
                        definition.Reads.Any(r => r?.Id == null || r.Type == null) ||
                        definition.Items.Any(i => i?.Id == null || i.Role == null || i.Reads == null))
                        throw new InvalidDataException("Describe must return its reads and items, each with its ID, type, role and reads.");
                    var proposed = new TestDescription(map ?? "", definition);
                    // Keep malformed definitions on the preparation path so the parent can request cleanup.
                    if (definition.Reads.Length > 64 || definition.Items.Length > 33 ||
                        definition.Items.Any(i => i.Reads.Length > 64) ||
                        JsonSerializer.SerializeToUtf8Bytes(proposed, Format).Length > 65536 - 256)
                        throw new InvalidDataException("Describe returned more than 64 reads, 33 items or 64 KiB.");
                    description = proposed;
                }
            }
            catch (Exception e)
            {
                Tell(reason, e);
            }
            if (description == null)
                Ask("prepareFailed", new { reasonCode = reason });
            else
            {
                Ask("describe", description);
                if (!_stop)
                    Observe(description.Definition);
            }
            if (!_stop)
                return 2;
            int teardownErrors = Teardown();
            Send("cleanupCompleted", new
            {
                observationErrors = _observationErrors, teardownErrors, directWrites = 0, cleanupOk = teardownErrors == 0,
            });
            return 0;
        }
        catch (Exception) { return 2; }
        finally { Teardown(); }
    }

    void Observe(TestDefinition definition)
    {
        foreach (var item in definition.Items)
        {
            while (!_stop)
            {
                var response = Ask("sample", new { });
                if (_stop)
                    return;
                var sampleId = response.GetProperty("sampleId").GetInt32();
                var sample = response.GetProperty("sample").Deserialize<TestSample>(Format)!;
                bool waiting = response.GetProperty("awaitingOutcome").GetBoolean();
                int? operationId = item.InteractionKey == null ? null :
                    sample.Outcomes.GetValueOrDefault(item.InteractionKey)?.OperationId;
                CheckState state;
                TestInput[] options;
                try
                {
                    state = waiting ? CheckState.Pending : _harness!.Check(item.Id, sample);
                    options = !waiting && state == CheckState.Pending && _permission == 2
                        ? _harness!.Options(item.Id, sample, response.GetProperty("navigation")
                            .Deserialize<TestNavigation>(Format)).Take(2).ToArray() : [];
                    // A faulty check is local to its case. The parent still verifies every report independently.
                    if (state is CheckState.Met or CheckState.Mismatch)
                    {
                        var missing = item.Reads.Select(i => definition.Reads[i].Id)
                            .FirstOrDefault(id => sample.Values[id].ValueKind == JsonValueKind.Null);
                        if (missing != null)
                            throw new InvalidOperationException(
                                $"Check answered {state} while the read {missing} has no value: answer Unknown.");
                        if (item.InteractionKey != null && operationId == null &&
                            (state == CheckState.Met || item.Role != "precondition" || item.Reads.Length == 0))
                            throw new InvalidOperationException(
                                $"Check answered {state} before the interaction {item.InteractionKey} had an outcome: answer Pending.");
                    }
                    if (!Enum.IsDefined(state))
                        throw new InvalidOperationException("Check must answer Pending, Met, Mismatch or Unknown.");
                    if (options.Any(o => o?.Kind == null || o.Control == null))
                        throw new InvalidOperationException("Options returned an input without a kind or a control.");
                }
                catch (Exception e)
                {
                    Tell($"kit_exception: {item.Id}", e);
                    _observationErrors++;
                    Fault("kit_exception");
                    return;
                }

                if (state == CheckState.Pending)
                {
                    Ask("discard", new { sampleId });
                    if (_stop)
                        return;
                    if (options.Length > 1)
                    {
                        Console.Error.WriteLine($"no_policy: {item.Id}: Options returned more than one input.");
                        Fault("no_policy");
                        return;
                    }
                    if (options.Length == 1)
                    {
                        var option = options[0];
                        // Reject unbounded strings before an oversized frame can prevent the stop handshake.
                        if (option.Kind.Length > 64 || option.Control.Length > 64 || option.InteractionKey?.Length > 64)
                        {
                            Console.Error.WriteLine($"forbidden_operation: {item.Id}: an input's names take up to 64 characters.");
                            Fault("forbidden_operation");
                            return;
                        }
                        Ask("input", option);
                    }
                    continue;
                }
                var report = new
                {
                    item.Id, state = state.ToString().ToLowerInvariant(), sampleId, operationId,
                };
                if (state == CheckState.Met && item.Role != "expectation")
                {
                    Ask(item.Role == "initial" ? "initialChecked" : "itemFinalized", report);
                    break;
                }
                string end = item.Role == "initial" ? "initial_state" :
                    state == CheckState.Unknown ? "unknown" : item.Role == "precondition" ? "blocked" :
                    state == CheckState.Met ? "satisfied" : "mismatch";
                Ask("terminal", new { endKind = end, reasonCode = end, item = report });
                return;
            }
            if (_stop)
                return;
        }
    }
}
