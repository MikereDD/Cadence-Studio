"""End-to-end runner behaviour on synthetic suites and a synthetic production root.

Every test builds a fresh synthetic source tree (with a manifest), a synthetic registry, a synthetic production root
and fresh output/fixture roots, then runs the real runner with stand-in `dotnet`/`node` tools. The actual production
profile is never modified; real Cadence suites are never executed here.
"""
import hashlib
import json
import os
import subprocess
import sys
import time
import unittest
from pathlib import Path
from unittest import mock

from tools.qualification.tests.support import FAKES, REPO, TempDirTestCase, register_cleanup, stop_synthetic_run, \
    renamed_python, \
    write_json
from tools.qualification import production, runner, watcher, winproc

PY = sys.executable
SUITES = [("Gate.Tests", "dotnet-console", 3), ("Other.Tests", "dotnet-console", 2),
          ("Third.Tests", "dotnet-console", 4), ("bridge.test.cjs", "node", 2), ("Focus", "python-unittest", 2)]


def wait_until(predicate, timeout=20.0):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if predicate():
            return True
        time.sleep(0.1)
    return predicate()


def ancestry(pid, stop_at):
    """PIDs from ``pid`` up to, but excluding, its ancestor ``stop_at`` (e.g. a watcher and its interpreter launcher)."""
    parents = {e.pid: e.parent_pid for e in winproc.list_processes()}
    chain = []
    while pid in parents and pid != stop_at and pid not in chain:
        chain.append(pid)
        pid = parents[pid]
    return chain


def descendants(pid, exclude=()):
    """Identities of the live descendants of ``pid`` (by parent PID), excluding the given PIDs and their subtrees."""
    entries = winproc.list_processes()
    found, frontier = [], {pid}
    while frontier:
        children = {e.pid for e in entries if e.parent_pid in frontier and e.pid not in exclude and e.pid != pid}
        children -= {i.pid for i in found}
        for child in children:
            identity = winproc.identify(child)
            if identity:
                found.append(identity)
        frontier = children
    return found


def write_manifest(source, manifest):
    lines = []
    for p in sorted(Path(source).rglob("*")):
        if p.is_file() and not any(part in ("bin", "obj") for part in p.relative_to(source).parts):
            lines.append(f"{hashlib.sha256(p.read_bytes()).hexdigest()}  {p.relative_to(source).as_posix()}")
    Path(manifest).write_text("\n".join(lines) + "\n", encoding="utf-8")


class SyntheticMatrix(TempDirTestCase):
    def setUp(self):
        super().setUp()
        self.source = self.tmp / "source"
        self.started_log = self.tmp / "started.log"
        os.environ["Q1_SELFTEST_STARTED_LOG"] = str(self.started_log)
        os.environ["Q1_SELFTEST_REPO"] = str(REPO)
        self.addCleanup(os.environ.pop, "Q1_SELFTEST_STARTED_LOG", None)
        self.reg = {
            "schema": 1, "gate": "Gate.Tests",
            "discovery": {"dotnet-console": "tests/*.Tests/*.csproj", "node": "tests/*/*.test.cjs",
                          "python-unittest": "tests/*/test_*.py"},
            "solutionBuilds": {"solution": "Synthetic.sln", "configurations": ["Release", "Debug"]},
            "suiteConfiguration": "Release", "timeoutSeconds": 8,
            "productionChecksAfter": ["Gate.Tests", "Third.Tests"],
            "suites": [], "referenceHistory": [{"date": "2026-12-07", "change": "initial", "reason": "synthetic",
                                               "approvedBy": "self-test", "values": {}}]}
        (self.source / "tests").mkdir(parents=True)
        (self.source / "Synthetic.sln").write_text("synthetic", encoding="utf-8")
        for sid, kind, ref in SUITES:
            if kind == "dotnet-console":
                path = f"tests/{sid}/{sid}.csproj"
                (self.source / "tests" / sid).mkdir(exist_ok=True)
                (self.source / path).write_text("<Project/>", encoding="utf-8")
                write_json(self.source / "tests" / sid / "behaviour.json", {"pass": ref})
            elif kind == "node":
                path = f"tests/Other.Tests/{sid}"
                (self.source / path).write_text("// synthetic", encoding="utf-8")
                write_json(self.source / (path + ".behaviour.json"), {"pass": ref})
            else:
                path = f"tests/{sid}"
                (self.source / path).mkdir()
                (self.source / path / "test_focus.py").write_text(
                    "import unittest\n\nclass T(unittest.TestCase):\n    def test_a(self):\n        pass\n\n"
                    "    def test_b(self):\n        pass\n", encoding="utf-8")
            result = "unittest" if kind == "python-unittest" else "pass-markers"
            self.reg["suites"].append({"id": sid, "kind": kind, "path": path, "result": result, "reference": ref})
            self.reg["referenceHistory"][0]["values"][sid] = ref
        self.prod = self.tmp / "synthetic-production"
        (self.prod / "profile" / "updates" / "tx1").mkdir(parents=True)
        (self.prod / "profile" / "updates" / "tx1" / "a.bin").write_bytes(b"a")
        (self.prod / "profile" / "session.json").write_text("{}", encoding="utf-8")
        (self.prod / "installed").mkdir()
        (self.prod / production.SYNTHETIC_MARKER).write_text("x", encoding="utf-8")
        write_json(self.prod / "run-value.json", {"value": None})
        self.work = self.tmp / "work"
        self.work.mkdir()
        self.output = self.work / "out"
        self.fixture = self.work / "fixture"
        self.watcher_command = None
        self.job_factory = winproc.Job
        # registered before any run starts; reads self.output at cleanup time (some tests replace it)
        register_cleanup(self, lambda: stop_synthetic_run(self.output))

    def behaviour(self, suite, **values):
        path = (self.source / "tests" / suite / "behaviour.json") if suite.endswith(".Tests") else \
            (self.source / "tests" / "Other.Tests" / (suite + ".behaviour.json"))
        current = json.loads(path.read_text(encoding="utf-8"))
        current.update(values)
        write_json(path, current)

    def run_matrix(self, freeze=True):
        write_json(self.tmp / "suites.json", self.reg)
        if freeze:
            write_manifest(self.source, self.tmp / "manifest.sha256")
        fake = str(FAKES / "fake_tool.py")
        cfg = runner.RunConfig(
            source=self.source, manifest=self.tmp / "manifest.sha256", registry=self.tmp / "suites.json",
            output=self.output, fixture=self.fixture, target=production.ProductionTarget.synthetic(self.prod),
            toolchain=runner.Toolchain(dotnet=[PY, fake, "dotnet"], node=[PY, fake, "node"], python=[PY]),
            timing=runner.Timing(watcher_interval=0.1, heartbeat=0.3, heartbeat_max_age=4.0, settle=0.3,
                                 ownership_grace=4.0, watcher_start_timeout=30.0, watcher_stop_timeout=20.0),
            watcher_command=self.watcher_command, job_factory=self.job_factory)
        return runner.run(cfg)

    def started(self):
        if not self.started_log.exists():
            return []
        return [line.split(" ", 1) for line in self.started_log.read_text(encoding="utf-8").splitlines()]

    def started_runs(self):
        return [name for kind, name in self.started() if kind == "run"]

    def summary(self):
        return json.loads((self.output / "summary.json").read_text(encoding="utf-8"))

    def assertStoppedAfter(self, result, last_suite, reason_fragment):
        self.assertEqual(result.verdict, "NOT-QUALIFIED", result)
        self.assertEqual(result.exit_code, runner.NOT_QUALIFIED)
        summary = self.summary()
        self.assertIsNotNone(summary["stopped"], "the run was not stopped")
        self.assertIn(reason_fragment, summary["stopped"])
        order = [s[0] for s in SUITES]
        executed = self.started_runs()
        expected = order[: order.index(last_suite) + 1] if last_suite else []
        self.assertEqual(executed, [n.replace(".csproj", "") for n in expected])
        return summary


class HappyPathTests(SyntheticMatrix):
    def test_all_suites_pass_in_registry_order_with_gate_first(self):
        result = self.run_matrix()
        self.assertEqual(result.verdict, "SELFTEST-QUALIFIED", self.summary().get("stopped"))
        self.assertEqual(result.exit_code, runner.QUALIFIED)
        self.assertEqual(self.started_runs(), ["Gate.Tests", "Other.Tests", "Third.Tests", "bridge.test.cjs"])
        builds = [n for k, n in self.started() if k == "build"]
        self.assertEqual(builds[:3], ["Synthetic", "Synthetic", "Gate.Tests"])
        summary = self.summary()
        self.assertEqual(summary["suites"]["expected"], 5)
        self.assertEqual(summary["suites"]["executed"], 5)
        self.assertEqual(summary["suites"]["passed"], 5)
        self.assertEqual(summary["aggregate"]["dotnet-console"], {"reference": 9, "observed": 9})
        self.assertEqual(summary["aggregate"]["node"], {"reference": 2, "observed": 2})
        self.assertEqual(summary["aggregate"]["python-unittest"], {"reference": 2, "observed": 2})
        self.assertEqual([c["label"] for c in summary["productionChecks"]],
                         ["after-Gate.Tests", "after-Third.Tests", "end"])
        self.assertTrue(all(c["unchanged"] for c in summary["productionChecks"]))
        self.assertTrue(summary["inventoryComparison"]["identical"])
        self.assertTrue(summary["sourceIdentity"]["after"]["ok"])
        self.assertTrue(summary["watcher"]["finalOk"], summary["watcher"])
        self.assertEqual(summary["productionMode"], "synthetic")

    def test_monitoring_outlives_every_owned_process(self):
        self.run_matrix()
        summary = self.summary()
        ownership = summary["ownership"]
        self.assertTrue(ownership["resolved"])
        self.assertTrue(ownership["identities"])
        self.assertTrue(all(i["exitedVerified"] for i in ownership["identities"]))
        self.assertLess(ownership["verifiedAt"], summary["watcher"]["stopRequestedAt"])

    def test_isolation_environment_is_applied(self):
        os.environ["CADENCE_UPDATE_ISOLATION_ROOT"] = r"C:\should-not-leak"
        self.addCleanup(os.environ.pop, "CADENCE_UPDATE_ISOLATION_ROOT", None)
        self.behaviour("Other.Tests", dump_env=str(self.tmp / "env.json"))
        result = self.run_matrix()
        self.assertEqual(result.exit_code, runner.QUALIFIED, self.summary().get("stopped"))
        env = json.loads((self.tmp / "env.json").read_text(encoding="utf-8"))
        self.assertEqual(Path(env["TEMP"]), self.fixture)
        self.assertEqual(Path(env["TMP"]), self.fixture)
        self.assertEqual(Path(env["LOCALAPPDATA"]), self.fixture / "local")
        self.assertEqual(Path(env["CADENCE_V2_TEST_PROFILE"]), self.fixture / "isolated-profile")
        self.assertIsNone(env["CADENCE_UPDATE_ISOLATION_ROOT"])
        self.assertEqual(env["MSBUILDDISABLENODEREUSE"], "1")


class BlockingFailureTests(SyntheticMatrix):
    def test_gate_failure_stops_before_any_other_suite(self):
        self.behaviour("Gate.Tests", exit=1)
        summary = self.assertStoppedAfter(self.run_matrix(), "Gate.Tests", "Gate.Tests")
        self.assertNotIn("Other.Tests", [n for k, n in self.started()])
        self.assertEqual(summary["suites"]["executed"], 1)

    def test_gate_build_failure_stops_before_gate_runs(self):
        self.behaviour("Gate.Tests", build_exit=1)
        self.assertStoppedAfter(self.run_matrix(), None, "Gate.Tests-build")

    def test_nonzero_exit_stops_matrix(self):
        self.behaviour("Other.Tests", exit=3)
        self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "exit 3")

    def test_timeout_stops_matrix_and_terminates_owned_processes(self):
        self.reg["timeoutSeconds"] = 2
        self.behaviour("Other.Tests", sleep=30)
        summary = self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "timeout")
        self.assertTrue(summary["ownership"]["resolved"])

    def test_unexpected_fail_marker_stops_matrix(self):
        self.behaviour("Other.Tests", fail=1)
        self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "fail marker")

    def test_missing_pass_markers_stop_matrix(self):
        self.behaviour("Other.Tests", **{"pass": 0})
        self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "no pass markers")

    def test_fewer_pass_markers_than_reference_stop_matrix(self):
        self.behaviour("Other.Tests", **{"pass": 1})
        self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "!= reference 2")

    def test_more_pass_markers_than_reference_stop_matrix(self):
        self.behaviour("Third.Tests", **{"pass": 5})
        self.assertStoppedAfter(self.run_matrix(), "Third.Tests", "!= reference 4")

    def test_isolation_refusal_outside_gate_stops_matrix(self):
        self.behaviour("Other.Tests", refusal=True)
        self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "isolation refusal")

    def test_unittest_count_mismatch_stops_matrix(self):
        self.reg["suites"][4]["reference"] = 3
        self.reg["referenceHistory"][0]["values"]["Focus"] = 3
        result = self.run_matrix()
        self.assertEqual(result.verdict, "NOT-QUALIFIED")
        self.assertIn("Focus", self.summary()["stopped"])
        self.assertIn("!= reference 3", self.summary()["stopped"])

    def test_node_suite_failure_stops_before_python_suite(self):
        self.behaviour("bridge.test.cjs", exit=1)
        result = self.run_matrix()
        self.assertEqual(result.exit_code, runner.NOT_QUALIFIED)
        labels = [c["label"] for c in self.summary()["commands"]]
        self.assertEqual(labels[-1], "bridge.test.cjs")
        self.assertNotIn("Focus", labels)


class SafetyStopTests(SyntheticMatrix):
    def test_leftover_child_process_stops_matrix_and_is_terminated(self):
        self.behaviour("Other.Tests", spawn_leftover=True)
        summary = self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "leftover")
        record = [c for c in summary["commands"] if c["label"] == "Other.Tests"][0]
        self.assertTrue(record["leftovers"])
        self.assertTrue(summary["ownership"]["resolved"])
        for identity in record["leftovers"]:
            self.assertFalse(winproc.is_alive(winproc.ProcessIdentity(**identity)))

    def test_production_change_by_gate_stops_before_next_suite(self):
        self.behaviour("Gate.Tests", write_production=str(self.prod / "profile" / "updates" / "rogue" / "x.txt"))
        summary = self.assertStoppedAfter(self.run_matrix(), "Gate.Tests", "production check after-Gate.Tests failed")
        self.assertFalse(summary["productionChecks"][0]["unchanged"])

    def test_production_change_detected_by_watcher_before_next_command(self):
        self.behaviour("Other.Tests", write_production=str(self.prod / "profile" / "session.json"))
        summary = self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "production")
        self.assertFalse(summary["inventoryComparison"]["identical"])

    def test_drift_seen_only_by_final_inventory_comparison_is_not_qualified(self):
        # The installed application is outside the quick-check areas and the watcher samples; only the final full
        # inventory comparison can see this change, and it alone must prevent qualification.
        self.behaviour("Third.Tests", write_production=str(self.prod / "installed" / "extra.dll"))
        result = self.run_matrix()
        summary = self.summary()
        self.assertIsNone(summary["stopped"])
        self.assertTrue(all(c["unchanged"] for c in summary["productionChecks"]))
        self.assertFalse(summary["inventoryComparison"]["identical"])
        self.assertEqual(result.verdict, "NOT-QUALIFIED")
        self.assertEqual(result.exit_code, runner.NOT_QUALIFIED)

    def test_source_drift_during_run_stops_matrix(self):
        self.behaviour("Other.Tests", touch_source=str(self.source / "Synthetic.sln"))
        self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "source identity")

    def test_watcher_termination_stops_matrix(self):
        self.behaviour("Other.Tests", kill_watcher=str(self.output / "watcher.jsonl"))
        summary = self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "watcher")
        self.assertFalse(summary["watcher"]["finalOk"])

    def test_stale_watcher_heartbeat_stops_matrix(self):
        stale = str(FAKES / "stale_watcher.py")
        self.watcher_command = lambda out, owned_roots, owner: [PY, stale, "--out", str(out)]
        self.behaviour("Gate.Tests", sleep=6)
        result = self.run_matrix()
        self.assertEqual(result.verdict, "NOT-QUALIFIED")
        self.assertIsNotNone(self.summary()["stopped"], "the run was not stopped")
        self.assertIn("stale", self.summary()["stopped"])
        self.assertNotIn("Other.Tests", self.started_runs())

    def test_unresolved_ownership_keeps_monitoring_running(self):
        class StubbornJob(winproc.Job):
            def terminate(self, exit_code=1):
                pass  # simulates processes that cannot be terminated

        self.job_factory = StubbornJob
        self.behaviour("Other.Tests", spawn_leftover=True)
        jobs = []
        original = runner._new_job

        def tracking(factory):
            job = original(factory)
            jobs.append(job)
            return job
        runner._new_job = tracking
        self.addCleanup(setattr, runner, "_new_job", original)
        try:
            result = self.run_matrix()
        finally:
            for job in jobs:
                if job._handle:  # a (faulty) runner may already have closed it; the assertions below must still run
                    winproc.Job.terminate(job)
        self.assertEqual(result.verdict, "OWNERSHIP-UNRESOLVED")
        self.assertEqual(result.exit_code, runner.OWNERSHIP_UNRESOLVED)
        summary = self.summary()
        self.assertFalse(summary["ownership"]["resolved"])
        self.assertFalse(watcher.stop_file(self.output / "watcher.jsonl").exists())
        status = watcher.assess(self.output / "watcher.jsonl", max_age=10)
        self.assertTrue(status["alive"], status)
        self.assertIn("watcher left running", summary["watcher"]["note"])
        self.assertTrue(summary["watcher"]["holdMarker"]["written"])


class RefusalTests(SyntheticMatrix):
    def assertRefused(self, result, fragment):
        self.assertEqual(result.verdict, "REFUSED", result)
        self.assertEqual(result.exit_code, runner.REFUSED)
        self.assertIn(fragment, result.reason)
        self.assertEqual(self.started(), [])

    def test_missing_suite_on_disk_is_refused(self):
        (self.source / "tests" / "Third.Tests" / "Third.Tests.csproj").unlink()
        self.assertRefused(self.run_matrix(), "missing")

    def test_unregistered_suite_is_refused(self):
        (self.source / "tests" / "Extra.Tests").mkdir()
        (self.source / "tests" / "Extra.Tests" / "Extra.Tests.csproj").write_text("<Project/>", encoding="utf-8")
        self.assertRefused(self.run_matrix(), "unregistered")

    def test_duplicate_suite_is_refused(self):
        self.reg["suites"].append(dict(self.reg["suites"][1]))
        self.assertRefused(self.run_matrix(), "duplicate")

    def test_source_drift_before_execution_is_refused(self):
        write_json(self.tmp / "suites.json", self.reg)
        write_manifest(self.source, self.tmp / "manifest.sha256")
        (self.source / "Synthetic.sln").write_text("changed", encoding="utf-8")
        self.assertRefused(self.run_matrix(freeze=False), "source identity")

    def test_missing_manifest_is_refused_without_creating_roots(self):
        write_json(self.tmp / "suites.json", self.reg)
        cfg_result = self.run_matrix(freeze=False)
        self.assertRefused(cfg_result, "manifest")
        self.assertFalse(self.output.exists())
        self.assertFalse(self.fixture.exists())

    def test_unsafe_output_root_is_refused_without_creating_anything(self):
        self.output = self.source / "out"
        self.assertRefused(self.run_matrix(), "source")
        self.assertFalse(self.output.exists())

    def test_production_drift_against_expected_inventory_is_refused(self):
        expected = production.inventory(production.ProductionTarget.synthetic(self.prod))
        write_json(self.tmp / "expected.json", expected)
        (self.prod / "profile" / "updates" / "tx2").mkdir()
        write_json(self.tmp / "suites.json", self.reg)
        write_manifest(self.source, self.tmp / "manifest.sha256")
        fake = str(FAKES / "fake_tool.py")
        cfg = runner.RunConfig(
            source=self.source, manifest=self.tmp / "manifest.sha256", registry=self.tmp / "suites.json",
            output=self.output, fixture=self.fixture, target=production.ProductionTarget.synthetic(self.prod),
            toolchain=runner.Toolchain(dotnet=[PY, fake, "dotnet"], node=[PY, fake, "node"], python=[PY]),
            timing=runner.Timing(watcher_interval=0.1, heartbeat=0.3, heartbeat_max_age=4.0, settle=0.3,
                                 ownership_grace=4.0, watcher_start_timeout=30.0, watcher_stop_timeout=20.0),
            expect_inventory=self.tmp / "expected.json")
        self.assertRefused(runner.run(cfg), "expected inventory")

    def test_production_process_before_execution_is_refused(self):
        from tools.qualification.tests.support import renamed_python
        import uuid
        name = f"q1-synthetic-prod-{uuid.uuid4().hex[:8]}.exe"
        image, env = renamed_python(self.tmp / "prodbin", name)
        write_json(self.prod / "process-names.json", [name])
        with winproc.Job() as job:
            job.spawn([str(image), "-c", "import time; time.sleep(60)"], cwd=self.tmp, env=env,
                      stdout_path=self.tmp / "p.out", stderr_path=self.tmp / "p.err")
            result = self.run_matrix()
            job.terminate()
            while not job.is_empty():
                time.sleep(0.05)
        self.assertRefused(result, "production processes")


class EvidenceTests(SyntheticMatrix):
    def test_evidence_is_preserved_after_abort(self):
        self.behaviour("Other.Tests", exit=1)
        self.run_matrix()
        for name in ("summary.json", "commands.json", "planned-order.json", "source-identity-before.json",
                     "registry-reconciliation.json", "inventory-pre.json", "inventory-post.json", "watcher.jsonl",
                     "run.json"):
            self.assertTrue((self.output / name).is_file(), name)
        logs = sorted(p.name for p in (self.output / "logs").iterdir())
        self.assertTrue(any("Other.Tests.stdout.log" in n for n in logs), logs)
        self.assertTrue((self.fixture / ".cadence-qualification-root").is_file())
        self.assertTrue(any(p.name.startswith("quick-") for p in self.output.iterdir()))
        events = watcher.read_events(self.output / "watcher.jsonl")
        self.assertEqual(events[-1]["event"], "watch-stop")

    def test_runner_never_writes_the_registry(self):
        self.behaviour("Other.Tests", **{"pass": 7})
        before = None
        result = self.run_matrix()
        before = (self.tmp / "suites.json").read_bytes()
        self.assertEqual(result.exit_code, runner.NOT_QUALIFIED)
        self.assertEqual((self.tmp / "suites.json").read_bytes(), before)
        self.assertEqual(json.loads(before)["suites"][1]["reference"], 2)


class MonitoringLifetimeTests(SyntheticMatrix):
    """TD-08: monitoring must outlive every owned process, including after the runner process itself has gone, and
    including the exceptional paths where the runner cannot finish normally."""

    def write_helper_spec(self, mode):
        write_json(self.tmp / "suites.json", self.reg)
        write_manifest(self.source, self.tmp / "manifest.sha256")
        write_json(self.tmp / "spec.json", {
            "mode": mode, "fake": str(FAKES / "fake_tool.py"), "source": str(self.source),
            "manifest": str(self.tmp / "manifest.sha256"), "registry": str(self.tmp / "suites.json"),
            "output": str(self.output), "fixture": str(self.fixture), "production": str(self.prod)})
        return [PY, str(FAKES / "run_unresolved.py"), str(self.tmp)], dict(os.environ, PYTHONDONTWRITEBYTECODE="1",
                                                                          Q1_SELFTEST_REPO=str(REPO))

    def run_helper(self, mode):
        import subprocess
        argv, env = self.write_helper_spec(mode)
        return subprocess.run(argv, env=env, capture_output=True, text=True, timeout=300,
                              creationflags=subprocess.CREATE_NO_WINDOW)

    def watch_start(self):
        return next(e for e in watcher.read_events(self.output / "watcher.jsonl") if e["event"] == "watch-start")

    def assertWatcherOutlivesRunner(self, runner_identity):
        events_path = self.output / "watcher.jsonl"
        self.assertFalse(winproc.is_alive(runner_identity))
        self.assertTrue(wait_until(lambda: any(e["event"] == "owner-lost" for e in watcher.read_events(events_path))),
                        "watcher never noticed that the runner had gone")
        time.sleep(3.0)  # monitoring must not end merely because its owner disappeared
        status = watcher.assess(events_path, max_age=10)
        self.assertTrue(status["alive"], status)
        self.assertFalse(any(e["event"] == "final" for e in watcher.read_events(events_path)))
        self.assertFalse(watcher.stop_file(events_path).exists())

    def assertAuthorizedStopEndsWatcher(self):
        events_path = self.output / "watcher.jsonl"
        identity = winproc.ProcessIdentity(**self.watch_start()["watcher"])
        watcher.request_stop(events_path)
        self.assertTrue(wait_until(lambda: not winproc.is_alive(identity)), "watcher ignored its stop file")
        events = watcher.read_events(events_path)
        final = [e for e in events if e["event"] == "final"]
        self.assertEqual(final[0]["reason"], "stop-file")
        self.assertEqual(events[-1]["event"], "watch-stop")

    def test_watcher_survives_runner_exit_when_ownership_is_unresolved(self):
        self.behaviour("Other.Tests", spawn_leftover=True)
        proc = self.run_helper("unresolved")
        self.assertEqual(proc.returncode, runner.OWNERSHIP_UNRESOLVED, proc.stdout[-2000:] + proc.stderr[-2000:])
        summary = self.summary()
        self.assertEqual(summary["verdict"], "OWNERSHIP-UNRESOLVED")
        self.assertEqual(summary["watcher"]["holdMarker"]["written"], True)
        self.assertTrue(watcher.hold_file(self.output / "watcher.jsonl").is_file())
        self.assertWatcherOutlivesRunner(winproc.ProcessIdentity(**self.watch_start()["owner"]))
        self.assertAuthorizedStopEndsWatcher()

    def test_hold_marker_failure_keeps_monitoring_and_is_reported(self):
        self.behaviour("Other.Tests", spawn_leftover=True)
        proc = self.run_helper("hold-fails")
        output = proc.stdout + proc.stderr
        self.assertEqual(proc.returncode, runner.OWNERSHIP_UNRESOLVED, output[-3000:])
        self.assertIn("hold marker could not be written", output)
        self.assertFalse(watcher.hold_file(self.output / "watcher.jsonl").exists())
        summary = self.summary()
        self.assertEqual(summary["verdict"], "OWNERSHIP-UNRESOLVED")
        self.assertNotIn(summary["verdict"], ("QUALIFIED", "SELFTEST-QUALIFIED"))
        hold = summary["watcher"]["holdMarker"]
        self.assertFalse(hold["written"])
        self.assertIn("PermissionError", hold["error"])
        self.assertWatcherOutlivesRunner(winproc.ProcessIdentity(**self.watch_start()["owner"]))
        self.assertAuthorizedStopEndsWatcher()

    def test_watcher_survives_termination_of_the_runner_process(self):
        import subprocess
        from tools.qualification.tests.support import terminate_identity
        self.reg["timeoutSeconds"] = 300
        self.behaviour("Other.Tests", sleep=120)
        argv, env = self.write_helper_spec("normal")
        helper = subprocess.Popen(argv, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                  creationflags=subprocess.CREATE_NO_WINDOW)
        register_cleanup(self, lambda: (helper.poll() is None and helper.kill(), helper.wait(30)))
        self.assertTrue(wait_until(lambda: "Other.Tests" in self.started_runs(), 120), "Other.Tests never started")
        start = self.watch_start()
        runner_identity = winproc.ProcessIdentity(**start["owner"])
        # the watcher is also a descendant of the runner (through its interpreter launcher) and must survive: exclude it
        watcher_chain = ancestry(start["watcher"]["pid"], stop_at=runner_identity.pid)
        suite_processes = descendants(runner_identity.pid, exclude=set(watcher_chain))
        self.assertTrue(suite_processes, "no running suite process found under the runner")
        self.assertTrue(terminate_identity(runner_identity))  # abrupt: the runner gets no chance to finish
        helper.wait(30)
        # kill-on-close: the runner's job handles closed with it, so its owned suite processes are terminated too
        self.assertTrue(wait_until(lambda: not any(winproc.is_alive(i) for i in suite_processes)),
                        [i.as_dict() for i in suite_processes if winproc.is_alive(i)])
        self.assertFalse((self.output / "summary.json").exists())  # never reported, least of all as QUALIFIED
        self.assertWatcherOutlivesRunner(runner_identity)
        self.assertAuthorizedStopEndsWatcher()


class FinishFailureTests(SyntheticMatrix):
    def test_failure_while_finishing_is_reported_and_monitoring_is_kept(self):
        from unittest import mock
        real_inventory = production.inventory
        calls = []

        def inventory(*args, **kwargs):
            calls.append(1)
            if len(calls) > 1:
                raise RuntimeError("synthetic inventory failure while finishing")
            return real_inventory(*args, **kwargs)

        with mock.patch.object(production, "inventory", inventory):
            result = self.run_matrix()
        self.assertEqual(result.verdict, "INTERNAL-ERROR", result)
        self.assertEqual(result.exit_code, runner.INTERNAL_ERROR)
        summary = self.summary()
        self.assertEqual(summary["verdict"], "INTERNAL-ERROR")
        self.assertIn("synthetic inventory failure while finishing", summary["finishError"])
        self.assertTrue(summary["ownership"]["resolved"])
        self.assertIn("left running", summary["watcher"]["note"])
        events_path = self.output / "watcher.jsonl"
        self.assertFalse(watcher.stop_file(events_path).exists())
        self.assertTrue(watcher.assess(events_path, max_age=10)["alive"])


class InCommandMonitoringTests(SyntheticMatrix):
    def test_production_change_during_a_long_command_stops_it_promptly(self):
        self.reg["timeoutSeconds"] = 60
        self.behaviour("Other.Tests", write_production=str(self.prod / "profile" / "session.json"), sleep=50)
        started = time.monotonic()
        summary = self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "during Other.Tests")
        self.assertLess(time.monotonic() - started, 40)
        self.assertNotIn("timeout", summary["stopped"])
        self.assertTrue(summary["ownership"]["resolved"])

    def test_watcher_death_during_a_long_command_stops_it_promptly(self):
        self.reg["timeoutSeconds"] = 60
        self.behaviour("Other.Tests", kill_watcher=str(self.output / "watcher.jsonl"), sleep=50)
        started = time.monotonic()
        self.assertStoppedAfter(self.run_matrix(), "Other.Tests", "during Other.Tests")
        self.assertLess(time.monotonic() - started, 40)


class ForeignProcessTests(SyntheticMatrix):
    """Processes outside the command's job are compared by identity (PID + creation time), never by PID alone."""

    def start_escapee(self):
        import uuid
        from tools.qualification.tests.support import renamed_python
        name = f"CadenceStudio.q1-escape-{uuid.uuid4().hex[:6]}.exe"
        image, env = renamed_python(self.tmp / "elsewhere", name)
        job = winproc.Job()
        self.addCleanup(self._end_job, job)
        proc = job.spawn([str(image), "-c", "import time; time.sleep(60)"], cwd=self.tmp, env=env,
                         stdout_path=self.tmp / "e.out", stderr_path=self.tmp / "e.err")
        self.assertIsNotNone(proc.identity)
        return proc.identity

    @staticmethod
    def _end_job(job):
        job.terminate()
        end = time.monotonic() + 20
        while not job.all_exited() and time.monotonic() < end:
            time.sleep(0.05)
        job.close()

    def flagged(self, identity, before, owned=frozenset()):
        run = runner._Run.__new__(runner._Run)
        run.owned_roots = [str(self.source), str(self.tmp / "nonexistent-fixture")]
        return [f for f in run._foreign_processes(before, set(owned)) if f["pid"] == identity.pid]

    def test_new_cadence_named_process_outside_the_job_is_foreign(self):
        before = runner.process_snapshot()
        identity = self.start_escapee()
        found = self.flagged(identity, before)
        self.assertEqual([(f["pid"], f["created"]) for f in found], [(identity.pid, identity.created)])
        self.assertTrue(Path(found[0]["image"]).name.startswith("CadenceStudio.q1-escape-"))

    def test_snapshot_records_creation_time(self):
        identity = self.start_escapee()
        self.assertEqual(runner.process_snapshot()[identity.pid], identity.created)

    def test_process_present_with_the_same_identity_before_the_command_is_not_foreign(self):
        identity = self.start_escapee()
        before = runner.process_snapshot()
        self.assertEqual(self.flagged(identity, before), [])

    def test_reused_pid_with_a_different_creation_time_is_foreign(self):
        identity = self.start_escapee()
        before = runner.process_snapshot()
        # simulated PID reuse: when the snapshot was taken, an older, different process held this PID
        before[identity.pid] = identity.created - 10_000_000
        self.assertEqual([f["created"] for f in self.flagged(identity, before)], [identity.created])

    def test_owned_identity_must_match_pid_and_creation_time(self):
        before = runner.process_snapshot()
        identity = self.start_escapee()
        stale = {(identity.pid, identity.created - 1)}
        self.assertEqual(len(self.flagged(identity, before, stale)), 1)
        self.assertEqual(self.flagged(identity, before, {(identity.pid, identity.created)}), [])


class R1ExitedProcessRaceTests(SyntheticMatrix):
    """R1 from the r3 real matrix, reproduced deterministically: a production-named process enumerated while running
    and inspected after exiting (see fakes/stale_enumeration_watcher.py). Owned ones must not stop the run; foreign
    ones, exited or live, must."""

    def setUp(self):
        super().setUp()
        import uuid
        self.name = f"q1-synthetic-prod-{uuid.uuid4().hex[:8]}.exe"
        write_json(self.prod / "process-names.json", [self.name])
        fake = str(FAKES / "stale_enumeration_watcher.py")
        self.watcher_command = lambda out, roots, owner: [PY, fake] + watcher.command(
            out, synthetic_root=self.prod, owned_roots=roots, owner=owner, interval=0.1, heartbeat=0.3)[3:]
        self.stale = str(self.output / "watcher.jsonl") + ".stale-entries.json"
        self.other_job = self.enterContext(winproc.Job())  # processes the runner does not own; killed on close

    def observations(self):
        events = watcher.read_events(self.output / "watcher.jsonl")
        return [p for e in events if e.get("event") == "change" for p in e.get("productionProcesses", [])]

    def classifications(self):
        return json.loads((self.output / "process-classifications.json").read_text(encoding="utf-8"))

    def test_owned_process_inspected_after_exit_does_not_stop_the_run(self):
        self.behaviour("Gate.Tests", exited_child={"name": self.name, "stale": self.stale, "lifetime": 1.0,
                                                   "visible": 1.0, "hold": 2.5})
        result = self.run_matrix()
        self.assertEqual(result.verdict, "SELFTEST-QUALIFIED", self.summary())
        seen = self.observations()
        self.assertTrue(any(o["image"] == "" and o["state"] == "exited" and o["created"] for o in seen), seen)
        verdicts = self.classifications()
        self.assertTrue(verdicts and all(c["verdict"] == "owned" for c in verdicts), verdicts)
        self.assertTrue(all(c["observation"] in seen for c in verdicts))  # raw observation preserved

    def test_foreign_process_inspected_after_exit_stops_the_run(self):
        image, env = renamed_python(self.tmp / "foreign", self.name)
        proc = self.other_job.spawn([str(image), "-c", "pass"], cwd=self.tmp, env=env,
                                    stdout_path=self.tmp / "f.out", stderr_path=self.tmp / "f.err")
        self.assertEqual(proc.wait(30), 0)  # exited; its handle stays open, as in R1
        self.behaviour("Gate.Tests", announce_stale={"entries": [[proc.pid, self.name]], "stale": self.stale,
                                                     "visible": 1.0, "hold": 2.5})
        self.assertStoppedAfter(self.run_matrix(), "Gate.Tests", "watcher reported change")
        verdicts = self.classifications()
        self.assertTrue(any(c["verdict"] == "production" and c["observation"]["pid"] == proc.pid
                            for c in verdicts), verdicts)

    def test_live_foreign_production_process_during_a_command_stops_the_run(self):
        import threading
        self.watcher_command = None  # the unmodified real watcher
        self.behaviour("Gate.Tests", sleep=4)
        image, env = renamed_python(self.tmp / "foreign", self.name)

        def start_when_gate_runs():
            wait_until(lambda: "Gate.Tests" in " ".join(self.started_runs()), timeout=60)
            self.other_job.spawn([str(image), "-c", "import time; time.sleep(60)"], cwd=self.tmp, env=env,
                                 stdout_path=self.tmp / "l.out", stderr_path=self.tmp / "l.err")

        thread = threading.Thread(target=start_when_gate_runs, daemon=True)
        thread.start()
        result = self.run_matrix()
        thread.join(5)
        self.assertStoppedAfter(result, "Gate.Tests", "watcher reported change")


class R2ReleasedProcessRaceTests(SyntheticMatrix):
    """R2 from the r4 real matrix, reproduced deterministically: a production-named Job member enumerated while
    running, then exited and released before the runner recorded it (its port and poll records are lost through
    ``ForgetfulJob``; enumeration timing through fakes/stale_enumeration_watcher.py). Owned ones must not stop the run
    when validated snapshots establish their ancestry; foreign ones, and every case without validated snapshots,
    must."""

    def setUp(self):
        super().setUp()
        import uuid
        from tools.qualification.tests.test_process_lifetime import ForgetfulJob
        self.name = f"q1-synthetic-prod-{uuid.uuid4().hex[:8]}.exe"
        write_json(self.prod / "process-names.json", [self.name])
        fake = str(FAKES / "stale_enumeration_watcher.py")
        self.watcher_command = lambda out, roots, owner: [PY, fake] + watcher.command(
            out, synthetic_root=self.prod, owned_roots=roots, owner=owner, interval=0.1, heartbeat=0.3)[3:]
        self.stale = str(self.output / "watcher.jsonl") + ".stale-entries.json"
        self.job_factory = type("Forgetful", (ForgetfulJob,), {"forget": self.name})

    def released(self):
        self.behaviour("Gate.Tests", released_child={"name": self.name, "stale": self.stale, "lifetime": 0.5,
                                                     "visible": 1.0, "hold": 2.5})

    def observations(self):
        events = watcher.read_events(self.output / "watcher.jsonl")
        return [p for e in events if e.get("event") == "change" for p in e.get("productionProcesses", [])]

    def classifications(self):
        return json.loads((self.output / "process-classifications.json").read_text(encoding="utf-8"))

    def test_owned_released_process_does_not_stop_the_run(self):
        self.released()
        result = self.run_matrix()
        summary = self.summary()
        self.assertEqual(result.verdict, "SELFTEST-QUALIFIED", summary.get("stopped"))
        seen = self.observations()
        self.assertTrue(any(o["name"] == self.name and o["state"] == "exited" and o["image"] == "" and o["created"]
                            and o.get("identitySource") == "snapshot" for o in seen), seen)
        verdicts = [c for c in self.classifications() if c["observation"]["name"] == self.name]
        self.assertTrue(verdicts and all(c["verdict"] == "owned" for c in verdicts), verdicts)
        self.assertTrue(all(c["ancestry"]["route"] == "ancestry-snapshot" for c in verdicts), verdicts)
        self.assertTrue(all(c["observation"] in seen for c in verdicts))  # raw observation preserved
        gate = next(r for r in summary["commands"] if r["label"] == "Gate.Tests")
        acct = gate["processAccounting"]
        for key in ("totalProcesses", "activeProcesses", "recordedIdentities", "ancestryAttributed", "unresolved",
                    "retainedHandles", "port", "poll", "consumer"):
            self.assertIn(key, acct)
        self.assertGreaterEqual(acct["ancestryAttributed"], 1)
        self.assertEqual(acct["unresolved"], max(0, acct["totalProcesses"] - acct["recordedIdentities"]
                                                 - acct["ancestryAttributed"]))
        self.assertTrue(summary["snapshotValidation"]["runner"]["ok"])
        self.assertTrue(summary["snapshotValidation"]["watcher"]["ok"])
        release = summary["resourceRelease"]
        self.assertEqual(len(release), len(summary["commands"]))
        self.assertTrue(all(r["retainedHandles"] == 0 and r["portClosed"] and r["consumerStopped"] for r in release),
                        release)

    def test_foreign_released_process_stops_the_run(self):
        image, env = renamed_python(self.tmp / "foreign", self.name)
        proc = subprocess.Popen([str(image), "-c", "import time; time.sleep(0.5)"], env=env,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        created = winproc.identify(proc.pid).created
        proc.wait()
        proc._handle.Close()  # released: nothing holds it any more
        self.behaviour("Gate.Tests", announce_stale={"entries": [{"pid": proc.pid, "name": self.name,
                                                                  "created": created, "ppid": os.getpid()}],
                                                     "stale": self.stale, "visible": 1.0, "hold": 2.5})
        self.assertStoppedAfter(self.run_matrix(), "Gate.Tests", "watcher reported change")
        verdicts = [c for c in self.classifications() if c["observation"]["pid"] == proc.pid]
        self.assertTrue(verdicts and all(c["verdict"] == "production" for c in verdicts), verdicts)

    def test_owned_released_process_stops_the_run_when_the_watcher_snapshot_is_not_validated(self):
        os.environ["Q1_SELFTEST_SNAPSHOT_INVALID"] = "1"
        self.addCleanup(os.environ.pop, "Q1_SELFTEST_SNAPSHOT_INVALID", None)
        self.released()
        self.assertStoppedAfter(self.run_matrix(), "Gate.Tests", "watcher reported change")
        summary = self.summary()
        self.assertFalse(summary["snapshotValidation"]["watcher"]["ok"])
        mine = [o for o in self.observations() if o["name"] == self.name]
        self.assertTrue(mine and all(o["identitySource"] == "toolhelp" and "ancestors" not in o for o in mine), mine)
        verdicts = [c for c in self.classifications() if c["observation"]["name"] == self.name]
        self.assertTrue(verdicts and all(c["verdict"] == "production" for c in verdicts), verdicts)

    def test_owned_released_process_stops_the_run_when_the_runner_snapshot_is_not_validated(self):
        self.released()
        with mock.patch.object(winproc, "validate_snapshot",
                               return_value={"ok": False, "reason": "forced invalid by self-test", "checks": {}}):
            result = self.run_matrix()
        self.assertStoppedAfter(result, "Gate.Tests", "watcher reported change")
        verdicts = [c for c in self.classifications() if c["observation"]["name"] == self.name]
        self.assertTrue(verdicts and all(c["verdict"] == "production" for c in verdicts), verdicts)
        self.assertTrue(any("ancestry unavailable" in c["reason"] for c in verdicts), verdicts)


class ResourceReleaseGateTests(SyntheticMatrix):
    """r5: QUALIFIED requires every Job's completion port and retained handles to be released and its consumer thread
    stopped (review r5 N1). A Job reporting otherwise makes the run NOT-QUALIFIED; it is never ignored."""

    def run_with_release_report(self, **override):
        class Reporting(winproc.Job):
            def release(self, timeout=None):
                report = super().release(timeout)
                report.update(override)
                return report
        self.job_factory = Reporting
        result = self.run_matrix()
        release = json.loads((self.output / "resource-release.json").read_text(encoding="utf-8"))
        return result, release

    def test_clean_release_is_recorded_for_every_job(self):
        result, release = self.run_with_release_report()
        self.assertEqual(result.verdict, "SELFTEST-QUALIFIED", self.summary().get("stopped"))
        self.assertTrue(release and all(r["retainedHandles"] == 0 and r["portClosed"] and r["consumerStopped"]
                                        for r in release), release)

    def test_retained_handles_left_after_release_is_not_qualified(self):
        result, release = self.run_with_release_report(retainedHandles=1)
        self.assertEqual(result.verdict, "NOT-QUALIFIED")

    def test_consumer_not_stopped_after_release_is_not_qualified(self):
        result, release = self.run_with_release_report(consumerStopped=False)
        self.assertEqual(result.verdict, "NOT-QUALIFIED")


if __name__ == "__main__":
    unittest.main()
