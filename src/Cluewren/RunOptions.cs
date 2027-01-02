using System.Globalization;
using Cluewren.Bridge;

namespace Cluewren;

sealed class HostSelectionOptions
{
    public string? Project { get; private set; }
    public string? Host { get; private set; }

    public static bool IsProjectFolder(string path) => ProjectScope.IsLocalPath(path) && Directory.Exists(path);

    public bool TryRead(string[] args, ref int i)
    {
        switch (args[i])
        {
            case "--project":
                if (Project is not null || ++i == args.Length || !IsProjectFolder(args[i]))
                    throw new ArgumentException("Specify --project once with the full local path of an existing game project folder.");
                Project = args[i];
                return true;
            case "--host":
                if (Host is not null || ++i == args.Length || !EditorAdvert.IsHost(args[i]))
                    throw new ArgumentException("Specify --host once with editor or game.");
                Host = args[i];
                return true;
            default:
                return false;
        }
    }
}

public sealed record RunOptions(string Folder, double Seconds, string? Project, TimeSpan? ConnectTimeout)
{
    const int MaxTimerSeconds = (int)((uint.MaxValue - 1) / 1000);

    public string? Host { get; init; }

    public static RunOptions Parse(string[] args)
    {
        string? folder = null;
        var target = new HostSelectionOptions();
        double? seconds = null;
        TimeSpan? wait = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (target.TryRead(args, ref i))
                continue;
            if (arg == "--connect-timeout-seconds")
            {
                if (wait is not null || ++i == args.Length
                    || !int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
                    || limit is < 1 or > MaxTimerSeconds)
                    throw new ArgumentException(
                        $"Specify --connect-timeout-seconds once with a whole number from 1 to {MaxTimerSeconds}.");
                wait = TimeSpan.FromSeconds(limit);
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unknown option {arg}. See cluewren run --help.");
            }
            else if (folder is null)
            {
                folder = arg;
            }
            else if (seconds is null && double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && double.IsFinite(value) && value > 0)
            {
                seconds = value;
            }
            else
            {
                throw new ArgumentException("After the run folder, give at most one positive, finite number of seconds.");
            }
        }
        if (string.IsNullOrWhiteSpace(folder))
            throw new ArgumentException("Give the run folder that contains harness.cs.");
        return new RunOptions(folder, seconds ?? 30, target.Project, wait) { Host = target.Host };
    }
}
