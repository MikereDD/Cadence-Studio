"""R1 (r3 real matrix): a production-named process owned by the qualification Job was enumerated while running and
inspected after it had exited. Its creation time was readable but its image path was not, so it was reported as a
production process and stopped the run.

These tests reproduce that state with real synthetic processes (interpreter copies under unique names; no real Cadence
process is ever touched). Only enumeration timing is injected: ``winproc.list_processes`` returns an entry captured
while the process was running. Opening the process, its creation time, the image query, its exit state and its Job
membership are all real.

Rules under test (runner.classify_observation):
  * owned only when the exact identity (PID + creation time) is a member of a qualification Job, recorded or verified
    now, AND either its image is known to lie under an owned root or its exit is positively established;
  * a missing image alone is not exit; unknown creation time, unknown state, live unidentifiable, unowned,
    PID-reused and owned-but-outside-owned-roots processes stay production (fail-closed).
"""
import json
import os
import subprocess
import sys
import time
import unittest
import uuid
from pathlib import Path
from unittest import mock

from tools.qualification import production, runner, winproc
from tools.qualification.tests.support import TempDirTestCase, renamed_python, write_json

PY = sys.executable
WAIT_FAILED = 0xFFFFFFFF


def wait_for(predicate, timeout=15.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = predicate()
        if value:
            return value
        time.sleep(0.05)
    raise AssertionError("condition not reached")


class R1Fixture(TempDirTestCase):
    def setUp(self):
        super().setUp()
        self.name = f"q1-synthetic-prod-{uuid.uuid4().hex[:8]}.exe"
        self.prod = self.tmp / "synthetic-production"
        (self.prod / "profile").mkdir(parents=True)
        (self.prod / "installed").mkdir()
        (self.prod / production.SYNTHETIC_MARKER).write_text("x", encoding="utf-8")
        write_json(self.prod / "run-value.json", {"value": None})
        write_json(self.prod / "process-names.json", [self.name])
        self.target = production.ProductionTarget.synthetic(self.prod)
        self.owned_root = self.tmp / "owned-root"
        self.elsewhere = self.tmp / "not-owned"
        self.owned_roots = [str(self.owned_root)]
        self.job = self.enterContext(winproc.Job())  # kill-on-close: nothing outlives the test
        self.other_job = self.enterContext(winproc.Job())  # stands in for a process the runner does not own

    def start(self, job, directory, code="import time; time.sleep(60)"):
        image, env = renamed_python(directory, self.name)
        n = len(list(self.tmp.glob("p*.out")))
        return job.spawn([str(image), "-c", code], cwd=self.tmp, env=env, stdout_path=self.tmp / f"p{n}.out",
                         stderr_path=self.tmp / f"p{n}.err")

    def unrecord(self, pid, job=None):
        """Make ``pid`` an *unrecorded* Job member, as these R1 tests require (r5 fixture correction).

        r4 recorded members only by polling, so a short-lived descendant or a cleared record stayed unrecorded. r5 also
        records through the completion port, which in practice records such a process while it runs (with its image)
        and retains a handle to it (r5-diagnostics/diag-descendant.json: 6/6). Wait until the port has delivered the
        Job's messages (bounded: delivery is not guaranteed), then drop every record and retained handle for ``pid``,
        and assert the premise: no record, no retained handle, and nothing re-recorded afterwards."""
        job = job or self.job
        deadline = time.monotonic() + 5.0
        while time.monotonic() < deadline:
            ev = job.evidence()
            if ev["port"]["newMessages"] >= ev["totalProcesses"]:
                break
            time.sleep(0.05)
        for identity in [i for i in job.ever_owned() if i.pid == pid]:
            job._forget(identity)
        time.sleep(0.2)
        self.assertEqual([i for i in job.ever_owned() if i.pid == pid], [])
        self.assertEqual(job.retained_lifetimes(pid), [])

    def exited(self, job, directory):
        """A process that has exited while its handle is still held (OwnedProcess keeps it open)."""
        proc = self.start(job, directory, code="pass")
        self.assertEqual(proc.wait(30), 0)
        return proc

    def descendant_exited(self):
        """An exited descendant of a Job member, never recorded by the runner, whose handle its parent still holds.
        (r5: the completion-port record and the Job's retained handle are removed by ``unrecord``.)"""
        image, env = renamed_python(self.owned_root, self.name)
        pid_file = self.tmp / "descendant.pid"
        code = ("import subprocess, sys, time; "
                f"c = subprocess.Popen([{str(image)!r}, '-c', 'pass'], creationflags=0x08000000); c.wait(); "
                f"open({str(pid_file)!r}, 'w').write(str(c.pid)); time.sleep(60)")
        self.job.spawn([PY, "-c", code], cwd=self.tmp, env=env, stdout_path=self.tmp / "d.out",
                       stderr_path=self.tmp / "d.err")
        pid = int(wait_for(lambda: pid_file.is_file() and pid_file.read_text() or None))
        self.unrecord(pid)
        return pid

    def observe(self, pid):
        """What the watcher reports for ``pid`` when it was enumerated earlier (stale enumeration seam)."""
        with mock.patch.object(winproc, "list_processes", return_value=[winproc.ProcessEntry(pid, 0, self.name)]):
            found = self.target.processes(self.owned_roots)
        self.assertEqual(len(found), 1, found)
        return found[0]

    def classify(self, observation, jobs=None):
        return runner.classify_observation(observation, [self.job] if jobs is None else jobs, self.owned_roots)


class ObservationTests(R1Fixture):
    def test_exited_process_with_held_handle_is_observed_with_identity_and_exited_state(self):
        proc = self.exited(self.job, self.owned_root)
        obs = self.observe(proc.pid)
        self.assertEqual((obs["pid"], obs["created"], obs["image"], obs["state"]),
                         (proc.pid, proc.identity.created, "", "exited"))
        self.assertEqual(obs["name"], self.name)
        self.assertIn("image", obs["reason"])

    def test_process_gone_between_enumeration_and_inspection_has_unknown_identity(self):
        proc = self.exited(self.job, self.owned_root)
        proc.close()  # the test's handle released ...
        self.unrecord(proc.pid)  # ... and the Job's retained handle (r5): the PID no longer names any process
        obs = self.observe(proc.pid)
        self.assertEqual((obs["created"], obs["image"], obs["state"]), (0, "", "exited"))
        self.assertIn("could not be opened (error 87)", obs["reason"])

    def test_exited_process_held_only_by_the_jobs_retained_handle_keeps_its_verified_identity(self):
        # r5 positive control, distinct from the fully released case above: the runner's verified retained handle
        # keeps the exited process object, so the identity read now is the original one (GetProcessTimes), never a
        # guessed one, and the recorded owned-root image makes it owned.
        proc = self.exited(self.job, self.owned_root)
        original = proc.identity.created
        wait_for(lambda: self.job.retained_lifetimes(proc.pid))
        proc.close()
        (life,) = self.job.retained_lifetimes(proc.pid)
        self.assertEqual(life["created"], original)
        self.assertGreater(life["exit"], original)
        obs = self.observe(proc.pid)
        self.assertEqual((obs["created"], obs["image"], obs["state"]), (original, "", "exited"))
        self.assertEqual(self.classify(obs)["verdict"], "owned")
        self.assertIn("owned root", self.classify(obs)["reason"])

    def test_live_process_with_unreadable_image_is_observed_running(self):
        proc = self.start(self.other_job, self.elsewhere)
        with mock.patch.object(winproc, "_QueryFullProcessImageNameW", return_value=0):
            obs = self.observe(proc.pid)
        self.assertEqual((obs["created"], obs["image"], obs["state"]), (proc.identity.created, "", "running"))

    def test_unknown_process_state_is_reported_unknown(self):
        proc = self.start(self.other_job, self.elsewhere)
        with mock.patch.object(winproc, "_WaitForSingleObject", return_value=WAIT_FAILED):
            obs = self.observe(proc.pid)
        self.assertEqual(obs["state"], "unknown")

    def test_unknown_creation_identity_is_reported_as_zero(self):
        proc = self.start(self.other_job, self.elsewhere)
        with mock.patch.object(winproc, "_GetProcessTimes", return_value=0):
            obs = self.observe(proc.pid)
        self.assertEqual(obs["created"], 0)

    def test_readable_image_under_an_owned_root_is_not_reported(self):
        proc = self.start(self.job, self.owned_root)
        with mock.patch.object(winproc, "list_processes",
                               return_value=[winproc.ProcessEntry(proc.pid, 0, self.name)]):
            self.assertEqual(self.target.processes(self.owned_roots), [])

    def test_readable_image_outside_owned_roots_is_reported_running(self):
        proc = self.start(self.other_job, self.elsewhere)
        obs = self.observe(proc.pid)
        self.assertEqual(Path(obs["image"]).name, self.name)
        self.assertEqual(obs["state"], "running")


class ClassificationTests(R1Fixture):
    def assertVerdict(self, result, verdict, reason=None):
        self.assertEqual(result["verdict"], verdict, result)
        if reason:
            self.assertIn(reason, result["reason"])
        self.assertIn("observation", result)

    def test_r1_owned_exited_process_with_unreadable_image_is_owned(self):
        proc = self.start(self.job, self.owned_root, code="import time; time.sleep(1.0)")
        self.job.live_identities()  # recorded while running, as the runner did for PID 36316
        self.assertEqual(proc.wait(30), 0)
        self.assertVerdict(self.classify(self.observe(proc.pid)), "owned", "owned root")

    def test_exited_descendant_never_recorded_is_owned_once_exit_is_established(self):
        pid = self.descendant_exited()
        obs = self.observe(pid)
        self.assertEqual(obs["state"], "exited")
        self.assertVerdict(self.classify(obs), "owned", "exit positively established")

    def test_observation_before_ownership_records_are_reconciled_is_verified_in_the_job(self):
        proc = self.start(self.job, self.owned_root)
        self.unrecord(proc.pid)  # the runner has not recorded this process (r5: port record removed too)
        with mock.patch.object(winproc, "_QueryFullProcessImageNameW", return_value=0):
            obs = self.observe(proc.pid)  # the watcher could not read the image
        self.assertVerdict(self.classify(obs), "owned", "owned root")

    def test_live_owned_process_whose_image_cannot_be_read_stays_production(self):
        proc = self.start(self.job, self.owned_root)
        self.unrecord(proc.pid)  # nothing recorded: the image is only known if it can be read now
        with mock.patch.object(winproc, "_QueryFullProcessImageNameW", return_value=0):
            obs = self.observe(proc.pid)
            result = self.classify(obs)
        self.assertVerdict(result, "production", "running")

    def test_owned_process_with_unknown_state_and_unknown_image_stays_production(self):
        pid = self.descendant_exited()
        obs = self.observe(pid)
        with mock.patch.object(winproc, "_WaitForSingleObject", return_value=WAIT_FAILED):
            result = self.classify(obs)
        # review r5 N3: the reason proves the verdict comes from the unknown state, not from failed membership
        self.assertVerdict(result, "production", "unknown: not proven exited")

    def test_unowned_live_process_with_unreadable_image_stays_production(self):
        proc = self.start(self.other_job, self.owned_root)
        with mock.patch.object(winproc, "_QueryFullProcessImageNameW", return_value=0):
            obs = self.observe(proc.pid)
        self.assertVerdict(self.classify(obs), "production", "not a member")

    def test_unowned_exited_process_stays_production(self):
        proc = self.exited(self.other_job, self.owned_root)
        obs = self.observe(proc.pid)
        self.assertEqual(obs["state"], "exited")
        self.assertVerdict(self.classify(obs), "production", "not a member")

    def test_reused_pid_does_not_inherit_ownership(self):
        proc = self.exited(self.job, self.owned_root)
        obs = dict(self.observe(proc.pid), created=proc.identity.created + 1)  # same PID, a different process
        self.assertVerdict(self.classify(obs), "production", "not a member")

    def test_unknown_creation_identity_stays_production(self):
        proc = self.exited(self.job, self.owned_root)
        obs = dict(self.observe(proc.pid), created=0)
        # rejected by its own guard before any Job is consulted (Job.member also refuses created=0: defence in depth)
        self.assertVerdict(self.classify(obs), "production", "creation time unknown")

    def test_owned_process_with_image_outside_owned_roots_stays_production(self):
        proc = self.start(self.job, self.elsewhere)
        self.job.live_identities()
        self.assertVerdict(self.classify(self.observe(proc.pid)), "production", "outside the owned roots")

    def test_genuine_foreign_live_process_stays_production(self):
        proc = self.start(self.other_job, self.elsewhere)
        self.assertVerdict(self.classify(self.observe(proc.pid)), "production")


class ChangeClearingTests(unittest.TestCase):
    """Only a change whose sole difference is the production-process list can be cleared, and only when every listed
    observation is owned; no other watcher event can ever be cleared."""

    def run_with(self, verdict):
        import types
        stub = types.SimpleNamespace(_classify=lambda seen, observation: {"verdict": verdict})
        return lambda event: runner._Run._benign_change(stub, event)

    def test_process_only_change_is_cleared_only_when_every_observation_is_owned(self):
        event = {"event": "change", "time": "t", "productionProcesses": [{"pid": 1, "created": 2}]}
        self.assertTrue(self.run_with("owned")(event))
        self.assertFalse(self.run_with("production")(event))

    def test_change_with_any_other_difference_is_never_cleared(self):
        for other in ("runValue", "top", "updates", "updateTrust", "session", "playlists"):
            event = {"event": "change", "time": "t", "productionProcesses": [], other: "changed"}
            self.assertFalse(self.run_with("owned")(event), other)

    def test_benign_predicate_cannot_clear_other_watcher_events(self):
        import tempfile
        with tempfile.TemporaryDirectory(dir=os.environ.get("TMPDIR")) as d:
            log = Path(d) / "w.jsonl"
            me = winproc.identify(os.getpid())
            lines = [{"event": "watch-start", "watcher": me.as_dict()},
                     {"event": "heartbeat", "seq": 1, "errors": 0},
                     {"event": "sample-error", "error": "x"}, {"event": "owner-lost"},
                     {"event": "change", "runValue": "x"}]
            log.write_text("\n".join(json.dumps(dict(l, time=time.strftime("%Y-%m-%dT%H:%M:%S+00:00")))
                                     for l in lines) + "\n", encoding="utf-8")
            from tools.qualification import watcher
            status = watcher.assess(log, 1e9, benign=lambda e: True)
            self.assertEqual([e["event"] for e in status["badEvents"]], ["sample-error", "owner-lost"])
            self.assertFalse(status["ok"])

if __name__ == "__main__":
    unittest.main()
