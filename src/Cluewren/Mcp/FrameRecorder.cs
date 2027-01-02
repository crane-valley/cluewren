using System.Buffers.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Cluewren.Bridge;
using Cluewren.Kit;
using Cluewren.Sandbox;

namespace Cluewren.Mcp;

public sealed record FramePick(string Text, IReadOnlyList<byte[]> Jpegs);

// Frames stay in this process's memory: ADR 0003 keeps no recording on disk and sends none anywhere.
public sealed class FrameRecorder : IEpisodeRecorder, IAsyncDisposable
{
    public const int MaxFrames = 12;
    public const int DefaultFrames = 8;
    public const int MaxFps = 20;
    public const int DefaultFps = 5;
    const int MaxDim = 960;
    const int Quality = 75;
    const long DefaultKeptBytes = 160L << 20;
    const int MaxKeptFrames = MaxFps * 60 * 60;
    const int MaxEncodedImageBytes = 3_000_000;
    const double Margin = 0.5;

    readonly record struct Frame(double? T, double Wall, byte[] Jpeg);
    readonly record struct Episode(double Start, long RejectedBefore, double? End = null, long? RejectedThrough = null);

    readonly BridgeLink _link;
    readonly long _keptBytes;
    readonly Queue<Frame> _frames = new();
    readonly Dictionary<int, Episode> _spans = [];
    readonly CancellationTokenSource _stop = new();
    readonly Task _reading;
    readonly object _gate = new();
    long _bytes;
    double _droppedBefore;
    volatile string? _missing = "no picture came";
    long _rejectedPictures;

    public FrameRecorder(BridgeLink link, long? keptBytes = null)
    {
        _link = link;
        _keptBytes = keptBytes ?? DefaultKeptBytes;
        _reading = ReadAsync(_stop.Token);
    }

    static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public bool CanFilm => _link.Features.Contains("media");

    public string? Missing => CanFilm ? _missing : "this build of the game can't capture its picture";

    public async Task FilmAsync(int fps = DefaultFps, CancellationToken ct = default)
    {
        if (!CanFilm)
            return;
        try
        {
            using var answer = await _link.RequestAsync("record", json =>
            {
                json.WriteString("action", "start");
                json.WriteNumber("fps", Math.Clamp(fps, 1, MaxFps));
                json.WriteNumber("max_dim", MaxDim);
                json.WriteNumber("quality", Quality);
            }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            _missing = null;
        }
        catch (Exception e) when (e is GameException or GameDisconnectedException)
        {
            _missing = e.Message;
        }
    }

    async Task ReadAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var message in _link.Messages.ReadAllAsync(ct).ConfigureAwait(false))
                using (message)
                    if (message.RootElement.TryGetProperty("type", out var type) && type.ValueEquals("frame"))
                        Keep(message.RootElement);
        }
        catch (OperationCanceledException)
        {
        }
    }

    static bool FitsImageBudget(JsonElement data)
    {
        // Count an escaped base64 character once, without allocating the decoded picture first.
        var raw = JsonMarshal.GetRawUtf8Value(data)[1..^1];
        var length = raw.Length;
        while (length > MaxEncodedImageBytes)
        {
            var at = raw.IndexOf((byte)'\\');
            if (at < 0)
                return false;
            var escape = raw[at + 1] == 'u' ? 6 : 2;
            length -= escape - 1;
            raw = raw[(at + escape)..];
        }
        return true;
    }

    byte[]? Picture(JsonElement frame)
    {
        if (!frame.TryGetProperty("jpeg", out var data) || data.ValueKind != JsonValueKind.String || !FitsImageBudget(data))
            return null;
        try
        {
            return data.TryGetBytesFromBase64(out var jpeg) && jpeg.Length > 0 && jpeg.Length <= _keptBytes ? jpeg : null;
        }
        catch (InvalidOperationException)
        {
            // JSON accepts an unpaired surrogate but the base64 reader throws while unescaping it.
            return null;
        }
    }

    public void Keep(JsonElement frame)
    {
        var wall = Now;
        if (frame.ValueKind != JsonValueKind.Object ||
            (frame.TryGetProperty("wall", out var at) && at.ValueKind == JsonValueKind.Number &&
                (!at.TryGetDouble(out wall) || !double.IsFinite(wall))) ||
            Picture(frame) is not { } jpeg)
        {
            lock (_gate)
                _rejectedPictures++;
            return;
        }
        var t = frame.TryGetProperty("t", out var time) && time.ValueKind == JsonValueKind.Number &&
            time.TryGetDouble(out var seconds) && double.IsFinite(seconds) ? seconds : (double?)null;
        lock (_gate)
        {
            _frames.Enqueue(new Frame(t, wall, jpeg));
            _bytes += jpeg.Length;
            while (_bytes > _keptBytes || _frames.Count > MaxKeptFrames)
            {
                var oldest = _frames.Dequeue();
                _bytes -= oldest.Jpeg.Length;
                _droppedBefore = oldest.Wall;
            }
        }
    }

    // Once for an episode: a harness that marked its beginning again would move what was filmed before out of reach.
    public void Begin(int episode)
    {
        lock (_gate)
            _spans.TryAdd(episode, new Episode(Now, _rejectedPictures));
    }

    public void Forget(int episode)
    {
        lock (_gate)
            _spans.Remove(episode);
    }

    public void End(int episode)
    {
        lock (_gate)
            if (_spans.TryGetValue(episode, out var span))
                _spans[episode] = span with { End = Now, RejectedThrough = _rejectedPictures };
    }

    public FramePick Pick(int episode, double? start, double? end, int? count)
    {
        var label = $"episode {episode}";
        Frame[] frames;
        double dropped;
        Episode span;
        bool rejected;
        lock (_gate)
        {
            if (!_spans.TryGetValue(episode, out span))
                return new FramePick(episode > 0 ? $"No episode {episode} has been played in this run."
                    : "No episode has been played yet: run_harness first (its frames are what can be looked at).", []);
            var first = span.Start - Margin;
            var last = (span.End ?? Now) + Margin;
            frames = _frames.Where(frame => frame.Wall >= first && frame.Wall <= last).ToArray();
            dropped = _droppedBefore;
            rejected = (span.RejectedThrough ?? _rejectedPictures) > span.RejectedBefore;
        }
        if (frames.Length == 0)
        {
            if (span.End <= dropped)
                return new FramePick($"The frames of {label} aren't kept any more (only the last minutes of play are): play it again, then look at it.", []);
            if (rejected)
                return new FramePick($"No frames of {label}. The game sent invalid or oversized pictures during this episode.", []);
            return new FramePick($"No frames of {label}: the game wasn't filmed while it played ({Missing ?? "no picture came: was its window minimized or hidden?"}).", []);
        }
        var note = count > MaxFrames ? $"Asked for {count} frames: {MaxFrames} is the most at once. " : "";
        if (start is not null || end is not null)
        {
            var (low, high) = (start ?? double.MinValue, end ?? double.MaxValue);
            var shown = frames.Where(frame => frame.T >= low && frame.T <= high).ToArray();
            var (before, after) = (frames.Where(frame => frame.T < low).ToArray(), frames.Where(frame => frame.T > high).ToArray());
            if (shown.Length == 0 && low <= high && before.Length > 0 && after.Length > 0)
            {
                shown = [before.MaxBy(frame => frame.T), after.MinBy(frame => frame.T)];
                note = string.Create(CultureInfo.InvariantCulture,
                    $"No frame shows game times {start} to {end} s: these are the nearest before and after. ");
            }
            if (shown.Length == 0)
            {
                var times = frames.Where(frame => frame.T is not null).Select(frame => frame.T!.Value).ToArray();
                var there = times.Length > 0
                    ? string.Create(CultureInfo.InvariantCulture, $" (its frames show game times {times.Min():F2} to {times.Max():F2} s)") : "";
                return new FramePick(string.Create(CultureInfo.InvariantCulture, $"No frames of {label} show game times {start} to {end}{there}."), []);
            }
            frames = shown;
        }
        var chosen = Spread(frames, Math.Clamp(count ?? DefaultFrames, 1, MaxFrames));
        var (whole, wanted) = (chosen.Length, chosen.Length);
        while (wanted > 1 && chosen.Sum(frame => Base64.GetMaxEncodedToUtf8Length(frame.Jpeg.Length)) > MaxEncodedImageBytes)
            chosen = Spread(frames, --wanted);
        if (chosen.Length < whole)
            note += $"{whole - chosen.Length} fewer {(whole - chosen.Length == 1 ? "frame" : "frames")} than asked for: more don't fit in one answer. ";
        var at = string.Join(", ", chosen.Select(frame => frame.T is { } t ? t.ToString("F2", CultureInfo.InvariantCulture) : "?"));
        return new FramePick($"{note}{chosen.Length} frames of {frames.Length} ({label}), in order, at game times {at} s:",
            chosen.Select(frame => frame.Jpeg).ToArray());
    }

    static Frame[] Spread(Frame[] frames, int count)
    {
        if (count >= frames.Length)
            return frames;
        if (count == 1)
            return [frames[frames.Length / 2]];
        return Enumerable.Range(0, count).Select(i => frames[(int)Math.Round(i * (frames.Length - 1.0) / (count - 1))]).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _reading.ConfigureAwait(false);
        _stop.Dispose();
        lock (_gate)
            _frames.Clear();
    }
}
