"""Headless execution: the runner and its self-tests must never open a console window on the desktop.

With "Let Windows decide" default-terminal delegation, a console program started without CREATE_NO_WINDOW from a
console-less parent receives a new console that is handed to Windows Terminal as a visible window; killing it then
reports 0x800700e8 (ERROR_NO_DATA). DETACHED_PROCESS has the same effect one generation later, because the venv
python.exe launcher starts the real interpreter as a child that then allocates its own console.
"""
import ast
import ctypes
import os
import sys
import unittest
from pathlib import Path

from tools.qualification.tests.support import PACKAGE, TempDirTestCase
from tools.qualification import winproc

SUBPROCESS_CALLS = {"Popen", "run", "call", "check_call", "check_output"}


def python_sources():
    return sorted(p for p in PACKAGE.rglob("*.py") if "__pycache__" not in p.parts)


class StaticHeadlessTests(unittest.TestCase):
    def test_every_subprocess_call_requests_no_window(self):
        offenders = []
        for path in python_sources():
            tree = ast.parse(path.read_text(encoding="utf-8"), filename=str(path))
            for node in ast.walk(tree):
                if not isinstance(node, ast.Call):
                    continue
                func = node.func
                name = func.attr if isinstance(func, ast.Attribute) else getattr(func, "id", None)
                owner = func.value.id if isinstance(func, ast.Attribute) and isinstance(func.value, ast.Name) else None
                if name not in SUBPROCESS_CALLS or owner != "subprocess":
                    continue
                flags = [k for k in node.keywords if k.arg == "creationflags"]
                text = ast.unparse(flags[0].value) if flags else ""
                if "NO_WINDOW" not in text and "0x08000000" not in text:
                    offenders.append(f"{path.relative_to(PACKAGE)}:{node.lineno}")
        self.assertEqual(offenders, [], "subprocess calls without CREATE_NO_WINDOW")

    def test_no_detached_process_flag_anywhere(self):
        offenders = [str(p.relative_to(PACKAGE)) for p in python_sources()
                     if "DETACHED_PROCESS" in p.read_text(encoding="utf-8")
                     and p.name != "test_headless.py"]
        self.assertEqual(offenders, [])

    def test_job_spawn_requests_no_window(self):
        self.assertTrue(winproc.SPAWN_FLAGS & winproc.CREATE_NO_WINDOW)
        self.assertEqual(winproc.CREATE_NO_WINDOW, 0x08000000)


class RuntimeHeadlessTests(TempDirTestCase):
    def test_job_children_and_grandchildren_have_no_visible_console(self):
        probe = ("import ctypes, subprocess, sys\n"
                 "def state(tag):\n"
                 "    h = ctypes.windll.kernel32.GetConsoleWindow()\n"
                 "    return f'{tag} {int(bool(h and ctypes.windll.user32.IsWindowVisible(h)))}'\n"
                 "print(state('child'))\n"
                 "r = subprocess.run([sys.executable, '-c', 'import ctypes; h = ctypes.windll.kernel32."
                 "GetConsoleWindow(); print(\"grandchild\", int(bool(h and ctypes.windll.user32."
                 "IsWindowVisible(h))))'], capture_output=True, text=True)\n"
                 "print(r.stdout.strip())\n")
        with winproc.Job() as job:
            proc = job.spawn([sys.executable, "-c", probe], cwd=self.tmp, env=dict(os.environ),
                             stdout_path=self.tmp / "o.txt", stderr_path=self.tmp / "e.txt")
            self.assertEqual(proc.wait(60), 0, (self.tmp / "e.txt").read_text(errors="replace"))
        self.assertEqual((self.tmp / "o.txt").read_text().split(), ["child", "0", "grandchild", "0"])


if __name__ == "__main__":
    unittest.main()
