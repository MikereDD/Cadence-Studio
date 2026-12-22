"""Registry: required membership, gate, result formats, reference counts and their approved history."""
import copy
import unittest
from pathlib import Path

from tools.qualification.tests.support import REPO, TempDirTestCase, load_repo_registry_dict, write_json
from tools.qualification import registry


def synthetic_registry():
    return {
        "schema": 1,
        "gate": "Gate.Tests",
        "discovery": {"dotnet-console": "tests/*.Tests/*.csproj", "node": "tests/*/*.test.cjs",
                      "python-unittest": "tests/*/test_*.py"},
        "solutionBuilds": {"solution": "Synthetic.sln", "configurations": ["Release"]},
        "suiteConfiguration": "Release",
        "timeoutSeconds": 30,
        "productionChecksAfter": ["Gate.Tests"],
        "suites": [
            {"id": "Gate.Tests", "kind": "dotnet-console", "path": "tests/Gate.Tests/Gate.Tests.csproj",
             "result": "pass-markers", "reference": 3},
            {"id": "Other.Tests", "kind": "dotnet-console", "path": "tests/Other.Tests/Other.Tests.csproj",
             "result": "pass-markers", "reference": 2},
            {"id": "bridge.test.cjs", "kind": "node", "path": "tests/Other.Tests/bridge.test.cjs",
             "result": "pass-markers", "reference": 1},
            {"id": "Focus", "kind": "python-unittest", "path": "tests/Focus", "result": "unittest", "reference": 2},
        ],
        "referenceHistory": [
            {"date": "2026-12-07", "change": "initial", "reason": "synthetic", "approvedBy": "test",
             "values": {"Gate.Tests": 3, "Other.Tests": 2, "bridge.test.cjs": 1, "Focus": 2}},
        ],
    }


def make_tree(root, reg):
    for suite in reg["suites"]:
        path = Path(root) / suite["path"]
        if suite["kind"] == "python-unittest":
            path.mkdir(parents=True, exist_ok=True)
            (path / "test_x.py").write_text("", encoding="utf-8")
        else:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("", encoding="utf-8")


class RegistryValidationTests(TempDirTestCase):
    def load(self, value):
        path = self.tmp / "suites.json"
        write_json(path, value)
        return registry.load(path)

    def assertRejected(self, value, reason):
        with self.assertRaises(registry.RegistryError) as ctx:
            self.load(value)
        self.assertIn(reason, str(ctx.exception))

    def test_valid_synthetic_registry_loads_in_execution_order(self):
        reg = self.load(synthetic_registry())
        self.assertEqual([s.id for s in reg.suites], ["Gate.Tests", "Other.Tests", "bridge.test.cjs", "Focus"])
        self.assertEqual(reg.gate, "Gate.Tests")
        self.assertEqual(reg.suite("Focus").reference, 2)

    def test_duplicate_suite_id_rejected(self):
        value = synthetic_registry()
        value["suites"].append(dict(value["suites"][1]))
        self.assertRejected(value, "duplicate suite id")

    def test_duplicate_suite_path_rejected(self):
        value = synthetic_registry()
        value["suites"][1]["path"] = value["suites"][0]["path"]
        self.assertRejected(value, "duplicate suite path")

    def test_missing_gate_rejected(self):
        value = synthetic_registry()
        value["gate"] = "Nope.Tests"
        self.assertRejected(value, "gate")

    def test_gate_not_first_rejected(self):
        value = synthetic_registry()
        value["suites"][0], value["suites"][1] = value["suites"][1], value["suites"][0]
        self.assertRejected(value, "gate must be the first suite")

    def test_gate_must_be_a_console_suite(self):
        value = synthetic_registry()
        value["gate"] = "Focus"
        value["suites"].insert(0, value["suites"].pop())
        self.assertRejected(value, "gate must be a dotnet-console suite")

    def test_unknown_kind_and_result_format_rejected(self):
        value = synthetic_registry()
        value["suites"][1]["kind"] = "shell"
        self.assertRejected(value, "unknown kind")
        value = synthetic_registry()
        value["suites"][1]["result"] = "exit-code"
        self.assertRejected(value, "result format")

    def test_non_positive_reference_rejected(self):
        value = synthetic_registry()
        value["suites"][1]["reference"] = 0
        value["referenceHistory"][0]["values"]["Other.Tests"] = 0
        self.assertRejected(value, "reference must be a positive integer")

    def test_production_check_for_unknown_suite_rejected(self):
        value = synthetic_registry()
        value["productionChecksAfter"].append("Missing.Tests")
        self.assertRejected(value, "productionChecksAfter")

    def test_reference_without_history_entry_rejected(self):
        value = synthetic_registry()
        value["suites"][1]["reference"] = 5
        self.assertRejected(value, "not justified by referenceHistory")

    def test_reference_change_with_history_entry_accepted(self):
        value = synthetic_registry()
        value["suites"][1]["reference"] = 5
        value["referenceHistory"].append({"date": "2026-12-08", "change": "update", "suite": "Other.Tests",
                                          "from": 2, "to": 5, "reason": "three new checks",
                                          "approvedBy": "reviewer"})
        self.assertEqual(self.load(value).suite("Other.Tests").reference, 5)

    def test_history_entry_with_wrong_from_value_rejected(self):
        value = synthetic_registry()
        value["suites"][1]["reference"] = 5
        value["referenceHistory"].append({"date": "2026-12-08", "change": "update", "suite": "Other.Tests",
                                          "from": 4, "to": 5, "reason": "x", "approvedBy": "y"})
        self.assertRejected(value, "from")

    def test_history_entry_requires_reason_and_approver(self):
        value = synthetic_registry()
        value["suites"][1]["reference"] = 5
        value["referenceHistory"].append({"date": "2026-12-08", "change": "update", "suite": "Other.Tests",
                                          "from": 2, "to": 5})
        self.assertRejected(value, "reason")

    def test_added_suite_needs_history_entry(self):
        value = synthetic_registry()
        value["suites"].append({"id": "New.Tests", "kind": "dotnet-console", "path": "tests/New.Tests/New.Tests.csproj",
                                "result": "pass-markers", "reference": 4})
        self.assertRejected(value, "not justified by referenceHistory")
        value["referenceHistory"].append({"date": "2026-12-08", "change": "add", "suite": "New.Tests", "from": None,
                                          "to": 4, "reason": "new suite", "approvedBy": "reviewer"})
        self.assertEqual(self.load(value).suite("New.Tests").reference, 4)

    def test_removed_suite_needs_history_entry(self):
        value = synthetic_registry()
        value["suites"] = [s for s in value["suites"] if s["id"] != "Other.Tests"]
        self.assertRejected(value, "Other.Tests")
        value["referenceHistory"].append({"date": "2026-12-08", "change": "remove", "suite": "Other.Tests", "from": 2,
                                          "to": None, "reason": "merged", "approvedBy": "reviewer"})
        self.assertEqual(len(self.load(value).suites), 3)

    def test_unsafe_suite_path_rejected(self):
        for bad in ("../outside/X.csproj", "C:/abs/X.csproj", "tests\\..\\..\\X.csproj"):
            value = synthetic_registry()
            value["suites"][1]["path"] = bad
            self.assertRejected(value, "suite path")


class DiscoveryTests(TempDirTestCase):
    def setUp(self):
        super().setUp()
        self.value = synthetic_registry()
        write_json(self.tmp / "suites.json", self.value)
        self.reg = registry.load(self.tmp / "suites.json")
        self.src = self.tmp / "src"
        make_tree(self.src, self.value)

    def test_exact_membership_reconciles(self):
        rec = registry.reconcile(self.reg, self.src)
        self.assertTrue(rec.ok, rec)
        self.assertEqual(rec.unregistered, [])
        self.assertEqual(rec.missing, [])

    def test_new_suite_on_disk_is_reported_not_accepted(self):
        (self.src / "tests" / "Extra.Tests").mkdir()
        (self.src / "tests" / "Extra.Tests" / "Extra.Tests.csproj").write_text("", encoding="utf-8")
        rec = registry.reconcile(self.reg, self.src)
        self.assertFalse(rec.ok)
        self.assertEqual(rec.unregistered, ["tests/Extra.Tests/Extra.Tests.csproj"])

    def test_removed_suite_is_reported(self):
        (self.src / "tests" / "Other.Tests" / "Other.Tests.csproj").unlink()
        rec = registry.reconcile(self.reg, self.src)
        self.assertFalse(rec.ok)
        self.assertEqual(rec.missing, ["tests/Other.Tests/Other.Tests.csproj"])

    def test_renamed_suite_is_reported_as_missing_and_unregistered(self):
        old = self.src / "tests" / "Other.Tests"
        old.rename(self.src / "tests" / "Renamed.Tests")
        (self.src / "tests" / "Renamed.Tests" / "Other.Tests.csproj").rename(
            self.src / "tests" / "Renamed.Tests" / "Renamed.Tests.csproj")
        rec = registry.reconcile(self.reg, self.src)
        self.assertFalse(rec.ok)
        self.assertIn("tests/Other.Tests/Other.Tests.csproj", rec.missing)
        self.assertIn("tests/Renamed.Tests/Renamed.Tests.csproj", rec.unregistered)
        self.assertIn("tests/Other.Tests/bridge.test.cjs", rec.missing)

    def test_new_python_and_node_suites_are_discovered(self):
        (self.src / "tests" / "Extra").mkdir()
        (self.src / "tests" / "Extra" / "test_more.py").write_text("", encoding="utf-8")
        (self.src / "tests" / "Gate.Tests" / "new.test.cjs").write_text("", encoding="utf-8")
        rec = registry.reconcile(self.reg, self.src)
        self.assertEqual(sorted(rec.unregistered), ["tests/Extra", "tests/Gate.Tests/new.test.cjs"])


class CheckedInRegistryTests(unittest.TestCase):
    """Characterization of the checked-in registry against the TD-01 qualified matrix and this repository."""

    def setUp(self):
        self.reg = registry.load(Path(registry.__file__).with_name("suites.json"))

    def test_initial_reference_matches_td01_matrix(self):
        # The initial entry is history: later approved entries change the current references, never this one.
        initial = self.reg.raw["referenceHistory"][0]["values"]
        kinds = {s.id: s.kind for s in self.reg.suites}
        dotnet = [v for k, v in initial.items() if kinds[k] == "dotnet-console"]
        self.assertEqual(len(dotnet), 16)
        self.assertEqual(sum(dotnet), 1091)
        self.assertEqual(sum(v for k, v in initial.items() if kinds[k] == "node"), 56)
        self.assertEqual(initial["VisualizerFocus"], 19)

    def test_current_registry_keeps_every_initial_suite_and_never_lowers_a_reference(self):
        initial = self.reg.raw["referenceHistory"][0]["values"]
        self.assertEqual(len(self.reg.suites), 21)
        for suite, value in initial.items():
            self.assertGreaterEqual(self.reg.suite(suite).reference, value, suite)
        self.assertEqual(self.reg.suites[0].id, "CadenceStudio.UpdaterIsolation.Tests")
        self.assertEqual(self.reg.production_checks_after,
                         ["CadenceStudio.UpdaterIsolation.Tests", "CadenceStudio.Updater.Tests",
                          "CadenceStudio.SignedInstall.Tests"])

    def test_registry_matches_this_repository(self):
        rec = registry.reconcile(self.reg, REPO)
        self.assertTrue(rec.ok, rec)


if __name__ == "__main__":
    unittest.main()
