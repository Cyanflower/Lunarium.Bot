"""Textual Pilot smoke tests for the local deploy TUI."""

from __future__ import annotations

import os
from pathlib import Path

from textual.containers import Container
from textual.widgets import Button, ContentSwitcher, Input

from lunarium_local_deploy.core import DeployOptions, LocalDeployService, find_repo_root
from lunarium_local_deploy.ui import LocalDeployApp
from lunarium_local_deploy.ui.modals import ConfirmModal, HelpModal, SecretModal
from lunarium_local_deploy.ui.widgets import ConfigPane, InfoPane, SecretsPane

SLEEPER_SCRIPT = """#!/usr/bin/env python3
import signal, sys, time
signal.signal(signal.SIGTERM, lambda *_: sys.exit(0))
print("fake bot started", flush=True)
while True:
    time.sleep(0.1)
"""


def _deployed_app(tmp_path: Path) -> LocalDeployApp:
    service = LocalDeployService(
        find_repo_root(),
        root=tmp_path / "local-deploy",
        staging_root=tmp_path / "staging",
    )
    staging = service.staging_root / "Ticket"
    staging.mkdir(parents=True)
    artifact = staging / "Lunarium.Bot.Ticket"
    artifact.write_text(SLEEPER_SCRIPT, encoding="utf-8")
    os.chmod(artifact, 0o755)
    service.deploy("Ticket", DeployOptions(no_build=True))
    (service.secrets_dir / "TICKET_BOT_TOKEN").write_text("token123", encoding="utf-8")
    return LocalDeployApp(service)


async def test_ui_layout_views_and_help(tmp_path) -> None:
    app = _deployed_app(tmp_path)
    async with app.run_test(size=(130, 38)) as pilot:
        await pilot.pause(0.3)
        assert app.screen.has_class("transparent-bg")
        workspace = app.screen.query_one("#workspace", Container)
        assert workspace.has_class("layout-wide")
        assert app.selected_status is not None
        assert app.selected_status.project.name == "Ticket"
        assert app.selected_status.deployed

        switcher = app.screen.query_one("#content-switcher", ContentSwitcher)
        assert switcher.current == "view-logs"
        await pilot.press("2")
        assert switcher.current == "view-info"
        await pilot.press("3")
        assert switcher.current == "view-config"
        await pilot.press("4")
        assert switcher.current == "view-secrets"
        await pilot.press("1")
        assert switcher.current == "view-logs"

        assert "Ticket" in app.screen.query_one(InfoPane)._text
        assert "TICKET_BOT_TOKEN" in app.screen.query_one(SecretsPane)._text
        assert "DeployerConfig" in app.screen.query_one(ConfigPane)._text

        await pilot.press("question_mark")
        await pilot.pause(0.05)
        assert isinstance(app.screen, HelpModal)
        await pilot.press("escape")
        await pilot.pause(0.05)
        assert not isinstance(app.screen, HelpModal)

        await pilot.press("l")
        await pilot.pause(0.05)
        assert app._log_source == "runtime"


async def test_ui_responsive_sizes(tmp_path) -> None:
    app = _deployed_app(tmp_path)
    async with app.run_test(size=(95, 35)) as pilot:
        await pilot.pause(0.2)
        assert app.screen.query_one("#workspace", Container).has_class("layout-narrow")

    app2 = _deployed_app(tmp_path / "second")
    async with app2.run_test(size=(70, 30)) as pilot:
        await pilot.pause(0.2)
        assert app2.screen.query_one("#workspace", Container).has_class("layout-compact")


async def test_ui_deploy_confirmation_and_secret_modal(tmp_path) -> None:
    app = _deployed_app(tmp_path)
    async with app.run_test(size=(130, 38)) as pilot:
        await pilot.pause(0.3)
        await pilot.press("d")
        await pilot.pause(0.05)
        assert isinstance(app.screen, ConfirmModal)
        await pilot.press("escape")
        await pilot.pause(0.05)
        assert not isinstance(app.screen, ConfirmModal)

        # Clicking the inline header chip must open the same confirmation modal.
        await pilot.click("#chip-deploy")
        await pilot.pause(0.05)
        assert isinstance(app.screen, ConfirmModal)
        await pilot.press("escape")
        await pilot.pause(0.05)
        assert not isinstance(app.screen, ConfirmModal)

        await pilot.press("e")
        await pilot.pause(0.05)
        assert isinstance(app.screen, SecretModal)
        name_input = app.screen.query_one("#secret-name-input", Input)
        value_input = app.screen.query_one("#secret-value-input", Input)
        name_input.value = "TICKET_BOT_TOKEN"
        value_input.value = "new-secret"
        app.screen.query_one("#btn-save", Button).press()
        await pilot.pause(0.2)
        assert not isinstance(app.screen, SecretModal)
        secret_path = app.service.secrets_dir / "TICKET_BOT_TOKEN"
        assert secret_path.read_text(encoding="utf-8") == "new-secret"
        assert app.selected_status is not None
        token_status = next(
            s for s in app.selected_status.secrets if s.spec.name == "TICKET_BOT_TOKEN"
        )
        assert token_status.configured
