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

    const FileSystemRights Writes = FileSystemRights.Write | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    public static void Verify(WindowsContainer child, ChildSpec spec, string project, string? junit,
        CancellationToken cancellation)
    {
        var runs = Directory.GetParent(spec.RunFolder)!.FullName;
        var deny = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { project };
        void Include(string path, FileAttributes? attributes = null)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.Equals(path, spec.RunFolder, StringComparison.OrdinalIgnoreCase))
                return;
            FileAttributes attr;
            try { attr = attributes ?? File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            TestError.Require((attr & FileAttributes.ReparsePoint) == 0, Reason.IsolationError,
                "A protected test directory contains a link.");
            deny.Add(path);
            if ((attr & FileAttributes.Directory) == 0) return;
            try
            {
                foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
                    Include(item.FullName, item.Attributes);
            }
            catch (DirectoryNotFoundException) when (!Directory.Exists(path)) { }
        }

        foreach (var name in new[] { "CluewrenTests", "Assets", "Packages", "ProjectSettings", ".cluewren" })
        {
            var path = Path.Combine(project, name);
            if (Directory.Exists(path))
                Include(path);
        }
        // The output does not exist yet. A sibling file cannot grant access to this new name.
        if (junit != null)
            deny.Add(junit);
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
        if (!DuplicateToken(token, 2, out var impersonation))
            throw new Win32Exception();
        using (impersonation)
        {
            // The measured cost on large projects is per descriptor. Grants must be rechecked for each child.
            var checks = new ParallelOptions
            {
                MaxDegreeOfParallelism = deny.Count < 512 ? 1 : 4,
                CancellationToken = cancellation,
            };
            try
            {
                Parallel.ForEach(deny, checks, path =>
                    Refuse(impersonation, path, FileSystemRights.ReadData | Writes,
                        optional: path != runs && path != project && path != junit));
            }
            catch (AggregateException error)
            {
                throw new TestError(Reason.IsolationError, "Cannot verify access to the protected files.",
                    error.GetBaseException());
            }
            Refuse(impersonation, spec.RunFolder, Writes);
            foreach (var source in originals)
                Refuse(impersonation, source, Writes);
            Refuse(impersonation, Path.Combine(spec.RunFolder, WindowsContainer.ClaimFile), Writes);
            var runtime = Path.GetDirectoryName(spec.ChildDll)!;
            Refuse(impersonation, runtime, Writes);
            foreach (var file in Directory.EnumerateFileSystemEntries(runtime))
            {
                cancellation.ThrowIfCancellationRequested();
                // The materialized runtime is flat. Never traverse an unexpected tree or link with a broad grant.
                TestError.Require((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0,
                    Reason.IsolationError);
                Refuse(impersonation, file, Writes);
            }
        }
        WindowsIdentity.RunImpersonated(token, () =>
        {
            foreach (var source in originals)
            {
                using var read = File.OpenRead(source);
            }
            using var writable = Open(spec.WorkFolder, FileSystemRights.CreateFiles);
            TestError.Require(!writable.IsInvalid, Reason.IsolationError, "The test cannot write its work directory.");
        });
    }

    // Checking a descriptor avoids implicit extra rights requested by file opens. In particular,
    // a write-only grant is a problem even when opening the file for read attributes would fail.
    static void Refuse(SafeAccessTokenHandle token, string path, FileSystemRights forbidden, bool optional = false)
    {
        const uint ownerGroupDacl = 7, maximumAllowed = 0x02000000;
        // A long path rejected by the native API must not look like an optional file that disappeared.
        string name = path.Length >= 248 && Path.IsPathFullyQualified(path) && path[1] == ':' ? @"\\?\" + path : path;
        int result = GetNamedSecurityInfo(name, 1, ownerGroupDacl, 0, 0, 0, 0, out var descriptor);
        if (optional && result is 2 or 3 && !Path.Exists(path))
            return;
        if (result != 0)
            throw new Win32Exception(result);
        try
        {
            var mapping = new GenericMapping { Read = 0x120089, Write = 0x120116, Execute = 0x1200a0, All = 0x1f01ff };
            uint size = 256;
            if (!AccessCheck(descriptor, token, maximumAllowed, ref mapping, out _, ref size, out var access, out var allowed))
                throw new Win32Exception();
            if (allowed && (access & forbidden) != 0)
                throw new TestError(Reason.IsolationError, $"Unexpected access to {Path.GetFileName(path)}.");
        }
        finally { LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GenericMapping { public uint Read, Write, Execute, All; }

    [StructLayout(LayoutKind.Sequential, Size = 256)]
    struct Privileges { }

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateToken(SafeAccessTokenHandle source, int level, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", EntryPoint = "GetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
    static extern int GetNamedSecurityInfo(string path, int type, uint information,
        nint owner, nint group, nint dacl, nint sacl, out nint descriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AccessCheck(nint descriptor, SafeAccessTokenHandle token, uint desired, ref GenericMapping mapping,
        out Privileges privileges, ref uint length, out FileSystemRights granted, out bool allowed);

    [DllImport("kernel32.dll")]
    static extern nint LocalFree(nint data);

    static SafeFileHandle Open(string path, FileSystemRights right) =>
        CreateFile(path, (uint)right, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open,
            BackupSemantics | OpenReparsePoint, 0);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int info, int length, out int returned);
}
