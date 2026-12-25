"""Modal screens for confirmations, help, and secret input."""

from __future__ import annotations

from textual.app import ComposeResult
from textual.binding import Binding
from textual.containers import Horizontal, Vertical, VerticalScroll
from textual.screen import ModalScreen
from textual.widgets import Button, Input, Static

_HELP_TEXT = """\
[b]导航[/b]
  j / k 或 ↑ / ↓    切换项目 / 滚动内容
  /                 聚焦项目筛选框
  1 / 2 / 3 / 4     切换右侧视图：Logs / Info / Config / Secrets
  Tab / Shift+Tab   切换焦点

[b]部署与进程控制[/b]
  d                 构建并部署（保留已有 appsettings.json，只校正密钥路径）
  D                 从模板重建 appsettings.json 后部署
  s                 启动本地测试进程（不使用 systemd）
  x                 停止本地测试进程（SIGTERM，超时后 SIGKILL）
  r                 重启本地测试进程

[b]日志与密钥[/b]
  l                 切换 console.log / Logs/Runtime/Runtime.log
  e                 设置密钥值（弹出输入框，写入 0600 文件，不回显明文）

[b]其他[/b]
  ?                 显示本帮助
  q / Esc           关闭弹窗 / 退出 TUI（不会停止已启动的测试进程）

说明：
- 测试目录默认 tests/local-deploy/<Project>
- 共享密钥目录 tests/local-deploy/.secrets（目录 0700，文件 0600）
- 部署产物、配置与日志都位于测试目录内，互不污染源码目录
"""


class ConfirmModal(ModalScreen[bool]):
    """Simple confirmation dialog (y / Enter to confirm, Esc / n to cancel)."""

    BINDINGS = [
        Binding("escape", "cancel", "取消", show=False),
        Binding("n", "cancel", "取消", show=False),
        Binding("y", "confirm", "确认", show=False),
    ]

    def __init__(self, *, title: str, body: str, danger: bool = False) -> None:
        super().__init__()
        self._title = title
        self._body = body
        self._danger = danger

    def compose(self) -> ComposeResult:
        with Vertical(id="confirm-dialog", classes="-danger" if self._danger else ""):
            yield Static(self._title, id="confirm-title")
            yield Static(self._body, id="confirm-body")
            with Horizontal(id="confirm-buttons"):
                yield Button("取消 (Esc)", id="btn-cancel", variant="default")
                yield Button(
                    "确认执行",
                    id="btn-confirm",
                    variant="error" if self._danger else "warning",
                )

    def on_mount(self) -> None:
        self.query_one("#btn-confirm", Button).focus()

    def action_cancel(self) -> None:
        self.dismiss(False)

    def action_confirm(self) -> None:
        self.dismiss(True)

    def on_button_pressed(self, event: Button.Pressed) -> None:
        self.dismiss(event.button.id == "btn-confirm")


class HelpModal(ModalScreen[None]):
    """Keyboard shortcut reference."""

    BINDINGS = [
        Binding("escape", "close", "关闭", show=False),
        Binding("q", "close", "关闭", show=False),
        Binding("question_mark", "close", "关闭", show=False),
    ]

    def compose(self) -> ComposeResult:
        with Vertical(id="help-dialog"):
            yield Static("Lunarium Local Deploy 快捷键与说明", id="help-title")
            with VerticalScroll(id="help-body"):
                yield Static(_HELP_TEXT, markup=True)

    def action_close(self) -> None:
        self.dismiss(None)


class SecretModal(ModalScreen[tuple[str, str] | None]):
    """Pick a secret name and enter its value (password input masked)."""

    BINDINGS = [
        Binding("escape", "cancel", "取消", show=False),
    ]

    def __init__(self, names: list[str], *, initial_name: str | None = None) -> None:
        super().__init__()
        self._names = names
        self._initial_name = initial_name or (names[0] if names else "")

    def compose(self) -> ComposeResult:
        with Vertical(id="secret-dialog"):
            yield Static("设置密钥", id="secret-title")
            yield Static(
                "可用名称: " + ", ".join(self._names) + "\n"
                "密钥值仅写入 0600 文件，TUI 不显示明文。",
                id="secret-help",
            )
            yield Input(
                value=self._initial_name,
                placeholder="密钥名称（如 TICKET_BOT_TOKEN）",
                id="secret-name-input",
            )
            yield Input(
                placeholder="密钥值…",
                password=True,
                id="secret-value-input",
            )
            with Horizontal(id="secret-buttons"):
                yield Button("取消 (Esc)", id="btn-cancel", variant="default")
                yield Button("保存", id="btn-save", variant="primary")

    def on_mount(self) -> None:
        self.query_one("#secret-value-input", Input).focus()

    def on_input_submitted(self, event: Input.Submitted) -> None:
        if event.input.id == "secret-name-input":
            self.query_one("#secret-value-input", Input).focus()
        elif event.input.id == "secret-value-input":
            self._save()

    def on_button_pressed(self, event: Button.Pressed) -> None:
        if event.button.id == "btn-save":
            self._save()
        else:
            self.dismiss(None)

    def _save(self) -> None:
        name = self.query_one("#secret-name-input", Input).value.strip()
        value = self.query_one("#secret-value-input", Input).value
        if not name or not value.strip():
            return
        self.dismiss((name, value))

    def action_cancel(self) -> None:
        self.dismiss(None)
