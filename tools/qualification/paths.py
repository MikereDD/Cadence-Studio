"""Safety rules for the runner's explicit, disposable output and fixture roots.

Both roots must be new directories on a local fixed drive, reached through canonical paths without any reparse point,
distinct from each other and from the source tree, and disjoint from protected production locations. Validation is
complete before anything is created; nothing is ever deleted.
"""
import ctypes
import os
import stat
from dataclasses import dataclass, field
from pathlib import Path

MARKER = ".cadence-qualification-root"
DRIVE_FIXED = 3


class UnsafeRootError(ValueError):
    pass


@dataclass
class ProtectedRoots:
    """``no_overlap``: a root may not be equal to, inside, or an ancestor of these (production data).
    ``not_ancestor``: a root may not be equal to or an ancestor of these, but may live inside them (e.g. LocalAppData,
    which contains the user's Temp directory)."""
    no_overlap: list = field(default_factory=list)
    not_ancestor: list = field(default_factory=list)


def _key(path):
    return os.path.normcase(os.path.abspath(str(path))).rstrip("\\/")


def _inside_or_equal(child, parent):
    c, p = _key(child), _key(parent)
    return c == p or c.startswith(p + os.sep)


def is_reparse_point(path):
    try:
        return bool(os.lstat(path).st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT)
    except FileNotFoundError:
        return False


def short_path(path):
    """8.3 short form of an existing path, or None when unavailable."""
    buf = ctypes.create_unicode_buffer(32768)
    n = ctypes.windll.kernel32.GetShortPathNameW(str(path), buf, len(buf))
    return buf.value if 0 < n < len(buf) else None


def _drive_type(drive):
    return ctypes.windll.kernel32.GetDriveTypeW(drive + "\\")


def _check_lexical(name, root, source, protected):
    text = str(root)
    if not root.is_absolute():
        raise UnsafeRootError(f"{name} root must be an absolute path: {text!r}")
    drive, rest = os.path.splitdrive(text)
    if not drive or len(drive) != 2 or drive[1] != ":":
        raise UnsafeRootError(f"{name} root must be on a local drive letter, not {text!r}")
    if _drive_type(drive) != DRIVE_FIXED:
        raise UnsafeRootError(f"{name} root must be on a local fixed drive ({drive} is not)")
    if rest.strip("\\/") == "":
        raise UnsafeRootError(f"{name} root must not be a drive root: {text!r}")
    if _inside_or_equal(text, source) or _inside_or_equal(source, text):
        raise UnsafeRootError(f"{name} root overlaps the source tree {source}")
    for p in protected.no_overlap:
        if _inside_or_equal(text, p) or _inside_or_equal(p, text):
            raise UnsafeRootError(f"{name} root overlaps protected production location {p}")
    for p in protected.not_ancestor:
        if _inside_or_equal(p, text):
            raise UnsafeRootError(f"{name} root is (or contains) protected location {p}")


def _check_filesystem(name, root):
    text = str(root)
    if os.path.lexists(text):
        raise UnsafeRootError(f"{name} root already exists (roots are created fresh and never reused): {text}")
    parent = os.path.dirname(text.rstrip("\\/"))
    if not os.path.isdir(parent):
        raise UnsafeRootError(f"{name} root parent does not exist: {parent}")
    current = parent
    while True:
        if is_reparse_point(current):
            raise UnsafeRootError(f"{name} root has a reparse point in its ancestry: {current}")
        nxt = os.path.dirname(current)
        if nxt == current:
            break
        current = nxt
    if _key(os.path.realpath(parent)) != _key(parent):
        raise UnsafeRootError(f"{name} root parent is not a canonical long path: {parent} "
                              f"(resolves to {os.path.realpath(parent)})")


def contained_file(path, root):
    """Resolve a file that must lie inside ``root`` (e.g. the registry inside the frozen source), or raise.

    Rules, checked before anything is read or executed:
      * lexically inside ``root`` and not ``root`` itself (``..`` is normalised first);
      * no reparse point (junction, symbolic link, mount point) on any component between ``root`` and the file,
        whether it points outside the tree or back into it: either way the path is ambiguous;
      * the fully resolved path is still inside the fully resolved ``root``;
      * it exists and is a regular file.
    Returns the resolved path."""
    path, root = Path(os.path.abspath(str(path))), Path(os.path.abspath(str(root)))
    if not _inside_or_equal(path, root) or _key(path) == _key(root):
        raise UnsafeRootError(f"{path} must be inside {root}")
    current = path
    while _key(current) != _key(root):
        if is_reparse_point(current):
            raise UnsafeRootError(f"{path} is reached through a reparse point ({current}); refusing an ambiguous path")
        current = current.parent
    if not os.path.lexists(path):
        raise UnsafeRootError(f"{path} not found")
    resolved = Path(os.path.realpath(path))
    if not _inside_or_equal(resolved, os.path.realpath(root)):
        raise UnsafeRootError(f"{path} resolves to {resolved}, outside {root}")
    if not stat.S_ISREG(os.lstat(path).st_mode):
        raise UnsafeRootError(f"{path} is not a regular file")
    return resolved


def validate_new_roots(output, fixture, *, source, protected):
    """Lexical rules first (cheap, no filesystem access), then the pair rules, then filesystem state."""
    output, fixture = Path(output), Path(fixture)
    for name, root in (("output", output), ("fixture", fixture)):
        _check_lexical(name, root, Path(source), protected)
    if _key(output) == _key(fixture):
        raise UnsafeRootError("output and fixture roots must be distinct")
    if _inside_or_equal(output, fixture) or _inside_or_equal(fixture, output):
        raise UnsafeRootError("output and fixture roots must not be nested")
    for name, root in (("output", output), ("fixture", fixture)):
        _check_filesystem(name, root)
    return Path(os.path.abspath(output)), Path(os.path.abspath(fixture))


def create_roots(output, fixture):
    """Create both validated roots exclusively and mark them as disposable qualification roots."""
    for kind, root in (("output", output), ("fixture", fixture)):
        Path(root).mkdir(exist_ok=False)
        (Path(root) / MARKER).write_text(f"cadence-qualification {kind} root\n", encoding="utf-8")
