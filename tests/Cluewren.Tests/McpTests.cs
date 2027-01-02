using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Text.RegularExpressions;
using Cluewren.Bridge;
using Cluewren.Decisions;
using Cluewren.Mcp;
using Cluewren.Sandbox;

namespace Cluewren.Tests;

public class McpServerTests
{
    [Test]
    public async Task A_run_waits_for_an_export_being_written_but_not_for_ever()
    {
        var folder = Directory.CreateTempSubdirectory("export").FullName;
        try
        {
            var patience = TimeSpan.FromSeconds(30);
            var waiting = PlaytestRun.WaitForExportAsync(folder, patience, default);
            await Task.Delay(50);
            Assert.False(waiting.IsCompleted);
            await File.WriteAllTextAsync(Path.Combine(folder, "summary.txt"), "");
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            File.Delete(Path.Combine(folder, "summary.txt"));
            await PlaytestRun.WaitForExportAsync(folder, TimeSpan.Zero, default).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    static async Task<List<JsonObject>> Talk(int replies, params string[] lines)
    {
        var output = new LineOutput();
        await using var server = new McpServer(output) { DecisionKey = "test-key" };
        await server.ServeAsync(new StringReader(string.Join('\n', lines)));
        return await output.ReadAnswers(replies);
    }

    [Test]
    public async Task Lists_the_adrs_tools_and_answers_on_stdout_alone()
    {
        var answers = await Talk(2,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","clientInfo":{"name":"claude-code"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var byId = answers.ToDictionary(answer => answer["id"]!.GetValue<int>());
        Assert.Equal("2025-06-18", byId[1]["result"]!["protocolVersion"]!.GetValue<string>());
        var listed = byId[2]["result"]!["tools"]!.AsArray();
        var tools = listed.Select(tool => tool!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(["start_run", "wait", "stop", "probe", "use_harness", "check_harness", "run_harness", "snapshot", "restart_level", "frames", "report", "host_status"], tools);
        var schema = listed[0]!["inputSchema"]!;
        Assert.Equal(["editor", "game"], schema["properties"]!["host"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.DoesNotContain("host", schema["required"]!.AsArray().Select(v => v!.GetValue<string>()));
    }

    [Test]
    public async Task A_game_tool_before_start_run_says_so()
    {
        var output = new StringWriter();
        await using var server = new McpServer(output);
        var result = await server.CallAsync("probe", new JsonObject { ["code"] = "1" });
        Assert.True(result.Error);
        Assert.Contains("start_run", result.Text);
    }

    [Test]
    public async Task A_call_that_reaches_a_stopped_server_is_told_so()
    {
        var server = new McpServer(new StringWriter());
        await server.DisposeAsync();
        var result = await server.CallAsync("probe", new JsonObject { ["code"] = "1" });
        Assert.True(result.Error);
        Assert.Contains("the server is stopping", result.Text);
    }

    [Test]
    public async Task Wait_with_nothing_going_is_no_error()
    {
        await using var server = new McpServer(new StringWriter());
        var result = await server.CallAsync("wait", []);
        Assert.False(result.Error);
    }

    [Test]
    public async Task Stop_with_nothing_going_is_no_error()
    {
        await using var server = new McpServer(new StringWriter());
        var result = await server.CallAsync("stop", []);
        Assert.False(result.Error);
        Assert.Equal("Nothing is going: no call is there to stop.", result.Text);
    }

    [Test]
    public async Task A_cancellation_with_no_call_in_progress_is_ignored()
    {
        var answers = await Talk(1,
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1,"reason":"gave up"}}""",
            """{"jsonrpc":"2.0","method":"notifications/cancelled"}""",
            """{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        Assert.Equal(2, Assert.Single(answers)["id"]!.GetValue<int>());
    }

    [Test]
    public void The_text_for_no_editor_gives_the_reason_and_the_project_the_run_takes()
    {
        var folder = Directory.CreateTempSubdirectory("cluewren-project").FullName;
        try
        {
            using (var related = ProjectScope.Related(folder))
                Assert.Equal($"The run didn't start: No editor with the Cluewren plugin is open. This run takes an editor or a built game whose "
                    + $"project is {folder}, a folder inside it or one that contains it (start_run's project names one exactly). "
                    + "Tell the user to open the game's project in its editor with the Cluewren plugin, or to start a built game: a "
                    + "Unity build made with the scripting define CLUEWREN_PLAYTEST with the flag -CluewrenConnect (and "
                    + "-CluewrenProject=<project folder> if the project has moved since the build), or a debug export of a Godot game "
                    + "with the flags -- --cluewren-connect --cluewren-project=<project folder>. Then call start_run again.",
                    McpServer.NoEditorText(related, "No editor with the Cluewren plugin is open"));
            using var exact = ProjectScope.ExactlyAt(folder);
            Assert.StartsWith($"The run didn't start: Pass `project`. This run takes an editor or a built game whose project is {folder} exactly. Tell ",
                McpServer.NoEditorText(exact, "Pass `project`."));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Test]
    public async Task A_bad_request_gets_one_error_and_the_next_line_still_works()
    {
        var answers = await Talk(11,
            "{",
            """{"jsonrpc":"2.0","id":1,"method":"ping","method":"ping"}""",
            "[]",
            """{"jsonrpc":"2.0","id":null,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":2.5,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":false,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":1,"method":42}""",
            """{"jsonrpc":"1.0","id":"v","method":"ping"}""",
            """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"clientInfo":{"name":5}}}""",
            """{"jsonrpc":"2.0","id":3,"method":"initialize","params":{"protocolVersion":false}}""",
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":"ignored"}""",
            """{"jsonrpc":"2.0","id":42,"result":{}}""",
            """{"jsonrpc":"2.0","id":43,"error":{"code":-32602,"message":"Invalid params"}}""",
            """{"jsonrpc":"2.0","id":"next","method":"ping"}""");
        Assert.All(answers, answer => Assert.Equal("2.0", (string?)answer["jsonrpc"]));
        var errors = answers.Where(a => a.ContainsKey("error")).ToList();
        Assert.All(errors, error => Assert.False(error.ContainsKey("result")));
        Assert.Equal([-32700, -32700, -32600, -32600, -32600, -32600], errors.Where(e => e["id"] is null)
            .Select(e => (int)e["error"]!["code"]!).Order());
        var codes = errors.Where(e => e["id"] is not null)
            .ToDictionary(e => e["id"]!.ToString(), e => (int)e["error"]!["code"]!);
        Assert.Equal(-32600, codes["1"]);
        Assert.Equal(-32600, codes["v"]);
        Assert.Equal(-32602, codes["2"]);
        Assert.Equal(-32602, codes["3"]);
        Assert.Empty(answers.Single(a => a["id"]?.ToString() == "next")["result"]!.AsObject());
    }

    [Test]
    public async Task A_malformed_call_is_not_an_empty_call_and_a_tool_failure_is_still_a_result()
    {
        var answers = await Talk(10,
            """{"jsonrpc":"2.0","id":1,"method":"tools/call"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":[]}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":5}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"missing"}}""",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"wait","arguments":false}}""",
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"stop","arguments":null}}""",
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"stop","arguments":["private"]}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"stop"}}""",
            """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"wait","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"snapshot"}}""");
        var byId = answers.ToDictionary(answer => (int)answer["id"]!);
        for (var id = 1; id <= 7; id++)
        {
            Assert.Equal(-32602, (int)byId[id]["error"]!["code"]!);
            Assert.False(byId[id].ContainsKey("result"));
            Assert.DoesNotContainSubstring("private", byId[id].ToJsonString());
        }
        Assert.False((bool)byId[8]["result"]!["isError"]!);
        Assert.False((bool)byId[9]["result"]!["isError"]!);
        Assert.True((bool)byId[10]["result"]!["isError"]!);
    }

    [Test]
    public async Task An_unknown_method_is_refused_by_number()
    {
        var answers = await Talk(2,
            """{"jsonrpc":"2.0","id":18446744073709551616,"method":"nope"}""",
            """{"jsonrpc":"2.0","id":"bad","method":"nope"}""");
        Assert.All(answers, answer =>
        {
            Assert.Equal(-32601, (int)answer["error"]!["code"]!);
            Assert.DoesNotContainSubstring("nope", answer.ToJsonString());
        });
        Assert.Equal(["18446744073709551616", "bad"], answers.Select(a => a["id"]!.ToString()).Order());
    }

    [Test]
    [Arguments("requird", false)]
    [Arguments("off", false)]
    [Arguments("required", true)]
    [Arguments("Auto", true)]
    public async Task The_brain_starts_only_with_a_sandbox_setting_it_knows(string setting, bool starts)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Cluewren.exe"))
        {
            ArgumentList = { "mcp" }, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["CLUEWREN_SANDBOX"] = setting;
        using var brain = System.Diagnostics.Process.Start(start)!;
        var error = brain.StandardError.ReadToEndAsync();
        _ = brain.StandardOutput.ReadToEndAsync();
        try
        {
            if (starts)
            {
                await Task.Delay(2000);
                Assert.False(brain.HasExited, brain.HasExited ? await error : "");
                brain.StandardInput.Close();
            }
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await brain.WaitForExitAsync(limit.Token);
            Assert.Equal(starts ? 0 : 2, brain.ExitCode);
            if (!starts)
                Assert.Contains("CLUEWREN_SANDBOX", await error);
        }
        finally
        {
            if (!brain.HasExited)
                brain.Kill();
        }
    }

    [Test]
    [Arguments("--version", 0, null)]
    [Arguments("--help", 0, null)]
    [Arguments("run|--help", 0, null)]
    [Arguments("run|-h", 0, null)]
    [Arguments("status|--help", 0, null)]
    [Arguments("status|-h", 0, null)]
    [Arguments("test|--help", 0, null)]
    [Arguments("test|-h", 0, null)]
    [Arguments("mcp|--help", 0, null)]
    [Arguments("mcp|-h", 0, null)]
    [Arguments("connect|--help", 0, null)]
    [Arguments("connect|-h", 0, null)]
    [Arguments("connect|claude|--help", 0, null)]
    [Arguments("connect|claude|-h", 0, null)]
    [Arguments("connect|claude|--remvoe", 2, null)]
    [Arguments("connect|claude|--remove|--remove", 2, null)]
    [Arguments("connect|claude|--remove|--help", 2, null)]
    [Arguments("connect|claude|--approve-tools", 2, null)]
    [Arguments("connect|other|--help", 2, null)]
    [Arguments("mcp|extra", 2, null)]
    [Arguments("-h", 0, null)]
    [Arguments("", 2, null)]
    [Arguments("serve", 2, null)]
    [Arguments("connect", 2, null)]
    [Arguments("run", 2, null)]
    [Arguments("run|folder", 2, "nope")]
    public async Task The_command_line_answers_what_it_knows_and_refuses_the_rest(string line, int code, string? sandbox)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Cluewren.exe"))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in line.Split('|', StringSplitOptions.RemoveEmptyEntries))
            start.ArgumentList.Add(arg);
        if (sandbox is not null)
            start.Environment["CLUEWREN_SANDBOX"] = sandbox;
        var home = Directory.CreateTempSubdirectory("cluewren-help");
        start.Environment["CLAUDE_CONFIG_DIR"] = home.FullName;
        start.Environment["PATH"] = "";
        using var cli = new System.Diagnostics.Process { StartInfo = start };
        bool started = false;
        try
        {
            started = cli.Start();
            cli.StandardInput.Close();
            var (output, error) = (cli.StandardOutput.ReadToEndAsync(), cli.StandardError.ReadToEndAsync());
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await cli.WaitForExitAsync(limit.Token);
            Assert.Empty(home.EnumerateFileSystemInfos());
            Assert.Equal(code, cli.ExitCode);
            if (line == "--version")
                Assert.Equal($"cluewren {McpServer.Version}", (await output).Trim());
            else if (code == 0)
                Assert.Contains("usage:", await output);
            else
                Assert.Contains(sandbox is null ? "usage:" : "CLUEWREN_SANDBOX", await error);
        }
        finally
        {
            if (started && !cli.HasExited)
                cli.Kill();
            home.Delete(true);
        }
    }

    [Test]
    public async Task Start_run_with_no_key_asks_for_it_without_opening_a_port()
    {
        await using var server = new McpServer(new StringWriter()) { DecisionKey = "" };
        var result = await server.CallAsync("start_run", new JsonObject { ["request"] = "x", ["kind"] = "goal" });
        Assert.True(result.Error);
        Assert.Contains("TYPESAFE_API_KEY", result.Text);
        Assert.DoesNotContainSubstring("test-key", result.Text);
    }
}

public class CompileMessageTests
{
    [Test]
    public void Problems_reach_the_agent_in_english_whatever_this_machine_speaks()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("ja-JP");
            var compiled = new Cluewren.Sandbox.HarnessCompiler(folder).CompileProbe("int x = ;", null);
            Assert.False(compiled.Ok);
            Assert.All(compiled.ProblemText, c => Assert.True(c < 128, compiled.ProblemText));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = culture;
            Directory.Delete(folder, true);
        }
    }
}

public class WordHitsTests
{
    [Test]
    public void Ranks_files_by_the_requests_words_and_names_what_is_missing()
    {
        var project = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var scripts = Directory.CreateDirectory(Path.Combine(project, "Assets", "Scripts")).FullName;
            File.WriteAllText(Path.Combine(scripts, "Jetpack.cs"), "class Jetpack { float ascend; float jetpack; }");
            File.WriteAllText(Path.Combine(scripts, "Other.cs"), "class Other { }");
            var hits = PlaytestRun.WordHits(project, "unity", "Verify that the jetpack ascends over the zeppelin")!;
            Assert.StartsWith("- Assets/Scripts/Jetpack.cs", hits[0]);
            Assert.DoesNotContain(hits, line => line.Contains("Other.cs"));
            Assert.Contains(hits, line => line.Contains("not in the project") && line.Contains("zeppelin"));
        }
        finally
        {
            Directory.Delete(project, true);
        }
    }

    [Test]
    public void Counts_non_overlapping_hits_in_each_file_after_decoding_its_own_preamble()
    {
        var project = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var scripts = Directory.CreateDirectory(Path.Combine(project, "Assets")).FullName;
            File.WriteAllText(Path.Combine(scripts, "A.cs"), new string(' ', 4094) + "ToTotoT 雪 RiVer", Encoding.Unicode);
            File.WriteAllText(Path.Combine(scripts, "B.cs"), "TOTO", Encoding.UTF32);
            File.WriteAllText(Path.Combine(scripts, "C.cs"), "RiVer River", Encoding.BigEndianUnicode);
            File.WriteAllText(Path.Combine(scripts, "D.cs"), "");
            var hits = PlaytestRun.WordHits(project, "unity", "toto river")!;
            Assert.Equal(["- Assets/A.cs (toto: 1, river: 1)", "- Assets/C.cs (river: 2)", "- Assets/B.cs (toto: 1)"], hits);
        }
        finally
        {
            Directory.Delete(project, true);
        }
    }

    [Test]
    public void Keeps_the_last_hit_at_the_byte_limit_and_skips_a_file_one_byte_over_it()
    {
        var project = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var scripts = Directory.CreateDirectory(Path.Combine(project, "Assets")).FullName;
            var spaces = new string(' ', 2_000_000 - 4);
            File.WriteAllText(Path.Combine(scripts, "A.txt"), spaces + "GATE");
            File.WriteAllText(Path.Combine(scripts, "B.txt"), spaces + "tower");
            var hits = PlaytestRun.WordHits(project, "unity", "gate tower")!;
            Assert.Equal("- Assets/A.txt (gate: 1)", hits[0]);
            Assert.StartsWith("(not in the files searched: tower;", hits[1]);
        }
        finally
        {
            Directory.Delete(project, true);
        }
    }

    static string[] Searched(string project, string engine) =>
        [.. PlaytestRun.SearchedFiles(project, engine).Select(file => Path.GetRelativePath(project, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];

    [Test]
    [Arguments("unity", "Assets", ".cs")]
    [Arguments("unreal", "Source", ".cpp")]
    [Arguments("godot", "scripts", ".gd")]
    public void A_folder_that_cannot_be_listed_is_left_out_and_the_rest_is_searched(string engine, string searched, string extension)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var project = Directory.CreateTempSubdirectory().FullName;
        var locked = Directory.CreateDirectory(Path.Combine(project, searched, "Locked"));
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        try
        {
            var open = Directory.CreateDirectory(Path.Combine(project, searched, "Open")).FullName;
            File.WriteAllText(Path.Combine(open, "Jetpack" + extension), "jetpack ascend");
            File.WriteAllText(Path.Combine(locked.FullName, "Zeppelin" + extension), "zeppelin");
            var security = locked.GetAccessControl();
            security.AddAccessRule(deny);
            locked.SetAccessControl(security);
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => Directory.GetFiles(locked.FullName));
            var hits = PlaytestRun.WordHits(project, engine, "Verify that the jetpack ascends over the zeppelin")!;
            Assert.StartsWith($"- {searched}/Open/Jetpack{extension}", hits[0]);
            Assert.DoesNotContain(hits, line => line.Contains("not in the project"));
            Assert.Contains(hits, line => line.Contains("not in the files searched") && line.Contains("zeppelin"));
        }
        finally
        {
            var security = locked.GetAccessControl();
            security.RemoveAccessRule(deny);
            locked.SetAccessControl(security);
            Directory.Delete(project, true);
        }
    }

    [Test]
    public async Task A_link_inside_the_project_is_not_followed_and_a_project_behind_one_is_searched()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory().FullName;
        var links = new List<string>();
        async Task Link(string link, string target)
        {
            Assert.Equal(0, await ProjectBindingTests.RunAsync("cmd.exe", "/c", "mklink", "/J", link, target));
            links.Add(link);
        }
        void Write(string folder, string word, params string[] files)
        {
            foreach (var file in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
                File.WriteAllText(Path.Combine(folder, file), word);
            }
        }
        try
        {
            var elsewhere = Path.Combine(root, "Elsewhere");
            Write(elsewhere, "zeppelin", "Zeppelin.cs", "Zeppelin.cpp", "zeppelin.gd", "export/summary.txt", "export/scenes/Zeppelin.txt");

            var inside = Path.Combine(root, "Inside");
            Write(inside, "jetpack", "Assets/Jetpack.cs", "Source/Jetpack.cpp", "jetpack.gd");
            await Link(Path.Combine(inside, "Assets", "Linked"), elsewhere);
            await Link(Path.Combine(inside, "Source", "Linked"), elsewhere);
            Assert.Equal(["Assets/Jetpack.cs"], Searched(inside, "unity"));
            Assert.Equal(["Source/Jetpack.cpp"], Searched(inside, "unreal"));
            Assert.Equal(["Assets/Jetpack.cs", "jetpack.gd"], Searched(inside, "godot"));
            foreach (var engine in (string[])["unity", "unreal", "godot"])
            {
                var hits = PlaytestRun.WordHits(inside, engine, "Verify that the jetpack ascends over the zeppelin")!;
                Assert.DoesNotContain(hits, line => line.Contains("Linked"));
                Assert.DoesNotContain(hits, line => line.Contains("not in the project"));
                Assert.Contains(hits, line => line.Contains("not in the files searched") && line.Contains("zeppelin"));
            }

            var roots = Directory.CreateDirectory(Path.Combine(root, "Roots")).FullName;
            await Link(Path.Combine(roots, "Assets"), elsewhere);
            await Link(Path.Combine(roots, "Source"), elsewhere);
            await Link(Path.Combine(roots, ".cluewren"), elsewhere);
            Assert.Empty(Searched(roots, "unity"));
            Assert.Empty(Searched(roots, "unreal"));

            var home = Path.Combine(root, "Home");
            Write(home, "jetpack", "Assets/Jetpack.cs", "Source/Jetpack.cpp");
            await Link(Path.Combine(home, ".cluewren"), elsewhere);
            Assert.Equal(["Assets/Jetpack.cs"], Searched(home, "unity"));
            Assert.Equal(["Source/Jetpack.cpp"], Searched(home, "unreal"));
            foreach (var engine in (string[])["unity", "unreal"])
                Assert.Contains(PlaytestRun.WordHits(home, engine, "Verify that the jetpack ascends over the zeppelin")!,
                    line => line.Contains("not in the files searched") && line.Contains("zeppelin"));

            var behind = Path.Combine(root, "Behind");
            await Link(behind, inside);
            Assert.Equal(["Assets/Jetpack.cs"], Searched(behind, "unity"));
            Assert.Equal(["Source/Jetpack.cpp"], Searched(behind, "unreal"));
            Assert.Equal(["Assets/Jetpack.cs", "jetpack.gd"], Searched(behind, "godot"));
        }
        finally
        {
            foreach (var link in links)
                Directory.Delete(link);
            Directory.Delete(root, true);
        }
    }

    [Test, RequiresSymbolicLinks]
    public void A_file_that_is_a_link_is_not_read()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "Project")).FullName;
            var outside = Path.Combine(root, "outside.txt");
            File.WriteAllText(outside, "zeppelin");
            foreach (var file in (string[])["Assets/Jetpack.cs", "Source/Jetpack.cpp", "jetpack.gd"])
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(project, file))!);
                File.WriteAllText(Path.Combine(project, file), "jetpack");
            }
            foreach (var link in (string[])["Assets/Zeppelin.cs", "Source/Zeppelin.cpp", "zeppelin.gd"])
                File.CreateSymbolicLink(Path.Combine(project, link), outside);
            Assert.Equal(["Assets/Jetpack.cs"], Searched(project, "unity"));
            Assert.Equal(["Source/Jetpack.cpp"], Searched(project, "unreal"));
            Assert.Equal(["Assets/Jetpack.cs", "jetpack.gd"], Searched(project, "godot"));
            foreach (var engine in (string[])["unity", "unreal", "godot"])
            {
                var hits = PlaytestRun.WordHits(project, engine, "Verify that the jetpack ascends over the zeppelin")!;
                Assert.DoesNotContain(hits, line => line.Contains("eppelin.", StringComparison.Ordinal));
                Assert.Contains(hits, line => line.Contains("not in the files searched") && line.Contains("zeppelin"));
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void A_file_kept_only_online_is_left_out_and_not_read()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var project = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var assets = Directory.CreateDirectory(Path.Combine(project, "Assets")).FullName;
            File.WriteAllText(Path.Combine(assets, "Jetpack.cs"), "jetpack");
            var online = Path.Combine(assets, "Zeppelin.cs");
            File.WriteAllText(online, "zeppelin");
            File.SetAttributes(online, File.GetAttributes(online) | FileAttributes.Offline);
            Assert.Equal(["Assets/Jetpack.cs"], Searched(project, "unity"));
            Assert.Contains(PlaytestRun.WordHits(project, "unity", "The jetpack and the zeppelin")!,
                line => line.Contains("not in the files searched") && line.Contains("zeppelin"));
        }
        finally
        {
            Directory.Delete(project, true);
        }
    }

    [Test]
    public void A_searched_folder_that_cannot_be_looked_at_is_one_left_out()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var project = Directory.CreateTempSubdirectory();
        var assets = project.CreateSubdirectory("Assets");
        var who = WindowsIdentity.GetCurrent().User!;
        (DirectoryInfo Folder, FileSystemAccessRule Rule)[] denied =
        [
            (assets, new FileSystemAccessRule(who, FileSystemRights.ReadAttributes, AccessControlType.Deny)),
            (project, new FileSystemAccessRule(who, FileSystemRights.ListDirectory, AccessControlType.Deny)),
        ];
        try
        {
            File.WriteAllText(Path.Combine(assets.FullName, "Zeppelin.cs"), "zeppelin");
            var scenes = Directory.CreateDirectory(Path.Combine(PlaytestRun.ExportFolder(project.FullName), "scenes")).FullName;
            File.WriteAllText(Path.Combine(scenes, "Jetpack.txt"), "jetpack");
            foreach (var (folder, rule) in denied)
            {
                var security = folder.GetAccessControl();
                security.AddAccessRule(rule);
                folder.SetAccessControl(security);
            }
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => File.GetAttributes(assets.FullName));
            var hits = PlaytestRun.WordHits(project.FullName, "unity", "Verify that the jetpack ascends over the zeppelin")!;
            Assert.StartsWith("- .cluewren/export/scenes/Jetpack.txt", hits[0]);
            Assert.Contains(hits, line => line.Contains("not in the files searched") && line.Contains("zeppelin"));
        }
        finally
        {
            foreach (var (folder, rule) in denied.Reverse())
            {
                var security = folder.GetAccessControl();
                security.RemoveAccessRule(rule);
                folder.SetAccessControl(security);
            }
            project.Delete(true);
        }
    }

    [Test]
    public void A_word_in_a_file_that_was_not_read_is_not_said_to_be_missing_from_the_project()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var project = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var assets = Directory.CreateDirectory(Path.Combine(project, "Assets")).FullName;
            File.WriteAllText(Path.Combine(assets, "Jetpack.cs"), "jetpack");
            var other = Path.Combine(assets, "Zeppelin.cs");
            File.WriteAllText(other, "zeppelin");
            using (new FileStream(other, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Contains(PlaytestRun.WordHits(project, "unity", "The jetpack and the zeppelin")!,
                    line => line.Contains("not in the files searched") && line.Contains("zeppelin"));
            File.WriteAllText(other, "zeppelin" + new string(' ', 2_000_000));
            Assert.Contains(PlaytestRun.WordHits(project, "unity", "The jetpack and the zeppelin")!,
                line => line.Contains("not in the files searched") && line.Contains("zeppelin"));
            File.WriteAllText(other, "");
            Assert.Contains(PlaytestRun.WordHits(project, "unity", "The jetpack and the zeppelin")!,
                line => line.Contains("not in the project") && line.Contains("zeppelin"));
        }
        finally
        {
            Directory.Delete(project, true);
        }
    }

    [Test]
    public void Each_engine_searches_its_own_text_and_never_the_runs_and_memory_in_the_dot_folder()
    {
        var project = Directory.CreateTempSubdirectory().FullName;
        try
        {
            foreach (var file in (string[])
                     [
                         "Assets/Player.cs", "Source/Game/Door.cpp", "door.gd", "levels/main.tscn", "addons/cluewren/plugin.gd",
                         ".godot/cache.gd", ".cluewren/export/summary.txt", ".cluewren/export/scenes/Main.txt",
                         ".cluewren/export/blueprints/BP_Door.txt", ".cluewren/runs/20250101-000000/harness.cs",
                         ".cluewren/memory/lib.cs", ".cluewren/memory/kit.txt",
                     ])
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(project, file))!);
                File.WriteAllText(Path.Combine(project, file), "door");
            }
            Assert.Equal([".cluewren/export/scenes/Main.txt", "Assets/Player.cs"], Searched(project, "unity"));
            Assert.Equal([".cluewren/export/blueprints/BP_Door.txt", ".cluewren/export/scenes/Main.txt", ".cluewren/export/summary.txt",
                "Source/Game/Door.cpp"], Searched(project, "unreal"));
            Assert.Equal(["Assets/Player.cs", "door.gd", "levels/main.tscn"], Searched(project, "godot"));
            Assert.Contains(PlaytestRun.WordHits(project, "godot", "Open the door")!, line => line.StartsWith("- door.gd (door: 1)"));
        }
        finally
        {
            Directory.Delete(project, true);
        }
    }

    [Test]
    [Arguments("..")]
    [Arguments("../..")]
    [Arguments("now")]
    [Arguments("empty")]
    [Arguments("gone")]
    [Arguments(null)]
    public void Only_another_runs_own_harness_can_be_copied(string? run)
    {
        var home = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var runs = Path.Combine(home, "runs");
            File.WriteAllText(Path.Combine(home, "harness.cs"), "outside");
            foreach (var name in (string[])["before", "now", "empty"])
                Directory.CreateDirectory(Path.Combine(runs, name));
            File.WriteAllText(Path.Combine(runs, "before", "harness.cs"), "class H;");
            File.WriteAllText(Path.Combine(runs, "now", "harness.cs"), "class H;");
            Assert.Null(PlaytestRun.EarlierHarness(runs, "now", run));
            Assert.Equal(Path.Combine(runs, "before", "harness.cs"), PlaytestRun.EarlierHarness(runs, "now", "runs/before/"));
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }
}

public class ConnectTests
{
    static readonly string[] Command = ["C:/tools/cluewren.exe", "mcp"];

    [Test]
    public void Codex_config_keeps_everything_else_and_removal_restores_it()
    {
        const string mine = "model = \"gpt\"\n\n[mcp_servers.other]\ncommand = \"x\"\n";
        var added = Connect.CodexConfig(mine, Command);
        Assert.Contains("[mcp_servers.\"cluewren\"]", added);
        Assert.Contains("[mcp_servers.other]", added);
        Assert.Equal(mine, Connect.CodexConfig(added, null));
    }

    [Test]
    public void Codex_config_stays_the_same_when_connected_twice()
    {
        var once = Connect.CodexConfig("", Command);
        Assert.Equal(once, Connect.CodexConfig(once, Command));
    }

    [Test]
    public void A_table_after_ours_survives_removal()
    {
        var added = Connect.CodexConfig("", Command) + "\n[profiles.a]\nmodel = \"b\"\n";
        var removed = Connect.CodexConfig(added, null);
        Assert.Contains("[profiles.a]", removed);
        Assert.DoesNotContainSubstring("cluewren", removed);
    }

    [Test]
    [Arguments("[projects.\"C:\\\\Games\\\\Sample\"]")]
    [Arguments("[profiles.\"a\\u0062\"]")]
    [Arguments("[mcp_servers.\"cluewren\\u0020\"]")]
    public void Codex_config_passes_over_a_table_with_an_escaped_name(string header)
    {
        var mine = $"model = \"gpt\"\n\n{header}\ncommand = \"x\"\n";
        var added = Connect.CodexConfig(mine, Command);
        Assert.Contains("[mcp_servers.\"cluewren\"]", added);
        Assert.Contains($"{header}\ncommand = \"x\"\n", added);
        Assert.Equal(mine, Connect.CodexConfig(added, null));
    }

    [Test]
    public void Cluewrens_table_is_known_by_an_escaped_spelling_of_its_name_too()
    {
        const string mine = "[mcp_servers.\"cl\\u0075ewren\"]\ncommand = \"C:/old/cluewren.exe\"\nargs = [\"mcp\"]\n";
        Assert.Equal(mine.Replace("C:/old", "C:/tools"), Connect.CodexConfig(mine, Command));
        Assert.ThrowsExactly<Connect.NotCluewrensException>(() => Connect.CodexConfig(mine.Replace("C:/old/cluewren.exe", "node"), Command));
    }

    [Test]
    public void A_server_set_up_by_a_dotted_key_is_left_to_the_user()
    {
        Assert.ThrowsExactly<FormatException>(() => Connect.CodexConfig("mcp_servers.cluewren.command = \"x\"\n", Command));
    }

    [Test]
    public void The_describer_is_never_told_the_request_and_has_only_the_frames_tool()
    {
        var text = Connect.ClaudeDescriberText();
        Assert.Contains("tools: mcp__cluewren__frames\n", text);
        Assert.Contains("Never judge", text);
    }

    [Test]
    public void Connect_claude_sets_up_its_own_server_and_files_and_leaves_the_users_alone()
    {
        var home = Directory.CreateTempSubdirectory("claude-home").FullName;
        var was = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", home);
            var skill = Path.Combine(home, "skills", "cluewren", "SKILL.md");
            var describer = Path.Combine(home, "agents", "frame-describer.md");
            var commands = new List<string[]>();
            (string Command, string Args)? server = null;
            var connect = new Connect(_ => { }, command =>
            {
                commands.Add(command);
                if (command[2] == "get")
                    return server is not { } shown ? (1, "No MCP server named \"cluewren\". Run `claude mcp add` to add one.\n")
                        : (0, "cluewren:\n  Scope: User config (available in all your projects)\n  Status: \u2714 Connected\n  Type: stdio\n"
                            + $"  Command: {shown.Command}\n  Args: {shown.Args}\n  Environment:\n\n"
                            + "To remove this server, run: claude mcp remove cluewren -s user\n");
                if (command[2] == "remove")
                    server = null;
                return (0, "");
            });

            Assert.Equal(0, connect.Add("claude"));
            Assert.Equal((string[])["claude", "mcp", "add", "--scope", "user", "cluewren", "--", .. Connect.ServerCommand()], commands[^1]);
            Assert.Contains("cluewren connect", File.ReadAllText(skill));
            Assert.Contains("cluewren connect", File.ReadAllText(describer));

            server = ("C:/tools/cluewren.exe", "mcp");
            Assert.Equal(0, connect.Remove("claude"));
            Assert.Null(server);
            Assert.False(File.Exists(skill) || File.Exists(describer));

            server = ("npx", "someone-elses-server");
            Directory.CreateDirectory(Path.GetDirectoryName(describer)!);
            File.WriteAllText(describer, "mine");
            commands.Clear();
            Assert.Equal(3, connect.Add("claude"));
            Assert.DoesNotContain(commands, command => command[2] is "add" or "remove");
            Assert.Equal("mine", File.ReadAllText(describer));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", was);
            Directory.Delete(home, true);
        }
    }

    [Test]
    public void Files_carry_the_mark_that_lets_connect_replace_them()
    {
        Assert.Contains("cluewren connect", Connect.SkillText());
        Assert.Contains("cluewren connect", Connect.ClaudeDescriberText());
        Assert.Contains("cluewren connect", Connect.CodexDescriberText());
    }
}

public class FrameRecorderTests
{
    static FrameRecorder Recorder(long? keptBytes = null) =>
        new(new Bridge.BridgeLink("test", JsonDocument.Parse("""{"features":["media"]}""").RootElement), keptBytes);

    static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    static void Feed(FrameRecorder recorder, double t, int bytes = 8)
    {
        using var frame = JsonDocument.Parse(JsonSerializer.Serialize(new { t, wall = Now, jpeg = Convert.ToBase64String(new byte[bytes]) }));
        recorder.Keep(frame.RootElement);
    }

    [Test]
    [Arguments("null")]
    [Arguments("12")]
    [Arguments("[]")]
    [Arguments("""{"jpeg":null}""")]
    [Arguments("""{"jpeg":12}""")]
    [Arguments("""{"jpeg":{}}""")]
    [Arguments("""{"jpeg":""}""")]
    [Arguments("""{"jpeg":"%%%"}""")]
    [Arguments("""{"jpeg":"\uDEAD"}""")]
    [Arguments("""{"jpeg":"YQ==","wall":1e999}""")]
    public async Task An_unusable_picture_does_not_displace_the_last_good_one_or_interrupt_recording(string bad)
    {
        await using var recorder = Recorder(keptBytes: 16);
        recorder.Begin(1);
        Feed(recorder, 1);
        using var frame = JsonDocument.Parse(bad);
        recorder.Keep(frame.RootElement);
        Feed(recorder, 2);
        var pick = recorder.Pick(1, null, null, null);
        Assert.Equal(2, pick.Jpegs.Count);
        Assert.Contains("at game times 1.00, 2.00 s", pick.Text);
    }

    [Test]
    public async Task An_overflowing_game_time_is_unknown()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        using var frame = JsonDocument.Parse("""{"t":1e999,"jpeg":"YQ=="}""");
        recorder.Keep(frame.RootElement);
        Assert.Contains("at game times ? s", recorder.Pick(1, null, null, null).Text);
        Assert.Empty(recorder.Pick(1, 0, null, null).Jpegs);
    }

    [Test]
    public async Task Even_tiny_pictures_are_kept_in_a_bounded_window()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        Feed(recorder, 1);
        using var frame = JsonDocument.Parse("""{"t":2,"jpeg":"YQ=="}""");
        for (var i = 0; i < 72_000; i++)
            recorder.Keep(frame.RootElement);
        Assert.Empty(recorder.Pick(1, 1, 1, null).Jpegs);
        Assert.Contains("frames of 72000", recorder.Pick(1, null, null, null).Text);
    }

    [Test]
    public async Task One_oversized_picture_cannot_fill_the_window_or_exceed_the_answer_budget()
    {
        await using var recorder = Recorder(keptBytes: 2_250_000);
        recorder.Begin(1);
        Feed(recorder, 1, 2_250_000);
        Feed(recorder, 2, 2_250_001);
        var only = Assert.Single(recorder.Pick(1, null, null, null).Jpegs);
        Assert.Equal(3_000_000, Convert.ToBase64String(only).Length);
        Assert.Empty(recorder.Pick(1, 2, 2, null).Jpegs);
    }

    [Test]
    public async Task A_bad_recording_explains_why_the_run_has_no_pictures()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        Feed(recorder, 1, 2_250_001);
        recorder.End(1);
        recorder.Begin(2);
        Assert.Contains("invalid or oversized pictures", recorder.Pick(1, null, null, null).Text);
        Assert.Contains("no picture came", recorder.Pick(2, null, null, null).Text);
        recorder.End(2);
        recorder.Begin(3);
        using var invalid = JsonDocument.Parse("""{"wall":1e999,"jpeg":"YQ=="}""");
        recorder.Keep(invalid.RootElement);
        Assert.Contains("invalid or oversized pictures", recorder.Pick(3, 1, 2, null).Text);
        Assert.Contains("no picture came", recorder.Pick(2, null, null, null).Text);
        recorder.Forget(3);
        recorder.Begin(3);
        Assert.Contains("no picture came", recorder.Pick(3, null, null, null).Text);
    }

    [Test]
    public async Task A_json_escape_does_not_make_a_full_size_picture_too_large()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        using var picture = JsonDocument.Parse("""{"jpeg":"\u002B""" + new string('A', 2_999_999) + "\"}");
        recorder.Keep(picture.RootElement);
        var only = Assert.Single(recorder.Pick(1, null, null, null).Jpegs);
        Assert.Equal(2_250_000, only.Length);
        Assert.Equal(248, only[0]);
    }

    [Test]
    public async Task The_image_budget_includes_the_padding_of_each_picture()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        Feed(recorder, 1, 1_125_001);
        Feed(recorder, 2, 1_124_999);
        Feed(recorder, 3, 1_125_000);
        Assert.Single(recorder.Pick(1, 1, 2, 2).Jpegs);
        var exact = recorder.Pick(1, 2, 3, 2);
        Assert.Equal(2, exact.Jpegs.Count);
        Assert.Equal(3_000_000, exact.Jpegs.Sum(jpeg => Convert.ToBase64String(jpeg).Length));
    }

    [Test]
    public async Task Spreads_the_count_over_the_episode()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        for (var t = 0; t < 100; t++)
            Feed(recorder, t);
        recorder.End(1);
        var picked = recorder.Pick(1, null, null, 4);
        Assert.Equal(4, picked.Jpegs.Count);
        Assert.Contains("at game times 0.00, 33.00, 66.00, 99.00 s", picked.Text);
    }

    [Test]
    public async Task Narrows_to_game_times_and_says_when_none_show_them()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        for (var t = 0; t < 10; t++)
            Feed(recorder, t);
        recorder.End(1);
        Assert.Contains("at game times 2.00, 3.00 s", recorder.Pick(1, 2, 3, 12).Text);
        var none = recorder.Pick(1, 50, 60, 4);
        Assert.Empty(none.Jpegs);
        Assert.Contains("0.00 to 9.00", none.Text);
    }

    [Test]
    public async Task A_stretch_between_two_pictures_gives_the_nearest_before_and_after_it()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        for (var t = 0; t < 10; t++)
            Feed(recorder, t);
        recorder.End(1);
        var nearest = recorder.Pick(1, 4.2, 4.6, 8);
        Assert.Equal(2, nearest.Jpegs.Count);
        Assert.StartsWith("No frame shows game times 4.2 to 4.6 s: these are the nearest before and after. ", nearest.Text);
        Assert.Contains("at game times 4.00, 5.00 s", nearest.Text);
        Assert.Empty(recorder.Pick(1, 9.5, 9.8, 8).Jpegs);
        Assert.Empty(recorder.Pick(1, 6, 4, 8).Jpegs);
    }

    [Test]
    public async Task Never_gives_more_than_the_most_a_describer_takes_and_says_so()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        for (var t = 0; t < 50; t++)
            Feed(recorder, t);
        recorder.End(1);
        var most = recorder.Pick(1, null, null, 500);
        Assert.Equal(FrameRecorder.MaxFrames, most.Jpegs.Count);
        Assert.StartsWith("Asked for 500 frames: 12 is the most at once. 12 frames of 50", most.Text);
        Assert.StartsWith("12 frames of 50", recorder.Pick(1, null, null, 12).Text);
    }

    [Test]
    public async Task Frames_left_out_for_their_size_are_counted()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        for (var t = 0; t < 6; t++)
            Feed(recorder, t, 1_000_000);
        recorder.End(1);
        var fit = recorder.Pick(1, null, null, 5);
        Assert.Equal(2, fit.Jpegs.Count);
        Assert.StartsWith("3 fewer frames than asked for: more don't fit in one answer. 2 frames of 6", fit.Text);
    }

    [Test]
    public async Task Forgets_the_oldest_past_its_memory_and_says_so()
    {
        await using var recorder = Recorder(keptBytes: 64);
        recorder.Begin(1);
        Feed(recorder, 0, 64);
        recorder.End(1);
        await Task.Delay(1100);
        recorder.Begin(2);
        Feed(recorder, 5, 64);
        Feed(recorder, 6, 64);
        recorder.End(2);
        await Task.Delay(600);
        Assert.Contains("aren't kept any more", recorder.Pick(1, null, null, 4).Text);
        Assert.NotEmpty(recorder.Pick(2, null, null, 4).Jpegs);
    }

    [Test]
    public async Task A_second_begin_of_an_episode_keeps_its_start()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        Feed(recorder, 0);
        await Task.Delay(1100);
        recorder.Begin(1);
        Feed(recorder, 5);
        recorder.End(1);
        Assert.Contains("at game times 0.00, 5.00 s", recorder.Pick(1, null, null, 4).Text);
    }

    [Test]
    public async Task An_episode_that_was_not_played_leaves_nothing_to_the_one_that_gets_its_number()
    {
        await using var recorder = Recorder();
        recorder.Begin(1);
        Feed(recorder, 0);
        recorder.Forget(1);
        Assert.Contains("No episode 1", recorder.Pick(1, null, null, null).Text);
        await Task.Delay(1100);
        recorder.Begin(1);
        Feed(recorder, 5);
        recorder.End(1);
        Assert.Contains("at game times 5.00 s", recorder.Pick(1, null, null, 4).Text);
    }

    [Test]
    public async Task An_episode_that_was_never_played_is_named()
    {
        await using var recorder = Recorder();
        Assert.Contains("No episode 3", recorder.Pick(3, null, null, null).Text);
        Assert.Contains("run_harness first", recorder.Pick(0, null, null, null).Text);
    }

    [Test]
    public async Task Game_times_read_the_same_whatever_this_machine_speaks()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            await using var recorder = Recorder();
            recorder.Begin(1);
            for (var t = 0; t < 10; t++)
                Feed(recorder, t + 0.5);
            recorder.End(1);
            Assert.Contains("at game times 0.50, 9.50 s", recorder.Pick(1, null, null, 2).Text);
            Assert.Contains("show game times 50.5 to 60.5 (its frames show game times 0.50 to 9.50 s)", recorder.Pick(1, 50.5, 60.5, 4).Text);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }
}

sealed class LineInput : TextReader
{
    readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

    public void Send(string line) => _lines.Writer.TryWrite(line);

    public void End() => _lines.Writer.TryComplete();

    public override async Task<string?> ReadLineAsync() =>
        await _lines.Reader.WaitToReadAsync() && _lines.Reader.TryRead(out var line) ? line : null;
}

sealed class LineOutput : TextWriter
{
    readonly Channel<JsonObject> _written = Channel.CreateUnbounded<JsonObject>();
    readonly Dictionary<int, JsonObject> _answers = [];

    public override Encoding Encoding => Encoding.UTF8;

    public override Task WriteLineAsync(string? value)
    {
        _written.Writer.TryWrite(JsonNode.Parse(value!)!.AsObject());
        return Task.CompletedTask;
    }

    public async Task<List<JsonObject>> ReadAnswers(int count)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var answers = new List<JsonObject>();
        while (answers.Count < count)
            answers.Add(await _written.Reader.ReadAsync(patience.Token));
        Assert.False(_written.Reader.TryRead(out _));
        return answers;
    }

    public bool Answered(int id)
    {
        while (_written.Reader.TryRead(out var answer))
            _answers[answer["id"]!.GetValue<int>()] = answer;
        return _answers.ContainsKey(id);
    }

    public async Task<JsonObject> Answer(int id)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        while (!Answered(id))
            await _written.Reader.WaitToReadAsync(patience.Token);
        return _answers[id];
    }
}

[NotInParallel("TYPESAFE_BASE_URL")]
public sealed class McpRunTests : IDisposable
{
    static readonly int Me = Environment.ProcessId;
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    // The child unpauses the game beside the probe's first request, and a stop that finds that still unanswered ends the
    // probe without its output. By the time the last of these round trips reaches the editor it is long answered.
    const string Endless = """
        Console.WriteLine("before the stop");
        for (var trip = 0; trip < 3; trip++)
            await game.Request("ping");
        await game.Request("find");
        await Task.Delay(System.Threading.Timeout.Infinite);
        """;

    readonly string _rendezvous = Path.Combine(Path.GetTempPath(), "cluewren-tests-" + Guid.NewGuid().ToString("N"));
    readonly string _project = Directory.CreateTempSubdirectory("cluewren-project").FullName;
    readonly string? _baseUrl = Environment.GetEnvironmentVariable(ApiKeys.TypeSafeBaseUrl);

    // A run that starts keeps a connection to the decision model warm: here that is a closed port on this machine.
    public McpRunTests() => Environment.SetEnvironmentVariable(ApiKeys.TypeSafeBaseUrl, "https://127.0.0.1:1");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ApiKeys.TypeSafeBaseUrl, _baseUrl);
        foreach (var folder in (string[])[_rendezvous, _project])
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    McpServer Server(TextWriter? output = null, double connectSeconds = 60, double waitSeconds = 300) =>
        new(output ?? new StringWriter(), waitSeconds, connectSeconds)
        {
            DecisionKey = "test-key", RendezvousFolder = _rendezvous, WorkingFolder = _project, Sandbox = SandboxMode.Auto,
        };

    static JsonObject Request => new() { ["request"] = "Open the gate", ["kind"] = "goal" };

    string InvitePath => Rendezvous.InvitePath(_rendezvous, Me);

    const string ServerBusy = """{"status":"busy","next":"This server has a playtest or a call in progress. Finish it first."}""";

    [Test]
    public async Task Start_run_invites_the_editor_that_adverts_the_project_and_the_run_lasts_until_that_editor_closes()
    {
        var server = Server();
        try
        {
            var starting = server.CallAsync("start_run", Request);
            await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
            var started = await starting;
            Assert.False(started.Error, started.Text);
            Assert.Contains($"started on {_project}", started.Text);

            var invite = Rendezvous.ReadInvite(InvitePath)!;
            Assert.Equal((Me, BridgeServer.Protocol), (invite.Pid, invite.Protocol));
            Assert.True(Rendezvous.Alive(invite));
            Assert.Equal(Rendezvous.Editors(_rendezvous).Single().Id, invite.EditorId);

            var home = PlaytestRun.HomeFolder(_project);
            Assert.Equal([".cluewren"], Directory.GetFileSystemEntries(_project).Select(Path.GetFileName));
            Assert.Equal(new[] { ".gitignore", "export", "memory", "runs" },
                Directory.GetFileSystemEntries(home).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.Equal("*\n", await File.ReadAllTextAsync(Path.Combine(home, ".gitignore")));
            var run = Assert.Single(Directory.GetDirectories(PlaytestRun.RunsFolder(_project)));
            Assert.Contains(Path.Combine(run, "INSTRUCTIONS.md"), started.Text);
            Assert.Equal(new[] { "INSTRUCTIONS.md", "KIT-FIGHT.md", "KIT-PLAN.md", "KIT-POINTER.md", "REQUEST.md", "prompt.txt", "work" },
                Directory.GetFileSystemEntries(run).Select(Path.GetFileName).Order(StringComparer.Ordinal));

            var again = await server.CallAsync("start_run", Request);
            Assert.True(again.Error);
            Assert.Contains("is going: finish it with report first", again.Text);

            await editor.LeaveAsync();
            var deadline = DateTime.UtcNow + Patience;
            while (File.Exists(InvitePath))
            {
                Assert.True(DateTime.UtcNow < deadline, "the invite outlived the run");
                await Task.Delay(20);
            }
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run, "report.json")));
            Assert.StartsWith("the game went away", report.RootElement.GetProperty("stopped").GetString());
            Assert.Equal(PlaytestRun.KitVersion, report.RootElement.GetProperty("kit").GetString());
            Assert.Equal(PlaytestRun.KitVersion, await File.ReadAllTextAsync(Path.Combine(home, "memory", "kit.txt")));
            var after = await server.CallAsync("snapshot", []);
            Assert.True(after.Error);
            Assert.Contains("has ended (the game went away", after.Text);
            Assert.Contains(Path.Combine(run, "report.json"), after.Text);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    async Task EndedAsync()
    {
        var deadline = DateTime.UtcNow + Patience;
        while (File.Exists(InvitePath))
        {
            Assert.True(DateTime.UtcNow < deadline, "the run never ended");
            await Task.Delay(20);
        }
        File.Delete(Path.Combine(Rendezvous.EditorsFolder(_rendezvous), $"{Me}.json"));
    }

    static JsonObject Verdict(string summary) =>
        new() { ["outcome"] = "INCONCLUSIVE", ["summary"] = summary, ["evidence"] = new JsonArray() };

    [Test]
    public async Task A_report_after_the_editor_closed_is_kept_and_later_runs_are_told_it()
    {
        await using var server = Server();
        var starting = server.CallAsync("start_run", Request);
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        Assert.False((await starting).Error);
        var file = Path.Combine(Assert.Single(Directory.GetDirectories(PlaytestRun.RunsFolder(_project))), "report.json");
        await editor.LeaveAsync();
        await EndedAsync();
        Assert.Equal("not_achieved", (string?)JsonNode.Parse(await File.ReadAllTextAsync(file))!["outcome"]);

        Assert.Contains("start_run needs request and kind", (await server.CallAsync("start_run", new JsonObject { ["request"] = "x" })).Text);
        foreach (var tool in (string[])["snapshot", "probe", "run_harness"])
            Assert.Contains("has ended (the game went away", (await server.CallAsync(tool, [])).Text);
        var late = await server.CallAsync("report", Verdict("The gate never showed."));
        Assert.False(late.Error, late.Text);
        Assert.StartsWith("Reported. The run had already ended (the game went away", late.Text);
        var again = await server.CallAsync("report", Verdict("Another."));
        Assert.True(again.Error);
        Assert.Contains(file, again.Text);
        Assert.Equal("The gate never showed.", (string?)JsonNode.Parse(await File.ReadAllTextAsync(file))!["summary"]);

        var restarting = server.CallAsync("start_run", Request);
        await using var next = await FakeEditor.InvitedAsync(_rendezvous, _project);
        Assert.Contains("Open the gate -> INCONCLUSIVE: The gate never showed.", (await restarting).Text);
        Assert.StartsWith("Reported. You can stop now.", (await server.CallAsync("report", Verdict("The next one."))).Text);
        Assert.Equal("The gate never showed.", (string?)JsonNode.Parse(await File.ReadAllTextAsync(file))!["summary"]);
    }

    [Test]
    public async Task A_report_with_the_handle_of_an_ended_run_is_that_runs_while_the_next_one_goes_on()
    {
        var output = new LineOutput();
        await using var server = Server(output);
        var calls = new Modern(server, output);
        var starting = calls.Invoke("start_run", Request);
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        var first = Handle(await starting, "run_handle");
        var folder = Assert.Single(Directory.GetDirectories(PlaytestRun.RunsFolder(_project)));
        await editor.LeaveAsync();
        await EndedAsync();

        var restarting = calls.Invoke("start_run", Request);
        await using var next = await FakeEditor.InvitedAsync(_rendezvous, _project);
        var second = Handle(await restarting, "run_handle");
        var later = Assert.Single(Directory.GetDirectories(PlaytestRun.RunsFolder(_project)).Except([folder]));
        Task<JsonObject> Say(string? handle, string summary)
        {
            var report = Verdict(summary);
            report["run_handle"] = handle;
            return calls.Invoke("report", report);
        }

        Assert.Contains("does not match", Text(await Say("wrong", "Nobody's.")));
        Assert.StartsWith("Reported. The run had already ended (the game went away", Text(await Say(first, "The gate never showed.")));
        Assert.Equal("The gate never showed.",
            (string?)JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "report.json")))!["summary"]);
        Assert.Contains("has ended", Text(await Say(first, "Another.")));
        Assert.Contains("does not match", Text(await calls.Invoke("snapshot", new JsonObject { ["run_handle"] = first })));
        Assert.False(File.Exists(Path.Combine(later, "report.json")));
        Assert.StartsWith("Reported. You can stop now.", Text(await Say(second, "The next one.")));
    }

    [Test]
    public async Task Start_run_says_what_to_do_about_the_editor_it_could_not_take()
    {
        await using var server = Server(connectSeconds: 30);
        using var other = new OtherProcess();
        async Task<string> Refused()
        {
            var result = await server.CallAsync("start_run", Request);
            Assert.True(result.Error);
            Assert.StartsWith("The run didn't start: ", result.Text);
            Assert.DoesNotContainSubstring("open the game's project", result.Text);
            return result.Text;
        }

        Advert.Write(_rendezvous, Me, _project);
        var theirs = new Invite("ws://127.0.0.1:1/v1/bridge", "c2VjcmV0", other.Pid, Rendezvous.Born(other.Pid), DateTimeOffset.UnixEpoch,
            BridgeServer.Protocol, "editor-1");
        Rendezvous.WriteInvite(_rendezvous, Me, theirs);
        Assert.EndsWith($"is already in a run of another agent session (cluewren process {other.Pid}). "
            + "Wait for it to finish, then call start_run again.", await Refused());

        Advert.Write(_rendezvous, Me, _project, min: 1, max: 1);
        Assert.EndsWith("tell the user to install the plugin and the cluewren command of the same release. Then call start_run again.",
            await Refused());

        Advert.Write(_rendezvous, Me, Directory.CreateDirectory(Path.Combine(_project, "Foo")).FullName);
        Advert.Write(_rendezvous, other.Pid, Directory.CreateDirectory(Path.Combine(_project, "Bar")).FullName);
        Assert.EndsWith("Pass `project` with the folder of the one to play. Then call start_run again.", await Refused());
    }

    [Test, NotInParallel]
    public async Task Cluewren_run_tells_how_the_game_differs_and_what_its_error_log_leaves_out()
    {
        var played = "";
        await using var editor = await FakeEditor.StartAsync(project => played = project, respond: (op, args) => op switch
        {
            "session" when args?["action"]?.GetValue<string>() == "start" => new JsonObject
            {
                ["ok"] = true, ["result"] = new JsonObject { ["running"] = true, ["notes"] = new JsonArray("Not saved: /Game/Door") },
            },
            "context" => new JsonObject
            {
                ["ok"] = true, ["result"] = new JsonObject
                {
                    ["project_dir"] = played, ["world"] = "Main", ["character"] = "Main:/Player", ["log_omits"] = "exceptions of C# code",
                },
            },
            _ => null,
        });
        var folder = Directory.CreateDirectory(Path.Combine(_project, "run")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "harness.cs"), """
            class Still : Harness
            {
                public override string Goal => "stand";
                public override Task<Obs> Observe(Game game) => Task.FromResult(new Obs());
                public override List<Option> Options(Obs obs) => [new("wait", "Stand still", (g, o) => Wait(g, 0.2))];
                public override Status Status(Obs obs) => new("done", "stood");
            }
            """);
        var (said, output, key) = (new StringWriter(), Console.Out, Environment.GetEnvironmentVariable(ApiKeys.TypeSafeKey));
        Environment.SetEnvironmentVariable(ApiKeys.TypeSafeKey, "test-key");
        Console.SetOut(said);
        try
        {
            using var limit = new CancellationTokenSource(Patience);
            Assert.Equal(0, await RunCommand.PlayAsync(editor.Link, folder, 5, SandboxMode.Auto, limit.Token));
        }
        finally
        {
            Console.SetOut(output);
            Environment.SetEnvironmentVariable(ApiKeys.TypeSafeKey, key);
        }
        var text = said.ToString();
        Assert.Contains("- Not saved: /Game/Door", text);
        Assert.True(text.IndexOf("Not saved: /Game/Door", StringComparison.Ordinal) < text.IndexOf("sandbox: ", StringComparison.Ordinal), text);
        Assert.Contains("Not in the game's error log: exceptions of C# code.", text);
    }

    [Test]
    public async Task Closing_the_server_withdraws_the_invite_of_a_run_still_going()
    {
        var server = Server();
        FakeEditor? editor = null;
        try
        {
            var starting = server.CallAsync("start_run", Request);
            editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
            Assert.False((await starting).Error);
            Assert.True(File.Exists(InvitePath));
        }
        finally
        {
            await server.DisposeAsync();
            if (editor is not null)
                await editor.DisposeAsync();
        }
        Assert.False(File.Exists(InvitePath));
        Assert.Empty(Directory.GetFiles(Rendezvous.InvitesFolder(_rendezvous)));
    }

    [Test]
    public async Task Start_run_rejects_invalid_hosts_before_discovery()
    {
        await using var server = Server(connectSeconds: 1);
        foreach (var host in new JsonNode?[] { "build", "", null, 7 })
        {
            var request = Request;
            request["host"] = host;
            var result = await server.CallAsync("start_run", request);
            Assert.True(result.Error);
            Assert.Contains("host", result.Text);
            Assert.Contains("editor", result.Text);
            Assert.Contains("game", result.Text);
        }
        Assert.False(Directory.Exists(_rendezvous));
    }

    [Test]
    public async Task Start_run_reads_kind_and_host_without_regard_to_case()
    {
        Advert.Write(_rendezvous, Me, _project, host: "editor");
        await using var server = Server(connectSeconds: 1);
        var result = await server.CallAsync("start_run", new JsonObject
        {
            ["request"] = "Open the gate", ["kind"] = " Goal", ["host"] = "Game ", ["minutes"] = null,
        });
        Assert.StartsWith("The run didn't start: ", result.Text);
        Assert.Contains("This run takes a built game", result.Text);
    }

    [Test]
    public async Task Start_run_refuses_what_it_cannot_read_before_it_invites_an_editor()
    {
        Advert.Write(_rendezvous, Me, _project);
        await using var server = Server(connectSeconds: 1);
        foreach (var field in new[] { "minutes", "time_limit_minutes", "level" })
        {
            var request = Request;
            request[field] = new JsonArray("ten");
            var result = await server.CallAsync("start_run", request);
            Assert.True(result.Error);
            Assert.StartsWith($"Invalid {field} for start_run: [\"ten\"]. Pass ", result.Text);
        }
        Assert.False(Directory.Exists(Rendezvous.InvitesFolder(_rendezvous)));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Arguments_sent_as_text_are_read_as_what_the_tool_takes(bool modern)
    {
        var output = new LineOutput();
        await using var server = Server(output);
        var calls = new Modern(server, output);
        string? run = null;
        async Task<string> Ask(string tool, JsonObject args)
        {
            if (!modern)
                return (await server.CallAsync(tool, args)).Text;
            if (run is not null && tool != "frames")
                args["run_handle"] = run;
            var answer = await calls.Invoke(tool, args);
            run ??= Find(answer, "run_handle");
            return Text(answer);
        }

        var starting = Ask("start_run", new JsonObject
        {
            ["request"] = "Look for bugs", ["kind"] = "Explore", ["minutes"] = " 7 ", ["time_limit_minutes"] = "20",
        });
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        await starting;
        var folder = Assert.Single(Directory.GetDirectories(PlaytestRun.RunsFolder(_project)));
        var instructions = await File.ReadAllTextAsync(Path.Combine(folder, "INSTRUCTIONS.md"));
        var frame = Regex.Match(instructions, "frame_run=\"([a-f0-9]{32})\"").Groups[1].Value;
        Assert.StartsWith("No episode 3 has been played in this run.",
            await Ask("frames", new JsonObject { ["frame_run"] = frame, ["episode"] = "3", ["count"] = "4" }));
        Assert.Contains("of 7 min used", await Ask("snapshot", []));
        Assert.StartsWith("Reported.", await Ask("report", new JsonObject
        {
            ["outcome"] = "INCONCLUSIVE", ["summary"] = " The gate never showed. ", ["evidence"] = "the gate stayed shut",
            ["findings"] = """["a hole", "a wall"]""", ["visual"] = "False",
        }));
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "report.json")));
        Assert.Equal("The gate never showed.", report.RootElement.GetProperty("summary").GetString());
        Assert.Equal(["the gate stayed shut"], report.RootElement.GetProperty("evidence").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(["a hole", "a wall"], report.RootElement.GetProperty("findings").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(JsonValueKind.False, report.RootElement.GetProperty("visual").ValueKind);
    }

    [Test]
    [Arguments("game", "editor")]
    [Arguments("editor", "game")]
    public async Task Start_run_with_a_host_never_invites_the_other_kind(string host, string other)
    {
        Advert.Write(_rendezvous, Me, _project, host: other);
        var request = Request;
        request["host"] = host;
        await using var server = Server(connectSeconds: 1);
        var result = await server.CallAsync("start_run", request);
        Assert.True(result.Error);
        Assert.Contains(host == "game" ? "built game" : "editor", result.Text);
        Assert.DoesNotContainSubstring(host == "game" ? "open the game's project" : "start a built game", result.Text);
        Assert.False(Directory.Exists(Rendezvous.InvitesFolder(_rendezvous)));
    }

    [Test]
    [Arguments("game")]
    [Arguments("editor")]
    public async Task Start_run_with_a_host_connects_to_the_requested_kind(string host)
    {
        await using var server = Server();
        var request = Request;
        request["host"] = host;
        request["project"] = _project;
        var starting = server.CallAsync("start_run", request);
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project, host: host);
        var result = await starting.WaitAsync(Patience);
        Assert.False(result.Error, result.Text);
        Assert.Contains(host == "game" ? "outside the editor" : "open in the user's editor", result.Text);
    }

    [Test]
    public async Task Start_run_with_no_editor_of_the_project_says_what_is_open_and_invites_no_one()
    {
        await using var server = Server(connectSeconds: 1);
        var none = await server.CallAsync("start_run", Request);
        Assert.True(none.Error);
        Assert.StartsWith("The run didn't start: No editor with the Cluewren plugin is open. This run takes an editor or a built game whose project is "
            + $"{_project}, a folder inside it or one that contains it", none.Text);

        var other = Directory.CreateTempSubdirectory("cluewren-other").FullName;
        try
        {
            Advert.Write(_rendezvous, Me, other, "godot");
            var named = await server.CallAsync("start_run", Request);
            Assert.True(named.Error);
            Assert.StartsWith($"The run didn't start: No open editor has that project. Open: godot {other}. This run takes", named.Text);
            Assert.Contains(" Tell the user to open the game's project in its editor with the Cluewren plugin, or to start ", named.Text);

            var exact = Request;
            exact["project"] = _project;
            Assert.Contains($"whose project is {_project} exactly. Tell", (await server.CallAsync("start_run", exact)).Text);
        }
        finally
        {
            Directory.Delete(other, true);
        }
        Assert.False(Directory.Exists(Rendezvous.InvitesFolder(_rendezvous)));
        Assert.True(File.Exists(Path.Combine(Rendezvous.EditorsFolder(_rendezvous), $"{Me}.json")));
        Assert.Empty(Directory.GetFileSystemEntries(_project));
    }

    [Test]
    public async Task Start_run_does_not_wait_for_an_editor_whose_plugin_speaks_another_protocol()
    {
        Advert.Write(_rendezvous, Me, _project, min: 1, max: 1, pluginVersion: "0.1.0");
        await using var server = Server(connectSeconds: 600);
        var result = await server.CallAsync("start_run", Request).WaitAsync(Patience);
        Assert.True(result.Error);
        Assert.Contains($"(0.1.0) speaks protocol 1-1 and this cluewren speaks {BridgeServer.Protocol}", result.Text);
        Assert.False(Directory.Exists(Rendezvous.InvitesFolder(_rendezvous)));
    }

    [Test]
    public async Task An_invited_editor_that_does_not_connect_is_named_and_its_invite_withdrawn()
    {
        Advert.Write(_rendezvous, Me, _project, "unreal");
        await using var server = Server(connectSeconds: 1);
        var result = await server.CallAsync("start_run", Request);
        Assert.True(result.Error);
        Assert.StartsWith($"The editor of {_project} (unreal) was invited and didn't connect within 1 s. Its Cluewren window shows why.",
            result.Text);
        Assert.Empty(Directory.GetFiles(Rendezvous.InvitesFolder(_rendezvous)));
    }

    [Test]
    public async Task Stop_ends_the_call_in_progress_and_its_result_is_what_it_gave_until_then()
    {
        await using var server = Server();
        var starting = server.CallAsync("start_run", Request);
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        Assert.False((await starting).Error);
        Assert.Equal("Nothing is going: no call is there to stop.", (await server.CallAsync("stop", [])).Text);

        var probing = server.CallAsync("probe", new JsonObject { ["code"] = Endless });
        await editor.Saw("find").WaitAsync(Patience);
        Assert.False(probing.IsCompleted);
        // Inside the 120 s a probe may take: a stop that did nothing would leave it going until then.
        var stopped = await server.CallAsync("stop", []).WaitAsync(Patience);
        Assert.False(stopped.Error);
        Assert.Contains("before the stop", stopped.Text);
        Assert.Contains("THE PROBE WAS STOPPED HERE", stopped.Text);
        Assert.DoesNotContainSubstring("sandbox failed", stopped.Text);
        Assert.Equal("The answer to stop gives the result of probe.", (await probing.WaitAsync(Patience)).Text);
        Assert.Equal("Nothing is going: no call is there to stop.", (await server.CallAsync("stop", [])).Text);
    }

    [Test]
    public async Task A_stop_that_outlasts_its_patience_leaves_the_result_to_wait()
    {
        await using var server = Server(waitSeconds: 0.01);
        var started = await server.CallAsync("start_run", Request);
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        while (started.Text.StartsWith("start_run is still going", StringComparison.Ordinal))
            started = await server.CallAsync("wait", []);
        Assert.False(started.Error, started.Text);

        await server.CallAsync("probe", new JsonObject { ["code"] = Endless });
        await editor.Saw("find").WaitAsync(Patience);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.Gate = gate.Task;
        var stopped = await server.CallAsync("stop", []);
        Assert.StartsWith("probe is still going", stopped.Text);
        gate.SetResult();
        var deadline = DateTime.UtcNow + Patience;
        while (stopped.Text.StartsWith("probe is still going", StringComparison.Ordinal))
        {
            Assert.True(DateTime.UtcNow < deadline, "the stopped probe never ended");
            stopped = await server.CallAsync("wait", []);
        }
        Assert.Contains("before the stop", stopped.Text);
        Assert.Contains("THE PROBE WAS STOPPED HERE", stopped.Text);
    }

    [Test]
    [Arguments("stop")]
    [Arguments("wait")]
    public async Task A_finished_call_is_not_called_still_going_and_its_result_is_given_once(string tool)
    {
        await using var server = Server(waitSeconds: 0.01);
        var started = await server.CallAsync("start_run", Request);
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        while (started.Text.StartsWith("start_run is still going", StringComparison.Ordinal))
            started = await server.CallAsync("wait", []);
        Assert.False(started.Error, started.Text);

        Assert.StartsWith("probe is still going", (await server.CallAsync("probe", new JsonObject { ["code"] = "\"played\"" })).Text);
        var deadline = DateTime.UtcNow + Patience;
        var busy = await server.CallAsync("snapshot", []);
        while (busy.Text.StartsWith("probe is still going", StringComparison.Ordinal))
        {
            Assert.True(DateTime.UtcNow < deadline, "the finished probe is still called going");
            await Task.Delay(20);
            busy = await server.CallAsync("snapshot", []);
        }
        Assert.True(busy.Error);
        Assert.Equal("probe has ended: call wait for its result first.", busy.Text);
        Assert.StartsWith("played", (await server.CallAsync(tool, [])).Text);
        Assert.StartsWith("Nothing is going", (await server.CallAsync(tool, [])).Text);
    }

    // Parsed, as a client's arguments are: a number set from an int is not read as the double a run takes it as.
    static JsonObject Episode(int n) => JsonNode.Parse($$"""{"episode":{{n}}}""")!.AsObject();

    static string BeforeTheClock(ToolResult result) => result.Text.Split("\n[time:")[0];

    [Test]
    public async Task A_server_without_a_run_answers_frames_from_the_run_another_server_has_in_the_same_folder()
    {
        var first = Server();
        var closed = false;
        await using var second = Server();
        var elsewhere = Directory.CreateTempSubdirectory("cluewren-other").FullName;
        try
        {
            await using var third = new McpServer(new StringWriter()) { WorkingFolder = elsewhere };
            var starting = first.CallAsync("start_run", Request);
            await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
            Assert.False((await starting).Error);

            var folder = Assert.Single(Directory.GetDirectories(PlaytestRun.RunsFolder(_project)));
            var instructions = await File.ReadAllTextAsync(Path.Combine(folder, "INSTRUCTIONS.md"));
            var id = Regex.Match(instructions, "frame_run=\"([a-f0-9]{32})\"").Groups[1].Value;
            Assert.NotEmpty(id);
            var requested = Episode(3);
            requested["frame_run"] = id;
            var unbound = await second.CallAsync("frames", Episode(3));
            Assert.True(unbound.Error);
            Assert.Empty(unbound.Images);
            var wrong = Episode(3);
            wrong["frame_run"] = Guid.NewGuid().ToString("N");
            Assert.True((await first.CallAsync("frames", wrong)).Error);
            var own = await first.CallAsync("frames", Episode(3));
            Assert.StartsWith("No episode 3 has been played in this run.", own.Text);
            var relayed = await second.CallAsync("frames", requested);
            Assert.Equal((BeforeTheClock(own), own.Error), (BeforeTheClock(relayed), relayed.Error));
            Assert.Contains("\n[time:", relayed.Text);

            var other = await second.CallAsync("snapshot", []);
            Assert.True(other.Error);
            Assert.Equal("No run has started: call start_run first.", other.Text);
            var crossed = await third.CallAsync("frames", requested);
            Assert.True(crossed.Error);
            Assert.Empty(crossed.Images);

            closed = true;
            await first.DisposeAsync();
            var after = await second.CallAsync("frames", requested);
            Assert.True(after.Error);
            Assert.Empty(after.Images);
        }
        finally
        {
            if (!closed)
                await first.DisposeAsync();
            Directory.Delete(elsewhere, true);
        }
    }

    static string Call(int id, string tool, JsonObject args) => new JsonObject
    {
        ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call",
        ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args },
    }.ToJsonString();

    static string Cancelled(int id) => new JsonObject
    {
        ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = id },
    }.ToJsonString();

    static string Text(JsonObject answer) => answer["result"]!["content"]![0]!["text"]!.GetValue<string>();

    sealed class Modern(McpServer server, LineOutput output)
    {
        int _id;

        public async Task<JsonObject> Invoke(string tool, JsonObject args, string? client = null)
        {
            var meta = McpProtocolTests.Meta;
            if (client is not null)
                meta["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = client, ["version"] = "1" };
            var id = ++_id;
            var message = JsonNode.Parse(Call(id, tool, args))!;
            message["params"]!["_meta"] = meta;
            await server.ServeAsync(new StringReader(message.ToJsonString()));
            var answer = await output.Answer(id);
            Assert.Equal("complete", (string?)answer["result"]!["resultType"]);
            return answer;
        }

        public Task CancelLast() => server.ServeAsync(new StringReader(Cancelled(_id)));

        public async Task<JsonObject> Finish(JsonObject answer)
        {
            var deadline = DateTime.UtcNow + Patience;
            while (Find(answer, "call_handle") is { } handle)
            {
                Assert.True(DateTime.UtcNow < deadline, "the call never ended");
                answer = await Invoke("wait", new JsonObject { ["call_handle"] = handle });
            }
            return answer;
        }
    }

    static string? Find(JsonObject answer, string field) =>
        answer["result"]!["content"] is JsonArray { Count: 2 } content
            ? (string?)JsonNode.Parse((string)content[1]!["text"]!)![field] : null;

    static string Handle(JsonObject answer, string field)
    {
        Assert.False((bool)answer["result"]!["isError"]!, Text(answer));
        Assert.Null(answer["result"]!["structuredContent"]);
        Assert.NotEmpty(Text(answer));
        var handle = Find(answer, field);
        Assert.False(string.IsNullOrEmpty(handle));
        return handle!;
    }

    [Test]
    public async Task Host_status_reads_one_announcement_without_a_key_invite_or_run()
    {
        var output = new LineOutput();
        await using var server = new McpServer(output)
        {
            DecisionKey = "", WorkingFolder = _project, RendezvousFolder = _rendezvous,
        };
        var calls = new Modern(server, output);
        var missing = await calls.Invoke("host_status", new JsonObject());
        Assert.False((bool)missing["result"]!["isError"]!);
        Assert.Equal("missing", (string?)JsonNode.Parse(Text(missing))!["status"]);
        Assert.Contains("plugin", (string?)JsonNode.Parse(Text(missing))!["next"]);
        Assert.False(Directory.Exists(_rendezvous));

        var game = Directory.CreateDirectory(Path.Combine(_project, "Private game")).FullName;
        var file = Advert.Write(_rendezvous, Me, game, "Godot", host: "game");
        var original = File.ReadAllBytes(file);
        var args = new JsonObject { ["project"] = game, ["host"] = "game" };
        var found = await calls.Invoke("host_status", args);
        Assert.False((bool)found["result"]!["isError"]!);
        Assert.Null(found["result"]!["structuredContent"]);
        Assert.Equal("""{"status":"advertised","engine":"godot","host":"game"}""", Text(found));
        Assert.Equal(Text(found), (await server.CallAsync("host_status", new JsonObject())).Text);
        Assert.Equal(Text(missing), Text(await calls.Invoke("host_status", new JsonObject { ["project"] = _project })));
        Assert.Equal(Text(missing), Text(await calls.Invoke("host_status", new JsonObject { ["host"] = "editor" })));
        Assert.Equal(original, File.ReadAllBytes(file));
        Assert.False(Directory.Exists(Rendezvous.InvitesFolder(_rendezvous)));
        Assert.False(Directory.Exists(PlaytestRun.HomeFolder(game)));
    }

    [Test]
    public async Task Host_status_rejects_bad_selections_without_echoing_private_input()
    {
        var output = new LineOutput();
        await using var server = Server(output);
        var calls = new Modern(server, output);
        JsonObject[] invalid = [
            new() { ["project"] = "private" }, new() { ["project"] = Path.Combine(_project, "private") },
            new() { ["project"] = null }, new() { ["host"] = "private" }, new() { ["host"] = 3 },
            new() { ["run_handle"] = "private" }, new() { ["unknown"] = "private" },
        ];
        foreach (var args in invalid)
        {
            var legacy = await server.CallAsync("host_status", args);
            Assert.True(legacy.Error);
            Assert.DoesNotContainSubstring("private", legacy.Text);
            var modern = await calls.Invoke("host_status", args);
            Assert.True((bool)modern["result"]!["isError"]!);
            Assert.DoesNotContainSubstring("private", Text(modern));
        }
        Assert.False(Directory.Exists(_rendezvous));
    }

    [Test]
    public async Task Only_the_named_run_can_be_controlled_and_frame_describers_need_only_frame_run()
    {
        var output = new LineOutput();
        await using var server = Server(output);
        var calls = new Modern(server, output);
        var starting = calls.Invoke("start_run", Request, "codex");
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        var run = Handle(await starting, "run_handle");
        var folder = Assert.Single(Directory.GetDirectories(PlaytestRun.RunsFolder(_project)));
        var instructions = await File.ReadAllTextAsync(Path.Combine(folder, "INSTRUCTIONS.md"));
        var frame = Regex.Match(instructions, "frame_run=\"([a-f0-9]{32})\"").Groups[1].Value;
        Assert.NotEmpty(frame);
        Assert.NotEqual(frame, run);
        Assert.DoesNotContainSubstring(run, instructions);
        var busy = await calls.Invoke("host_status", new JsonObject());
        Assert.False((bool)busy["result"]!["isError"]!);
        Assert.Equal(ServerBusy, Text(busy));
        Assert.Null(busy["result"]!["structuredContent"]);
        Assert.True((await server.CallAsync("snapshot", [])).Error);
        Assert.True((await server.CallAsync("frames", [])).Error);
        foreach (var wrong in new[] { "", frame, Guid.NewGuid().ToString("N") })
        {
            var denied = await calls.Invoke("snapshot", new JsonObject { ["run_handle"] = wrong });
            Assert.True((bool)denied["result"]!["isError"]!);
            Assert.DoesNotContainSubstring(run, Text(denied));
        }

        var other = new LineOutput();
        await using var second = Server(other);
        var frames = await new Modern(second, other).Invoke("frames", new JsonObject { ["frame_run"] = frame, ["episode"] = 3 });
        Assert.StartsWith("No episode 3 has been played", Text(frames));
        var report = await calls.Invoke("report", new JsonObject
        {
            ["run_handle"] = run, ["outcome"] = "INCONCLUSIVE", ["summary"] = "No episode", ["evidence"] = new JsonArray(),
        }, "claude-code");
        Assert.StartsWith("Reported.", Text(report));
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "report.json")))!;
        Assert.Equal("codex", (string?)saved["client"]);
        Assert.DoesNotContainSubstring(run, saved.ToJsonString());
    }

    [Test]
    public async Task A_late_caller_cannot_read_the_end_of_another_run_or_control_the_next_one()
    {
        var output = new LineOutput();
        await using var server = Server(output);
        var calls = new Modern(server, output);
        await server.ServeAsync(new StringReader(
            """{"jsonrpc":"2.0","method":"initialize","id":99,"params":{"clientInfo":{"name":"codex"}}}"""));
        await output.Answer(99);
        var starting = calls.Invoke("start_run", Request);
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        var first = Handle(await starting, "run_handle");
        var folder = Assert.Single(Directory.GetDirectories(PlaytestRun.RunsFolder(_project)));
        await editor.LeaveAsync();
        var deadline = DateTime.UtcNow + Patience;
        while (File.Exists(InvitePath))
        {
            Assert.True(DateTime.UtcNow < deadline, "the run never ended");
            await Task.Delay(20);
        }

        var file = Path.Combine(folder, "report.json");
        Assert.Equal("an MCP client", (string?)JsonNode.Parse(await File.ReadAllTextAsync(file))!["client"]);
        Assert.DoesNotContainSubstring(folder, (await server.CallAsync("snapshot", [])).Text);
        Assert.DoesNotContainSubstring(folder, Text(await calls.Invoke("snapshot", new JsonObject { ["run_handle"] = "wrong" })));
        Assert.Contains(file, Text(await calls.Invoke("snapshot", new JsonObject { ["run_handle"] = first })));

        var restarting = server.CallAsync("start_run", Request);
        await using var second = await FakeEditor.InvitedAsync(_rendezvous, _project);
        Assert.False((await restarting).Error);
        var stale = await calls.Invoke("snapshot", new JsonObject { ["run_handle"] = first });
        Assert.True((bool)stale["result"]!["isError"]!);
        Assert.True((await server.CallAsync("snapshot", new JsonObject { ["run_handle"] = first })).Error);
        Assert.False((await server.CallAsync("snapshot", [])).Error);
    }

    [Test]
    public async Task A_delayed_start_and_a_probe_have_separate_handles_for_wait_and_stop()
    {
        var output = new LineOutput();
        await using var server = Server(output, waitSeconds: 0.5);
        var calls = new Modern(server, output);
        var starting = await calls.Invoke("start_run", Request);
        var start = Handle(starting, "call_handle");
        var status = await calls.Invoke("host_status", new JsonObject());
        Assert.False((bool)status["result"]!["isError"]!);
        Assert.Null(status["result"]!["structuredContent"]);
        Assert.Equal(ServerBusy, Text(status));
        Assert.True((await server.CallAsync("wait", [])).Error);
        var waiting = await calls.Invoke("wait", new JsonObject { ["call_handle"] = start });
        Assert.Equal(start, Handle(waiting, "call_handle"));
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        var run = Handle(await calls.Finish(waiting), "run_handle");
        var probing = await calls.Invoke("probe", new JsonObject { ["run_handle"] = run, ["code"] = Endless });
        var probe = Handle(probing, "call_handle");
        Assert.NotEqual(start, probe);
        Assert.NotEqual(run, probe);
        await editor.Saw("find").WaitAsync(Patience);
        await calls.CancelLast();
        var stillGoing = await calls.Invoke("wait", new JsonObject { ["call_handle"] = probe });
        Assert.Equal(probe, Handle(stillGoing, "call_handle"));
        Assert.True((await server.CallAsync("stop", [])).Error);
        foreach (var tool in new[] { "stop", "wait" })
        {
            var denied = await calls.Invoke(tool, new JsonObject { ["call_handle"] = start });
            Assert.True((bool)denied["result"]!["isError"]!);
            Assert.DoesNotContainSubstring(probe, Text(denied));
        }
        var checking = await server.CallAsync("host_status", new JsonObject());
        Assert.False(checking.Error);
        Assert.Equal(ServerBusy, checking.Text);
        var busy = await calls.Invoke("snapshot", new JsonObject { ["run_handle"] = run });
        Assert.True((bool)busy["result"]!["isError"]!);
        Assert.DoesNotContainSubstring(probe, Text(busy));
        var result = await calls.Finish(await calls.Invoke("stop", new JsonObject { ["call_handle"] = probe }));
        Assert.Contains("before the stop", Text(result));
        Assert.Contains("THE PROBE WAS STOPPED HERE", Text(result));
        Assert.True((bool)(await calls.Invoke("wait", new JsonObject { ["call_handle"] = probe }))["result"]!["isError"]!);
    }

    static string Inline(int id, string tool, JsonObject args)
    {
        var message = JsonNode.Parse(Call(id, tool, args))!;
        message["params"]!["_meta"] = McpProtocolTests.Meta;
        return message.ToJsonString();
    }

    [Test]
    public async Task A_start_cancelled_before_its_handle_was_sent_makes_way_for_the_next_one()
    {
        var (input, output) = (new LineInput(), new LineOutput());
        await using var server = Server(output);
        var serving = server.ServeAsync(input);
        input.Send(Inline(1, "start_run", Request));
        input.Send(Cancelled(1));
        input.Send(Inline(2, "start_run", Request));
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        var run = Handle(await output.Answer(2), "run_handle");
        input.Send(Inline(3, "snapshot", new JsonObject { ["run_handle"] = run }));
        Assert.False((bool)(await output.Answer(3))["result"]!["isError"]!);
        Assert.False(output.Answered(1), "a cancelled request was answered");
        input.End();
        await serving.WaitAsync(Patience);
    }

    [Test]
    public async Task A_run_that_opens_after_its_start_was_cancelled_is_closed()
    {
        var (input, output) = (new LineInput(), new LineOutput());
        await using var server = Server(output);
        var serving = server.ServeAsync(input);
        input.Send(Inline(1, "start_run", Request));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var first = await FakeEditor.InvitedAsync(_rendezvous, _project, gate: gate.Task))
        {
            await first.Saw("asked:context").WaitAsync(Patience);
            input.Send(Cancelled(1));
            input.Send("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
            await output.Answer(2);
            gate.SetResult();
            var deadline = DateTime.UtcNow + Patience;
            while (File.Exists(InvitePath))
            {
                Assert.True(DateTime.UtcNow < deadline, "the cancelled start left its run open");
                await Task.Delay(20);
            }
        }
        input.Send(Inline(3, "start_run", Request));
        await using var second = await FakeEditor.InvitedAsync(_rendezvous, _project);
        Handle(await output.Answer(3), "run_handle");
        Assert.False(output.Answered(1), "a cancelled request was answered");
        input.End();
        await serving.WaitAsync(Patience);
    }

    [Test]
    public async Task A_probe_cancelled_before_its_handle_was_sent_stops_and_the_run_goes_on()
    {
        var (input, output) = (new LineInput(), new LineOutput());
        await using var server = Server(output);
        var serving = server.ServeAsync(input);
        input.Send(Inline(1, "start_run", Request));
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        var run = Handle(await output.Answer(1), "run_handle");
        input.Send(Inline(2, "probe", new JsonObject { ["run_handle"] = run, ["code"] = Endless }));
        await editor.Saw("find").WaitAsync(Patience);
        input.Send(Cancelled(2));
        input.Send(Inline(3, "probe", new JsonObject { ["run_handle"] = run, ["code"] = "\"played\"" }));
        var probed = Text(await output.Answer(3));
        Assert.Contains("played", probed);
        Assert.DoesNotContainSubstring("Stopped before it began.", probed);
        Assert.False(output.Answered(2), "a cancelled request was answered");
        input.End();
        await serving.WaitAsync(Patience);
    }

    [Test]
    public async Task Closing_the_stdio_session_during_play_stops_the_probe_and_drains_its_reply()
    {
        var (input, output) = (new LineInput(), new LineOutput());
        await using var server = Server(output);
        var serving = server.ServeAsync(input, stopOnEnd: true);
        input.Send(Call(1, "start_run", Request));
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        Assert.False((bool)(await output.Answer(1))["result"]!["isError"]!);

        input.Send(Call(2, "probe", new JsonObject { ["code"] = Endless }));
        await editor.Saw("find").WaitAsync(Patience);
        input.End();
        await serving.WaitAsync(Patience);
        var reply = Text(await output.Answer(2));
        Assert.Contains("before the stop", reply);
        Assert.Contains("THE PROBE WAS STOPPED HERE", reply);
    }

    [Test]
    public async Task A_client_that_cancels_the_request_of_the_call_in_progress_stops_it()
    {
        var (input, output) = (new LineInput(), new LineOutput());
        await using var server = Server(output);
        var serving = server.ServeAsync(input);
        input.Send(Call(1, "start_run", Request));
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        var started = await output.Answer(1);
        Assert.False(started["result"]!["isError"]!.GetValue<bool>(), Text(started));

        input.Send(Call(2, "probe", new JsonObject { ["code"] = Endless }));
        await editor.Saw("find").WaitAsync(Patience);
        input.Send(Cancelled(7));
        input.Send("""{"jsonrpc":"1.0","method":"notifications/cancelled","params":{"requestId":2}}""");
        input.Send("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"stop","arguments":[]}}""");
        var invalid = await output.Answer(4);
        Assert.Null(invalid["result"]);
        Assert.Equal(-32602, (int)invalid["error"]!["code"]!);
        input.Send("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        await output.Answer(3);
        Assert.False(output.Answered(2), "the cancellation of another request stopped the call");

        input.Send(Cancelled(2));
        var probed = await output.Answer(2);
        Assert.Contains("before the stop", Text(probed));
        Assert.DoesNotContainSubstring("sandbox failed", Text(probed));
        input.End();
        await serving.WaitAsync(Patience);
    }

    [Test]
    public async Task A_client_that_cancels_its_wait_for_the_call_in_progress_stops_it()
    {
        var (input, output) = (new LineInput(), new LineOutput());
        await using var server = Server(output, waitSeconds: 10);
        var starting = server.CallAsync("start_run", Request);
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        var started = await starting;
        while (started.Text.StartsWith("start_run is still going", StringComparison.Ordinal))
            started = await server.CallAsync("wait", []);
        Assert.False(started.Error, started.Text);
        var serving = server.ServeAsync(input);

        input.Send(Call(2, "probe", new JsonObject { ["code"] = Endless }));
        await editor.Saw("find").WaitAsync(Patience);
        Assert.StartsWith("probe is still going", Text(await output.Answer(2)));
        input.Send(Call(3, "wait", []));
        input.Send(Cancelled(3));
        var waited = Text(await output.Answer(3));
        for (var id = 4; waited.StartsWith("probe is still going", StringComparison.Ordinal); id++)
        {
            input.Send(Call(id, "wait", []));
            waited = Text(await output.Answer(id));
        }
        Assert.Contains("before the stop", waited);
        Assert.Contains("THE PROBE WAS STOPPED HERE", waited);
        input.End();
        await serving.WaitAsync(Patience);
    }

    [Test]
    public async Task A_stop_while_a_call_that_does_not_play_is_going_is_refused_and_the_next_probe_plays()
    {
        await using var server = Server();
        var starting = server.CallAsync("start_run", Request);
        Assert.Equal("start_run is still going and can't be stopped: call wait.", (await server.CallAsync("stop", [])).Text);
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        Assert.False((await starting).Error);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.Gate = gate.Task;
        var looking = server.CallAsync("snapshot", []);
        Assert.Equal("snapshot is still going and can't be stopped: call wait.", (await server.CallAsync("stop", [])).Text);
        gate.SetResult();
        await looking.WaitAsync(Patience);

        var probed = await server.CallAsync("probe", new JsonObject { ["code"] = "\"played\"" }).WaitAsync(Patience);
        Assert.Contains("played", probed.Text);
        Assert.DoesNotContainSubstring("Stopped before it began.", probed.Text);
    }

    [Test]
    public async Task A_cancellation_of_a_call_that_does_not_play_leaves_the_next_probe_to_play()
    {
        var (input, output) = (new LineInput(), new LineOutput());
        await using var server = Server(output);
        var serving = server.ServeAsync(input);
        input.Send(Call(1, "start_run", Request));
        await using var editor = await FakeEditor.InvitedAsync(_rendezvous, _project);
        Assert.False((await output.Answer(1))["result"]!["isError"]!.GetValue<bool>());

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.Gate = gate.Task;
        input.Send(Call(2, "snapshot", []));
        input.Send(Cancelled(2));
        input.Send("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        await output.Answer(3);
        gate.SetResult();
        await output.Answer(2);

        input.Send(Call(4, "probe", new JsonObject { ["code"] = "\"played\"" }));
        var probed = Text(await output.Answer(4));
        Assert.Contains("played", probed);
        Assert.DoesNotContainSubstring("Stopped before it began.", probed);
        input.End();
        await serving.WaitAsync(Patience);
    }
}

public class FramesRelayTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    static string Folder() => Path.Combine(Path.GetTempPath(), "cluewren-relay-" + Guid.NewGuid().ToString("N"));

    const string FrameRun = "123456789abcdef0123456789abcdef0";

    static string Name(string folder) => FramesRelay.NameFor(folder, FrameRun);

    static Task<ToolResult?> Ask(string folder, JsonObject args, string frameRun = FrameRun)
    {
        args["frame_run"] = frameRun;
        return FramesRelay.AskAsync(folder, args, default).WaitAsync(Patience);
    }

    [Test]
    public async Task Two_runs_in_one_working_folder_return_only_the_images_named_by_the_caller()
    {
        var folder = Folder();
        var other = Guid.NewGuid().ToString("N");
        await using var first = FramesRelay.Serve(folder, FrameRun, _ => Task.FromResult(new ToolResult("first", [new byte[] { 1 }])));
        await using var second = FramesRelay.Serve(folder, other, _ => Task.FromResult(new ToolResult("second", [new byte[] { 2 }])));
        var answers = await Task.WhenAll(Ask(folder, [], other), Ask(folder, [], FrameRun));
        Assert.Equal(new byte[] { 2 }, Assert.Single(answers[0]!.Images));
        Assert.Equal(new byte[] { 1 }, Assert.Single(answers[1]!.Images));
        Assert.Null(await FramesRelay.AskAsync(folder, new JsonObject(), default));
    }

    [Test]
    [Arguments(65536, true)]
    [Arguments(65537, false)]
    [Arguments(131072, false)]
    public async Task The_relay_counts_the_last_chunk_of_a_request_before_its_newline(int bytes, bool fits)
    {
        var folder = Folder();
        var calls = 0;
        await using var relay = FramesRelay.Serve(folder, FrameRun, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(ToolResult.Say("served"));
        });
        using var limit = new CancellationTokenSource(Patience);
        await using var pipe = new NamedPipeClientStream(".", Name(folder), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(limit.Token);
        var request = new JsonObject { ["frame_run"] = FrameRun }.ToJsonString().PadRight(bytes);
        string? reply;
        try
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), limit.Token);
            using var reader = new StreamReader(pipe);
            reply = await reader.ReadLineAsync(limit.Token);
        }
        catch (IOException) when (!fits)
        {
            reply = null;
        }
        Assert.Equal(fits, reply?.Contains("served") == true);
        Assert.Equal(fits ? 1 : 0, calls);
        Assert.Equal("served", (await Ask(folder, []))!.Text);
    }

    [Test]
    public async Task The_relay_keeps_argument_names_case_sensitive()
    {
        var folder = Folder();
        await using var relay = FramesRelay.Serve(folder, FrameRun,
            args => Task.FromResult(ToolResult.Say(args["count"]?.ToString() ?? "default")));
        Assert.Equal("default", (await Ask(folder, new JsonObject { ["Count"] = 8 }))?.Text);
        Assert.Equal("5", (await Ask(folder, new JsonObject { ["count"] = 5, ["Count"] = 8 }))?.Text);
        Assert.Equal("default", (await Ask(folder, []))?.Text);
    }

    [Test]
    public async Task A_duplicate_key_cannot_end_the_relay()
    {
        var folder = Folder();
        await using var relay = FramesRelay.Serve(folder, FrameRun, _ => Task.FromResult(ToolResult.Say("served")));
        using var limit = new CancellationTokenSource(Patience);
        await using var pipe = new NamedPipeClientStream(".", Name(folder), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(limit.Token);
        var request = $$"""{"frame_run":"{{FrameRun}}","count":2,"count":3}""";
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), limit.Token);
        using var reader = new StreamReader(pipe);
        Assert.Null(await reader.ReadLineAsync(limit.Token));
        Assert.Equal("served", (await Ask(folder, []))!.Text);
    }

    [Test]
    public async Task The_caller_explains_an_oversized_request_without_sending_it()
    {
        var folder = Folder();
        var calls = 0;
        await using var relay = FramesRelay.Serve(folder, FrameRun, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(ToolResult.Say("served"));
        });
        var result = await Ask(folder, new JsonObject { ["extra"] = new string('a', 65536) });
        Assert.NotNull(result);
        Assert.True(result.Error);
        Assert.Contains("too large", result.Text);
        Assert.Equal(0, calls);
        Assert.Equal("served", (await Ask(folder, []))!.Text);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task The_answer_limit_allows_exactly_eight_mib_and_the_next_call_still_works(int extra)
    {
        var folder = Folder();
        var calls = 0;
        var overhead = JsonSerializer.SerializeToUtf8Bytes(ToolResult.Say(""), JsonSerializerOptions.Web).Length;
        var text = new string('a', (8 << 20) - overhead + extra);
        await using var relay = FramesRelay.Serve(folder, FrameRun, _ => Task.FromResult(
            Interlocked.Increment(ref calls) == 1 ? ToolResult.Say(text) : ToolResult.Say("served")));
        var first = await Ask(folder, []);
        if (extra == 0)
            Assert.Equal(text, first?.Text);
        else
            Assert.Null(first);
        Assert.Equal("served", (await Ask(folder, []))!.Text);
    }

    [Test]
    public async Task Incomplete_or_excessive_image_results_are_refused()
    {
        var folder = Folder();
        ToolResult[] bad = [new(null!, []), new("no list", null!), new("no picture", [null!]),
            new("too many", Enumerable.Repeat(new byte[] { 1 }, FrameRecorder.MaxFrames + 1).ToArray())];
        var calls = 0;
        await using var relay = FramesRelay.Serve(folder, FrameRun, _ =>
            Task.FromResult(calls < bad.Length ? bad[calls++] : ToolResult.Say("served")));
        foreach (var _ in bad)
            Assert.Null(await Ask(folder, []));
        Assert.Equal("served", (await Ask(folder, []))!.Text);
    }

    [Test]
    public async Task A_relayed_frame_reaches_the_agent_as_one_base64_image()
    {
        var folder = Folder();
        byte[] jpeg = [0xfb, 0xef, 0xff, 0x02];
        await using var relay = FramesRelay.Serve(folder, FrameRun, _ => Task.FromResult(new ToolResult("one frame", [jpeg])));
        var output = new LineOutput();
        await using var server = new McpServer(output) { WorkingFolder = folder };
        var call = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "frames", ["arguments"] = new JsonObject { ["frame_run"] = FrameRun } },
        };
        await server.ServeAsync(new StringReader(call.ToJsonString()));
        var result = (await output.Answer(1).WaitAsync(Patience))["result"]!;
        Assert.False(result["isError"]!.GetValue<bool>());
        var content = result["content"]!.AsArray();
        Assert.Equal(2, content.Count);
        Assert.Equal("one frame", content[0]!["text"]!.GetValue<string>());
        Assert.Equal("image", content[1]!["type"]!.GetValue<string>());
        Assert.Equal("image/jpeg", content[1]!["mimeType"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(jpeg), content[1]!["data"]!.GetValue<string>());
    }

    [Test]
    public async Task What_serves_a_folder_answers_its_frames_calls_with_the_text_and_every_image()
    {
        var folder = Folder();
        var large = new byte[3_000_000];
        Random.Shared.NextBytes(large);
        byte[][] jpegs = [[0xFF, 0xD8, 0xFF], large, []];
        var asked = new List<JsonObject>();
        await using var relay = FramesRelay.Serve(folder, FrameRun, args =>
        {
            asked.Add(args);
            return Task.FromResult(asked.Count == 1
                ? new ToolResult("3 frames of episode 2", jpegs)
                : ToolResult.Say("No episode 7: the latest is 2.", true));
        });

        var frames = await Ask(folder, new JsonObject { ["episode"] = 2, ["start"] = 1.5 });
        Assert.Equal(("3 frames of episode 2", false), (frames!.Text, frames.Error));
        Assert.Equal(jpegs, frames.Images);

        var none = await Ask(folder.ToUpperInvariant() + Path.DirectorySeparatorChar, new JsonObject { ["episode"] = 7 });
        Assert.Equal(("No episode 7: the latest is 2.", true), (none!.Text, none.Error));
        Assert.Empty(none.Images);
        Assert.Equal(2, asked.Count);
        Assert.All(asked, args => Assert.Equal(FrameRun, args["frame_run"]!.GetValue<string>()));
        Assert.Equal((2, 1.5), (asked[0]["episode"]!.GetValue<int>(), asked[0]["start"]!.GetValue<double>()));
        Assert.Equal(7, asked[1]["episode"]!.GetValue<int>());
    }

    [Test]
    public async Task A_call_that_fails_where_it_is_served_gets_no_answer_and_the_next_one_is_served()
    {
        var folder = Folder();
        var calls = 0;
        await using var relay = FramesRelay.Serve(folder, FrameRun, _ => Interlocked.Increment(ref calls) == 1
            ? throw new InvalidOperationException("the run is closing")
            : Task.FromResult(ToolResult.Say("served")));
        Assert.Null(await Ask(folder, []));
        Assert.Equal("served", (await Ask(folder, []))!.Text);
    }

    [Test]
    public async Task Nothing_is_answered_for_a_folder_that_nobody_serves_or_no_longer_serves()
    {
        var (served, other) = (Folder(), Folder());
        Assert.NotEqual(Name(served), Name(other));
        Assert.Null(await Ask(other, []));
        var relay = FramesRelay.Serve(served, FrameRun, _ => Task.FromResult(ToolResult.Say("served")));
        try
        {
            Assert.Null(await Ask(other, []));
            Assert.Null(await Ask(Path.GetDirectoryName(served)!, []));
            Assert.Equal("served", (await Ask(served, []))!.Text);
        }
        finally
        {
            await relay.DisposeAsync().AsTask().WaitAsync(Patience);
        }
        Assert.Null(await Ask(served, []));
    }

    [Test]
    public async Task A_folder_is_named_by_what_it_is_and_not_by_how_it_is_spelled()
    {
        var root = Directory.CreateTempSubdirectory("cluewren-relay").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "Project")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root, "Other")).FullName;
            Assert.Equal(Name(folder), Name(folder.ToUpperInvariant() + Path.DirectorySeparatorChar));
            Assert.NotEqual(Name(folder), Name(other));
            if (!OperatingSystem.IsWindows())
                return;
            var link = Path.Combine(root, "Link");
            Assert.Equal(0, await ProjectBindingTests.RunAsync("cmd.exe", "/c", "mklink", "/J", link, folder));
            try
            {
                Assert.Equal(Name(folder), Name(link));
            }
            finally
            {
                Directory.Delete(link);
            }
            var sensitive = Directory.CreateDirectory(Path.Combine(root, "Sensitive")).FullName;
            var pair = await ProjectBindingTests.CreateCasePairAsync(sensitive);
            if (pair is null)
                Assert.Skip("inconclusive: fsutil can't make a case-sensitive folder on this machine");
            Assert.NotEqual(Name(pair.Value.Upper), Name(pair.Value.Lower));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task Closing_does_not_wait_for_a_call_still_being_answered()
    {
        var folder = Folder();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = FramesRelay.Serve(folder, FrameRun, _ =>
        {
            entered.SetResult();
            return new TaskCompletionSource<ToolResult>().Task;
        });
        var asking = Ask(folder, []);
        await entered.Task.WaitAsync(Patience);
        await relay.DisposeAsync().AsTask().WaitAsync(Patience);
        Assert.Null(await asking);
    }
}
