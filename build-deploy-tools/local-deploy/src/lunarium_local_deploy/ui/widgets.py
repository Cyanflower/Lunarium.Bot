"""Small Textual widgets for the local deploy TUI."""

from __future__ import annotations

import contextlib
from datetime import UTC, datetime
from pathlib import Path

from rich.syntax import Syntax
from rich.text import Text
from textual.app import ComposeResult
from textual.containers import Horizontal, Vertical, VerticalScroll
from textual.message import Message
from textual.widgets import DataTable, Input, Static

from lunarium_local_deploy.core.models import ProjectStatus


class ActionChip(Static):
    """Flat clickable chip used for header actions and view switches."""

    class Pressed(Message):
        def __init__(self, chip_id: str) -> None:
            super().__init__()
            self.chip_id = chip_id

    def __init__(
        self,
        label: str | Text,
        chip_id: str,
        *,
        is_disabled: bool = False,
        classes: str = "",
        id: str | None = None,
    ) -> None:
        cls = f"chip {classes}".strip()
        if is_disabled:
            cls = f"{cls} -disabled"
        super().__init__(label, classes=cls, id=id, markup=False)
        self.chip_id = chip_id
        self._is_disabled = is_disabled

    @property
    def is_disabled(self) -> bool:
        return self._is_disabled

    def set_disabled(self, disabled: bool) -> None:
        self._is_disabled = disabled
        self.set_class(disabled, "-disabled")

    def on_click(self) -> None:
        if not self._is_disabled:
            self.post_message(self.Pressed(self.chip_id))


class ProjectListPane(Vertical):
    """Left rounded card with searchable project list."""

    class ProjectSelected(Message):
        def __init__(self, name: str) -> None:
            super().__init__()
            self.name = name

    def __init__(self) -> None:
        super().__init__(id="project-pane")
        self._all_statuses: list[ProjectStatus] = []
        self._visible_names: list[str] = []
        self._selected_name: str | None = None
        self._search_text = ""
        self._compact_mode = False

    def compose(self) -> ComposeResult:
        with Horizontal(id="project-filter-row"):
            yield Input(placeholder="/ 筛选项目…", id="project-search-input")
        yield DataTable(
            id="project-table",
            cursor_type="row",
            show_header=False,
            zebra_stripes=False,
        )

    def on_mount(self) -> None:
        self.border_title = "Projects"
        self.border_subtitle = "0 projects"
        self._configure_columns()

    def _configure_columns(self) -> None:
        table = self.query_one("#project-table", DataTable)
        with table.prevent(DataTable.RowHighlighted):
            table.clear(columns=True)
            self._visible_names = []
            table.add_column("", key="icon", width=2)
            table.add_column("", key="name")
            if not self._compact_mode:
                table.add_column("", key="state", width=12)

    def set_compact_mode(self, compact: bool) -> None:
        if compact != self._compact_mode:
            self._compact_mode = compact
            self._configure_columns()
            self._render_rows()

    def focus_search(self) -> None:
        self.query_one("#project-search-input", Input).focus()

    def focus_table(self) -> None:
        self.query_one("#project-table", DataTable).focus()

    def move_cursor(self, delta: int) -> None:
        table = self.query_one("#project-table", DataTable)
        if not self._visible_names:
            return
        row = max(0, min(len(self._visible_names) - 1, table.cursor_row + delta))
        table.move_cursor(row=row)

    def set_statuses(
        self,
        statuses: list[ProjectStatus],
        *,
        selected: str | None = None,
    ) -> None:
        self._all_statuses = statuses
        if selected is not None:
            self._selected_name = selected
        self._render_rows()
        self.border_subtitle = f"{len(statuses)} projects"

    def _filtered(self) -> list[ProjectStatus]:
        if not self._search_text:
            return self._all_statuses
        query = self._search_text
        return [
            status
            for status in self._all_statuses
            if query in status.project.name.lower()
            or query in status.state_label.lower()
            or query in status.dest.as_posix().lower()
        ]

    def _icon(self, status: ProjectStatus) -> Text:
        if status.running:
            return Text("●", style="bold #5fd7af")
        if status.deployed:
            if status.missing_secrets:
                return Text("!", style="bold #ffd787")
            return Text("○", style="#9e9e9e")
        if status.missing_secrets:
            return Text("!", style="bold #ffd787")
        return Text("·", style="#585858")

    def _render_rows(self) -> None:
        table = self.query_one("#project-table", DataTable)
        filtered = self._filtered()
        self._visible_names = [s.project.name for s in filtered]
        selected_row = 0
        if self._selected_name in self._visible_names:
            selected_row = self._visible_names.index(self._selected_name)

        with table.prevent(DataTable.RowHighlighted):
            table.clear()
            for status in filtered:
                name = Text()
                name.append(status.project.name, style="#eeeeee")
                if status.missing_secrets:
                    name.append(" ⚠", style="bold #ffd787")
                row = [self._icon(status), name]
                if not self._compact_mode:
                    state_style = (
                        "#5fd7af"
                        if status.running
                        else ("#d0d0d0" if status.deployed else "#767676")
                    )
                    row.append(Text(status.state_label, style=state_style))
                table.add_row(*row, key=status.project.name)
        if self._visible_names:
            with contextlib.suppress(Exception):
                table.move_cursor(row=selected_row)
                if self._selected_name and self._selected_name in self._visible_names:
                    for row_index, name in enumerate(self._visible_names):
                        if name == self._selected_name:
                            table.move_cursor(row=row_index)
                            break

    def on_input_changed(self, event: Input.Changed) -> None:
        if event.input.id == "project-search-input":
            self._search_text = event.value.strip().lower()
            self._render_rows()

    def on_input_submitted(self, event: Input.Submitted) -> None:
        if event.input.id == "project-search-input":
            self.focus_table()

    def on_data_table_row_highlighted(self, event: DataTable.RowHighlighted) -> None:
        row_key = event.row_key.value if event.row_key is not None else None
        if not row_key:
            return
        name = str(row_key)
        if name != self._selected_name and name in self._visible_names:
            self._selected_name = name
            self.post_message(self.ProjectSelected(name))


class ProjectHeader(Vertical):
    """Compact status card with inline actions and view tabs."""

    class ActionRequested(Message):
        def __init__(self, action_id: str) -> None:
            super().__init__()
            self.action_id = action_id

    class ViewRequested(Message):
        def __init__(self, view_id: str) -> None:
            super().__init__()
            self.view_id = view_id

    _VIEW_TABS = (
        ("view-logs", "1 Logs"),
        ("view-info", "2 Info"),
        ("view-config", "3 Config"),
        ("view-secrets", "4 Secrets"),
    )

    def __init__(self) -> None:
        super().__init__(id="project-card")
        self._active_view = "view-logs"
        self._status: ProjectStatus | None = None
        self._busy_label: str | None = None

    def compose(self) -> ComposeResult:
        yield Static("等待选择项目…", id="project-metrics-row")
        task_row = Static("", id="project-task-row")
        task_row.display = False
        yield task_row
        with Horizontal(id="project-controls-row"):
            with Horizontal(id="project-inline-actions"):
                yield ActionChip("d Deploy", "act:deploy", id="chip-deploy")
                yield ActionChip("s Start", "act:start", id="chip-start")
                yield ActionChip("x Stop", "act:stop", id="chip-stop")
                yield ActionChip("r Restart", "act:restart", id="chip-restart")
            yield Static("", classes="top-spacer")
            for view_id, label in self._VIEW_TABS:
                cls = "-active" if view_id == self._active_view else ""
                yield ActionChip(label, f"view:{view_id}", classes=cls, id=f"chip-{view_id}")

    def on_mount(self) -> None:
        self.border_title = "Project"
        self.border_subtitle = ""

    def set_active_view(self, view_id: str) -> None:
        self._active_view = view_id
        for vid, _ in self._VIEW_TABS:
            self.query_one(f"#chip-{vid}", ActionChip).set_class(vid == view_id, "-active")

    def update_status(self, status: ProjectStatus | None, busy_label: str | None = None) -> None:
        self._status = status
        self._busy_label = busy_label
        metrics = self.query_one("#project-metrics-row", Static)
        task_row = self.query_one("#project-task-row", Static)
        if status is None:
            self.border_title = "Project"
            self.border_subtitle = ""
            metrics.update("未选择项目")
            task_row.display = False
            self._set_actions(False, False, False, False)
            return

        project = status.project
        self.border_title = project.name
        self.border_subtitle = status.dest.as_posix()
        line = Text()
        if status.running:
            line.append("● 运行中", style="bold #5fd7af")
            line.append(f"   PID {status.pid}", style="#d0d0d0")
            if status.started_at is not None:
                line.append(
                    f"   启动 {_format_uptime(status.started_at)}",
                    style="#767676",
                )
        elif status.deployed:
            line.append("○ 已停止", style="#9e9e9e")
        else:
            line.append("· 未部署", style="#767676")
        line.append("   密钥 ", style="#767676")
        if status.missing_secrets:
            line.append(f"缺 {len(status.missing_secrets)} 项", style="bold #ffd787")
        else:
            line.append("就绪", style="#5fd7af")
        if status.deploy_info is not None:
            line.append(f"   提交 {status.deploy_info.commit}", style="#767676")
        metrics.update(line)

        busy = bool(busy_label)
        self.set_class(busy, "-busy")
        if busy:
            task_row.update(f"⏳ {busy_label}…")
            task_row.display = True
        else:
            task_row.update("")
            task_row.display = False

        self._set_actions(
            not busy,
            status.deployed and not status.running and not busy,
            status.running and not busy,
            status.deployed and not busy,
        )

    def _set_actions(self, deploy: bool, start: bool, stop: bool, restart: bool) -> None:
        self.query_one("#chip-deploy", ActionChip).set_disabled(not deploy)
        self.query_one("#chip-start", ActionChip).set_disabled(not start)
        self.query_one("#chip-stop", ActionChip).set_disabled(not stop)
        self.query_one("#chip-restart", ActionChip).set_disabled(not restart)

    def on_action_chip_pressed(self, event: ActionChip.Pressed) -> None:
        cid = event.chip_id
        if cid.startswith("view:"):
            self.post_message(self.ViewRequested(cid[5:]))
        elif cid.startswith("act:"):
            self.post_message(self.ActionRequested(cid[4:]))


class LogViewerPane(Vertical):
    """Tail view for console / runtime logs."""

    def __init__(self) -> None:
        super().__init__(id="view-logs")
        self._text = ""
        self._path_label = ""

    def compose(self) -> ComposeResult:
        with Horizontal(id="log-toolbar"):
            yield Static("未选择日志", id="log-path-label")
            yield Static("", classes="top-spacer")
            yield Static("l 切换 console / runtime", classes="panel-hint")
        with VerticalScroll(id="log-scroll"):
            yield Static("", id="log-content", markup=False)

    def update_log(self, text: str, *, path_label: str = "") -> None:
        self._path_label = path_label
        label = self.query_one("#log-path-label", Static)
        label.update(path_label or "未选择日志")
        if text == self._text:
            return
        self._text = text
        content = self.query_one("#log-content", Static)
        content.update(text or "（暂无日志）")
        with contextlib.suppress(Exception):
            self.query_one("#log-scroll", VerticalScroll).scroll_end(animate=False)


class InfoPane(Vertical):
    """Deployment / runtime path overview."""

    def __init__(self) -> None:
        super().__init__(id="view-info")
        self._text = ""

    def compose(self) -> ComposeResult:
        with VerticalScroll(id="info-scroll"):
            yield Static("", id="info-content", markup=False)

    def update_status(self, status: ProjectStatus | None) -> None:
        if status is None:
            self._text = "未选择项目"
            self.query_one("#info-content", Static).update(self._text)
            return
        lines = [
            f"项目        : {status.project.name}",
            f"源码项目    : {status.project.csproj}",
            f"测试目录    : {status.dest}",
            f"状态        : {status.state_label}",
            f"二进制      : {status.binary_path}",
            f"配置        : {status.config_path}",
            f"解压目录    : {status.dest / '.bundle'}",
            f"日志目录    : {status.dest / 'Logs'}",
            f"数据目录    : {status.dest / 'storage'}",
        ]
        if status.pid is not None:
            lines.append(f"PID         : {status.pid}")
        if status.started_at is not None:
            lines.append(f"启动时间    : {status.started_at.astimezone().strftime('%Y-%m-%d %H:%M:%S')}")
        if status.deploy_info is not None:
            info = status.deploy_info
            lines.extend(
                [
                    f"部署时间    : {info.deployed_at}",
                    f"提交        : {info.commit}",
                    f"二进制尺寸  : {info.binary_size / 1024 / 1024:.1f} MB",
                    f"SHA256      : {info.binary_sha256}",
                ]
            )
        lines.append("")
        lines.append("密钥文件（共享 .secrets）:")
        if not status.secrets:
            lines.append("  (无)")
        for secret in status.secrets:
            state = "已填写" if secret.configured else "空"
            lines.append(
                f"  {secret.spec.name:<28} {secret.mode} {state:<4} {secret.spec.path}"
            )
        self._text = "\n".join(lines)
        self.query_one("#info-content", Static).update(self._text)


class ConfigPane(Vertical):
    """Read-only syntax-highlighted appsettings.json view."""

    def __init__(self) -> None:
        super().__init__(id="view-config")
        self._path = ""
        self._text = ""

    def compose(self) -> ComposeResult:
        with Horizontal(id="config-toolbar"):
            yield Static("未生成配置", id="config-path-label")
        with VerticalScroll(id="config-scroll"):
            yield Static("", id="config-content")

    def update_document(self, path: Path | None, content: str | None) -> None:
        label = self.query_one("#config-path-label", Static)
        view = self.query_one("#config-content", Static)
        if path is None or content is None:
            self._path = ""
            self._text = ""
            label.update("尚未生成配置")
            view.update("")
            return
        self._path = str(path)
        self._text = content
        label.update(str(path))
        syntax = Syntax(
            content,
            "json",
            theme="ansi_dark",
            background_color="default",
            line_numbers=True,
            word_wrap=False,
        )
        view.update(syntax)


class SecretsPane(Vertical):
    """Secret file status view (never displays plaintext values)."""

    def __init__(self) -> None:
        super().__init__(id="view-secrets")
        self._text = ""

    def compose(self) -> ComposeResult:
        with Horizontal(id="secrets-toolbar"):
            yield Static("共享密钥目录", id="secrets-dir-label")
            yield Static("", classes="top-spacer")
            yield Static("e 设置密钥（输入不会回显）", classes="panel-hint")
        with VerticalScroll(id="secrets-scroll"):
            yield Static("", id="secrets-content", markup=False)

    def update_status(self, status: ProjectStatus | None, secrets_dir: Path) -> None:
        self.query_one("#secrets-dir-label", Static).update(str(secrets_dir))
        if status is None:
            self._text = "未选择项目"
            self.query_one("#secrets-content", Static).update(self._text)
            return
        lines: list[str] = []
        if status.missing_secrets:
            lines.append(
                f"⚠ 缺少 {len(status.missing_secrets)} 项 Bot Token / API Key，"
                "Bot 可能无法启动（按 e 设置）"
            )
            lines.append("")
        lines.append(f"{'名称':<28} {'权限':<6} {'状态':<6} {'字段':<38} 路径")
        lines.append("-" * 120)
        if not status.secrets:
            lines.append("(尚未发现密钥字段)")
        for secret in status.secrets:
            state = "已填写" if secret.configured else "空"
            lines.append(
                f"{secret.spec.name:<28} {secret.mode:<6} {state:<6} "
                f"{secret.spec.field_path:<38} {secret.spec.path}"
            )
        self._text = "\n".join(lines)
        self.query_one("#secrets-content", Static).update(self._text)


class ShortcutBar(Horizontal):
    """One-line bottom keybinding strip."""

    class ShortcutClicked(Message):
        def __init__(self, action_name: str) -> None:
            super().__init__()
            self.action_name = action_name

    def __init__(self) -> None:
        super().__init__(id="shortcut-bar")

    def compose(self) -> ComposeResult:
        yield _HintItem("↑↓", "切换", "")
        yield _HintItem("d", "部署", "deploy_project")
        yield _HintItem("s", "启动", "start_project")
        yield _HintItem("x", "停止", "stop_project")
        yield _HintItem("r", "重启", "restart_project")
        yield _HintItem("e", "密钥", "edit_secret")
        yield _HintItem("/", "搜索", "focus_search")
        yield _HintItem("l", "日志源", "toggle_log_source")
        yield Static("", classes="top-spacer")
        yield _HintItem("?", "帮助", "show_help")
        yield _HintItem("q", "退出", "quit")

    def on__hint_item_clicked(self, event: _HintItem.Clicked) -> None:
        self.post_message(self.ShortcutClicked(event.action_name))


class _HintItem(Static):
    class Clicked(Message):
        def __init__(self, action_name: str) -> None:
            super().__init__()
            self.action_name = action_name

    def __init__(self, key: str, label: str, action_name: str) -> None:
        text = Text()
        text.append(key, style="bold #87afff")
        text.append(f" {label}", style="#767676")
        super().__init__(text, classes="hint-item")
        self._action_name = action_name

    def on_click(self) -> None:
        if self._action_name:
            self.post_message(self.Clicked(self._action_name))


def _format_uptime(started_at: datetime | None) -> str:
    if started_at is None:
        return "-"
    now = datetime.now(UTC)
    if started_at.tzinfo is None:
        started_at = started_at.replace(tzinfo=UTC)
    delta = max(0, int((now - started_at).total_seconds()))
    days, rem = divmod(delta, 86400)
    hours, rem = divmod(rem, 3600)
    minutes, seconds = divmod(rem, 60)
    if days:
        return f"{days}d{hours}h"
    if hours:
        return f"{hours}h{minutes}m"
    if minutes:
        return f"{minutes}m{seconds}s"
    return f"{seconds}s"
