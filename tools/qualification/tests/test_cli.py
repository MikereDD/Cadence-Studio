"""Command-line entry point: safe direct invocation, refusals before any action, freeze and registry checks."""
import hashlib
import json
import os
import subprocess
import sys
import unittest
from pathlib import Path

from tools.qualification.tests.support import PACKAGE, REPO, TempDirTestCase, write_json
from tools.qualification.tests.test_registry import make_tree, synthetic_registry
from tools.qualification import runner

ENV = dict(os.environ, PYTHONDONTWRITEBYTECODE="1", PYTHONPATH=str(REPO))


def cli(*args, cwd=REPO):
    return subprocess.run([sys.executable, "-m", "tools.qualification", *map(str, args)], cwd=cwd, env=ENV,
                          capture_output=True, text=True, timeout=120, creationflags=subprocess.CREATE_NO_WINDOW)


class CliRefusalTests(TempDirTestCase):
    def setUp(self):
        super().setUp()
        self.source = self.tmp / "source"
        self.source.mkdir()
        (self.source / "a.txt").write_text("a", encoding="utf-8")
        write_json(self.source / "suites.json", synthetic_registry())
        write_json(self.tmp / "outside-suites.json", synthetic_registry())
        self.manifest = self.tmp / "m.sha256"
        self.write_manifest("a.txt", "suites.json")

    def write_manifest(self, *names):
        self.manifest.write_text("".join(f"{hashlib.sha256((self.source / n).read_bytes()).hexdigest()}  {n}\n"
                                         for n in names), encoding="utf-8")

    def run_args(self, **overrides):
        values = {"--source": self.source, "--manifest": self.manifest, "--registry": self.source / "suites.json",
                  "--output": self.tmp / "out", "--fixture": self.tmp / "fixture"}
        values.update(overrides)
        args = ["run"]
        for key, value in values.items():
            if value is not None:
                args += [key, value]
        return args

    def assertRefusedNothingCreated(self, result, fragment):
        self.assertEqual(result.returncode, runner.REFUSED, result.stdout + result.stderr)
        self.assertIn(fragment, result.stdout + result.stderr)
        self.assertFalse((self.tmp / "out").exists())
        self.assertFalse((self.tmp / "fixture").exists())

    def test_no_arguments_refuses_with_usage(self):
        result = cli()
        self.assertEqual(result.returncode, runner.REFUSED)
        self.assertIn("usage", (result.stdout + result.stderr).lower())

    def test_help_documents_exit_codes(self):
        result = cli("run", "--help")
        self.assertEqual(result.returncode, 0)
        for text in ("0 QUALIFIED", "1 NOT QUALIFIED", "2 REFUSED", "3 OWNERSHIP UNRESOLVED", "4 INTERNAL ERROR"):
            self.assertIn(text, result.stdout)

    def test_missing_required_argument_refuses(self):
        self.assertRefusedNothingCreated(cli(*self.run_args(**{"--manifest": None})), "--manifest")

    def test_missing_manifest_file_refuses(self):
        self.assertRefusedNothingCreated(cli(*self.run_args(**{"--manifest": self.tmp / "absent.sha256"})),
                                         "manifest not found")

    def test_missing_source_refuses(self):
        self.assertRefusedNothingCreated(cli(*self.run_args(**{"--source": self.tmp / "absent"})), "source")

    def test_relative_output_refuses(self):
        result = cli(*self.run_args(**{"--output": "relative-out"}), cwd=self.tmp)
        self.assertEqual(result.returncode, runner.REFUSED)
        self.assertIn("absolute", result.stdout + result.stderr)
        self.assertFalse((self.tmp / "relative-out").exists())

    def test_output_inside_source_refuses(self):
        result = cli(*self.run_args(**{"--output": self.source / "out"}))
        self.assertEqual(result.returncode, runner.REFUSED)
        self.assertFalse((self.source / "out").exists())

    def test_invalid_registry_refuses(self):
        (self.source / "suites.json").write_text("{not json", encoding="utf-8")
        self.assertRefusedNothingCreated(cli(*self.run_args()), "registry")

    def test_registry_outside_source_refuses(self):
        self.assertRefusedNothingCreated(cli(*self.run_args(**{"--registry": self.tmp / "outside-suites.json"})),
                                         "registry must be inside the source")

    def test_registry_through_a_junction_inside_the_source_refuses(self):
        import _winapi
        elsewhere = self.tmp / "elsewhere"
        elsewhere.mkdir()
        write_json(elsewhere / "suites.json", synthetic_registry())
        _winapi.CreateJunction(str(elsewhere), str(self.source / "linked"))
        self.write_manifest("a.txt", "suites.json", "linked/suites.json")
        self.assertRefusedNothingCreated(cli(*self.run_args(**{"--registry": self.source / "linked" / "suites.json"})),
                                         "reparse point")

    def test_registry_not_covered_by_the_manifest_refuses(self):
        write_json(self.source / "bin" / "suites.json", synthetic_registry())  # bin/ is outside source identity
        self.assertRefusedNothingCreated(cli(*self.run_args(**{"--registry": self.source / "bin" / "suites.json"})),
                                         "not listed in the source manifest")

    def test_registry_directory_refuses(self):
        (self.source / "registry-dir").mkdir()
        self.assertRefusedNothingCreated(cli(*self.run_args(**{"--registry": self.source / "registry-dir"})),
                                         "regular file")

    def test_unknown_subcommand_refuses(self):
        self.assertEqual(cli("explode").returncode, runner.REFUSED)

    def test_run_offers_no_test_seams(self):
        help_text = cli("run", "--help").stdout
        for seam in ("synthetic", "watcher-command", "job", "dotnet", "fake"):
            self.assertNotIn(seam, help_text.lower())

    def test_direct_module_file_execution_does_nothing(self):
        for name in ("runner.py", "production.py", "cli.py"):
            result = subprocess.run([sys.executable, str(PACKAGE / name), "run", "--output", str(self.tmp / "out")],
                                    cwd=self.tmp, env=ENV, capture_output=True, text=True, timeout=60,
                                    creationflags=subprocess.CREATE_NO_WINDOW)
            self.assertNotEqual(result.returncode, 0, name)
            self.assertFalse((self.tmp / "out").exists(), name)


class RegistryCheckTests(TempDirTestCase):
    def test_repository_registry_check_passes(self):
        result = cli("registry-check", "--registry", PACKAGE / "suites.json", "--source", REPO)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("19 suites", result.stdout)

    def test_membership_mismatch_is_refused(self):
        value = synthetic_registry()
        write_json(self.tmp / "suites.json", value)
        make_tree(self.tmp / "src", value)
        (self.tmp / "src" / "tests" / "New.Tests").mkdir()
        (self.tmp / "src" / "tests" / "New.Tests" / "New.Tests.csproj").write_text("", encoding="utf-8")
        result = cli("registry-check", "--registry", self.tmp / "suites.json", "--source", self.tmp / "src")
        self.assertEqual(result.returncode, runner.REFUSED)
        self.assertIn("New.Tests", result.stdout + result.stderr)


class FreezeTests(TempDirTestCase):
    def setUp(self):
        super().setUp()
        self.repo = self.tmp / "repo"
        self.repo.mkdir()
        git = lambda *a: subprocess.run(["git", "-C", str(self.repo), *a], check=True, capture_output=True,
                                     creationflags=subprocess.CREATE_NO_WINDOW)
        git("init", "-q")
        git("config", "user.email", "selftest@example.invalid")
        git("config", "user.name", "self-test")
        (self.repo / "a.txt").write_text("alpha\n", encoding="utf-8")
        (self.repo / "dir").mkdir()
        (self.repo / "dir" / "b.cs").write_text("class B {}\n", encoding="utf-8")
        git("add", "-A")
        git("commit", "-q", "-m", "init")
        (self.repo / "untracked.txt").write_text("not part of the commit", encoding="utf-8")
        self.rev = subprocess.run(["git", "-C", str(self.repo), "rev-parse", "HEAD"], capture_output=True,
                                  text=True, check=True, creationflags=subprocess.CREATE_NO_WINDOW).stdout.strip()

    def test_freeze_exports_exact_commit_and_manifest(self):
        dest, manifest = self.tmp / "frozen" , self.tmp / "frozen.sha256"
        result = cli("freeze", "--repo", self.repo, "--rev", "HEAD", "--dest", dest, "--manifest", manifest)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(sorted(p.relative_to(dest).as_posix() for p in dest.rglob("*") if p.is_file()),
                         ["a.txt", "dir/b.cs"])
        lines = manifest.read_text(encoding="utf-8").splitlines()
        self.assertEqual(len(lines), 2)
        for line in lines:
            digest, rel = line.split("  ", 1)
            self.assertEqual(hashlib.sha256((dest / rel).read_bytes()).hexdigest(), digest)
        identity = json.loads(Path(str(manifest) + ".identity.json").read_text(encoding="utf-8"))
        self.assertEqual(identity["commit"], self.rev)
        self.assertEqual(identity["files"], 2)

    def test_freeze_refuses_existing_destination(self):
        dest = self.tmp / "frozen"
        dest.mkdir()
        result = cli("freeze", "--repo", self.repo, "--rev", "HEAD", "--dest", dest, "--manifest",
                     self.tmp / "m.sha256")
        self.assertEqual(result.returncode, runner.REFUSED)
        self.assertFalse((self.tmp / "m.sha256").exists())

    def test_freeze_refuses_destination_inside_repository(self):
        result = cli("freeze", "--repo", self.repo, "--rev", "HEAD", "--dest", self.repo / "frozen", "--manifest",
                     self.tmp / "m.sha256")
        self.assertEqual(result.returncode, runner.REFUSED)
        self.assertFalse((self.repo / "frozen").exists())

    def test_freeze_archive_failure_returns_internal_error(self):
        from unittest import mock
        from tools.qualification import cli as cli_mod
        import tarfile
        dest = self.tmp / "frozen"
        with mock.patch.object(tarfile, "open", side_effect=tarfile.ReadError("truncated")):
            code = cli_mod.main(["freeze", "--repo", str(self.repo), "--rev", "HEAD", "--dest", str(dest),
                                 "--manifest", str(self.tmp / "m.sha256")])
        self.assertEqual(code, runner.INTERNAL_ERROR)
        self.assertFalse((self.tmp / "m.sha256").exists())

    def test_freeze_refuses_unknown_revision(self):
        result = cli("freeze", "--repo", self.repo, "--rev", "no-such-rev", "--dest", self.tmp / "frozen",
                     "--manifest", self.tmp / "m.sha256")
        self.assertEqual(result.returncode, runner.REFUSED)
        self.assertFalse((self.tmp / "frozen").exists())


class PowerShellEntryPointTests(TempDirTestCase):
    def pwsh(self, *args):
        return subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
                               str(REPO / "scripts" / "Test-Matrix.ps1"), *map(str, args)],
                              capture_output=True, text=True, timeout=120,
                              creationflags=subprocess.CREATE_NO_WINDOW)

    def test_script_parses(self):
        result = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                                 "$e=$null; [System.Management.Automation.Language.Parser]::ParseFile("
                                 f"'{REPO / 'scripts' / 'Test-Matrix.ps1'}', [ref]$null, [ref]$e) | Out-Null; "
                                 "if ($e) { $e | ForEach-Object { $_.Message }; exit 1 }"],
                                capture_output=True, text=True, timeout=120,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_existing_work_root_is_refused_before_anything_runs(self):
        work = self.tmp / "work"
        work.mkdir()
        result = self.pwsh("-WorkRoot", work)
        self.assertEqual(result.returncode, runner.REFUSED, result.stdout + result.stderr)
        self.assertEqual(list(work.iterdir()), [])

    def test_revision_without_runner_is_refused_before_anything_is_created(self):
        work = self.tmp / "work-new"
        result = self.pwsh("-Revision", "05c43790e80b760c2744cb7ed1731b9e31fe803f", "-WorkRoot", work)
        self.assertEqual(result.returncode, runner.REFUSED, result.stdout + result.stderr)
        self.assertIn("tools/qualification", result.stdout + result.stderr)
        self.assertFalse(work.exists())

    def test_relative_work_root_is_refused(self):
        result = self.pwsh("-WorkRoot", "relative-work")
        self.assertEqual(result.returncode, runner.REFUSED, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
