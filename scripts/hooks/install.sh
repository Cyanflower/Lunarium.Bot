#!/bin/bash

# ============================================================================
# Git Hook 一键安装脚本
# ============================================================================
#
# 用途: 自动安装 pre-commit hook 以保护 Token 安全
# 使用: scripts/hooks/install.sh
# ============================================================================

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
HOOK_SRC="${SCRIPT_DIR}/pre-commit"

echo "Git Hook 安装程序"
echo "==============================================="
echo ""

# 检查是否在 Git 仓库中
if ! ROOT_DIR="$(git -C "$SCRIPT_DIR" rev-parse --show-toplevel 2>/dev/null)"; then
    echo "❌ 错误: 当前目录不在 Git 仓库中"
    exit 1
fi

# 检查 pre-commit hook 文件是否存在
if [ ! -f "$HOOK_SRC" ]; then
    echo "❌ 错误: 找不到 $HOOK_SRC"
    exit 1
fi

# 目标路径（兼容普通仓库与 worktree）
HOOK_PATH="$(git -C "$ROOT_DIR" rev-parse --git-path hooks/pre-commit)"
if [[ "$HOOK_PATH" != /* ]]; then
    HOOK_PATH="${ROOT_DIR}/${HOOK_PATH}"
fi

# 检查是否已存在 hook
if [ -f "$HOOK_PATH" ]; then
    echo "⚠️  警告: pre-commit hook 已存在"
    echo ""
    read -p "是否要覆盖现有的 hook？(y/N): " -n 1 -r
    echo
    if [[ ! $REPLY =~ ^[Yy]$ ]]; then
        echo "已取消安装"
        exit 0
    fi
    echo ""
fi

# 复制并设置权限
echo "正在安装 pre-commit hook..."
mkdir -p "$(dirname "$HOOK_PATH")"
cp "$HOOK_SRC" "$HOOK_PATH"
chmod +x "$HOOK_PATH"

echo ""
echo "✓ Git hook 安装成功！"
echo ""
echo "现在当你提交包含未注释 Token 的 start.sh 时，"
echo "Git 会自动阻止提交并提示你修正。"
echo ""
echo "如需临时跳过检查（不推荐），使用："
echo "  git commit --no-verify"
