"""Deployment orchestration for local test folders."""

from __future__ import annotations

import json
import os
import subprocess
import sys
from collections.abc import Callable
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path

from lunarium_local_deploy.core.builder import (
    BuildError,
    copy_artifacts,
    detect_artifact,
    prune_local_configs,
    publish_project,
    sha256_file,
)
from lunarium_local_deploy.core.config import (
    ConfigError,
    extract_secret_specs,
    load_config_json,
    prepare_config,
)
from lunarium_local_deploy.core.discovery import discover_projects, resolve_project
from lunarium_local_deploy.core.models import (
    DeploymentInfo,
    Project,
    ProjectStatus,
    SecretSpec,
    SecretStatus,
)
from lunarium_local_deploy.core.process import (
    ProcessError,
    ensure_private_state_dir,
    get_running_state,
    read_log_tail,
    restart_process,
    start_process,
    stop_process,
)
from lunarium_local_deploy.core.secrets import (
    SecretError,
    ensure_private_dir,
    ensure_secrets,
    inspect_secrets,
    set_secret_value,
)

Printer = Callable[[str], None]
DEFAULT_PROCESS_STOP_TIMEOUT = 30.0


class DeployError(RuntimeError):
    """Raised when deployment preconditions or steps fail."""


@dataclass(slots=True)
class DeployOptions:
    no_build: bool = False
    reset_config: bool = False
    stop_running: bool = False
    restart_running: bool = False
    dry_run: bool = False
    configuration: str = "Release"
    dest: Path | None = None
    on_output: Printer | None = None


@dataclass(slots=True)
class DeployResult:
    project: Project
    dest: Path
    binary_path: Path
    config_path: Path
    secrets: list[SecretSpec] = field(default_factory=list)
    secret_actions: dict[str, str] = field(default_factory=dict)
    dry_run: bool = False
    restarted: bool = False


def _format_time(dt: datetime | None) -> str:
    if dt is None:
        return "-"
    return dt.astimezone().strftime("%Y-%m-%d %H:%M:%S")


def _parse_time(value: str) -> datetime | None:
    try:
        parsed = datetime.fromisoformat(value)
    except ValueError:
        return None
    if parsed.tzinfo is None:
        parsed = parsed.replace(tzinfo=UTC)
    return parsed


class LocalDeployService:
    """Facade shared by CLI and TUI."""

    def __init__(
        self,
        repo_root: Path,
        *,
        root: Path | None = None,
        staging_root: Path | None = None,
    ) -> None:
        self.repo_root = repo_root.expanduser().resolve()
        self.root = (root or (self.repo_root / "tests" / "local-deploy")).expanduser().resolve()
        self.staging_root = (
            staging_root
            or (self.repo_root / "build-deploy-tools" / "local-deploy" / ".staging")
        ).expanduser().resolve()
        self._projects: list[Project] | None = None

    @property
    def secrets_dir(self) -> Path:
        return self.root / ".secrets"

    @property
    def projects(self) -> list[Project]:
        if self._projects is None:
            self._projects = discover_projects(self.repo_root)
        return list(self._projects)

    def refresh_projects(self) -> list[Project]:
        self._projects = discover_projects(self.repo_root)
        return list(self._projects)

    def get_project(self, name: str) -> Project:
        return resolve_project(self.projects, name)

    def project_dir(self, project: Project, dest: Path | None = None) -> Path:
        if dest is not None:
            return dest.expanduser().resolve()
        return self.root / project.name

    def status(self, project: Project, *, dest: Path | None = None) -> ProjectStatus:
        directory = self.project_dir(project, dest)
        config_path = directory / "appsettings.json"
        binary_path = directory / project.assembly
        deploy_info = self._read_deploy_info(directory)
        if deploy_info is not None and deploy_info.binary_name:
            binary_path = directory / deploy_info.binary_name

        running_state = get_running_state(directory)
        deployed = binary_path.is_file() and config_path.is_file()
        specs: list[SecretSpec] = []
        if config_path.is_file():
            try:
                specs = extract_secret_specs(load_config_json(config_path), project, self.secrets_dir)
            except ConfigError:
                specs = []
        elif project.template_path.is_file():
            try:
                specs = extract_secret_specs(
                    load_config_json(project.template_path), project, self.secrets_dir
                )
            except ConfigError:
                specs = []

        started_at = _parse_time(running_state.started_at) if running_state else None
        return ProjectStatus(
            project=project,
            dest=directory,
            deployed=deployed,
            binary_path=binary_path,
            config_path=config_path,
            running=running_state is not None,
            pid=running_state.pid if running_state else None,
            started_at=started_at,
            deploy_info=deploy_info,
            secrets=inspect_secrets(specs),
        )

    def status_all(self) -> list[ProjectStatus]:
        return [self.status(project) for project in self.projects]

    def deploy(self, project_name: str, options: DeployOptions | None = None) -> DeployResult:
        opts = options or DeployOptions()
        project = self.get_project(project_name)
        emit = opts.on_output or (lambda _line: None)
        dest = self.project_dir(project, opts.dest)
        staging = self.staging_root / project.name
        binary_path = dest / project.assembly
        config_path = dest / "appsettings.json"

        if opts.stop_running and opts.restart_running:
            raise DeployError("--stop-running 与 --restart-running 不能同时使用")

        running = get_running_state(dest)
        if running is not None and not (opts.stop_running or opts.restart_running):
            raise DeployError(
                f"项目正在运行（PID {running.pid}）；请先停止，或使用 --stop-running / --restart-running"
            )

        if opts.dry_run:
            emit(f"[dry-run] 目标目录: {dest}")
            emit(f"[dry-run] 共享密钥目录: {self.secrets_dir}")
            if running is not None:
                action = "停止并重新启动" if opts.restart_running else "停止"
                emit(f"[dry-run] 运行中进程 PID {running.pid}: 将{action}")
            if opts.no_build:
                emit(f"[dry-run] 复用暂存目录: {staging}")
            else:
                emit(
                    f"[dry-run] 构建命令: dotnet publish {project.csproj} "
                    f"-c {opts.configuration} -o {staging} --nologo"
                )
            source_config = (
                config_path
                if config_path.is_file() and not opts.reset_config
                else project.template_path
            )
            try:
                specs = extract_secret_specs(
                    load_config_json(source_config), project, self.secrets_dir
                )
            except ConfigError:
                specs = []
            emit(
                f"[dry-run] 配置: {config_path} "
                f"({'从模板重建' if opts.reset_config or not config_path.is_file() else '保留并校正路径'})"
            )
            for spec in specs:
                action = "已存在(保留并收紧权限)" if spec.path.exists() else "创建"
                emit(f"[dry-run] 密钥 {spec.name}: {spec.path} [{action}]")
            return DeployResult(
                project=project,
                dest=dest,
                binary_path=binary_path,
                config_path=config_path,
                secrets=specs,
                dry_run=True,
            )

        restart_after = False
        if running is not None:
            if opts.restart_running:
                emit(f"停止运行中的进程 PID {running.pid}...")
                stop_process(dest, timeout=DEFAULT_PROCESS_STOP_TIMEOUT)
                restart_after = True
            elif opts.stop_running:
                emit(f"停止运行中的进程 PID {running.pid}...")
                stop_process(dest, timeout=DEFAULT_PROCESS_STOP_TIMEOUT)

        emit(f"构建 {project.name}（{opts.configuration}）...")
        try:
            staging_dir = publish_project(
                project,
                self.staging_root,
                configuration=opts.configuration,
                no_build=opts.no_build,
                repo_root=self.repo_root,
                on_output=emit,
            )
            if not opts.no_build:
                prune_local_configs(staging_dir)
            artifact = detect_artifact(staging_dir)
            if artifact is None:
                raise BuildError(f"暂存目录中找不到唯一可执行文件: {staging_dir}")
            emit(f"产物: {artifact.name} ({artifact.stat().st_size / 1024 / 1024:.1f} MB)")
        except BuildError as exc:
            raise DeployError(str(exc)) from exc

        ensure_directories(dest)
        copied_artifact, _copied = copy_artifacts(
            staging_dir,
            dest,
            executable=artifact,
            on_output=emit,
        )
        binary_path = copied_artifact

        try:
            config_path, specs = prepare_config(
                project,
                dest,
                self.secrets_dir,
                reset_config=opts.reset_config,
            )
            ensure_private_dir(self.secrets_dir)
            actions = ensure_secrets(specs)
        except (ConfigError, OSError, SecretError) as exc:
            raise DeployError(str(exc)) from exc

        for spec in specs:
            emit(
                f"密钥 {spec.name}: {spec.path} [{_secret_action_label(actions.get(spec.name, 'kept'))}]"
            )

        info = DeploymentInfo(
            deployed_at=datetime.now(UTC).isoformat(),
            commit=self._git_label(project),
            binary_name=binary_path.name,
            binary_sha256=sha256_file(binary_path),
            binary_size=binary_path.stat().st_size,
            config_file=config_path.name,
            secrets=tuple(
                {
                    "name": spec.name,
                    "path": str(spec.path),
                    "field": spec.field_path,
                    "kind": spec.kind,
                }
                for spec in specs
            ),
        )
        self._write_deploy_info(dest, info)

        restarted = False
        if restart_after:
            try:
                state = start_process(dest, binary_path)
                restarted = True
                emit(f"已重新启动 PID {state.pid}")
            except ProcessError as exc:
                raise DeployError(f"部署完成但重新启动失败: {exc}") from exc

        emit(f"部署完成: {dest}")
        return DeployResult(
            project=project,
            dest=dest,
            binary_path=binary_path,
            config_path=config_path,
            secrets=specs,
            secret_actions=actions,
            restarted=restarted,
        )

    def start(self, project_name: str, *, dest: Path | None = None) -> int:
        project = self.get_project(project_name)
        directory = self.project_dir(project, dest)
        status = self.status(project, dest=dest)
        if not status.deployed:
            raise DeployError(f"{project.name} 尚未部署: {directory}")
        if status.running:
            raise DeployError(f"{project.name} 已在运行（PID {status.pid}）")
        try:
            state = start_process(directory, status.binary_path)
        except ProcessError as exc:
            raise DeployError(str(exc)) from exc
        return state.pid

    def stop(
        self,
        project_name: str,
        *,
        dest: Path | None = None,
        timeout: float = DEFAULT_PROCESS_STOP_TIMEOUT,
    ) -> bool:
        project = self.get_project(project_name)
        directory = self.project_dir(project, dest)
        result = stop_process(directory, timeout=timeout)
        return result.was_running

    def restart(
        self,
        project_name: str,
        *,
        dest: Path | None = None,
        timeout: float = DEFAULT_PROCESS_STOP_TIMEOUT,
    ) -> int:
        project = self.get_project(project_name)
        directory = self.project_dir(project, dest)
        status = self.status(project, dest=dest)
        if not status.deployed:
            raise DeployError(f"{project.name} 尚未部署: {directory}")
        try:
            state = restart_process(directory, status.binary_path, timeout=timeout)
        except ProcessError as exc:
            raise DeployError(str(exc)) from exc
        return state.pid

    def logs(
        self,
        project_name: str,
        *,
        lines: int = 200,
        source: str = "console",
        dest: Path | None = None,
    ) -> str:
        project = self.get_project(project_name)
        directory = self.project_dir(project, dest)
        return read_log_tail(directory, source=source, lines=lines)

    def secret_specs(self, project: Project, *, dest: Path | None = None) -> list[SecretSpec]:
        directory = self.project_dir(project, dest)
        config_path = directory / "appsettings.json"
        source = config_path if config_path.is_file() else project.template_path
        try:
            return extract_secret_specs(load_config_json(source), project, self.secrets_dir)
        except ConfigError:
            return []

    def secret_statuses(self, project: Project, *, dest: Path | None = None) -> list[SecretStatus]:
        return inspect_secrets(self.secret_specs(project, dest=dest))

    def set_secret(
        self,
        project_name: str,
        name: str,
        value: str,
        *,
        dest: Path | None = None,
    ) -> Path:
        project = self.get_project(project_name)
        specs = self.secret_specs(project, dest=dest)
        lowered = name.casefold()
        match = next(
            (
                spec
                for spec in specs
                if spec.name.casefold() == lowered
                or spec.field_path.casefold() == lowered
                or spec.field_path.rsplit(".", 1)[-1].casefold() == lowered
            ),
            None,
        )
        if match is None:
            known = ", ".join(spec.name for spec in specs) or "(无)"
            raise DeployError(f"未知密钥 {name!r}（可用: {known}）")
        try:
            set_secret_value(match.path, value)
        except SecretError as exc:
            raise DeployError(str(exc)) from exc
        return match.path

    def _read_deploy_info(self, directory: Path) -> DeploymentInfo | None:
        path = directory / ".ldeploy" / "deploy.json"
        if not path.is_file():
            return None
        try:
            raw = json.loads(path.read_text(encoding="utf-8"))
            return DeploymentInfo(
                deployed_at=str(raw.get("deployed_at", "")),
                commit=str(raw.get("commit", "")),
                binary_name=str(raw.get("binary_name", "")),
                binary_sha256=str(raw.get("binary_sha256", "")),
                binary_size=int(raw.get("binary_size", 0)),
                config_file=str(raw.get("config_file", "appsettings.json")),
                secrets=tuple(raw.get("secrets", []) or []),
            )
        except (OSError, ValueError, TypeError, json.JSONDecodeError):
            return None

    def _write_deploy_info(self, directory: Path, info: DeploymentInfo) -> None:
        state_dir = ensure_private_state_dir(directory)
        payload = {
            "deployed_at": info.deployed_at,
            "commit": info.commit,
            "binary_name": info.binary_name,
            "binary_sha256": info.binary_sha256,
            "binary_size": info.binary_size,
            "config_file": info.config_file,
            "secrets": list(info.secrets),
        }
        tmp = state_dir / ".deploy.json.tmp"
        tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        os.chmod(tmp, 0o600)
        target = state_dir / "deploy.json"
        os.replace(tmp, target)
        os.chmod(target, 0o600)

    def _git_label(self, project: Project) -> str:
        try:
            commit_proc = subprocess.run(
                ["git", "-C", str(self.repo_root), "rev-parse", "--short=7", "HEAD"],
                capture_output=True,
                text=True,
                check=False,
            )
            if commit_proc.returncode != 0:
                return "unknown"
            label = commit_proc.stdout.strip() or "unknown"
            status_proc = subprocess.run(
                [
                    "git",
                    "-C",
                    str(self.repo_root),
                    "status",
                    "--porcelain",
                    "--untracked-files=normal",
                    "--",
                    str(project.project_dir),
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            if status_proc.returncode == 0 and status_proc.stdout.strip():
                label += "-dirty"
            return label
        except OSError:
            return "unknown"


def ensure_directories(dest: Path) -> None:
    dest.mkdir(parents=True, exist_ok=True)
    os.chmod(dest, 0o755)
    for name, mode in (
        (".bundle", 0o700),
        ("Logs", 0o755),
        ("storage", 0o755),
    ):
        path = dest / name
        path.mkdir(parents=True, exist_ok=True)
        os.chmod(path, mode)
    ensure_private_state_dir(dest)


def _secret_action_label(action: str) -> str:
    return {
        "created": "已创建",
        "filled": "已生成 RPC token",
        "kept": "已存在，保留内容并收紧权限",
    }.get(action, action)


def format_status(status: ProjectStatus) -> str:
    lines = [
        f"项目    : {status.project.name}",
        f"目录    : {status.dest}",
        f"状态    : {status.state_label}",
        f"二进制  : {status.binary_path}",
        f"配置    : {status.config_path}",
    ]
    if status.pid is not None:
        lines.append(f"PID     : {status.pid}")
    if status.started_at is not None:
        lines.append(f"启动时间: {_format_time(status.started_at)}")
    if status.deploy_info is not None:
        lines.append(f"部署时间: {status.deploy_info.deployed_at}")
        lines.append(f"提交    : {status.deploy_info.commit}")
        lines.append(
            f"校验    : {status.deploy_info.binary_sha256[:16]}… "
            f"({status.deploy_info.binary_size / 1024 / 1024:.1f} MB)"
        )
    if status.secrets:
        lines.append("密钥:")
        for secret in status.secrets:
            state = "已填写" if secret.configured else "空"
            lines.append(
                f"  {secret.spec.name:<28} {secret.mode} {state:<4} {secret.spec.path}"
            )
    return "\n".join(lines)


def eprint(*args: object) -> None:
    print(*args, file=sys.stderr)
