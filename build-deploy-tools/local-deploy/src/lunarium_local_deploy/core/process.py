"""Direct local process management (no systemd)."""

from __future__ import annotations

import contextlib
import json
import os
import signal
import subprocess
import time
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path

from lunarium_local_deploy.core.models import ProcessState

STATE_DIR_NAME = ".ldeploy"
STATE_FILE_NAME = "state.json"
CONSOLE_LOG_RELATIVE = Path("Logs") / "console.log"
RUNTIME_LOG_RELATIVE = Path("Logs") / "Runtime" / "Runtime.log"


class ProcessError(RuntimeError):
    """Raised when a managed local process cannot be started or stopped."""


@dataclass(frozen=True, slots=True)
class ProcessStatusResult:
    was_running: bool
    pid: int | None = None
    forced_kill: bool = False


def state_dir(project_dir: Path) -> Path:
    return project_dir / STATE_DIR_NAME


def _state_path(project_dir: Path) -> Path:
    return state_dir(project_dir) / STATE_FILE_NAME


def ensure_private_state_dir(project_dir: Path) -> Path:
    directory = state_dir(project_dir)
    directory.mkdir(parents=True, exist_ok=True, mode=0o700)
    os.chmod(directory, 0o700)
    return directory


def _write_state(project_dir: Path, state: ProcessState) -> None:
    directory = ensure_private_state_dir(project_dir)
    path = directory / STATE_FILE_NAME
    payload = {
        "pid": state.pid,
        "proc_start_ticks": state.proc_start_ticks,
        "started_at": state.started_at,
        "binary": state.binary,
        "console_log": state.console_log,
    }
    tmp = directory / f".{STATE_FILE_NAME}.tmp"
    tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    os.chmod(tmp, 0o600)
    os.replace(tmp, path)
    os.chmod(path, 0o600)


def _clear_state(project_dir: Path) -> None:
    path = _state_path(project_dir)
    with contextlib.suppress(FileNotFoundError):
        path.unlink()


def _read_state(project_dir: Path) -> ProcessState | None:
    path = _state_path(project_dir)
    if not path.is_file():
        return None
    try:
        raw = json.loads(path.read_text(encoding="utf-8"))
        return ProcessState(
            pid=int(raw["pid"]),
            proc_start_ticks=str(raw["proc_start_ticks"]),
            started_at=str(raw["started_at"]),
            binary=str(raw["binary"]),
            console_log=str(raw["console_log"]),
        )
    except (OSError, ValueError, KeyError, TypeError, json.JSONDecodeError):
        return None


def _proc_stat(pid: int) -> tuple[str, str] | None:
    """Return (state, starttime_ticks) from /proc/<pid>/stat."""

    try:
        raw = Path(f"/proc/{pid}/stat").read_text(encoding="utf-8")
    except OSError:
        return None
    end = raw.rfind(")")
    if end < 0:
        return None
    fields = raw[end + 2 :].split()
    if len(fields) <= 19:
        return None
    return fields[0], fields[19]


def _proc_start_ticks(pid: int) -> str | None:
    info = _proc_stat(pid)
    return info[1] if info else None


def _is_alive(pid: int, expected_start: str | None = None) -> bool:
    info = _proc_stat(pid)
    if info is None:
        return False
    state, start = info
    if state in {"Z", "X", "x"}:
        return False
    return not (expected_start and start != expected_start)


def _signal_group(pid: int, sig: int) -> None:
    try:
        os.killpg(pid, sig)
    except ProcessLookupError:
        return
    except PermissionError:
        with contextlib.suppress(ProcessLookupError):
            os.kill(pid, sig)
    else:
        return


def _wait_dead(pid: int, expected_start: str | None, timeout: float) -> bool:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if not _is_alive(pid, expected_start):
            return True
        with contextlib.suppress(ChildProcessError):
            os.waitpid(pid, os.WNOHANG)
        time.sleep(0.05)
    return not _is_alive(pid, expected_start)


def get_running_state(project_dir: Path) -> ProcessState | None:
    state = _read_state(project_dir)
    if state is None:
        return None
    if not _is_alive(state.pid, state.proc_start_ticks):
        _clear_state(project_dir)
        return None
    return state


def start_process(
    project_dir: Path,
    binary: Path,
    *,
    wait_seconds: float = 0.5,
) -> ProcessState:
    """Start a detached process with CWD=project_dir and .bundle extraction dir."""

    if get_running_state(project_dir) is not None:
        raise ProcessError("项目已在运行")
    if not binary.is_file():
        raise ProcessError(f"二进制不存在: {binary}")
    if not os.access(binary, os.X_OK):
        raise ProcessError(f"二进制不可执行: {binary}")

    ensure_private_state_dir(project_dir)
    console_log = project_dir / CONSOLE_LOG_RELATIVE
    console_log.parent.mkdir(parents=True, exist_ok=True)
    bundle_dir = project_dir / ".bundle"
    bundle_dir.mkdir(parents=True, exist_ok=True)
    os.chmod(bundle_dir, 0o700)

    env = os.environ.copy()
    env["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(bundle_dir)

    with console_log.open("ab") as handle:
        proc = subprocess.Popen(
            [str(binary)],
            cwd=str(project_dir),
            env=env,
            stdin=subprocess.DEVNULL,
            stdout=handle,
            stderr=subprocess.STDOUT,
            start_new_session=True,
        )
    started_at = datetime.now(UTC).isoformat()
    start_ticks = _proc_start_ticks(proc.pid) or ""
    state = ProcessState(
        pid=proc.pid,
        proc_start_ticks=start_ticks,
        started_at=started_at,
        binary=str(binary),
        console_log=str(console_log),
    )
    _write_state(project_dir, state)

    if wait_seconds > 0:
        time.sleep(wait_seconds)
    if not _is_alive(proc.pid, start_ticks or None):
        exit_code = proc.poll()
        _clear_state(project_dir)
        tail = read_log_tail(project_dir, source="console", lines=20)
        message = f"进程启动后立即退出（exit={exit_code}）"
        if tail:
            message += f"\n最近日志:\n{tail}"
        raise ProcessError(message)
    return state


def stop_process(project_dir: Path, *, timeout: float = 30.0) -> ProcessStatusResult:
    state = _read_state(project_dir)
    if state is None:
        return ProcessStatusResult(was_running=False)
    if not _is_alive(state.pid, state.proc_start_ticks):
        _clear_state(project_dir)
        return ProcessStatusResult(was_running=False)

    _signal_group(state.pid, signal.SIGTERM)
    if _wait_dead(state.pid, state.proc_start_ticks, timeout):
        _clear_state(project_dir)
        return ProcessStatusResult(was_running=True, pid=state.pid)

    _signal_group(state.pid, signal.SIGKILL)
    _wait_dead(state.pid, state.proc_start_ticks, 5.0)
    _clear_state(project_dir)
    return ProcessStatusResult(was_running=True, pid=state.pid, forced_kill=True)


def restart_process(project_dir: Path, binary: Path, *, timeout: float = 30.0) -> ProcessState:
    stop_process(project_dir, timeout=timeout)
    return start_process(project_dir, binary)


def read_log_tail(
    project_dir: Path,
    *,
    source: str = "console",
    lines: int = 200,
) -> str:
    relative = RUNTIME_LOG_RELATIVE if source == "runtime" else CONSOLE_LOG_RELATIVE
    path = project_dir / relative
    if not path.is_file():
        return ""
    try:
        text = path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return ""
    content_lines = text.splitlines()
    if lines <= 0:
        return ""
    return "\n".join(content_lines[-lines:])


def read_deploy_logs(project_dir: Path, *, lines: int = 200) -> str:
    return read_log_tail(project_dir, source="console", lines=lines)
