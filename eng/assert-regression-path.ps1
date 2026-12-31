#Requires -Version 7.3
param(
    [string] $Path,
    [string] $Suffix
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$Path = [IO.Path]::TrimEndingDirectorySeparator($Path)
if ($Path -notmatch '^[a-zA-Z]:\\' -or [IO.DriveInfo]::new($Path.Substring(0, 3)).DriveType -ne 'Fixed' -or
    [IO.Path]::Combine($Path, $Suffix).Length -ge 260) {
    throw 'Use short, local paths on fixed drives.'
}

# Check the existing parent before a job creates files or opens the editor. The CLI pins it again on use.
if (!('CluewrenJobFiles' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class CluewrenJobFiles {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoByHandle {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoByHandle info);

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct RenameInfo {
        public uint Flags;
        public IntPtr RootDirectory;
        public uint FileNameLength;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=260)] public string FileName;
    }
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref RenameInfo info, uint size);

    public static bool Matches(string path) {
        using var directory = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        return !directory.IsInvalid && path.Equals(Resolved(directory), StringComparison.OrdinalIgnoreCase);
    }
    static string Resolved(SafeFileHandle handle) {
        var name = new StringBuilder(512);
        uint length = GetFinalPathNameByHandle(handle, name, 512, 0);
        return length > 4 && length < 512 ? name.ToString(4, (int)length - 4) : null;
    }

    public static FileStream OpenReport(string path) {
        const uint read = 0x80000000, delete = 0x10000, openReparsePoint = 0x00200000;
        const int sharingViolation = 32;
        long until = Environment.TickCount64 + 2000;
        SafeFileHandle handle;
        while (true) {
            handle = CreateFile(path, read | delete, (uint)FileShare.Read, IntPtr.Zero, 3, openReparsePoint, IntPtr.Zero);
            if (!handle.IsInvalid) break;
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error != sharingViolation || Environment.TickCount64 >= until) throw new Win32Exception(error);
            System.Threading.Thread.Sleep(25);
        }
        try {
            if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                !path.Equals(Resolved(handle), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Use the original JUnit report without links or aliases.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    public static void PublishReport(FileStream file, string destination) {
        const int fileRenameInfo = 3;
        if (destination.Length >= 260) throw new PathTooLongException();
        if (!Path.IsPathFullyQualified(destination) || !string.Equals(Path.GetDirectoryName(Resolved(file.SafeFileHandle)),
                Path.GetDirectoryName(destination), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Publish in the original report folder.");
        var info = new RenameInfo { FileNameLength = (uint)destination.Length * 2, FileName = destination };
        if (!SetFileInformationByHandle(file.SafeFileHandle, fileRenameInfo, ref info, (uint)Marshal.SizeOf<RenameInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
"@
}

$dir = [IO.DirectoryInfo]::new($Path)
if (!$dir.FullName.TrimEnd('\').Equals($Path.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Use the full folder name without aliases.'
}
$checkedParent = $false
for (; $dir.Parent; $dir = $dir.Parent) {
    if ($dir.Name.EndsWith('.') -or $dir.Name.EndsWith(' ') -or
        $dir.Name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
        $dir.Name.Split('.')[0].TrimEnd() -match '^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(COM|LPT)[0-9¹²³])$') {
        throw 'Choose a valid local folder name without a trailing dot or space.'
    }
    if (!$dir.Exists) { continue }
    if (($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (!$checkedParent -and ![CluewrenJobFiles]::Matches($dir.FullName))) {
        throw 'Choose a path without links, junctions or aliases.'
    }
    $checkedParent = $true
}
if (!$checkedParent -and ![CluewrenJobFiles]::Matches($dir.FullName)) {
    throw 'Choose a path on a local drive without aliases.'
}
