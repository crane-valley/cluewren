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

function Assert-ToolList([Collections.IDictionary] $result, [bool] $modern) {
    if ($modern) {
        $server = $result['_meta']?['io.modelcontextprotocol/serverInfo']?['name']
        if ($result['resultType'] -isnot [string] -or $result.resultType -cne 'complete' -or
            $server -isnot [string] -or $server -cne 'cluewren') {
            throw 'Expected a complete result from Cluewren for MCP 2026-07-28.'
        }
    } elseif ($result.Contains('resultType')) {
        throw 'Received a versioned result for an unversioned tools/list request.'
    }

    $schemas = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($tool in $result.tools) {
        if ($tool.name -isnot [string] -or -not $schemas.TryAdd($tool.name, $tool.inputSchema)) {
            throw 'Invalid or duplicate tool name in the packaged MCP server.'
        }
    }
    if (-not $schemas.ContainsKey('start_run') -or -not $schemas.ContainsKey('host_status')) {
        throw 'Missing start_run or host_status in the packaged MCP server.'
    }
    $handles = @{ wait = 'call_handle'; stop = 'call_handle'; report = 'run_handle'; frames = 'frame_run' }
    foreach ($name in $handles.Keys) {
        $field = $handles[$name]
        $schema = $schemas[$name]
        if ($null -eq $schema) { throw "Missing tool $name in the packaged MCP server." }
        $required = @($schema['required'] | Where-Object { $handles.Values -ccontains $_ })
        if ($modern) {
            $type = $schema['properties']?[$field]?['type']
            if ($schema['required'] -isnot [array] -or $required.Count -ne 1 -or $required[0] -cne $field -or
                $type -isnot [string] -or $type -cne 'string') {
                throw "$name must require a string $field for MCP 2026-07-28."
            }
        } elseif ($required.Count) {
            throw "$name must not require a handle for a legacy client."
        }
    }
}

$pending = [Collections.Generic.Dictionary[long, bool]]::new()
$requests = foreach ($id in 1..20) {
    $modern = $id % 2 -eq 0
    $pending.Add($id, $modern)
    $request = @{ jsonrpc = '2.0'; id = $id; method = 'tools/list' }
    if ($modern) {
        $request.params = @{ _meta = @{
            'io.modelcontextprotocol/protocolVersion' = '2026-07-28'
            'io.modelcontextprotocol/clientCapabilities' = @{}
        } }
    }
    ConvertTo-Json -InputObject $request -Depth 4 -Compress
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
            $reply.id -isnot [long] -or -not $pending.Remove($reply.id, [ref] $modern) -or $reply.Contains('error') -or
            $reply['result'] -isnot [Collections.IDictionary] -or $reply.result['tools'] -isnot [array]) {
            throw "Invalid tools/list reply $($i + 1) from the packaged MCP server."
        }
        Assert-ToolList $reply.result $modern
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
Write-Host "Checked all $($requests.Count) legacy and MCP 2026-07-28 tools/list replies from the Windows ZIP."
