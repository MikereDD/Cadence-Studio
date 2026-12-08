"""Stand-in for `dotnet` and `node` in the runner self-tests. Behaviour comes from JSON files in the synthetic source:
  dotnet build <X.sln|X.csproj>      -> <file>.behaviour.json or <project dir>/behaviour.json  ("build_exit")
  dotnet run --project <X.csproj>    -> <project dir>/behaviour.json
  node <x.test.cjs>                  -> <x.test.cjs>.behaviour.json
Behaviour keys: pass, fail, exit, sleep, print[], refusal, spawn_leftover, write_production, touch_source,
kill_watcher, dump_env, build_exit, exited_child, released_child, announce_stale. Every suite start is appended to
$Q1_SELFTEST_STARTED_LOG.
exited_child / released_child / announce_stale feed tests/fakes/stale_enumeration_watcher.py (the R1 and R2 races, see
that file). Entries carry the identity captured while the process ran (pid, creation time, parent PID)."""
import json
import os
import shutil
import subprocess
import sys
import time
import ctypes
import ctypes.wintypes as W
from pathlib import Path

_k32 = ctypes.WinDLL("kernel32", use_last_error=True)
_k32.GetProcessTimes.argtypes = [W.HANDLE] + [ctypes.POINTER(W.FILETIME)] * 4
_k32.GetProcessTimes.restype = W.BOOL


def creation_time(handle):
    """Creation time read from the creator's own process handle (ground truth, independent of the runner)."""
    t = [W.FILETIME() for _ in range(4)]
    if not _k32.GetProcessTimes(int(handle), *[ctypes.byref(x) for x in t]):
        return 0
    return (t[0].dwHighDateTime << 32) | t[0].dwLowDateTime


def behaviour(path):
    p = Path(path)
    return json.loads(p.read_text(encoding="utf-8")) if p.is_file() else {}


def log_start(kind, name):
    log = os.environ.get("Q1_SELFTEST_STARTED_LOG")
    if log:
        with open(log, "a", encoding="utf-8") as f:
            f.write(f"{kind} {name}\n")


def add_stale_entries(path, entries, visible):
    """Entries the stale-enumeration watcher reports as enumerated (pid, name) until ``visible`` seconds from now."""
    p = Path(path)
    items = json.loads(p.read_text(encoding="utf-8")) if p.is_file() else []
    for entry in entries:
        item = dict(entry) if isinstance(entry, dict) else {"pid": entry[0], "name": entry[1]}
        item["until"] = time.time() + visible
        items.append(item)
    tmp = Path(str(p) + ".tmp")
    tmp.write_text(json.dumps(items), encoding="utf-8")
    os.replace(tmp, p)


def exited_child(spec):
    """Start a production-named interpreter copy (inside this command's Job, image under TEMP = the fixture root),
    let it exit, keep its process handle open (as the SignedInstall test held its updater's), and announce it to the
    stale-enumeration watcher: enumerated while alive, inspected after exit."""
    directory = Path(spec.get("directory") or os.environ["TEMP"]) / "exited-child"
    directory.mkdir(parents=True, exist_ok=True)
    image = directory / spec["name"]
    shutil.copyfile(os.path.join(sys.base_prefix, "python.exe"), image)
    env = dict(os.environ, PYTHONHOME=sys.base_prefix, PATH=sys.base_prefix + os.pathsep + os.environ.get("PATH", ""))
    code = f"import time; time.sleep({float(spec.get('lifetime', 0))})"
    child = subprocess.Popen([str(image), "-c", code], env=env, creationflags=subprocess.CREATE_NO_WINDOW)
    created = creation_time(child._handle)
    child.wait()  # exited; ``child`` keeps the process handle open until this tool exits
    add_stale_entries(spec["stale"], [{"pid": child.pid, "name": spec["name"], "created": created,
                                       "ppid": os.getpid()}], spec.get("visible", 1.0))
    print(f"exited child {child.pid}", flush=True)
    time.sleep(spec.get("hold", 2.0))


def released_child(spec):
    """R2: like ``exited_child``, but the last handle is closed once the child has exited, so the PID names no process
    when the watcher inspects it. The announced entry carries the identity captured while the child ran."""
    directory = Path(spec.get("directory") or os.environ["TEMP"]) / "released-child"
    directory.mkdir(parents=True, exist_ok=True)
    image = directory / spec["name"]
    shutil.copyfile(os.path.join(sys.base_prefix, "python.exe"), image)
    env = dict(os.environ, PYTHONHOME=sys.base_prefix, PATH=sys.base_prefix + os.pathsep + os.environ.get("PATH", ""))
    code = f"import time; time.sleep({float(spec.get('lifetime', 0))})"
    child = subprocess.Popen([str(image), "-c", code], env=env, creationflags=subprocess.CREATE_NO_WINDOW)
    created = creation_time(child._handle)
    child.wait()
    pid = child.pid
    child._handle.Close()  # the creator lets go: nothing in this process keeps the exited child alive
    add_stale_entries(spec["stale"], [{"pid": pid, "name": spec["name"], "created": created, "ppid": os.getpid()}],
                      spec.get("visible", 1.0))
    print(f"released child {pid}", flush=True)
    time.sleep(spec.get("hold", 2.0))


def act(b, name):
    if b.get("dump_env"):
        keys = ("TEMP", "TMP", "TMPDIR", "LOCALAPPDATA", "CADENCE_V2_TEST_PROFILE", "CADENCE_UPDATE_ISOLATION_ROOT",
                "CADENCE_AUDIO_DIAGNOSTICS", "MSBUILDDISABLENODEREUSE", "DOTNET_CLI_USE_MSBUILD_SERVER")
        Path(b["dump_env"]).write_text(json.dumps({k: os.environ.get(k) for k in keys}), encoding="utf-8")
    if b.get("write_production"):
        target = Path(b["write_production"])
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text("written by a misbehaving suite", encoding="utf-8")
    if b.get("touch_source"):
        with open(b["touch_source"], "a", encoding="utf-8") as f:
            f.write("\n// drift\n")
    if b.get("kill_watcher"):
        for line in Path(b["kill_watcher"]).read_text(encoding="utf-8").splitlines():
            event = json.loads(line)
            if event.get("event") == "watch-start":
                os.kill(event["watcher"]["pid"], 9)
                break
    if b.get("spawn_leftover"):
        child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(120)"],
                                 creationflags=subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.CREATE_NO_WINDOW)
        print(f"spawned leftover {child.pid}", flush=True)
    if b.get("exited_child"):
        exited_child(b["exited_child"])
    if b.get("released_child"):
        released_child(b["released_child"])
    if b.get("announce_stale"):
        spec = b["announce_stale"]
        add_stale_entries(spec["stale"], spec["entries"], spec.get("visible", 1.0))
        time.sleep(spec.get("hold", 2.0))
    for i in range(b.get("pass", 1)):
        print(f"PASS: {name} check {i + 1}")
    for i in range(b.get("fail", 0)):
        print(f"FAIL: {name} failure {i + 1}")
    if b.get("refusal"):
        print("UpdateIsolationException: Refusing to run without an isolated update root.")
    for line in b.get("print", []):
        print(line)
    sys.stdout.flush()
    time.sleep(b.get("sleep", 0))
    return b.get("exit", 0)


def main(argv):
    tool, args = argv[0], argv[1:]
    if tool == "dotnet" and args[0] == "build":
        target = Path(args[1])
        b = behaviour(str(target) + ".behaviour.json") if target.suffix == ".sln" else behaviour(target.parent / "behaviour.json")
        log_start("build", target.stem)
        print("Build succeeded." if b.get("build_exit", 0) == 0 else "Build FAILED.")
        return b.get("build_exit", 0)
    if tool == "dotnet" and args[0] == "run":
        project = Path(args[args.index("--project") + 1])
        log_start("run", project.stem)
        return act(behaviour(project.parent / "behaviour.json"), project.stem)
    if tool == "node":
        script = Path(args[0])
        log_start("run", script.name)
        return act(behaviour(str(script) + ".behaviour.json"), script.name)
    print(f"fake_tool: unsupported {argv}", file=sys.stderr)
    return 99


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
