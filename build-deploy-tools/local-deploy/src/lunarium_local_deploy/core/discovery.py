"""Project discovery for standard Lunarium bots."""

from __future__ import annotations

import json
import os
from pathlib import Path

from lunarium_local_deploy.core.models import Project

_STANDARD_CONFIG_KEYS = {"DeployerConfig", "HealthConfig", "RpcConfig", "GuildConfigs"}


class DiscoveryError(ValueError):
    """Raised when a project cannot be resolved."""


def find_repo_root(start: Path | None = None) -> Path:
    """Locate the repository root from an explicit path, CWD, or this module."""

    env = os.environ.get("LUNARIUM_REPO_ROOT")
    if env:
        return Path(env).expanduser().resolve()

    candidates: list[Path] = []
    if start is not None:
        candidates.append(Path(start).expanduser().resolve())
    candidates.append(Path.cwd().resolve())
    candidates.append(Path(__file__).resolve())

    for base in candidates:
        if base.is_file():
            base = base.parent
        for parent in (base, *base.parents):
            if (parent / "src" / "Directory.Packages.props").is_file() and (
                parent / "Lunarium.Bot.slnx"
            ).is_file():
                return parent

    raise DiscoveryError("无法定位 Lunarium.Bot.Net 仓库根目录，请通过 --repo 指定")


def _is_standard_bot(project_dir: Path, csproj: Path, template: Path) -> bool:
    if project_dir.name.startswith("_"):
        return False
    try:
        csproj_text = csproj.read_text(encoding="utf-8-sig")
    except OSError:
        return False
    if "build/Bot.props" not in csproj_text:
        return False
    if not template.is_file():
        return False
    try:
        data = json.loads(template.read_text(encoding="utf-8-sig"))
    except (OSError, json.JSONDecodeError):
        return False
    return isinstance(data, dict) and _STANDARD_CONFIG_KEYS.issubset(data.keys())


def discover_projects(repo_root: Path) -> list[Project]:
    """Discover standard bots that use BotConfig<T> and a single appsettings template."""

    src = repo_root / "src"
    if not src.is_dir():
        return []

    projects: list[Project] = []
    for csproj in sorted(src.glob("*/*.csproj")):
        project_dir = csproj.parent
        template = project_dir / "appsettings.template.json"
        if not _is_standard_bot(project_dir, csproj, template):
            continue
        projects.append(
            Project(
                name=project_dir.name.removeprefix("Lunarium.Bot."),
                csproj=csproj,
                project_dir=project_dir,
                assembly=csproj.stem,
                template_path=template,
            )
        )
    return projects


def resolve_project(projects: list[Project], name: str) -> Project:
    """Resolve a project by short name, directory name, or assembly name."""

    lowered = name.casefold()
    for project in projects:
        if lowered in {
            project.name.casefold(),
            project.project_dir.name.casefold(),
            project.assembly.casefold(),
        }:
            return project
    known = ", ".join(p.name for p in projects) or "(无)"
    raise DiscoveryError(f"未知项目 {name!r}（可用: {known}）")
