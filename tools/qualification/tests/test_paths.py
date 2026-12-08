"""Output and fixture root safety (explicit, disposable, never overlapping source or production)."""
import os
import subprocess
import unittest
from pathlib import Path

from tools.qualification.tests.support import TempDirTestCase
from tools.qualification import paths


class RootSafetyTests(TempDirTestCase):
    def setUp(self):
        super().setUp()
        self.source = self.tmp / "source"
        self.source.mkdir()
        self.profile = self.tmp / "local" / "CadenceStudio"
        self.profile.mkdir(parents=True)
        self.installed = self.tmp / "local" / "Programs" / "Cadence Studio"
        self.installed.mkdir(parents=True)
        self.protected = paths.ProtectedRoots(no_overlap=[self.profile, self.installed],
                                              not_ancestor=[self.tmp / "local"])
        self.work = self.tmp / "work"
        self.work.mkdir()

    def check(self, output, fixture):
        return paths.validate_new_roots(output, fixture, source=self.source, protected=self.protected)

    def assertUnsafe(self, output, fixture, reason):
        with self.assertRaises(paths.UnsafeRootError) as ctx:
            self.check(output, fixture)
        self.assertIn(reason, str(ctx.exception))

    def test_fresh_disjoint_roots_are_accepted_and_created_with_markers(self):
        out, fix = self.check(self.work / "out", self.work / "fixture")
        paths.create_roots(out, fix)
        self.assertTrue((out / paths.MARKER).is_file())
        self.assertTrue((fix / paths.MARKER).is_file())

    def test_relative_path_rejected(self):
        self.assertUnsafe(Path("relative-out"), self.work / "fixture", "absolute")

    def test_existing_root_rejected(self):
        (self.work / "out").mkdir()
        self.assertUnsafe(self.work / "out", self.work / "fixture", "already exists")

    def test_missing_parent_rejected(self):
        self.assertUnsafe(self.work / "no" / "out", self.work / "fixture", "parent")

    def test_drive_root_rejected(self):
        drive = Path(os.path.splitdrive(str(self.tmp))[0] + "\\")
        self.assertUnsafe(drive, self.work / "fixture", "drive root")

    def test_unc_path_rejected(self):
        self.assertUnsafe(Path(r"\\server\share\out"), self.work / "fixture", "local drive")

    def test_same_or_nested_roots_rejected(self):
        self.assertUnsafe(self.work / "x", self.work / "x", "distinct")
        self.assertUnsafe(self.work / "x", self.work / "x" / "fixture", "nested")
        self.assertUnsafe(self.work / "x" / "out", self.work / "x", "nested")

    def test_root_inside_source_rejected(self):
        self.assertUnsafe(self.source / "out", self.work / "fixture", "source")

    def test_root_containing_source_rejected(self):
        # the parent of the source tree exists; a new root cannot contain an existing tree, but test via fixture path
        self.assertUnsafe(self.work / "out", self.source / "fixture", "source")

    def test_root_inside_production_rejected(self):
        self.assertUnsafe(self.profile / "out", self.work / "fixture", "protected")
        self.assertUnsafe(self.work / "out", self.installed / "fixture", "protected")

    def test_root_equal_to_protected_ancestor_rejected(self):
        self.assertUnsafe(self.tmp / "local", self.work / "fixture", "protected")

    def test_root_inside_not_ancestor_root_is_allowed(self):
        (self.tmp / "local" / "Temp").mkdir()
        self.check(self.tmp / "local" / "Temp" / "out", self.work / "fixture")

    def test_reparse_point_in_ancestors_rejected(self):
        target = self.tmp / "elsewhere"
        target.mkdir()
        link = self.work / "link"
        subprocess.run(["cmd", "/c", "mklink", "/J", str(link), str(target)], check=True, capture_output=True,
                       creationflags=subprocess.CREATE_NO_WINDOW)
        self.assertUnsafe(link / "out", self.work / "fixture", "reparse point")

    def test_non_canonical_short_name_rejected(self):
        long_dir = self.work / "a-long-directory-name-for-8dot3"
        long_dir.mkdir()
        short = paths.short_path(long_dir)
        if short is None or os.path.normcase(short) == os.path.normcase(str(long_dir)):
            self.skipTest("8.3 short names are not available on this volume")
        self.assertUnsafe(Path(short) / "out", self.work / "fixture", "canonical")



class ContainedFileTests(TempDirTestCase):
    """A file that must be governed by the source manifest (e.g. the registry) has to be a regular file that lies
    inside the source both lexically and after filesystem resolution, reached without any reparse point."""

    def setUp(self):
        super().setUp()
        self.source = self.tmp / "source"
        (self.source / "tools").mkdir(parents=True)
        self.inside = self.source / "tools" / "suites.json"
        self.inside.write_text("{}", encoding="utf-8")
        (self.tmp / "outside").mkdir()
        (self.tmp / "outside" / "suites.json").write_text("{}", encoding="utf-8")

    def assertRefused(self, path, fragment):
        with self.assertRaises(paths.UnsafeRootError) as ctx:
            paths.contained_file(path, self.source)
        self.assertIn(fragment, str(ctx.exception))

    def junction(self, link, target):
        import _winapi
        _winapi.CreateJunction(str(target), str(link))
        self.assertTrue(paths.is_reparse_point(link))

    def test_regular_file_inside_is_accepted_and_resolved(self):
        self.assertEqual(paths.contained_file(self.inside, self.source), Path(os.path.realpath(self.inside)))

    def test_file_outside_is_refused(self):
        self.assertRefused(self.tmp / "outside" / "suites.json", "inside")

    def test_dot_dot_escape_is_refused(self):
        self.assertRefused(self.source / "tools" / ".." / ".." / "outside" / "suites.json", "inside")

    def test_source_itself_is_refused(self):
        self.assertRefused(self.source, "inside")

    def test_junction_inside_the_source_pointing_outside_is_refused(self):
        self.junction(self.source / "linked", self.tmp / "outside")
        self.assertRefused(self.source / "linked" / "suites.json", "reparse point")

    def test_junction_inside_the_source_pointing_inside_is_refused_as_ambiguous(self):
        self.junction(self.source / "alias", self.source / "tools")
        self.assertRefused(self.source / "alias" / "suites.json", "reparse point")

    def test_directory_is_refused(self):
        self.assertRefused(self.source / "tools", "regular file")

    def test_missing_file_is_refused(self):
        self.assertRefused(self.source / "tools" / "absent.json", "not found")


if __name__ == "__main__":
    unittest.main()
