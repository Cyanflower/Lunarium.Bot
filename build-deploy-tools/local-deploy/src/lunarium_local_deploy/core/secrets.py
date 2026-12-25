"""Secret directory/file creation, permissions, and token generation."""

from __future__ import annotations

import contextlib
import os
import secrets as py_secrets
import stat
import string
import tempfile
from pathlib import Path

from lunarium_local_deploy.core.models import SecretSpec, SecretStatus

RPC_TOKEN_PREFIX = "Lunarium.RPC"
RPC_TOKEN_LENGTH = 32
_RPC_ALPHABET = string.ascii_letters + string.digits
MAX_SECRET_BYTES = 4096


class SecretError(ValueError):
    """Raised when a secret file value cannot be written."""


def generate_rpc_token() -> str:
    random_part = "".join(py_secrets.choice(_RPC_ALPHABET) for _ in range(RPC_TOKEN_LENGTH))
    return f"{RPC_TOKEN_PREFIX}.{random_part}"


def ensure_private_dir(path: Path) -> None:
    path.mkdir(parents=True, exist_ok=True, mode=0o700)
    os.chmod(path, 0o700)


def write_secret_atomic(path: Path, content: str, *, mode: int = 0o600) -> None:
    path = path.expanduser()
    ensure_private_dir(path.parent)
    payload = content.encode("utf-8")
    fd, tmp_name = tempfile.mkstemp(prefix=f".{path.name}.", suffix=".tmp", dir=path.parent)
    tmp_path = Path(tmp_name)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(payload)
            handle.flush()
            os.fsync(handle.fileno())
        os.chmod(tmp_path, mode)
        os.replace(tmp_path, path)
        os.chmod(path, mode)
    finally:
        if tmp_path.exists():
            with contextlib.suppress(OSError):
                tmp_path.unlink()


def set_secret_value(path: Path, value: str) -> None:
    normalized = value.strip()
    if not normalized:
        raise SecretError("密钥内容不能为空")
    if "\n" in normalized or "\r" in normalized:
        raise SecretError("密钥内容不能包含换行符")
    if len(normalized.encode("utf-8")) > MAX_SECRET_BYTES:
        raise SecretError(f"密钥内容超过上限（{MAX_SECRET_BYTES} 字节）")
    write_secret_atomic(path, normalized)


def ensure_secret_file(spec: SecretSpec) -> str:
    """Create or tighten a secret file; returns ``created``/``filled``/``kept``."""

    path = spec.path
    ensure_private_dir(path.parent)
    if path.exists():
        os.chmod(path, 0o600)
        if spec.is_rpc and path.is_file() and path.stat().st_size == 0:
            write_secret_atomic(path, generate_rpc_token())
            return "filled"
        return "kept"

    if spec.is_rpc:
        write_secret_atomic(path, generate_rpc_token())
        return "created"
    write_secret_atomic(path, "")
    return "created"


def ensure_secrets(specs: list[SecretSpec]) -> dict[str, str]:
    return {spec.name: ensure_secret_file(spec) for spec in specs}


def _is_configured(path: Path) -> bool:
    try:
        if not path.is_file() or path.stat().st_size == 0:
            return False
        if path.stat().st_size > MAX_SECRET_BYTES:
            return True
        return bool(path.read_text(encoding="utf-8", errors="ignore").strip())
    except OSError:
        return False


def inspect_secrets(specs: list[SecretSpec]) -> list[SecretStatus]:
    statuses: list[SecretStatus] = []
    for spec in specs:
        exists = spec.path.is_file()
        mode = "-"
        if exists:
            try:
                mode = f"{stat.S_IMODE(spec.path.stat().st_mode):04o}"
            except OSError:
                mode = "????"
        statuses.append(
            SecretStatus(
                spec=spec,
                exists=exists,
                configured=_is_configured(spec.path),
                mode=mode,
            )
        )
    return statuses
