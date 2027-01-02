using System.Text;
using Cluewren;
using Cluewren.Bridge;
using Cluewren.Decisions;
using Cluewren.Kit;
using Cluewren.Mcp;
using Cluewren.Sandbox;
using Cluewren.Regression;

const string Usage = """
    usage:
      cluewren connect claude|codex [--remove]   set up your own agent to use Cluewren
      cluewren connect codex --approve-tools     the same, and Codex calls Cluewren's tools without asking
      cluewren mcp                               the MCP server your agent starts
      cluewren status [--project <folder>] [--host editor|game]
                                                 check for a matching host once and print JSON without connecting
      cluewren run <run folder> [seconds] [--project <folder>] [--host editor|game] [--connect-timeout-seconds <n>]
                                                 play <run folder>/harness.cs once, without an agent, in the
                                                 editor or built game of <folder> (default: this folder, inside
                                                 or around it)
                                                 use --host to wait for only the editor or only a built game
                                                 play for 30 seconds by default (limited to 5 through 360)
                                                 optional connection limit of 1 to 4294967 whole seconds
      cluewren test [--project <folder>] [--list | [[--case <id>]... | --retry-from <run-id>] [--repeat <n>]
                    [--suite-timeout-seconds <n>] [--plan | [--expect-plan <sha256>] [--junit <new absolute file>]]]
                                                 run checked-in Unity tests on Windows 11 x64
                                                 repeat --case for distinct IDs in the order to run them
                                                 --retry-from selects failed or inconclusive cases in a completed run
                                                 in this project, once each by default
                                                 --plan prints JSON without connecting to Unity
                                                 --expect-plan checks that the inputs and settings still match
      cluewren --help                            show help. You can also use -h or --help after a command
      cluewren --version                         this build's version
    """;

switch (args)
{
    case ["mcp"]:
        return await ServeMcp();
    case ["connect", "claude" or "codex"]:
        return new Connect(Console.WriteLine).Add(args[1]);
    case ["connect", "claude" or "codex", "--remove"]:
        return new Connect(Console.WriteLine).Remove(args[1]);
    case ["connect", "codex", "--approve-tools"]:
        return new Connect(Console.WriteLine).Add("codex", approveTools: true);
    case ["describer", ..]:
        Console.WriteLine(Connect.DescriberInstructions());
        return 0;
    case ["connect", "claude" or "codex", "--help" or "-h"]:
    case ["connect" or "mcp" or "run" or "test" or "status", "--help" or "-h"]:
    case ["--help" or "-h", ..]:
        Console.WriteLine(Usage);
        return 0;
    case ["status", ..]:
        return HostStatus.Run(args[1..], Environment.CurrentDirectory, Rendezvous.DefaultFolder, Console.Out, Console.Error);
    case ["run", _, ..]:
        if (SandboxSetting() is not { } sandbox)
            return 2;
        return await WithCancellation(ct => RunCommand.RunAsync(args[1..], sandbox, Rendezvous.DefaultFolder, ct));
    case ["test", ..]:
        return await WithCancellation(ct => TestCommand.Run(args[1..], Console.Out, Console.Error, ct));
    case ["--version", ..]:
        Console.WriteLine($"cluewren {McpServer.Version}");
        return 0;
    default:
        Console.Error.WriteLine(Usage);
        return 2;
}

static SandboxMode? SandboxSetting()
{
    var setting = Environment.GetEnvironmentVariable(SandboxStarter.Setting);
    var mode = SandboxStarter.ModeFrom(setting);
    if (mode is null)
        Console.Error.WriteLine($"{SandboxStarter.Setting}={setting} isn't a setting: leave it unset, or set it to auto or required.");
    return mode;
}

static async Task<int> ServeMcp()
{
    if (SandboxSetting() is not { } sandbox)
        return 2;
    var utf8 = new UTF8Encoding(false);
    try
    {
        using var pipe = McpOutput.Open();
        var output = new StreamWriter(pipe, utf8) { AutoFlush = true };
        Console.SetOut(Console.Error);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        await using var server = new McpServer(output) { Sandbox = sandbox };
        await server.ServeAsync(input, stopOnEnd: true).ConfigureAwait(false);
        return 0;
    }
    catch (Exception e) when (e is IOException or TimeoutException)
    {
        Console.Error.WriteLine("The MCP connection closed or stalled before all replies were sent.");
        return 2;
    }
}

static async Task<int> WithCancellation(Func<CancellationToken, Task<int>> action)
{
    using var stop = new CancellationTokenSource();
    void Cancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        if (stop.IsCancellationRequested) return;
        try { stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }
    Console.CancelKeyPress += Cancel;
    try { return await action(stop.Token); }
    finally { Console.CancelKeyPress -= Cancel; }
}

namespace Cluewren
{
    public static class RunCommand
    {
        public static async Task<int> RunAsync(string[] args, SandboxMode sandbox, string rendezvousFolder, CancellationToken ct)
        {
            RunOptions options;
            try { options = RunOptions.Parse(args); }
            catch (ArgumentException e)
            {
                Console.Error.WriteLine(e.Message);
                return 2;
            }
            if (!File.Exists(Path.Combine(options.Folder, "harness.cs")))
            {
                Console.Error.WriteLine("Give the run folder that contains harness.cs.");
                return 2;
            }

            var secret = Handshake.NewSecret();
            var scope = options.Project is null
                ? ProjectScope.Related(Environment.CurrentDirectory)
                : ProjectScope.ExactlyAt(options.Project);
            await using var server = await BridgeServer.StartAsync(secret, scope, requiredHost: options.Host);
            server.Refusing += refusal => Console.WriteLine($"Refused an editor: {refusal}");
            Invitation? invitation = null;
            try
            {
                var link = await ConnectAsync();
                return await PlayAsync(link, options.Folder, options.Seconds, sandbox, ct);
            }
            catch (OperationCanceledException)
            {
                return 130;
            }
            catch (RendezvousException) when (ct.IsCancellationRequested)
            {
                return 130;
            }
            catch (RendezvousException e)
            {
                Console.Error.WriteLine($"The run didn't start: {e.Message}");
                return 1;
            }
            finally
            {
                if (invitation is not null)
                    Rendezvous.Withdraw(invitation.Path, invitation.Invite);
            }

            async Task<BridgeLink> ConnectAsync()
            {
                using var connecting = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (options.ConnectTimeout is { } wait)
                    connecting.CancelAfter(wait);
                try
                {
                    Console.WriteLine($"Looking for {EditorAdvert.Target(options.Host)} whose project is {scope.Described}");
                    var chosen = await Rendezvous.ChooseAsync(rendezvousFolder, scope, BridgeServer.Protocol,
                        Console.WriteLine, connecting.Token, options.Host);
                    server.Expect(ProjectScope.ExactlyThe(chosen.Folder));
                    connecting.Token.ThrowIfCancellationRequested();
                    var editor = chosen.Editor;
                    invitation = Rendezvous.Invite(rendezvousFolder, editor, server.Url, secret, BridgeServer.Protocol);
                    Console.WriteLine($"Invited the {editor.Kind} of {editor.ProjectDir} ({editor.Engine}) to {server.Url}");
                    var link = await server.NextLinkAsync(connecting.Token);
                    connecting.Token.ThrowIfCancellationRequested();
                    return link;
                }
                catch (Exception e) when (connecting.IsCancellationRequested && !ct.IsCancellationRequested
                    && e is RendezvousException or OperationCanceledException)
                {
                    var target = EditorAdvert.Target(options.Host);
                    var stage = invitation is null ? $"find {target} for this project" : $"connect to {target} after inviting it";
                    throw new RendezvousException($"Cluewren could not {stage} within {options.ConnectTimeout?.TotalSeconds:0} s.", "missing");
                }
            }
        }

        public static async Task<int> PlayAsync(BridgeLink link, string runFolder, double seconds, SandboxMode sandbox,
            CancellationToken ct)
        {
            try
            {
                await using var jev = ApiKeys.Locate(ApiKeys.TypeSafeKey) is var (key, from)
                    ? new JevClient(JevOptions.FromSettings(key) with { KeyFrom = from }) : null;
                await using var host = new HarnessHost(new HostOptions(link, runFolder)
                {
                    Decider = jev, Say = Console.WriteLine, Mode = sandbox, Before = HostOptions.HoldBefore(link),
                });
                var (map, problem) = await host.StartMapAsync(ct).ConfigureAwait(false);
                if (problem is not null)
                {
                    Console.WriteLine(problem);
                    return 1;
                }
                try
                {
                    var differences = await PlaytestRun.StartGameAsync(link, map, ct).ConfigureAwait(false);
                    if (differences.Count > 0)
                        Console.WriteLine("How the game that plays differs from the files on disk:");
                    foreach (var difference in differences)
                        Console.WriteLine($"- {difference}");
                }
                catch (Exception e) when (e is InvalidOperationException or GameException or GameDisconnectedException)
                {
                    Console.Error.WriteLine($"The run didn't start: {e.Message}");
                    return 1;
                }
                link.Send(json => json.WriteString("type", "run_started"));
                var result = await host.RunHarnessAsync(seconds, ct: ct).ConfigureAwait(false);
                Console.WriteLine($"sandbox: {result.Sandbox}");
                Console.WriteLine($"state: {result.State} reason: {result.Reason} decisions: {result.Decisions}");
                Console.WriteLine(result.Text);
                Console.WriteLine(result.Stats?.GetRawText());
                return result.Played ? 0 : 1;
            }
            catch (OperationCanceledException)
            {
                return 130;
            }
            catch (SandboxException e)
            {
                Console.Error.WriteLine($"The sandbox failed: {e.Message}");
                return 1;
            }
            catch (DecisionException e)
            {
                Console.Error.WriteLine($"The run didn't start: {e.Message}");
                return 1;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"The run couldn't use its files: {e.Message}");
                return 1;
            }
        }
    }
}
