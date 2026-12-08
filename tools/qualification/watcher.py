"""Read-only production watcher process.

Samples production about once per interval and writes JSON lines:
  watch-start (own identity, owned roots, owner identity) -> baseline -> heartbeat{seq} every ``heartbeat`` seconds,
  change / sample-error when they happen, owner-lost when the owning runner disappears, then final + watch-stop.
Production-named processes appear as observations (see ``ProductionTarget.processes``); ownership by the runner's
Jobs is decided by the runner, never here. At start the watcher self-validates atomic process snapshots
(``winproc.validate_snapshot``, recorded in watch-start as ``snapshot``) and enumerates with them only if validation
passed; otherwise it enumerates as r4 did (Toolhelp), and the runner cannot attribute released processes by ancestry.
It stops **only** through ``<out>.stop``. Losing its owner (PID + creation time) is recorded and makes the watcher
unhealthy, but monitoring continues: when a runner exits or dies without stopping its watcher, ownership of the processes
it started has not been confirmed, so monitoring must outlive it (TD-08). Ending monitoring therefore always takes an
explicit act, never the absence of one.
``<out>.hold`` is an informational marker the runner writes when it leaves the watcher running; the watcher does not
depend on it.
It never creates, writes or traverses anything in production.

usage: python -m tools.qualification.watcher --out W.jsonl (--real | --synthetic-root DIR) --owner-pid P
       --owner-created C [--owned-root DIR ...] [--interval S] [--heartbeat S]
"""
import argparse
import datetime
import hashlib
import json
import os
import sys
import time
from pathlib import Path

from . import paths, production, winproc

PACKAGE_ROOT = Path(__file__).resolve().parents[2]
BAD_EVENTS = ("change", "sample-error", "owner-lost", "final", "watch-stop")


def stop_file(out):
    return Path(str(out) + ".stop")


def hold_file(out):
    """Informational marker: the runner left this watcher running because ownership was not confirmed."""
    return Path(str(out) + ".hold")


def request_hold(out, reason):
    hold_file(out).write_text(reason + "\n", encoding="utf-8")


def request_stop(out):
    stop_file(out).write_text("stop\n", encoding="utf-8")


def command(out, *, synthetic_root=None, owned_roots=(), owner, interval=1.0, heartbeat=5.0):
    argv = [sys.executable, "-m", "tools.qualification.watcher", "--out", str(out),
            "--owner-pid", str(owner.pid), "--owner-created", str(owner.created),
            "--interval", str(interval), "--heartbeat", str(heartbeat)]
    argv += ["--synthetic-root", str(synthetic_root)] if synthetic_root else ["--real"]
    for root in owned_roots:
        argv += ["--owned-root", str(root)]
    return argv


def read_events(path):
    path = Path(path)
    if not path.is_file():
        return []
    events = []
    for line in path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            events.append(json.loads(line))
        except ValueError:
            events.append({"event": "unparseable", "line": line[:200]})
    return events


def assess(path, max_age, benign=None):
    """Health of a running watcher: its own identity alive, newest event fresh, heartbeat sequence contiguous,
    and no change / error / owner-lost / final / stop event. ``benign(event)`` may clear individual ``change`` events
    (the runner clears those that only list processes it has proven to own); every other event stays bad."""
    events = read_events(path)
    start = next((e for e in events if e.get("event") == "watch-start"), None)
    bad = [e for e in events if e.get("event") in BAD_EVENTS + ("unparseable",)
           and not (benign is not None and e.get("event") == "change" and benign(e))]
    result = {"ok": False, "events": len(events), "alive": False, "lastEventAgeSeconds": None, "contiguous": False,
              "badEvents": bad[:5], "reason": ""}
    if start is None:
        result["reason"] = "no watch-start event"
        return result
    identity = winproc.ProcessIdentity(**start["watcher"])
    result["alive"] = winproc.is_alive(identity)
    seqs = [e.get("seq") for e in events if e.get("event") == "heartbeat"]
    result["heartbeats"] = len(seqs)
    result["contiguous"] = bool(seqs) and seqs == list(range(1, len(seqs) + 1))
    try:
        newest = datetime.datetime.fromisoformat(events[-1]["time"])
        result["lastEventAgeSeconds"] = round((datetime.datetime.now().astimezone() - newest).total_seconds(), 2)
    except (KeyError, ValueError, TypeError):
        result["lastEventAgeSeconds"] = None
    if not result["alive"]:
        result["reason"] = "watcher process not running (PID + creation time)"
    elif result["badEvents"]:
        result["reason"] = f"watcher reported {result['badEvents'][0].get('event')}"
    elif not seqs:
        result["reason"] = "no heartbeat yet"
    elif not result["contiguous"]:
        result["reason"] = "heartbeat sequence not contiguous"
    elif result["lastEventAgeSeconds"] is None or result["lastEventAgeSeconds"] > max_age:
        result["reason"] = f"stale heartbeat ({result['lastEventAgeSeconds']} s > {max_age} s)"
    else:
        result["ok"] = True
    return result


def _sha(path):
    try:
        h = hashlib.sha256()
        with open(path, "rb") as f:
            for chunk in iter(lambda: f.read(1 << 20), b""):
                h.update(chunk)
        return h.hexdigest()
    except FileNotFoundError:
        return None


def _folder(path):
    if not os.path.lexists(path):
        return None
    count, newest = 0, 0
    with os.scandir(path) as it:
        for entry in it:
            count += 1
            newest = max(newest, os.lstat(entry.path).st_mtime_ns)
    return [count, newest]


def sample(target, owned_roots, use_snapshot=False):
    prof = target.profile
    top = None
    if os.path.lexists(prof):
        with os.scandir(prof) as it:
            top = sorted([e.name, os.lstat(e.path).st_mtime_ns] for e in it)
    return {"productionProcesses": target.processes(owned_roots, use_snapshot=use_snapshot), "runValue": target.run_value(),
            "session": _sha(prof / "session.json"), "playlists": _sha(prof / "playlists.json"), "top": top,
            "updates": _folder(prof / "updates"), "updateTrust": _folder(prof / "update-trust")}


def main(argv=None):
    parser = argparse.ArgumentParser(prog="python -m tools.qualification.watcher")
    parser.add_argument("--out", required=True)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--real", action="store_true")
    mode.add_argument("--synthetic-root")
    parser.add_argument("--owner-pid", type=int, required=True)
    parser.add_argument("--owner-created", type=int, required=True)
    parser.add_argument("--owned-root", action="append", default=[])
    parser.add_argument("--interval", type=float, default=1.0)
    parser.add_argument("--heartbeat", type=float, default=5.0)
    args = parser.parse_args(argv)
    out = Path(args.out)
    if os.path.lexists(out) or os.path.lexists(stop_file(out)):
        print(f"refusing to overwrite watcher evidence {out}", file=sys.stderr)
        return 2
    target = production.ProductionTarget.real() if args.real else production.ProductionTarget.synthetic(
        args.synthetic_root)
    owned = [str(Path(r).resolve()) for r in args.owned_root]
    owner = winproc.identify(args.owner_pid)
    owner = owner if owner and owner.created == args.owner_created else winproc.ProcessIdentity(
        args.owner_pid, args.owner_created, "")
    me = winproc.identify(os.getpid())

    def emit(**fields):
        fields["time"] = datetime.datetime.now().astimezone().isoformat()
        with open(out, "a", encoding="utf-8") as f:
            f.write(json.dumps(fields) + "\n")

    validation = winproc.validate_snapshot()
    snap = bool(validation.get("ok"))
    emit(event="watch-start", watcher=me.as_dict(), owner=owner.as_dict(), mode=target.mode, readOnly=True,
         ownedRoots=owned, profile=str(target.profile), snapshot=validation)
    first = last = sample(target, owned, snap)
    emit(event="baseline", **first)
    seq, errors, beat = 0, 0, time.monotonic()
    owner_lost = False
    while not stop_file(out).exists():
        try:
            current = sample(target, owned, snap)
            if current != last:
                emit(event="change", **{k: v for k, v in current.items() if v != last.get(k)})
                last = current
        except Exception as exc:  # recorded, never swallowed
            errors += 1
            emit(event="sample-error", error=f"{type(exc).__name__}: {exc}")
        if not owner_lost and not winproc.is_alive(owner):
            owner_lost = True  # recorded once; monitoring continues until the stop file
            emit(event="owner-lost", owner=owner.as_dict())
        if time.monotonic() - beat >= args.heartbeat:
            seq += 1
            beat = time.monotonic()
            emit(event="heartbeat", seq=seq, errors=errors)
        time.sleep(args.interval)
    final = sample(target, owned, snap)
    emit(event="final", reason="stop-file", ownerLost=owner_lost, unchangedFromBaseline=final == first, heartbeats=seq,
         sampleErrors=errors, **final)
    emit(event="watch-stop")
    return 0


if __name__ == "__main__":
    sys.exit(main())
