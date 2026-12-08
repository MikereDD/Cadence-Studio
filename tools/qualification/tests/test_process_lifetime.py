"""R2 (r4 real matrix): a production-named process was enumerated while running, then exited and was released before
the runner recorded it, so the watcher could establish nothing about it (OpenProcess error 87) and the run stopped.

r5 rules under test:
  * atomic snapshots (``winproc.system_snapshot``) carry every observation's creation time and parent; the snapshot is
    parsed with strict record-boundary checks and self-validated against GetProcessTimes, Toolhelp and a controlled
    child before it is trusted (``winproc.validate_snapshot``); anything malformed or inconsistent fails closed to the
    r4 behaviour;
  * Job members are recorded from three sources (spawn, completion port, poll), each verified with IsProcessInJob on
    the opened handle, which is retained until the Job is released; completion-port messages are supplemental;
  * a process that is not a recorded or verified member may be attributed only by ancestry
    (``runner.attribute_by_ancestry``), only when its exit is positively established, and only through links that
    establish identity: the parent in the same snapshot created strictly earlier, or a retained identity whose
    lifetime strictly covers the child's creation; PID-only, broken, cyclic, equal-time, newer-parent, uncovered,
    ambiguous, breakaway and live-unverified cases are rejected;
  * a live process is only ever owned through direct Job verification.

Seams (deterministic, no timing races): ``winproc.system_snapshot`` returning a snapshot captured while the process
ran (enumeration timing), and ``ForgetfulJob`` dropping the records the port/poll would have made (lost evidence).
Everything else is real synthetic processes; no real Cadence process is touched.
"""
import ctypes
import ctypes.wintypes as W
import json
import os
import struct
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
REC = 0x100  # sizeof(SYSTEM_PROCESS_INFORMATION) on x64
BASE = 0x7FF6_0000_0000
_k32 = ctypes.WinDLL("kernel32", use_last_error=True)
_k32.GetProcessHandleCount.argtypes = [W.HANDLE, ctypes.POINTER(W.DWORD)]
_k32.GetCurrentProcess.restype = W.HANDLE


def handle_count():
    n = W.DWORD()
    assert _k32.GetProcessHandleCount(_k32.GetCurrentProcess(), ctypes.byref(n))
    return n.value


def wait_for(predicate, timeout=20.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = predicate()
        if value:
            return value
        time.sleep(0.05)
    raise AssertionError("condition not reached")


def build_snapshot(records, base=BASE):
    """A SystemProcessInformation buffer: fixed-size records followed by their UTF-16 names. Per-record keys may
    override the raw fields (next, nlen, nmax, nptr) to build malformed layouts."""
    names_at = REC * len(records)
    data = bytearray(names_at + sum(len(r.get("name", "").encode("utf-16-le")) for r in records))
    at = names_at
    for i, r in enumerate(records):
        off = i * REC
        name = r.get("name", "").encode("utf-16-le")
        struct.pack_into("<I", data, off, r.get("next", REC if i < len(records) - 1 else 0))
        struct.pack_into("<q", data, off + 32, r["created"])
        struct.pack_into("<HH", data, off + 56, r.get("nlen", len(name)), r.get("nmax", len(name) + 2))
        struct.pack_into("<Q", data, off + 64, r.get("nptr", base + at if name else 0))
        struct.pack_into("<QQ", data, off + 80, r["pid"], r.get("ppid", 0))
        data[at:at + len(name)] = name
        at += len(name)
    return bytes(data)


GOOD = [{"pid": 0, "created": 0, "name": ""}, {"pid": 4, "created": 100, "name": "System"},
        {"pid": 1200, "ppid": 4, "created": 200, "name": "a.exe"}]


class SnapshotParsingTests(unittest.TestCase):
    """Structure and record-boundary validation of the undocumented layout: anything malformed is rejected."""

    def parse(self, records, **kw):
        return winproc.parse_process_information(build_snapshot(records), BASE, **kw)

    def assertRejected(self, records, fragment, data=None):
        with self.assertRaises(winproc.SnapshotError) as cm:
            if data is None:
                self.parse(records)
            else:
                winproc.parse_process_information(data, BASE)
        self.assertIn(fragment, str(cm.exception))

    def test_well_formed_records_are_parsed(self):
        snap = self.parse(GOOD)
        self.assertEqual(snap[1200], winproc.SnapshotEntry(1200, 4, 200, "a.exe"))
        self.assertEqual(sorted(snap), [0, 4, 1200])

    def test_empty_or_truncated_buffers_are_rejected(self):
        self.assertRejected(GOOD, "too small", data=b"")
        self.assertRejected(GOOD, "beyond", data=build_snapshot(GOOD)[:REC + 8])

    def test_record_offsets_must_stay_inside_and_aligned(self):
        self.assertRejected([dict(GOOD[0], next=REC * 9), GOOD[1]], "beyond")
        self.assertRejected([dict(GOOD[0], next=8), GOOD[1]], "smaller than a record")
        self.assertRejected([dict(GOOD[0], next=REC + 4), GOOD[1], GOOD[2]], "aligned")

    def test_image_names_must_be_well_formed_and_inside_the_buffer(self):
        self.assertRejected([GOOD[0], dict(GOOD[1], nlen=3)], "name length")
        self.assertRejected([GOOD[0], dict(GOOD[1], nlen=12, nmax=4)], "name length")
        self.assertRejected([GOOD[0], dict(GOOD[1], nptr=BASE + 10 ** 7)], "outside the buffer")
        self.assertRejected([GOOD[0], dict(GOOD[1], nptr=0)], "no buffer")

    def test_duplicate_and_out_of_range_identities_are_rejected(self):
        self.assertRejected([GOOD[0], GOOD[1], dict(GOOD[2], pid=4)], "duplicate")
        self.assertRejected([GOOD[0], dict(GOOD[1], pid=2 ** 40)], "out of range")
        self.assertRejected([GOOD[0], dict(GOOD[1], created=0)], "creation time")
        self.assertRejected([GOOD[0], dict(GOOD[1], created=-5)], "creation time")


class SnapshotValidationTests(unittest.TestCase):
    def test_real_snapshot_agrees_with_getprocesstimes_and_toolhelp(self):
        snap = winproc.system_snapshot()
        me = snap[os.getpid()]
        self.assertEqual(me.created, winproc.identify(os.getpid()).created)
        tool = {e.pid: e for e in winproc.list_processes()}
        self.assertEqual(me.parent_pid, tool[os.getpid()].parent_pid)
        self.assertEqual(me.name.lower(), tool[os.getpid()].name.lower())

    def test_self_validation_passes_and_uses_a_controlled_child_that_is_gone_afterwards(self):
        result = winproc.validate_snapshot()
        self.assertTrue(result["ok"], result)
        child = result["checks"]["child"]
        self.assertEqual(child["snapshotParent"], os.getpid())
        self.assertFalse(winproc.is_alive(winproc.ProcessIdentity(child["pid"], child["created"], "")))

    def altered(self, change):
        real = winproc.system_snapshot

        def fake():
            snap = real()
            return {pid: change(e) for pid, e in snap.items()}
        return mock.patch.object(winproc, "system_snapshot", fake)

    def test_inconsistent_creation_time_fails_validation(self):
        with self.altered(lambda e: e._replace(created=e.created + 1) if e.pid == os.getpid() else e):
            result = winproc.validate_snapshot()
        self.assertFalse(result["ok"])
        self.assertIn("creation time", result["reason"])

    def test_inconsistent_child_parent_fails_validation(self):
        with self.altered(lambda e: e._replace(parent_pid=1) if e.parent_pid == os.getpid() else e):
            result = winproc.validate_snapshot()
        self.assertFalse(result["ok"])
        self.assertIn("parent", result["reason"])

    def test_inconsistent_name_fails_validation(self):
        with self.altered(lambda e: e._replace(name="other.exe") if e.pid == os.getpid() else e):
            result = winproc.validate_snapshot()
        self.assertFalse(result["ok"])
        self.assertIn("name", result["reason"])

    def test_malformed_snapshot_fails_validation(self):
        with mock.patch.object(winproc, "system_snapshot", side_effect=winproc.SnapshotError("record beyond")):
            result = winproc.validate_snapshot()
        self.assertFalse(result["ok"])
        self.assertIn("record beyond", result["reason"])

    def test_unavailable_api_fails_validation(self):
        with mock.patch.object(winproc, "_NtQuerySystemInformation", None):
            result = winproc.validate_snapshot()
            self.assertFalse(result["ok"])
            self.assertIn("unavailable", result["reason"])
            with self.assertRaises(winproc.SnapshotError):
                winproc.system_snapshot()


class FakeJob:
    """Stands in for winproc.Job in the pure ancestry-rule tests."""

    def __init__(self, members=(), retained=(), breakaway=False):
        self.members = set(members)
        self.retained = list(retained)
        self.breakaway = breakaway

    def member(self, pid, created):
        return winproc.ProcessIdentity(pid, created, "") if (pid, created) in self.members else None

    def retained_lifetimes(self, pid):
        return [r for r in self.retained if r["pid"] == pid]

    def breakaway_allowed(self):
        return self.breakaway


def observation(pid=900, created=5000, ppid=800, ancestors=None):
    return {"pid": pid, "name": "x.exe", "created": created, "image": "", "state": "exited", "reason": "r",
            "ppid": ppid, "ancestors": ancestors if ancestors is not None else [], "identitySource": "snapshot"}


def link(pid, created, ppid):
    return {"pid": pid, "ppid": ppid, "created": created, "name": "p.exe"}


class AncestryRuleTests(unittest.TestCase):
    def attribute(self, obs, jobs, states=None):
        states = states or {}
        with mock.patch.object(winproc, "exit_state", lambda i: states.get(i.pid, "exited")):
            return runner.attribute_by_ancestry(obs, jobs)

    def assertRejected(self, result, fragment):
        self.assertFalse(result["ok"], result)
        self.assertIn(fragment, result["reason"])

    def test_parent_in_same_snapshot_created_earlier_and_a_member_attributes(self):
        result = self.attribute(observation(ancestors=[link(800, 4000, 700)]), [FakeJob({(800, 4000)})])
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["route"], "ancestry-snapshot")
        self.assertEqual(result["member"]["pid"], 800)
        self.assertEqual(result["job"], 0)
        self.assertEqual([l["pid"] for l in result["links"]], [800])

    def test_chain_through_an_exited_unrecorded_ancestor_reaches_a_member(self):
        obs = observation(ancestors=[link(800, 4000, 700), link(700, 3000, 600)])
        result = self.attribute(obs, [FakeJob({(700, 3000)})], states={800: "exited"})
        self.assertTrue(result["ok"], result)
        self.assertEqual([l["pid"] for l in result["links"]], [800, 700])

    def test_pid_only_match_is_rejected(self):
        result = self.attribute(observation(ancestors=[link(800, 4000, 0)]), [FakeJob({(800, 3999)})])
        self.assertRejected(result, "without reaching")

    def test_equal_creation_times_are_rejected(self):
        self.assertRejected(self.attribute(observation(ancestors=[link(800, 5000, 700)]), [FakeJob({(800, 5000)})]),
                            "equal creation times")

    def test_parent_pid_reused_by_a_newer_process_is_rejected_even_if_the_newer_process_is_a_member(self):
        result = self.attribute(observation(ancestors=[link(800, 6000, 700)]), [FakeJob({(800, 6000)})])
        self.assertRejected(result, "created after the child")

    def test_cyclic_ancestry_is_rejected(self):
        obs = observation(ancestors=[link(800, 4000, 700), link(700, 3000, 800), {"pid": 800, "cycle": True}])
        self.assertRejected(self.attribute(obs, [FakeJob()], states={800: "exited", 700: "exited"}), "cyclic")

    def test_chain_inconsistent_with_parent_pid_is_rejected(self):
        self.assertRejected(self.attribute(observation(ancestors=[link(801, 4000, 700)]), [FakeJob({(801, 4000)})]),
                            "inconsistent")

    def test_missing_or_self_parent_is_rejected(self):
        self.assertRejected(self.attribute(observation(ppid=0), [FakeJob()]), "no valid parent")
        self.assertRejected(self.attribute(observation(ppid=900, ancestors=[link(900, 4000, 1)]), [FakeJob()]),
                            "no valid parent")
        self.assertRejected(self.attribute(dict(observation(), ancestors="x"), [FakeJob()]), "no ancestor chain")
        self.assertRejected(self.attribute(observation(ancestors=[]), [FakeJob()]), "no ancestor chain")

    def test_absent_parent_with_retained_lifetime_covering_the_child_attributes(self):
        job = FakeJob({(800, 4000)}, retained=[{"pid": 800, "created": 4000, "exit": 7000}])
        result = self.attribute(observation(ancestors=[{"pid": 800, "absent": True}]), [job])
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["route"], "ancestry-retained")

    def test_absent_parent_whose_lifetime_does_not_cover_the_child_is_rejected(self):
        for life in ({"created": 4000, "exit": 4500}, {"created": 4000, "exit": 5000}, {"created": 5000, "exit": 9000},
                     {"created": 4000, "exit": 0}):
            job = FakeJob({(800, life["created"])}, retained=[dict(life, pid=800)])
            self.assertRejected(self.attribute(observation(ancestors=[{"pid": 800, "absent": True}]), [job]),
                                "no retained identity covers")

    def test_ambiguous_retained_lifetimes_are_rejected(self):
        jobs = [FakeJob({(800, 4000)}, retained=[{"pid": 800, "created": 4000, "exit": 7000}]),
                FakeJob({(800, 3000)}, retained=[{"pid": 800, "created": 3000, "exit": 8000}])]
        self.assertRejected(self.attribute(observation(ancestors=[{"pid": 800, "absent": True}]), jobs), "ambiguous")

    def test_job_allowing_breakaway_makes_ancestry_ambiguous(self):
        result = self.attribute(observation(ancestors=[link(800, 4000, 700)]), [FakeJob({(800, 4000)}, breakaway=True)])
        self.assertRejected(result, "breakaway")

    def test_live_or_unknown_unverified_ancestor_is_rejected(self):
        obs = observation(ancestors=[link(800, 4000, 700), link(700, 3000, 600)])
        for state in ("running", "unknown"):
            self.assertRejected(self.attribute(obs, [FakeJob({(700, 3000)})], states={800: state}),
                                "not a verified Job member")

    def test_unknown_ancestor_creation_time_is_rejected(self):
        self.assertRejected(self.attribute(observation(ancestors=[link(800, 0, 700)]), [FakeJob({(800, 0)})]),
                            "creation time unknown")

    def classify_with(self, obs, jobs, roots=("C:\\owned",)):
        with mock.patch.object(winproc, "exit_state", lambda i: "exited"):
            return runner.classify_observation(obs, jobs, list(roots), ancestry=True)

    def test_known_image_outside_owned_roots_is_never_owned_by_ancestry(self):
        # review r5 B1: an ancestry-valid chain must not clear a process whose image is known to lie outside the owned
        # roots (e.g. the installed production updater started from a Job member); the direct-member path rejects it
        obs = dict(observation(ancestors=[link(800, 4000, 700)]),
                   image="C:\\Users\\x\\AppData\\Local\\CadenceStudio\\CadenceStudio.Updater.exe")
        result = self.classify_with(obs, [FakeJob({(800, 4000)})])
        self.assertEqual(result["verdict"], "production", result)
        self.assertIn("outside the owned roots", result["reason"])

    def test_known_image_under_owned_roots_or_unknown_image_may_be_owned_by_ancestry(self):
        for image in ("", "C:\\owned\\fixture\\x.exe"):
            obs = dict(observation(ancestors=[link(800, 4000, 700)]), image=image)
            result = self.classify_with(obs, [FakeJob({(800, 4000)})])
            self.assertEqual(result["verdict"], "owned", (image, result))

    def test_chain_ending_without_a_member_or_too_deep_is_rejected(self):
        chain = [link(800 - i, 4000 - i, 799 - i) for i in range(20)]
        self.assertRejected(self.attribute(observation(ancestors=chain), [FakeJob()]), "deeper than")
        self.assertRejected(self.attribute(observation(ancestors=[link(800, 4000, 700), {"pid": 700, "absent": True}]),
                                           [FakeJob()]), "no retained identity covers")


class ForgetfulJob(winproc.Job):
    """A Job whose port and poll records for the named image, or for any image unreadable at that moment, are lost
    (R2: the runner never recorded the process). Spawned roots are still recorded."""
    forget = ""

    def _admit(self, pid, source):
        identity, problem = super()._admit(pid, source)
        if identity is not None and source != "spawn" and (
                not identity.image or Path(identity.image).name.lower() == self.forget.lower()):
            self._forget(identity)
            return None, "dropped by self-test (lost record)"
        return identity, problem


class R2Fixture(TempDirTestCase):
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
        self.owned_roots = [str(self.owned_root)]
        job_class = type("Forgetful", (ForgetfulJob,), {"forget": self.name})
        self.job = self.enterContext(job_class())

    def released_descendant(self, job=None):
        """A Job member spawns a production-named child, which exits; its creator closes the last handle. Returns
        (snapshot captured while the child ran, child pid). The creator stays alive."""
        image, env = renamed_python(self.owned_root, self.name)
        files = {k: self.tmp / f"{k}-{uuid.uuid4().hex[:6]}" for k in ("pid", "go", "done")}
        child_code = f"import os, time\nwhile not os.path.exists({str(files['go'])!r}): time.sleep(0.02)\n"
        code = ("import os, subprocess, time\n"
                f"c = subprocess.Popen([{str(image)!r}, '-c', {child_code!r}], creationflags=0x08000000)\n"
                f"open({str(files['pid'])!r}, 'w').write(str(c.pid))\n"
                "c.wait(); c._handle.Close()\n"
                f"open({str(files['done'])!r}, 'w').write('x')\n"
                "time.sleep(60)\n")
        (job or self.job).spawn([PY, "-c", code], cwd=self.tmp, env=env, stdout_path=self.tmp / "i.out",
                                stderr_path=self.tmp / "i.err")
        pid = int(wait_for(lambda: files["pid"].is_file() and files["pid"].read_text() or None))
        snapshot = wait_for(lambda: (lambda s: s if pid in s else None)(winproc.system_snapshot()))
        files["go"].write_text("go")
        wait_for(lambda: files["done"].is_file())
        wait_for(lambda: winproc.observe(pid)["error"] == winproc.ERROR_INVALID_PARAMETER
                 or winproc.observe(pid)["created"] not in (0, snapshot[pid].created))
        return snapshot, pid

    def observe_from(self, snapshot, pid):
        with mock.patch.object(winproc, "system_snapshot", return_value=snapshot):
            found = [o for o in self.target.processes(self.owned_roots, use_snapshot=True) if o["pid"] == pid]
        self.assertEqual(len(found), 1, found)
        return found[0]

    def classify(self, obs, ancestry=True, jobs=None):
        return runner.classify_observation(obs, [self.job] if jobs is None else jobs, self.owned_roots,
                                           ancestry=ancestry)


class R2ObservationTests(R2Fixture):
    def test_released_process_keeps_its_snapshot_identity_and_parent_chain(self):
        snapshot, pid = self.released_descendant()
        obs = self.observe_from(snapshot, pid)
        self.assertEqual((obs["created"], obs["state"], obs["image"]), (snapshot[pid].created, "exited", ""))
        self.assertEqual(obs["identitySource"], "snapshot")
        self.assertEqual(obs["ppid"], snapshot[pid].parent_pid)
        self.assertEqual(obs["ancestors"][0]["pid"], snapshot[pid].parent_pid)
        self.assertEqual(obs["ancestors"][0]["created"], snapshot[snapshot[pid].parent_pid].created)
        self.assertIn("could not be opened", obs["reason"])

    def test_pid_now_naming_another_process_is_reported_exited_with_the_enumerated_identity(self):
        snapshot = winproc.system_snapshot()
        me = snapshot[os.getpid()]
        stale = dict(snapshot)
        stale[os.getpid()] = me._replace(created=me.created - 10, name=self.name)  # enumerated: an older holder
        obs = self.observe_from(stale, os.getpid())
        self.assertEqual((obs["created"], obs["state"], obs["image"]), (me.created - 10, "exited", ""))
        self.assertIn("different process", obs["reason"])

    def test_malformed_snapshot_falls_back_to_toolhelp_enumeration(self):
        image, env = renamed_python(self.tmp / "elsewhere", self.name)
        proc = subprocess.Popen([str(image), "-c", "import time; time.sleep(30)"], env=env,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        self.addCleanup(proc.wait)
        self.addCleanup(proc.kill)
        wait_for(lambda: any(e.pid == proc.pid for e in winproc.list_processes()))
        with mock.patch.object(winproc, "system_snapshot", side_effect=winproc.SnapshotError("name outside")):
            found = [o for o in self.target.processes(self.owned_roots, use_snapshot=True) if o["pid"] == proc.pid]
        self.assertEqual(found[0]["identitySource"], "toolhelp")
        self.assertIn("name outside", found[0]["snapshotError"])
        self.assertNotIn("ancestors", found[0])

    def test_ancestor_chain_records_absent_and_cyclic_parents_without_judging_them(self):
        snap = {10: winproc.SnapshotEntry(10, 11, 50, "c.exe"), 11: winproc.SnapshotEntry(11, 12, 40, "b.exe"),
                12: winproc.SnapshotEntry(12, 11, 30, "a.exe"), 20: winproc.SnapshotEntry(20, 99, 50, "d.exe")}
        self.assertEqual(winproc.ancestry_chain(snap, snap[20]), [{"pid": 99, "absent": True}])
        chain = winproc.ancestry_chain(snap, snap[10])
        self.assertEqual([l.get("pid") for l in chain], [11, 12, 11])
        self.assertTrue(chain[-1]["cycle"])


class R2ClassificationTests(R2Fixture):
    def test_r2_released_unrecorded_descendant_is_owned_by_ancestry(self):
        snapshot, pid = self.released_descendant()
        obs = self.observe_from(snapshot, pid)
        result = self.classify(obs)
        self.assertEqual(result["verdict"], "owned", result)
        self.assertEqual(result["ancestry"]["route"], "ancestry-snapshot")
        self.assertIn("exit positively established", result["reason"])
        self.assertEqual(result["observation"], obs)

    def test_r2_without_validated_snapshots_stays_production(self):
        snapshot, pid = self.released_descendant()
        obs = self.observe_from(snapshot, pid)
        self.assertEqual(self.classify(obs, ancestry=False)["verdict"], "production")
        toolhelp = dict(obs, identitySource="toolhelp")
        self.assertEqual(self.classify(toolhelp)["verdict"], "production")

    def test_released_foreign_process_stays_production(self):
        image, env = renamed_python(self.owned_root, self.name)
        proc = subprocess.Popen([str(image), "-c", "import time; time.sleep(1.0)"], env=env,
                                creationflags=subprocess.CREATE_NO_WINDOW)  # a child of this test, not of the Job
        snapshot = wait_for(lambda: (lambda s: s if proc.pid in s else None)(winproc.system_snapshot()))
        proc.wait()
        proc._handle.Close()
        obs = self.observe_from(snapshot, proc.pid)
        result = self.classify(obs)
        self.assertEqual(result["verdict"], "production", result)
        self.assertIn("ancestry rejected", result["reason"])

    def test_live_unrecorded_descendant_is_never_owned_by_ancestry(self):
        image, env = renamed_python(self.owned_root, self.name)
        pid_file = self.tmp / "live.pid"
        code = (f"import subprocess, time; c = subprocess.Popen([{str(image)!r}, '-c', 'import time; time.sleep(60)'],"
                f" creationflags=0x08000000); open({str(pid_file)!r}, 'w').write(str(c.pid)); time.sleep(60)")
        self.job.spawn([PY, "-c", code], cwd=self.tmp, env=env, stdout_path=self.tmp / "l.out",
                       stderr_path=self.tmp / "l.err")
        pid = int(wait_for(lambda: pid_file.is_file() and pid_file.read_text() or None))
        snapshot = wait_for(lambda: (lambda s: s if pid in s else None)(winproc.system_snapshot()))
        with mock.patch.object(winproc, "_QueryFullProcessImageNameW", return_value=0):
            obs = self.observe_from(snapshot, pid)
            result = self.classify(obs)  # its records are lost: only direct verification could own it
        self.assertEqual(result["verdict"], "production", result)
        self.assertIn("running", result["reason"])

    def test_unknown_exit_state_is_never_owned_by_ancestry(self):
        snapshot, pid = self.released_descendant()
        obs = self.observe_from(snapshot, pid)
        with mock.patch.object(winproc, "exit_state", return_value="unknown"):
            result = self.classify(obs)
        self.assertEqual(result["verdict"], "production", result)
        self.assertIn("unknown", result["reason"])

    def test_accounting_deficit_never_clears_an_unowned_observation(self):
        snapshot, pid = self.released_descendant()
        evidence = self.job.evidence()
        self.assertGreater(evidence["totalProcesses"], evidence["recordedIdentities"])  # lost records are visible
        obs = dict(self.observe_from(snapshot, pid), ancestors=[{"pid": snapshot[pid].parent_pid, "absent": True}])
        self.assertEqual(self.classify(obs)["verdict"], "production")


class BurstChildren:
    """A Job member that starts ``n`` short-lived children (renamed interpreter copies) and closes every handle at
    once. Ground truth per child comes from the creator's own handle, one file per child."""

    @staticmethod
    def code(image, truth_dir, n, gate=None):
        return ("import ctypes, ctypes.wintypes as W, os, subprocess, time\n"
                "k = ctypes.WinDLL('kernel32')\n"
                "k.GetProcessTimes.argtypes = [W.HANDLE] + [ctypes.POINTER(W.FILETIME)] * 4\n"
                f"for i in range({n}):\n"
                f"    c = subprocess.Popen([{str(image)!r}, '-c', 'pass'], creationflags=0x08000000)\n"
                "    t = [W.FILETIME() for _ in range(4)]\n"
                "    k.GetProcessTimes(int(c._handle), *[ctypes.byref(x) for x in t])\n"
                "    created = (t[0].dwHighDateTime << 32) | t[0].dwLowDateTime\n"
                f"    open(os.path.join({str(truth_dir)!r}, f'{{c.pid}}-{{created}}'), 'x').write('')\n"
                "    c.wait(); c._handle.Close()\n"
                f"open(os.path.join({str(truth_dir)!r}, 'DONE'), 'x').write('')\n")


class JobEvidenceTests(TempDirTestCase):
    def burst(self, job, n=8):
        image, env = renamed_python(self.tmp / "burst", f"q1-burst-{uuid.uuid4().hex[:6]}.exe")
        truth = self.tmp / f"truth-{uuid.uuid4().hex[:6]}"
        truth.mkdir()
        root = job.spawn([PY, "-c", BurstChildren.code(image, truth, n)], cwd=self.tmp, env=env,
                         stdout_path=self.tmp / "b.out", stderr_path=self.tmp / "b.err")
        wait_for(lambda: (truth / "DONE").is_file(), timeout=60)
        self.assertEqual(root.wait(30), 0)
        wait_for(job.all_exited)
        ids = {tuple(int(x) for x in f.name.split("-")) for f in truth.iterdir() if f.name != "DONE"}
        self.assertEqual(len(ids), n)
        return ids, image.name.lower()

    def test_records_are_verified_identities_with_retained_handles_and_lifetimes(self):
        with winproc.Job() as job:
            truth, image = self.burst(job)
            ev = job.evidence()
            recorded = {(i.pid, i.created): i for i in job.ever_owned()}
            for key, identity in recorded.items():
                if Path(identity.image).name.lower() == image:
                    self.assertIn(key, truth)  # no PID-only or mismatched identity is ever recorded
            for pid, created in truth & set(recorded):
                (life,) = [l for l in job.retained_lifetimes(pid) if l["created"] == created]
                self.assertGreater(life["exit"], created)
            self.assertEqual(ev["retainedHandles"], ev["recordedIdentities"])
            self.assertGreaterEqual(ev["totalProcesses"], len(truth) + 1)
            self.assertGreaterEqual(ev["port"]["newMessages"], 1)
            self.assertEqual(ev["unrecordedByAccounting"], ev["totalProcesses"] - ev["recordedIdentities"])
            self.assertFalse(job.breakaway_allowed())

    def test_delayed_consumer_never_records_released_or_unverified_identities(self):
        class Delayed(winproc.Job):
            def __init__(self):
                self._consumer_gate_initially_open = False
                super().__init__()
        with Delayed() as job:
            truth, image = self.burst(job)
            job._consumer_gate.set()
            wait_for(lambda: job.evidence()["port"]["newMessages"] >= len(truth))
            time.sleep(0.3)
            ev = job.evidence()
            failures = sum(ev["port"]["openFailed"].values()) + ev["port"]["unverified"]
            self.assertGreaterEqual(failures, 1, ev)
            for key, identity in {(i.pid, i.created): i for i in job.ever_owned()}.items():
                if Path(identity.image).name.lower() == image:
                    self.assertIn(key, truth)

    def test_duplicated_and_unverified_notifications(self):
        with winproc.Job() as job:
            image, env = renamed_python(self.tmp / "live", f"q1-live-{uuid.uuid4().hex[:6]}.exe")
            proc = job.spawn([str(image), "-c", "import time; time.sleep(30)"], cwd=self.tmp, env=env,
                             stdout_path=self.tmp / "d.out", stderr_path=self.tmp / "d.err")
            wait_for(lambda: job.evidence()["port"]["newMessages"] >= 1)
            before = job.evidence()
            for pid in (proc.pid, proc.pid, os.getpid()):  # a repeated member and a PID outside the Job
                job._post(winproc.JOB_OBJECT_MSG_NEW_PROCESS, pid)
            wait_for(lambda: job.evidence()["port"]["newMessages"] >= before["port"]["newMessages"] + 3)
            ev = job.evidence()
            self.assertGreaterEqual(ev["port"]["duplicateMessages"], 2)
            self.assertEqual(ev["port"]["unverified"], before["port"]["unverified"] + 1)
            self.assertNotIn(os.getpid(), [i.pid for i in job.ever_owned()])
            self.assertEqual(len([i for i in job.ever_owned() if i.pid == proc.pid]), 1)

    def test_missing_notifications_leave_a_visible_accounting_deficit(self):
        class Deaf(winproc.Job):
            def _on_message(self, message, pid):
                self._count("droppedBySelfTest")
        with Deaf() as job:
            truth, _ = self.burst(job, n=4)
            ev = job.evidence()
            self.assertGreaterEqual(ev["unrecordedByAccounting"], 1, ev)
            self.assertEqual(ev["port"]["newMessages"], 0)

    def test_handle_acquisition_failure_is_counted_and_reported_unidentifiable(self):
        with winproc.Job() as job:
            image, env = renamed_python(self.tmp / "live", f"q1-live-{uuid.uuid4().hex[:6]}.exe")
            job.spawn([str(image), "-c", "import time; time.sleep(30)"], cwd=self.tmp, env=env,
                      stdout_path=self.tmp / "h.out", stderr_path=self.tmp / "h.err")
            with mock.patch.object(winproc, "_OpenProcess", return_value=None):
                for identity in job.ever_owned():
                    job._forget(identity)
                live = job.live_identities()
            self.assertTrue(live and all(i.created == 0 for i in live), live)
            self.assertGreaterEqual(sum(job.evidence()["poll"]["openFailed"].values()), 1)
            self.assertEqual(job.ever_owned(), [])

    def test_release_closes_every_retained_handle_and_the_port(self):
        def one_job():
            job = winproc.Job()
            try:
                self.burst(job, n=6)
                held = job.evidence()["retainedHandles"]
                self.assertGreaterEqual(held, 1)  # at least the root; capture of short-lived children is not assumed
                self.assertGreaterEqual(handle_count(), held)
            finally:
                job.close()
            report = job.release()  # idempotent
            self.assertEqual((report["retainedHandles"], report["handlesReleased"]), (0, held))
            self.assertTrue(report["consumerStopped"] and report["portClosed"])
            return handle_count()

        one_job()  # one-time interpreter allocations
        after = [one_job() for _ in range(3)]
        self.assertEqual(len(set(after)), 1, after)  # no growth per Job: nothing retained survives release

    def test_consumer_failure_during_shutdown_still_releases_everything(self):
        class Broken(winproc.Job):
            def _on_message(self, message, pid):
                raise RuntimeError("consumer failed")
        job = Broken()
        image, env = renamed_python(self.tmp / "live", f"q1-live-{uuid.uuid4().hex[:6]}.exe")
        proc = job.spawn([str(image), "-c", "pass"], cwd=self.tmp, env=env, stdout_path=self.tmp / "c.out",
                         stderr_path=self.tmp / "c.err")
        proc.wait(30)
        wait_for(lambda: job.evidence()["consumer"]["error"])
        report = job.release()
        job.close()
        self.assertIn("consumer failed", report["consumerError"])
        self.assertEqual(report["retainedHandles"], 0)
        self.assertTrue(report["portClosed"])

    def test_stuck_consumer_does_not_prevent_release(self):
        class Stuck(winproc.Job):
            def _on_message(self, message, pid):
                time.sleep(3)
        job = Stuck()
        image, env = renamed_python(self.tmp / "live", f"q1-live-{uuid.uuid4().hex[:6]}.exe")
        job.spawn([str(image), "-c", "pass"], cwd=self.tmp, env=env, stdout_path=self.tmp / "s.out",
                  stderr_path=self.tmp / "s.err").wait(30)
        time.sleep(0.3)
        report = job.release(timeout=0.5)
        job.close()
        self.assertFalse(report["consumerStopped"])
        self.assertEqual(report["retainedHandles"], 0)
        self.assertTrue(report["portClosed"])
        time.sleep(3.5)  # the consumer finishes against a released Job without failing
        self.assertIsNone(job.evidence()["consumer"]["error"])

    def test_breakaway_permitting_job_is_detected(self):
        class Permissive(winproc.Job):
            limit_flags = winproc.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | winproc.JOB_OBJECT_LIMIT_BREAKAWAY_OK
        with Permissive() as job:
            self.assertTrue(job.breakaway_allowed())


if __name__ == "__main__":
    unittest.main()
