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
        var result = Describe(status, status switch
        {
            "missing" => "Check the project and host options. Open the project in its editor with the Cluewren plugin enabled, "
                + "or start the built game with its connect flag.",
            "ambiguous" => "Select one project by the full path of its folder.",
            "incompatible" => "Install the plugin and the cluewren command from the same release.",
            "busy" => "Another agent session is playing this game. Wait for it to finish.",
            _ => null,
        });
        if (choice.Chosen?.Editor is { } editor)
        {
            result["engine"] = editor.Engine is "unity" or "unreal" or "godot" or "taktvale" ? editor.Engine : "unknown";
            result["host"] = EditorAdvert.IsHost(editor.Host) ? editor.Host : "unknown";
        }
        return (result.ToJsonString(), choice.Chosen is not null);
    }

    internal static JsonObject Describe(string status, string? next)
    {
        var result = new JsonObject { ["status"] = status };
        if (next is not null)
            result["next"] = next;
        return result;
    }
}
