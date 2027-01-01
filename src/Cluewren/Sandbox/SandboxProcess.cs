using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Cluewren.Bridge;

namespace Cluewren.Sandbox;

public enum SandboxMode
{
    Auto,
    Contained,
    Process,
}

public interface ISandboxProcess : IDisposable
{
    Stream Input { get; }

    Stream Output { get; }

    Stream Error { get; }

    string Kind { get; }

    void Kill();
}

public sealed class SandboxException(string message) : Exception(message);

public sealed record ChildSpec(string Dotnet, string ChildDll, string RunFolder, long MemoryLimitBytes)
{
    // The one folder under the run's that harness code may write: what it traces, what it carries to the next child, its
    // temporary files. The rest of the run's folder is the brain's and the agent's.
    public string WorkFolder => Path.Combine(RunFolder, "work");

    public string ContainerName => ContainerNameOf(RunFolder);

    public static string ContainerNameOf(string runFolder)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runFolder));
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(folder.ToLowerInvariant()));
        return "cluewren-" + Convert.ToHexStringLower(hash)[..16];
    }

    public string CommandLine => $"\"{Dotnet}\" \"{ChildDll}\"";

    // An allow-list, where upstream filters by name: a key under a name nobody thought of still stays behind.
    public Dictionary<string, string> Environment()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // CreateProcess fails with error 203 for a container whose environment lacks USERPROFILE and LOCALAPPDATA: it
        // rewrites them to the container's own folders.
        foreach (var name in new[]
                 {
                     "SystemRoot", "SystemDrive", "windir", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "OS", "PATH", "LANG",
                     "USERPROFILE", "LOCALAPPDATA", "APPDATA",
                 })
            if (System.Environment.GetEnvironmentVariable(name) is { } value)
                environment[name] = value;
        var temporary = Path.Combine(WorkFolder, "tmp");
        Directory.CreateDirectory(temporary);
        environment["TEMP"] = temporary;
        environment["TMP"] = temporary;
        environment["DOTNET_NOLOGO"] = "1";
        environment["DOTNET_gcConcurrent"] = "0";
        return environment;
    }
}

public static class ChildRuntime
{
    public static string Dotnet()
    {
        var root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        return Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    }

    static readonly ChildImage Play = new("v2", false);
    static readonly ChildImage Test = new("tests-v1", true);

    public static string Materialize() => Play.Materialize();
    public static string MaterializeForTest() => Test.Materialize();
}

sealed class ChildImage(string cache, bool compiler)
{
    const string Ready = ".ready";

    readonly string[] Files = compiler
        ? ["Cluewren.TestChild.dll", "Cluewren.TestChild.runtimeconfig.json", "Cluewren.TestChild.deps.json",
            "Cluewren.Kit.dll", "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll"]
        : ["Cluewren.Child.dll", "Cluewren.Child.runtimeconfig.json", "Cluewren.Child.deps.json", "Cluewren.Kit.dll"];

    static readonly Regex Leftover = new(@"^[0-9a-f]{16}(\.(new|old)-[0-9a-f]{32})?$");

    readonly Lock Gate = new();
    FileStream? _lease;
    string? _leased;
    bool _pruned;

    string VersionOf(string source)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            foreach (var name in Files)
            {
                using var file = File.OpenRead(Path.Combine(source, name));
                int read;
                while ((read = file.Read(buffer)) != 0)
                    hash.AppendData(buffer, 0, read);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // The container grant covers only the child and the files it needs for this mode.
    public string Materialize()
    {
        var source = AppContext.BaseDirectory;
        var version = VersionOf(source);
        // Apart from Cluewren-child\<hash>, where a 0.1.0 brain copies in place and holds nothing: it is never read,
        // written or pruned from here.
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cluewren-child", cache);
        var folder = Path.Combine(root, version);
        lock (Gate)
        {
            if (_leased == folder && Complete(folder))
                return folder;
            _lease?.Dispose();
            (_lease, _leased) = (null, null);
            _lease = Lease(source, root, version);
            _leased = folder;
            if (!_pruned && OperatingSystem.IsWindows())
            {
                _pruned = true;
                Prune(root, version);
            }
        }
        return folder;
    }

    bool Complete(string folder) =>
        File.Exists(Path.Combine(folder, Ready)) && Files.All(name => File.Exists(Path.Combine(folder, name)));

    // Held until the brain exits. No delete sharing keeps the marker, and Windows refuses to rename a folder with a
    // handle open inside, so another brain's pruning leaves this version alone.
    FileStream Lease(string source, string root, string version)
    {
        var folder = Path.Combine(root, version);
        var deadline = Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency;
        string? lost = null;
        while (true)
        {
            if (TryLease(folder) is { } lease)
                return lease;
            if (!Directory.Exists(folder))
                lost = Build(source, root, version);
            else if (!AwaitComplete(folder))
                Bury(root, folder);
            if (Stopwatch.GetTimestamp() > deadline)
                throw new SandboxException($"the child's program folder {folder} couldn't be prepared" + (lost is null ? "" : $" ({lost})"));
        }
    }

    FileStream? TryLease(string folder)
    {
        FileStream lease;
        try
        {
            lease = new FileStream(Path.Combine(folder, Ready), FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException)
        {
            Thread.Sleep(50);
            return null;
        }
        if (Complete(folder))
            return lease;
        lease.Dispose();
        return null;
    }

    bool AwaitComplete(string folder)
    {
        var until = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
        while (Directory.Exists(folder) && !Complete(folder))
        {
            if (Stopwatch.GetTimestamp() > until)
                return false;
            Thread.Sleep(100);
        }
        return true;
    }

    void Bury(string root, string folder)
    {
        var tomb = Path.Combine(root, Path.GetFileName(folder) + ".old-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.Move(folder, tomb);
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (Complete(folder))
                return;
            throw new SandboxException($"the child's program folder {folder} is incomplete and something holds a file in it: "
                + "close what holds it, or delete the folder");
        }
        Delete(tomb);
    }

    // Null when this brain published the version; otherwise why not. Either way the Lease loop looks again, so losing a race
    // with another brain's publish or prune only costs a round.
    string? Build(string source, string root, string version)
    {
        var folder = Path.Combine(root, version);
        var staging = Path.Combine(root, version + ".new-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            try
            {
                foreach (var name in Files)
                    File.Copy(Path.Combine(source, name), Path.Combine(staging, name));
                if (OperatingSystem.IsWindows())
                    GrantAllAppContainers(staging);
                File.WriteAllText(Path.Combine(staging, Ready), "");
            }
            catch (IOException e) when (!Directory.Exists(staging))
            {
                return e.Message;
            }
            try
            {
                Directory.Move(staging, folder);
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
                return e.Message;
            }
        }
        finally
        {
            Delete(staging);
        }
    }

    static void Prune(string root, string version)
    {
        try
        {
            foreach (var entry in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(entry);
                if (name == version || !Leftover.IsMatch(name))
                    continue;
                // Nothing marks a staging folder or a tombstone as in use: one created ten minutes ago, far past any build or
                // delete, is abandoned.
                if (name.Length > 16 && DateTime.UtcNow - Directory.GetCreationTimeUtc(entry) < TimeSpan.FromMinutes(10))
                    continue;
                var tomb = name.Contains(".old-", StringComparison.Ordinal) ? entry
                    : Path.Combine(root, name[..16] + ".old-" + Guid.NewGuid().ToString("N"));
                try
                {
                    if (tomb != entry)
                        Directory.Move(entry, tomb);
                    Directory.Delete(tomb, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    static void Delete(string folder)
    {
        try
        {
            Directory.Delete(folder, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Every run has its own container SID. One grant to all containers beats an entry per run on files that hold no secret.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void GrantAllAppContainers(string folder)
    {
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-15-2-1"), FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }
}

// Off Windows only: there the plain child is created inside its job by WindowsContainer.
public sealed class PlainChild : ISandboxProcess
{
    const int ExitWaitMilliseconds = 30000;

    readonly Process _process;

    PlainChild(Process process, string kind)
    {
        _process = process;
        Kind = kind;
    }

    public Stream Input => _process.StandardInput.BaseStream;

    public Stream Output => _process.StandardOutput.BaseStream;

    public Stream Error => _process.StandardError.BaseStream;

    public string Kind { get; }

    public static PlainChild Start(ChildSpec spec, IReadOnlyList<string>? wrapper = null, string kind = "process")
    {
        var start = new ProcessStartInfo
        {
            FileName = wrapper is { Count: > 0 } ? wrapper[0] : spec.Dotnet,
            WorkingDirectory = spec.WorkFolder,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (wrapper is { Count: > 0 })
        {
            foreach (var argument in wrapper.Skip(1))
                start.ArgumentList.Add(argument);
            start.ArgumentList.Add(spec.Dotnet);
        }
        start.ArgumentList.Add(spec.ChildDll);
        start.Environment.Clear();
        foreach (var (name, value) in spec.Environment())
            start.Environment[name] = value;
        return new PlainChild(Process.Start(start) ?? throw new SandboxException("the child didn't start"), kind);
    }

    public void Kill()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    public void Dispose()
    {
        Kill();
        // Until the child is gone it still holds the compiled harness in the run folder. Bounded: the kill is already issued.
        try
        {
            _process.WaitForExit(ExitWaitMilliseconds);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        _process.Dispose();
    }
}

public static class SandboxStarter
{
    public const string Setting = "CLUEWREN_SANDBOX";

    public static SandboxMode? ModeFrom(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        null or "auto" => SandboxMode.Auto,
        "required" => SandboxMode.Contained,
        _ => null,
    };

    // keepContained: a container held this run's earlier children. What stops the next one from being made may be what
    // harness code left behind, so no child is started outside it.
    public static (ISandboxProcess Process, string? Note, string? Uncapped) Start(ChildSpec spec, SandboxMode mode,
        bool keepContained = false)
    {
        if (OperatingSystem.IsWindows())
            return StartOnWindows(spec, mode, keepContained);
        if (mode == SandboxMode.Process)
            return (PlainChild.Start(spec), null, null);
        const string none = "this platform has no container for harness code";
        if (mode == SandboxMode.Contained)
            throw new SandboxException(none);
        return (PlainChild.Start(spec), Downgraded(none), null);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static (ISandboxProcess Process, string? Note, string? Uncapped) StartOnWindows(ChildSpec spec, SandboxMode mode,
        bool keepContained)
    {
        string? note = null;
        if (mode != SandboxMode.Process)
        {
            try
            {
                var contained = WindowsContainer.Start(spec, contained: true, requireCpuCeiling: mode == SandboxMode.Contained);
                return (contained, null, Uncapped(contained.Uncapped));
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or SandboxException or UnauthorizedAccessException)
            {
                if (mode == SandboxMode.Contained || keepContained)
                    throw new SandboxException($"the container couldn't be created: {e.Message}");
                note = Downgraded(e.Message);
            }
        }
        var plain = WindowsContainer.Start(spec, contained: false, requireCpuCeiling: false);
        return (plain, note, Uncapped(plain.Uncapped));
    }

    public static string Downgraded(string why) =>
        $"The sandbox couldn't be used ({why}): harness code ran in a plain child with no keys in its environment. It can "
        + "read this user's files and reach the network.";

    static string? Uncapped(string? why) =>
        why is null ? null : $"The harness child's CPU ceiling couldn't be set ({why}): it could use every processor.";
}
