# Regression checks in Unity

Use `cluewren test` when a change must preserve a specific outcome in a scene. Each attempt starts in Edit Mode, opens the named scene, checks its starting state, then drives the game through its input handlers. A blocked prerequisite and a broken expectation give different results. No agent, decision model, account for a decision service or playtest memory is required.

This is a preview for Windows 11 x64 and Unity 6. Use the CLI and the Unity package of the same release. Use a trusted, disposable copy of the game on a dedicated standard Windows account. Run Unity and the CLI as the same user without elevation. The harness runs inside an AppContainer. Unity and the game's editor code run with your permissions. Keep cloud sync, persistence, purchases, analytics and third-party writes disabled from startup.

This page describes the source in this revision of the repository. If you use the 0.3.4 download, read [the 0.3.4 version of this page](https://github.com/crane-valley/cluewren/blob/v0.3.4/docs/REGRESSION.md), which covers the options that release accepts.

## Try the chest and exit

From the Cluewren repository root, use PowerShell 7.3 or later, the .NET 10 SDK and an installed, licensed editor. The example uses the built-in Input System when available in Unity 6.7 or later. Earlier editors need access to `com.unity.inputsystem` 1.20.1 in the Unity registry or local cache. Choose a new game folder in an existing local directory. The example creates two scenes with no project of yours open.

```powershell
$unity = 'C:\Program Files\Unity\Hub\Editor\6000.3.27f2\Editor\Unity.exe'
$game = 'D:\Games\ChestCheck'
dotnet build Cluewren.slnx -c Release
$cli = (Resolve-Path 'src/Cluewren/bin/Release/net10.0/cluewren.exe').Path
./eng/new-regression-example.ps1 -Project $game -Unity $unity
& $cli test --project $game --list
./eng/test-regression.ps1 -Project $game -Unity $unity -Cli $cli -Case chest-exit -Results 'D:\Jobs\chest-fixed'
```

The example starts with a closed chest and a locked door. One button opens the chest and then operates the door. The check waits for the reward to resolve, whether or not it unlocks the door. It then observes whether the player arrives beyond the door. Run the example creator with `-WithBug` in a second new folder to leave the door locked after the reward. The last check reports `failed`. If the chest is inaccessible, the result is `inconclusive`.

The other case, `local-copy`, opens a different scene and changes only a copy of the shared settings. Omit `-Case` and pass `-Repeat 2` to run both cases twice in declaration order. The first scene must see its original settings again.

## Run your project

1. Put the same Unity package build in a dedicated copy of your project. Add one Editor-only profile and your test inputs as described below. Use a separate product identity and save locations. Enable **Run In Background**, scene reload and domain reload. Save the open scenes, prefabs and assets. Close any editor using this copy.
2. Open the project with both flags. Wait for `[Cluewren] Ready for regression tests.` The dedicated editor does not accept normal playtests. Keep it in Edit Mode while idle. If you start Play Mode yourself, restart the dedicated editor before testing. Use a separate normal editor for exploration.
3. Point the CLI at the exact project folder. The default is the current directory. Use absolute local paths on fixed drives, with room for generated names under the 260-character Windows path limit. Avoid aliases, links, network drives and shared output folders.

```powershell
& $unity -projectPath $game -CluewrenConnect -CluewrenRegression
& $cli test --project $game --list
& $cli test --project $game --case chest-exit --repeat 5
& $cli test --project $game --case local-copy --case chest-exit --repeat 2
& $cli test --project $game --junit 'D:\Jobs\run-42\results.xml'
```

`--list` checks the manifest and all source files without compiling or contacting Unity. It accepts only `--project`.

Give each selected ID its own `--case`. Each pass follows the order you specify. The example above runs `local-copy`, then `chest-exit`, then both again in that order. Omit both `--case` and `--retry-from` to run the whole suite in declaration order. An unknown or repeated ID stops the command before any case runs. Use `--repeat` to repeat the selection.

All attempts use the same editor, with a fresh child process per attempt. The CLI takes one snapshot of the inputs at the start. To change a check, edit it and start a new invocation. Restart the editor after changing project settings or dependencies.

### Check the run plan

Use `--plan` to check the selection and time budget with Unity closed. It prints one JSON object and creates no run folder. The same selection, repeat and timeout rules apply to planning and execution.

```powershell
$selection = @('test', '--project', $game, '--case', 'chest-exit', '--repeat', '2')
$json = & $cli @selection --plan
if ($LASTEXITCODE -ne 0) { throw 'Cannot plan this run.' }
$plan = ($json -join "`n") | ConvertFrom-Json
$plan | Select-Object caseIds, attemptCount, suiteTimeoutSeconds
```

For the chest example, two attempts have a total budget of 1,130 seconds. This is a time limit. A successful run often finishes sooner.

Once the dedicated editor is ready, use the same selection with the digest from the plan.

```powershell
& $cli @selection --expect-plan $plan.planSha256
```

The digest covers the exact manifest bytes, every declared harness and optional library, the ordered case selection, repeat count and effective timeout. Even an edit to an unselected case changes the digest. Game assets, the editor and project settings are outside this check. If the plan changes, the CLI returns 2 without contacting the editor. Review the inputs and request a new plan. Use `--junit` only for execution.

`--repeat` accepts 1 to 100. The total is at most 100 attempts. The observation timeout is per case, from 1 to 300 seconds. Allow additional time for import, compilation, loading and recovery. The automatic budget in seconds is the larger of 600 and 360 plus the sum of 340 and the observation timeout for each attempt. An explicit `--suite-timeout-seconds` must cover that budget and be between 600 and 86400. For ten 45-second attempts allow at least 4210 seconds.

### Retry failed or inconclusive cases

Use the `CLUEWREN_RUN_ID` from a completed run in the same project. Cluewren selects each case that failed or was inconclusive at least once, even if it passed on another attempt. The cases follow the order of the original selection. The new run makes one attempt per case by default and calculates its own time budget. Set `--repeat` to run the selection more than once.

```powershell
$runId = Read-Host 'Run ID'
$retry = @('test', '--project', $game, '--retry-from', $runId)
$json = & $cli @retry --plan
if ($LASTEXITCODE -ne 0) { throw 'Cannot select cases from this run.' }
$plan = ($json -join "`n") | ConvertFrom-Json
$plan | Select-Object caseIds, attemptCount, suiteTimeoutSeconds
```

Review the case IDs. With the dedicated editor ready, run the selection with its own plan digest.

```powershell
& $cli @retry --expect-plan $plan.planSha256
```

Use a trusted local `results.json` of at most 16 MiB in the original run folder. A retry requires a complete report with a plan digest, unchanged test inputs and no interruption or execution error. If every attempt passed, the command returns 2 and launches no cases. To choose cases yourself, use `--case` in place of `--retry-from`.

Open the new `results.json` and read `retryFrom` to find the run you retried. If you retry a second time, the field points to the run you selected for that retry. A run without `--retry-from` records `null`. Keep the reports you need for comparison. Each retry covers only the selected cases. Run the whole suite to check the remaining cases.

## Write a check

Keep these inputs at the game root, outside the folders Unity compiles. Commit them with the scene, the game input hooks and the Editor-only profile. Keep generated files under `.cluewren` out of version control.

```text
CluewrenTests/
  suite.json
  chest-exit/
    harness.cs.txt
    lib.cs.txt          (optional, local to this case)
```

Use UTF-8 without a byte order mark, at most 1 MiB per file and 16 MiB total. Preserve the exact bytes on checkout with `CluewrenTests/** text eol=lf` in `.gitattributes`. Use lower-case letters, digits and single internal hyphens for distinct IDs, up to 48 characters. Avoid Windows device names. Unknown properties, duplicate keys and unreadable inputs stop the suite, including in cases outside your selection.

```json
{
  "schemaVersion": 1,
  "kitVersion": "0.3.4",
  "profile": "stateless",
  "cases": [
    {
      "id": "chest-exit",
      "timeoutSeconds": 45,
      "initial": "chest-closed-exit-locked",
      "preconditions": ["chest-opened", "reward-resolved", "exit-interacted"],
      "expectation": "exit-reached"
    }
  ]
}
```

Match `kitVersion` to your CLI build. A case has one initial check, up to 31 ordered prerequisites and one expectation. Use separate cases for branches. A period of silence cannot establish that something never happens.

The [example harness](../examples/UnityRegression/CluewrenTests/chest-exit/harness.cs.txt) shows how the checks and input choices work together. The smaller [local-copy check](../examples/UnityRegression/CluewrenTests/local-copy/harness.cs.txt) needs no input. The example already includes this case. To add it to your own suite, adapt the following entry for your `cases` array and put its harness in `CluewrenTests/local-copy/harness.cs.txt`.

```json
{
  "id": "local-copy",
  "timeoutSeconds": 15,
  "initial": "original-delay",
  "preconditions": [],
  "expectation": "longer-delay"
}
```

```csharp
public sealed class Example : RegressionHarness
{
    public override string StartMap { get; set; } = "Assets/Other.unity";
    public override TestDefinition Describe() => new(
        [TestRead.Int("delay")],
        [TestItem.Initial("original-delay", 0), TestItem.Expect("longer-delay", null, 0)]);

    public override CheckState Check(string item, TestSample sample) =>
        sample.Int("delay") is not int delay ? CheckState.Unknown :
        delay == (item == "original-delay" ? 3 : 5) ? CheckState.Met : CheckState.Mismatch;
}
```

- Declare one concrete harness with a public parameterless constructor. Use the exact saved scene path. Return the same item IDs, roles and order as the manifest. Read indices start at zero. A checked value is a Boolean or a signed 32-bit integer. Missing data cannot prove a result.
- Return `Met` for an observed condition, `Mismatch` for its observed opposite and `Unknown` when the observation is unavailable. If an outcome can still arrive, wait for a fresh sample as shown below. The initial check runs with gameplay held. Each next check needs a fresh sample. An expectation needs positive evidence such as arrival, a final refusal or a completed transition that left the player outside.
- Supply at most one input for the current unresolved item. Zero options means wait for another sample. Name a game action as `Jump` or, with its map, `Player/Jump`. The profile receives the name as written. For a dialogue or interaction, associate the key with its first dependent item. Use it once. Related adjacent checks can reference the same outcome. Wait for the command to resolve without sending another input. If the outcome needs a second command, make the first command acknowledge its own completion before issuing the next. Movement without an interaction key needs no outcome.
- If movement needs help, opt in with `UseNavigation: true` on `TestDefinition`. Override `RegressionProfile.Navigation()` to supply a stable context ID and optionally the character's world position and yaw in degrees. Use `Options(string item, TestSample sample, TestNavigation? navigation)` to steer. A missing hint is `null`. Hints are available only after release and while no command is waiting for a response. Never use a hint for a verdict. Only registered reads and outcomes belong in the evidence.
- Keep cleanup independent of gameplay. `Teardown` must tolerate partial initialization, including a failed `Describe`. After input release, the child has five seconds to finish the current call, run cleanup and exit. If cleanup fails, the suite stops. The child has no general-purpose game connection. It cannot load extra libraries or scripts. Keep diagnostics inside its working directory.

For example, use the command's own response to distinguish waiting from a refusal.

```csharp
case "exit-reached":
    if (sample.Bool("travel-done") is not bool complete ||
        sample.Bool("arrived") is not bool arrived) return CheckState.Unknown;
    if (sample.Outcome("exit") == "locked") return CheckState.Mismatch;
    if (!complete) return CheckState.Pending;
    return arrived ? CheckState.Met : CheckState.Mismatch;
```

## Keep a finding from a playtest

Finish the playtest and save the observation you want to reproduce. A request to explore the game leaves its files unchanged. When you choose to keep a regression check, use a separate development copy. Define the smallest sequence of ordinary inputs and observable states that reproduces the finding. Keep model choices, machine-local paths and playtest memory out of the check.

For example, a player sees the chest open and hears the reward sound, yet the door refuses to open. The [chest and exit case](../examples/UnityRegression/CluewrenTests/chest-exit/harness.cs.txt) first establishes that the chest is closed and the door locked. It waits for the reward to resolve without assuming the reward unlocks the door. An explicit refusal from the door then fails `exit-reached`. If the player cannot reach the chest, the prerequisite blocks the verdict.

1. Add the check, its observations and the input hooks to the broken build. Run just that case. Confirm every prerequisite is met and the expectation fails for the observed reason. Keep the run ID and report.
2. Change the game logic and rerun the same case. Use the same CLI, Kit, editor and plugin versions. Keep the definition, harness, library, profile and getters identical. The expectation must pass on every attempt.
3. Compare the two complete reports. Inspect the game diff as well. Source hashes cover the registered compilation inputs. Check asset and settings changes separately. Repeat in a fresh copy to rule out a dependency on local state.

```powershell
./eng/compare-regression-check.ps1 -Case chest-exit -Before $brokenReport -After $fixedReport
```

Set `$brokenReport` and `$fixedReport` to the absolute paths of the two `results.json` files. The comparison prints the expectation, attempt counts and changed compilation inputs. It rejects changes to test inputs, hook code or getter code. If you cannot reproduce the failure or rerun the fix, keep the draft outside the active manifest and label it unverified.

If you run other cases alongside the failing case, use the same cases in the same order with the same repeat count on both builds. Add `-WithPassingCases` to check that every other case passes on every attempt in both reports.

```powershell
./eng/compare-regression-check.ps1 -Case chest-exit -WithPassingCases -Before $brokenReport -After $fixedReport
```

For example, if you run `local-copy` and `chest-exit` twice on each build, the comparison reports two failures and two passes for `chest-exit`. An inconclusive or failed `local-copy` prevents the comparison.

## Connect a game to the checks

Use the [example profile](../examples/UnityRegression/Assets/Editor) as a starting point. Keep it in an Editor-only assembly referencing `Cluewren.Editor`. Keep your normal input path in the game. Build the following contract into your project.

1. Expose one concrete `RegressionProfile`. Return `Stateless` only while the game actually blocks writes. Give each trial a unique, empty save directory outside the normal data directory. Declare every game preference key. Cluewren compares the project's Editor PlayerPrefs, default save location and trial location. It excludes the Editor's own session identifiers, counters and known local analytics metadata. Keep game data out of those locations. Use a unique product name and an account where nothing else writes these locations.
2. Register each allowed scene using its canonical `Assets/...unity` path and asset GUID. Register side-effect-free Boolean and integer getters with stable IDs. Cluewren checks original materials, ScriptableObjects and prefab components in project and package dependencies of the scenes. Engine built-ins have no project file to check. List dynamically loaded assets and assets referenced only through project settings in `AdditionalAssets`. Include preloaded ScriptableObjects and render pipeline assets used by your levels. Cluewren checks their dependencies too. Use copies during play. Disk hashes cannot reveal all in-memory changes to native objects such as texture pixels or mesh buffers. Keep originals and engine resources immutable, including in `OnDisable` and `OnDestroy`. Unity can discard a last-minute change before the next check. Keep the entire scenario in one scene. Additional scene loads and unloads invalidate it.
3. Hold simulation, timers, movement and player input until the game is ready and the initial checks finish. Report readiness through `ReadyAndHeld`. Implement `ReleaseGate` to start progression. Accept inputs through `Press` and confirm release through `Release`. Make release safe to repeat after a rejected press. The input kind is `key`, `input`, `move` or `pointer`. Movement uses thousandths, pointer positions use pixels from the bottom left and a hold lasts 1 to 30000 ms.
4. Map each interaction key to a unique pair of target and command IDs and a finite set of outcomes. Carry the supplied correlation ID with the actual input event. Once the game resolves the target, call `BeforeCommand` and reject the operation if it returns false. Do this ahead of any side effect. Carry the same ID through delayed work and report its final result once through `ReportOutcome`. Never infer a response from the most recently pressed button. A scene without target checks accepts observation only.
5. Implement `Freeze` to release all held input, stop gameplay and detach callbacks. It must be safe to call during recovery. A changed baseline, an editor disconnect or unsafe recovery stops the remaining cases.

The project needs to enforce these rules. Cluewren cannot detect every side effect in arbitrary game code. It compares the registered assets, scene dependencies, loaded assemblies and compile inputs. Include any additional mutable data your game depends on and isolate external systems.

## Read the result

| Exit | Meaning | Next step |
| ---: | --- | --- |
| 0 | Every attempt passed | Check that you have the current, complete report. |
| 1 | An expectation failed after all prerequisites were met | Inspect the failed item and its observation. |
| 2 | Invalid inputs, isolation, editor, runtime, recovery or output error | Resolve the reported error and run again. |
| 3 | Initial state, a prerequisite, missing evidence or a timeout prevented a verdict | Check setup, observation and timing. |
| 130 | Interrupted with clean recovery and no errors | Review completed attempts and repeat the interrupted work. |

An error takes priority over interruption. Interruption takes priority over a failure, and a failure takes priority over an inconclusive attempt. A later pass never erases a failure.

The CLI prints `CLUEWREN_RUN_ID=<uuid>`. Open `.cluewren/runs/<uuid>/results.json` for the plan digest (`planSha256`), input hashes, baseline, ordered checks, observations, reasons and skipped attempts. A trial has its own sibling directory. Compiler, check and teardown diagnostics live under `work/compiler.log` there. `inconsistentCases` lists cases where at least two attempts give different game verdicts (pass, failure or inconclusive). The order follows the first game verdict for each case. Interruptions and execution errors are counted separately. The retry command, the Windows worker and the comparison script check this list against the attempts. If they disagree, use the original report or run the suite again. Keep JSON and logs private. A report with `complete` set to false is an intermediate snapshot. A complete report can still contain a failure or error.

For `--junit`, create a dedicated local directory outside the game and specify a fresh XML filename. Existing files are never replaced. Expectation failures appear as `failure`, inconclusive, interrupted or errored attempts as `error`, and unstarted attempts as `skipped`. A separate `__suite__` entry reports setup or invocation errors, interruption or a run with no started attempts. The XML contains validated identifiers, reason codes, verdicts and timings. Read `results.json` for individual checks and game responses. Treat a missing file, a mismatched run or a failed final write as an error.

## Use a dedicated Windows worker

Use a reviewed revision on a protected branch and an isolated, licensed machine. Never expose the editor worker to external pull requests. Run the editor under an unlocked interactive desktop. Complete any licensing or first-run dialogs separately. Give the job enough time for the initial import, the suite budget and shutdown. Keep the job directory and its `ready` folder intact until the editor has exited. Use the CLI and Unity package from the same build. Match the editor version in `ProjectSettings/ProjectVersion.txt` and perform upgrades separately. Point the example creator's `-Plugin` at the extracted `com.cranevalley.cluewren` directory to exercise a packaged build.

Use the script from the same revision as the CLI. Run the following command from the repository root with the paths from the example above. Supply a new results directory for each job. Set the job command to run `pwsh -File` directly so the worker receives the script's exit code.

```powershell
$job = Join-Path 'D:\Jobs' ([guid]::NewGuid().ToString('N'))
pwsh -NoProfile -File ./eng/test-regression.ps1 -Project "$game" -Results "$job" -Unity "$unity" -Cli "$cli" -Repeat 2
```

If your extracted Windows ZIP has a `worker` folder, keep it alongside `cluewren.exe`. You can run a prepared game without a source checkout. Supply the absolute path to the executable from the same folder, even if another copy is on `PATH`.

PowerShell can block scripts from a downloaded ZIP. Verify the download against the release checksums and review the scripts. If your organization permits it, use the file's Properties dialog to unblock the verified ZIP and extract it into a new folder. Follow your organization's [PowerShell execution policy](https://learn.microsoft.com/powershell/module/microsoft.powershell.core/about/about_execution_policies).

```powershell
$install = 'D:\Tools\Cluewren'
$job = Join-Path 'D:\Jobs' ([guid]::NewGuid().ToString('N'))
pwsh -NoProfile -File "$install\worker\test-regression.ps1" -Project "$game" -Results "$job" -Unity "$unity" -Cli "$install\cluewren.exe" -Repeat 2
```

To select several cases in PowerShell, invoke the script directly and pass an array. Use a new job path for each invocation.

```powershell
$job = Join-Path 'D:\Jobs' ([guid]::NewGuid().ToString('N'))
& "$install\worker\test-regression.ps1" -Project $game -Results $job -Unity $unity -Cli "$install\cluewren.exe" -Case @('local-copy', 'chest-exit') -Repeat 2
```

Use `worker\compare-regression-check.ps1` from the same ZIP for the comparison. With the 0.3.4 download, use the scripts from the 0.3.4 tag.

Use a prepared project with `Assets`, `ProjectSettings/ProjectVersion.txt` and `Packages/manifest.json`. The script checks the editor version, project paths and case selection before starting Unity in windowed mode.

Cancelling the script can force the CLI to stop. If interrupted before clean shutdown and validation, the script returns 2 and keeps any partial output private. Once it commits a verified report it returns the CLI result. For a graceful interruption with exit code 130, run the CLI directly and press Ctrl+C once. Treat a PowerShell startup or parameter binding error as a job failure. An exit code of 1 identifies a failed expectation only with a matching verified report.

The script waits up to 15 minutes for the matching editor to signal readiness, including the initial import. For a larger game, finish the import separately in a clean disposable copy and close Unity first.

The script checks the project, selected cases, run ID and exit code. Every attempt needs a distinct trial ID. Each pass must list the same cases and checks in the same order. The worker and the comparison script both reject duplicate JSON fields. After the editor closes, the worker compares each JSON outcome and duration with JUnit. Publication requires a matching `junitSha256` in `results.json`.

The worker requests a plan before opening Unity. To use a plan you reviewed in another job, pass its `planSha256` to `-ExpectPlan`. Use the same cases in the same order, repeat count and time budget. This example uses `$plan` from [Check the run plan](#check-the-run-plan).

```powershell
$job = Join-Path 'D:\Jobs' ([guid]::NewGuid().ToString('N'))
& "$install\worker\test-regression.ps1" -Project $game -Results $job -Unity $unity -Cli "$install\cluewren.exe" -Case chest-exit -Repeat 2 -ExpectPlan $plan.planSha256
```

For a [retry](#retry-failed-or-inconclusive-cases), use the original run ID with `-RetryFrom` and omit `-Case`. Keep the trusted report in the same game copy. Use the digest of the retry plan and a new job directory. This example uses `$runId` and `$plan` from the retry example and runs each selected case once.

```powershell
$job = Join-Path 'D:\Jobs' ([guid]::NewGuid().ToString('N'))
pwsh -NoProfile -File "$install\worker\test-regression.ps1" -Project "$game" -Results "$job" -Unity "$unity" -Cli "$install\cluewren.exe" -RetryFrom "$runId" -ExpectPlan $plan.planSha256
```

If the plan differs, the worker returns 2 without opening Unity or creating the results directory. With or without `-ExpectPlan`, the CLI checks the worker's plan again after editor startup. The worker checks the digest and the requested retry source in `results.json` before publishing JUnit. If the inputs change during import, check `cli.log` and repeat with a stable copy.

Use a new job path each time. Publish only `junit.xml`. The script gives it that name after report validation and a clean shutdown. Discard any `junit.unverified` file. Keep the editor log and CLI log on the worker. The job console prints the run ID. Check `cli.log` in the results directory for detailed diagnostics. If the editor or runner is killed, discard this run and inspect the local partial result. Configure the CI worker to reap any leftover processes if it forcibly stops PowerShell. Repeat from a fresh copy. The script leaves any scene backups in place for manual recovery.

## Troubleshooting

- `editor_not_found` or `incompatible_plugin`. Check the exact project path, both startup flags, package build and readiness message. An editor without regression support cannot advertise a dedicated session. If the CLI cannot find the editor, verify that both programs came from the same build.
- `editor_busy`. After an invitation disappears, the next command allows up to 2.5 seconds for the same editor to finish its checks. Wait for any active run to finish or recover. If the dedicated editor cannot recover, close it and restart it. Never delete a live lock or invitation.
- `editor_busy` with an invitation folder ownership error. Restarting does not change the folder's owner. Close all dedicated editors and test commands for the affected Windows user. Ask an administrator to verify that they have exited and privately quarantine `Cluewren\regression-v1\invites` under **that user's** `%LOCALAPPDATA%`. Run the editor and CLI as the same standard user. The CLI recreates the folder.
- `editor_busy` with a corrupt invitation. If the folder owner is correct, ask an administrator to verify that the affected editor and CLI have exited. Privately quarantine only that editor's `<pid>.json` record in the user's `%LOCALAPPDATA%\Cluewren\regression-v1\invites` folder. It contains private connection material.
- `refresh_failed`. Fix script or import errors and rerun the check. An editor that passed startup but now has a compile error can accept a new refresh under `refreshRequired`. It must compile successfully and pass the baseline checks before any case starts. A new editor cannot signal readiness with compilation errors.
- `profile_unavailable` or `baseline_changed`. Save dirty scenes, Prefab Mode changes and assets. Check the reload settings and the dedicated profile. Restart after changes. Check for scripts or packages writing settings during play.
- `isolation_error`. Check AppContainer support, local paths and grants inherited from shared folders. Move the project and output to dedicated private locations. The test command always requires isolation.
- `persistence_error`. Check which system is writing save data or PlayerPrefs, including package startup logic. Use a separate product identity and empty trial directories. Discard contaminated copies.
- `definition_mismatch`, `invalid_scene` or `invalid_read_id`. The message names the item, read or scene and says what was expected. Give the harness the same item IDs, order and roles as `suite.json`. Use only the scene, reads and interaction keys the scene is registered with.
- `forbidden_operation`. The message, or the `compiler.log` that the command names, gives the form that the input must have.
- `kit_exception`, `no_policy`, `describe_exception` or `teardown_error`. Open the `compiler.log` that the command names. It has the type and message of the error. Messages from your own code appear only there, not in the console, the JSON report or the JUnit file.
- `target_mismatch`. Compare the actual resolved target and command with the registered interaction. Pass the correlation ID along the same path as the input, including asynchronous callbacks.
- `scenario_timeout`. Check for a missing outcome, a held game or a condition that needs another command to resolve. Split the scenario or increase the observation budget if the delay is intentional.
