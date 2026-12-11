from __future__ import annotations

import os
import tempfile
import threading
import time
from contextlib import contextmanager
from pathlib import Path
from typing import Any, Iterator

try:
    import fcntl
except ImportError:  # pragma: no cover - Windows
    fcntl = None  # type: ignore[assignment]

try:
    import msvcrt
except ImportError:  # pragma: no cover - POSIX
    msvcrt = None  # type: ignore[assignment]

_ROOT_LOCKS_GUARD = threading.Lock()
_ROOT_LOCKS: dict[str, threading.RLock] = {}
_ROOT_LOCK_STATE = threading.local()


def _get_root_lock(root_key: str) -> threading.RLock:
    with _ROOT_LOCKS_GUARD:
        return _ROOT_LOCKS.setdefault(root_key, threading.RLock())


def _acquire_file_lock(lock_file: Any) -> bool:
    if fcntl is not None:
        fcntl.flock(lock_file.fileno(), fcntl.LOCK_EX)
        return True
    if msvcrt is None:
        return False
    lock_file.seek(0)
    if os.fstat(lock_file.fileno()).st_size == 0:
        lock_file.write(b"\0")
        lock_file.flush()
    lock_file.seek(0)
    for attempt in range(50):
        try:
            msvcrt.locking(lock_file.fileno(), msvcrt.LK_LOCK, 1)
            return True
        except OSError:
            if attempt == 49:
                raise
            time.sleep(0.05)
    return False


def _release_file_lock(lock_file: Any, locked: bool) -> None:
    try:
        if locked and fcntl is not None:
            fcntl.flock(lock_file.fileno(), fcntl.LOCK_UN)
        elif locked and msvcrt is not None:
            lock_file.seek(0)
            msvcrt.locking(lock_file.fileno(), msvcrt.LK_UNLCK, 1)
    finally:
        lock_file.close()


@contextmanager
def locked_root(root_dir: Path) -> Iterator[None]:
    """Serialize read-modify-write across threads, instances, and OS processes."""
    key = str(root_dir)
    with _get_root_lock(key):
        depths = getattr(_ROOT_LOCK_STATE, "depths", None)
        if depths is None:
            depths = _ROOT_LOCK_STATE.depths = {}
        depth = depths.get(key, 0)
        depths[key] = depth + 1
        lock_file, locked = None, False
        try:
            if depth == 0:
                root_dir.mkdir(parents=True, exist_ok=True)
                lock_file = open(root_dir / ".knowledge.lock", "a+b")
                locked = _acquire_file_lock(lock_file)
            yield
        finally:
            if depth == 0 and lock_file is not None:
                _release_file_lock(lock_file, locked)
            if depths.get(key, 1) <= 1:
                depths.pop(key, None)
            else:
                depths[key] -= 1


def write_text_atomic(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=f".{path.name}.", suffix=".tmp", dir=str(path.parent))
    fd_owned = True
    try:
        handle = os.fdopen(fd, "w", encoding="utf-8")
        fd_owned = False
        with handle:
            handle.write(text)
        for attempt in range(10):
            try:
                os.replace(tmp_name, path)
                return
            except PermissionError:
                if attempt == 9:
                    raise
                time.sleep(0.02 * (attempt + 1))
    except Exception:
        if fd_owned:
            try:
                os.close(fd)
            except OSError:
                pass
        try:
            os.unlink(tmp_name)
        except OSError:
            pass
        raise
