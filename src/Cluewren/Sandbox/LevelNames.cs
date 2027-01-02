using System.Text.Json;
using Cluewren.Kit;

namespace Cluewren.Sandbox;

static class LevelNames
{
    const int MaxListed = 12;
    const int MaxClosest = 3;
    const int MaxCompared = 100;

    public static async Task<GameException> ExplainAsync(IGameLink link, GameException refused, string asked, CancellationToken ct)
    {
        IReadOnlyList<string> levels;
        try
        {
            using var answer = await link.RequestAsync("levels", (Action<Utf8JsonWriter>?)null, null, ct).ConfigureAwait(false);
            levels = GameValue.Of(answer.Result)["levels"].Strings();
        }
        catch (Exception e) when (e is GameException or GameDisconnectedException)
        {
            return refused;
        }
        if (levels.Count == 0 || levels.Any(level => refused.Message.Contains(level, StringComparison.Ordinal)))
            return refused;
        var closest = levels.Select(level => (Level: level, Distance: Distance(Name(asked), Name(level))))
            .Where(one => one.Distance is not null).OrderBy(one => one.Distance).Take(MaxClosest).Select(one => one.Level).ToList();
        var more = levels.Count > MaxListed ? $" (and {levels.Count - MaxListed} more)" : "";
        return new GameException(refused.Status, refused.Message.TrimEnd('.') + (closest.Count > 0
            ? $". Closest: {string.Join(", ", closest)}." : $". The project's levels: {string.Join(", ", levels.Take(MaxListed))}{more}."));
    }

    static string Name(string level)
    {
        var name = level.Trim().Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        return (name.LastIndexOf('.') is > 0 and var dot ? name[..dot] : name).ToLowerInvariant();
    }

    static int? Distance(string asked, string name)
    {
        if (asked.Length == 0 || asked.Length > MaxCompared || name.Length > MaxCompared)
            return null;
        if (asked == name)
            return 0;
        if (Math.Min(asked.Length, name.Length) > 2 && (name.Contains(asked) || asked.Contains(name)))
            return 1;
        var row = Enumerable.Range(0, name.Length + 1).ToArray();
        for (var i = 1; i <= asked.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= name.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + (asked[i - 1] == name[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[^1] <= (Math.Max(asked.Length, name.Length) + 2) / 3 ? row[^1] : null;
    }
}
