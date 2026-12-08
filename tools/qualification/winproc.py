"""Windows process ownership: Job Objects and PID + creation-time identity (stdlib ctypes only).

Every command the runner starts is created directly inside a Job Object (``PROC_THREAD_ATTRIBUTE_JOB_LIST``), so every
descendant is owned from its first instruction and cannot break away. Ownership questions are answered by the job,
not by polling a process tree. A process identity is (PID, creation time, image); a PID that now belongs to a process
with a different creation time is treated as a different process, i.e. the original has exited.

An exited process whose handle is still held somewhere remains openable: its creation time is readable, its image path
is not (ERROR_GEN_FAILURE), and it is signalled. A missing image is therefore never taken as proof of exit; exit is
established only by the signalled process object, a different creation time at the PID, or a PID that names no
process (ERROR_INVALID_PARAMETER). See ``observe`` and ``exit_state``.

Ownership evidence (R2). Polling a Job's PID list misses members that start and are released between polls, so each Job
also has an I/O completion port, associated before its first process exists. Its JOB_OBJECT_MSG_NEW_PROCESS messages
are *supplemental*: Windows documents that their delivery is not guaranteed and that the PID may already be recycled.
Every source (spawn, port, poll, explicit verification) records a process only after opening it and confirming
IsProcessInJob on that handle, and the handle is retained until the Job is released, so a recorded PID cannot be
reused meanwhile and the recorded lifetime (creation and exit time) stays readable. Job accounting (TotalProcesses)
shows how many members were never recorded; it is evidence only.

Atomic snapshots (``system_snapshot``) list every process with its creation time and parent PID in one call
(NtQuerySystemInformation). Those fields are not a documented Win32 contract, so records are parsed with strict
boundary checks and the snapshot is trusted only after ``validate_snapshot`` agrees with GetProcessTimes, Toolhelp and
a controlled child process on this host. Callers fall back to Toolhelp enumeration (r4 behaviour) otherwise.
"""
import ctypes
import ctypes.wintypes as W
import msvcrt
import os
import shutil
import struct
import subprocess
import sys
import threading
from dataclasses import dataclass
from typing import NamedTuple

k32 = ctypes.WinDLL("kernel32", use_last_error=True)

PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
SYNCHRONIZE = 0x00100000
WAIT_OBJECT_0 = 0
WAIT_TIMEOUT = 0x102
ERROR_INVALID_PARAMETER = 87  # OpenProcess: no process holds this PID
INFINITE = 0xFFFFFFFF
TH32CS_SNAPPROCESS = 0x2
EXTENDED_STARTUPINFO_PRESENT = 0x00080000
CREATE_UNICODE_ENVIRONMENT = 0x00000400
CREATE_NO_WINDOW = 0x08000000
STARTF_USESTDHANDLES = 0x100
PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x20002
PROC_THREAD_ATTRIBUTE_JOB_LIST = 0x2000D
JOB_BASIC_ACCOUNTING = 1
JOB_BASIC_PROCESS_ID_LIST = 3
JOB_EXTENDED_LIMIT = 9
JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000
JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x0800
JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK = 0x1000
JOB_ASSOCIATE_COMPLETION_PORT = 7
JOB_OBJECT_MSG_ACTIVE_PROCESS_ZERO = 4
JOB_OBJECT_MSG_NEW_PROCESS = 6
JOB_OBJECT_MSG_EXIT_PROCESS = 7
JOB_OBJECT_MSG_ABNORMAL_EXIT_PROCESS = 8
CREATE_SUSPENDED = 0x4
SYSTEM_PROCESS_INFORMATION = 5
STATUS_INFO_LENGTH_MISMATCH = -0x3FFFFFFC  # 0xC0000004 as NTSTATUS
SNAPSHOT_RECORD_SIZE = 0x100  # sizeof(SYSTEM_PROCESS_INFORMATION) on x64
_PORT_KEY, _WAKE_KEY = 1, 2
NOT_A_MEMBER = "not a member of this Job (PID reused or never a member)"
INVALID_HANDLE_VALUE = W.HANDLE(-1).value
# Headless: a console child of a console-less parent must not get a visible console (Windows Terminal handoff).
SPAWN_FLAGS = CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW


class PROCESSENTRY32W(ctypes.Structure):
    _fields_ = [("dwSize", W.DWORD), ("cntUsage", W.DWORD), ("th32ProcessID", W.DWORD),
                ("th32DefaultHeapID", ctypes.c_size_t), ("th32ModuleID", W.DWORD), ("cntThreads", W.DWORD),
                ("th32ParentProcessID", W.DWORD), ("pcPriClassBase", W.LONG), ("dwFlags", W.DWORD),
                ("szExeFile", W.WCHAR * 260)]


class STARTUPINFOW(ctypes.Structure):
    _fields_ = [("cb", W.DWORD), ("lpReserved", W.LPWSTR), ("lpDesktop", W.LPWSTR), ("lpTitle", W.LPWSTR),
                ("dwX", W.DWORD), ("dwY", W.DWORD), ("dwXSize", W.DWORD), ("dwYSize", W.DWORD),
                ("dwXCountChars", W.DWORD), ("dwYCountChars", W.DWORD), ("dwFillAttribute", W.DWORD),
                ("dwFlags", W.DWORD), ("wShowWindow", W.WORD), ("cbReserved2", W.WORD),
                ("lpReserved2", ctypes.c_void_p), ("hStdInput", W.HANDLE), ("hStdOutput", W.HANDLE),
                ("hStdError", W.HANDLE)]


class STARTUPINFOEXW(ctypes.Structure):
    _fields_ = [("StartupInfo", STARTUPINFOW), ("lpAttributeList", ctypes.c_void_p)]


class PROCESS_INFORMATION(ctypes.Structure):
    _fields_ = [("hProcess", W.HANDLE), ("hThread", W.HANDLE), ("dwProcessId", W.DWORD), ("dwThreadId", W.DWORD)]


class IO_COUNTERS(ctypes.Structure):
    _fields_ = [(name, ctypes.c_ulonglong) for name in ("ReadOperationCount", "WriteOperationCount",
                                                         "OtherOperationCount", "ReadTransferCount",
                                                         "WriteTransferCount", "OtherTransferCount")]


class JOBOBJECT_BASIC_LIMIT_INFORMATION(ctypes.Structure):
    _fields_ = [("PerProcessUserTimeLimit", ctypes.c_longlong), ("PerJobUserTimeLimit", ctypes.c_longlong),
                ("LimitFlags", W.DWORD), ("MinimumWorkingSetSize", ctypes.c_size_t),
                ("MaximumWorkingSetSize", ctypes.c_size_t), ("ActiveProcessLimit", W.DWORD),
                ("Affinity", ctypes.c_size_t), ("PriorityClass", W.DWORD), ("SchedulingClass", W.DWORD)]


class JOBOBJECT_EXTENDED_LIMIT_INFORMATION(ctypes.Structure):
    _fields_ = [("BasicLimitInformation", JOBOBJECT_BASIC_LIMIT_INFORMATION), ("IoInfo", IO_COUNTERS),
                ("ProcessMemoryLimit", ctypes.c_size_t), ("JobMemoryLimit", ctypes.c_size_t),
                ("PeakProcessMemoryUsed", ctypes.c_size_t), ("PeakJobMemoryUsed", ctypes.c_size_t)]


class JOBOBJECT_BASIC_ACCOUNTING_INFORMATION(ctypes.Structure):
    _fields_ = [("TotalUserTime", ctypes.c_longlong), ("TotalKernelTime", ctypes.c_longlong),
                ("ThisPeriodTotalUserTime", ctypes.c_longlong), ("ThisPeriodTotalKernelTime", ctypes.c_longlong),
                ("TotalPageFaultCount", W.DWORD), ("TotalProcesses", W.DWORD), ("ActiveProcesses", W.DWORD),
                ("TotalTerminatedProcesses", W.DWORD)]


class JOBOBJECT_ASSOCIATE_COMPLETION_PORT(ctypes.Structure):
    _fields_ = [("CompletionKey", ctypes.c_void_p), ("CompletionPort", W.HANDLE)]


def _sig(fn, restype, *argtypes):
    fn.restype = restype
    fn.argtypes = argtypes
    return fn


_OpenProcess = _sig(k32.OpenProcess, W.HANDLE, W.DWORD, W.BOOL, W.DWORD)
_CloseHandle = _sig(k32.CloseHandle, W.BOOL, W.HANDLE)
_GetProcessTimes = _sig(k32.GetProcessTimes, W.BOOL, W.HANDLE, ctypes.POINTER(W.FILETIME),
                        ctypes.POINTER(W.FILETIME), ctypes.POINTER(W.FILETIME), ctypes.POINTER(W.FILETIME))
_QueryFullProcessImageNameW = _sig(k32.QueryFullProcessImageNameW, W.BOOL, W.HANDLE, W.DWORD, W.LPWSTR,
                                   ctypes.POINTER(W.DWORD))
_WaitForSingleObject = _sig(k32.WaitForSingleObject, W.DWORD, W.HANDLE, W.DWORD)
_IsProcessInJob = _sig(k32.IsProcessInJob, W.BOOL, W.HANDLE, W.HANDLE, ctypes.POINTER(W.BOOL))
_GetExitCodeProcess = _sig(k32.GetExitCodeProcess, W.BOOL, W.HANDLE, ctypes.POINTER(W.DWORD))
_CreateToolhelp32Snapshot = _sig(k32.CreateToolhelp32Snapshot, W.HANDLE, W.DWORD, W.DWORD)
_Process32FirstW = _sig(k32.Process32FirstW, W.BOOL, W.HANDLE, ctypes.POINTER(PROCESSENTRY32W))
_Process32NextW = _sig(k32.Process32NextW, W.BOOL, W.HANDLE, ctypes.POINTER(PROCESSENTRY32W))
_CreateJobObjectW = _sig(k32.CreateJobObjectW, W.HANDLE, ctypes.c_void_p, W.LPCWSTR)
_SetInformationJobObject = _sig(k32.SetInformationJobObject, W.BOOL, W.HANDLE, ctypes.c_int, ctypes.c_void_p,
                                W.DWORD)
_QueryInformationJobObject = _sig(k32.QueryInformationJobObject, W.BOOL, W.HANDLE, ctypes.c_int, ctypes.c_void_p,
                                  W.DWORD, ctypes.POINTER(W.DWORD))
_TerminateJobObject = _sig(k32.TerminateJobObject, W.BOOL, W.HANDLE, W.UINT)
_InitializeProcThreadAttributeList = _sig(k32.InitializeProcThreadAttributeList, W.BOOL, ctypes.c_void_p,
                                          W.DWORD, W.DWORD, ctypes.POINTER(ctypes.c_size_t))
_UpdateProcThreadAttribute = _sig(k32.UpdateProcThreadAttribute, W.BOOL, ctypes.c_void_p, W.DWORD,
                                  ctypes.c_size_t, ctypes.c_void_p, ctypes.c_size_t, ctypes.c_void_p,
                                  ctypes.c_void_p)
_DeleteProcThreadAttributeList = _sig(k32.DeleteProcThreadAttributeList, None, ctypes.c_void_p)
_CreateIoCompletionPort = _sig(k32.CreateIoCompletionPort, W.HANDLE, W.HANDLE, W.HANDLE, ctypes.c_size_t, W.DWORD)
_GetQueuedCompletionStatus = _sig(k32.GetQueuedCompletionStatus, W.BOOL, W.HANDLE, ctypes.POINTER(W.DWORD),
                                  ctypes.POINTER(ctypes.c_size_t), ctypes.POINTER(ctypes.c_void_p), W.DWORD)
_PostQueuedCompletionStatus = _sig(k32.PostQueuedCompletionStatus, W.BOOL, W.HANDLE, W.DWORD, ctypes.c_size_t,
                                   ctypes.c_void_p)
_TerminateProcess = _sig(k32.TerminateProcess, W.BOOL, W.HANDLE, W.UINT)
try:
    _NtQuerySystemInformation = _sig(ctypes.WinDLL("ntdll").NtQuerySystemInformation, ctypes.c_long, ctypes.c_int,
                                     ctypes.c_void_p, ctypes.c_ulong, ctypes.POINTER(ctypes.c_ulong))
except (OSError, AttributeError):  # API availability is checked at run time; absence disables snapshots
    _NtQuerySystemInformation = None
_CreateProcessW = _sig(k32.CreateProcessW, W.BOOL, W.LPCWSTR, W.LPWSTR, ctypes.c_void_p, ctypes.c_void_p, W.BOOL,
                       W.DWORD, ctypes.c_void_p, W.LPCWSTR, ctypes.POINTER(STARTUPINFOEXW),
                       ctypes.POINTER(PROCESS_INFORMATION))


def _check(ok, what):
    if not ok:
        raise ctypes.WinError(ctypes.get_last_error(), what)


@dataclass(frozen=True)
class ProcessIdentity:
    pid: int
    created: int
    image: str

    def as_dict(self):
        return {"pid": self.pid, "created": self.created, "image": self.image}


@dataclass(frozen=True)
class ProcessEntry:
    pid: int
    parent_pid: int
    name: str


def _filetime(ft):
    return (ft.dwHighDateTime << 32) | ft.dwLowDateTime


def _open(pid):
    return _OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, False, pid)


def _identity_from_handle(pid, handle):
    created, exited, kernel, user = W.FILETIME(), W.FILETIME(), W.FILETIME(), W.FILETIME()
    if not _GetProcessTimes(handle, ctypes.byref(created), ctypes.byref(exited), ctypes.byref(kernel),
                            ctypes.byref(user)):
        return None
    size = W.DWORD(32768)
    buf = ctypes.create_unicode_buffer(size.value)
    image = buf.value if _QueryFullProcessImageNameW(handle, 0, buf, ctypes.byref(size)) else ""
    return ProcessIdentity(pid=pid, created=_filetime(created), image=image)


def _process_times(handle):
    """(creation, exit) FILETIME integers from a process handle; exit is 0 while it runs. None on failure."""
    created, exited, kernel, user = W.FILETIME(), W.FILETIME(), W.FILETIME(), W.FILETIME()
    if not _GetProcessTimes(handle, ctypes.byref(created), ctypes.byref(exited), ctypes.byref(kernel),
                            ctypes.byref(user)):
        return None
    return _filetime(created), _filetime(exited)


def identify(pid):
    """Identity of a process that currently holds ``pid``, or None when it cannot be opened."""
    handle = _open(pid)
    if not handle:
        return None
    try:
        return _identity_from_handle(pid, handle)
    finally:
        _CloseHandle(handle)


def is_alive(identity):
    """True only while the *same* process (PID and creation time) is still running."""
    handle = _open(identity.pid)
    if not handle:
        return False
    try:
        current = _identity_from_handle(identity.pid, handle)
        if current is None or current.created != identity.created:
            return False
        return _WaitForSingleObject(handle, 0) == WAIT_TIMEOUT
    finally:
        _CloseHandle(handle)


def _state_of(handle):
    result = _WaitForSingleObject(handle, 0)
    return "exited" if result == WAIT_OBJECT_0 else "running" if result == WAIT_TIMEOUT else "unknown"


def observe(pid):
    """What can be established now about the process holding ``pid``:
    {created (0 = unknown), image ('' = unreadable), state ('running' | 'exited' | 'unknown'), error (OpenProcess
    error or None)}. 'exited' requires a signalled process object or a PID that names no process."""
    handle = _open(pid)
    if not handle:
        error = ctypes.get_last_error()
        return {"created": 0, "image": "", "state": "exited" if error == ERROR_INVALID_PARAMETER else "unknown",
                "error": error}
    try:
        identity = _identity_from_handle(pid, handle)
        return {"created": identity.created if identity else 0, "image": identity.image if identity else "",
                "state": _state_of(handle), "error": None}
    finally:
        _CloseHandle(handle)


def exit_state(identity):
    """'exited' only when it is positively established that the process with exactly this identity is gone: its
    object is signalled, the PID now names a process with a different creation time, or the PID names no process.
    'running' while it runs; 'unknown' whenever neither can be shown (e.g. access denied)."""
    handle = _open(identity.pid)
    if not handle:
        return "exited" if ctypes.get_last_error() == ERROR_INVALID_PARAMETER else "unknown"
    try:
        current = _identity_from_handle(identity.pid, handle)
        if current is None:
            return "unknown"
        if current.created != identity.created:
            return "exited"
        return _state_of(handle)
    finally:
        _CloseHandle(handle)


def list_processes():
    snap = _CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)
    if snap is None or snap == INVALID_HANDLE_VALUE:
        raise ctypes.WinError(ctypes.get_last_error(), "CreateToolhelp32Snapshot")
    try:
        entry = PROCESSENTRY32W()
        entry.dwSize = ctypes.sizeof(PROCESSENTRY32W)
        result = []
        ok = _Process32FirstW(snap, ctypes.byref(entry))
        while ok:
            result.append(ProcessEntry(entry.th32ProcessID, entry.th32ParentProcessID, entry.szExeFile))
            ok = _Process32NextW(snap, ctypes.byref(entry))
        return result
    finally:
        _CloseHandle(snap)


class SnapshotError(Exception):
    """An atomic process snapshot is unavailable, malformed or inconsistent; callers fall back to r4 behaviour."""


class SnapshotEntry(NamedTuple):
    pid: int
    parent_pid: int
    created: int
    name: str


def parse_process_information(data, base):
    """Parse a SystemProcessInformation buffer (``data``: the bytes actually returned; ``base``: the address the
    system wrote them to, which image-name pointers refer to). Every record must lie inside the buffer, start
    8-byte aligned and be at least one record long; names must have an even length no longer than their maximum and
    point inside the buffer; PIDs must be unique 32-bit values; every process but the idle process must have a
    creation time. Anything else raises SnapshotError: the layout is empirical, so the parser never guesses."""
    size = len(data)
    if size < SNAPSHOT_RECORD_SIZE:
        raise SnapshotError(f"buffer too small for a record ({size} bytes)")
    entries, offset = {}, 0
    while True:
        if offset + SNAPSHOT_RECORD_SIZE > size:
            raise SnapshotError(f"record at {offset} extends beyond the buffer ({size} bytes)")
        (nxt,) = struct.unpack_from("<I", data, offset)
        (created,) = struct.unpack_from("<q", data, offset + 32)
        name_len, name_max = struct.unpack_from("<HH", data, offset + 56)
        (name_ptr,) = struct.unpack_from("<Q", data, offset + 64)
        pid, ppid = struct.unpack_from("<QQ", data, offset + 80)
        if nxt:
            if nxt < SNAPSHOT_RECORD_SIZE:
                raise SnapshotError(f"record at {offset}: next offset {nxt} is smaller than a record")
            if nxt % 8:
                raise SnapshotError(f"record at {offset}: next offset {nxt} is not aligned")
            # the next record's bounds are checked at the top of the loop (the single record-boundary guard)
        if pid > 0xFFFFFFFF or ppid > 0xFFFFFFFF:
            raise SnapshotError(f"record at {offset}: process id out of range")
        if pid in entries:
            raise SnapshotError(f"record at {offset}: duplicate process id {pid}")
        if created < 0 or (pid != 0 and created == 0):
            raise SnapshotError(f"record at {offset}: invalid creation time for process {pid}")
        if name_len % 2 or name_len > name_max:
            raise SnapshotError(f"record at {offset}: invalid image name length")
        if name_ptr:
            at = name_ptr - base
            if at < 0 or at + name_len > size:
                raise SnapshotError(f"record at {offset}: image name outside the buffer")
            try:
                name = data[at:at + name_len].decode("utf-16-le")
            except UnicodeDecodeError as exc:
                raise SnapshotError(f"record at {offset}: image name is not UTF-16 ({exc})") from None
        elif name_len:
            raise SnapshotError(f"record at {offset}: image name has a length but no buffer")
        else:
            name = ""
        entries[pid] = SnapshotEntry(int(pid), int(ppid), int(created), name)
        if not nxt:
            return entries
        offset += nxt


def system_snapshot():
    """{pid: SnapshotEntry} for every process, taken atomically. Raises SnapshotError when the API is unavailable,
    fails, or returns anything ``parse_process_information`` rejects. Only trust it after ``validate_snapshot``."""
    if _NtQuerySystemInformation is None or ctypes.sizeof(ctypes.c_void_p) != 8:
        raise SnapshotError("NtQuerySystemInformation unavailable (or not a 64-bit process)")
    size = 1 << 20
    for _ in range(8):
        buf = ctypes.create_string_buffer(size)
        returned = ctypes.c_ulong(0)
        status = _NtQuerySystemInformation(SYSTEM_PROCESS_INFORMATION, buf, size, ctypes.byref(returned))
        if status == STATUS_INFO_LENGTH_MISMATCH:
            size = max(size * 2, returned.value + (1 << 16))
            continue
        if status != 0:
            raise SnapshotError(f"NtQuerySystemInformation failed (status {status & 0xFFFFFFFF:#010x})")
        if not 0 < returned.value <= size:
            raise SnapshotError(f"returned length {returned.value} is outside the buffer")
        return parse_process_information(buf.raw[:returned.value], ctypes.addressof(buf))
    raise SnapshotError("the process list kept growing faster than the buffer")


def ancestry_chain(snapshot, entry, limit=16):
    """The parents of ``entry`` as found in the *same* snapshot, nearest first, without judging them:
    {pid, ppid, created, name} per present parent; {pid, absent: True} when the parent PID is not in the snapshot;
    {pid, cycle: True} when a PID repeats. Whether a link establishes identity is decided by the runner."""
    chain, seen, current = [], {entry.pid}, entry
    for _ in range(limit):
        ppid = current.parent_pid
        parent = snapshot.get(ppid) if ppid else None
        if parent is None:
            chain.append({"pid": ppid, "absent": True})
            break
        if ppid in seen:
            chain.append({"pid": ppid, "cycle": True})
            break
        seen.add(ppid)
        chain.append({"pid": parent.pid, "ppid": parent.parent_pid, "created": parent.created, "name": parent.name})
        current = parent
    return chain


def _spawn_suspended(image):
    """A headless child that never runs (created suspended); the caller terminates it."""
    si = STARTUPINFOEXW()
    si.StartupInfo.cb = ctypes.sizeof(STARTUPINFOW)
    pi = PROCESS_INFORMATION()
    command = ctypes.create_unicode_buffer(subprocess.list2cmdline([image]))
    _check(_CreateProcessW(image, command, None, None, False, CREATE_SUSPENDED | CREATE_NO_WINDOW, None, None,
                           ctypes.byref(si), ctypes.byref(pi)), f"CreateProcessW {image}")
    return pi


def validate_snapshot():
    """Self-validation of the snapshot layout on this host, before it is trusted:
    the API exists in a 64-bit process; a snapshot parses under the strict record checks; for this process and for a
    controlled child (created suspended, so it never runs) the snapshot's creation time equals GetProcessTimes, its
    parent PID equals Toolhelp's (and, for the child, this process), and its image name equals Toolhelp's.
    Returns {ok, reason, checks}; never raises. The child is always terminated."""
    checks = {}

    def failed(reason):
        return {"ok": False, "reason": reason, "checks": checks}

    if _NtQuerySystemInformation is None or ctypes.sizeof(ctypes.c_void_p) != 8:
        return failed("NtQuerySystemInformation unavailable (or not a 64-bit process)")
    image = sys.executable
    try:
        child = _spawn_suspended(image)
    except OSError as exc:
        return failed(f"controlled child could not be started: {exc}")
    try:
        try:
            snapshot = system_snapshot()
        except SnapshotError as exc:
            return failed(f"snapshot rejected: {exc}")
        toolhelp = {e.pid: e for e in list_processes()}
        me = identify(os.getpid())
        child_times = _process_times(child.hProcess)
        if me is None or child_times is None:
            return failed("reference creation times unavailable")
        expected = (("self", os.getpid(), me.created, None, None),
                    ("child", child.dwProcessId, child_times[0], os.getpid(), os.path.basename(image)))
        for label, pid, created, parent, name in expected:
            entry, tool = snapshot.get(pid), toolhelp.get(pid)
            checks[label] = {"pid": pid, "created": created,
                             "snapshotCreated": entry.created if entry else None,
                             "snapshotParent": entry.parent_pid if entry else None,
                             "snapshotName": entry.name if entry else None,
                             "toolhelpParent": tool.parent_pid if tool else None,
                             "toolhelpName": tool.name if tool else None}
            if entry is None or tool is None:
                return failed(f"{label}: process missing from the snapshot or from Toolhelp")
            if entry.created != created:
                return failed(f"{label}: snapshot creation time differs from GetProcessTimes")
            if entry.parent_pid != tool.parent_pid or (parent is not None and entry.parent_pid != parent):
                return failed(f"{label}: snapshot parent PID differs from Toolhelp / the creator")
            if entry.name.lower() != tool.name.lower() or (name is not None and entry.name.lower() != name.lower()):
                return failed(f"{label}: snapshot image name differs from Toolhelp / the started image")
        return {"ok": True, "reason": "", "checks": checks}
    except Exception as exc:  # validation must fail closed, never raise
        return failed(f"validation error: {type(exc).__name__}: {exc}")
    finally:
        _TerminateProcess(child.hProcess, 1)
        _WaitForSingleObject(child.hProcess, 5000)
        _CloseHandle(child.hThread)
        _CloseHandle(child.hProcess)


def _environment_block(env):
    items = sorted(env.items(), key=lambda kv: kv[0].upper())
    for key, value in items:
        if not key or "=" in key[1:] or "\0" in key or "\0" in str(value):
            raise ValueError(f"invalid environment entry {key!r}")
    return "".join(f"{k}={v}\0" for k, v in items) + "\0"


def resolve_executable(name, env):
    """Absolute path of an executable image (.exe only; CreateProcess cannot start scripts directly)."""
    path = name if os.path.isabs(name) else shutil.which(name, path=env.get("PATH") or env.get("Path"))
    if not path or not os.path.isfile(path):
        raise FileNotFoundError(f"executable not found: {name}")
    if not path.lower().endswith(".exe"):
        raise ValueError(f"only .exe images can be started directly: {path}")
    return os.path.abspath(path)


class OwnedProcess:
    def __init__(self, handle, pid, identity):
        self._handle = handle
        self.pid = pid
        self.identity = identity

    def wait(self, timeout_seconds=None):
        """Exit code, or None if the process is still running after ``timeout_seconds``."""
        ms = INFINITE if timeout_seconds is None else max(0, int(timeout_seconds * 1000))
        if _WaitForSingleObject(self._handle, ms) != WAIT_OBJECT_0:
            return None
        code = W.DWORD()
        _check(_GetExitCodeProcess(self._handle, ctypes.byref(code)), "GetExitCodeProcess")
        return code.value

    def poll(self):
        return self.wait(0)

    def close(self):
        if self._handle:
            _CloseHandle(self._handle)
            self._handle = None



class Job:
    """A kill-on-close Job Object that keeps its own ownership evidence. Closing it (including when the runner itself
    dies) terminates owned processes.

    Members are recorded through ``_admit`` only: the process is opened, IsProcessInJob must confirm it on that handle,
    and the handle is retained until ``release``. Sources: the spawned root ('spawn'), completion-port NEW_PROCESS
    messages ('port', supplemental: delivery is not guaranteed and the PID may be recycled), the PID-list poll
    ('poll'), and explicit verification of an observed identity ('member'). Failures are counted per source.
    ``evidence()`` reports them together with Job accounting; a count never proves or clears an individual process.
    """
    limit_flags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    release_timeout = 5.0
    _consumer_gate_initially_open = True
    _SOURCES = ("spawn", "port", "poll", "member")

    def __init__(self):
        self._lock = threading.RLock()
        self._ever, self._sources, self._retained = {}, {}, {}
        self._processes = []
        self._stats = {s: {"recorded": 0, "openFailed": {}, "unverified": 0} for s in self._SOURCES}
        self._stats["port"].update(newMessages=0, exitMessages=0, activeProcessZero=0, duplicateMessages=0)
        self._consumer_error = None
        self._released = None
        self._closing = threading.Event()
        self._consumer_gate = threading.Event()
        if self._consumer_gate_initially_open:
            self._consumer_gate.set()
        self._port = None
        self._handle = _CreateJobObjectW(None, None)
        _check(self._handle, "CreateJobObjectW")
        try:
            info = JOBOBJECT_EXTENDED_LIMIT_INFORMATION()
            info.BasicLimitInformation.LimitFlags = self.limit_flags
            _check(_SetInformationJobObject(self._handle, JOB_EXTENDED_LIMIT, ctypes.byref(info), ctypes.sizeof(info)),
                   "SetInformationJobObject")
            # associated before any process exists, so no member predates the port (documented association race)
            self._port = _CreateIoCompletionPort(INVALID_HANDLE_VALUE, None, 0, 1)
            _check(self._port, "CreateIoCompletionPort")
            assoc = JOBOBJECT_ASSOCIATE_COMPLETION_PORT(ctypes.c_void_p(_PORT_KEY), self._port)
            _check(_SetInformationJobObject(self._handle, JOB_ASSOCIATE_COMPLETION_PORT, ctypes.byref(assoc),
                                            ctypes.sizeof(assoc)), "SetInformationJobObject(completion port)")
        except BaseException:
            if self._port:
                _CloseHandle(self._port)
            _CloseHandle(self._handle)
            raise
        self._consumer = threading.Thread(target=self._consume, name="q1-job-port", daemon=True)
        self._consumer.start()

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()

    # ------------------------------------------------------------------ evidence sources
    def _consume(self):
        message, key, overlapped = W.DWORD(), ctypes.c_size_t(), ctypes.c_void_p()
        try:
            while not self._closing.is_set():
                self._consumer_gate.wait()
                port = self._port
                if self._closing.is_set() or not port:
                    break
                if not _GetQueuedCompletionStatus(port, ctypes.byref(message), ctypes.byref(key),
                                                  ctypes.byref(overlapped), 100):
                    continue  # timeout, or the port was closed by release (checked above)
                if key.value == _PORT_KEY:
                    self._on_message(message.value, overlapped.value or 0)
        except BaseException as exc:  # reported in evidence(); release() still frees everything
            self._consumer_error = f"{type(exc).__name__}: {exc}"

    def _on_message(self, message, pid):
        if message == JOB_OBJECT_MSG_NEW_PROCESS:
            self._count("newMessages")
            self._admit(pid, "port")
        elif message in (JOB_OBJECT_MSG_EXIT_PROCESS, JOB_OBJECT_MSG_ABNORMAL_EXIT_PROCESS):
            self._count("exitMessages")
        elif message == JOB_OBJECT_MSG_ACTIVE_PROCESS_ZERO:
            self._count("activeProcessZero")

    def _count(self, key, source="port"):
        with self._lock:
            self._stats[source][key] = self._stats[source].get(key, 0) + 1

    def _post(self, message, pid):
        """Queue a message as if the Job had sent it (self-tests: duplicated or unverified notifications)."""
        _check(_PostQueuedCompletionStatus(self._port, message, _PORT_KEY, ctypes.c_void_p(pid)),
               "PostQueuedCompletionStatus")

    def _admit(self, pid, source):
        """Record the process now holding ``pid`` if, and only if, IsProcessInJob confirms it on the opened handle;
        retain that handle. Returns (identity, None) or (None, problem)."""
        if self._closing.is_set() or not self._handle:
            return None, "job released"
        handle = _open(pid)
        if not handle:
            error = str(ctypes.get_last_error())
            with self._lock:
                failed = self._stats[source]["openFailed"]
                failed[error] = failed.get(error, 0) + 1
            return None, f"could not be opened (error {error})"
        keep = False
        try:
            identity = _identity_from_handle(pid, handle)
            if identity is None or not identity.created:
                with self._lock:
                    self._stats[source]["unverified"] += 1
                return None, "identity unreadable"
            inside = W.BOOL()
            if not self._handle or not _IsProcessInJob(handle, self._handle, ctypes.byref(inside)):
                with self._lock:
                    self._stats[source]["unverified"] += 1
                return None, "membership unverifiable"
            if not inside.value:
                with self._lock:
                    self._stats[source]["unverified"] += 1
                return None, NOT_A_MEMBER
            key = (pid, identity.created)
            with self._lock:
                if self._closing.is_set():
                    return None, "job released"
                if key in self._ever:
                    if source == "port" and "port" in self._sources.setdefault(key, set()):
                        self._stats["port"]["duplicateMessages"] += 1
                    self._sources[key].add(source)
                    if not self._ever[key].image and identity.image:
                        self._ever[key] = identity  # keep the first readable image
                    if key not in self._retained:
                        self._retained[key] = handle
                        keep = True
                    return self._ever[key], None
                self._ever[key] = identity
                self._retained[key] = handle
                self._sources[key] = {source}
                self._stats[source]["recorded"] += 1
                keep = True
                return identity, None
        finally:
            if not keep:
                _CloseHandle(handle)

    def _forget(self, identity):
        """Drop a record and its retained handle (self-tests: evidence the runner never obtained)."""
        with self._lock:
            key = (identity.pid, identity.created)
            handle = self._retained.pop(key, None)
            self._ever.pop(key, None)
            self._sources.pop(key, None)
        if handle:
            _CloseHandle(handle)

    # ------------------------------------------------------------------ processes
    def spawn(self, argv, *, cwd, env, stdout_path, stderr_path):
        exe = resolve_executable(str(argv[0]), env)
        command = ctypes.create_unicode_buffer(subprocess.list2cmdline([exe] + [str(a) for a in argv[1:]]))
        env_block = ctypes.create_unicode_buffer(_environment_block(env))
        with open(os.devnull, "rb") as stdin, open(stdout_path, "wb") as out, open(stderr_path, "wb") as err:
            handles = []
            for f in (stdin, out, err):
                h = msvcrt.get_osfhandle(f.fileno())
                os.set_handle_inheritable(h, True)
                handles.append(h)
            handle_array = (W.HANDLE * 3)(*handles)
            job_array = (W.HANDLE * 1)(self._handle)
            size = ctypes.c_size_t(0)
            _InitializeProcThreadAttributeList(None, 2, 0, ctypes.byref(size))
            attr_buf = ctypes.create_string_buffer(size.value)
            _check(_InitializeProcThreadAttributeList(attr_buf, 2, 0, ctypes.byref(size)),
                   "InitializeProcThreadAttributeList")
            try:
                _check(_UpdateProcThreadAttribute(attr_buf, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handle_array,
                                                  ctypes.sizeof(handle_array), None, None), "handle list")
                _check(_UpdateProcThreadAttribute(attr_buf, 0, PROC_THREAD_ATTRIBUTE_JOB_LIST, job_array,
                                                  ctypes.sizeof(job_array), None, None), "job list")
                si = STARTUPINFOEXW()
                si.StartupInfo.cb = ctypes.sizeof(STARTUPINFOEXW)
                si.StartupInfo.dwFlags = STARTF_USESTDHANDLES
                si.StartupInfo.hStdInput, si.StartupInfo.hStdOutput, si.StartupInfo.hStdError = handles
                si.lpAttributeList = ctypes.cast(attr_buf, ctypes.c_void_p)
                pi = PROCESS_INFORMATION()
                _check(_CreateProcessW(exe, command, None, None, True,
                                       SPAWN_FLAGS,
                                       ctypes.cast(env_block, ctypes.c_void_p), str(cwd), ctypes.byref(si),
                                       ctypes.byref(pi)), f"CreateProcessW {exe}")
            finally:
                _DeleteProcThreadAttributeList(attr_buf)
        _CloseHandle(pi.hThread)
        identity = _identity_from_handle(pi.dwProcessId, pi.hProcess)
        proc = OwnedProcess(pi.hProcess, pi.dwProcessId, identity)
        self._processes.append(proc)
        admitted, _ = self._admit(pi.dwProcessId, "spawn")
        if admitted is None and identity is not None:  # the root is ours by construction; keep the r4 record
            with self._lock:
                self._ever.setdefault((identity.pid, identity.created), identity)
                self._sources.setdefault((identity.pid, identity.created), set()).add("spawn")
        return proc

    def _pids(self):
        capacity = 4096
        buf = ctypes.create_string_buffer(8 + capacity * ctypes.sizeof(ctypes.c_size_t))
        _check(_QueryInformationJobObject(self._handle, JOB_BASIC_PROCESS_ID_LIST, buf, len(buf), None),
               "QueryInformationJobObject(ProcessIdList)")
        count = ctypes.c_uint32.from_buffer(buf, 4).value
        ids = (ctypes.c_size_t * count).from_buffer(buf, 8)
        return [int(i) for i in ids]

    def is_empty(self):
        """No active process remains in the job's accounting. Note: accounting can reach zero a few milliseconds
        before terminated processes are signalled; use ``all_exited`` for ownership decisions."""
        return self.active_count() == 0 and not self._pids()

    def all_exited(self):
        """Ownership answer: the job is empty and every identity ever observed in it has exited."""
        if not self.is_empty():
            return False
        return not any(is_alive(identity) for identity in self.ever_owned())

    def live_identities(self):
        """Identities of the processes currently in the job (recorded through ``_admit``). A member that cannot be
        opened is reported with created=0 and an '<unidentifiable>' image, never dropped; a PID that no longer names
        a member (reused since the list was read) is not ours and is skipped."""
        live = []
        for pid in self._pids():
            identity, problem = self._admit(pid, "poll")
            if identity is None:
                if problem != NOT_A_MEMBER:  # fail closed: unidentified members are reported, never dropped
                    live.append(ProcessIdentity(pid=pid, created=0, image="<unidentifiable>"))
                continue
            if is_alive(identity):
                live.append(identity)
        return live

    def accounting(self):
        info = JOBOBJECT_BASIC_ACCOUNTING_INFORMATION()
        _check(_QueryInformationJobObject(self._handle, JOB_BASIC_ACCOUNTING, ctypes.byref(info),
                                          ctypes.sizeof(info), None), "QueryInformationJobObject(Accounting)")
        return {"totalProcesses": info.TotalProcesses, "activeProcesses": info.ActiveProcesses}

    def active_count(self):
        return self.accounting()["activeProcesses"]

    def total_processes(self):
        return self.accounting()["totalProcesses"]

    def ever_owned(self):
        with self._lock:
            return list(self._ever.values())

    def member(self, pid, created):
        """The identity owned by this job with exactly this PID and creation time, or None.
        Either it was recorded earlier, or it is verified now: the process holding ``pid`` has creation time
        ``created`` and IsProcessInJob reports it in this job (this also works after the process has exited, as long
        as its object still exists). A verified identity is recorded. An unknown creation time is never a member."""
        if not created:
            return None
        with self._lock:
            known = self._ever.get((pid, created))
        if known is not None or not self._handle:
            return known
        identity, _ = self._admit(pid, "member")
        return identity if identity is not None and identity.created == created else None

    def retained_lifetimes(self, pid):
        """[{pid, created, exit}] for retained identities with this PID; exit is 0 while the process runs. A retained
        handle keeps the PID from being reused, so the interval [created, exit] belongs to that process alone."""
        result = []
        with self._lock:
            for (p, created), handle in self._retained.items():
                if p != pid:
                    continue
                times = _process_times(handle)
                if times is not None and times[0] == created:
                    result.append({"pid": p, "created": created, "exit": times[1]})
        return result

    def breakaway_allowed(self):
        """True when this Job lets children break away (or its limits cannot be read): ancestry is then ambiguous."""
        if not self._handle:
            return True
        info = JOBOBJECT_EXTENDED_LIMIT_INFORMATION()
        if not _QueryInformationJobObject(self._handle, JOB_EXTENDED_LIMIT, ctypes.byref(info), ctypes.sizeof(info),
                                          None):
            return True
        flags = info.BasicLimitInformation.LimitFlags
        return bool(flags & (JOB_OBJECT_LIMIT_BREAKAWAY_OK | JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK))

    def evidence(self):
        """Ownership evidence for the run record. ``unrecordedByAccounting`` = TotalProcesses - recorded identities:
        members that no source recorded. Evidence only: it never proves or clears an individual process."""
        accounting = self.accounting() if self._handle else {"totalProcesses": None, "activeProcesses": None}
        with self._lock:
            stats = json_copy(self._stats)
            recorded = len(self._ever)
            by_source = {s: sum(1 for v in self._sources.values() if s in v) for s in self._SOURCES}
            retained = len(self._retained)
        total = accounting["totalProcesses"]
        return {**accounting, "recordedIdentities": recorded, "recordedBySource": by_source,
                "unrecordedByAccounting": max(0, total - recorded) if total is not None else None,
                "retainedHandles": retained, **{s: stats[s] for s in self._SOURCES},
                "consumer": {"running": self._consumer.is_alive(), "error": self._consumer_error,
                             "gateOpen": self._consumer_gate.is_set()},
                "breakawayAllowed": self.breakaway_allowed(), "released": self._released}

    def terminate(self, exit_code=1):
        _check(_TerminateJobObject(self._handle, exit_code), "TerminateJobObject")

    def release(self, timeout=None):
        """Stop the port consumer, close the port and every retained handle. Idempotent; safe when the consumer has
        failed or is stuck (it is then reported, and everything is still closed). Returns a report."""
        with self._lock:
            if self._released is not None:
                return dict(self._released)
        self._closing.set()
        self._consumer_gate.set()
        if self._port:
            _PostQueuedCompletionStatus(self._port, 0, _WAKE_KEY, None)
        self._consumer.join(self.release_timeout if timeout is None else timeout)
        stopped = not self._consumer.is_alive()
        with self._lock:
            handles = list(self._retained.values())
            self._retained.clear()
            for handle in handles:
                _CloseHandle(handle)
            port_closed = True
            if self._port:
                port_closed = bool(_CloseHandle(self._port))
                self._port = None
            self._released = {"handlesReleased": len(handles), "retainedHandles": len(self._retained),
                              "portClosed": port_closed, "consumerStopped": stopped,
                              "consumerError": self._consumer_error}
            return dict(self._released)

    def close(self):
        self.release()
        for proc in self._processes:
            proc.close()
        if self._handle:
            _CloseHandle(self._handle)
            self._handle = None


def json_copy(value):
    """Deep copy of plain JSON-like evidence."""
    if isinstance(value, dict):
        return {k: json_copy(v) for k, v in value.items()}
    if isinstance(value, list):
        return [json_copy(v) for v in value]
    return value
