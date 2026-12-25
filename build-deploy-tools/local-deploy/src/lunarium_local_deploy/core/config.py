"""Configuration JSON generation and secret path rewriting."""

from __future__ import annotations

import contextlib
import json
import os
import re
import tempfile
from pathlib import Path
from typing import Any

from lunarium_local_deploy.core.models import Project, SecretSpec

SECRET_FIELD_KINDS: dict[str, str] = {
    "BotTokenFile": "token",
    "ApiKeyFile": "api_key",
    "AuthTokenFile": "rpc",
}

_SAFE_NAME_RE = re.compile(r"^[A-Za-z0-9._-]+$")


class ConfigError(ValueError):
    """Raised when a config template or existing config cannot be processed."""


def _sanitize_name(value: str, fallback: str) -> str:
    candidate = value.strip()
    if candidate and _SAFE_NAME_RE.match(candidate) and candidate not in {".", ".."}:
        return candidate
    cleaned = re.sub(r"[^A-Za-z0-9._-]+", "_", candidate).strip("._")
    return cleaned or fallback


def _project_slug(project: Project) -> str:
    return re.sub(r"[^A-Za-z0-9]+", "_", project.name).strip("_").upper() or "BOT"


def _derive_secret_name(
    field_name: str,
    current_value: Any,
    *,
    node: dict[str, Any],
    path: tuple[str, ...],
    project: Project,
) -> str:
    # Always derive the fixed filename from schema context (env var / RPC service / project),
    # never from a previous arbitrary path in an existing config.
    _ = current_value
    return _fallback_secret_name(field_name, path, project, node)


def _fallback_secret_name(
    field_name: str,
    path: tuple[str, ...],
    project: Project,
    node: dict[str, Any],
) -> str:
    slug = _project_slug(project)
    if field_name == "BotTokenFile":
        env = node.get("BotTokenEnvVar")
        if isinstance(env, str) and env.strip():
            return _sanitize_name(env, f"{slug}_BOT_TOKEN")
        return f"{slug}_BOT_TOKEN"

    if field_name == "ApiKeyFile":
        env = node.get("ApiKeyEnvironmentVariable")
        if isinstance(env, str) and env.strip():
            return _sanitize_name(env, "DEEPSEEK_API_KEY")
        return "DEEPSEEK_API_KEY"

    if field_name == "AuthTokenFile":
        if "Remote" in path:
            remote_index = path.index("Remote")
            if remote_index + 1 < len(path):
                service = path[remote_index + 1]
                service_slug = re.sub(r"[^A-Za-z0-9]+", "_", service).strip("_").upper()
                if service_slug:
                    return f"{service_slug}_RPC_AUTHTOKEN"
        return f"{slug}_RPC_AUTHTOKEN"

    return f"{slug}_{field_name.upper()}"


def rewrite_config_paths(
    data: dict[str, Any],
    project: Project,
    secrets_dir: Path,
) -> tuple[dict[str, Any], list[SecretSpec]]:
    """Rewrite secret path fields to fixed paths inside ``secrets_dir``.

    Modifies ``data`` in place and returns it together with the unique secret specs.
    """

    if not isinstance(data, dict):
        raise ConfigError("配置根节点必须是 JSON object")

    secrets_dir = secrets_dir.expanduser().resolve()
    specs: dict[Path, SecretSpec] = {}

    def walk(value: Any, path: tuple[str, ...]) -> None:
        if isinstance(value, dict):
            for key in list(value.keys()):
                item = value[key]
                if key in SECRET_FIELD_KINDS and isinstance(item, str):
                    name = _derive_secret_name(
                        key,
                        item,
                        node=value,
                        path=(*path, key),
                        project=project,
                    )
                    target = (secrets_dir / name).resolve()
                    value[key] = str(target)
                    if target not in specs:
                        specs[target] = SecretSpec(
                            name=name,
                            path=target,
                            field_path=".".join((*path, key)),
                            kind=SECRET_FIELD_KINDS[key],
                        )
                else:
                    walk(item, (*path, key))
        elif isinstance(value, list):
            for index, item in enumerate(value):
                walk(item, (*path, str(index)))

    walk(data, ())
    return data, list(specs.values())


def load_config_json(path: Path) -> dict[str, Any]:
    try:
        raw = path.read_text(encoding="utf-8-sig")
    except OSError as exc:
        raise ConfigError(f"无法读取配置 {path}: {exc}") from exc
    try:
        data = json.loads(raw)
    except json.JSONDecodeError as exc:
        raise ConfigError(f"配置 JSON 语法错误 ({path}): {exc}") from exc
    if not isinstance(data, dict):
        raise ConfigError(f"配置根节点必须是 JSON object: {path}")
    return data


def write_config_atomic(path: Path, data: dict[str, Any], *, mode: int = 0o600) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    payload = json.dumps(data, ensure_ascii=False, indent=2) + "\n"
    fd, tmp_name = tempfile.mkstemp(prefix=f".{path.name}.", suffix=".tmp", dir=path.parent)
    tmp_path = Path(tmp_name)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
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


def prepare_config(
    project: Project,
    dest: Path,
    secrets_dir: Path,
    *,
    reset_config: bool = False,
) -> tuple[Path, list[SecretSpec]]:
    """Create or update ``<dest>/appsettings.json`` and return secret specs."""

    dest.mkdir(parents=True, exist_ok=True)
    config_path = dest / "appsettings.json"
    template = load_config_json(project.template_path)

    data = load_config_json(config_path) if config_path.exists() and not reset_config else template

    data, specs = rewrite_config_paths(data, project, secrets_dir)
    write_config_atomic(config_path, data)
    return config_path, specs


def extract_secret_specs(
    data: dict[str, Any],
    project: Project,
    secrets_dir: Path,
) -> list[SecretSpec]:
    """Return planned secret specs for a config without mutating it."""

    copied = json.loads(json.dumps(data))
    _, specs = rewrite_config_paths(copied, project, secrets_dir)
    return specs
