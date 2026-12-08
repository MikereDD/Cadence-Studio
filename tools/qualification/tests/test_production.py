"""Read-only production inventory, quick checks and comparisons (exercised on synthetic production roots only)."""
import hashlib
import json
import os
import subprocess
import unittest
from pathlib import Path

from tools.qualification.tests.support import TempDirTestCase, renamed_python, write_json
from tools.qualification import production, winproc


def junction(link, target):
    subprocess.run(["cmd", "/c", "mklink", "/J", str(link), str(target)], check=True, capture_output=True,
                   creationflags=subprocess.CREATE_NO_WINDOW)


def tree_fingerprint(root):
    """Names, sizes and content hashes of everything under root without following reparse points."""
    result = {}
    for current, dirs, files in os.walk(root, followlinks=False):
        for name in dirs:
            p = os.path.join(current, name)
            result[os.path.relpath(p, root)] = ("dir", os.lstat(p).st_mtime_ns)
        for name in files:
            p = os.path.join(current, name)
            result[os.path.relpath(p, root)] = ("file", hashlib.sha256(Path(p).read_bytes()).hexdigest(),
                                                os.lstat(p).st_mtime_ns)
    return result


class SyntheticProductionTestCase(TempDirTestCase):
    def setUp(self):
        super().setUp()
        self.root = self.tmp / "synthetic-production"
        self.root.mkdir()
        (self.root / production.SYNTHETIC_MARKER).write_text("synthetic\n", encoding="utf-8")
        prof = self.root / "profile"
        (prof / "updates" / "tx1" / "staged").mkdir(parents=True)
        (prof / "updates" / "tx1" / "staged" / "a.bin").write_bytes(b"alpha")
        (prof / "updates" / "tx2").mkdir()
        (prof / "update-trust").mkdir()
        (prof / "update-trust" / "state.json").write_text("{}", encoding="utf-8")
        (prof / "session.json").write_text('{"x":1}', encoding="utf-8")
        (prof / "library").mkdir()
        (prof / "library" / "db.sqlite").write_bytes(b"db")
        self.outside = self.tmp / "junction-target"
        self.outside.mkdir()
        (self.outside / "sentinel.txt").write_text("must never be inventoried", encoding="utf-8")
        junction(prof / "updates" / "tx2" / "extracted", self.outside)
        inst = self.root / "installed"
        inst.mkdir()
        (inst / "CadenceStudio.exe").write_bytes(b"MZ")
        write_json(self.root / "run-value.json", {"value": None})
        self.target = production.ProductionTarget.synthetic(self.root)


class TargetTests(SyntheticProductionTestCase):
    def test_synthetic_target_requires_marker(self):
        bare = self.tmp / "bare"
        bare.mkdir()
        with self.assertRaises(production.ProductionError) as ctx:
            production.ProductionTarget.synthetic(bare)
        self.assertIn("marker", str(ctx.exception))

    def test_synthetic_target_may_not_overlap_real_production(self):
        real = production.ProductionTarget.real()
        for candidate in (real.profile / "selftest", real.installed, real.profile.parent):
            with self.assertRaises(production.ProductionError) as ctx:
                production.ProductionTarget.synthetic(candidate)
            self.assertIn("real production", str(ctx.exception))

    def test_real_target_uses_known_folder_paths(self):
        real = production.ProductionTarget.real()
        local = production.known_local_appdata()
        self.assertEqual(real.mode, "real")
        self.assertEqual(real.profile, Path(local) / "CadenceStudio")
        self.assertEqual(real.installed, Path(local) / "Programs" / "Cadence Studio")
        self.assertIn(real.profile, real.protected_roots().no_overlap)


class InventoryTests(SyntheticProductionTestCase):
    def test_inventory_records_files_dirs_and_reparse_identity_without_traversal(self):
        inv = production.inventory(self.target)
        prof = inv["roots"]["profile"]
        self.assertIn(os.path.join("updates", "tx1", "staged", "a.bin"), prof["files"])
        self.assertEqual(prof["files"][os.path.join("updates", "tx1", "staged", "a.bin")]["sha256"],
                         hashlib.sha256(b"alpha").hexdigest())
        rel = os.path.join("updates", "tx2", "extracted")
        self.assertIn(rel, prof["reparse"])
        self.assertIn(str(self.outside), prof["reparse"][rel]["target"])
        self.assertEqual(prof["reparse"][rel]["tag"], "0xa0000003")
        self.assertFalse(any("sentinel" in k for k in prof["files"]))
        self.assertEqual(inv["summary"]["profile"]["reparse"], 1)
        self.assertEqual(inv["mode"], "synthetic")

    def test_inventory_does_not_modify_production_or_junction_targets(self):
        before = (tree_fingerprint(self.root), tree_fingerprint(self.outside))
        production.inventory(self.target)
        production.quick_check(self.target, production.inventory(self.target))
        self.assertEqual((tree_fingerprint(self.root), tree_fingerprint(self.outside)), before)

    def test_identical_inventories_compare_identical(self):
        a = production.inventory(self.target)
        b = production.inventory(self.target)
        self.assertTrue(production.compare_inventories(a, b)["identical"])


class QuickCheckTests(SyntheticProductionTestCase):
    def setUp(self):
        super().setUp()
        self.baseline = production.inventory(self.target)
        self.prof = self.root / "profile"

    def assertDrift(self, reason_key):
        result = production.quick_check(self.target, self.baseline)
        self.assertFalse(result["unchanged"], result)
        self.assertIn(reason_key, result["problems"], result["problems"])
        return result

    def test_unchanged_production_passes(self):
        result = production.quick_check(self.target, self.baseline)
        self.assertTrue(result["unchanged"], result["problems"])

    def test_added_update_folder_detected(self):
        (self.prof / "updates" / "tx3").mkdir()
        self.assertDrift("updates")

    def test_same_size_content_change_detected(self):
        (self.prof / "updates" / "tx1" / "staged" / "a.bin").write_bytes(b"ALPHA")
        self.assertDrift("updates")

    def test_removed_update_folder_detected(self):
        (self.prof / "updates" / "tx1" / "staged" / "a.bin").unlink()
        (self.prof / "updates" / "tx1" / "staged").rmdir()
        self.assertDrift("updates")

    def test_trust_state_write_detected(self):
        (self.prof / "update-trust" / "state.json").write_text('{"trusted":1}', encoding="utf-8")
        self.assertDrift("update-trust")

    def test_new_top_level_entry_detected(self):
        (self.prof / "new-folder").mkdir()
        self.assertDrift("topLevel")

    def test_top_level_file_change_detected(self):
        (self.prof / "session.json").write_text('{"x":2}', encoding="utf-8")
        self.assertDrift("topLevel")

    def test_retargeted_junction_detected(self):
        link = self.prof / "updates" / "tx2" / "extracted"
        os.rmdir(link)
        other = self.tmp / "other-target"
        other.mkdir()
        junction(link, other)
        self.assertDrift("reparse")

    def test_new_reparse_point_detected(self):
        junction(self.prof / "updates" / "tx1" / "extracted", self.outside)
        self.assertDrift("updates")

    def test_run_value_change_detected(self):
        write_json(self.root / "run-value.json", {"value": "C:\\evil.exe"})
        self.assertDrift("runValue")

    def test_production_process_detected_unless_under_owned_root(self):
        # A uniquely named interpreter copy stands in for a production process (no real Cadence process is touched).
        import uuid
        name = f"q1-synthetic-prod-{uuid.uuid4().hex[:8]}.exe"
        bindir = self.tmp / "bin"
        image, env = renamed_python(bindir, name)
        write_json(self.root / "process-names.json", [name])
        with winproc.Job() as job:
            job.spawn([str(image), "-c", "import time; time.sleep(30)"], cwd=self.tmp, env=env,
                      stdout_path=self.tmp / "p.out", stderr_path=self.tmp / "p.err")
            result = self.assertDrift("processes")
            self.assertEqual([Path(p["image"]).name for p in result["processes"]], [name])
            result = production.quick_check(self.target, self.baseline, owned_roots=[str(bindir)])
            self.assertTrue(result["unchanged"], result["problems"])
            job.terminate()
            while not job.is_empty():
                pass

    def test_missing_profile_is_drift_not_creation(self):
        target = production.ProductionTarget.synthetic(self.root)
        baseline = production.inventory(target)
        os.rename(self.prof, self.root / "moved")
        result = production.quick_check(target, baseline)
        self.assertFalse(result["unchanged"])
        self.assertFalse((self.root / "profile").exists())


class CompareTests(SyntheticProductionTestCase):
    def test_installed_change_detected_by_full_comparison(self):
        a = production.inventory(self.target)
        (self.root / "installed" / "extra.dll").write_bytes(b"x")
        b = production.inventory(self.target)
        result = production.compare_inventories(a, b)
        self.assertFalse(result["identical"])
        self.assertEqual(result["roots"]["installed"]["files"]["added"], ["extra.dll"])

    def test_library_change_detected_by_full_comparison(self):
        a = production.inventory(self.target)
        (self.root / "profile" / "library" / "db.sqlite").write_bytes(b"DB")
        b = production.inventory(self.target)
        self.assertFalse(production.compare_inventories(a, b)["identical"])

    def test_walk_errors_are_not_identical(self):
        a = production.inventory(self.target)
        b = json.loads(json.dumps(a))
        b["roots"]["profile"]["errors"] = [["x", "denied"]]
        self.assertFalse(production.compare_inventories(a, b)["identical"])


if __name__ == "__main__":
    unittest.main()
