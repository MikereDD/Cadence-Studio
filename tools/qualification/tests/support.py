"""Shared helpers for the qualification self-tests (stdlib unittest only)."""
import atexit
import ctypes
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from ctypes import wintypes
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
PACKAGE = REPO / "tools" / "qualification"
FAKES = Path(__file__).resolve().parent / "fakes"

if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))

from tools.qualification import watcher, winproc  # noqa: E402  (needs REPO on sys.path)


# --------------------------------------------------------------------------- cleanup of synthetic processes
# Self-tests start synthetic watchers and synthetic suite processes. Their cleanup is registered *before* anything can
# fail, runs through unittest's addCleanup (also after a failed setUp or assertion), and is backed by an exit-time
# safety net for interruptions (KeyboardInterrupt) where unittest skips cleanups. Only processes the test itself
# recorded are ever terminated, and only after their PID *and* creation time have been verified.

_PENDING = {}


def register_cleanup(testcase, function):
    """Run ``function`` once: as a unittest cleanup, or at interpreter exit if the test never got that far."""
    token = object()
    _PENDING[token] = function

    def run_once():
        pending = _PENDING.pop(token, None)
        if pending is not None:
            pending()
    testcase.addCleanup(run_once)
    return run_once


@atexit.register
def _run_pending_cleanups():
    while _PENDING:
        _, function = _PENDING.popitem()
        try:
            function()
        except Exception as exc:  # report, then continue with the remaining cleanups
            print(f"self-test cleanup at exit failed: {type(exc).__name__}: {exc}", file=sys.stderr)


_kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
_kernel32.OpenProcess.restype = wintypes.HANDLE
_kernel32.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
_kernel32.TerminateProcess.argtypes = (wintypes.HANDLE, wintypes.UINT)
_kernel32.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
_kernel32.CloseHandle.argtypes = (wintypes.HANDLE,)
_PROCESS_TERMINATE = 0x0001


def terminate_identity(identity, wait_ms=10000):
    """Terminate one test-recorded process if, and only if, the same process (PID + creation time) still runs.
    Returns True when it was terminated here."""
    handle = _kernel32.OpenProcess(_PROCESS_TERMINATE | winproc.PROCESS_QUERY_LIMITED_INFORMATION |
                                   winproc.SYNCHRONIZE, False, identity.pid)
    if not handle:
        return False
    try:
        current = winproc._identity_from_handle(identity.pid, handle)
        if current is None or current.created != identity.created:
            return False  # the PID now belongs to a different process: never touch it
        if _kernel32.WaitForSingleObject(handle, 0) != winproc.WAIT_TIMEOUT:
            return False  # already exited
        _kernel32.TerminateProcess(handle, 1)
        _kernel32.WaitForSingleObject(handle, wait_ms)
        return True
    finally:
        _kernel32.CloseHandle(handle)


def watcher_identity(events_path):
    """Identity a watcher recorded for itself in its watch-start event, or None."""
    start = next((e for e in watcher.read_events(events_path) if e.get("event") == "watch-start"), None)
    return winproc.ProcessIdentity(**start["watcher"]) if start else None


def stop_watcher_of(events_path, seconds=15.0):
    """Stop a test's watcher the authorized way (stop file); terminate it by identity only if it ignores that."""
    identity = watcher_identity(events_path)
    if identity is None or not winproc.is_alive(identity):
        return
    if not watcher.stop_file(events_path).exists():
        watcher.request_stop(events_path)
    deadline = time.monotonic() + seconds
    while winproc.is_alive(identity) and time.monotonic() < deadline:
        time.sleep(0.1)
    terminate_identity(identity)


def recorded_identities(output):
    """Every process identity a synthetic run recorded in its evidence (ownership.json and commands.json)."""
    output, found = Path(output), {}
    for name in ("ownership.json", "commands.json"):
        try:
            data = json.loads((output / name).read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        records = data.get("identities", []) if isinstance(data, dict) else [
            i for r in data for i in (r.get("ownedIdentities") or []) + (r.get("leftovers") or []) +
            ([r["rootProcess"]] if r.get("rootProcess") else [])]
        for i in records:
            found[(i["pid"], i["created"])] = winproc.ProcessIdentity(i["pid"], i["created"], i.get("image", ""))
    return list(found.values())


def stop_synthetic_run(output):
    """Cleanup for a synthetic matrix run: stop its watcher, then any recorded synthetic process still alive."""
    stop_watcher_of(Path(output) / "watcher.jsonl")
    for identity in recorded_identities(output):
        terminate_identity(identity)


def start_synthetic_watcher(testcase, out, synthetic_root, owner=None):
    """Start a watcher on a synthetic production root for ``testcase``; its cleanup is registered before it starts."""
    owner = owner or winproc.identify(os.getpid())
    argv = watcher.command(out, synthetic_root=synthetic_root, owned_roots=[], owner=owner, interval=0.1,
                           heartbeat=0.3)
    started = []

    def cleanup():
        stop_watcher_of(out)
        for proc in started:
            if proc.poll() is None:
                proc.kill()  # our own direct child (the interpreter launcher), never anything else
            proc.wait(20)
    register_cleanup(testcase, cleanup)
    started.append(subprocess.Popen(argv, cwd=REPO, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                    env=dict(os.environ, PYTHONDONTWRITEBYTECODE="1"),
                                    creationflags=subprocess.CREATE_NO_WINDOW))
    deadline = time.monotonic() + 30
    while not any(e.get("event") == "heartbeat" for e in watcher.read_events(out)):
        if time.monotonic() > deadline:
            raise AssertionError(f"synthetic watcher did not start: {out}")
        time.sleep(0.05)
    return started[0]


class TempDirTestCase(unittest.TestCase):
    """Gives each test a private scratch directory under the system temp directory, removed afterwards."""

    def setUp(self):
        super().setUp()
        self.tmp = Path(tempfile.mkdtemp(prefix="cadence-q1-selftest-")).resolve()
        self.addCleanup(self._cleanup)

    def _cleanup(self):
        remove_tree_no_follow(self.tmp)


def remove_tree_no_follow(root, seconds=15.0):
    """Delete a test-owned tree without ever following a reparse point (links are unlinked, never traversed).
    Re-walks for a bounded time when Windows reports a directory as not yet empty (a just-closed file can linger
    while an antivirus or the process rundown still holds it); then fails loudly and leaves the tree for inspection."""
    import time
    root = Path(root)
    deadline = time.monotonic() + seconds
    while os.path.lexists(root):
        try:
            _remove_tree_once(root)
        except OSError as exc:
            if getattr(exc, "winerror", None) not in (145, 32, 5) or time.monotonic() > deadline:
                raise
            time.sleep(0.2)


def _remove_tree_once(root):
    for current, dirs, files in os.walk(root, topdown=False, followlinks=False):
        for name in files:
            path = os.path.join(current, name)
            os.chmod(path, 0o666)
            _remove_with_retry(path)
        for name in dirs:
            path = os.path.join(current, name)
            if os.path.islink(path) or _is_junction(path):
                os.rmdir(path) if _is_junction(path) else os.unlink(path)
            else:
                os.rmdir(path)
    os.rmdir(root)


def _remove_with_retry(path, seconds=10.0):
    """Windows may keep a just-terminated process's file open for a moment after the job reports empty
    (process rundown / scanners). Retry sharing violations for a bounded time, then fail loudly."""
    import time
    deadline = time.monotonic() + seconds
    while True:
        try:
            os.remove(path)
            return
        except PermissionError:
            if time.monotonic() > deadline:
                raise
            time.sleep(0.1)


def _is_junction(path):
    isj = getattr(os.path, "isjunction", None)
    if isj is not None:
        return isj(path)
    import stat
    try:
        return bool(os.lstat(path).st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT)
    except OSError:
        return False


def write_json(path, value):
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    Path(path).write_text(json.dumps(value, indent=2), encoding="utf-8")


def load_repo_registry_dict():
    return json.loads((PACKAGE / "suites.json").read_text(encoding="utf-8"))


def copy_file(src, dst):
    Path(dst).parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(src, dst)


def renamed_python(directory, name):
    """A copy of the base interpreter under a unique image name (stand-in for a named process in self-tests).
    Returns (image, env) where env lets the copy find its standard library and DLLs."""
    directory = Path(directory)
    directory.mkdir(parents=True, exist_ok=True)
    image = directory / name
    shutil.copyfile(os.path.join(sys.base_prefix, "python.exe"), image)
    env = dict(os.environ, PYTHONHOME=sys.base_prefix, PATH=sys.base_prefix + os.pathsep + os.environ.get("PATH", ""))
    return image, env
