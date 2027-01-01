#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $InstallDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$install = (Resolve-Path -LiteralPath $InstallDirectory).Path
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $install 'cluewren.exe'))
$start.ArgumentList.Add('mcp')
$start.WorkingDirectory = $install
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
$start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
$start.Environment['CLUEWREN_SANDBOX'] = 'auto'

$pending = [Collections.Generic.HashSet[long]]::new()
$requests = foreach ($id in 1..20) {
    [void] $pending.Add($id)
    '{"jsonrpc":"2.0","id":' + $id + ',"method":"tools/list"}'
}
$cli = [Diagnostics.Process]::Start($start)
$limit = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(30))
try {
    $errors = $cli.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    $write = $cli.StandardInput.WriteLineAsync($requests -join "`n")
    [void] $write.WaitAsync($limit.Token).GetAwaiter().GetResult()
    $cli.StandardInput.Close()

    $reader = $cli.StandardOutput
    for ($i = 0; $i -lt $requests.Count; $i++) {
        $line = $reader.ReadLineAsync().WaitAsync($limit.Token).GetAwaiter().GetResult()
        if ($null -eq $line) { throw "The packaged MCP server closed with $($pending.Count) replies missing." }
        # A slow client used to lose queued replies at EOF, even with exit code zero.
        if ($i -eq 0) { [void] $cli.WaitForExit(250) }
        try { $reply = ConvertFrom-Json -InputObject $line -AsHashtable -NoEnumerate }
        catch { throw "Incomplete or invalid JSON in reply $($i + 1) from the packaged MCP server." }
        if ($reply -isnot [Collections.IDictionary] -or $reply.jsonrpc -isnot [string] -or $reply.jsonrpc -cne '2.0' -or
            $reply.id -isnot [long] -or -not $pending.Remove($reply.id) -or $reply.Contains('error') -or
            $reply.result.tools -isnot [array] -or $reply.result.tools.name -cnotcontains 'start_run' -or
            $reply.result.tools.name -cnotcontains 'host_status') {
            throw "Invalid tools/list reply $($i + 1) from the packaged MCP server."
        }
    }
    if ($null -ne $reader.ReadLineAsync().WaitAsync($limit.Token).GetAwaiter().GetResult()) {
        throw 'Unexpected output after the last tools/list reply.'
    }
    [void] $cli.WaitForExitAsync($limit.Token).GetAwaiter().GetResult()
    [void] $errors.WaitAsync($limit.Token).GetAwaiter().GetResult()
    if ($cli.ExitCode -ne 0) { throw "The packaged MCP server exited with code $($cli.ExitCode)." }
}
finally {
    $limit.Dispose()
    try {
        if (-not $cli.HasExited) {
            $cli.Kill()
            if (-not $cli.WaitForExit(5000)) { throw 'The packaged MCP server did not stop.' }
        }
    }
    finally { $cli.Dispose() }
}
Write-Host "Checked all $($requests.Count) tools/list replies from the Windows ZIP."
