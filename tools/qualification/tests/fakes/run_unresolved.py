"""Self-test helper: runs a synthetic matrix in its own process, so that a test can observe what happens to monitoring
once the runner process itself has gone. Exits with the runner's exit code.

usage: python run_unresolved.py <work-dir>     (<work-dir>/spec.json is written by the test)

spec "mode":
  unresolved   jobs ignore terminate() and are not closed by the runner, so ownership cannot be confirmed and the runner
               exits 3. The leftover synthetic processes are not killed by the test: they end when this process exits,
               because Windows then closes the job handles and kill-on-close terminates the members.
  hold-fails   as 'unresolved', and writing the informational hold marker raises PermissionError (an exceptional
               shutdown path).
  normal       ordinary jobs; the test terminates the runner process while a command is still running.
"""
import json
import os
import sys
from pathlib import Path

sys.path.insert(0, os.environ["Q1_SELFTEST_REPO"])
from tools.qualification import production, runner, watcher, winproc  # noqa: E402


class StubbornJob(winproc.Job):
    def terminate(self, exit_code=1):
        pass  # simulates owned processes that cannot be terminated

    def close(self):
        pass  # handles stay open until this process exits (see the module docstring)


def refuse_hold(out, reason):
    raise PermissionError(13, "synthetic: hold marker cannot be created", str(watcher.hold_file(out)))


work = Path(sys.argv[1])
spec = json.loads((work / "spec.json").read_text(encoding="utf-8"))
mode = spec["mode"]
if mode not in ("unresolved", "hold-fails", "normal"):
    sys.exit(f"unknown mode {mode!r}")
if mode == "hold-fails":
    watcher.request_hold = refuse_hold
fake = spec["fake"]
cfg = runner.RunConfig(
    source=Path(spec["source"]), manifest=Path(spec["manifest"]), registry=Path(spec["registry"]),
    output=Path(spec["output"]), fixture=Path(spec["fixture"]),
    target=production.ProductionTarget.synthetic(spec["production"]),
    toolchain=runner.Toolchain(dotnet=[sys.executable, fake, "dotnet"], node=[sys.executable, fake, "node"],
                               python=[sys.executable]),
    timing=runner.Timing(watcher_interval=0.1, heartbeat=0.3, heartbeat_max_age=4.0, settle=0.3, ownership_grace=2.0,
                         watcher_start_timeout=30.0, watcher_stop_timeout=20.0),
    job_factory=winproc.Job if mode == "normal" else StubbornJob)
result = runner.run(cfg)
sys.exit(result.exit_code)
