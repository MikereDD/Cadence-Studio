"""Self-test fixture, run only in a child process by test_selftest_cleanup.py (the name has no ``test_`` prefix, so
discovery never collects it). Each scenario starts synthetic monitoring and synthetic processes, records their
identities, then fails on purpose; the parent verifies that registered cleanup left nothing running.

usage: python interrupted_selftest.py <assertion|setup|interrupt> <record.json>
  assertion  an in-process matrix run ends with unresolved ownership (held watcher, live leftover), then an assertion
             fails
  setup      setUp starts a synthetic watcher and then fails
  interrupt  as 'assertion', but the test is interrupted (KeyboardInterrupt) instead of failing; unittest then skips
             its cleanups and only the exit-time safety net remains
"""
import json
import os
import sys
import unittest
from pathlib import Path

sys.path.insert(0, os.environ["Q1_SELFTEST_REPO"])
from tools.qualification import runner, watcher, winproc  # noqa: E402
from tools.qualification.tests import support  # noqa: E402
from tools.qualification.tests.test_runner import SyntheticMatrix  # noqa: E402

MODE, RECORD = sys.argv[1], Path(sys.argv[2])
# Evidence of the scenario lives next to the record, outside the test's own scratch directory: removing that directory
# must not be what stops a watcher (a watcher whose event file disappears crashes), only the registered cleanup may.
EVIDENCE = RECORD.parent / f"{MODE}-evidence"


def record(identities):
    RECORD.write_text(json.dumps({"mode": MODE, "identities": [i.as_dict() for i in identities]}), encoding="utf-8")


class StubbornJob(winproc.Job):
    def terminate(self, exit_code=1):
        pass  # owned processes that cannot be terminated: ownership stays unresolved


class Scenario(SyntheticMatrix):
    def setUp(self):
        super().setUp()
        EVIDENCE.mkdir()
        self.work = EVIDENCE / "work"
        self.work.mkdir()
        self.output, self.fixture = self.work / "out", self.work / "fixture"
        if MODE == "setup":
            events = EVIDENCE / "setup-watcher.jsonl"
            proc = support.start_synthetic_watcher(self, events, self.prod)
            record([winproc.identify(proc.pid) or winproc.ProcessIdentity(proc.pid, 0, "")] +
                   [support.watcher_identity(events)])
            raise RuntimeError("intentional setup failure")

    def test_scenario(self):
        self.job_factory = StubbornJob
        self.behaviour("Other.Tests", spawn_leftover=True)
        result = self.run_matrix()
        self.assertEqual(result.exit_code, runner.OWNERSHIP_UNRESOLVED)
        live = [winproc.ProcessIdentity(**{k: i[k] for k in ("pid", "created", "image")})
                for i in self.summary()["ownership"]["identities"]]
        live = [i for i in live if winproc.is_alive(i)]
        held = support.watcher_identity(self.output / "watcher.jsonl")
        self.assertTrue(live and winproc.is_alive(held), "scenario did not leave anything running")
        record([held] + live)
        if MODE == "interrupt":
            raise KeyboardInterrupt
        self.fail("intentional assertion failure")


if __name__ == "__main__":
    result = unittest.TextTestRunner(verbosity=2).run(unittest.TestSuite([Scenario("test_scenario")]))
    sys.exit(0 if result.wasSuccessful() else 1)
