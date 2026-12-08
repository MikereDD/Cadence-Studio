"""Suite registry: the reviewed, checked-in definition of the regression matrix.

The registry separates:
  * discovery       - glob rules that find suites on disk (``discovery``);
  * membership      - the required suites, in execution order (``suites``);
  * the gate        - the single mandatory isolation suite, which must run first (``gate``);
  * result format   - how a suite's output is counted (``pass-markers`` or ``unittest``);
  * references      - the exact expected count per suite (``reference``);
  * approval trail  - ``referenceHistory``: every reference value, addition and removal must be justified by an entry.

The runner only reads the registry. It never regenerates or rewrites references from observed results.
"""
import json
from dataclasses import dataclass, field
from pathlib import Path, PurePosixPath

KINDS = {"dotnet-console": "pass-markers", "node": "pass-markers", "python-unittest": "unittest"}
REQUIRED_KEYS = ("schema", "gate", "discovery", "solutionBuilds", "suiteConfiguration", "timeoutSeconds",
                 "productionChecksAfter", "suites", "referenceHistory")


class RegistryError(ValueError):
    pass


@dataclass(frozen=True)
class Suite:
    id: str
    kind: str
    path: str
    result: str
    reference: int


@dataclass
class Registry:
    path: Path
    gate: str
    discovery: dict
    solution: str
    solution_configurations: list
    suite_configuration: str
    timeout_seconds: int
    production_checks_after: list
    suites: list
    raw: dict = field(repr=False)

    def suite(self, suite_id):
        for s in self.suites:
            if s.id == suite_id:
                return s
        raise KeyError(suite_id)


@dataclass
class Reconciliation:
    missing: list
    unregistered: list

    @property
    def ok(self):
        return not self.missing and not self.unregistered


def _fail(message):
    raise RegistryError(message)


def _safe_relative(path_text, what):
    if not isinstance(path_text, str) or not path_text or "\\" in path_text or ":" in path_text:
        _fail(f"{what} must be a relative forward-slash path: {path_text!r}")
    pure = PurePosixPath(path_text)
    if pure.is_absolute() or any(part in ("..", ".", "") for part in pure.parts):
        _fail(f"{what} must stay inside the source tree: {path_text!r}")
    return pure.as_posix()


def _replay_history(history):
    """Effective reference per suite after applying the approval trail in order."""
    if not isinstance(history, list) or not history:
        _fail("referenceHistory must be a non-empty list")
    first = history[0]
    if first.get("change") != "initial" or not isinstance(first.get("values"), dict):
        _fail("referenceHistory must start with an 'initial' entry carrying 'values'")
    effective = {}
    for index, entry in enumerate(history):
        for key in ("date", "change", "reason", "approvedBy"):
            if not entry.get(key):
                _fail(f"referenceHistory[{index}] requires a non-empty '{key}'")
        if index == 0:
            effective = dict(first["values"])
            continue
        if entry["change"] not in ("add", "update", "remove"):
            _fail(f"referenceHistory[{index}] change must be add, update or remove")
        suite = entry.get("suite")
        if not suite:
            _fail(f"referenceHistory[{index}] requires 'suite'")
        if "from" not in entry or "to" not in entry:
            _fail(f"referenceHistory[{index}] requires 'from' and 'to'")
        if effective.get(suite) != entry["from"]:
            _fail(f"referenceHistory[{index}] 'from' {entry['from']!r} does not match the current reference "
                  f"{effective.get(suite)!r} for {suite}")
        if entry["to"] is None:
            effective.pop(suite, None)
        else:
            effective[suite] = entry["to"]
    return effective


def load(path):
    path = Path(path)
    try:
        raw = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        _fail(f"cannot read registry {path}: {exc}")
    if not isinstance(raw, dict):
        _fail("registry must be a JSON object")
    for key in REQUIRED_KEYS:
        if key not in raw:
            _fail(f"registry missing '{key}'")
    if raw["schema"] != 1:
        _fail(f"unsupported registry schema {raw['schema']!r}")
    discovery = raw["discovery"]
    if not isinstance(discovery, dict) or set(discovery) - set(KINDS):
        _fail("discovery must map known kinds to glob patterns")
    for kind, pattern in discovery.items():
        _safe_relative(pattern, f"discovery pattern for {kind}")
    timeout = raw["timeoutSeconds"]
    if not isinstance(timeout, int) or isinstance(timeout, bool) or timeout <= 0:
        _fail("timeoutSeconds must be a positive integer")
    builds = raw["solutionBuilds"]
    if not isinstance(builds, dict) or not builds.get("solution") or not builds.get("configurations"):
        _fail("solutionBuilds requires 'solution' and 'configurations'")
    _safe_relative(builds["solution"], "solution path")
    if not isinstance(raw["suites"], list):
        _fail("suites must be a list")

    suites, ids, paths = [], set(), set()
    for index, entry in enumerate(raw["suites"]):
        sid = entry.get("id")
        if not sid or not isinstance(sid, str):
            _fail(f"suites[{index}] requires an id")
        if sid in ids:
            _fail(f"duplicate suite id {sid}")
        kind = entry.get("kind")
        if kind not in KINDS:
            _fail(f"suite {sid}: unknown kind {kind!r}")
        if entry.get("result") != KINDS[kind]:
            _fail(f"suite {sid}: result format must be {KINDS[kind]!r} for kind {kind}")
        rel = _safe_relative(entry.get("path"), f"suite path for {sid}")
        if rel.lower() in paths:
            _fail(f"duplicate suite path {rel}")
        ref = entry.get("reference")
        if not isinstance(ref, int) or isinstance(ref, bool) or ref <= 0:
            _fail(f"suite {sid}: reference must be a positive integer")
        ids.add(sid)
        paths.add(rel.lower())
        suites.append(Suite(sid, kind, rel, entry["result"], ref))
    if not suites:
        _fail("registry lists no suites")

    gate = raw["gate"]
    if gate not in ids:
        _fail(f"gate {gate!r} is not a registered suite")
    if suites[0].id != gate:
        _fail("gate must be the first suite in execution order")
    if suites[0].kind != "dotnet-console":
        _fail("gate must be a dotnet-console suite")
    checks = raw["productionChecksAfter"]
    if not isinstance(checks, list) or gate not in checks:
        _fail("productionChecksAfter must include the gate")
    for sid in checks:
        if sid not in ids:
            _fail(f"productionChecksAfter names unknown suite {sid!r}")

    effective = _replay_history(raw["referenceHistory"])
    for s in suites:
        if effective.get(s.id) != s.reference:
            _fail(f"reference {s.reference} for {s.id} is not justified by referenceHistory "
                  f"(history gives {effective.get(s.id)!r})")
    stale = sorted(set(effective) - ids)
    if stale:
        _fail(f"referenceHistory still lists suites that are not registered: {', '.join(stale)} "
              "(record a 'remove' entry)")

    return Registry(path=path, gate=gate, discovery=dict(discovery), solution=builds["solution"],
                    solution_configurations=list(builds["configurations"]),
                    suite_configuration=raw["suiteConfiguration"], timeout_seconds=timeout,
                    production_checks_after=list(checks), suites=suites, raw=raw)


def discover(reg, source_root):
    """Suite paths found on disk by the registry's discovery rules (relative, forward slashes)."""
    root = Path(source_root)
    found = set()
    for kind, pattern in reg.discovery.items():
        for match in root.glob(pattern):
            if not match.is_file():
                continue
            if any(part in ("bin", "obj") for part in match.relative_to(root).parts):
                continue
            target = match.parent if kind == "python-unittest" else match
            found.add(target.relative_to(root).as_posix())
    return found


def reconcile(reg, source_root):
    registered = {s.path for s in reg.suites}
    found = discover(reg, source_root)
    return Reconciliation(missing=sorted(registered - found), unregistered=sorted(found - registered))
