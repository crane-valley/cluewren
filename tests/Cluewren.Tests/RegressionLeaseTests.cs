using System.Text.Json;
using Cluewren.Bridge;
using Cluewren.Mcp;
using Cluewren.Regression;

namespace Cluewren.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class RegressionLeaseTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("cw-lease-").FullName;
    string Folder => Path.Combine(_root, TestLease.Namespace);
    string Advert => Path.Combine(Rendezvous.EditorsFolder(Folder), Environment.ProcessId + ".json");
    string Invite => Rendezvous.InvitePath(Folder, Environment.ProcessId);

    public void Dispose() => Directory.Delete(_root, true);

    TestAdvert MakeAdvert(string state = "ready")
    {
        int pid = Environment.ProcessId;
        var editor = new TestAdvert(1, pid, Rendezvous.Born(pid), Guid.NewGuid().ToString("N"), _root,
            "6000.7.0f1", PlaytestRun.KitVersion, state);
        Directory.CreateDirectory(Rendezvous.EditorsFolder(Folder));
        Directory.CreateDirectory(Rendezvous.InvitesFolder(Folder));
        File.WriteAllBytes(Advert, JsonSerializer.SerializeToUtf8Bytes(editor, TestJson.Format));
        return editor;
    }

    [Fact]
    public async Task A_regression_invite_is_exclusive_and_invisible_to_normal_runs()
    {
        if (!OperatingSystem.IsWindows()) return;
        MakeAdvert();
        using var scope = ProjectScope.ExactlyAt(_root);
        using var cts = new CancellationTokenSource(5000);
        Task<TestLease> Get() => TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), cts.Token);
        using (var first = await Get())
        {
            Assert.Empty(Rendezvous.Editors(_root));
            Assert.True(File.Exists(Invite));
            Assert.False(File.Exists(Rendezvous.InvitePath(_root, Environment.ProcessId)));
            Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsAsync<TestError>(Get)).Reason);
            first.Verify();
        }
        Assert.False(File.Exists(Invite));
        Assert.True(File.Exists(Invite + ".lock"));
        using var second = await Get();
        second.Verify();
    }

    [Fact]
    public async Task A_recovering_advert_or_damaged_invitation_is_never_replaced()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scope = ProjectScope.ExactlyAt(_root);
        using var cts = new CancellationTokenSource(5000);
        Task<TestLease> Get() => TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), cts.Token);
        MakeAdvert("restartRequired");
        var restart = await Assert.ThrowsAsync<TestError>(Get);
        Assert.Equal(Reason.EditorBusy, restart.Reason);
        Assert.Contains("restart", restart.Message);
        MakeAdvert("recovering");
        Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsAsync<TestError>(Get)).Reason);
        MakeAdvert();
        File.WriteAllText(Invite, "{");
        Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsAsync<TestError>(Get)).Reason);
        Assert.Equal("{", File.ReadAllText(Invite));
    }

    [Fact]
    public async Task A_reused_editor_pid_retires_the_old_invite_even_when_its_cli_is_alive()
    {
        if (!OperatingSystem.IsWindows()) return;
        var editor = MakeAdvert();
        var old = new TestInvitation(1, editor.Pid, editor.Born - 1, Guid.NewGuid().ToString("N"),
            Environment.ProcessId, Rendezvous.Born(Environment.ProcessId), Guid.NewGuid(),
            "ws://127.0.0.1:1234", Convert.ToBase64String(Handshake.NewSecret()));
        var previous = JsonSerializer.SerializeToUtf8Bytes(old, TestJson.Format);
        File.WriteAllBytes(Invite, previous);
        using var scope = ProjectScope.ExactlyAt(_root);
        using var cts = new CancellationTokenSource(5000);
        var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), cts.Token);
        lease.Verify();
        File.WriteAllBytes(Invite, previous);
        Assert.Throws<TestError>(() => lease.Dispose());
        Assert.Equal(previous, File.ReadAllBytes(Invite));
    }

    [Fact]
    public async Task Verification_retries_a_temporary_exclusive_reader()
    {
        if (!OperatingSystem.IsWindows()) return;
        MakeAdvert();
        using var scope = ProjectScope.ExactlyAt(_root);
        using var timeout = new CancellationTokenSource(10000);
        using var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), timeout.Token);
        using var started = new ManualResetEventSlim();
        Task verifying;
        using (File.Open(Invite, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            verifying = Task.Run(() => { started.Set(); lease.Verify(); }, timeout.Token);
            started.Wait(timeout.Token);
            await Task.Delay(100, timeout.Token);
        }
        await verifying;
    }

    [Fact]
    public async Task A_damaged_advert_can_be_ignored_only_when_its_process_is_gone()
    {
        if (!OperatingSystem.IsWindows()) return;
        MakeAdvert();
        var stale = Path.Combine(Rendezvous.EditorsFolder(Folder), "2147483647.json");
        File.WriteAllText(stale, "{");
        File.WriteAllText(Path.Combine(Rendezvous.EditorsFolder(Folder), "0.json"), "{");
        using var scope = ProjectScope.ExactlyAt(_root);
        using var timeout = new CancellationTokenSource(5000);
        Task<TestLease> Get() => TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), timeout.Token);
        using (var lease = await Get())
            lease.Verify();
        Assert.Equal("{", File.ReadAllText(stale));
        File.WriteAllText(Advert, "{");
        Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsAsync<TestError>(Get)).Reason);
        Assert.False(File.Exists(Invite));
    }

    [Fact]
    public async Task A_damaged_invite_during_release_is_a_cleanup_error()
    {
        if (!OperatingSystem.IsWindows()) return;
        MakeAdvert();
        using var scope = ProjectScope.ExactlyAt(_root);
        using var timeout = new CancellationTokenSource(5000);
        var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), timeout.Token);
        File.WriteAllText(Invite, "{");
        Assert.Equal(Reason.CleanupError, Assert.Throws<TestError>(lease.Dispose).Reason);
        Assert.Equal("{", File.ReadAllText(Invite));
    }

    [Fact]
    public async Task An_unrelated_advert_cannot_block_the_selected_project()
    {
        if (!OperatingSystem.IsWindows()) return;
        var editor = MakeAdvert();
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        var unrelated = editor with { Pid = 1, Born = 0, ProjectDir = other };
        File.WriteAllBytes(Path.Combine(Rendezvous.EditorsFolder(Folder), "1.json"),
            JsonSerializer.SerializeToUtf8Bytes(unrelated, TestJson.Format));
        using var scope = ProjectScope.ExactlyAt(_root);
        using var timeout = new CancellationTokenSource(5000);
        using var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), timeout.Token);
        lease.Verify();
    }
}
