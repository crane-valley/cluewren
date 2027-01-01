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
            using var scope = target.Project is null ? ProjectScope.Related(workingFolder) : ProjectScope.ExactlyAt(target.Project);
            var editors = Rendezvous.ReadEditors(rendezvousFolder, removeStale: false);
            var (choice, status) = Rendezvous.Assess(scope, editors, rendezvousFolder, BridgeServer.Protocol, target.Host);
            using var folder = choice.Chosen?.Folder;
            var result = new JsonObject { ["status"] = status };
            if (choice.Chosen?.Editor is { } editor)
            {
                result["engine"] = editor.Engine is "unity" or "unreal" or "godot" ? editor.Engine : "unknown";
                result["host"] = EditorAdvert.IsHost(editor.Host) ? editor.Host : "unknown";
            }
            output.WriteLine(result.ToJsonString());
            return choice.Chosen is null ? 1 : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error.WriteLine("Could not check local Cluewren hosts.");
            return 2;
        }
    }
}
