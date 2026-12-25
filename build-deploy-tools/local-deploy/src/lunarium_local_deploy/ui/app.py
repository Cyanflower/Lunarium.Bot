"""Main Textual application for Lunarium local test deployment."""

from __future__ import annotations

import asyncio
import contextlib
import inspect
from pathlib import Path

from textual.app import App, ComposeResult
from textual.binding import Binding
from textual.containers import Container, Horizontal, Vertical
from textual.events import Resize
from textual.screen import Screen
from textual.widgets import ContentSwitcher, Static

from lunarium_local_deploy.core import (
    DeployOptions,
    LocalDeployService,
    ProjectStatus,
    read_log_tail,
)
from lunarium_local_deploy.core.process import CONSOLE_LOG_RELATIVE, RUNTIME_LOG_RELATIVE
from lunarium_local_deploy.ui.modals import ConfirmModal, HelpModal, SecretModal
from lunarium_local_deploy.ui.widgets import (
    ConfigPane,
    InfoPane,
    LogViewerPane,
    ProjectHeader,
    ProjectListPane,
    SecretsPane,
    ShortcutBar,
)

_STYLES_DIR = Path(__file__).parent / "styles"

_VIEW_TITLES = {
    "view-logs": "Logs",
    "view-info": "Info",
    "view-config": "Config",
    "view-secrets": "Secrets",
}


class LocalDeployApp(App[None]):
    """Responsive dual-pane TUI matching Lunarium.Servo's visual language."""

    TITLE = "Lunarium Local Deploy"
    CSS_PATH = [
        _STYLES_DIR / "layout.tcss",
        _STYLES_DIR / "theme.tcss",
    ]
    BINDINGS = [
        Binding("q", "quit", "退出"),
        Binding("j", "cursor_down", "下一项", show=False),
        Binding("k", "cursor_up", "上一项", show=False),
        Binding("1", "tab_logs", "Logs", show=False),
        Binding("2", "tab_info", "Info", show=False),
        Binding("3", "tab_config", "Config", show=False),
        Binding("4", "tab_secrets", "Secrets", show=False),
        Binding("d", "deploy_project", "部署"),
        Binding("D", "deploy_reset", "重建配置并部署", show=False),
        Binding("s", "start_project", "启动"),
        Binding("x", "stop_project", "停止"),
        Binding("r", "restart_project", "重启"),
        Binding("e", "edit_secret", "设置密钥"),
        Binding("slash", "focus_search", "搜索"),
        Binding("l", "toggle_log_source", "日志源", show=False),
        Binding("question_mark", "show_help", "帮助"),
    ]

    def __init__(self, service: LocalDeployService) -> None:
        super().__init__(ansi_color=True)
        self.service = service
        self._statuses: dict[str, ProjectStatus] = {}
        self._selected_name: str | None = None
        self._active_view = "view-logs"
        self._log_source = "console"
        self._busy: dict[str, str] = {}
        self._refresh_lock = asyncio.Lock()
        self._shutting_down = False
        self._last_config_sig: tuple[object, ...] | None = None
        self._last_log_payload: tuple[object, ...] | None = None

    @property
    def _main_screen(self) -> Screen | None:
        if not self.screen_stack:
            return None
        return self.screen_stack[0]

    @property
    def selected_status(self) -> ProjectStatus | None:
        if self._selected_name is None:
            return None
        return self._statuses.get(self._selected_name)

    @property
    def active_view(self) -> str:
        return self._active_view

    def compose(self) -> ComposeResult:
        with Horizontal(id="top-bar"):
            yield Static("▣ Lunarium Local Deploy", classes="brand")
            yield Static("", id="top-root")
            yield Static("", classes="top-spacer")
            yield Static("", id="top-summary")
        with Container(id="workspace", classes="layout-wide"):
            yield ProjectListPane()
            with Vertical(id="detail-pane"):
                yield ProjectHeader()
                with (
                    Vertical(id="content-card"),
                    ContentSwitcher(initial="view-logs", id="content-switcher"),
                ):
                    yield LogViewerPane()
                    yield InfoPane()
                    yield ConfigPane()
                    yield SecretsPane()
        yield ShortcutBar()

    async def on_mount(self) -> None:
        with contextlib.suppress(Exception):
            self.theme = "textual-dark"
        base = self._main_screen
        if base is not None:
            base.set_class(True, "transparent-bg")
            base.query_one("#content-card", Vertical).border_title = _VIEW_TITLES[self._active_view]
        self._apply_responsive_layout(self.size.width)
        await self._refresh_all(force=True)
        list_pane = self._query_main(ProjectListPane)
        if list_pane is not None:
            list_pane.focus_table()
        self.set_interval(1.0, self._periodic_refresh)

    async def on_unmount(self) -> None:
        self._shutting_down = True

    def _query_main(self, widget_type):
        base = self._main_screen
        if base is None:
            return None
        found = list(base.query(widget_type))
        return found[0] if found else None

    def on_resize(self, event: Resize) -> None:
        self._apply_responsive_layout(event.size.width)

    def _apply_responsive_layout(self, width: int) -> None:
        base = self._main_screen
        if base is None or self._shutting_down:
            return
        workspaces = list(base.query("#workspace"))
        if not workspaces:
            return
        workspace = workspaces[0]
        workspace.set_class(width >= 110, "layout-wide")
        workspace.set_class(80 <= width < 110, "layout-narrow")
        workspace.set_class(width < 80, "layout-compact")
        for pane in base.query(ProjectListPane):
            pane.set_compact_mode(width < 80)

    async def _periodic_refresh(self) -> None:
        if self._shutting_down:
            return
        await self._refresh_all(force=False)

    async def _refresh_all(self, *, force: bool = False) -> None:
        if self._shutting_down or self._refresh_lock.locked():
            return
        base = self._main_screen
        if base is None:
            return
        async with self._refresh_lock:
            try:
                statuses = await asyncio.to_thread(self.service.status_all)
            except Exception as exc:
                self.notify(f"扫描项目失败: {exc}", severity="error", timeout=5)
                return
            if self._shutting_down or base is None:
                return
            self._statuses = {status.project.name: status for status in statuses}
            if self._selected_name not in self._statuses:
                deployed = [status for status in statuses if status.deployed]
                if deployed:
                    self._selected_name = deployed[0].project.name
                else:
                    self._selected_name = statuses[0].project.name if statuses else None

            running = sum(1 for s in statuses if s.running)
            deployed = sum(1 for s in statuses if s.deployed)
            root_static = base.query_one("#top-root", Static)
            root_static.update(f"root: {self.service.root}")
            summary = base.query_one("#top-summary", Static)
            summary.update(
                f"运行中 {running} · 已部署 {deployed} · 共 {len(statuses)} 个标准 Bot"
            )

            list_pane = base.query_one(ProjectListPane)
            list_pane.set_statuses(statuses, selected=self._selected_name)
            self._sync_selected(force=force)
            self._refresh_logs(force=force)

    def _sync_selected(self, *, force: bool = False) -> None:
        status = self.selected_status
        header = self._query_main(ProjectHeader)
        if header is not None:
            busy = self._busy.get(status.project.name) if status is not None else None
            header.update_status(status, busy)
        info = self._query_main(InfoPane)
        if info is not None:
            info.update_status(status)
        config_pane = self._query_main(ConfigPane)
        secrets_pane = self._query_main(SecretsPane)

        if status is None:
            if config_pane is not None:
                config_pane.update_document(None, None)
            if secrets_pane is not None:
                secrets_pane.update_status(None, self.service.secrets_dir)
            self._last_config_sig = None
            return

        if secrets_pane is not None:
            secrets_pane.update_status(status, self.service.secrets_dir)

        config_path = status.config_path
        if config_path.is_file():
            try:
                stat = config_path.stat()
                sig = (status.project.name, str(config_path), stat.st_mtime_ns, stat.st_size)
                if force or sig != self._last_config_sig:
                    content = config_path.read_text(encoding="utf-8", errors="replace")
                    if config_pane is not None:
                        config_pane.update_document(config_path, content)
                    self._last_config_sig = sig
            except OSError:
                if config_pane is not None:
                    config_pane.update_document(config_path, "(无法读取配置)")
        else:
            self._last_config_sig = None
            if config_pane is not None:
                config_pane.update_document(None, None)

    def _refresh_logs(self, *, force: bool = False) -> None:
        status = self.selected_status
        pane = self._query_main(LogViewerPane)
        if pane is None:
            return
        if status is None:
            pane.update_log("", path_label="未选择项目")
            return
        relative = RUNTIME_LOG_RELATIVE if self._log_source == "runtime" else CONSOLE_LOG_RELATIVE
        path = status.dest / relative
        try:
            text = read_log_tail(status.dest, source=self._log_source, lines=300)
        except Exception:
            text = ""
        label = f"{path}  [{self._log_source}]"
        payload = (status.project.name, self._log_source, path, text)
        if force or payload != self._last_log_payload:
            pane.update_log(text, path_label=label)
            self._last_log_payload = payload

    def _set_active_view(self, view_id: str) -> None:
        base = self._main_screen
        if base is None or view_id not in _VIEW_TITLES:
            return
        self._active_view = view_id
        base.query_one("#content-switcher", ContentSwitcher).current = view_id
        header = self._query_main(ProjectHeader)
        if header is not None:
            header.set_active_view(view_id)
        card = base.query_one("#content-card", Vertical)
        card.border_title = _VIEW_TITLES[view_id]

    def action_tab_logs(self) -> None:
        self._set_active_view("view-logs")

    def action_tab_info(self) -> None:
        self._set_active_view("view-info")

    def action_tab_config(self) -> None:
        self._set_active_view("view-config")

    def action_tab_secrets(self) -> None:
        self._set_active_view("view-secrets")

    def action_cursor_down(self) -> None:
        pane = self._query_main(ProjectListPane)
        if pane is not None:
            pane.move_cursor(1)

    def action_cursor_up(self) -> None:
        pane = self._query_main(ProjectListPane)
        if pane is not None:
            pane.move_cursor(-1)

    def action_focus_search(self) -> None:
        pane = self._query_main(ProjectListPane)
        if pane is not None:
            pane.focus_search()

    def action_show_help(self) -> None:
        self.push_screen(HelpModal())

    def action_toggle_log_source(self) -> None:
        self._log_source = "runtime" if self._log_source == "console" else "console"
        self._last_log_payload = None
        self._refresh_logs(force=True)
        self.notify(f"日志源: {self._log_source}", timeout=2)

    def action_deploy_project(self) -> None:
        self._confirm_and_deploy(reset_config=False)

    def action_deploy_reset(self) -> None:
        self._confirm_and_deploy(reset_config=True)

    def _confirm_and_deploy(self, *, reset_config: bool) -> None:
        status = self.selected_status
        if status is None:
            self.notify("请先选择项目", severity="warning")
            return
        name = status.project.name
        if name in self._busy:
            self.notify(f"{name} 正在执行 {self._busy[name]}", severity="warning")
            return

        body_lines = [
            f"项目: {name}",
            f"测试目录: {status.dest}",
            "",
        ]
        if status.running:
            body_lines.append("当前进程正在运行：部署前将停止，部署完成后重新启动。")
        if reset_config:
            body_lines.append("将从 appsettings.template.json 重建 appsettings.json，现有测试配置会被覆盖。")
        else:
            body_lines.append("将保留现有 appsettings.json，仅校正密钥路径字段。")
        body_lines.append("共享密钥目录: " + str(self.service.secrets_dir))

        def _on_result(confirmed: bool | None) -> None:
            if confirmed:
                self._launch_deploy(name, reset_config=reset_config, restart_running=status.running)

        self.push_screen(
            ConfirmModal(
                title="重建配置并部署" if reset_config else "部署到测试目录",
                body="\n".join(body_lines),
                danger=reset_config,
            ),
            _on_result,
        )

    def _launch_deploy(self, name: str, *, reset_config: bool, restart_running: bool) -> None:
        self._busy[name] = "部署中"
        self._sync_selected()
        self.run_worker(
            self._deploy_worker(name, reset_config=reset_config, restart_running=restart_running),
            name=f"deploy:{name}",
        )

    async def _deploy_worker(
        self,
        name: str,
        *,
        reset_config: bool,
        restart_running: bool,
    ) -> None:
        try:
            result = await asyncio.to_thread(
                self.service.deploy,
                name,
                DeployOptions(
                    reset_config=reset_config,
                    restart_running=restart_running,
                ),
            )
            if not self._shutting_down:
                self.notify(
                    f"✓ {name} 部署完成: {result.dest}",
                    title="部署完成",
                    timeout=5,
                )
        except Exception as exc:
            if not self._shutting_down:
                self.notify(f"{name} 部署失败: {exc}", severity="error", timeout=10)
        finally:
            self._busy.pop(name, None)
            self._last_config_sig = None
            self._last_log_payload = None
            if not self._shutting_down:
                await self._refresh_all(force=True)

    def action_start_project(self) -> None:
        self._launch_process_action("start")

    def action_stop_project(self) -> None:
        self._launch_process_action("stop")

    def action_restart_project(self) -> None:
        self._launch_process_action("restart")

    def _launch_process_action(self, action: str) -> None:
        status = self.selected_status
        if status is None:
            self.notify("请先选择项目", severity="warning")
            return
        name = status.project.name
        if name in self._busy:
            self.notify(f"{name} 正在执行 {self._busy[name]}", severity="warning")
            return
        if action == "start" and not status.deployed:
            self.notify(f"{name} 尚未部署", severity="warning")
            return
        if action == "start" and status.running:
            self.notify(f"{name} 已在运行 (PID {status.pid})", severity="warning")
            return
        if action == "stop" and not status.running:
            self.notify(f"{name} 未在运行", timeout=2)
            return
        if action == "restart" and not status.deployed:
            self.notify(f"{name} 尚未部署", severity="warning")
            return

        labels = {"start": "启动中", "stop": "停止中", "restart": "重启中"}
        self._busy[name] = labels[action]
        self._sync_selected()
        self.run_worker(
            self._process_worker(name, action),
            name=f"process:{action}:{name}",
        )

    async def _process_worker(self, name: str, action: str) -> None:
        try:
            if action == "start":
                pid = await asyncio.to_thread(self.service.start, name)
                message = f"✓ {name} 已启动 (PID {pid})"
            elif action == "stop":
                stopped = await asyncio.to_thread(self.service.stop, name)
                message = f"■ {name} 已停止" if stopped else f"{name} 未在运行"
            else:
                pid = await asyncio.to_thread(self.service.restart, name)
                message = f"↻ {name} 已重启 (PID {pid})"
            if not self._shutting_down:
                self.notify(message, timeout=4)
        except Exception as exc:
            if not self._shutting_down:
                self.notify(f"{name} {action} 失败: {exc}", severity="error", timeout=10)
        finally:
            self._busy.pop(name, None)
            if not self._shutting_down:
                await self._refresh_all(force=True)

    def action_edit_secret(self) -> None:
        status = self.selected_status
        if status is None:
            self.notify("请先选择项目", severity="warning")
            return
        secrets = status.secrets or self.service.secret_statuses(status.project)
        if not secrets:
            self.notify("该项目没有可设置的密钥字段", timeout=3)
            return
        names = [secret.spec.name for secret in secrets]
        missing = [
            secret.spec.name
            for secret in secrets
            if not secret.configured and secret.spec.kind != "rpc"
        ]
        initial = missing[0] if missing else names[0]
        project_name = status.project.name

        def _on_result(result: tuple[str, str] | None) -> None:
            if result is None:
                return
            secret_name, value = result
            try:
                path = self.service.set_secret(project_name, secret_name, value)
            except Exception as exc:
                self.notify(f"写入密钥失败: {exc}", severity="error", timeout=8)
                return
            self.notify(f"✓ 已写入密钥 {secret_name}: {path}", timeout=4)
            self._sync_selected(force=True)

        self.push_screen(SecretModal(names, initial_name=initial), _on_result)

    async def on_project_list_pane_project_selected(
        self,
        event: ProjectListPane.ProjectSelected,
    ) -> None:
        if event.name == self._selected_name:
            return
        self._selected_name = event.name
        self._last_config_sig = None
        self._last_log_payload = None
        self._sync_selected(force=True)
        self._refresh_logs(force=True)

    async def on_project_header_view_requested(self, event: ProjectHeader.ViewRequested) -> None:
        self._set_active_view(event.view_id)

    async def on_project_header_action_requested(
        self,
        event: ProjectHeader.ActionRequested,
    ) -> None:
        await self._run_ui_action(event.action_id)

    async def on_shortcut_bar_shortcut_clicked(self, event: ShortcutBar.ShortcutClicked) -> None:
        await self._run_ui_action(event.action_name)

    async def _run_ui_action(self, action_name: str) -> None:
        if action_name == "quit":
            self.exit()
            return
        aliases = {
            "deploy": "deploy_project",
            "start": "start_project",
            "stop": "stop_project",
            "restart": "restart_project",
        }
        target = aliases.get(action_name, action_name)
        method = getattr(self, f"action_{target}", None)
        if method is None:
            return
        result = method()
        if inspect.isawaitable(result):
            await result
