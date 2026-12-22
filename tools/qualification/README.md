# Cadence Studio qualification runner

`tools/qualification/` is the repository's runner for the full regression matrix. It is self-contained (Python
standard library only, Windows) and does not depend on any evidence directory or on this repository's history.

It answers one question: *did every registered suite run, in order, with exactly its approved result, without
touching production?* It stops at the first sign that the answer is no.

## Quick start

```powershell
# Supported entry point (PowerShell 7). Freezes HEAD with git archive, then runs the frozen copy.
pwsh -NoProfile -NonInteractive -File scripts/Test-Matrix.ps1

# A specific revision and an explicit work root (must not exist):
pwsh -NoProfile -NonInteractive -File scripts/Test-Matrix.ps1 -Revision feat/my-branch -WorkRoot G:\qual\run-01

# Optionally refuse unless production equals an earlier full inventory:
python -m tools.qualification inventory --out G:\qual\before.json
pwsh -NoProfile -File scripts/Test-Matrix.ps1 -ExpectInventory G:\qual\before.json
```

Requirements: Python 3.10+ on `PATH` (or `-Python <path>`), the .NET 8 SDK, Node.js and Git. Exit Cadence Studio
(including the tray icon) first: the run is refused while a production Cadence process exists.

`<WorkRoot>` receives `source\` (frozen export), `source-manifest.sha256` (+ `.identity.json` with the commit and tree),
`out\` (evidence) and `fixture\` (disposable test state). Nothing is ever deleted by the runner.

### Exit codes

| Code | Verdict | Meaning |
|---:|---|---|
| 0 | `QUALIFIED` | every registered suite ran in registry order and matched its reference; all production checks unchanged; source identical before and after; final full inventory identical; watcher healthy to the end |
| 1 | `NOT-QUALIFIED` | stopped on a blocking failure, or a final check failed. `out\summary.json` → `stopped` says why |
| 2 | `REFUSED` | invalid arguments or unmet preconditions; **no suite was started** |
| 3 | `OWNERSHIP-UNRESOLVED` | an owned process could not be confirmed exited. **The production watcher keeps running after the runner exits**; the runner also writes the informational marker `out\watcher.jsonl.hold` (if that write fails, `summary.json` → `watcher.holdMarker` says so and nothing else changes). Confirm the processes in `out\ownership.json` have gone, then create `out\watcher.jsonl.stop` |
| 4 | `INTERNAL-ERROR` | unexpected runner error; evidence kept; treat as not qualified. If finishing the run itself failed, `summary.json` → `finishError` has the traceback and the watcher is left running (stop it as for exit 3) |

## What a run does

1. **Refusals before anything runs:** registry valid; suites on disk exactly match the registry; source equals the
   manifest (no missing, changed or extra files outside `bin/`/`obj/`); no production Cadence process; full read-only
   production inventory (equal to `--expect-inventory` if given); output/fixture roots are new, absolute, on a local
   fixed drive, without reparse points in their ancestry, and disjoint from the source tree and production.
2. **Watcher:** a separate read-only process (`watcher.py`) samples production every second and heartbeats every 5 s.
   It stops **only** through its stop file. If its owning runner (PID + creation time) disappears, it records
   `owner-lost` and keeps monitoring: ending monitoring always takes an explicit act, never the absence of one.
3. **Matrix, fail-fast:**
   - solution builds;
   - the **gate** suite (`CadenceStudio.UpdaterIsolation.Tests`), then a production quick check;
   - every other suite in registry order, with quick checks after the suites listed in `productionChecksAfter`;
   - a final quick check.

   Before every command, and every 0.5 s while it runs, the watcher must be alive, fresh, contiguous and quiet. A
   production change or watcher failure during a command terminates that command's job at once. After every command,
   any of the following stops the run, and nothing further starts:
   - a non-zero exit;
   - a timeout;
   - a FAIL marker;
   - zero PASS markers, or a count different from the reference;
   - an unexpected isolation refusal;
   - a leftover owned process, or a new process outside the job whose image is under the source or fixture root or
     whose name starts with `cadence`;
   - source drift.
4. **Finish (monitoring lifetime):** terminate and wait for every owned process (each identified by PID + creation
   time) → after-stop quick check → source identity → full inventory comparison → **only then** stop the watcher. If
   ownership cannot be confirmed (exit 3), if finishing fails (exit 4), or if the runner is killed or crashes, the
   watcher keeps running after the runner has gone until an operator creates its stop file. If the runner process
   itself dies, Windows closes its job handles and kill-on-close terminates every owned process.

### Isolation environment for every command
`TEMP`/`TMP`/`TMPDIR` = fixture root, `LOCALAPPDATA` = `fixture\local`, `CADENCE_V2_TEST_PROFILE` =
`fixture\isolated-profile`. `CADENCE_UPDATE_ISOLATION_ROOT` and diagnostic variables are removed: suites bind their own
isolation roots. Build servers are disabled (`--disable-build-servers`, `MSBUILDDISABLENODEREUSE=1`,
`DOTNET_CLI_USE_MSBUILD_SERVER=0`, `UseSharedCompilation=false`) so that no compiler node outlives its command.

### Process ownership
Each command is created **inside** its own kill-on-close Windows Job Object (`PROC_THREAD_ATTRIBUTE_JOB_LIST`), so
every descendant is owned from its first instruction, cannot break away, and is killed if the runner itself dies.
Commands are started with `CREATE_NO_WINDOW`: the run is headless and never hands a console to Windows Terminal.

Ownership evidence per Job (r5, R2):
- an I/O completion port is associated with the Job before its first process exists; a consumer thread opens every
  `JOB_OBJECT_MSG_NEW_PROCESS` PID. These messages are **supplemental**: Windows documents that delivery is not
  guaranteed and that the PID may already have been reused;
- every source (spawn, port, Job PID-list poll, explicit verification) records a process only after opening it and
  confirming `IsProcessInJob` on that handle. The handle is **retained** until the Job is released, so the recorded
  PID cannot be reused meanwhile and the recorded lifetime (creation and exit time) stays readable;
- Job accounting (`TotalProcesses`) shows how many members were never recorded. It is evidence only: a count match
  never proves an individual process is owned, and a deficit never clears an alarm;
- each command's record carries `processAccounting`: `totalProcesses`, `recordedIdentities` (by source),
  `ancestryAttributed`, `unresolved`, port and poll open failures / unverified / duplicate messages, `retainedHandles`,
  consumer state and, at the end, `final: true` with the command's exit;
- at every finish (success, failure, stop) the runner releases each Job's port, consumer and retained handles and
  records it in `resource-release.json`. A QUALIFIED verdict requires every release to report 0 retained handles, a
  closed port and a stopped consumer thread. Job handles themselves are closed only once ownership is resolved (otherwise kill-on-close stays with
  the runner process, as before).

## Evidence (`out\`)
`run.json`, `planned-order.json`, `registry-reconciliation.json`, `source-identity-before.json` / `-after.json`,
`inventory-pre.json`, `inventory-post.json`, `inventory-comparison.json`, `quick-NN-<label>.json`, `commands.json`,
`checks.json`, `ownership.json`, `watcher.jsonl`, `logs\NN-<label>.stdout.log|.stderr.log`, `summary.json`,
`process-classifications.json`, `snapshot-validation.json`, `resource-release.json`. Files are
written after every step, so an aborted run keeps everything up to the abort.

## The suite registry (`suites.json`)

| Key | Purpose |
|---|---|
| `discovery` | glob rules that find suites on disk (console projects, `*.test.cjs`, Python `test_*.py` directories) |
| `suites` | **required membership in execution order**. Each entry: `id`, `kind`, `path`, `result` format, `reference` |
| `gate` | the single mandatory isolation suite; must be first and a `dotnet-console` suite |
| `result` | `pass-markers` (lines starting `PASS`) for console and Node suites; `unittest` (`Ran N tests` + `OK`) for Python |
| `reference` | the **exact** expected count; more or fewer both stop the run |
| `productionChecksAfter` | suites followed by a production quick check (must include the gate) |
| `referenceHistory` | append-only approval trail; replaying it must reproduce every `reference` |

The runner only reads the registry. It never regenerates references from observed results, and a suite that appears,
disappears or is renamed on disk makes every run `REFUSED` until the registry is updated.

The initial reference (2026-12-07) is the TD-01 r3 qualified matrix: 16 console suites, 1,091 C# PASS markers,
56 JavaScript PASS markers (2 scripts) and 19 Python unittest tests. It is a starting point, not a limit.

Use a real Python interpreter. The Microsoft Store alias (`WindowsApps\python.exe`) starts a process with another image
name, which the runner's process-identity validation rejects; pass `-Python <path to python.exe>` to `Test-Matrix.ps1`.

### Changing the registry
When you intentionally add, remove, rename or change tests:

1. Make the test change.
2. Edit `suites.json`:
   - **changed count:** update the suite's `reference` and append
     `{"date", "change": "update", "suite", "from", "to", "reason", "approvedBy"}`;
   - **new suite:** add it to `suites` at its execution position and append a `"change": "add"` entry with `"from": null`;
   - **removed suite:** remove it from `suites` and append a `"change": "remove"` entry with `"to": null`;
   - **renamed suite:** record it as a remove plus an add.
3. Check: `python -m tools.qualification registry-check --registry tools/qualification/suites.json --source .`
4. Review the registry diff together with the test diff. The `reason` must explain the new count, for example
   "added 3 checks for X".
5. Run the matrix. A reference is only correct when the suite also passes for the right reason; never copy an
   observed count into the registry to make a failing run pass.

## Other commands
```text
python -m tools.qualification freeze --repo . --rev HEAD --dest <new dir> --manifest <new file>
python -m tools.qualification run --source <frozen> --manifest <file> --output <new dir> --fixture <new dir>
                                  [--registry <file inside the source>] [--expect-inventory <file>]
python -m tools.qualification registry-check --registry <file> --source <tree>
python -m tools.qualification inventory --out <new file>      # read-only full production inventory
python -m tools.qualification compare <before.json> <after.json> [--out <new file>]
```
`run` has no synthetic-production, toolchain or ownership overrides. Those seams exist only in the Python API and are used by the self-tests.

`--registry` must be a regular file inside the frozen source, reached without any junction or symbolic link (also
after resolution), and listed in the source manifest; anything else is refused before the run starts.

## Production-named processes during a run
The watcher reports every production-named process it cannot show to run from an owned root (source or fixture) as an
observation in `watcher.jsonl`: `pid`, `name`, `created` (0 = unknown), `image` (`""` = unreadable), `state`
(`running` / `exited` / `unknown`), `reason` and `identitySource`. The watcher does not know the Jobs, so it never
clears one itself.

Atomic snapshots. At start, the runner and the watcher each self-validate `NtQuerySystemInformation`
(`SystemProcessInformation`) snapshots (`winproc.validate_snapshot`): the API must exist in a 64-bit process, records
must pass strict boundary checks (inside the buffer, aligned, valid name lengths and pointers, unique PIDs, a creation
time for every process but the idle process), and for this process and a controlled suspended child the snapshot's
creation time must equal `GetProcessTimes`, and its parent PID and image name must equal Toolhelp's. The result is in
`snapshot-validation.json` and `watch-start`. The layout is not a documented Win32 contract and has been validated on
this host only. When validation passes, the watcher enumerates with one snapshot per sample, so each observation also
carries the creation time and parent captured at enumeration (`identitySource: snapshot`, `ppid`, `ancestors`). When
validation fails, or a later snapshot is rejected, it enumerates with Toolhelp exactly as r4 did (`identitySource:
toolhelp`, `snapshotError`), and ancestry is unavailable.

The runner classifies each observation once and records the verdict next to the unchanged observation in
`process-classifications.json` (and `summary.json`). An observation is **owned**, and does not stop the run, only when:

1. its creation time is known (identity is PID + creation time, so a reused PID never inherits ownership);
2. that exact identity is a member of a qualification Job: recorded from the Job earlier, or verified at that moment
   with `IsProcessInJob` on the process that holds the PID with the same creation time; and
3. its image is known to lie under an owned root, or, when no image is known, its exit is positively established
   (signalled process object, a different creation time at the PID, or a PID that names no process).

A process that no source recorded and that is not verifiable now may still be **owned by ancestry**
(`runner.attribute_by_ancestry`), only if both snapshot validations passed, the observation came from a snapshot, its
image is unknown or under an owned root (a known image elsewhere stops the run, exactly as for a recorded member), and
its exit is positively established. Walking up its `ancestors` (read from the same snapshot), every link must establish
identity, never PID alone:
- a parent present in the snapshot must have been created **strictly earlier** than its child (both were in one atomic
  snapshot, so that parent held the parent PID when the child was created). A newer holder of the PID (reuse) or an
  equal time is rejected;
- a parent absent from the snapshot needs a retained identity of a Job with that PID whose recorded lifetime strictly
  covers the child's creation. A retained handle prevents PID reuse. None or several covering lifetimes reject;
- the walk succeeds at the first link that is a member of exactly one qualification Job; an intermediate non-member
  must be positively exited;
- also rejected: unknown creation times, a missing or self parent, a missing, inconsistent or cyclic chain, more than
  16 links, any Job that permits breakaway, and membership of several Jobs.
The complete chain and the rationale are kept in the classification (`ancestry`). Ancestry is evidence of membership
under the no-breakaway Job configuration, not a general proof of ownership. A live process is owned only through
direct Job verification.

Everything else is **production** and stops the run: unknown creation time, unknown state, a live process whose image
cannot be read, a process outside the Jobs, an owned process whose image is outside the owned roots, and every rejected
ancestry.

Why this exists (R1, r3 real matrix): an exited process whose handle is still held somewhere stays visible to
`OpenProcess`. Its creation time is readable, its image path is not, and it is signalled. A process that was enumerated
while running and inspected just after exiting therefore has no image, and a missing image is not proof of exit.

## Self-tests
```powershell
python -m unittest discover -s tools/qualification/tests -t . -v
```
These use synthetic suites (`tests/fakes/fake_tool.py` stands in for `dotnet`/`node`) and synthetic production roots
(a marked temporary directory; the real production profile is never modified). `test_toolchain_probe.py` builds and runs a
tiny generated console project with the real .NET SDK to prove that real builds leave no owned process. The tests write
only under the system temp directory and remove what they create.

Every synthetic watcher and process a self-test starts is stopped by cleanup that is registered before it starts. The
cleanup runs after failed assertions and failed `setUp`, and an exit-time safety net covers interrupted runs
(`KeyboardInterrupt`), where unittest skips cleanups. Watchers are stopped through their stop file; anything else is
terminated only by the identity (PID + creation time) the test recorded. `test_selftest_cleanup.py` proves this with
deliberately failing child test runs (`tests/fakes/interrupted_selftest.py`).

## Limitations
- The quick checks cover `updates`, `update-trust`, every recorded reparse point, top-level profile entries, the Run
  value and processes. Deeper profile and installed-application changes are caught by the final full comparison,
  i.e. after the run, not at the next command.
- The watcher samples about once per second. A change that is written and reverted between samples can only be found by
  the before/after inventories, and only if it leaves a trace (mtime, file id).
- A process started outside the job by a broker (WMI, the Task Scheduler, COM servers) is not owned. It is detected only if
  its image lies under the source or fixture root, or its name starts with `cadence`; a broker-started generic host
  (`dotnet.exe`, `node.exe`) elsewhere is not detected. New processes are recognised by PID and creation time, so PID
  reuse does not hide one, but there is no universal process containment.
- Neither the completion port, the Job poll nor the snapshots observe every process. Port messages can be lost or
  arrive after the PID was released (open fails with error 87); the poll misses members that live between polls; the
  watcher sees only processes alive at a sample. Accounting shows the unrecorded remainder but never attributes it.
- Remaining false-stop possibilities (fail-closed: they stop the run, they never hide a process):
  - a production-named process that is fully released before the watcher's inspection and whose ancestry cannot be
    established (parent released and no retained lifetime covering it, an ancestor alive but unrecorded, snapshots not
    validated, or a Toolhelp fallback sample);
  - a recorded, *running* Job member whose image cannot be read at that moment (observed once in the r5 burst probe,
    probably during process rundown);
  - an inaccessible process whose creation time cannot be read.
- A production-named process started outside the Jobs by a broker but descending from nothing in them is never owned;
  one that runs briefly between watcher samples is not seen at all.
- Ancestry trusts the snapshot's parent PID as the creating relationship. A local process that holds a handle to a Job
  member could create a process with that member as its declared parent (`PROC_THREAD_ATTRIBUTE_PARENT_PROCESS`); such
  a process inherits the member's Job, so it is a Job member, but its creator was not the run. This needs a hostile
  local actor and is outside this runner's threat model.
- A watcher left running (exit 3 or 4, or a runner that was killed) runs until its stop file is created. The same
  holds for a self-test process killed from outside (not failed or interrupted): its synthetic watchers then need their
  stop file too.
- Files larger than 512 MiB are compared by size, mtime and file id only (not hashed).
- `--registry` containment is checked when the run starts; the registry's content is then covered by the source
  manifest checks before and after every command.
- `scripts/Test-Matrix.ps1` qualifies commits only; it refuses a revision that does not contain this runner.
- Native desktop (WPF) qualification, network containment and WebView2 (TD-09) are outside this runner.
