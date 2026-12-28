using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Cluewren.Sandbox;
using Microsoft.Win32.SafeHandles;

namespace Cluewren.Regression;

[SupportedOSPlatform("windows")]
static class TestAccess
{
    const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    const int TokenIsAppContainer = 29;

    static readonly FileSystemRights[] Writes =
    [
        FileSystemRights.WriteData, FileSystemRights.AppendData, FileSystemRights.WriteAttributes,
        FileSystemRights.WriteExtendedAttributes, FileSystemRights.Delete, FileSystemRights.ChangePermissions,
        FileSystemRights.TakeOwnership, FileSystemRights.DeleteSubdirectoriesAndFiles,
    ];

    public static void Verify(WindowsContainer child, ChildSpec spec, string project, string? junit,
        CancellationToken cancellation)
    {
        var runs = Directory.GetParent(spec.RunFolder)!.FullName;
        var deny = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { project };
        void Include(string path)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.Equals(path, spec.RunFolder, StringComparison.OrdinalIgnoreCase))
                return;
            FileAttributes attr;
            try { attr = File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            TestError.Require((attr & FileAttributes.ReparsePoint) == 0, Reason.IsolationError,
                "A protected test directory contains a link.");
            deny.Add(path);
            if ((attr & FileAttributes.Directory) == 0) return;
            try
            {
                foreach (string item in Directory.EnumerateFileSystemEntries(path))
                    Include(item);
            }
            catch (DirectoryNotFoundException) when (!Directory.Exists(path)) { }
        }

        foreach (var name in new[] { "CluewrenTests", "Assets", "Packages", "ProjectSettings", ".cluewren" })
        {
            var path = Path.Combine(project, name);
            if (Directory.Exists(path))
                Include(path);
        }
        if (junit != null)
            Include(junit);
        string discovery = Bridge.Rendezvous.DefaultFolder;
        if (Directory.Exists(discovery))
        {
            deny.Add(discovery);
            foreach (var name in new[] { TestLease.Namespace, "editors", "invites" })
            {
                var path = Path.Combine(discovery, name);
                if (Directory.Exists(path))
                    Include(path);
            }
        }

        using var token = child.Token();
        if (!GetTokenInformation(token, TokenIsAppContainer, out int contained, sizeof(int), out _) || contained != 1)
            throw new TestError(Reason.IsolationError, "The test requires an AppContainer.");
        var originals = Directory.EnumerateFiles(spec.RunFolder, "*.cs").ToArray();
        TestError.Require(originals.Length > 0 && deny.Contains(runs), Reason.IsolationError);
        WindowsIdentity.RunImpersonated(token, () =>
        {
            foreach (var path in deny)
            {
                cancellation.ThrowIfCancellationRequested();
                // A single failed MAXIMUM_ALLOWED probe proves there are no usable grants.
                // Some roots permit traversal only. Check those one right at a time.
                using var probe = Open(path, (FileSystemRights)0x02000000);
                if (probe.IsInvalid && Marshal.GetLastPInvokeError() == 5)
                    continue;
                Refuse(path, FileSystemRights.ReadData);
                RefuseWrites(path);
            }
            RefuseWrites(spec.RunFolder);
            foreach (var source in originals)
            {
                RefuseWrites(source);
                using var read = File.OpenRead(source);
            }
            using var writable = Open(spec.WorkFolder, FileSystemRights.CreateFiles);
            TestError.Require(!writable.IsInvalid, Reason.IsolationError, "The test cannot write its work directory.");
        });
    }

    static void RefuseWrites(string path)
    {
        foreach (var right in Writes)
            Refuse(path, right);
    }

    static void Refuse(string path, FileSystemRights right)
    {
        using var handle = Open(path, right);
        var error = Marshal.GetLastPInvokeError();
        if (!handle.IsInvalid || error != 5)
            throw new TestError(Reason.IsolationError, $"Cannot confirm denial of {right} on {Path.GetFileName(path)} ({error}).");
    }

    static SafeFileHandle Open(string path, FileSystemRights right) =>
        CreateFile(path, (uint)right, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open,
            BackupSemantics | OpenReparsePoint, 0);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int info, int length, out int returned);
}
