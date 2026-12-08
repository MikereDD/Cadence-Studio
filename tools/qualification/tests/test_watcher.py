"""Read-only production watcher: heartbeat continuity, change detection, stop file and owner loss."""
import datetime
import json
import os
import subprocess
import sys
import time
import unittest
from pathlib import Path

from tools.qualification.tests.support import REPO, TempDirTestCase, write_json
from tools.qualification import production, watcher, winproc


def wait_for(predicate, timeout=20.0):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if predicate():
            return True
        time.sleep(0.05)
    return predicate()


class WatcherTestCase(TempDirTestCase):
    def setUp(self):
        super().setUp()
        self.root = self.tmp / "synthetic-production"
        (self.root / "profile" / "updates").mkdir(parents=True)
        (self.root / "profile" / "update-trust").mkdir()
        (self.root / "installed").mkdir()
        (self.root / production.SYNTHETIC_MARKER).write_text("x", encoding="utf-8")
        write_json(self.root / "run-value.json", {"value": None})
        self.out = self.tmp / "watcher.jsonl"

    def start(self, owner=None):
        owner = owner or winproc.identify(os.getpid())
        argv = watcher.command(self.out, synthetic_root=self.root, owned_roots=[self.tmp / "owned"], owner=owner,
                               interval=0.1, heartbeat=0.3)
        err = open(self.tmp / "w.err", "wb")
        self.addCleanup(err.close)
        proc = subprocess.Popen(argv, cwd=REPO, stdout=subprocess.DEVNULL, stderr=err,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        self.addCleanup(self._stop, proc)
        self.assertTrue(wait_for(lambda: any(e["event"] == "heartbeat" for e in watcher.read_events(self.out))),
                        (self.tmp / "w.err").read_text(errors="replace"))
        return proc

    def _stop(self, proc):
        if proc.poll() is None:
            watcher.request_stop(self.out)
            try:
                proc.wait(20)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(20)

    def identity_of(self, events):
        start = next(e for e in events if e["event"] == "watch-start")
        return winproc.ProcessIdentity(**start["watcher"])


class WatcherProcessTests(WatcherTestCase):
    def test_heartbeats_are_contiguous_and_stop_file_ends_cleanly(self):
        proc = self.start()
        time.sleep(1.2)
        status = watcher.assess(self.out, max_age=5)
        self.assertTrue(status["ok"], status)
        watcher.request_stop(self.out)
        self.assertEqual(proc.wait(20), 0)
        events = watcher.read_events(self.out)
        final = [e for e in events if e["event"] == "final"][0]
        self.assertTrue(final["unchangedFromBaseline"])
        self.assertEqual(final["reason"], "stop-file")
        self.assertEqual(events[-1]["event"], "watch-stop")
        seqs = [e["seq"] for e in events if e["event"] == "heartbeat"]
        self.assertEqual(seqs, list(range(1, len(seqs) + 1)))
        self.assertGreaterEqual(len(seqs), 3)

    def test_production_change_is_reported_and_makes_watcher_unhealthy(self):
        self.start()
        (self.root / "profile" / "updates" / "new-transaction").mkdir()
        self.assertTrue(wait_for(lambda: any(e["event"] == "change" for e in watcher.read_events(self.out))))
        status = watcher.assess(self.out, max_age=5)
        self.assertFalse(status["ok"])
        self.assertTrue(status["badEvents"])

    def test_owner_loss_is_recorded_and_monitoring_continues_until_the_stop_file(self):
        # TD-08: losing the runner never ends monitoring by itself; only an explicit stop file does.
        owner_proc = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(1)"],
                                      creationflags=subprocess.CREATE_NO_WINDOW)
        self.addCleanup(owner_proc.wait, 20)
        owner = winproc.identify(owner_proc.pid)
        proc = self.start(owner=owner)
        owner_proc.wait(20)
        self.assertTrue(wait_for(lambda: any(e["event"] == "owner-lost" for e in watcher.read_events(self.out))))
        beats_at_loss = sum(e["event"] == "heartbeat" for e in watcher.read_events(self.out))
        time.sleep(2.0)
        self.assertIsNone(proc.poll(), "watcher ended after losing its owner")
        events = watcher.read_events(self.out)
        self.assertGreater(sum(e["event"] == "heartbeat" for e in events), beats_at_loss)
        self.assertFalse(any(e["event"] == "final" for e in events))
        self.assertFalse(watcher.assess(self.out, max_age=5)["ok"])  # owner-lost keeps the watcher unhealthy
        watcher.request_stop(self.out)
        self.assertEqual(proc.wait(20), 0)
        final = [e for e in watcher.read_events(self.out) if e["event"] == "final"][0]
        self.assertEqual(final["reason"], "stop-file")

    def test_command_has_no_owner_loss_timeout(self):
        argv = watcher.command(self.out, synthetic_root=self.root, owned_roots=[], owner=winproc.identify(os.getpid()))
        self.assertNotIn("--owner-grace", argv)

    def test_refuses_to_overwrite_existing_evidence(self):
        self.out.write_text("existing\n", encoding="utf-8")
        argv = watcher.command(self.out, synthetic_root=self.root, owned_roots=[], owner=winproc.identify(os.getpid()))
        result = subprocess.run(argv, cwd=REPO, capture_output=True, text=True, timeout=30,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.out.read_text(encoding="utf-8"), "existing\n")


class AssessTests(TempDirTestCase):
    def events(self, *, pid=None, created=None, ages=(3.0, 2.0, 1.0), seqs=(1, 2, 3), extra=()):
        me = winproc.identify(os.getpid())
        now = datetime.datetime.now().astimezone()
        rows = [{"event": "watch-start", "time": (now - datetime.timedelta(seconds=10)).isoformat(),
                 "watcher": {"pid": pid or me.pid, "created": created or me.created, "image": me.image}}]
        for age, seq in zip(ages, seqs):
            rows.append({"event": "heartbeat", "seq": seq, "errors": 0,
                         "time": (now - datetime.timedelta(seconds=age)).isoformat()})
        rows.extend(extra)
        path = self.tmp / "w.jsonl"
        path.write_text("".join(json.dumps(r) + "\n" for r in rows), encoding="utf-8")
        return path

    def test_healthy_watcher(self):
        self.assertTrue(watcher.assess(self.events(), max_age=15)["ok"])

    def test_stale_heartbeat_is_unhealthy(self):
        status = watcher.assess(self.events(ages=(40, 30, 20)), max_age=15)
        self.assertFalse(status["ok"])
        self.assertIn("stale", status["reason"])

    def test_sequence_gap_is_unhealthy(self):
        status = watcher.assess(self.events(seqs=(1, 2, 4)), max_age=15)
        self.assertFalse(status["ok"])
        self.assertIn("sequence", status["reason"])

    def test_dead_watcher_is_unhealthy(self):
        status = watcher.assess(self.events(pid=0x7FFFFFF0), max_age=15)
        self.assertFalse(status["ok"])
        self.assertIn("not running", status["reason"])

    def test_reused_pid_is_unhealthy(self):
        me = winproc.identify(os.getpid())
        status = watcher.assess(self.events(created=me.created - 10), max_age=15)
        self.assertFalse(status["ok"])
        self.assertIn("not running", status["reason"])

    def test_change_sample_error_final_or_stop_events_are_unhealthy(self):
        for kind in ("change", "sample-error", "owner-lost", "final", "watch-stop"):
            status = watcher.assess(self.events(extra=[{"event": kind, "time": "x"}]), max_age=15)
            self.assertFalse(status["ok"], kind)

    def test_missing_or_empty_event_file_is_unhealthy(self):
        self.assertFalse(watcher.assess(self.tmp / "absent.jsonl", max_age=15)["ok"])
        (self.tmp / "empty.jsonl").write_text("", encoding="utf-8")
        self.assertFalse(watcher.assess(self.tmp / "empty.jsonl", max_age=15)["ok"])


if __name__ == "__main__":
    unittest.main()
