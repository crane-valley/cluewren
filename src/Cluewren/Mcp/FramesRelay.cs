using System.Buffers;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cluewren.Bridge;

namespace Cluewren.Mcp;

// Codex starts a `cluewren mcp` of its own for a subagent, and the frame describer is one: its `frames` call reaches a
// process with no run. The process that has the run answers it over a pipe only this user can open, named after the
// folder both were started in and the run named in the describer's instructions.
public sealed class FramesRelay : IAsyncDisposable
{
    const int MaxRequestBytes = 64 * 1024;
    const int MaxAnswerBytes = 8 << 20;
    static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
    };
    static readonly byte[] Newline = [(byte)'\n'];
    static readonly TimeSpan ConnectPatience = TimeSpan.FromSeconds(2);
    static readonly TimeSpan AnswerPatience = TimeSpan.FromSeconds(60);

    readonly CancellationTokenSource _closing = new();
    readonly Task _serving;

    FramesRelay(string workingFolder, string frameRun, Func<JsonObject, Task<ToolResult>> frames) =>
        _serving = ServeAsync(NameFor(workingFolder, frameRun), frameRun, frames, _closing.Token);

    // By what the folder is, not how it is spelled: two processes may spell one folder differently, and two folders
    // may differ only in case.
    public static string NameFor(string workingFolder, string frameRun)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingFolder));
        var named = ProjectScope.KeyOf(folder) ?? folder.ToLowerInvariant();
        return "cluewren-frames-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(named + "\n" + frameRun)))[..32];
    }

    public static FramesRelay Serve(string workingFolder, string frameRun, Func<JsonObject, Task<ToolResult>> frames) =>
        new(workingFolder, frameRun, frames);

    static async Task ServeAsync(string name, string frameRun, Func<JsonObject, Task<ToolResult>> frames, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var connected = false;
            try
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                connected = true;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(AnswerPatience);
                var args = await ReadLineAsync<JsonObject>(pipe, MaxRequestBytes, limit.Token).ConfigureAwait(false);
                if (args is null)
                    continue;
                // The run may be closing while this waits for it, and closing waits for this loop: the wait ends with it.
                var result = RequestedRun(args) != frameRun
                    ? ToolResult.Say("The requested frame_run does not match this run.", true)
                    : await frames(args).WaitAsync(limit.Token).ConfigureAwait(false);
                await JsonSerializer.SerializeAsync(pipe, result, Wire, limit.Token).ConfigureAwait(false);
                await pipe.WriteAsync(Newline, limit.Token).ConfigureAwait(false);
                await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (connected)
                    continue;
                try
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            catch (Exception e) when (e is JsonException or OperationCanceledException or InvalidOperationException)
            {
            }
        }
    }

    public static string? RequestedRun(JsonObject args) =>
        args["frame_run"] is JsonValue value && value.TryGetValue<string>(out var run) && Guid.TryParseExact(run, "N", out _) ? run : null;

    public static async Task<ToolResult?> AskAsync(string workingFolder, JsonObject args, CancellationToken ct)
    {
        if (RequestedRun(args) is not { } frameRun)
            return null;
        var request = JsonSerializer.SerializeToUtf8Bytes(args);
        if (request.Length > MaxRequestBytes)
            return ToolResult.Say("The frames request is too large. Send only the frame_run and frame selection.", true);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", NameFor(workingFolder, frameRun), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(ConnectPatience, ct).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(AnswerPatience);
            await pipe.WriteAsync(request, limit.Token).ConfigureAwait(false);
            await pipe.WriteAsync(Newline, limit.Token).ConfigureAwait(false);
            await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
            var result = await ReadLineAsync<ToolResult>(pipe, MaxAnswerBytes, limit.Token).ConfigureAwait(false);
            return result is { Text: not null, Images.Count: <= FrameRecorder.MaxFrames } && result.Images.All(image => image is not null)
                ? result : null;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or JsonException
                                      or FormatException or OperationCanceledException)
        {
            return null;
        }
    }

    static async Task<T?> ReadLineAsync<T>(Stream stream, int maxBytes, CancellationToken ct) where T : class
    {
        var pool = ArrayPool<byte>.Shared;
        var data = pool.Rent(64 * 1024);
        try
        {
            var used = 0;
            while (true)
            {
                if (used == maxBytes)
                {
                    // Check for a terminator without doubling the entire buffer.
                    var tail = new byte[1];
                    if (await stream.ReadAsync(tail, ct).ConfigureAwait(false) != 0 && tail[0] != '\n')
                        return null;
                    break;
                }
                if (used == data.Length)
                {
                    var larger = pool.Rent(Math.Min(used * 2, maxBytes));
                    data.CopyTo(larger, 0);
                    pool.Return(data, clearArray: true);
                    data = larger;
                }
                var room = Math.Min(data.Length, maxBytes) - used;
                var read = await stream.ReadAsync(data.AsMemory(used, room), ct).ConfigureAwait(false);
                var end = Array.IndexOf(data, (byte)'\n', used, read);
                used = end < 0 ? used + read : end;
                if (end >= 0 || read == 0)
                    break;
            }
            try
            {
                return used == 0 ? null : JsonSerializer.Deserialize<T>(data.AsSpan(0, used), Wire);
            }
            catch (ArgumentException)
            {
                // On .NET 10 the JsonObject converter reports a duplicate key as ArgumentException.
                return null;
            }
        }
        finally
        {
            pool.Return(data, clearArray: true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        await _serving.ConfigureAwait(false);
        _closing.Dispose();
    }
}
