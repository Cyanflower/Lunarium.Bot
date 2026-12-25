"""Build/publish and artifact copy helpers."""

from __future__ import annotations

import contextlib
import hashlib
import os
import shutil
import subprocess
import tempfile
from collections.abc import Callable, Iterator
from pathlib import Path

from lunarium_local_deploy.core.models import Project

Printer = Callable[[str], None]


class BuildError(RuntimeError):
    """Raised when dotnet publish fails or the publish shape is invalid."""


def _is_config_artifact(path: Path) -> bool:
    name = path.name.lower()
    return name.startswith("appsettings") and (name.endswith(".json") or name.endswith(".jsonc"))


def prune_local_configs(folder: Path) -> list[str]:
    """Remove real local config files from a publish output directory."""

    removed: list[str] = []
    if not folder.is_dir():
        return removed
    for path in sorted(folder.rglob("*")):
        if not path.is_file():
            continue
        name = path.name.lower()
        if name in {"appsettings.json", "appsettings.jsonc", "appsettings.health.json"}:
            path.unlink()
            removed.append(path.relative_to(folder).as_posix())
    return removed


def detect_artifact(folder: Path) -> Path | None:
    """Return the unique executable publish artifact, or None."""

    if not folder.is_dir():
        return None
    candidates = [
        path
        for path in folder.iterdir()
        if path.is_file()
        and os.access(path, os.X_OK)
        and not path.name.endswith((".json", ".jsonc", ".sh", ".dll", ".pdb", ".so"))
    ]
    return candidates[0] if len(candidates) == 1 else None


def publish_project(
    project: Project,
    staging_root: Path,
    *,
    configuration: str = "Release",
    no_build: bool = False,
    dry_run: bool = False,
    repo_root: Path | None = None,
    on_output: Printer | None = None,
) -> Path:
    """Publish a project into its staging directory and return that directory."""

    out = staging_root / project.name

    if no_build:
        if not dry_run and not out.is_dir():
            raise BuildError(f"暂存目录不存在: {out}（先去掉 --no-build 构建）")
        if not dry_run:
            prune_local_configs(out)
            artifact = detect_artifact(out)
            if artifact is None:
                raise BuildError(f"暂存目录中找不到唯一可执行文件: {out}")
        return out

    cmd = ["dotnet", "publish", str(project.csproj), "-c", configuration, "-o", str(out), "--nologo"]
    if dry_run:
        if on_output:
            on_output("$ " + " ".join(cmd))
        return out

    if shutil.which("dotnet") is None:
        raise BuildError("缺少 dotnet 可执行文件")

    if out.exists():
        shutil.rmtree(out)
    out.mkdir(parents=True, exist_ok=True)

    proc = subprocess.Popen(
        cmd,
        cwd=str(repo_root) if repo_root is not None else None,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        bufsize=1,
    )
    assert proc.stdout is not None
    tail: list[str] = []
    for line in proc.stdout:
        clean = line.rstrip()
        tail.append(clean)
        if len(tail) > 40:
            tail.pop(0)
        if on_output:
            on_output(clean)
    rc = proc.wait()
    if rc != 0:
        detail = "\n".join(tail[-10:])
        raise BuildError(f"dotnet publish 失败 (rc={rc})\n{detail}")

    prune_local_configs(out)
    artifact = detect_artifact(out)
    if artifact is None:
        raise BuildError(f"在 {out} 中找不到唯一可执行文件（发布形态不符合预期）")
    return out


def _iter_publish_files(folder: Path) -> Iterator[Path]:
    for path in sorted(folder.rglob("*")):
        if not path.is_file():
            continue
        if _is_config_artifact(path):
            continue
        yield path


def _copy_atomic(src: Path, dest: Path, mode: int) -> None:
    dest.parent.mkdir(parents=True, exist_ok=True)
    os.chmod(dest.parent, 0o755)
    fd, tmp_name = tempfile.mkstemp(prefix=f".{dest.name}.", suffix=".tmp", dir=dest.parent)
    os.close(fd)
    tmp_path = Path(tmp_name)
    try:
        shutil.copyfile(src, tmp_path)
        os.chmod(tmp_path, mode)
        os.replace(tmp_path, dest)
        os.chmod(dest, mode)
    finally:
        if tmp_path.exists():
            with contextlib.suppress(OSError):
                tmp_path.unlink()


def copy_artifacts(
    staging: Path,
    dest: Path,
    *,
    executable: Path | None = None,
    on_output: Printer | None = None,
) -> tuple[Path, list[Path]]:
    """Copy publish artifacts into ``dest``. Returns (artifact path, copied files)."""

    artifact = executable or detect_artifact(staging)
    if artifact is None:
        raise BuildError(f"暂存目录中找不到唯一可执行文件: {staging}")

    dest.mkdir(parents=True, exist_ok=True)
    os.chmod(dest, 0o755)
    copied: list[Path] = []
    for src in _iter_publish_files(staging):
        rel = src.relative_to(staging)
        target = dest / rel
        mode = 0o755 if src == artifact else 0o644
        _copy_atomic(src, target, mode)
        copied.append(target)
        if on_output:
            on_output(f"复制 {rel.as_posix()}")

    artifact_dest = dest / artifact.name
    if not artifact_dest.exists():
        raise BuildError(f"复制后找不到二进制: {artifact_dest}")
    return artifact_dest, copied


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()
