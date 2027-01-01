using System.Net.WebSockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Cluewren.Bridge;
using Cluewren.Mcp;
using Cluewren.Regression;

namespace Cluewren.Tests;

sealed class RequiresOtherOwnerAttribute : SkipConditionAttribute
{
    public override string? GetSkipReason()
    {
        if (!OperatingSystem.IsWindows()) return "Requires Windows.";
        using var identity = WindowsIdentity.GetCurrent();
        return identity.Owner is not { } owner || identity.User!.Equals(owner)
            ? "Requires a Windows runner that creates folders owned by a group."
            : null;
    }
}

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
        File.WriteAllBytes(Advert, JsonSerializer.SerializeToUtf8Bytes(editor, TestJson.Format));
        return editor;
    }

    [Test, RequiresWindows]
    [Arguments("ready")]
    [Arguments("refreshRequired")]
    public async Task A_regression_invite_is_exclusive_and_invisible_to_normal_runs(string availability)
    {
        MakeAdvert(availability);
        var invites = new DirectoryInfo(Rendezvous.InvitesFolder(Folder));
        Assert.False(invites.Exists);
        using var scope = ProjectScope.ExactlyAt(_root);
        using var cts = new CancellationTokenSource(5000);
        Task<TestLease> Get() => TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), cts.Token);
        using (var first = await Get())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = invites.GetAccessControl();
            Assert.Equal(identity.User, security.GetOwner(typeof(SecurityIdentifier)));
            Assert.True(security.AreAccessRulesProtected);
            Assert.Empty(Rendezvous.Editors(_root));
            Assert.True(File.Exists(Invite));
            Assert.False(File.Exists(Rendezvous.InvitePath(_root, Environment.ProcessId)));
            Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsExactlyAsync<TestError>(Get)).Reason);
            first.Verify();
        }
        Assert.False(File.Exists(Invite));
        Assert.True(File.Exists(Invite + ".lock"));
        using var second = await Get();
        second.Verify();
    }

    [Test, RequiresWindows]
    public async Task A_user_owned_invitation_folder_is_protected_before_use()
    {
        MakeAdvert();
        using var folder = new LocalFolder(Folder);
        var invites = new DirectoryInfo(folder.Child("invites", create: true));
        var security = invites.GetAccessControl();
        security.SetAccessRuleProtection(false, true);
        var extra = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.AddAccessRule(new FileSystemAccessRule(extra, FileSystemRights.ReadAttributes, AccessControlType.Allow));
        invites.SetAccessControl(security);
        var original = invites.GetAccessControl();
        Assert.False(original.AreAccessRulesProtected);
        Assert.Contains(original.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            rule => rule.IdentityReference.Equals(extra));

        using var scope = ProjectScope.ExactlyAt(_root);
        using var timeout = new CancellationTokenSource(5000);
        using var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), timeout.Token);
        lease.Verify();
        using var identity = WindowsIdentity.GetCurrent();
        var secured = invites.GetAccessControl();
        Assert.Equal(identity.User, secured.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(secured.AreAccessRulesProtected);
        AssertOwnerAccess(secured);
        AssertOwnerAccess(new FileInfo(Invite).GetAccessControl());
        AssertOwnerAccess(new FileInfo(Invite + ".lock").GetAccessControl());

        void AssertOwnerAccess(FileSystemSecurity acl)
        {
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
            var rule = Assert.Single(rules.Cast<FileSystemAccessRule>());
            Assert.Equal(identity.User, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
        }
    }

    [Test, RequiresOtherOwner]
    public async Task A_folder_owned_by_another_principal_is_rejected_without_changing_its_permissions()
    {
        MakeAdvert();
        var invites = Directory.CreateDirectory(Rendezvous.InvitesFolder(Folder));
        var original = invites.GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        Assert.NotEqual(identity.User, original.GetOwner(typeof(SecurityIdentifier)));
        using var scope = ProjectScope.ExactlyAt(_root);
        using var timeout = new CancellationTokenSource(5000);
        var error = await Assert.ThrowsExactlyAsync<TestError>(async () =>
        {
            using var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
                Handshake.NewSecret(), timeout.Token);
        });
        Assert.Equal(Reason.EditorBusy, error.Reason);
        Assert.Contains("own the invitation folder", error.Message);
        Assert.Equal(original.GetSecurityDescriptorBinaryForm(), invites.GetAccessControl().GetSecurityDescriptorBinaryForm());
        Assert.Empty(invites.GetFileSystemInfos());
    }

    [Test, RequiresWindows]
    [Arguments("busy", "ready")]
    [Arguments("recovering", "refreshRequired")]
    [Arguments("recovering", "otherEditor")]
    [Arguments("busy", "restartRequired")]
    public async Task The_next_invocation_only_waits_for_the_same_unclaimed_editor(string initial, string next)
    {
        var original = MakeAdvert(initial);
        using var scope = ProjectScope.ExactlyAt(_root);
        using var cts = new CancellationTokenSource(5000);
        Task<TestLease> Get() => TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), cts.Token);
        var pending = Get();
        Assert.False(File.Exists(Invite));
        var updated = next == "otherEditor"
            ? original with { State = "ready", EditorId = Guid.NewGuid().ToString("N") }
            : original with { State = next };
        File.WriteAllBytes(Advert + ".new", JsonSerializer.SerializeToUtf8Bytes(updated, TestJson.Format));
        File.Move(Advert + ".new", Advert, true);
        if (next is "otherEditor" or "restartRequired")
        {
            Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsExactlyAsync<TestError>(() => pending)).Reason);
            Assert.False(File.Exists(Invite));
            return;
        }
        using var lease = await pending;
        Assert.Equal(updated, lease.Editor);
        lease.Verify();
        File.WriteAllBytes(Advert, JsonSerializer.SerializeToUtf8Bytes(original, TestJson.Format));
        Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsExactlyAsync<TestError>(Get)).Reason);
        lease.Verify();
    }

    [Test, RequiresWindows]
    [Arguments("unclaimed")]
    [Arguments("claimed")]
    [Arguments("reloading")]
    [Arguments("cancelled-failure")]
    [Arguments("refresh-failure")]
    [Arguments("malformed")]
    [Arguments("missing-result")]
    public async Task Interrupted_or_invalid_initialization_reconciles_ownership_and_a_lost_finish_reply(string phase)
    {
        var advert = MakeAdvert();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var id = Guid.NewGuid();
        var connecting = UnityTestEditor.Connect(_root, _root, id, timeout.Token);
        while (!File.Exists(Invite))
        {
            if (connecting.IsFaulted) await connecting;
            await Task.Delay(10, timeout.Token);
        }
        var invitation = TestJson.Read<TestInvitation>(File.ReadAllBytes(Invite), Reason.ProtocolError);
        await using var first = await Join();
        var editor = await connecting;
        FakePlugin? resumed = null;
        Task? shutdown = null;
        try
        {
            var initialize = editor.Initialize(cancel.Token, cancel.Token);
            var acquire = await Read(first, "acquire");
            if (phase is "reloading" or "cancelled-failure" or "refresh-failure")
            {
                await Answer(first, acquire, "ready");
                var refresh = await Read(first, "refresh");
                if (phase == "refresh-failure")
                    await Refuse(refresh, "refresh_failed");
            }
            if (phase == "refresh-failure")
            {
                Assert.Equal(Reason.RefreshFailed, (await Assert.ThrowsExactlyAsync<TestError>(() => initialize)).Reason);
            }
            else if (phase is "malformed" or "missing-result")
            {
                var request = acquire.GetProperty("id").GetInt64();
                if (phase == "missing-result")
                    await first.SendAsync(new { type = "response", id = request, ok = true });
                else
                    await first.SendAsync(new { type = "response", id = request, ok = true, result = 42 });
                Assert.Equal(Reason.ProtocolError, (await Assert.ThrowsExactlyAsync<TestError>(() => initialize)).Reason);
            }
            else
            {
                cancel.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => initialize);
            }
            shutdown = editor.DisposeAsync().AsTask();
            var finish = await Read(first, "finish");
            var payload = finish.GetProperty("args").GetProperty("payload");
            Assert.Equal(phase is "reloading" or "cancelled-failure" or "refresh-failure",
                payload.TryGetProperty("interruptedRefresh", out var refreshFlag) && refreshFlag.GetBoolean());
            if (phase == "refresh-failure")
            {
                await Refuse(finish, "editor_busy");
                var retry = Read(first, "finish");
                Assert.Same(retry, await Task.WhenAny(retry, shutdown));
                await Answer(first, await retry, "finished");
                await shutdown.WaitAsync(timeout.Token);
            }
            else if (phase is "reloading" or "cancelled-failure")
            {
                // The old domain handled finish, but reloaded before its reply reached the socket.
                await first.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "reload", timeout.Token);
                resumed = await Join(first.Session, finish.GetProperty("id").GetInt64());
                var retry = await Read(resumed, "finish");
                Assert.True(retry.GetProperty("id").GetInt64() > finish.GetProperty("id").GetInt64());
                if (phase == "cancelled-failure")
                {
                    await resumed.SendAsync(new
                    {
                        type = "response", id = retry.GetProperty("id").GetInt64(), ok = true,
                        result = new { id, state = "finished", failure = "refresh_failed" },
                    });
                    var failure = await Assert.ThrowsExactlyAsync<TestError>(() => shutdown.WaitAsync(timeout.Token));
                    Assert.Equal(Reason.RefreshFailed, failure.Reason);
                }
                else
                {
                    await Answer(resumed, retry, "finished");
                    await shutdown.WaitAsync(timeout.Token);
                }
            }
            else if (phase is "malformed" or "missing-result")
            {
                await Answer(first, finish, "notAcquired");
                var failed = await Assert.ThrowsExactlyAsync<TestError>(() => shutdown.WaitAsync(timeout.Token));
                Assert.Equal(Reason.CleanupError, failed.Reason);
            }
            else
            {
                await Answer(first, finish, phase == "claimed" ? "finished" : "notAcquired");
                await shutdown.WaitAsync(timeout.Token);
                Assert.True(finish.GetProperty("args").GetProperty("payload").GetProperty("interruptedAcquire").GetBoolean());
            }
            Assert.False(File.Exists(Invite));
        }
        finally
        {
            try
            {
                if (shutdown?.IsCompleted != true)
                {
                    var socket = (resumed ?? first).Socket;
                    if (socket.State == WebSocketState.Open)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test ended", CancellationToken.None);
                    try { await (shutdown ?? editor.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (TestError) { } // Preserve the failed assertion while the test connection winds down.
                }
            }
            finally
            {
                if (resumed != null) await resumed.DisposeAsync();
            }
        }

        async Task<FakePlugin> Join(string? session = null, long received = 0)
        {
            while (true)
            {
                var (plugin, proof) = await FakePlugin.BeginAsync(invitation.Url,
                    Convert.FromBase64String(invitation.Secret), _root, session, "unity", received, configure: hello =>
                    {
                        hello["features"] = new[] { "regression-v1" };
                        hello["regression_run"] = id;
                        hello["regression_editor"] = advert.EditorId;
                        hello["engine_version"] = advert.EngineVersion;
                        hello["plugin_version"] = advert.PluginVersion;
                    });
                if (session == null || session == plugin.Session)
                {
                    await plugin.ConfirmAsync(proof);
                    return plugin;
                }
                await plugin.DisposeAsync();
                await Task.Delay(10, timeout.Token);
            }
        }

        async Task<JsonElement> Read(FakePlugin plugin, string action)
        {
            while (true)
            {
                using var frame = await plugin.ReceiveAsync().WaitAsync(timeout.Token);
                var data = frame.RootElement;
                if (data.GetProperty("type").ValueEquals("regressionHeartbeat"))
                {
                    await plugin.SendAsync(data);
                    await plugin.SendAsync(data);
                    continue;
                }
                Assert.Equal("regression." + action, data.GetProperty("op").GetString());
                return data.Clone();
            }
        }

        Task Refuse(JsonElement sent, string error) => first.SendAsync(new
        {
            type = "response", id = sent.GetProperty("id").GetInt64(), ok = false, error,
        });

        Task Answer(FakePlugin plugin, JsonElement sent, string state) => plugin.SendAsync(new
        {
            type = "response", id = sent.GetProperty("id").GetInt64(), ok = true, result = new { id, state },
        });
    }

    [Test, RequiresWindows]
    public async Task A_recovering_advert_or_damaged_invitation_is_never_replaced()
    {
        using var scope = ProjectScope.ExactlyAt(_root);
        using var cts = new CancellationTokenSource(5000);
        Task<TestLease> Get() => TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), cts.Token);
        MakeAdvert("restartRequired");
        var restart = await Assert.ThrowsExactlyAsync<TestError>(Get);
        Assert.Equal(Reason.EditorBusy, restart.Reason);
        Assert.Contains("restart", restart.Message);
        MakeAdvert("recovering");
        Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsExactlyAsync<TestError>(Get)).Reason);
        MakeAdvert("unknown");
        Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsExactlyAsync<TestError>(Get)).Reason);
        MakeAdvert();
        File.WriteAllText(Invite, "{");
        Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsExactlyAsync<TestError>(Get)).Reason);
        Assert.Equal("{", File.ReadAllText(Invite));
    }

    [Test, RequiresWindows]
    public async Task A_reused_editor_pid_retires_the_old_invite_even_when_its_cli_is_alive()
    {
        var editor = MakeAdvert();
        var old = new TestInvitation(1, editor.Pid, editor.Born - 1, Guid.NewGuid().ToString("N"),
            Environment.ProcessId, Rendezvous.Born(Environment.ProcessId), Guid.NewGuid(),
            "ws://127.0.0.1:1234", Convert.ToBase64String(Handshake.NewSecret()));
        using (var folder = new LocalFolder(Folder))
            folder.Child("invites", create: true);
        var previous = JsonSerializer.SerializeToUtf8Bytes(old, TestJson.Format);
        File.WriteAllBytes(Invite, previous);
        using var scope = ProjectScope.ExactlyAt(_root);
        using var cts = new CancellationTokenSource(5000);
        var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), cts.Token);
        lease.Verify();
        File.WriteAllBytes(Invite, previous);
        Assert.ThrowsExactly<TestError>(() => lease.Dispose());
        Assert.Equal(previous, File.ReadAllBytes(Invite));
    }

    [Test, RequiresWindows]
    public async Task Verification_retries_a_temporary_exclusive_reader()
    {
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

    [Test, RequiresWindows]
    public async Task Old_adverts_for_dead_editors_do_not_use_the_live_editor_limit()
    {
        var current = MakeAdvert();
        using var scope = ProjectScope.ExactlyAt(_root);
        var folder = Rendezvous.EditorsFolder(Folder);
        for (int i = 0; i < 260; i++)
        {
            int pid = int.MaxValue - i;
            File.WriteAllBytes(Path.Combine(folder, pid + ".json"),
                JsonSerializer.SerializeToUtf8Bytes(current with { Pid = pid }, TestJson.Format));
        }
        using var timeout = new CancellationTokenSource(10000);
        using var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), timeout.Token);
        lease.Verify();
        Assert.Equal(current, lease.Editor);
        Assert.Equal(261, Directory.GetFiles(folder, "*.json").Length);
    }

    [Test, RequiresWindows]
    public async Task A_damaged_advert_can_be_ignored_only_when_its_process_is_gone()
    {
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
        Assert.Equal(Reason.EditorBusy, (await Assert.ThrowsExactlyAsync<TestError>(Get)).Reason);
        Assert.False(File.Exists(Invite));
    }

    [Test, RequiresWindows]
    public async Task A_damaged_invite_during_release_is_a_cleanup_error()
    {
        MakeAdvert();
        using var scope = ProjectScope.ExactlyAt(_root);
        using var timeout = new CancellationTokenSource(5000);
        var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), timeout.Token);
        File.WriteAllText(Invite, "{");
        Assert.Equal(Reason.CleanupError, Assert.ThrowsExactly<TestError>(lease.Dispose).Reason);
        Assert.Equal("{", File.ReadAllText(Invite));
    }

    [Test, RequiresWindows]
    public async Task An_unrelated_advert_cannot_block_the_selected_project()
    {
        var editor = MakeAdvert();
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        using var process = new OtherProcess();
        var unrelated = editor with { Pid = process.Pid, Born = 0, EditorId = "invalid", ProjectDir = other };
        File.WriteAllBytes(Path.Combine(Rendezvous.EditorsFolder(Folder), $"{process.Pid}.json"),
            JsonSerializer.SerializeToUtf8Bytes(unrelated, TestJson.Format));
        using var scope = ProjectScope.ExactlyAt(_root);
        using var timeout = new CancellationTokenSource(5000);
        using var lease = await TestLease.Acquire(_root, scope, Guid.NewGuid(), "ws://127.0.0.1:51234",
            Handshake.NewSecret(), timeout.Token);
        Assert.True(Rendezvous.Born(process.Pid) > 0);
        Assert.Equal(editor, lease.Editor);
        lease.Verify();
    }
}
