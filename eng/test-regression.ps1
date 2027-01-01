#Requires -Version 7.3
# Keep the script non-advanced so pwsh -File honors exit from finally on Ctrl+C.
param(
    [string] $Project,
    [string] $Results,
    [string] $Unity = $env:CLUEWREN_UNITY,
    [string] $Cli = 'cluewren.exe',
    [string[]] $Case,
    $Repeat = 1,
    $SuiteTimeoutSeconds,
    [string] $ExpectPlan,
    [string] $RetryFrom
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-CluewrenDesktop {
    if (!$IsWindows -or [Environment]::OSVersion.Version.Build -lt 22000 -or
        [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
        throw 'Use a dedicated Windows 11 x64 runner.'
    }
    if (![Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
        throw 'The Unity editor needs an interactive desktop.'
    }
    if (!('CluewrenInputDesktop' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class CluewrenInputDesktop {
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desk);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr desk, int index, StringBuilder value, uint size, out uint needed);
    delegate bool Visit(IntPtr window, IntPtr context);
    [DllImport("user32.dll")] static extern bool EnumWindows(Visit next, IntPtr context);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint owner);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
    public static string StartupDialog(int pid) {
        // The blocking dialog can be owned by the splash screen or hidden from MainWindowTitle.
        string match = "";
        EnumWindows((window, _) => {
            uint owner;
            GetWindowThreadProcessId(window, out owner);
            if (owner != pid) return true;
            var title = new StringBuilder(512);
            if (GetWindowText(window, title, title.Capacity) > 0) {
                var value = title.ToString();
                if (value.Contains("Recovering Scene Backups", StringComparison.OrdinalIgnoreCase) ||
                    value.Contains("Editor Software Terms", StringComparison.OrdinalIgnoreCase)) match = value;
            }
            return match.Length == 0;
        }, IntPtr.Zero);
        return match;
    }
    public static bool Available() {
        var desk = OpenInputDesktop(0, false, 1);
        if (desk == IntPtr.Zero) return false;
        try {
            var name = new StringBuilder(256);
            uint needed;
            return GetUserObjectInformation(desk, 2, name, 512, out needed) &&
                string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
        } finally { CloseDesktop(desk); }
    }
}
"@
    }
    if (![CluewrenInputDesktop]::Available()) { throw 'Unlock the dedicated Windows desktop first.' }
}

function Wait-CluewrenExit([Diagnostics.Process] $Process, [int] $Seconds) {
    $limit = [Environment]::TickCount64 + 1000L * $Seconds
    while (!$Process.WaitForExit(250)) {
        if ([Environment]::TickCount64 -ge $limit) { return $false }
    }
    return $true
}

function Start-CluewrenProcess([ref] $Owner, [string] $File, [string[]] $Arguments, [bool] $Redirect) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.WorkingDirectory = $Project
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $info.RedirectStandardOutput = $Redirect
    $info.RedirectStandardError = $Redirect
    if ($Redirect) {
        $info.StandardOutputEncoding = [Text.Encoding]::UTF8
        $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    }
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    # Keep the handle in the outer cleanup scope even if the pipeline stops during Start.
    $Owner.Value = $process
    try {
        if (!$process.Start()) { throw "Cannot start $File." }
    }
    catch {
        $Owner.Value = $null
        $process.Dispose()
        throw
    }
}

function Test-CluewrenStartupError([string] $Path, [ref] $Offset) {
    try {
        $stream = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite,Delete')
        try {
            if ($Offset.Value -gt $stream.Length) { $Offset.Value = 0L }
            $stream.Position = [Math]::Max(0L, $Offset.Value - 256L)
            $reader = [IO.StreamReader]::new($stream)
            try {
                $text = $reader.ReadToEnd()
                $Offset.Value = $stream.Position
                return $text -match 'error CS[0-9]+:|Entering Safe Mode|Scripts have compiler errors|No valid Unity Editor license|\[Cluewren\] Regression editor:|\[Cluewren\] Supply a new|\[Cluewren\] Regression state is inconsistent'
            }
            finally { $reader.Dispose() }
        }
        finally { $stream.Dispose() }
    }
    catch [IO.IOException], [UnauthorizedAccessException] { return $false }
}

$status = 2
$verified = $null
$locked = $null
try {
    $session = $null
    $brain = $null
    $code = 2
    $out = $err = $null
    $confirmed = $false
    $shutdownUntil = 0L
    $publish = $false
    try {
        if ($args.Count -or [string]::IsNullOrWhiteSpace($Project) -or [string]::IsNullOrWhiteSpace($Results)) {
            throw 'Specify -Project and -Results, and check the script arguments.'
        }
        if ([string]$Repeat -notmatch '\A[0-9]{1,5}\z' -or [int]$Repeat -lt 1 -or [int]$Repeat -gt 100) {
            throw 'Specify -Repeat from 1 to 100.'
        }
        $Repeat = [int]$Repeat
        $hasCases = $PSBoundParameters.ContainsKey('Case')
        $retrying = $PSBoundParameters.ContainsKey('RetryFrom')
        $source = $null
        if ($retrying) {
            $source = [guid]::Empty
            if ($hasCases -or $RetryFrom.Length -ne 36 -or
                ![guid]::TryParseExact($RetryFrom, 'D', [ref]$source) -or $source -eq [guid]::Empty) {
                throw 'Specify -RetryFrom with one run ID and omit -Case.'
            }
        }
        if ($hasCases -and (!$Case -or $Case.Count -gt 100)) {
            throw 'Specify one to 100 case IDs.'
        }
        if ($PSBoundParameters.ContainsKey('SuiteTimeoutSeconds')) {
            if ([string]$SuiteTimeoutSeconds -notmatch '\A[0-9]{1,5}\z' -or
                [int]$SuiteTimeoutSeconds -lt 600 -or [int]$SuiteTimeoutSeconds -gt 86400) {
                throw 'Specify -SuiteTimeoutSeconds from 600 to 86400.'
            }
            $SuiteTimeoutSeconds = [int]$SuiteTimeoutSeconds
        }
        $pinned = $PSBoundParameters.ContainsKey('ExpectPlan')
        if ($pinned -and $ExpectPlan -cnotmatch '\A[0-9a-f]{64}\z') {
            throw 'Specify -ExpectPlan using the lowercase planSha256 from test --plan.'
        }
        Assert-CluewrenDesktop
        $Project = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $Project).Path)
        if (!(Test-Path -LiteralPath (Join-Path $Project 'CluewrenTests/suite.json') -PathType Leaf)) {
            throw 'The dedicated game needs CluewrenTests/suite.json.'
        }
        if ([string]::IsNullOrWhiteSpace($Unity)) { throw 'Specify -Unity or set CLUEWREN_UNITY.' }
        if (Test-Path -LiteralPath $Unity -PathType Container) { $Unity = Join-Path $Unity 'Editor/Unity.exe' }
        $editor = (Resolve-Path -LiteralPath $Unity).Path
        $version = (Get-Item -LiteralPath $editor).VersionInfo
        if ($version.FileMajorPart -ne 6000) { throw 'Use a supported Unity 6 editor.' }
        $projectVersion = Join-Path $Project 'ProjectSettings/ProjectVersion.txt'
        if (!(Test-Path -LiteralPath $projectVersion -PathType Leaf) -or
            !(Test-Path -LiteralPath (Join-Path $Project 'Packages/manifest.json') -PathType Leaf) -or
            !(Test-Path -LiteralPath (Join-Path $Project 'Assets') -PathType Container)) {
            throw 'Use a prepared Unity project with Assets, ProjectSettings/ProjectVersion.txt and Packages/manifest.json. For the sample, run eng/new-regression-example.ps1 first.'
        }
        $installed, $revision = $version.ProductVersion.Split('_', 2)
        $recorded = [IO.File]::ReadAllLines($projectVersion)
        $versions = @($recorded -cmatch '^\s*m_EditorVersion\s*:')
        $builds = @($recorded -cmatch '^\s*m_EditorVersionWithRevision\s*:')
        if (!$installed -or $versions.Count -ne 1 -or
            ($versions[0] -creplace '^\s*m_EditorVersion\s*:\s*', '').Trim() -cne $installed -or
            $builds.Count -gt 1 -or ($builds.Count -and (!$revision -or
                ($builds[0] -creplace '^\s*m_EditorVersionWithRevision\s*:\s*', '').Trim() -cne "$installed ($revision)"))) {
            throw "Use the editor recorded in $projectVersion. Prepare upgrades separately."
        }
        $executable = (Get-Command $Cli -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        $Results = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Results)
        if ($Results.StartsWith($Project.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or
            (Test-Path -LiteralPath $Results)) { throw 'Use a new job directory outside the game.' }
        $tempName = 'x' * 32 + '.tmp'
        $checkPath = Join-Path $PSScriptRoot 'assert-regression-path.ps1'
        & $checkPath $Project ('.cluewren\runs\' + 'x' * 36 + '\' + $tempName)
        & $checkPath $Results ('ready\stop-' + 'x' * 36)
        $lock = Join-Path $Project 'Temp/UnityLockfile'
        if (Test-Path -LiteralPath $lock -PathType Leaf) {
            try { [IO.File]::Open($lock, 'Open', 'Read', 'None').Dispose() }
            catch [IO.IOException] { throw 'Close the editor using this project or choose another copy.' }
        }
        $backups = Join-Path $Project 'Temp/__Backupscenes'
        if ((Test-Path -LiteralPath $backups -PathType Container) -and
            (Get-ChildItem -LiteralPath $backups -File -Filter '*.backup' -Force | Select-Object -First 1)) {
            throw 'Unity has scene backups from an interrupted editor. Use a fresh project copy.'
        }
        $launch = [guid]::NewGuid().ToString('D')
        $log = Join-Path $Results 'editor.log'
        $xml = Join-Path $Results 'junit.unverified'

        $testArgs = @('test', '--project', $Project, '--repeat', "$Repeat")
        if ($retrying) { $testArgs += @('--retry-from', $RetryFrom) }
        foreach ($id in $Case) { $testArgs += @('--case', $id) }
        if ($PSBoundParameters.ContainsKey('SuiteTimeoutSeconds')) {
            $testArgs += @('--suite-timeout-seconds', "$SuiteTimeoutSeconds")
        }
        Start-CluewrenProcess ([ref]$brain) $executable ($testArgs + '--plan') $true
        $preview = $brain.StandardOutput.ReadToEndAsync()
        $errors = $brain.StandardError.ReadToEndAsync()
        if (!(Wait-CluewrenExit $brain 60) -or
            ![Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($preview, $errors), 10000)) {
            throw 'Timed out checking the test plan.'
        }
        if ($brain.ExitCode -ne 0) {
            $reason = if ($errors.Result -cmatch '\A(invalid_suite|kit_mismatch|invalid_arguments|invalid_path|invalid_result|unsupported_platform|output_error)\b') {
                $Matches[1]
            } else { 'plan_error' }
            throw "$reason. Run test --plan with the same options and use a matching CLI and script."
        }
        $brain.Dispose()
        $brain = $null
        try { $plan = $preview.Result | ConvertFrom-Json -AsHashtable -NoEnumerate }
        catch { throw 'The CLI returned an unreadable test plan.' }
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        if ($plan -isnot [Collections.IDictionary] -or $plan.schemaVersion -isnot [long] -or $plan.schemaVersion -ne 1 -or
            $plan.caseIds -isnot [array] -or !$plan.caseIds.Count -or
            $plan.repeat -isnot [long] -or $plan.repeat -ne $Repeat -or
            $plan.attemptCount -isnot [long] -or $plan.attemptCount -ne $plan.caseIds.Count * $Repeat -or $plan.attemptCount -gt 100 -or
            $plan.suiteTimeoutSeconds -isnot [long] -or $plan.suiteTimeoutSeconds -lt 600 -or $plan.suiteTimeoutSeconds -gt 86400 -or
            $plan.planSha256 -isnot [string] -or $plan.planSha256 -cnotmatch '\A[0-9a-f]{64}\z' -or
            ($hasCases -and $plan.caseIds.Count -ne $Case.Count) -or
            ($PSBoundParameters.ContainsKey('SuiteTimeoutSeconds') -and $plan.suiteTimeoutSeconds -ne $SuiteTimeoutSeconds)) {
            throw 'The CLI returned an unexpected test plan.'
        }
        for ($i = 0; $i -lt $plan.caseIds.Count; $i++) {
            $id = $plan.caseIds[$i]
            if ($id -isnot [string] -or $id.Length -gt 48 -or $id -cnotmatch '\A[a-z0-9]+(-[a-z0-9]+)*\z' -or
                !$seen.Add($id) -or ($hasCases -and ![string]::Equals($id, $Case[$i], [StringComparison]::Ordinal))) {
                throw 'The CLI returned an unexpected case ID.'
            }
        }
        if ($pinned -and ![string]::Equals($ExpectPlan, $plan.planSha256, [StringComparison]::Ordinal)) {
            throw 'The test plan changed. Check the inputs and options with test --plan.'
        }
        $selected = $plan.caseIds
        $watchdog = $plan.suiteTimeoutSeconds
        $testArgs += @('--expect-plan', $plan.planSha256, '--junit', $xml)

        [void](New-Item -ItemType Directory -Path $Results)
        $readyDir = (New-Item -ItemType Directory -Path (Join-Path $Results 'ready')).FullName
        $signal = Join-Path $readyDir 'ready.json'
        $stop = Join-Path $readyDir "stop-$launch"

        $editorArgs = @('-projectPath', $Project, '-CluewrenConnect', '-CluewrenRegression',
            '-CluewrenLaunchId', $launch, '-CluewrenReadyDir', $readyDir, '-logFile', $log)
        Start-CluewrenProcess ([ref]$session) $editor $editorArgs $false
        $offset = 0L
        $until = [Environment]::TickCount64 + 900000
        while (!(Test-Path -LiteralPath $signal)) {
            if ($session.HasExited) { throw "Unity exited with $($session.ExitCode). See $log." }
            $dialog = [CluewrenInputDesktop]::StartupDialog($session.Id)
            if ($dialog -match 'Recovering Scene Backups') {
                throw 'Unity is waiting for scene recovery. Use a fresh project copy.'
            }
            if ($dialog -match 'Editor Software Terms') {
                throw 'Review the Unity Editor Software Terms interactively before using this editor in CI.'
            }
            if ([Environment]::TickCount64 -ge $until) { throw "The editor did not become ready in 15 minutes. See $log." }
            if (Test-CluewrenStartupError $log ([ref]$offset)) {
                throw "Unity cannot load the game. See $log."
            }
            Start-Sleep -Milliseconds 500
        }
        $ready = Get-Content -LiteralPath $signal -Raw | ConvertFrom-Json -AsHashtable -NoEnumerate
        $born = [DateTimeOffset]::new($session.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds()
        if ($session.HasExited -or $ready -isnot [Collections.IDictionary] -or
            $ready.ready -isnot [bool] -or !$ready.ready -or $ready.launchId -isnot [string] -or $ready.launchId -cne $launch -or
            $ready.pid -isnot [long] -or $ready.pid -ne $session.Id -or $ready.born -isnot [long] -or
            $ready.born -ne $born) { throw 'The editor did not confirm this launch.' }
        $confirmed = $true

        Start-CluewrenProcess ([ref]$brain) $executable $testArgs $true
        $out = $brain.StandardOutput.ReadToEndAsync()
        $err = $brain.StandardError.ReadToEndAsync()
        $timedOut = !(Wait-CluewrenExit $brain ($watchdog + 180))
        if ($timedOut) {
            $brain.Kill($true)
            if (!$brain.WaitForExit(10000)) { throw 'Cannot confirm CLI shutdown.' }
        }
        $drained = [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($out, $err), 10000)
        $stdout = if ($out.IsCompletedSuccessfully) { $out.Result } else { '' }
        $stderr = if ($err.IsCompletedSuccessfully) { $err.Result } else { '' }
        [IO.File]::WriteAllText((Join-Path $Results 'cli.log'), $stdout + $stderr)
        if ($timedOut) { throw 'The test exceeded its recovery allowance.' }
        if (!$drained) { throw 'Timed out reading the CLI output.' }
        $run = [regex]::Matches($stdout, '(?m)^CLUEWREN_RUN_ID=([0-9a-f-]{36})\r?$')
        if ($run.Count -ne 1) { throw 'No unique run ID. Check the suite and output directory.' }
        $id = [guid]::ParseExact($run[0].Groups[1].Value, 'D').ToString('D')
        [Console]::Out.WriteLine("CLUEWREN_RUN_ID=$id")
        $report = Join-Path $Project ".cluewren/runs/$id/results.json"
        $expected = @{
            ExpectedProject = $Project; ExpectedCases = $selected; Repeat = $Repeat
            ExpectedPlan = $plan.planSha256; ExpectedRetryFrom = $source
        }
        $code = $brain.ExitCode

        # Keep the normal wait interruptible. The cleanup block also runs when Ctrl+C stops the pipeline.
        if ($session.HasExited) { throw 'Unity stopped before this job requested shutdown.' }
        [IO.File]::WriteAllText($stop, '')
        $shutdownUntil = [Environment]::TickCount64 + 60000
        if (!(Wait-CluewrenExit $session 60) -or $session.ExitCode -ne 0) {
            throw 'Unity did not shut down cleanly.'
        }
        $locked = [CluewrenJobFiles]::OpenReport($xml)
        & (Join-Path $PSScriptRoot 'assert-regression-reports.ps1') -Report $report -LockedXml $locked -RunId $id -ExitCode $code @expected
        $publish = $true
    }
    finally {
        if ($null -ne $brain) {
            try {
                if ($null -ne $brain.Id -and !$brain.HasExited) {
                    $brain.Kill($true)
                    if (!$brain.WaitForExit(10000)) { throw 'CLI did not exit.' }
                }
                if ($null -ne $out -and $null -ne $err -and !$publish) {
                    $path = [IO.Path]::Combine($Results, 'cli.log')
                    if (![IO.File]::Exists($path) -and
                        [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($out, $err), 5000)) {
                        [IO.File]::WriteAllText($path, $out.Result + $err.Result)
                    }
                }
            }
            catch { [Console]::Error.WriteLine('Cannot confirm CLI shutdown or save its output.'); $publish = $false }
            finally { $brain.Dispose() }
        }
        if ($null -ne $session) {
            try {
                if ($confirmed -and !$session.HasExited) {
                    if (!$shutdownUntil) {
                        [IO.File]::WriteAllText($stop, '')
                        $shutdownUntil = [Environment]::TickCount64 + 60000
                    }
                    $remaining = [int][Math]::Max(0L, $shutdownUntil - [Environment]::TickCount64)
                    [void]$session.WaitForExit($remaining)
                }
            }
            catch { [Console]::Error.WriteLine($_.Exception.Message); $publish = $false }
            finally {
                try {
                    if ($null -ne $session.Id -and !$session.HasExited) {
                        $session.Kill($true)
                        if (!$session.WaitForExit(10000)) { throw 'Editor did not exit.' }
                    }
                }
                catch { [Console]::Error.WriteLine('Cannot confirm editor shutdown.'); $publish = $false }
                finally { $session.Dispose() }
            }
        }
    }
    if ($publish) { $verified = [IO.Path]::Combine($Results, 'junit.xml') }
}
catch { [Console]::Error.WriteLine($_.Exception.Message) }
finally {
    # pwsh -File can skip ordinary statements on Ctrl+C. Commit the verified report and its exit code together.
    if ($null -ne $verified) {
        try {
            [CluewrenJobFiles]::PublishReport($locked, $verified)
            $status = $code
        }
        catch { [Console]::Error.WriteLine($_.Exception.Message) }
    }
    if ($null -ne $locked) { $locked.Dispose() }
    exit $status
}
