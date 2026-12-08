"""Process ownership through Windows Job Objects and PID + creation-time identity."""
import os
import sys
import time
import unittest

from tools.qualification.tests.support import TempDirTestCase
from tools.qualification import winproc

PY = sys.executable


def wait_until(predicate, timeout=15.0):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if predicate():
            return True
        time.sleep(0.05)
    return predicate()


class JobOwnershipTests(TempDirTestCase):
    def spawn(self, job, code, env=None, label="child"):
        return job.spawn([PY, "-c", code], cwd=self.tmp, env=env or dict(os.environ),
                         stdout_path=self.tmp / f"{label}.out", stderr_path=self.tmp / f"{label}.err")

    def test_spawn_captures_exit_code_output_and_identity(self):
        with winproc.Job() as job:
            proc = self.spawn(job, "import sys; print('hello'); sys.exit(7)")
            self.assertEqual(proc.wait(30), 7)
            self.assertEqual(proc.identity.pid, proc.pid)
            self.assertGreater(proc.identity.created, 0)
            self.assertTrue(proc.identity.image.lower().endswith(".exe"))
        self.assertIn("hello", (self.tmp / "child.out").read_text())

    def test_environment_is_passed_exactly(self):
        env = dict(os.environ, Q1_SELFTEST_VALUE="exact-value")
        env.pop("Q1_SELFTEST_ABSENT", None)
        with winproc.Job() as job:
            proc = self.spawn(job, "import os; print(os.environ.get('Q1_SELFTEST_VALUE'), "
                                   "os.environ.get('Q1_SELFTEST_ABSENT'))", env=env)
            self.assertEqual(proc.wait(30), 0)
        self.assertEqual((self.tmp / "child.out").read_text().split(), ["exact-value", "None"])

    def test_orphaned_grandchild_remains_owned_and_visible(self):
        code = ("import subprocess, sys; "
                "p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'], "
                "creationflags=subprocess.CREATE_NEW_PROCESS_GROUP); print(p.pid, flush=True)")
        with winproc.Job() as job:
            proc = self.spawn(job, code)
            self.assertEqual(proc.wait(30), 0)
            grandchild = int((self.tmp / "child.out").read_text().split()[0])
            live = job.live_identities()
            self.assertIn(grandchild, [i.pid for i in live])
            self.assertTrue(all(winproc.is_alive(i) for i in live))
            self.assertFalse(job.is_empty())
            job.terminate()
            self.assertTrue(wait_until(job.is_empty))
            self.assertEqual(job.live_identities(), [])
            self.assertIn(grandchild, [i.pid for i in job.ever_owned()])

    def test_all_exited_waits_for_identities_not_just_job_accounting(self):
        # Job accounting can reach zero a few milliseconds before terminated processes are signalled.
        code = ("import subprocess, sys; "
                "c = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(120)'], "
                "creationflags=subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.CREATE_NO_WINDOW); print(c.pid)")
        with winproc.Job() as job:
            proc = self.spawn(job, code)
            self.assertEqual(proc.wait(30), 0)
            self.assertTrue(job.live_identities())
            job.terminate()
            self.assertTrue(wait_until(job.all_exited))
            self.assertEqual([i for i in job.ever_owned() if winproc.is_alive(i)], [])

    def test_breakaway_attempt_does_not_escape_ownership(self):
        # Depending on the enclosing job hierarchy Windows either refuses CREATE_BREAKAWAY_FROM_JOB or ignores it;
        # in both cases the grandchild must remain owned by the job.
        code = ("import subprocess, sys\n"
                "try:\n"
                "    p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'], "
                "creationflags=0x01000000)\n"
                "    print('started', p.pid)\n"
                "except OSError as e:\n"
                "    print('refused', e.winerror)\n")
        with winproc.Job() as job:
            proc = self.spawn(job, code)
            self.assertEqual(proc.wait(30), 0)
            output = (self.tmp / "child.out").read_text() + (self.tmp / "child.err").read_text()
            words = output.split()
            self.assertIn(words[0], ("refused", "started"), output)
            if words[0] == "started":
                self.assertIn(int(words[1]), [i.pid for i in job.live_identities()])
            job.terminate()
            self.assertTrue(wait_until(job.is_empty))

    def test_closing_the_job_kills_owned_processes(self):
        job = winproc.Job()
        proc = self.spawn(job, "import time; time.sleep(60)")
        identity = proc.identity
        self.assertTrue(winproc.is_alive(identity))
        job.close()
        self.assertTrue(wait_until(lambda: not winproc.is_alive(identity)))


class IdentityTests(unittest.TestCase):
    def test_current_process_identity_is_alive(self):
        me = winproc.identify(os.getpid())
        self.assertIsNotNone(me)
        self.assertTrue(winproc.is_alive(me))

    def test_pid_reuse_with_different_creation_time_is_not_alive(self):
        me = winproc.identify(os.getpid())
        impostor = winproc.ProcessIdentity(pid=me.pid, created=me.created - 1, image=me.image)
        self.assertFalse(winproc.is_alive(impostor))

    def test_nonexistent_pid_is_not_alive(self):
        ghost = winproc.ProcessIdentity(pid=0x7FFFFFF0, created=1, image="ghost.exe")
        self.assertFalse(winproc.is_alive(ghost))
        self.assertIsNone(winproc.identify(0x7FFFFFF0))

    def test_process_listing_includes_self_with_parent(self):
        entries = {e.pid: e for e in winproc.list_processes()}
        self.assertIn(os.getpid(), entries)
        self.assertEqual(entries[os.getpid()].parent_pid, os.getppid())


if __name__ == "__main__":
    unittest.main()
