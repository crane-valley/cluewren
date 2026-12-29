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
if (!('CluewrenJobPath' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class CluewrenJobPath {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    public static bool Matches(string path) {
        using var directory = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (directory.IsInvalid) return false;
        var name = new StringBuilder(512);
        uint length = GetFinalPathNameByHandle(directory, name, 512, 0);
        return length > 4 && length < 512 &&
            string.Equals(name.ToString(4, (int)length - 4), path, StringComparison.OrdinalIgnoreCase);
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
        (!$checkedParent -and ![CluewrenJobPath]::Matches($dir.FullName))) {
        throw 'Choose a path without links, junctions or aliases.'
    }
    $checkedParent = $true
}
if (!$checkedParent -and ![CluewrenJobPath]::Matches($dir.FullName)) {
    throw 'Choose a path on a local drive without aliases.'
}
