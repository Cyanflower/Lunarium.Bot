"""CLI entry point for Lunarium local test deployment (`ldeploy`)."""

from __future__ import annotations

import argparse
import getpass
import sys
import time
from pathlib import Path

from lunarium_local_deploy import __version__
from lunarium_local_deploy.core import (
    ConfigError,
    DeployError,
    DeployOptions,
    LocalDeployService,
    ProcessError,
    find_repo_root,
    read_log_tail,
)
from lunarium_local_deploy.core.builder import BuildError
from lunarium_local_deploy.core.discovery import DiscoveryError
from lunarium_local_deploy.core.process import CONSOLE_LOG_RELATIVE, RUNTIME_LOG_RELATIVE
from lunarium_local_deploy.core.secrets import SecretError

EXIT_OK = 0
EXIT_USAGE = 2
EXIT_DEPLOY = 3
EXIT_RUNTIME = 4


def _add_common(parser: argparse.ArgumentParser, *, suppress: bool = False) -> None:
    default = argparse.SUPPRESS if suppress else None
    parser.add_argument(
        "--repo",
        type=Path,
        default=default,
        help="仓库根目录（默认自动发现）",
    )
    parser.add_argument(
        "--root",
        type=Path,
        default=default,
        help="测试部署根目录（默认 tests/local-deploy）",
    )
    parser.add_argument(
        "--staging-root",
        type=Path,
        default=default,
        help="构建暂存目录（默认 build-deploy-tools/local-deploy/.staging）",
    )


def _make_service(args: argparse.Namespace) -> LocalDeployService:
    repo = Path(args.repo).expanduser().resolve() if args.repo else find_repo_root()
    root = Path(args.root).expanduser().resolve() if args.root else None
    staging = (
        Path(args.staging_root).expanduser().resolve() if args.staging_root else None
    )
    return LocalDeployService(repo, root=root, staging_root=staging)


def _add_dest_option(parser: argparse.ArgumentParser) -> None:
    parser.add_argument(
        "--dest",
        type=Path,
        default=argparse.SUPPRESS,
        help="直接指定某个项目的测试目录（默认 <root>/<Project>）",
    )


def build_parser() -> argparse.ArgumentParser:
    common_parent = argparse.ArgumentParser(add_help=False)
    _add_common(common_parent, suppress=True)

    parser = argparse.ArgumentParser(
        prog="ldeploy",
        description="Lunarium 标准 Bot 本地测试部署工具（CLI + Textual TUI）",
    )
    parser.add_argument("-V", "--version", action="version", version=f"ldeploy {__version__}")
    _add_common(parser)

    sub = parser.add_subparsers(dest="command")

    sub.add_parser("tui", parents=[common_parent], help="启动交互式 TUI")
    sub.add_parser("list", parents=[common_parent], help="列出标准 Bot 与部署状态")

    p_deploy = sub.add_parser("deploy", parents=[common_parent], help="构建并部署到测试目录")
    p_deploy.add_argument("project", help="项目名（如 Ticket / Archive / Moderation）")
    p_deploy.add_argument("--no-build", action="store_true", help="复用已有暂存构建产物")
    p_deploy.add_argument("--reset-config", action="store_true", help="从模板重建 appsettings.json")
    p_deploy.add_argument("--stop-running", action="store_true", help="若正在运行则先停止")
    p_deploy.add_argument(
        "--restart-running",
        action="store_true",
        help="若正在运行则停止、部署后重新启动",
    )
    p_deploy.add_argument("--configuration", default="Release", help="dotnet 配置（默认 Release）")
    p_deploy.add_argument("--dry-run", action="store_true", help="只打印计划，不执行")
    p_deploy.add_argument("--dest", type=Path, default=None, help="直接指定测试目录")

    p_status = sub.add_parser("status", parents=[common_parent], help="查看部署/运行状态")
    p_status.add_argument("project", nargs="?", help="项目名（省略则列出全部）")
    _add_dest_option(p_status)

    for name, help_text in (
        ("start", "启动本地测试进程"),
        ("stop", "停止本地测试进程"),
        ("restart", "重启本地测试进程"),
    ):
        p = sub.add_parser(name, parents=[common_parent], help=help_text)
        p.add_argument("project", help="项目名")
        _add_dest_option(p)
        if name in {"stop", "restart"}:
            p.add_argument("--timeout", type=float, default=30.0, help="优雅停止超时秒数")

    p_logs = sub.add_parser("logs", parents=[common_parent], help="查看本地测试日志")
    p_logs.add_argument("project", help="项目名")
    p_logs.add_argument("--lines", type=int, default=200, help="显示末尾行数（默认 200）")
    p_logs.add_argument(
        "--source",
        choices=("console", "runtime"),
        default="console",
        help="日志来源：console 或 Logs/Runtime/Runtime.log",
    )
    p_logs.add_argument("-f", "--follow", action="store_true", help="持续跟踪日志")
    _add_dest_option(p_logs)

    p_secrets = sub.add_parser(
        "secrets",
        parents=[common_parent],
        help="查看密钥状态，或 `secrets set <Project> <NAME>` 写入密钥",
    )
    p_secrets.add_argument("operands", nargs="+", help="<Project> 或 set <Project> <NAME>")
    p_secrets.add_argument("--stdin", action="store_true", help="set 时从标准输入读取密钥值")
    _add_dest_option(p_secrets)

    p_config = sub.add_parser("config", parents=[common_parent], help="显示生成的配置文件路径")
    p_config.add_argument("project", help="项目名")
    _add_dest_option(p_config)

    return parser


def _print_list(service: LocalDeployService) -> int:
    projects = service.projects
    if not projects:
        print("没有发现标准 Bot 项目")
        return EXIT_OK
    print(f"{'项目':<14} {'状态':<8} {'PID':<8} {'缺失密钥':<8} 目录")
    print("-" * 72)
    for status in service.status_all():
        pid = str(status.pid) if status.pid is not None else "-"
        missing = len(status.missing_secrets)
        print(
            f"{status.project.name:<14} {status.state_label:<8} {pid:<8} "
            f"{missing:<8} {status.dest}"
        )
    return EXIT_OK


def _run_follow(service: LocalDeployService, project: str, args: argparse.Namespace) -> int:
    project_obj = service.get_project(project)
    directory = service.project_dir(
        project_obj, args.dest if getattr(args, "dest", None) else None
    )
    relative = RUNTIME_LOG_RELATIVE if args.source == "runtime" else CONSOLE_LOG_RELATIVE
    path = directory / relative

    tail = read_log_tail(directory, source=args.source, lines=args.lines)
    if tail:
        print(tail, flush=True)
    offset = path.stat().st_size if path.is_file() else 0
    try:
        while True:
            time.sleep(0.5)
            if not path.is_file():
                continue
            size = path.stat().st_size
            if size < offset:
                offset = 0
            if size == offset:
                continue
            with path.open("rb") as handle:
                handle.seek(offset)
                chunk = handle.read()
                offset = handle.tell()
            text = chunk.decode("utf-8", errors="replace")
            print(text, end="", flush=True)
    except KeyboardInterrupt:
        return EXIT_OK


def _run_tui(service: LocalDeployService) -> int:
    try:
        from lunarium_local_deploy.ui import LocalDeployApp
    except ImportError as exc:
        print(
            "未安装 Textual，无法启动 TUI。\n"
            "请安装 TUI 依赖：cd build-deploy-tools/local-deploy && uv sync --extra tui\n"
            f"原始错误: {exc}",
            file=sys.stderr,
        )
        return EXIT_USAGE
    app = LocalDeployApp(service)
    app.run()
    return EXIT_OK


def main(argv: list[str] | None = None) -> int:
    raw_argv = list(sys.argv[1:] if argv is None else argv)
    parser = build_parser()
    args = parser.parse_args(raw_argv)

    try:
        service = _make_service(args)
        command = args.command or "tui"

        if command == "tui":
            return _run_tui(service)
        if command == "list":
            return _print_list(service)
        if command == "deploy":
            opts = DeployOptions(
                no_build=args.no_build,
                reset_config=args.reset_config,
                stop_running=args.stop_running,
                restart_running=args.restart_running,
                dry_run=args.dry_run,
                configuration=args.configuration,
                dest=args.dest,
                on_output=lambda line: print(line, flush=True),
            )
            service.deploy(args.project, opts)
            return EXIT_OK
        if command == "status":
            if args.project:
                project = service.get_project(args.project)
                print(
                    _format_status(
                        service.status(
                            project, dest=getattr(args, "dest", None)
                        )
                    )
                )
            else:
                first = True
                for status in service.status_all():
                    if not first:
                        print()
                    first = False
                    print(_format_status(status))
            return EXIT_OK
        if command == "start":
            pid = service.start(args.project, dest=getattr(args, "dest", None))
            print(f"已启动 {args.project}，PID {pid}")
            return EXIT_OK
        if command == "stop":
            was_running = service.stop(
                args.project,
                dest=getattr(args, "dest", None),
                timeout=args.timeout,
            )
            print(f"{args.project} 已停止" if was_running else f"{args.project} 未在运行")
            return EXIT_OK
        if command == "restart":
            pid = service.restart(
                args.project,
                dest=getattr(args, "dest", None),
                timeout=args.timeout,
            )
            print(f"已重启 {args.project}，PID {pid}")
            return EXIT_OK
        if command == "logs":
            if args.follow:
                return _run_follow(service, args.project, args)
            content = service.logs(
                args.project,
                lines=args.lines,
                source=args.source,
                dest=getattr(args, "dest", None),
            )
            if content:
                print(content)
            else:
                print("（暂无日志）")
            return EXIT_OK
        if command == "config":
            project = service.get_project(args.project)
            directory = service.project_dir(project, getattr(args, "dest", None))
            print(directory / "appsettings.json")
            return EXIT_OK
        if command == "secrets":
            return _handle_secrets(service, args)
    except (
        DiscoveryError,
        ConfigError,
        SecretError,
        DeployError,
        ProcessError,
        BuildError,
        OSError,
    ) as exc:
        print(f"错误: {exc}", file=sys.stderr)
        return EXIT_USAGE if isinstance(exc, DiscoveryError) else EXIT_DEPLOY
    except KeyboardInterrupt:
        print("\n已中断", file=sys.stderr)
        return EXIT_OK

    parser.print_help()
    return EXIT_USAGE


def _handle_secrets(service: LocalDeployService, args: argparse.Namespace) -> int:
    operands: list[str] = args.operands
    dest = getattr(args, "dest", None)
    if operands[0] == "set":
        if len(operands) != 3:
            print("用法: ldeploy secrets set <Project> <NAME> [--stdin]", file=sys.stderr)
            return EXIT_USAGE
        project_name, secret_name = operands[1], operands[2]
        if args.stdin:
            value = sys.stdin.read()
        elif sys.stdin.isatty():
            value = getpass.getpass(f"请输入 {project_name}/{secret_name} 的值: ")
        else:
            value = sys.stdin.readline()
        path = service.set_secret(project_name, secret_name, value, dest=dest)
        print(f"已写入密钥: {path} (0600)")
        return EXIT_OK

    if len(operands) != 1:
        print("用法: ldeploy secrets <Project> 或 ldeploy secrets set <Project> <NAME>", file=sys.stderr)
        return EXIT_USAGE

    project = service.get_project(operands[0])
    specs = service.secret_statuses(project, dest=dest)
    if not specs:
        print("没有发现密钥字段")
        return EXIT_OK
    print(f"{'名称':<28} {'权限':<6} {'状态':<6} 路径")
    print("-" * 88)
    for secret in specs:
        state = "已填写" if secret.configured else "空"
        print(
            f"{secret.spec.name:<28} {secret.mode:<6} {state:<6} {secret.spec.path}"
        )
    return EXIT_OK


def _format_status(status) -> str:
    from lunarium_local_deploy.core.deployer import format_status

    return format_status(status)


if __name__ == "__main__":
    raise SystemExit(main())
