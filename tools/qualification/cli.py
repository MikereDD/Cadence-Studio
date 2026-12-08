"""Command-line interface: ``python -m tools.qualification <command>``.

Commands
  run             run the regression matrix against a frozen source tree (real production only; no test seams)
  freeze          export a commit with ``git archive`` into a new directory and write its SHA-256 manifest
  registry-check  validate the suite registry and compare it with the suites found in a source tree
  inventory       write a read-only full inventory of real production (for preconditions and reconciliation)
  compare         compare two inventories
"""
import argparse
import datetime
import hashlib
import json
import os
import subprocess
import sys
import tarfile
from pathlib import Path

from . import paths, production, registry as registry_mod, runner

EXIT_CODES = """exit codes:
  0 QUALIFIED              every registered suite ran in order and matched its reference; production unchanged
  1 NOT QUALIFIED          stopped on a blocking failure, or a final check failed (see summary.json)
  2 REFUSED                invalid arguments or unmet preconditions; no suite was started
  3 OWNERSHIP UNRESOLVED   owned processes could not be confirmed exited; the watcher was left running
                           (stop it with <output>\watcher.jsonl.stop once they have exited)
  4 INTERNAL ERROR         unexpected runner error; evidence kept, treat as not qualified (if finishing failed,
                           the watcher was left running as well)
"""


class _Parser(argparse.ArgumentParser):
    def error(self, message):
        self.print_usage(sys.stderr)
        print(f"{self.prog}: error: {message}", file=sys.stderr)
        sys.exit(runner.REFUSED)


def _refuse(message):
    print(f"REFUSED {message}", file=sys.stderr)
    return runner.REFUSED


def _cmd_run(args):
    try:
        toolchain = runner.Toolchain.from_path()
    except (FileNotFoundError, ValueError) as exc:
        return _refuse(f"toolchain: {exc}")
    source = Path(args.source)
    registry = Path(args.registry) if args.registry else source / "tools" / "qualification" / "suites.json"
    refusal = _registry_refusal(registry, source, Path(args.manifest))
    if refusal:
        return _refuse(refusal)
    config = runner.RunConfig(source=source, manifest=Path(args.manifest), registry=registry,
                              output=Path(args.output), fixture=Path(args.fixture),
                              target=production.ProductionTarget.real(), toolchain=toolchain,
                              expect_inventory=Path(args.expect_inventory) if args.expect_inventory else None)
    result = runner.run(config)
    if result.verdict == "REFUSED":
        print(f"REFUSED {result.reason}", file=sys.stderr)
    print(f"{result.verdict} (exit {result.exit_code})" + (f" evidence: {result.output}" if result.output else ""))
    return result.exit_code


def _registry_refusal(registry, source, manifest):
    """The registry governs the run, so it must be part of the frozen, manifest-verified source: a regular file
    inside the source (also after resolution, without reparse points) that is listed in the manifest."""
    if not source.is_dir():
        return None  # reported by the runner ("source tree not found")
    try:
        resolved = paths.contained_file(registry, source)
    except paths.UnsafeRootError as exc:
        return f"registry must be inside the source tree (so the manifest covers it): {exc}"
    if not manifest.is_file():
        return None  # reported by the runner ("manifest not found")
    try:
        listed = runner.read_manifest(manifest)
    except runner._Refusal as exc:
        return f"manifest unusable: {exc}"
    relative = resolved.relative_to(os.path.realpath(source)).as_posix()
    if relative not in listed:
        return f"registry {relative} is not listed in the source manifest"
    return None


def _cmd_registry_check(args):
    try:
        reg = registry_mod.load(args.registry)
    except registry_mod.RegistryError as exc:
        return _refuse(str(exc))
    rec = registry_mod.reconcile(reg, args.source)
    print(f"registry {args.registry}: {len(reg.suites)} suites, gate {reg.gate}")
    if not rec.ok:
        return _refuse(f"membership differs: missing {rec.missing}; unregistered {rec.unregistered}")
    print("membership matches the source tree")
    return 0


def _git(repo, *args):
    return subprocess.run(["git", "-C", str(repo), *args], capture_output=True, text=True,
                          creationflags=subprocess.CREATE_NO_WINDOW)


def _safe_members(tar, dest):
    root = os.path.abspath(dest)
    for member in tar:
        target = os.path.abspath(os.path.join(root, member.name))
        if not (target == root or target.startswith(root + os.sep)) or member.issym() or member.islnk() or \
                member.isdev():
            raise ValueError(f"unsafe archive member {member.name!r}")
        yield member


def _cmd_freeze(args):
    repo = Path(os.path.abspath(args.repo))
    dest = Path(args.dest)
    manifest = Path(args.manifest)
    commit = _git(repo, "rev-parse", "--verify", "--quiet", f"{args.rev}^{{commit}}")
    if commit.returncode != 0:
        return _refuse(f"revision {args.rev!r} not found in {repo}")
    commit = commit.stdout.strip()
    tree = _git(repo, "rev-parse", f"{commit}^{{tree}}").stdout.strip()
    try:
        protected = production.ProductionTarget.real().protected_roots()
        paths._check_lexical("destination", dest, repo, protected)
        paths._check_filesystem("destination", dest)
        if not manifest.is_absolute() or os.path.lexists(manifest) or not manifest.parent.is_dir():
            raise paths.UnsafeRootError("manifest must be a new absolute file path in an existing directory")
        if paths._inside_or_equal(manifest, dest) or paths._inside_or_equal(manifest, repo):
            raise paths.UnsafeRootError("manifest must be outside the destination and the repository")
    except paths.UnsafeRootError as exc:
        return _refuse(str(exc))
    dest.mkdir()
    archive = subprocess.Popen(["git", "-C", str(repo), "archive", "--format=tar", commit], stdout=subprocess.PIPE,
                               creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        with tarfile.open(fileobj=archive.stdout, mode="r|") as tar:
            tar.extractall(dest, members=_safe_members(tar, dest))
    except (tarfile.TarError, ValueError, OSError) as exc:
        archive.kill()
        archive.wait()
        print(f"export failed ({exc}); the partial export is kept for inspection", file=sys.stderr)
        return runner.INTERNAL_ERROR
    if archive.wait() != 0:
        print("git archive failed; the partial export is kept for inspection", file=sys.stderr)
        return runner.INTERNAL_ERROR
    lines = []
    for p in sorted(dest.rglob("*")):
        if p.is_file():
            lines.append(f"{hashlib.sha256(p.read_bytes()).hexdigest()}  {p.relative_to(dest).as_posix()}")
    manifest.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    identity = {"repo": str(repo), "rev": args.rev, "commit": commit, "tree": tree, "files": len(lines),
                "dest": str(dest), "manifest": str(manifest),
                "manifestSha256": hashlib.sha256(manifest.read_bytes()).hexdigest(),
                "created": datetime.datetime.now().astimezone().isoformat()}
    Path(str(manifest) + ".identity.json").write_text(json.dumps(identity, indent=2), encoding="utf-8")
    print(json.dumps(identity, indent=2))
    return 0


def _cmd_inventory(args):
    out = Path(args.out)
    if os.path.lexists(out):
        return _refuse(f"refusing to overwrite {out}")
    data = production.inventory(production.ProductionTarget.real())
    out.write_text(json.dumps(data), encoding="utf-8")
    print(json.dumps({"runValue": data["runValue"], "processes": data["processes"], **data["summary"]}))
    return 0


def _cmd_compare(args):
    a, b = (json.loads(Path(p).read_text(encoding="utf-8")) for p in (args.before, args.after))
    result = production.compare_inventories(a, b)
    if args.out:
        if os.path.lexists(args.out):
            return _refuse(f"refusing to overwrite {args.out}")
        Path(args.out).write_text(json.dumps(result, indent=1), encoding="utf-8")
    print(json.dumps({"identical": result["identical"], "roots": {n: r["identical"] for n, r in result["roots"].items()}}))
    return 0 if result["identical"] else runner.NOT_QUALIFIED


def build_parser():
    parser = _Parser(prog="python -m tools.qualification", description=__doc__,
                     formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True, parser_class=_Parser)
    run = sub.add_parser("run", help="run the regression matrix", epilog=EXIT_CODES,
                         formatter_class=argparse.RawDescriptionHelpFormatter,
                         description="Run the registered matrix against a frozen source tree. Production is the "
                                     "real Known Folder profile; it is only read.")
    run.add_argument("--source", required=True, help="frozen exported source tree (see 'freeze')")
    run.add_argument("--manifest", required=True, help="SHA-256 manifest of the source tree")
    run.add_argument("--output", required=True, help="new evidence directory (must not exist)")
    run.add_argument("--fixture", required=True, help="new disposable fixture directory (must not exist)")
    run.add_argument("--registry", help="suite registry (default: <source>/tools/qualification/suites.json)")
    run.add_argument("--expect-inventory", help="refuse unless production equals this earlier full inventory")
    run.set_defaults(handler=_cmd_run)
    freeze = sub.add_parser("freeze", help="export a commit and write its manifest")
    freeze.add_argument("--repo", required=True)
    freeze.add_argument("--rev", default="HEAD")
    freeze.add_argument("--dest", required=True, help="new directory outside the repository")
    freeze.add_argument("--manifest", required=True, help="new manifest file outside the destination")
    freeze.set_defaults(handler=_cmd_freeze)
    check = sub.add_parser("registry-check", help="validate the registry against a source tree")
    check.add_argument("--registry", required=True)
    check.add_argument("--source", required=True)
    check.set_defaults(handler=_cmd_registry_check)
    inv = sub.add_parser("inventory", help="read-only full production inventory")
    inv.add_argument("--out", required=True)
    inv.set_defaults(handler=_cmd_inventory)
    cmp_ = sub.add_parser("compare", help="compare two inventories")
    cmp_.add_argument("before")
    cmp_.add_argument("after")
    cmp_.add_argument("--out")
    cmp_.set_defaults(handler=_cmd_compare)
    return parser


def main(argv=None):
    args = build_parser().parse_args(argv)
    return args.handler(args)
