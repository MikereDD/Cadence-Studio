"""Fail-fast, isolation-first regression runner.

Order of execution (all fail-closed; the first blocking problem stops the matrix and nothing further starts):
  preconditions  registry valid; on-disk suites == registry; source == frozen manifest; no production processes;
                 full production inventory (optionally == an expected inventory); watcher started and heart-beating
  matrix         solution builds -> gate suite (build, run) -> production check -> remaining suites in registry
                 order (production checks after the suites listed in the registry) -> final production check
  finish         ownership resolved (every owned process, identified by PID + creation time, has exited) ->
                 final production check -> source identity -> full inventory comparison -> watcher stopped through
                 its stop file. If ownership cannot be confirmed, or finishing itself fails, the watcher is left
                 running: it stops only through its stop file, never because the runner exited.

Production-named processes reported by the watcher stop the run unless ``classify_observation`` proves they belong
to it (exact PID + creation time in a qualification Job, and an owned-root image or an established exit), or, for a
positively exited process that no source recorded, ``attribute_by_ancestry`` establishes descent from a Job member
through identity-preserving links of a validated atomic snapshot (R2). The runner is the sole classification
authority; Job accounting and completion-port counts are recorded per command as evidence and never clear an alarm.

Each command runs in its own kill-on-close Job Object with the TD-01 isolation environment. Evidence is written to
the output root after every step and never deleted. The registry is never written.
"""
import datetime
import hashlib
import json
import os
import platform
import re
import subprocess
import sys
import time
import traceback
from dataclasses import dataclass, field
from pathlib import Path

from . import paths, production, registry as registry_mod, watcher as watcher_mod, winproc

QUALIFIED, NOT_QUALIFIED, REFUSED, OWNERSHIP_UNRESOLVED, INTERNAL_ERROR = 0, 1, 2, 3, 4
PACKAGE_ROOT = Path(__file__).resolve().parents[2]
PASS_RE = re.compile(r"^\s*PASS(?:[: ]|$)", re.M)
FAIL_RE = re.compile(r"^\s*(?:FAIL[: ]|not ok)", re.M)
REFUSAL_RE = re.compile(r"UpdateIsolationException|Refusing to run|isolation refused|exit code 86", re.I)
UNITTEST_RAN_RE = re.compile(r"^Ran (\d+) tests? in ", re.M)
UNITTEST_RESULT_RE = re.compile(r"^(OK|FAILED)(?: \((.*)\))?\s*$", re.M)
SCRUBBED_ENV = ("CADENCE_AUDIO_DIAGNOSTICS", "CADENCE_M3_BENCHMARK_COPY", "CADENCE_M3_CASE",
                "CADENCE_UPDATE_ISOLATION_ROOT")
BUILD_FLAGS = ["--disable-build-servers", "-p:UseSharedCompilation=false"]


@dataclass
class Toolchain:
    dotnet: list
    node: list
    python: list

    @classmethod
    def from_path(cls):
        env = dict(os.environ)
        return cls(dotnet=[winproc.resolve_executable("dotnet", env)], node=[winproc.resolve_executable("node", env)],
                   python=[sys.executable])


@dataclass
class Timing:
    watcher_interval: float = 1.0
    heartbeat: float = 5.0
    heartbeat_max_age: float = 15.0
    settle: float = 10.0
    ownership_grace: float = 30.0
    watcher_start_timeout: float = 60.0
    watcher_stop_timeout: float = 60.0


@dataclass
class RunConfig:
    source: Path
    manifest: Path
    registry: Path
    output: Path
    fixture: Path
    target: object
    toolchain: Toolchain
    timing: Timing = None
    expect_inventory: Path = None
    watcher_command: object = None   # self-test seam: callable(out, owned_roots, owner) -> argv
    job_factory: object = None       # self-test seam: Job subclass


@dataclass
class RunResult:
    verdict: str
    exit_code: int
    output: Path = None
    reason: str = ""


class _Refusal(Exception):
    pass


class _Stop(Exception):
    pass


def _now():
    return datetime.datetime.now().astimezone().isoformat()


def _sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _new_job(factory):
    return (factory or winproc.Job)()


def process_snapshot():
    """PID -> creation time (None when the process cannot be opened) for every process now running. Comparing later
    identities against it detects a new process even when it has reused a PID from the snapshot."""
    snapshot = {}
    for entry in winproc.list_processes():
        identity = winproc.identify(entry.pid)
        snapshot[entry.pid] = identity.created if identity else None
    return snapshot


ANCESTRY_MAX_DEPTH = 16


def attribute_by_ancestry(observation, jobs):
    """Can a positively exited process that no qualification Job recorded be attributed to one by ancestry? (R2)

    The observation must come with the parent chain read from the *same* atomic snapshot that enumerated it
    (``winproc.ancestry_chain``). Walking from the observed process, each link must establish identity, never PID
    alone:
      * a parent present in the snapshot must have been created strictly earlier than its child. Both were in one
        atomic snapshot, so that parent was alive from before the child's creation until the snapshot and therefore
        held the parent PID when the child was created; a newer holder of the PID (reuse) or an equal time is rejected;
      * a parent absent from the snapshot needs a retained identity handle of a Job with that PID whose recorded
        lifetime strictly covers the child's creation (created before it, exited after it). A retained handle
        prevents PID reuse, so that identity alone held the PID at the time. No or several covering lifetimes reject.
    The walk succeeds at the first link that is a member of exactly one qualification Job (PID + creation time).
    An intermediate ancestor that is not a member may be passed only when its exit is positively established; a live
    or unknown one is rejected. Also rejected: an observed process that is not positively exited, unknown creation
    times, a missing or self parent, a missing chain, an inconsistent or cyclic chain, a chain deeper than
    ANCESTRY_MAX_DEPTH, any Job that permits breakaway (descent would no longer imply membership), and membership of
    several Jobs. Ancestry is evidence of membership under the no-breakaway Job configuration, not a general proof of
    ownership. Returns {ok, reason, route, member, job, links} with the complete chain that was examined."""
    links = []

    def result(ok, reason, route=None, member=None, job=None):
        return {"ok": ok, "reason": reason, "route": route, "member": member, "job": job, "links": links,
                "chain": observation.get("ancestors") if isinstance(observation, dict) else None}

    if not isinstance(observation, dict) or not isinstance(observation.get("pid"), int):
        return result(False, "unrecognised process observation")
    pid, created = observation["pid"], observation.get("created") or 0
    if not created:
        return result(False, "creation time unknown")
    state = winproc.exit_state(winproc.ProcessIdentity(pid, created, ""))
    if state != "exited":
        return result(False, f"observed process is {state}: a live or unknown process needs direct Job verification")
    ppid = observation.get("ppid")
    if not isinstance(ppid, int) or not ppid or ppid == pid:
        return result(False, "no valid parent PID")
    chain = observation.get("ancestors")
    if not isinstance(chain, list) or not chain:
        return result(False, "no ancestor chain")
    if any(job.breakaway_allowed() for job in jobs):
        return result(False, "a qualification Job permits breakaway: ancestry is ambiguous")
    child = {"pid": pid, "created": created, "ppid": ppid}
    for depth, link in enumerate(chain):
        if depth >= ANCESTRY_MAX_DEPTH:
            return result(False, f"ancestry deeper than {ANCESTRY_MAX_DEPTH} links")
        if not isinstance(link, dict) or link.get("pid") != child["ppid"]:
            return result(False, "ancestor chain inconsistent with the parent PID")
        if link.get("cycle"):
            return result(False, "cyclic ancestry")
        if link.get("absent"):
            covering = [(index, life) for index, job in enumerate(jobs) for life in job.retained_lifetimes(link["pid"])
                        if life["created"] and life["created"] < child["created"] < life["exit"]]
            if not covering:
                return result(False, f"parent {link['pid']} absent from the snapshot and no retained identity covers "
                                     "the child's creation")
            if len(covering) > 1:
                return result(False, f"parent {link['pid']}: ambiguous retained identities {covering}")
            index, life = covering[0]
            member = jobs[index].member(life["pid"], life["created"])
            if member is None:
                return result(False, f"parent {link['pid']}: retained identity is not a verified Job member")
            links.append(dict(life, evidence="retained-lifetime"))
            return result(True, "descends from a Job member through a retained identity covering its creation",
                          "ancestry-retained", member.as_dict(), index)
        link_created = link.get("created") or 0
        if not link_created:
            return result(False, f"ancestor {link['pid']}: creation time unknown")
        if link_created == child["created"]:
            return result(False, f"ancestor {link['pid']}: equal creation times")
        if link_created > child["created"]:
            return result(False, f"ancestor {link['pid']} created after the child: the PID was reused")
        links.append(dict(link, evidence="same-snapshot"))
        members = [(index, m) for index, m in ((i, job.member(link["pid"], link_created))
                                               for i, job in enumerate(jobs)) if m is not None]
        if len(members) > 1:
            return result(False, f"ancestor {link['pid']}: member of several qualification Jobs (ambiguous)")
        if members:
            index, member = members[0]
            return result(True, "descends from a Job member through same-snapshot identities", "ancestry-snapshot",
                          member.as_dict(), index)
        ancestor_state = winproc.exit_state(winproc.ProcessIdentity(link["pid"], link_created, ""))
        if ancestor_state != "exited":
            return result(False, f"ancestor {link['pid']} is {ancestor_state}: not a verified Job member")
        child = {"pid": link["pid"], "created": link_created, "ppid": link.get("ppid")}
    return result(False, "ancestry ended without reaching a Job member")


def classify_observation(observation, jobs, owned_roots, ancestry=False):
    """Does a production-named process reported by the watcher belong to this run? (R1)

    'owned' requires all of:
      * a known creation time: identity is PID + creation time, so a reused PID never inherits ownership;
      * exact membership of a qualification Job: the identity was recorded from the Job, or the process now holding
        the PID has that creation time and IsProcessInJob reports it in the Job;
      * an image known to lie under an owned root (as observed, or as recorded for that identity), or, when no image
        is known, an exit that is positively established now. A missing image alone is not proof of exit.
    A process that is not a Job member (no record, not verifiable now) may still be 'owned' through
    ``attribute_by_ancestry`` when ``ancestry`` is enabled (both runner and watcher validated atomic snapshots) and
    the observation carries a same-snapshot identity and no known image outside the owned roots; that route requires a
    positively established exit.
    Anything else, including unknown state, live unidentifiable and unowned processes, is 'production', which
    stops the run. Returns {verdict, reason, observation[, ancestry]}; the observation is kept unchanged."""
    def verdict(value, reason, attribution=None):
        result = {"verdict": value, "reason": reason, "observation": observation}
        if attribution is not None:
            result["ancestry"] = attribution
        return result

    if not isinstance(observation, dict) or not isinstance(observation.get("pid"), int):
        return verdict("production", "unrecognised process observation")
    pid, created = observation["pid"], observation.get("created") or 0
    if not created:
        return verdict("production", "creation time unknown: ownership cannot be established")
    member = next((m for m in (job.member(pid, created) for job in jobs) if m is not None), None)
    if member is None:
        reason = "not a member of a qualification Job (PID + creation time)"
        if observation.get("identitySource") != "snapshot":
            return verdict("production", reason)
        known_image = observation.get("image")
        if known_image and not any(paths._key(known_image).startswith(paths._key(r) + os.sep) for r in owned_roots):
            # same rule as for a recorded member: a process known to run from outside the owned roots (e.g. an
            # installed production binary) is never cleared, whatever its ancestry (review r5 B1)
            return verdict("production", reason + "; its image is outside the owned roots: ancestry not applied")
        if not ancestry:
            return verdict("production", reason + "; ancestry unavailable (atomic snapshots not validated)")
        attribution = attribute_by_ancestry(observation, jobs)
        if attribution["ok"]:
            return verdict("owned", f"not recorded; exit positively established; {attribution['reason']}",
                           attribution)
        return verdict("production", f"{reason}; ancestry rejected: {attribution['reason']}", attribution)
    image = observation.get("image") or member.image
    if image:
        if any(paths._key(image).startswith(paths._key(r) + os.sep) for r in owned_roots):
            return verdict("owned", "member of a qualification Job; image under an owned root")
        return verdict("production", "member of a qualification Job, but its image is outside the owned roots")
    state = winproc.exit_state(winproc.ProcessIdentity(pid, created, ""))
    if state == "exited":
        return verdict("owned", "member of a qualification Job; image unreadable; exit positively established")
    return verdict("production", f"member of a qualification Job with an unreadable image, {state}: not proven exited")


def read_manifest(path):
    expected = {}
    for number, line in enumerate(Path(path).read_text(encoding="utf-8").splitlines(), 1):
        if not line.strip():
            continue
        digest, sep, rel = line.partition("  ")
        if not sep:
            digest, sep, rel = line.partition(" *")
        if not sep or len(digest) != 64 or not rel:
            raise _Refusal(f"manifest line {number} is not '<sha256>  <path>'")
        expected[rel] = digest.lower()
    if not expected:
        raise _Refusal("manifest is empty")
    return expected


def source_identity(source, manifest):
    expected = read_manifest(manifest)
    mismatched = [f for f, h in expected.items()
                  if not (source / f).is_file() or _sha256_file(source / f) != h]
    present = set()
    for p in source.rglob("*"):
        rel = p.relative_to(source)
        if p.is_file() and not any(part.lower() in ("bin", "obj") for part in rel.parts):
            present.add(rel.as_posix())
    missing = sorted(set(expected) - present)
    extra = sorted(present - set(expected))
    return {"ok": not (mismatched or missing or extra), "manifestSha256": _sha256_file(manifest),
            "files": len(expected), "mismatched": sorted(set(mismatched) - set(missing)), "missing": missing,
            "extra": extra}


def run(config):
    """Run the matrix described by ``config``. Returns a RunResult; never raises for run-time failures."""
    timing = config.timing or Timing()
    source = Path(os.path.abspath(str(config.source)))
    try:
        if not source.is_dir():
            raise _Refusal(f"source tree not found: {source}")
        if not Path(config.manifest).is_file():
            raise _Refusal(f"manifest not found: {config.manifest}")
        reg = registry_mod.load(config.registry)
        output, fixture = paths.validate_new_roots(config.output, config.fixture, source=source,
                                                   protected=config.target.protected_roots())
    except (_Refusal, registry_mod.RegistryError, paths.UnsafeRootError) as exc:
        return RunResult("REFUSED", REFUSED, None, str(exc))
    paths.create_roots(output, fixture)
    return _Run(config, reg, source, output, fixture, timing).execute()


class _Run:
    def __init__(self, cfg, reg, source, output, fixture, timing):
        self.cfg, self.reg, self.source, self.out, self.fix, self.t = cfg, reg, source, output, fixture, timing
        self.target = cfg.target
        self.owned_roots = [str(source), str(fixture)]
        self.records, self.checks, self.jobs = [], [], []
        self.classifications, self._classified = [], {}
        self.refused = self.stopped = self.internal_error = None
        self.pre_inventory = None
        self.identity_before = None
        self.watcher_out = output / "watcher.jsonl"
        self.watcher_proc = None
        self.watcher_started = False
        self.watcher_stop_requested = False
        self.ownership = None
        self.snapshot_validation = {"runner": None, "watcher": None}
        self.release_reports = []
        (output / "logs").mkdir()
        self.env = self._environment()

    # ----------------------------------------------------------------- evidence
    def _write(self, name, value):
        (self.out / name).write_text(json.dumps(value, indent=2, default=str), encoding="utf-8")

    def _save_progress(self):
        self._write("commands.json", self.records)
        self._write("checks.json", self.checks)

    def _environment(self):
        env = dict(os.environ)
        for key in ("TEMP", "TMP", "TMPDIR"):
            env[key] = str(self.fix)
        (self.fix / "local").mkdir()
        env["LOCALAPPDATA"] = str(self.fix / "local")
        env["CADENCE_V2_TEST_PROFILE"] = str(self.fix / "isolated-profile")
        for key in SCRUBBED_ENV:
            env.pop(key, None)
        env.update(PYTHONDONTWRITEBYTECODE="1", DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                   MSBUILDDISABLENODEREUSE="1", DOTNET_CLI_USE_MSBUILD_SERVER="0", UseSharedCompilation="false")
        return env

    def _describe(self):
        return {"started": _now(), "runner": str(Path(__file__).resolve().parent), "python": sys.version,
                "host": platform.node(), "productionMode": self.target.mode, "source": str(self.source),
                "manifest": str(self.cfg.manifest), "manifestSha256": _sha256_file(self.cfg.manifest),
                "registry": str(self.cfg.registry), "registrySha256": _sha256_file(self.cfg.registry),
                "output": str(self.out), "fixture": str(self.fix), "toolchain": vars(self.cfg.toolchain),
                "timing": vars(self.t), "productionPaths": {"profile": str(self.target.profile),
                                                            "installed": str(self.target.installed)},
                "expectInventory": str(self.cfg.expect_inventory) if self.cfg.expect_inventory else None,
                "selfTestSeams": {"watcherCommand": self.cfg.watcher_command is not None,
                                  "jobFactory": self.cfg.job_factory is not None}}

    # ----------------------------------------------------------------- phases
    def execute(self):
        try:
            self._write("run.json", self._describe())
            self._preconditions()
            self._matrix()
        except _Refusal as exc:
            self.refused = str(exc)
            print("REFUSED " + self.refused, flush=True)
        except _Stop as exc:
            self.stopped = str(exc)
            print("STOP " + self.stopped, flush=True)
        except KeyboardInterrupt:
            self.stopped = "interrupted by operator"
        except Exception:  # fail closed, keep evidence
            self.internal_error = traceback.format_exc()
            self.stopped = "internal error: " + self.internal_error.strip().splitlines()[-1]
            print(self.internal_error, file=sys.stderr, flush=True)
        try:
            return self._finish()
        except BaseException:  # the finish path itself failed: report it, never stop monitoring on this path
            return self._finish_failed(traceback.format_exc())

    def _preconditions(self):
        try:
            ident = source_identity(self.source, self.cfg.manifest)
        except _Refusal as exc:
            raise _Refusal(f"manifest unusable: {exc}")
        self.identity_before = ident
        self._write("source-identity-before.json", ident)
        if not ident["ok"]:
            raise _Refusal("source identity drift before execution: "
                           f"{ {k: ident[k][:10] for k in ('mismatched', 'missing', 'extra')} }")
        rec = registry_mod.reconcile(self.reg, self.source)
        self._write("registry-reconciliation.json", {"ok": rec.ok, "missing": rec.missing,
                                                     "unregistered": rec.unregistered})
        if not rec.ok:
            raise _Refusal(f"suite membership differs from the registry: missing {rec.missing}; "
                           f"unregistered {rec.unregistered}")
        procs = self.target.processes(self.owned_roots)
        if procs:
            raise _Refusal(f"production processes are running: {procs}")
        self.pre_inventory = production.inventory(self.target, self.owned_roots)
        self._write("inventory-pre.json", self.pre_inventory)
        errors = {n: r.get("errors") for n, r in self.pre_inventory["roots"].items() if r.get("errors")}
        if errors:
            raise _Refusal(f"production inventory has unreadable entries: {errors}")
        if self.cfg.expect_inventory:
            expected = json.loads(Path(self.cfg.expect_inventory).read_text(encoding="utf-8"))
            comparison = production.compare_inventories(expected, self.pre_inventory)
            self._write("inventory-expected-vs-pre.json", comparison)
            if not comparison["identical"]:
                raise _Refusal("production differs from the expected inventory (reconcile before execution)")
        self.snapshot_validation["runner"] = winproc.validate_snapshot()
        self._start_watcher()
        start = next((e for e in watcher_mod.read_events(self.watcher_out) if e.get("event") == "watch-start"), {})
        self.snapshot_validation["watcher"] = start.get("snapshot") or {"ok": False, "reason": "not reported"}
        self._write("snapshot-validation.json", self.snapshot_validation)
        plan = [{"label": f"solution-{c}", "kind": "build"} for c in self.reg.solution_configurations]
        for s in self.reg.suites:
            if s.kind == "dotnet-console":
                plan.append({"label": f"{s.id}-build", "kind": "build"})
            plan.append({"label": s.id, "kind": s.kind, "reference": s.reference,
                         "productionCheckAfter": s.id in self.reg.production_checks_after})
        self._write("planned-order.json", plan)

    def _start_watcher(self):
        owner = winproc.identify(os.getpid())
        if self.cfg.watcher_command:
            argv = self.cfg.watcher_command(self.watcher_out, self.owned_roots, owner)
        else:
            argv = watcher_mod.command(self.watcher_out, synthetic_root=self.target.synthetic_root,
                                       owned_roots=self.owned_roots, owner=owner, interval=self.t.watcher_interval,
                                       heartbeat=self.t.heartbeat)
        env = dict(os.environ, PYTHONDONTWRITEBYTECODE="1", PYTHONPATH=str(PACKAGE_ROOT))
        with open(self.out / "watcher.stdout.log", "wb") as so, open(self.out / "watcher.stderr.log", "wb") as se:
            self.watcher_proc = subprocess.Popen(argv, cwd=PACKAGE_ROOT, env=env, stdout=so, stderr=se,
                                                 creationflags=subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.CREATE_NO_WINDOW)
        self.watcher_started = True
        deadline = time.monotonic() + self.t.watcher_start_timeout
        while time.monotonic() < deadline:
            status = self._assess_watcher()
            if status["ok"]:
                return
            if self.watcher_proc.poll() is not None:
                break
            time.sleep(0.1)
        raise _Refusal(f"production watcher did not start: {self._assess_watcher(1e9)}")

    def _assess_watcher(self, max_age=None):
        return watcher_mod.assess(self.watcher_out, self.t.heartbeat_max_age if max_age is None else max_age,
                                  benign=self._benign_change)

    def _benign_change(self, event):
        """A watcher change is cleared only when the production processes are its sole difference and every process
        it lists is classified 'owned'. Each observation is classified once; the verdict and the unchanged
        observation are recorded in process-classifications.json."""
        if set(event) - {"event", "time"} != {"productionProcesses"}:
            return False
        observations = event["productionProcesses"]
        if not isinstance(observations, list):
            return False
        return all(self._classify(event.get("time"), o)["verdict"] == "owned" for o in observations)

    def _classify(self, time_seen, observation):
        key = json.dumps([time_seen, observation], sort_keys=True)
        if key not in self._classified:
            for job in self.jobs:
                if job._handle:
                    job.live_identities()  # reconcile ownership records before deciding
            result = dict(classify_observation(observation, self.jobs, self.owned_roots,
                                               ancestry=self._ancestry_enabled()),
                          observedAt=time_seen, classifiedAt=_now())
            self._classified[key] = result
            self.classifications.append(result)
            self._write("process-classifications.json", self.classifications)
        return self._classified[key]

    def _ancestry_enabled(self):
        return all(bool(v and v.get("ok")) for v in self.snapshot_validation.values())

    def _accounting(self, job):
        """Per-command ownership evidence: Job accounting, recorded identities by source, completion-port and poll
        failures, retained handles, and the identities attributed by ancestry. ``unresolved`` is the accounting
        remainder no individual identity explains; it is evidence only and never clears or causes a verdict."""
        evidence = job.evidence()
        index = self.jobs.index(job)
        attributed = {(c["observation"]["pid"], c["observation"]["created"]) for c in self.classifications
                      if c["verdict"] == "owned" and (c.get("ancestry") or {}).get("job") == index}
        total = evidence["totalProcesses"]
        evidence.update(ancestryAttributed=len(attributed), unresolved=max(
            0, total - evidence["recordedIdentities"] - len(attributed)) if total is not None else None,
            recordedAt=_now())
        return evidence

    def _check_watcher(self, before):
        status = self._assess_watcher()
        if status["ok"]:
            return
        if any(e.get("event") == "change" for e in status["badEvents"]):
            raise _Stop(f"production change reported by watcher before {before}: {status['badEvents'][:2]}")
        raise _Stop(f"watcher unhealthy before {before}: {status['reason']}")

    def _matrix(self):
        dotnet, node, python = self.cfg.toolchain.dotnet, self.cfg.toolchain.node, self.cfg.toolchain.python
        for configuration in self.reg.solution_configurations:
            self._command(f"solution-{configuration}", "build",
                          dotnet + ["build", self.reg.solution, "-c", configuration, "--nologo"] + BUILD_FLAGS)
        for suite in self.reg.suites:
            if suite.kind == "dotnet-console":
                self._command(f"{suite.id}-build", "build", dotnet + ["build", suite.path, "-c",
                              self.reg.suite_configuration, "--nologo"] + BUILD_FLAGS)
                argv = dotnet + ["run", "--project", suite.path, "-c", self.reg.suite_configuration, "--no-build"]
            elif suite.kind == "node":
                argv = node + [suite.path]
            else:
                argv = python + ["-m", "unittest", "discover", "-s", suite.path, "-v"]
            self._command(suite.id, suite.kind, argv, suite)
            if suite.id in self.reg.production_checks_after:
                self._production_check(f"after-{suite.id}")
        self._production_check("end")

    def _foreign_processes(self, before, owned):
        """New processes outside the command's job whose image lies under the source or fixture root, or whose name
        starts with 'cadence' (e.g. started through a broker such as WMI, COM or the Task Scheduler).

        ``before`` is a ``process_snapshot()`` taken before the command; ``owned`` is the set of (pid, created) of the
        command's job members. A process counts as pre-existing or owned only when PID *and* creation time match, so a
        process that reused a PID is still examined."""
        roots = [paths._key(r) + os.sep for r in self.owned_roots]
        found = []
        for entry in winproc.list_processes():
            identity = winproc.identify(entry.pid)
            created = identity.created if identity else None
            if (entry.pid in before and before[entry.pid] == created) or (entry.pid, created) in owned:
                continue
            under_root = bool(identity and identity.image and any(paths._key(identity.image).startswith(r)
                                                                   for r in roots))
            if under_root or entry.name.lower().startswith("cadence"):
                found.append(identity.as_dict() if identity else {"pid": entry.pid, "created": 0, "image": entry.name})
        return found

    def _wait_owned_exit(self, job, seconds):
        """Wait until the job is empty and every identity ever observed in it has exited (PID + creation time)."""
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            if job.all_exited():
                return True
            job.live_identities()  # records identities that appear while waiting
            time.sleep(0.1)
        return job.all_exited()

    def _command(self, label, kind, argv, suite=None):
        self._check_watcher(label)
        number = len(self.records) + 1
        stem = self.out / "logs" / f"{number:02d}-{label}"
        record = {"n": number, "label": label, "kind": kind, "suite": suite.id if suite else None,
                  "argv": [str(a) for a in argv], "cwd": str(self.source), "started": _now()}
        self.records.append(record)
        self._save_progress()
        before = process_snapshot()
        job = _new_job(self.cfg.job_factory)
        self.jobs.append(job)
        problems = []
        try:
            proc = job.spawn(argv, cwd=self.source, env=self.env, stdout_path=str(stem) + ".stdout.log",
                             stderr_path=str(stem) + ".stderr.log")
        except OSError as exc:
            record.update(finished=_now(), exit="not-started", problems=[f"could not start: {exc}"])
            self._save_progress()
            raise _Stop(f"{label}: could not start: {exc}")
        record["rootProcess"] = proc.identity.as_dict() if proc.identity else None
        deadline = time.monotonic() + self.reg.timeout_seconds
        code = None
        interrupted = None
        while code is None and time.monotonic() < deadline:
            code = proc.wait(min(0.5, max(0.0, deadline - time.monotonic())))
            job.live_identities()  # record descendants while the command runs (evidence)
            if code is None:
                status = self._assess_watcher()
                if not status["ok"]:
                    interrupted = status
                    break
        if interrupted is not None:
            problems.append(f"watcher reported a problem during {label}: {interrupted['reason']} "
                            f"{interrupted['badEvents'][:1]}")
            code = "interrupted"
            job.terminate()
            self._wait_owned_exit(job, self.t.ownership_grace)
        elif code is None:
            problems.append(f"timeout after {self.reg.timeout_seconds} s")
            code = "timeout"
            job.terminate()
            self._wait_owned_exit(job, self.t.ownership_grace)
        leftovers = []
        if not self._wait_owned_exit(job, self.t.settle):
            leftovers = job.live_identities()
            problems.append(f"leftover owned processes {[i.as_dict() for i in leftovers]}")
            job.terminate()
            if not self._wait_owned_exit(job, self.t.ownership_grace):
                problems.append("leftover owned processes could not be terminated")
        record["processAccounting"] = self._accounting(job)
        owned = job.ever_owned()
        foreign = self._foreign_processes(before, {(i.pid, i.created) for i in owned})
        if foreign:
            problems.append(f"unowned process under the source or fixture root {foreign}")
        text = "\n".join(Path(str(stem) + ext).read_bytes().decode("utf-8", "replace")
                         for ext in (".stdout.log", ".stderr.log"))
        record.update(finished=_now(), exit=code, ownedIdentities=[i.as_dict() for i in owned],
                      leftovers=[i.as_dict() for i in leftovers], foreign=foreign,
                      passMarkers=len(PASS_RE.findall(text)), failMarkers=len(FAIL_RE.findall(text)),
                      refusalLines=[l for l in text.splitlines() if REFUSAL_RE.search(l)][:10])
        if code not in (0, "timeout", "interrupted"):
            problems.insert(0, f"exit {code}")
        if record["failMarkers"]:
            problems.append(f"{record['failMarkers']} fail markers")
        if suite is not None:
            record["reference"] = suite.reference
            if suite.result == "pass-markers":
                record["observed"] = record["passMarkers"]
                if record["passMarkers"] == 0:
                    problems.append("no pass markers (incomplete result)")
                elif record["passMarkers"] != suite.reference:
                    problems.append(f"pass markers {record['passMarkers']} != reference {suite.reference}")
            else:
                ran = UNITTEST_RAN_RE.findall(text)
                result = UNITTEST_RESULT_RE.findall(text)
                record["observed"] = int(ran[-1]) if ran else 0
                record["unittest"] = {"ran": record["observed"], "result": result[-1] if result else None}
                if not ran or not result or result[-1][0] != "OK" or result[-1][1]:
                    problems.append(f"unittest did not report a clean OK ({record['unittest']['result']})")
                if record["observed"] != suite.reference:
                    problems.append(f"tests run {record['observed']} != reference {suite.reference}")
            if suite.id != self.reg.gate and record["refusalLines"]:
                problems.append(f"unexpected isolation refusal {record['refusalLines'][:2]}")
        ident = source_identity(self.source, self.cfg.manifest)
        if not ident["ok"]:
            problems.append(f"source identity drift {[ident['mismatched'][:5], ident['missing'][:5], ident['extra'][:5]]}")
        record["problems"] = problems
        self._save_progress()
        print(json.dumps({k: record.get(k) for k in ("label", "exit", "passMarkers", "failMarkers", "observed",
                                                    "reference", "problems")}), flush=True)
        if problems:
            raise _Stop(f"{label}: " + "; ".join(problems))

    def _production_check(self, label, raise_on_failure=True):
        result = production.quick_check(self.target, self.pre_inventory, owned_roots=self.owned_roots)
        name = f"quick-{len(self.checks) + 1:02d}-{label}.json"
        self._write(name, result)
        status = self._assess_watcher() if self.watcher_started else None
        check = {"label": label, "time": _now(), "unchanged": result["unchanged"],
                 "problems": sorted(result["problems"]), "file": name, "watcherOk": bool(status and status["ok"])}
        self.checks.append(check)
        self._save_progress()
        print("CHECK " + json.dumps(check), flush=True)
        if raise_on_failure and not result["unchanged"]:
            raise _Stop(f"production check {label} failed: {check['problems']}")
        if raise_on_failure and not check["watcherOk"]:
            raise _Stop(f"watcher unhealthy at production check {label}: {status and status['reason']}")

    # ----------------------------------------------------------------- finish
    def _resolve_ownership(self):
        for job in self.jobs:
            if not job.all_exited():
                job.terminate()
        for job in self.jobs:
            self._wait_owned_exit(job, self.t.ownership_grace)
        identities = []
        for job in self.jobs:
            for identity in job.ever_owned():
                identities.append({**identity.as_dict(), "exitedVerified": not winproc.is_alive(identity)})
        empty = all(job.all_exited() for job in self.jobs)
        resolved = empty and all(i["exitedVerified"] for i in identities)
        return {"resolved": resolved, "jobsEmpty": empty, "identities": identities, "verifiedAt": _now()}

    def _stop_watcher(self):
        info = {"started": self.watcher_started, "finalOk": False, "stopRequestedAt": None, "note": ""}
        if not self.watcher_started:
            info["note"] = "watcher not started"
            return info
        events = watcher_mod.read_events(self.watcher_out)
        start = next((e for e in events if e.get("event") == "watch-start"), None)
        identity = winproc.ProcessIdentity(**start["watcher"]) if start else None
        info["stopRequestedAt"] = _now()
        self.watcher_stop_requested = True
        watcher_mod.request_stop(self.watcher_out)
        deadline = time.monotonic() + self.t.watcher_stop_timeout
        while time.monotonic() < deadline:
            if (identity is None or not winproc.is_alive(identity)) and self.watcher_proc.poll() is not None:
                break
            time.sleep(0.1)
        exited = (identity is None or not winproc.is_alive(identity)) and self.watcher_proc.poll() is not None
        events = watcher_mod.read_events(self.watcher_out)
        final = next((e for e in events if e.get("event") == "final"), None)
        beats = [e for e in events if e.get("event") == "heartbeat"]
        seqs = [e.get("seq") for e in beats]
        times = [datetime.datetime.fromisoformat(e["time"]) for e in beats if "time" in e]
        gaps = [(b - a).total_seconds() for a, b in zip(times, times[1:])]
        bad = [e.get("event") for e in events if e.get("event") in ("change", "sample-error", "owner-lost",
                                                                    "unparseable")
               and not (e.get("event") == "change" and self._benign_change(e))]
        info.update(exited=exited, heartbeats=len(seqs), contiguous=seqs == list(range(1, len(seqs) + 1)),
                    maxHeartbeatGapSeconds=round(max(gaps), 2) if gaps else None, badEvents=bad,
                    final={k: final.get(k) for k in ("reason", "unchangedFromBaseline", "heartbeats", "sampleErrors")}
                    if final else None)
        info["finalOk"] = bool(exited and final and final.get("reason") == "stop-file"
                               and final.get("unchangedFromBaseline") and final.get("sampleErrors") == 0
                               and not bad and info["contiguous"] and seqs
                               and (not gaps or max(gaps) <= self.t.heartbeat_max_age))
        if not exited:
            info["note"] = "watcher did not stop within the timeout; it was left running"
        return info

    def _hold_watcher(self, note):
        """Leave the watcher running and say so with an informational marker. The watcher never depends on the marker
        (it stops only through its stop file), so a failed write is reported but changes nothing else."""
        hold = {"attempted": self.watcher_started, "written": False, "error": None}
        if self.watcher_started:
            try:
                watcher_mod.request_hold(self.watcher_out, note)
                hold["written"] = True
            except Exception as exc:
                hold["error"] = f"{type(exc).__name__}: {exc}"
                print(f"WARNING hold marker could not be written ({hold['error']}). The watcher keeps running "
                      f"regardless; it stops only through {watcher_mod.stop_file(self.watcher_out)}.",
                      file=sys.stderr, flush=True)
        return hold

    def _final_accounting(self):
        """Replace each command's accounting with the final values, once every classification has been made."""
        for record, job in zip(self.records, self.jobs):
            try:
                record["processAccounting"] = dict(self._accounting(job), final=True, exit=record.get("exit"))
            except Exception as exc:  # recorded, never hides the run's own result
                record["processAccounting"] = {"final": True, "error": f"{type(exc).__name__}: {exc}"}
        self._save_progress()

    def _release_jobs(self, close):
        """Release every Job's completion port and retained handles (all finish paths). Job handles are closed only
        when ownership is resolved; otherwise kill-on-close stays with the runner process, as in r4."""
        self.release_reports = []
        for index, job in enumerate(self.jobs):
            try:
                report = job.release()
            except Exception as exc:
                report = {"retainedHandles": None, "portClosed": False, "consumerStopped": False,
                          "error": f"{type(exc).__name__}: {exc}"}
            report["job"] = index
            self.release_reports.append(report)
            if close:
                job.close()
        self._write("resource-release.json", self.release_reports)

    def _finish_failed(self, error):
        """Last-resort reporting when finishing raised. Monitoring is left running unless its stop was already
        requested, the verdict is never QUALIFIED, and every write below is best effort."""
        print(error, file=sys.stderr, flush=True)
        resolved = bool(self.ownership and self.ownership.get("resolved"))
        if self.refused:
            verdict, code = "REFUSED", REFUSED
        elif not resolved:
            verdict, code = "OWNERSHIP-UNRESOLVED", OWNERSHIP_UNRESOLVED
        else:
            verdict, code = "INTERNAL-ERROR", INTERNAL_ERROR
        watcher_info = {"started": self.watcher_started, "finalOk": False,
                        "stopRequested": self.watcher_stop_requested, "holdMarker": None, "note": ""}
        if self.watcher_started and not self.watcher_stop_requested:
            note = ("watcher left running: finishing the run failed. Confirm the processes in ownership.json / "
                    f"commands.json have exited, then stop it with {watcher_mod.stop_file(self.watcher_out)}.")
            watcher_info.update(note=note, holdMarker=self._hold_watcher(note))
        try:
            self._release_jobs(close=False)
        except Exception as exc:
            print(f"WARNING releasing Job resources failed: {type(exc).__name__}: {exc}", file=sys.stderr, flush=True)
        summary = {"verdict": verdict, "exitCode": code, "finished": _now(), "productionMode": self.target.mode,
                   "refused": self.refused, "stopped": self.stopped, "internalError": self.internal_error,
                   "finishError": error, "ownership": self.ownership, "commands": self.records,
                   "productionChecks": self.checks, "watcher": watcher_info, "output": str(self.out),
                   "processClassifications": self.classifications,
                   "snapshotValidation": self.snapshot_validation, "resourceRelease": self.release_reports,
                   "fixture": str(self.fix)}
        try:
            self._write("summary.json", summary)
        except Exception as exc:
            print(f"WARNING summary.json could not be written: {type(exc).__name__}: {exc}", file=sys.stderr,
                  flush=True)
        print("MATRIX " + json.dumps({"verdict": verdict, "exitCode": code, "finishError": error.strip().splitlines()[-1]}),
              flush=True)
        return RunResult(verdict, code, self.out, "finishing failed: " + error.strip().splitlines()[-1])

    def _finish(self):
        self.ownership = ownership = self._resolve_ownership()
        if self.pre_inventory is not None and (self.stopped or self.internal_error):
            try:
                self._production_check("after-stop", raise_on_failure=False)
            except Exception:
                self.internal_error = (self.internal_error or "") + traceback.format_exc()
        identity_after = None
        comparison = None
        if self.identity_before is not None and self.identity_before.get("ok"):
            identity_after = source_identity(self.source, self.cfg.manifest)
            self._write("source-identity-after.json", identity_after)
        if self.pre_inventory is not None:
            post = production.inventory(self.target, self.owned_roots)
            self._write("inventory-post.json", post)
            comparison = production.compare_inventories(self.pre_inventory, post)
            self._write("inventory-comparison.json", comparison)
        if ownership["resolved"]:
            watcher_info = self._stop_watcher()
        else:
            note = ("watcher left running: owned processes could not be confirmed exited. "
                    f"Stop it with {watcher_mod.stop_file(self.watcher_out)} only after they have.")
            watcher_info = {"started": self.watcher_started, "finalOk": False, "stopRequestedAt": None,
                            "holdMarker": self._hold_watcher(note), "note": note}
        self._final_accounting()
        self._release_jobs(close=ownership["resolved"])
        released = (len(self.release_reports) == len(self.jobs)
                    and all(r["retainedHandles"] == 0 and r["portClosed"] and r["consumerStopped"]
                            for r in self.release_reports))
        self._write("ownership.json", ownership)
        suite_records = [r for r in self.records if r.get("suite")]
        passed = [r for r in suite_records if r.get("problems") == []]
        aggregate = {}
        for s in self.reg.suites:
            entry = aggregate.setdefault(s.kind, {"reference": 0, "observed": 0})
            entry["reference"] += s.reference
        for r in suite_records:
            kind = self.reg.suite(r["suite"]).kind
            aggregate[kind]["observed"] += r.get("observed", 0) or 0
        qualified = (not self.refused and not self.stopped and not self.internal_error and ownership["resolved"]
                     and len(passed) == len(self.reg.suites) == len(suite_records)
                     and [r["suite"] for r in suite_records] == [s.id for s in self.reg.suites]
                     and bool(self.checks) and all(c["unchanged"] and c["watcherOk"] for c in self.checks)
                     and identity_after is not None and identity_after["ok"]
                     and comparison is not None and comparison["identical"] and watcher_info["finalOk"]
                     and released)
        if self.refused:
            verdict, code = "REFUSED", REFUSED
        elif not ownership["resolved"]:
            verdict, code = "OWNERSHIP-UNRESOLVED", OWNERSHIP_UNRESOLVED
        elif self.internal_error:
            verdict, code = "INTERNAL-ERROR", INTERNAL_ERROR
        elif qualified:
            verdict = "QUALIFIED" if self.target.mode == "real" else "SELFTEST-QUALIFIED"
            code = QUALIFIED
        else:
            verdict, code = "NOT-QUALIFIED", NOT_QUALIFIED
        summary = {"verdict": verdict, "exitCode": code, "finished": _now(), "productionMode": self.target.mode,
                   "refused": self.refused, "stopped": self.stopped, "internalError": self.internal_error,
                   "suites": {"expected": len(self.reg.suites), "executed": len(suite_records),
                              "passed": len(passed), "order": [r["suite"] for r in suite_records]},
                   "aggregate": aggregate, "commands": self.records, "productionChecks": self.checks,
                   "sourceIdentity": {"before": self.identity_before, "after": identity_after},
                   "inventoryComparison": {"identical": comparison["identical"], "roots": {
                       n: {k: r[k] for k in ("exists", "errors", "identical")} for n, r in comparison["roots"].items()}}
                   if comparison else {"identical": False, "note": "no inventory"},
                   "ownership": ownership, "watcher": watcher_info, "output": str(self.out), "fixture": str(self.fix),
                   "snapshotValidation": self.snapshot_validation, "resourceRelease": self.release_reports,
                   "processClassifications": self.classifications}
        self._write("process-classifications.json", self.classifications)
        self._write("summary.json", summary)
        print("MATRIX " + json.dumps({k: summary[k] for k in ("verdict", "exitCode", "refused", "stopped")}),
              flush=True)
        return RunResult(verdict, code, self.out, self.refused or self.stopped or "")
