using System.Text.Json.Nodes;
using Cluewren.Mcp;

namespace Cluewren.Tests;

public sealed class McpProtocolTests
{
    const string Version = "2026-07-28";
    const string Prefix = "io.modelcontextprotocol/";

    internal static JsonObject Meta => new()
    {
        [Prefix + "protocolVersion"] = Version,
        [Prefix + "clientCapabilities"] = new JsonObject(),
    };

    static async Task<JsonObject> Ask(string method, JsonObject parameters)
    {
        var output = new LineOutput();
        await using var server = new McpServer(output) { DecisionKey = "" };
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters };
        await server.ServeAsync(new StringReader(request.ToJsonString()));
        return await output.Answer(1);
    }

    [Test]
    public async Task Discovery_and_the_tool_list_need_no_handshake_and_identify_the_server()
    {
        var discover = (await Ask("server/discover", new JsonObject { ["_meta"] = Meta }))["result"]!;
        var meta = Meta;
        meta[Prefix + "clientCapabilities"]!["extensions"] = new JsonObject { ["org.example/addon"] = new JsonObject() };
        var list = (await Ask("tools/list", new JsonObject { ["_meta"] = meta }))["result"]!;
        foreach (var result in new[] { discover, list })
        {
            Assert.NotNull(result);
            Assert.Equal("complete", (string?)result["resultType"]);
            Assert.Equal("private", (string?)result["cacheScope"]);
            Assert.True((int)result["ttlMs"]! >= 0);
            var info = result["_meta"]![Prefix + "serverInfo"]!;
            Assert.Equal("cluewren", (string?)info["name"]);
            Assert.Equal(McpServer.Version, (string?)info["version"]);
        }
        Assert.NotNull(discover["capabilities"]!["tools"]);
        Assert.Contains("run_handle", (string)discover["instructions"]!);
        Assert.Contains("call_handle", (string)discover["instructions"]!);
        Assert.Equal(Version, (string?)discover["supportedVersions"]![0]);

        var tools = list["tools"]!.AsArray();
        Assert.Equal(McpServer.ToolList().Select(t => (string)t!["name"]!), tools.Select(t => (string)t!["name"]!));
        foreach (var tool in tools)
        {
            var name = (string)tool!["name"]!;
            var schema = tool["inputSchema"]!;
            Assert.False((bool)schema["additionalProperties"]!);
            if (name == "host_status")
            {
                Assert.Empty(schema["required"]!.AsArray());
                Assert.Equal(["project", "host"], schema["properties"]!.AsObject().Select(pair => pair.Key));
                continue;
            }
            if (name == "start_run")
            {
                Assert.Null(schema["properties"]!["run_handle"]);
                continue;
            }
            var handle = name switch { "wait" or "stop" => "call_handle", "frames" => "frame_run", _ => "run_handle" };
            Assert.Equal("string", (string?)schema["properties"]![handle]!["type"]);
            Assert.Contains(handle, schema["required"]!.AsArray().Select(x => (string)x!));
        }
        var legacy = (await Ask("tools/list", new JsonObject { ["_meta"] = new JsonObject { ["progressToken"] = 3 } }))["result"]!;
        Assert.Null(legacy["resultType"]);
        Assert.True(JsonNode.DeepEquals(McpServer.ToolList(), legacy["tools"]));
    }

    [Test]
    public async Task Unknown_versions_get_a_retry_list_even_for_inline_calls_but_initialize_negotiates_a_legacy_version()
    {
        var meta = Meta;
        meta[Prefix + "protocolVersion"] = "2099-01-01";
        var reply = await Ask("tools/call", new JsonObject { ["_meta"] = meta, ["name"] = "start_run" });
        Assert.Null(reply["result"]);
        Assert.Equal(-32022, (int)reply["error"]!["code"]!);
        var data = reply["error"]!["data"]!;
        Assert.Equal("2099-01-01", (string?)data["requested"]);
        Assert.Equal(Version, (string?)data["supported"]![0]);
        foreach (var version in new[] { "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25", Version, "2099-01-01" })
        {
            var answer = await Ask("initialize", new JsonObject { ["protocolVersion"] = version });
            Assert.Equal(version is Version or "2099-01-01" ? "2025-11-25" : version,
                (string?)answer["result"]!["protocolVersion"]);
        }
    }

    [Test]
    public async Task Incomplete_or_ill_typed_metadata_never_falls_through_to_legacy_tool_calls()
    {
        var noVersion = Meta;
        noVersion.Remove(Prefix + "protocolVersion");
        var badCapabilities = Meta;
        badCapabilities[Prefix + "clientCapabilities"] = 1;
        var badExtensions = Meta;
        badExtensions[Prefix + "clientCapabilities"]!["extensions"] = new JsonObject { ["org.example/addon"] = 1 };
        var badInfo = Meta;
        badInfo[Prefix + "clientInfo"] = new JsonObject { ["name"] = "x" };
        var badVersion = Meta;
        badVersion[Prefix + "protocolVersion"] = 1;
        foreach (var meta in new JsonNode?[] { null, "bad", noVersion, badCapabilities, badExtensions, badInfo, badVersion,
                     new JsonObject { [Prefix + "protocolVersion"] = Version }, new JsonObject { [Prefix + "clientInfo"] = new JsonObject() } })
        {
            var request = new JsonObject { ["name"] = "stop", ["_meta"] = meta };
            Assert.Equal(-32602, (int)(await Ask("tools/call", request))["error"]!["code"]!);
        }
        Assert.Equal(-32602, (int)(await Ask("server/discover", []))["error"]!["code"]!);
        foreach (var method in new[] { "ping", "initialize" })
            Assert.Equal(-32601, (int)(await Ask(method, new JsonObject { ["_meta"] = Meta }))["error"]!["code"]!);
    }

    [Test]
    [Arguments("run_harness", """{"run_handle":"h","seconds":"soon"}""", "Invalid seconds for run_harness: \"soon\". Pass a number.")]
    [Arguments("run_harness", """{"run_handle":"h","seconds":30,"restart":"maybe"}""", "Invalid restart for run_harness: \"maybe\". Pass true or false.")]
    [Arguments("start_run", """{"request":"test","kind":"verify","minutes":"ten"}""", "Invalid minutes for start_run: \"ten\". Pass a number.")]
    [Arguments("start_run", """{"request":"test","kind":"check"}""", "Invalid kind for start_run: \"check\". Pass verify, goal or explore.")]
    [Arguments("report", """{"run_handle":"h","outcome":"achieved","summary":"done","evidence":{"a":1}}""", "Invalid evidence for report: {\"a\":1}. Pass a list of strings.")]
    [Arguments("frames", """{"frame_run":"f","count":"2.5"}""", "Invalid count for frames: \"2.5\". Pass a whole number.")]
    public async Task What_cannot_be_read_is_refused_alike_in_both_protocols(string name, string args, string said)
    {
        foreach (var modern in new[] { true, false })
        {
            var arguments = JsonNode.Parse(args)!.AsObject();
            var call = new JsonObject { ["name"] = name, ["arguments"] = arguments };
            if (modern)
                call["_meta"] = Meta;
            else
                arguments.Remove("run_handle");
            var result = (await Ask("tools/call", call))["result"]!;
            Assert.True((bool)result["isError"]!);
            Assert.Equal(said, (string)result["content"]![0]!["text"]!);
        }
    }

    [Test]
    public async Task A_long_value_is_refused_without_repeating_all_of_it()
    {
        var call = new JsonObject
        {
            ["name"] = "run_harness", ["arguments"] = new JsonObject { ["seconds"] = new string('x', 5000) },
        };
        var said = (string)(await Ask("tools/call", call))["result"]!["content"]![0]!["text"]!;
        Assert.StartsWith("Invalid seconds for run_harness: \"xxx", said);
        Assert.True(said.Length < 200, said);
    }

    [Test]
    [Arguments("stop", "{}", "call_handle")]
    [Arguments("frames", "{}", "frame_run")]
    [Arguments("snapshot", "{}", "run_handle")]
    [Arguments("start_run", """{"request":"test","kind":"other"}""", "kind")]
    [Arguments("start_run", """{"request":"test","kind":"verify","minutes":1e999}""", "minutes")]
    [Arguments("report", """{"run_handle":"h","outcome":"achieved","summary":"done","evidence":[3]}""", "evidence")]
    [Arguments("frames", """{"frame_run":"f","count":1.5}""", "count")]
    [Arguments("wait", """{"call_handle":"h","wrong":true}""", "unexpected argument")]
    public async Task Invalid_inputs_give_the_caller_a_tool_error(string name, string args, string field)
    {
        var reply = await Ask("tools/call", new JsonObject { ["name"] = name, ["arguments"] = JsonNode.Parse(args), ["_meta"] = Meta });
        var result = reply["result"]!;
        Assert.Equal("complete", (string?)result["resultType"]);
        Assert.True((bool)result["isError"]!);
        Assert.Contains(field, (string)result["content"]![0]!["text"]!);
        Assert.DoesNotContainSubstring("wrong", result.ToJsonString());
    }
}
