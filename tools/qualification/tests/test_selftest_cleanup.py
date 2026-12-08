"""Self-test hygiene: a failing, erroring or interrupted self-test must not leave synthetic watchers or synthetic
processes running. Each scenario runs in a child process (tests/fakes/interrupted_selftest.py), which records the
identities (PID + creation time) of everything it started; this test then checks that none of them is alive."""
import json
import os
import subprocess
import sys
import time
import unittest

from tools.qualification.tests.support import FAKES, REPO, TempDirTestCase, terminate_identity
from tools.qualification import winproc


class InterruptedSelfTestCleanupTests(TempDirTestCase):
    def run_scenario(self, mode, expected_text):
        record = self.tmp / f"{mode}.json"
        proc = subprocess.run([sys.executable, str(FAKES / "interrupted_selftest.py"), mode, str(record)],
                              env=dict(os.environ, PYTHONDONTWRITEBYTECODE="1", Q1_SELFTEST_REPO=str(REPO)),
                              capture_output=True, text=True, timeout=300, creationflags=subprocess.CREATE_NO_WINDOW)
        output = proc.stdout + proc.stderr
        self.assertNotEqual(proc.returncode, 0, output[-3000:])
        self.assertIn(expected_text, output, output[-3000:])
        self.assertTrue(record.is_file(), output[-3000:])
        identities = [winproc.ProcessIdentity(**i) for i in json.loads(record.read_text(encoding="utf-8"))["identities"]]
        self.assertGreaterEqual(len(identities), 2)
        for identity in identities:
            # last resort for *this* test only: the scenario's own recorded synthetic processes, by full identity
            self.addCleanup(terminate_identity, identity)
        end = time.monotonic() + 5
        while any(winproc.is_alive(i) for i in identities) and time.monotonic() < end:
            time.sleep(0.1)
        self.assertEqual([i.as_dict() for i in identities if winproc.is_alive(i)], [],
                         "synthetic processes survived the failed self-test")

    def test_failed_assertion_leaves_nothing_running(self):
        self.run_scenario("assertion", "intentional assertion failure")

    def test_failed_setup_leaves_nothing_running(self):
        self.run_scenario("setup", "intentional setup failure")

    def test_interrupted_test_leaves_nothing_running(self):
        self.run_scenario("interrupt", "KeyboardInterrupt")


class TerminateIdentityTests(TempDirTestCase):
    def test_a_process_with_a_different_creation_time_is_never_terminated(self):
        with winproc.Job() as job:  # the probe process is owned by this test and ends with the job
            proc = job.spawn([sys.executable, "-c", "import time; time.sleep(60)"], cwd=self.tmp, env=dict(os.environ),
                             stdout_path=self.tmp / "p.out", stderr_path=self.tmp / "p.err")
            real = proc.identity
            other = winproc.ProcessIdentity(real.pid, real.created - 1, real.image)  # same PID, different process
            self.assertFalse(terminate_identity(other))
            self.assertTrue(winproc.is_alive(real))
            self.assertTrue(terminate_identity(real))
            self.assertFalse(winproc.is_alive(real))
            job.terminate()


if __name__ == "__main__":
    unittest.main()
