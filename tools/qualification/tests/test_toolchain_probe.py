"""Environment probe: the real .NET SDK under the runner's job ownership and build flags.

Builds and runs a tiny generated console project (offline; no packages) through the real runner with a synthetic
production root. Proves that `dotnet build --disable-build-servers` and `dotnet run` leave no owned process behind,
so a real matrix is not stopped by persistent MSBuild/VBCSCompiler nodes. Skipped when the SDK is absent.
"""
import json
import os
import shutil
import sys
import unittest

from tools.qualification.tests.support import TempDirTestCase, register_cleanup, stop_synthetic_run, write_json
from tools.qualification.tests.test_runner import write_manifest
from tools.qualification import production, runner, watcher, winproc


@unittest.skipUnless(shutil.which("dotnet"), "dotnet SDK not on PATH")
class DotnetToolchainProbe(TempDirTestCase):
    def test_real_dotnet_build_and_run_leave_no_owned_process(self):
        source = self.tmp / "source"
        project = source / "tests" / "Probe.Tests"
        project.mkdir(parents=True)
        (project / "Probe.Tests.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
            '<TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>'
            '</PropertyGroup></Project>\n', encoding="utf-8")
        (project / "Program.cs").write_text('Console.WriteLine("PASS: probe one");\n'
                                            'Console.WriteLine("PASS: probe two");\n', encoding="utf-8")
        reg = {"schema": 1, "gate": "Probe.Tests", "discovery": {"dotnet-console": "tests/*.Tests/*.csproj"},
               "solutionBuilds": {"solution": "tests/Probe.Tests/Probe.Tests.csproj", "configurations": ["Release"]},
               "suiteConfiguration": "Release", "timeoutSeconds": 600, "productionChecksAfter": ["Probe.Tests"],
               "suites": [{"id": "Probe.Tests", "kind": "dotnet-console", "path": "tests/Probe.Tests/Probe.Tests.csproj",
                           "result": "pass-markers", "reference": 2}],
               "referenceHistory": [{"date": "2026-12-07", "change": "initial", "reason": "probe",
                                     "approvedBy": "self-test", "values": {"Probe.Tests": 2}}]}
        write_json(self.tmp / "suites.json", reg)
        write_manifest(source, self.tmp / "manifest.sha256")
        prod = self.tmp / "synthetic-production"
        (prod / "profile" / "updates").mkdir(parents=True)
        (prod / "installed").mkdir()
        (prod / production.SYNTHETIC_MARKER).write_text("x", encoding="utf-8")
        write_json(prod / "run-value.json", {"value": None})
        (self.tmp / "work").mkdir()
        register_cleanup(self, lambda: stop_synthetic_run(self.tmp / "work" / "out"))
        toolchain = runner.Toolchain.from_path()
        cfg = runner.RunConfig(source=source, manifest=self.tmp / "manifest.sha256", registry=self.tmp / "suites.json",
                               output=self.tmp / "work" / "out", fixture=self.tmp / "work" / "fixture",
                               target=production.ProductionTarget.synthetic(prod), toolchain=toolchain,
                               timing=runner.Timing(watcher_interval=0.5, heartbeat=2.0, heartbeat_max_age=15.0))
        result = runner.run(cfg)
        summary = json.loads((self.tmp / "work" / "out" / "summary.json").read_text(encoding="utf-8"))
        self.assertEqual(result.verdict, "SELFTEST-QUALIFIED", summary.get("stopped"))
        for record in summary["commands"]:
            self.assertEqual(record["leftovers"], [], record["label"])
            self.assertEqual(record["foreign"], [], record["label"])
        self.assertTrue(summary["ownership"]["resolved"])
        names = {os.path.basename(i["image"]).lower() for r in summary["commands"] for i in r["ownedIdentities"]}
        self.assertIn("dotnet.exe", names)
        # The SDK writes Microsoft.NET.Workload_<pid>_*.log into TEMP (the fixture); each writer must be job-owned.
        owned = {i["pid"] for r in summary["commands"] for i in r["ownedIdentities"]}
        writers = {int(p.name.split("_")[1]) for p in (self.tmp / "work" / "fixture").glob("Microsoft.NET.Workload_*.log")}
        self.assertTrue(writers <= owned, f"workload log writers outside job ownership: {sorted(writers - owned)}")


if __name__ == "__main__":
    unittest.main()
