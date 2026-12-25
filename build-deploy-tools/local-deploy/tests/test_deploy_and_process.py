"""Deployment orchestration and direct process management tests."""

from __future__ import annotations

import json
import os
import stat

import pytest

from lunarium_local_deploy.core import (
    DeployError,
    DeployOptions,
    LocalDeployService,
    ProcessError,
    find_repo_root,
    get_running_state,
    start_process,
    stop_process,
)

SLEEPER_SCRIPT = """#!/usr/bin/env python3
import signal, sys, time
signal.signal(signal.SIGTERM, lambda *_: sys.exit(0))
print("fake bot started", flush=True)
while True:
    time.sleep(0.05)
"""

FAIL_SCRIPT = """#!/usr/bin/env python3
import sys
print("boom failure", flush=True)
sys.exit(3)
"""


def _mode(path) -> int:
    return stat.S_IMODE(path.stat().st_mode)


def _fake_service(tmp_path) -> LocalDeployService:
    repo = find_repo_root()
    return LocalDeployService(
        repo,
        root=tmp_path / "local-deploy",
        staging_root=tmp_path / "staging",
    )


def _write_staging_artifact(service: LocalDeployService, name: str, content: str) -> None:
    folder = service.staging_root / name
    folder.mkdir(parents=True, exist_ok=True)
    artifact = folder / f"Lunarium.Bot.{name}"
    artifact.write_text(content, encoding="utf-8")
    os.chmod(artifact, 0o755)


def test_deploy_no_build_creates_folder_config_secrets_and_permissions(tmp_path) -> None:
    service = _fake_service(tmp_path)
    _write_staging_artifact(service, "Ticket", SLEEPER_SCRIPT)
    result = service.deploy("Ticket", DeployOptions(no_build=True))

    assert result.binary_path == result.dest / "Lunarium.Bot.Ticket"
    assert result.binary_path.is_file()
    assert _mode(result.binary_path) == 0o755
    assert result.config_path.is_file()
    assert _mode(result.config_path) == 0o600
    assert _mode(result.dest) == 0o755
    assert _mode(result.dest / ".bundle") == 0o700
    assert _mode(result.dest / ".ldeploy") == 0o700
    assert _mode(service.secrets_dir) == 0o700
    assert (service.secrets_dir / "TICKET_BOT_TOKEN").is_file()
    assert _mode(service.secrets_dir / "TICKET_BOT_TOKEN") == 0o600
    assert (service.secrets_dir / "DEEPSEEK_API_KEY").is_file()
    assert not (result.dest / "appsettings.template.json").exists()

    config = json.loads(result.config_path.read_text(encoding="utf-8"))
    assert config["DeployerConfig"]["BotTokenFile"] == str(
        (service.secrets_dir / "TICKET_BOT_TOKEN").resolve()
    )
    assert config["AiConfig"]["ApiKeyFile"] == str(
        (service.secrets_dir / "DEEPSEEK_API_KEY").resolve()
    )

    deploy_info = json.loads((result.dest / ".ldeploy" / "deploy.json").read_text())
    assert deploy_info["binary_name"] == "Lunarium.Bot.Ticket"
    assert len(deploy_info["binary_sha256"]) == 64


def test_redeploy_preserves_config_and_runtime_data(tmp_path) -> None:
    service = _fake_service(tmp_path)
    _write_staging_artifact(service, "Ticket", SLEEPER_SCRIPT)
    result = service.deploy("Ticket", DeployOptions(no_build=True))

    config = json.loads(result.config_path.read_text(encoding="utf-8"))
    config["DeployerConfig"]["LogChannelId"] = 123456
    result.config_path.write_text(json.dumps(config), encoding="utf-8")
    data_file = result.dest / "storage" / "keep.txt"
    data_file.write_text("keep", encoding="utf-8")
    (service.secrets_dir / "TICKET_BOT_TOKEN").write_text("my-token", encoding="utf-8")

    _write_staging_artifact(service, "Ticket", SLEEPER_SCRIPT + "\n# v2\n")
    service.deploy("Ticket", DeployOptions(no_build=True))
    preserved = json.loads(result.config_path.read_text(encoding="utf-8"))
    assert preserved["DeployerConfig"]["LogChannelId"] == 123456
    assert data_file.read_text(encoding="utf-8") == "keep"
    assert (service.secrets_dir / "TICKET_BOT_TOKEN").read_text(encoding="utf-8") == "my-token"

    service.deploy("Ticket", DeployOptions(no_build=True, reset_config=True))
    reset = json.loads(result.config_path.read_text(encoding="utf-8"))
    assert reset["DeployerConfig"]["LogChannelId"] == 1375138585732452453


def test_deploy_running_guard_and_restart_running(tmp_path) -> None:
    service = _fake_service(tmp_path)
    _write_staging_artifact(service, "Ticket", SLEEPER_SCRIPT)
    result = service.deploy("Ticket", DeployOptions(no_build=True))

    pid = service.start("Ticket")
    try:
        assert service.status(service.get_project("Ticket")).running
        with pytest.raises(DeployError, match="正在运行"):
            service.deploy("Ticket", DeployOptions(no_build=True))

        _write_staging_artifact(service, "Ticket", SLEEPER_SCRIPT + "\n# new build\n")
        service.deploy("Ticket", DeployOptions(no_build=True, restart_running=True))
        status = service.status(service.get_project("Ticket"))
        assert status.running
        assert status.pid is not None and status.pid != pid
    finally:
        service.stop("Ticket")

    assert get_running_state(result.dest) is None


def test_process_start_status_logs_stop(tmp_path) -> None:
    project_dir = tmp_path / "instance"
    project_dir.mkdir()
    binary = project_dir / "fake-bot"
    binary.write_text(SLEEPER_SCRIPT, encoding="utf-8")
    os.chmod(binary, 0o755)

    state = start_process(project_dir, binary, wait_seconds=0.6)
    try:
        assert state.pid > 0
        running = get_running_state(project_dir)
        assert running is not None and running.pid == state.pid
        log = (project_dir / "Logs" / "console.log").read_text(encoding="utf-8")
        assert "fake bot started" in log
        assert (project_dir / ".bundle").is_dir()
        env_data = (project_dir / ".ldeploy" / "state.json").read_text(encoding="utf-8")
        assert str(state.pid) in env_data
    finally:
        result = stop_process(project_dir, timeout=5)
    assert result.was_running
    assert get_running_state(project_dir) is None


def test_process_immediate_failure_reports_log_tail(tmp_path) -> None:
    project_dir = tmp_path / "broken"
    project_dir.mkdir()
    binary = project_dir / "broken-bot"
    binary.write_text(FAIL_SCRIPT, encoding="utf-8")
    os.chmod(binary, 0o755)

    with pytest.raises(ProcessError) as excinfo:
        start_process(project_dir, binary, wait_seconds=0.3)
    assert "boom failure" in str(excinfo.value)
    assert get_running_state(project_dir) is None
    assert not (project_dir / ".ldeploy" / "state.json").exists()


def test_set_secret_cli_core(tmp_path) -> None:
    service = _fake_service(tmp_path)
    path = service.set_secret("Ticket", "TICKET_BOT_TOKEN", "abc123")
    assert path == service.secrets_dir / "TICKET_BOT_TOKEN"
    assert path.read_text(encoding="utf-8") == "abc123"
    assert _mode(path) == 0o600
    with pytest.raises(DeployError):
        service.set_secret("Ticket", "NO_SUCH_SECRET", "x")
