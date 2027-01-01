using System.Text.Json.Nodes;
using Cluewren.Bridge;

namespace Cluewren;

public static class HostStatus
{
    public static int Run(string[] args, string workingFolder, string rendezvousFolder, TextWriter output, TextWriter error)
    {
        var target = new HostSelectionOptions();
        try
        {
            for (var i = 0; i < args.Length; i++)
                if (!target.TryRead(args, ref i))
                    throw new ArgumentException("Specify only --project and --host for status. See cluewren --help.");
        }
        catch (ArgumentException e)
        {
            error.WriteLine(e.Message);
            return 2;
        }

        try
        {
            var snapshot = Check(workingFolder, rendezvousFolder, target.Project, target.Host);
            output.WriteLine(snapshot.Json);
            return snapshot.Advertised ? 0 : 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error.WriteLine(Failure);
            return 2;
        }
    }

    internal const string Failure = "Could not check local Cluewren hosts.";

    internal static (string Json, bool Advertised) Check(string workingFolder, string rendezvousFolder,
        string? project, string? host)
    {
        using var scope = project is null ? ProjectScope.Related(workingFolder) : ProjectScope.ExactlyAt(project);
        var editors = Rendezvous.ReadEditors(rendezvousFolder, removeStale: false);
        var (choice, status) = Rendezvous.Assess(scope, editors, rendezvousFolder, BridgeServer.Protocol, host);
        using var folder = choice.Chosen?.Folder;
        var result = new JsonObject { ["status"] = status };
        if (choice.Chosen?.Editor is { } editor)
        {
            result["engine"] = editor.Engine is "unity" or "unreal" or "godot" ? editor.Engine : "unknown";
            result["host"] = EditorAdvert.IsHost(editor.Host) ? editor.Host : "unknown";
        }
        return (result.ToJsonString(), choice.Chosen is not null);
    }
}
