using System.Diagnostics;
using System.Text.Json.Nodes;
using Cluewren.Mcp;

namespace Cluewren.Tests;

public class McpOutputTests
{
    sealed class Requests(int total) : TextReader
    {
        public int Sent { get; private set; }

        public override Task<string?> ReadLineAsync() => Task.FromResult(Sent == total ? null :
            $$"""{"jsonrpc":"2.0","id":{{++Sent}},"method":"ping"}""");
    }

    sealed class SlowOutput : StringWriter
    {
        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task WriteLineAsync(string? value)
        {
            Writing.TrySetResult();
            await Ready.Task;
            await base.WriteLineAsync(value);
        }

        public IEnumerable<int> Replies => ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!["id"]!.GetValue<int>());
    }

    [Test]
    public async Task Closing_input_still_allows_complete_replies_to_reach_the_reader()
    {
        using var output = new SlowOutput();
        await using var server = new McpServer(output);
        var sending = server.ServeAsync(new Requests(3));
        bool ended = sending.IsCompleted;
        output.Ready.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(ended);
        Assert.Equal([1, 2, 3], output.Replies);
    }

    [Test]
    public async Task A_busy_pipe_limits_read_ahead_and_resumes_without_missing_a_request()
    {
        using var output = new SlowOutput();
        using var input = new Requests(128);
        await using var server = new McpServer(output);
        var sending = server.ServeAsync(input);
        int sent = input.Sent;
        output.Ready.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(sent is > 1 and < 128, $"Read {sent} requests while output was blocked.");
        Assert.Equal(Enumerable.Range(1, 128), output.Replies.Order());
    }

    [Test, RequiresWindows]
    public async Task A_client_that_closed_its_read_pipe_cannot_receive_a_successful_reply()
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Cluewren.exe"))
        {
            ArgumentList = { "mcp" }, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["CLUEWREN_SANDBOX"] = "auto";
        using var brain = Process.Start(start)!;
        try
        {
            var error = brain.StandardError.ReadToEndAsync();
            brain.StandardOutput.Close();
            await brain.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            brain.StandardInput.Close();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await brain.WaitForExitAsync(limit.Token);
            Assert.Equal(2, brain.ExitCode);
            Assert.Contains("before all replies were sent", await error);
        }
        finally
        {
            if (!brain.HasExited)
                brain.Kill();
        }
    }

    [Test]
    public async Task A_broken_output_ends_the_session_even_when_the_client_sends_nothing_more()
    {
        using var output = new SlowOutput();
        using var input = new LineInput();
        await using var server = new McpServer(output);
        var serving = server.ServeAsync(input);
        try
        {
            input.Send("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
            await output.Writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            output.Ready.SetException(new IOException());
            await Assert.ThrowsAsync<IOException>(() => serving.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            input.End();
        }
    }

    [Test]
    public async Task Incomplete_unicode_escapes_do_not_end_the_connection()
    {
        using var output = new StringWriter();
        await using var server = new McpServer(output);
        const string input = """
            {"jsonrpc":"2.0","id":1,"method":"\uD800"}
            {"jsonrpc":"2.0","id":"\uDC00","method":"ping"}
            {"jsonrpc":"2.0","id":3,"method":"ping","\ud800":null}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"stop","arguments":{"values":["\uDC00"]}}}
            {"jsonrpc":"2.0","id":"\uD83D\uDC26","method":"ping"}
            {"jsonrpc":"2.0","id":"\\ud800","method":"ping"}
            """;
        await server.ServeAsync(new StringReader(input));
        var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.Equal(6, replies.Length);
        foreach (var reply in replies.Take(4))
        {
            Assert.Null(reply["id"]);
            Assert.Equal(-32700, (int)reply["error"]!["code"]!);
        }
        Assert.Equal("\U0001F426", (string?)replies[4]["id"]);
        Assert.Equal(@"\ud800", (string?)replies[5]["id"]);
    }

    [Test]
    public async Task A_failed_write_does_not_end_as_a_successful_session()
    {
        using var output = new SlowOutput();
        await using var server = new McpServer(output);
        output.Ready.SetException(new IOException());
        await Assert.ThrowsAsync<IOException>(() => server.ServeAsync(new Requests(1)));
    }
}
