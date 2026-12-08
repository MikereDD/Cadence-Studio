"""Read-only production inventory, quick checks and comparisons.

Nothing here creates, opens for writing, renames or deletes anything in production, and reparse points (the 61
production junctions) are never traversed: their identity is read with ``lstat`` and ``readlink`` only.

``ProductionTarget.real()`` resolves the Known Folder LocalAppData (never the possibly redirected environment
variable). ``ProductionTarget.synthetic(root)`` exists for the runner's self-tests only: it requires a marker file,
cannot overlap real production, reads its "Run value" from a JSON file and never touches the registry.
"""
import ctypes
import ctypes.wintypes as W
import datetime
import hashlib
import json
import os
import stat
import time
import winreg
from pathlib import Path

from . import paths, winproc

SYNTHETIC_MARKER = ".cadence-synthetic-production"
RUN_KEY = r"Software\Microsoft\Windows\CurrentVersion\Run"
RUN_VALUE_NAME = "Cadence Studio"
REAL_PROCESS_NAMES = ("cadencestudio.exe", "cadencestudio.updater.exe")
QUICK_AREAS = ("updates", "update-trust")
HASH_LIMIT = 512 * 1024 * 1024
REPARSE_TYPES = {0xA0000003: "mount-point(junction)", 0xA000000C: "symlink"}


class ProductionError(RuntimeError):
    pass


class _GUID(ctypes.Structure):
    _fields_ = [("a", W.DWORD), ("b", W.WORD), ("c", W.WORD), ("d", ctypes.c_ubyte * 8)]


def known_local_appdata():
    """FOLDERID_LocalAppData from the shell, independent of the LOCALAPPDATA environment variable."""
    folder = _GUID(0xF1B32785, 0x6FBA, 0x4FCF, (ctypes.c_ubyte * 8)(0x9D, 0x55, 0x7B, 0x8E, 0x7F, 0x15, 0x70, 0x91))
    out = ctypes.c_wchar_p()
    hr = ctypes.windll.shell32.SHGetKnownFolderPath(ctypes.byref(folder), 0, None, ctypes.byref(out))
    try:
        if hr != 0 or not out.value:
            raise ProductionError(f"SHGetKnownFolderPath(LocalAppData) failed: 0x{hr & 0xFFFFFFFF:08x}")
        return out.value
    finally:
        ctypes.windll.ole32.CoTaskMemFree(out)


class ProductionTarget:
    def __init__(self, mode, profile, installed, run_value_reader, process_names, extra_protected=(),
                 synthetic_root=None):
        self.mode = mode
        self.synthetic_root = synthetic_root
        self.profile = Path(profile)
        self.installed = Path(installed)
        self._run_value_reader = run_value_reader
        self._process_names = process_names
        self._extra_protected = list(extra_protected)

    @classmethod
    def real(cls):
        local = Path(known_local_appdata())
        return cls("real", local / "CadenceStudio", local / "Programs" / "Cadence Studio", _real_run_value,
                   lambda: REAL_PROCESS_NAMES, extra_protected=[local, Path(os.path.expanduser("~"))])

    @classmethod
    def synthetic(cls, root):
        root = Path(os.path.abspath(str(root)))
        real = cls.real()
        for protected in (real.profile, real.installed):
            if paths._inside_or_equal(root, protected) or paths._inside_or_equal(protected, root):
                raise ProductionError(f"synthetic production root {root} overlaps real production {protected}")
        if not (root / SYNTHETIC_MARKER).is_file():
            raise ProductionError(f"synthetic production root {root} lacks the {SYNTHETIC_MARKER} marker")

        def run_value():
            return json.loads((root / "run-value.json").read_text(encoding="utf-8"))["value"]

        def names():
            p = root / "process-names.json"
            if p.is_file():
                return tuple(n.lower() for n in json.loads(p.read_text(encoding="utf-8")))
            return ("cadence-synthetic-production.exe",)

        return cls("synthetic", root / "profile", root / "installed", run_value, names, synthetic_root=root)

    def run_value(self):
        return self._run_value_reader()

    def processes(self, owned_roots=(), use_snapshot=False):
        """Production-named processes not shown to run from an owned root, one observation each:
        {pid, name, created (0 = unknown), image ('' = unreadable), state, reason, identitySource} and, from a
        snapshot, {ppid, ancestors} (see ``winproc.ancestry_chain``).
        Fail-closed: a process is left out only when its image was read now, the process read is the one enumerated
        (same creation time), and the image lies under an owned root. Whether a reported process nevertheless belongs
        to the run is decided by the runner, which holds the Jobs (``runner.classify_observation``).

        ``use_snapshot`` (only after ``winproc.validate_snapshot`` succeeded): enumerate with one atomic snapshot,
        which carries each process's creation time and parent as of enumeration, so a process that is released
        before it can be opened still has an identity. If the snapshot is rejected, this sample falls back to Toolhelp
        enumeration (the r4 behaviour) and records ``snapshotError``."""
        names = set(self._process_names())
        owned = [paths._key(r) + os.sep for r in owned_roots]
        found, snapshot_error = [], None
        if use_snapshot:
            try:
                snapshot = winproc.system_snapshot()
            except winproc.SnapshotError as exc:
                snapshot, snapshot_error = None, str(exc)
            if snapshot is not None:
                for entry in snapshot.values():
                    if entry.name.lower() in names:
                        item = self._from_snapshot(snapshot, entry, owned)
                        if item is not None:
                            found.append(item)
                return sorted(found, key=lambda o: (o["pid"], o["created"]))
        for entry in winproc.list_processes():
            if entry.name.lower() not in names:
                continue
            seen = winproc.observe(entry.pid)
            image = seen["image"]
            if image and any(paths._key(image).startswith(o) for o in owned):
                continue
            item = {"pid": entry.pid, "name": entry.name, "created": seen["created"], "image": image,
                    "state": seen["state"], "reason": self._reason(seen, image), "identitySource": "toolhelp"}
            if snapshot_error is not None:
                item["snapshotError"] = snapshot_error
            found.append(item)
        return sorted(found, key=lambda o: (o["pid"], o["created"]))

    @staticmethod
    def _reason(seen, image):
        if seen["error"] is not None:
            return f"process could not be opened (error {seen['error']})"
        if not seen["created"]:
            return "creation time unreadable"
        if not image:
            return "image path unreadable"
        return "image outside the owned roots"

    @classmethod
    def _from_snapshot(cls, snapshot, entry, owned):
        """Observation of a snapshot entry. The enumerated identity is (pid, snapshot creation time); what is read
        now applies to it only when the PID still holds a process with that creation time."""
        seen = winproc.observe(entry.pid)
        image, state = "", seen["state"]
        if seen["error"] is not None:
            reason = cls._reason(seen, "")  # error 87: no process holds the PID, so the enumerated one has exited
        elif seen["created"] == entry.created:
            image = seen["image"]
            if image and any(paths._key(image).startswith(o) for o in owned):
                return None
            reason = cls._reason(seen, image)
        elif seen["created"]:
            # a live process can hold only one PID: another process holding it proves the enumerated one is gone
            state, reason = "exited", "PID now names a different process; the enumerated process has exited"
        else:
            state, reason = "unknown", "creation time unreadable; the process read may not be the one enumerated"
        return {"pid": entry.pid, "name": entry.name, "created": entry.created, "image": image, "state": state,
                "reason": reason, "identitySource": "snapshot", "ppid": entry.parent_pid,
                "ancestors": winproc.ancestry_chain(snapshot, entry)}

    def protected_roots(self):
        return paths.ProtectedRoots(no_overlap=[self.profile, self.installed], not_ancestor=self._extra_protected)


def _real_run_value():
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, RUN_KEY, 0, winreg.KEY_READ) as key:
            return winreg.QueryValueEx(key, RUN_VALUE_NAME)[0]
    except FileNotFoundError:
        return None


def _sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def reparse_record(path):
    """Identity of the reparse point itself; the target is never opened, listed or traversed."""
    st = os.lstat(path)
    try:
        target = os.readlink(path)
    except OSError as exc:
        target = "UNREADABLE: " + str(exc)
    tag = getattr(st, "st_reparse_tag", None)
    return {"tag": hex(tag) if tag is not None else None, "type": REPARSE_TYPES.get(tag, "other"),
            "attr": st.st_file_attributes, "id": st.st_ino, "mtime_ns": st.st_mtime_ns, "target": target}


def walk(root):
    """Directories, files (size, mtime, id, sha256) and reparse points under ``root``; reparse points not followed."""
    root = str(root)
    if not os.path.lexists(root):
        return {"exists": False}
    dirs, files, reparse, errors = {}, {}, {}, []
    if os.lstat(root).st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        return {"exists": True, "dirs": {}, "files": {}, "reparse": {".": reparse_record(root)}, "errors": []}
    stack = [root]
    while stack:
        current = stack.pop()
        try:
            st = os.lstat(current)
            dirs[os.path.relpath(current, root)] = {"id": st.st_ino, "mtime_ns": st.st_mtime_ns,
                                                    "attr": st.st_file_attributes}
            with os.scandir(current) as it:
                entries = list(it)
        except OSError as exc:
            errors.append([current, str(exc)])
            continue
        for entry in entries:
            rel = os.path.relpath(entry.path, root)
            try:
                st = os.lstat(entry.path)
                if st.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                    reparse[rel] = reparse_record(entry.path)
                elif stat.S_ISDIR(st.st_mode):
                    stack.append(entry.path)
                else:
                    record = {"size": st.st_size, "mtime_ns": st.st_mtime_ns, "id": st.st_ino}
                    record["sha256"] = _sha256(entry.path) if st.st_size <= HASH_LIMIT else None
                    files[rel] = record
            except OSError as exc:
                errors.append([entry.path, str(exc)])
    return {"exists": True, "dirs": dirs, "files": files, "reparse": reparse, "errors": errors}


def _now():
    return datetime.datetime.now().astimezone().isoformat()


def inventory(target, owned_roots=()):
    started = time.monotonic()
    data = {"schema": 1, "time": _now(), "mode": target.mode,
            "paths": {"profile": str(target.profile), "installed": str(target.installed)},
            "runValue": target.run_value(), "processes": target.processes(owned_roots), "roots": {}}
    for name, root in (("profile", target.profile), ("installed", target.installed)):
        data["roots"][name] = {"path": str(root), **walk(root)}
    prof = data["roots"]["profile"]
    summary = {n: {"dirs": len(r.get("dirs", {})), "files": len(r.get("files", {})),
                   "reparse": len(r.get("reparse", {})), "errors": len(r.get("errors", []))}
               for n, r in data["roots"].items()}
    summary["updatesTopLevel"] = sum(1 for k in prof.get("dirs", {}) if k.startswith("updates" + os.sep)
                                     and k.count(os.sep) == 1) + sum(
        1 for k in prof.get("reparse", {}) if k.startswith("updates" + os.sep) and k.count(os.sep) == 1)
    summary["updateTrustExists"] = os.path.lexists(target.profile / "update-trust")
    summary["seconds"] = round(time.monotonic() - started, 1)
    data["summary"] = summary
    return data


def _diff_maps(before, after):
    return {"added": sorted(set(after) - set(before)), "removed": sorted(set(before) - set(after)),
            "changed": sorted(k for k in set(before) & set(after) if before[k] != after[k])}


def _subset(mapping, area):
    prefix = area + os.sep
    return {k: v for k, v in mapping.items() if k == area or k.startswith(prefix)}


def quick_check(target, baseline, owned_roots=(), areas=QUICK_AREAS):
    """Re-walk the updater-relevant areas completely and re-read the identity of every baseline reparse point,
    top-level profile entries, the Run value and production processes. ``unchanged`` is False on any difference."""
    prof = baseline["roots"]["profile"]
    root = target.profile
    problems, diff = {}, {}
    for area in areas:
        current = walk(root / area)
        if current.get("exists"):
            rel = (lambda k, a=area: a if k == "." else a + os.sep + k)
            cur = {kind: {rel(k): v for k, v in current[kind].items()} for kind in ("dirs", "files", "reparse")}
            cur_errors = current["errors"]
        else:
            cur, cur_errors = {"dirs": {}, "files": {}, "reparse": {}}, []
        base = {kind: _subset(prof.get(kind, {}), area) for kind in ("dirs", "files", "reparse")}
        d = {kind: _diff_maps(base[kind], cur[kind]) for kind in ("dirs", "files", "reparse")}
        d["counts"] = {kind: [len(base[kind]), len(cur[kind])] for kind in ("dirs", "files", "reparse")}
        diff[area] = d
        if cur_errors or any(d[k]["added"] or d[k]["removed"] or d[k]["changed"] for k in ("dirs", "files", "reparse")):
            problems[area] = {k: {x: v[:20] for x, v in d[k].items()} for k in ("dirs", "files", "reparse")}
            if cur_errors:
                problems[area]["errors"] = cur_errors[:10]
    # identity of every reparse point recorded in the baseline (junction targets are never traversed)
    changed_rp = []
    for rel, record in prof.get("reparse", {}).items():
        path = root / rel
        now = reparse_record(path) if os.path.lexists(path) else None
        if now != record:
            changed_rp.append(rel)
    diff["reparse"] = {"count": len(prof.get("reparse", {})), "changed": changed_rp}
    if changed_rp:
        problems["reparse"] = changed_rp[:50]
    # top level of the profile
    try:
        top_now = sorted(os.listdir(root))
    except FileNotFoundError:
        top_now = None
    top_base = sorted({k.split(os.sep)[0] for k in list(prof.get("dirs", {})) + list(prof.get("files", {}))
                       + list(prof.get("reparse", {})) if k != "."})
    if top_now is None:
        problems["topLevel"] = "profile missing"
    else:
        changed_files = []
        for name in top_now:
            p = root / name
            if os.path.isfile(p) and not os.path.islink(p):
                st = os.lstat(p)
                now = {"size": st.st_size, "mtime_ns": st.st_mtime_ns, "id": st.st_ino, "sha256": _sha256(p)}
                if prof.get("files", {}).get(name) != now:
                    changed_files.append(name)
        if top_now != top_base or changed_files:
            problems["topLevel"] = {"now": top_now, "baseline": top_base, "changedFiles": changed_files}
    diff["topLevel"] = {"names": top_now}
    run_value = target.run_value()
    if run_value != baseline["runValue"]:
        problems["runValue"] = {"baseline": baseline["runValue"], "now": run_value}
    procs = target.processes(owned_roots)
    if procs:
        problems["processes"] = procs
    return {"time": _now(), "mode": target.mode, "unchanged": not problems, "problems": problems,
            "runValue": run_value, "processes": procs, "diff": diff}


def compare_inventories(a, b):
    """Full comparison of two inventories of the same target."""
    result = {"before": a["time"], "after": b["time"], "runValue": [a["runValue"], b["runValue"]],
              "processesAfter": b["processes"], "roots": {}}
    ok = a["mode"] == b["mode"] and a["runValue"] == b["runValue"] and not b["processes"]
    for name in sorted(set(a["roots"]) | set(b["roots"])):
        ra, rb = a["roots"].get(name, {}), b["roots"].get(name, {})
        r = {"exists": [ra.get("exists"), rb.get("exists")]}
        for kind in ("dirs", "files", "reparse"):
            r[kind] = _diff_maps(ra.get(kind, {}), rb.get(kind, {}))
            r[kind]["count"] = [len(ra.get(kind, {})), len(rb.get(kind, {}))]
        r["errors"] = [len(ra.get("errors", [])), len(rb.get("errors", []))]
        r["identical"] = (r["exists"][0] == r["exists"][1] and not any(
            r[k]["added"] or r[k]["removed"] or r[k]["changed"] for k in ("dirs", "files", "reparse"))
            and not rb.get("errors") and not ra.get("errors"))
        ok = ok and r["identical"]
        result["roots"][name] = r
    result["identical"] = ok
    return result
