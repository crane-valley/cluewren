using Cluewren.Bridge;
using Cluewren.Sandbox;

namespace Cluewren.Tests;

public sealed class RunCommandTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("cluewren-run-").FullName;
    string Discovery => Path.Combine(_root, "discovery");
    string InvitePath => Rendezvous.InvitePath(Discovery, Environment.ProcessId);

    public void Dispose() => Directory.Delete(_root, true);

    [Test]
    public void The_default_play_time_does_not_limit_connection_time()
    {
        Assert.Equal(new RunOptions("run folder", 30, null, null), RunOptions.Parse(["run folder"]));
    }

    [Test]
    public void Play_time_is_independent_of_the_order_of_options()
    {
        var expected = new RunOptions("run folder", 6.25, _root, TimeSpan.FromSeconds(2));
        Assert.Equal(expected, RunOptions.Parse(["--project", _root, "run folder", "6.25", "--connect-timeout-seconds", "2"]));
        Assert.Equal(expected, RunOptions.Parse(["run folder", "--connect-timeout-seconds", "2", "--project", _root, "6.25"]));
    }

    [Test]
    [Arguments("")]
    [Arguments("0")]
    [Arguments("-1")]
    [Arguments("NaN")]
    [Arguments("Infinity")]
    [Arguments("1e999")]
    [Arguments("ten")]
    [Arguments("5,2")]
    [Arguments("--seconds")]
    public void Bad_durations_are_not_silently_replaced_with_the_default(string seconds) =>
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", seconds]));

    [Test]
    [Arguments("0")]
    [Arguments("-1")]
    [Arguments("0.5")]
    [Arguments("4294968")]
    [Arguments("9999999999999")]
    public void The_connection_limit_must_fit_the_timer(string limit) =>
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", "--connect-timeout-seconds", limit]));

    [Test]
    public void Missing_extra_and_repeated_arguments_fail()
    {
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse([]));
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse([" "]));
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", "10", "15"]));
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", "--project", _root, "--project", _root]));
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", "--connect-timeout-seconds"]));
        Assert.ThrowsExactly<ArgumentException>(() =>
            RunOptions.Parse(["run", "--connect-timeout-seconds", "1", "--connect-timeout-seconds", "2"]));
    }

    [Test]
    public void An_unknown_option_is_named() =>
        Assert.Contains("--timeout", Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", "--timeout", "5"])).Message);

    [Test]
    public void A_host_must_be_one_of_the_two_explicit_choices()
    {
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", "--host"]));
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", "--host", "player"]));
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", "--host", "Editor"]));
        Assert.ThrowsExactly<ArgumentException>(() => RunOptions.Parse(["run", "--host", "editor", "--host", "game"]));
    }

    [Test]
    [Arguments("game", "editor")]
    [Arguments("editor", "game")]
    public async Task An_explicit_host_selects_the_older_matching_process_and_checks_its_hello(string host, string other)
    {
        File.WriteAllText(Path.Combine(_root, "harness.cs"), "class A : Harness { }");
        using var newer = new OtherProcess();
        Advert.Write(Discovery, Environment.ProcessId, _root, host: host);
        var path = Advert.Write(Discovery, newer.Pid, _root, host: other);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = RunCommand.RunAsync(["--host", host, _root, "--project", _root],
            SandboxMode.Auto, Discovery, stop.Token);
        try
        {
            var invite = await WaitForInvite(run, stop.Token);
            Assert.False(File.Exists(Rendezvous.InvitePath(Discovery, newer.Pid)));
            var secret = Convert.FromBase64String(invite.Secret);
            var hello = FakePlugin.Hello(secret, Handshake.NewNonce(), _root, host: other);
            Assert.Equal("host", (await FakePlugin.RefusedAsync(invite.Url, hello)).Code);
            var missing = FakePlugin.Hello(secret, Handshake.NewNonce(), _root);
            missing.Remove("host");
            Assert.Equal("host", (await FakePlugin.RefusedAsync(invite.Url, missing)).Code);
            await using var plugin = await FakePlugin.ConnectAsync(invite.Url, secret, _root, host: host);
            using var first = await plugin.ReceiveAsync();
            Assert.Equal("request", first.RootElement.GetProperty("type").GetString());
            stop.Cancel();
            Assert.Equal(130, await run);
            Assert.False(File.Exists(InvitePath));
        }
        finally
        {
            stop.Cancel();
            await run;
        }
    }

    [Test]
    public async Task A_missing_harness_stops_the_command_before_discovery()
    {
        Assert.Equal(2, await RunCommand.RunAsync([_root], SandboxMode.Auto, Discovery, new CancellationToken(true)));
        Assert.False(Directory.Exists(Discovery));
        Assert.False(Directory.Exists(Path.Combine(_root, "work")));
    }

    [Test]
    public async Task A_missing_editor_times_out_even_without_an_invitation()
    {
        File.WriteAllText(Path.Combine(_root, "harness.cs"), "");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await RunCommand.RunAsync([_root, "--project", _root, "--connect-timeout-seconds", "1"],
            SandboxMode.Auto, Discovery, stop.Token);
        Assert.Equal(1, result);
        Assert.False(stop.IsCancellationRequested);
        Assert.False(File.Exists(InvitePath));
    }

    async Task<Invite> WaitForInvite(Task<int> run, CancellationToken ct)
    {
        Invite? invitation;
        while ((invitation = Rendezvous.ReadInvite(InvitePath)) is null)
        {
            Assert.False(run.IsCompleted, "The run ended before the editor received an invitation.");
            await Task.Delay(10, ct);
        }
        return invitation;
    }

    [Test]
    public async Task The_connection_timer_stops_at_handshake_but_the_user_can_still_cancel()
    {
        File.WriteAllText(Path.Combine(_root, "harness.cs"), "class A : Harness { }");
        Advert.Write(Discovery, Environment.ProcessId, _root);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var run = RunCommand.RunAsync([_root, "6.25", "--project", _root, "--connect-timeout-seconds", "2"],
            SandboxMode.Auto, Discovery, stop.Token);
        try
        {
            var invite = await WaitForInvite(run, stop.Token);
            await using var plugin = await FakePlugin.ConnectAsync(invite.Url, Convert.FromBase64String(invite.Secret), _root);
            await Task.Delay(TimeSpan.FromSeconds(2.1), stop.Token);
            await plugin.AnswerNextAsync(new { project_dir = _root });
            using var start = await plugin.ReceiveAsync();
            Assert.Equal("session", start.RootElement.GetProperty("op").GetString());
            stop.Cancel();
            Assert.Equal(130, await run);
            Assert.False(File.Exists(InvitePath));
        }
        finally
        {
            stop.Cancel();
            await run;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_silent_editor_loses_its_invitation_on_timeout_or_cancellation(bool cancel)
    {
        File.WriteAllText(Path.Combine(_root, "harness.cs"), "");
        Advert.Write(Discovery, Environment.ProcessId, _root);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = RunCommand.RunAsync([_root, "--project", _root, "--connect-timeout-seconds", cancel ? "30" : "2"],
            SandboxMode.Auto, Discovery, stop.Token);
        try
        {
            await WaitForInvite(run, stop.Token);
            if (cancel) stop.Cancel();
            Assert.Equal(cancel ? 130 : 1, await run);
            Assert.False(File.Exists(InvitePath));
            Assert.False(Directory.Exists(Path.Combine(_root, "work")));
        }
        finally
        {
            stop.Cancel();
            await run;
        }
    }
}
