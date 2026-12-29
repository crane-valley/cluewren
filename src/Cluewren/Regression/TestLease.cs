using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Cluewren.Bridge;
using static Cluewren.Regression.TestError;

namespace Cluewren.Regression;

public sealed record TestAdvert(int Version, int Pid, long Born, string EditorId, string ProjectDir,
    string EngineVersion, string PluginVersion, string State);

public sealed record TestInvitation(int Version, int EditorPid, long EditorBorn, string EditorId,
    int Pid, long Born, Guid RunId, string Url, string Secret);

[SupportedOSPlatform("windows")]
public sealed class TestLease : IDisposable
{
    public const string Namespace = "regression-v1";
    readonly LocalFolder _invites;
    readonly LocalFolder _adverts;
    readonly string _name;
    readonly TestInvitation _invitation;
    bool _disposed;

    public TestAdvert Editor { get; }
    public Guid RunId => _invitation.RunId;

    TestLease(TestAdvert editor, LocalFolder adverts, LocalFolder invites, Guid id, string url, byte[] secret)
    {
        _invites = invites;
        _adverts = adverts;
        _name = FileName(editor.Pid);
        Editor = editor;
        _invitation = new(1, editor.Pid, editor.Born, editor.EditorId, Environment.ProcessId,
            Rendezvous.Born(Environment.ProcessId), id, url, Convert.ToBase64String(secret));
        Require(_invitation.Born > 0, Reason.EditorBusy);
    }

    static string FileName(int pid) => pid.ToString(CultureInfo.InvariantCulture) + ".json";

    static bool Alive(int pid, long? born)
    {
        Require(pid > 0 && born is null or > 0, Reason.EditorBusy);
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && (born == null ||
                new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds() == born);
        }
        catch (ArgumentException) { return false; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new TestError(Reason.EditorBusy, "Cannot verify a running process.", e);
        }
    }

    static T? Read<T>(LocalFolder folder, string name) where T : class
    {
        try
        {
            byte[]? bytes = null;
            Retry(() => bytes = folder.Read(name, 65536, optional: true));
            return bytes == null ? null : TestJson.Read<T>(bytes, Reason.EditorBusy);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TestError)
        {
            throw new TestError(Reason.EditorBusy, "Cannot verify the editor's connection record.", e);
        }
    }

    static bool ConfirmedGone(int pid)
    {
        try { return !Alive(pid, null); }
        catch (TestError) { return false; }
    }

    static TestAdvert? Find(LocalFolder adverts, ProjectScope project, CancellationToken cancellation)
    {
        TestAdvert? found = null;
        int count = 0;
        foreach (var path in Directory.EnumerateFiles(adverts.Root, "*.json"))
        {
            cancellation.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            if (!int.TryParse(Path.GetFileNameWithoutExtension(name), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var pid) || pid <= 0 || FileName(pid) != name)
                continue;
            // A killed editor cannot remove its advert. Only a confirmed exit is safe to ignore.
            if (ConfirmedGone(pid)) continue;
            Require(++count <= 256, Reason.EditorBusy);
            TestAdvert? entry;
            try
            {
                entry = Read<TestAdvert>(adverts, name);
                if (entry == null)
                    continue;
                Require(!string.IsNullOrEmpty(entry.ProjectDir), Reason.EditorBusy);
                using var admitted = project.Admit(entry.ProjectDir);
                if (admitted == null)
                    continue;
                Require(entry.Pid == pid && Guid.TryParseExact(entry.EditorId, "N", out _), Reason.EditorBusy);
                if (!Alive(pid, entry.Born))
                    continue;
            }
            catch (TestError) when (!Alive(pid, null))
            {
                // A corrupt advert is ambiguous until the OS confirms its process is gone.
                continue;
            }
            Require(found == null, Reason.AmbiguousEditor);
            found = entry;
        }
        if (found != null)
            Require(found.Version == 1 && found.PluginVersion == Mcp.PlaytestRun.KitVersion &&
                found.EngineVersion?.StartsWith("6000.", StringComparison.Ordinal) == true, Reason.IncompatiblePlugin);
        return found;
    }

    public static async Task<TestLease> Acquire(string root, ProjectScope project, Guid runId, string url,
        byte[] secret, CancellationToken ct)
    {
        var folder = Path.Combine(root, Namespace);
        LocalFolder? adverts = null, invites = null;
        try
        {
            while (!Directory.Exists(Rendezvous.EditorsFolder(folder)))
                await Task.Delay(250, ct);
            using var owned = new LocalFolder(folder);
            adverts = new LocalFolder(owned.Child("editors"));
            invites = new LocalFolder(owned.Child("invites", create: true));
            using var identity = WindowsIdentity.GetCurrent();
            var directory = new DirectoryInfo(invites.Root);
            Require(identity.User!.Equals(directory.GetAccessControl().GetOwner(typeof(SecurityIdentifier))), Reason.EditorBusy,
                "The current user must own the invitation folder. Run Unity and the CLI as the same standard Windows user.");
            directory.SetAccessControl(Rendezvous.OwnerOnlyDirectorySecurity());
            TestAdvert? editor;
            while ((editor = Find(adverts, project, ct)) == null)
                await Task.Delay(250, ct);
            // A clean release removes the invitation before Unity finishes its one-second settings check.
            long settleBy = Environment.TickCount64 + 2500;
            while (editor.State is "busy" or "recovering" && Environment.TickCount64 < settleBy &&
                Read<TestInvitation>(invites, FileName(editor.Pid)) == null)
            {
                await Task.Delay(100, ct);
                var next = Find(adverts, project, ct);
                if (next == null || (next with { State = editor.State }) != editor)
                    throw new TestError(Reason.EditorBusy);
                editor = next;
            }
            Require(editor.State is "ready" or "refreshRequired", Reason.EditorBusy, editor.State == "restartRequired"
                ? "The dedicated editor could not verify its state. Inspect the saved project and restart the editor."
                : "The dedicated editor is busy or recovering.");
            var result = new TestLease(editor, adverts, invites, runId, url, secret);
            result.Locked(() => result.Publish(project, ct));
            adverts = invites = null;
            return result;
        }
        finally
        {
            adverts?.Dispose();
            invites?.Dispose();
        }
    }

    void Publish(ProjectScope scope, CancellationToken ct)
    {
        Require(Find(_adverts, scope, ct) == Editor, Reason.EditorBusy);
        var current = Read<TestInvitation>(_invites, _name);
        if (current != null)
        {
            Require(current.Version == 1 && current.EditorPid == Editor.Pid &&
                Guid.TryParseExact(current.EditorId, "N", out _) && current.RunId != Guid.Empty &&
                current.Pid > 0 && current.Born > 0 && !string.IsNullOrEmpty(current.Secret) &&
                !string.IsNullOrEmpty(current.Url), Reason.EditorBusy);
            if (Alive(current.EditorPid, current.EditorBorn))
                Require(current.EditorId == Editor.EditorId && !Alive(current.Pid, current.Born), Reason.EditorBusy);
            Retry(() => File.Delete(Path.Combine(_invites.Root, _name)));
        }
        foreach (var path in Directory.EnumerateFiles(_invites.Root, _name + ".*.tmp"))
        {
            var parts = Path.GetFileName(path).Split('.');
            if (parts.Length == 4 && Guid.TryParseExact(parts[2], "N", out _) &&
                !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                Retry(() => File.Delete(path));
        }
        var name = _name + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var temporary = Path.Combine(_invites.Root, name);
        using (var stream = _invites.Create(name))
        {
            JsonSerializer.Serialize(stream, _invitation, TestJson.Format);
            stream.Flush(flushToDisk: true);
        }
        Retry(() => File.Move(temporary, Path.Combine(_invites.Root, _name)));
    }

    void Locked(Action action)
    {
        FileStream? pin = null;
        Retry(() => pin = _invites.OpenExclusive(_name + ".lock", create: true));
        using (pin)
            action();
    }

    static void Retry(Action action)
    {
        long end = Environment.TickCount64 + 5000;
        while (true)
        {
            try { action(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException ||
                e.InnerException is System.ComponentModel.Win32Exception)
            {
                int code = e.InnerException is System.ComponentModel.Win32Exception native
                    ? native.NativeErrorCode : e.HResult & 0xffff;
                if (Environment.TickCount64 >= end || code is not (5 or 32 or 33))
                    throw new TestError(Reason.EditorBusy, "Cannot acquire or release the editor invitation.", e);
                Thread.Sleep(40);
            }
        }
    }

    public void Verify()
    {
        try
        {
            Require(!_disposed && Alive(Editor.Pid, Editor.Born) &&
                Read<TestInvitation>(_invites, _name) == _invitation, Reason.ConnectionError);
        }
        catch (TestError e) when (e.Reason == Reason.EditorBusy)
        {
            throw new TestError(Reason.ConnectionError, "Could not verify editor ownership.", e);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Locked(() =>
            {
                Require(Read<TestInvitation>(_invites, _name) == _invitation, Reason.CleanupError);
                Retry(() => File.Delete(Path.Combine(_invites.Root, _name)));
            });
        }
        catch (TestError e) when (e.Reason == Reason.EditorBusy)
        {
            throw new TestError(Reason.CleanupError, "Could not release the editor invitation.", e);
        }
        finally
        {
            _invites.Dispose();
            _adverts.Dispose();
        }
    }
}
