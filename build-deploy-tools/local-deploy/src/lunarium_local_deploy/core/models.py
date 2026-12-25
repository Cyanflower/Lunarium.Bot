"""Shared data models for local test deployments."""

from __future__ import annotations

from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path


@dataclass(frozen=True, slots=True)
class Project:
    """A standard bot project discoverable in ``src/``."""

    name: str
    csproj: Path
    project_dir: Path
    assembly: str
    template_path: Path


@dataclass(frozen=True, slots=True)
class SecretSpec:
    """A secret file referenced by a path field in appsettings.json."""

    name: str
    path: Path
    field_path: str
    kind: str  # "rpc" | "token" | "api_key"

    @property
    def is_rpc(self) -> bool:
        return self.kind == "rpc"


@dataclass(frozen=True, slots=True)
class SecretStatus:
    """Rendered status of a single secret file."""

    spec: SecretSpec
    exists: bool
    configured: bool
    mode: str = "-"

    @property
    def display_name(self) -> str:
        return self.spec.name


@dataclass(frozen=True, slots=True)
class DeploymentInfo:
    """Metadata recorded by the last successful deployment."""

    deployed_at: str
    commit: str
    binary_name: str
    binary_sha256: str
    binary_size: int
    config_file: str
    secrets: tuple[dict[str, str], ...] = ()


@dataclass(frozen=True, slots=True)
class ProcessState:
    """Persisted state of a directly managed local process."""

    pid: int
    proc_start_ticks: str
    started_at: str
    binary: str
    console_log: str


@dataclass(frozen=True, slots=True)
class ProjectStatus:
    """Combined deployment and process status for one project."""

    project: Project
    dest: Path
    deployed: bool
    binary_path: Path
    config_path: Path
    running: bool = False
    pid: int | None = None
    started_at: datetime | None = None
    deploy_info: DeploymentInfo | None = None
    secrets: list[SecretStatus] = field(default_factory=list)

    @property
    def missing_secrets(self) -> list[SecretStatus]:
        return [s for s in self.secrets if s.spec.kind != "rpc" and not s.configured]

    @property
    def state_label(self) -> str:
        if not self.deployed:
            return "未部署"
        if self.running:
            return "运行中"
        return "已停止"
