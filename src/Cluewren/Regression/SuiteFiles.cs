using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Cluewren.Bridge;

namespace Cluewren.Regression;

// Keep each directory open without delete sharing. A checked ancestor cannot be replaced
// with a junction between validation and the last read or rename.
public sealed class LocalFolder : IDisposable
{
    readonly List<SafeFileHandle> _held = [];
    readonly HashSet<string> _identities = [];
    readonly HashSet<string> _children = [];
    public string Root { get; }
    internal bool HasAncestor(string path) => ProjectScope.KeyOf(path) is { } key && _identities.Contains(key);

    public LocalFolder(string root, string? outside = null)
    {
        try
        {
            Root = Full(root, true);
            var current = Path.GetPathRoot(Root)!;
            Check(new DriveInfo(current).DriveType == DriveType.Fixed);
            Pin(current, outside);
            foreach (var part in Root[current.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                Pin(current, outside);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static string Full(string path, bool directory = false)
    {
        TestError.Require(OperatingSystem.IsWindows(), Reason.UnsupportedPlatform);
        Check(ProjectScope.IsLocalPath(path));
        var raw = path.Replace('/', '\\');
        if (directory)
            raw = Path.TrimEndingDirectorySeparator(raw);
        Check(raw.Length is >= 3 and < 260);
        if (raw.Length > 3)
            foreach (var part in raw[3..].Split('\\'))
                CheckPart(part);
        var full = Path.GetFullPath(raw);
        Check(string.Equals(full, raw, StringComparison.OrdinalIgnoreCase));
        return full;
    }

    public static void CheckPart(string part)
    {
        Check(part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' ') &&
            !part.Any(c => c < ' ' || "<>:\"/\\|?*".Contains(c)));
        var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        Check(stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3])));
    }

    public static void Check(bool ok)
    {
        if (!ok)
            throw new TestError(Reason.InvalidPath, "Use short, local paths without links or aliases.");
    }

    void Pin(string path, string? outside, bool exact = false)
    {
        var handle = Open(path, directory: true, optional: false, exact)!;
        _held.Add(handle);
        var key = ProjectScope.KeyOf(path);
        Check(key != null && _identities.Add(key) && (outside == null || key != outside));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public LocalFolder NewDirectory(Guid id)
    {
        var path = Full(Path.Combine(Root, id.ToString("D")));
        Check(id != Guid.Empty);
        CreatePrivate(path, exclusive: true);
        return new LocalFolder(path);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void CreatePrivate(string path, bool exclusive)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = Rendezvous.OwnerOnlyDirectorySecurity();
        security.SetOwner(identity.User!);
        var descriptor = GCHandle.Alloc(security.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor.AddrOfPinnedObject(),
            };
            if (!CreateDirectory(path, ref attributes))
                Check(!exclusive && Marshal.GetLastPInvokeError() == 183);
        }
        finally { descriptor.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes
    {
        public int Size;
        public nint Descriptor;
        public int Inherit;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateDirectory(string path, ref SecurityAttributes security);

    public string Child(string part, bool create = false)
    {
        CheckPart(part);
        var path = Full(Path.Combine(Root, part));
        if (_children.Contains(path))
            return path;
        if (create && !Directory.Exists(path))
        {
            if (!OperatingSystem.IsWindows()) throw new TestError(Reason.UnsupportedPlatform);
            CreatePrivate(path, exclusive: false);
        }
        Pin(path, null, exact: true);
        _children.Add(path);
        return path;
    }

    public byte[]? Read(string part, int limit, bool optional = false)
    {
        CheckPart(part);
        var path = Full(Path.Combine(Root, part));
        using var handle = Open(path, directory: false, optional, exact: true);
        if (handle == null)
            return null;
        using var stream = new FileStream(handle, FileAccess.Read);
        TestError.Require(stream.Length <= limit, Reason.InvalidSuite,
            $"{Path.GetFileName(Root)}/{part} has {stream.Length} bytes. At most {limit} are allowed.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        Check(stream.ReadByte() == -1);
        return bytes;
    }

    static SafeFileHandle? Open(string path, bool directory, bool optional, bool exact)
    {
        var handle = CreateFile(path, directory ? 0x81u : 0x80000000u,
            directory ? FileShare.ReadWrite : FileShare.Read, 0, FileMode.Open,
            OpenReparsePoint | BackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (optional && error == 2)
                return null;
            throw new TestError(Reason.InvalidPath, $"Cannot open {Path.GetFileName(path)} (Windows error {error}).",
                new System.ComponentModel.Win32Exception(error));
        }
        try
        {
            Verify(path, handle, directory, exact);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    static void Verify(string path, SafeFileHandle handle, bool directory, bool exact)
    {
        Check(GetFileInformationByHandle(handle, out var info) &&
            !info.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            info.Attributes.HasFlag(FileAttributes.Directory) == directory && (directory || info.Links == 1));
        var buffer = new char[512];
        var length = GetFinalPathNameByHandle(handle, buffer, buffer.Length, 0);
        Check(length > 4 && length < buffer.Length);
        var final = new string(buffer, 4, length - 4);
        Check(path.Equals(final, StringComparison.OrdinalIgnoreCase) &&
            (!exact || Path.GetFileName(path) == Path.GetFileName(final)));
    }

    internal FileStream? OpenExclusive(string name, bool create = false)
    {
        CheckPart(name);
        var path = Full(Path.Combine(Root, name));
        var handle = CreateFile(path, 0xc0000000u, FileShare.None, 0,
            create ? FileMode.OpenOrCreate : FileMode.Open, OpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (create)
                throw new IOException("Cannot acquire the editor lock.", new System.ComponentModel.Win32Exception(error));
            return null;
        }
        try
        {
            Verify(path, handle, directory: false, exact: true);
            return new FileStream(handle, FileAccess.ReadWrite);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public FileStream Create(string name, bool privateReport = false)
    {
        CheckPart(name);
        var path = Full(Path.Combine(Root, name));
        var stream = privateReport && OperatingSystem.IsWindows()
            ? new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096,
                FileOptions.None, Rendezvous.OwnerOnlyFileSecurity())
            : new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            Verify(path, stream.SafeFileHandle, directory: false, exact: true);
            if (privateReport && OperatingSystem.IsWindows())
            {
                var security = stream.GetAccessControl();
                Check(security.AreAccessRulesProtected &&
                    security.GetSecurityDescriptorSddlForm(AccessControlSections.Access) ==
                    Rendezvous.OwnerOnlyFileSecurity().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var handle in _held)
            handle.Dispose();
        _held.Clear();
    }

    const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoByHandle
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoByHandle info);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode)]
    static extern int GetFinalPathNameByHandle(SafeFileHandle handle, [Out] char[] buffer, int size, int flags);
}

public sealed class SuiteFiles
{
    const int MaxFile = 1 << 20, MaxTotal = 16 << 20;
    readonly Dictionary<string, byte[]?> _files = [];
    int _remaining = MaxTotal;

    public TestSuite Suite { get; }

    public IReadOnlyDictionary<string, string?> Hashes => field ??= _files.ToDictionary(p => p.Key,
        p => p.Value == null ? null : Convert.ToHexStringLower(SHA256.HashData(p.Value))).AsReadOnly();

    public SuiteFiles(LocalFolder project)
    {
        using var tests = new LocalFolder(project.Child("CluewrenTests"));
        Suite = TestSuite.Parse(Load(tests, "", "suite.json")!);
        foreach (var test in Suite.Cases)
        {
            using var folder = new LocalFolder(tests.Child(test.Id));
            Load(folder, test.Id + "/", "harness.cs.txt");
            Load(folder, test.Id + "/", "lib.cs.txt", optional: true);
        }
    }

    byte[]? Load(LocalFolder folder, string prefix, string name, bool optional = false)
    {
        var data = folder.Read(name, MaxFile, optional);
        if (data != null)
        {
            _remaining -= data.Length;
            TestError.Require(_remaining >= 0, Reason.InvalidSuite,
                $"The test files have more than {MaxTotal >> 20} MiB in total, counted up to {prefix}{name}.");
            try
            {
                TestError.Require(!data.AsSpan().StartsWith(Encoding.UTF8.Preamble) &&
                    TestJson.Utf8.GetCharCount(data) > 0, Reason.InvalidSuite,
                    $"Use nonempty UTF-8 without a BOM in {prefix}{name}.");
            }
            catch (DecoderFallbackException e)
            {
                throw new TestError(Reason.InvalidSuite, $"Invalid UTF-8 in {prefix}{name}.", e);
            }
        }
        _files.Add(prefix + name, data);
        return data;
    }

    public void CopyTo(string id, LocalFolder trial)
    {
        foreach (var name in new[] { "harness.cs", "lib.cs" })
        {
            if (_files[$"{id}/{name}.txt"] is not { } data)
                continue;
            using var output = trial.Create(name);
            output.Write(data);
        }
    }
}
