"""Core discovery, configuration rewriting, and secret file behavior."""

from __future__ import annotations

import json
import os
import stat

import pytest

from lunarium_local_deploy.core import (
    ConfigError,
    SecretError,
    discover_projects,
    ensure_secrets,
    extract_secret_specs,
    find_repo_root,
    generate_rpc_token,
    inspect_secrets,
    load_config_json,
    prepare_config,
    rewrite_config_paths,
    set_secret_value,
)
from lunarium_local_deploy.core.models import Project


def _mode(path) -> int:
    return stat.S_IMODE(path.stat().st_mode)


def test_discovery_finds_only_standard_bots() -> None:
    repo = find_repo_root()
    projects = discover_projects(repo)
    names = {p.name for p in projects}
    assert {"Ticket", "Archive", "Moderation", "Lum"}.issubset(names)
    assert "Template" not in names
    assert "DataCenter" not in names
    assert "HealthMonitor" not in names
    assert "Summary" not in names
    assert "SearchBot" not in names


def test_rewrite_ticket_paths(tmp_path) -> None:
    repo = find_repo_root()
    ticket = next(p for p in discover_projects(repo) if p.name == "Ticket")
    secrets_dir = tmp_path / ".secrets"
    data, specs = rewrite_config_paths(load_config_json(ticket.template_path), ticket, secrets_dir)

    token_path = data["DeployerConfig"]["BotTokenFile"]
    api_path = data["AiConfig"]["ApiKeyFile"]
    assert token_path == str((secrets_dir / "TICKET_BOT_TOKEN").resolve())
    assert api_path == str((secrets_dir / "DEEPSEEK_API_KEY").resolve())
    assert {spec.name for spec in specs} == {"TICKET_BOT_TOKEN", "DEEPSEEK_API_KEY"}
    assert all(os.path.isabs(spec.path) for spec in specs)


def test_rewrite_archive_and_moderation_paths(tmp_path) -> None:
    repo = find_repo_root()
    projects = {p.name: p for p in discover_projects(repo)}
    secrets_dir = tmp_path / ".secrets"

    archive_data, archive_specs = rewrite_config_paths(
        load_config_json(projects["Archive"].template_path),
        projects["Archive"],
        secrets_dir,
    )
    assert archive_data["DeployerConfig"]["BotTokenFile"].endswith("/ARCHIVE_BOT_TOKEN")
    assert archive_data["RpcConfig"]["Local"]["AuthTokenFile"].endswith("/ARCHIVE_RPC_AUTHTOKEN")
    assert {s.name for s in archive_specs} == {"ARCHIVE_BOT_TOKEN", "ARCHIVE_RPC_AUTHTOKEN"}

    moderation_data, moderation_specs = rewrite_config_paths(
        load_config_json(projects["Moderation"].template_path),
        projects["Moderation"],
        secrets_dir,
    )
    assert moderation_data["DeployerConfig"]["BotTokenFile"].endswith("/MODERATION_BOT_TOKEN")
    assert moderation_data["AiConfig"]["ApiKeyFile"].endswith("/DEEPSEEK_API_KEY")
    assert moderation_data["RpcConfig"]["Local"]["AuthTokenFile"].endswith(
        "/MODERATION_RPC_AUTHTOKEN"
    )
    assert moderation_data["RpcConfig"]["Remote"]["Archive"]["AuthTokenFile"].endswith(
        "/ARCHIVE_RPC_AUTHTOKEN"
    )
    assert {s.name for s in moderation_specs} == {
        "MODERATION_BOT_TOKEN",
        "DEEPSEEK_API_KEY",
        "MODERATION_RPC_AUTHTOKEN",
        "ARCHIVE_RPC_AUTHTOKEN",
    }


def test_rewrite_empty_paths_use_context_fallbacks(tmp_path) -> None:
    project = Project(
        name="Foo",
        csproj=tmp_path / "Lunarium.Bot.Foo.csproj",
        project_dir=tmp_path,
        assembly="Lunarium.Bot.Foo",
        template_path=tmp_path / "appsettings.template.json",
    )
    data = {
        "DeployerConfig": {"BotTokenFile": "", "BotTokenEnvVar": "FOO_BOT_TOKEN"},
        "AiConfig": {"ApiKeyFile": "", "ApiKeyEnvironmentVariable": "DEEPSEEK_API_KEY"},
        "RpcConfig": {
            "Local": {"AuthTokenFile": ""},
            "Remote": {"Archive": {"AuthTokenFile": ""}},
        },
    }
    rewritten, specs = rewrite_config_paths(data, project, tmp_path / ".secrets")
    assert rewritten["DeployerConfig"]["BotTokenFile"].endswith("/FOO_BOT_TOKEN")
    assert rewritten["AiConfig"]["ApiKeyFile"].endswith("/DEEPSEEK_API_KEY")
    assert rewritten["RpcConfig"]["Local"]["AuthTokenFile"].endswith("/FOO_RPC_AUTHTOKEN")
    assert rewritten["RpcConfig"]["Remote"]["Archive"]["AuthTokenFile"].endswith(
        "/ARCHIVE_RPC_AUTHTOKEN"
    )
    assert {s.kind for s in specs} == {"token", "api_key", "rpc"}


def test_prepare_config_preserves_existing_and_resets(tmp_path) -> None:
    repo = find_repo_root()
    ticket = next(p for p in discover_projects(repo) if p.name == "Ticket")
    dest = tmp_path / "Ticket"
    secrets_dir = tmp_path / ".secrets"

    config_path, specs = prepare_config(ticket, dest, secrets_dir)
    assert config_path == dest / "appsettings.json"
    assert _mode(config_path) == 0o600
    original = json.loads(config_path.read_text(encoding="utf-8"))
    assert original["DeployerConfig"]["BotTokenFile"] == str(
        (secrets_dir / "TICKET_BOT_TOKEN").resolve()
    )
    assert len(specs) == 2

    original["DeployerConfig"]["LogChannelId"] = 999
    original["DeployerConfig"]["BotTokenFile"] = "/old/path"
    config_path.write_text(json.dumps(original), encoding="utf-8")

    config_path, _ = prepare_config(ticket, dest, secrets_dir, reset_config=False)
    preserved = json.loads(config_path.read_text(encoding="utf-8"))
    assert preserved["DeployerConfig"]["LogChannelId"] == 999
    assert preserved["DeployerConfig"]["BotTokenFile"].endswith("/TICKET_BOT_TOKEN")

    config_path, _ = prepare_config(ticket, dest, secrets_dir, reset_config=True)
    reset = json.loads(config_path.read_text(encoding="utf-8"))
    assert reset["DeployerConfig"]["LogChannelId"] == 1375138585732452453
    assert reset["DeployerConfig"]["BotTokenFile"].endswith("/TICKET_BOT_TOKEN")


def test_invalid_existing_config_requires_reset(tmp_path) -> None:
    repo = find_repo_root()
    ticket = next(p for p in discover_projects(repo) if p.name == "Ticket")
    dest = tmp_path / "Ticket"
    dest.mkdir()
    (dest / "appsettings.json").write_text("{broken", encoding="utf-8")
    with pytest.raises(ConfigError):
        prepare_config(ticket, dest, tmp_path / ".secrets")


def test_secret_files_permissions_and_preservation(tmp_path) -> None:
    repo = find_repo_root()
    ticket = next(p for p in discover_projects(repo) if p.name == "Ticket")
    secrets_dir = tmp_path / ".secrets"
    data, specs = rewrite_config_paths(load_config_json(ticket.template_path), ticket, secrets_dir)

    actions = ensure_secrets(specs)
    assert actions == {"TICKET_BOT_TOKEN": "created", "DEEPSEEK_API_KEY": "created"}
    assert _mode(secrets_dir) == 0o700
    for spec in specs:
        assert spec.path.is_file()
        assert _mode(spec.path) == 0o600
        assert spec.path.read_text(encoding="utf-8") == ""

    # Existing contents survive and permissions are tightened again.
    token_spec = next(s for s in specs if s.kind == "token")
    token_spec.path.write_text("real-token\n", encoding="utf-8")
    os.chmod(token_spec.path, 0o644)
    ensure_secrets(specs)
    assert token_spec.path.read_text(encoding="utf-8") == "real-token\n"
    assert _mode(token_spec.path) == 0o600


def test_rpc_token_generation_and_empty_fill(tmp_path) -> None:
    repo = find_repo_root()
    archive = next(p for p in discover_projects(repo) if p.name == "Archive")
    secrets_dir = tmp_path / ".secrets"
    _, specs = rewrite_config_paths(
        load_config_json(archive.template_path), archive, secrets_dir
    )
    rpc = next(s for s in specs if s.kind == "rpc")
    rpc.path.parent.mkdir(parents=True)
    rpc.path.write_text("", encoding="utf-8")
    actions = ensure_secrets([rpc])
    assert actions[rpc.name] == "filled"
    token = rpc.path.read_text(encoding="utf-8").strip()
    assert token.startswith("Lunarium.RPC.")
    assert len(token.removeprefix("Lunarium.RPC.")) == 32
    assert _mode(rpc.path) == 0o600
    # A second run must not overwrite the generated token.
    ensure_secrets([rpc])
    assert rpc.path.read_text(encoding="utf-8").strip() == token

    sample = generate_rpc_token()
    assert sample.startswith("Lunarium.RPC.")


def test_set_secret_validation(tmp_path) -> None:
    path = tmp_path / ".secrets" / "TOKEN"
    set_secret_value(path, "  abc123 \n")
    assert path.read_text(encoding="utf-8") == "abc123"
    assert _mode(path) == 0o600
    with pytest.raises(SecretError):
        set_secret_value(path, "   ")
    with pytest.raises(SecretError):
        set_secret_value(path, "a\nb")


def test_extract_and_inspect_specs(tmp_path) -> None:
    repo = find_repo_root()
    ticket = next(p for p in discover_projects(repo) if p.name == "Ticket")
    secrets_dir = tmp_path / ".secrets"
    specs = extract_secret_specs(load_config_json(ticket.template_path), ticket, secrets_dir)
    statuses = inspect_secrets(specs)
    assert len(statuses) == 2
    assert all(not s.exists and not s.configured for s in statuses)
    ensure_secrets(specs)
    statuses = inspect_secrets(specs)
    assert all(s.exists and s.mode == "0600" and not s.configured for s in statuses)
