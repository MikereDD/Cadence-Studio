"""Self-test watcher for the R1/R2 races: the real watcher (``tools.qualification.watcher.main``) with one seam.

Process enumeration additionally returns the entries listed in ``<out>.stale-entries.json`` while their ``until``
time has not passed and their PID is no longer enumerated for real. That reproduces deterministically what happened
in the r3 and r4 real matrices: a process was enumerated while it was still running and inspected after it had
exited (R1: its handle still held) or after it had been released entirely (R2). An entry carries the identity captured
while the process ran (pid, creation time, parent PID), i.e. what an atomic snapshot taken at that moment contains.
Both enumeration paths get the entries: Toolhelp (``list_processes``) and, when present, the atomic snapshot
(``system_snapshot``). Everything else (snapshot validation, opening the process, creation time, image query, exit
state, owned roots, ancestor chains, the event log) is the real code against the real, synthetic processes.

``Q1_SELFTEST_SNAPSHOT_INVALID=1`` makes the watcher's snapshot self-validation report failure (fail-closed test).

usage: python stale_enumeration_watcher.py <real watcher arguments>
"""
import json
import os
import sys
import time
from pathlib import Path

sys.path.insert(0, os.environ["Q1_SELFTEST_REPO"])
from tools.qualification import watcher, winproc  # noqa: E402

args = sys.argv[1:]
stale_file = Path(args[args.index("--out") + 1] + ".stale-entries.json")


def active_stale_entries():
    if not stale_file.is_file():
        return []
    try:
        stale = json.loads(stale_file.read_text(encoding="utf-8"))
    except ValueError:
        return []  # being written; the next sample reads it
    now = time.time()
    return [item for item in stale if item["until"] > now]


real_list = winproc.list_processes


def list_with_stale_entries():
    entries = real_list()
    present = {e.pid for e in entries}
    for item in active_stale_entries():
        if item["pid"] not in present:
            entries.append(winproc.ProcessEntry(item["pid"], item.get("ppid", 0), item["name"]))
    return entries


winproc.list_processes = list_with_stale_entries

real_snapshot = getattr(winproc, "system_snapshot", None)
if real_snapshot is not None:
    def snapshot_with_stale_entries():
        snapshot = real_snapshot()
        for item in active_stale_entries():
            if item["pid"] not in snapshot:
                snapshot[item["pid"]] = winproc.SnapshotEntry(item["pid"], item.get("ppid", 0),
                                                              item.get("created", 0), item["name"])
        return snapshot

    winproc.system_snapshot = snapshot_with_stale_entries

if os.environ.get("Q1_SELFTEST_SNAPSHOT_INVALID") == "1" and hasattr(winproc, "validate_snapshot"):
    winproc.validate_snapshot = lambda: {"ok": False, "reason": "forced invalid by self-test", "checks": {}}

sys.exit(watcher.main(args))
