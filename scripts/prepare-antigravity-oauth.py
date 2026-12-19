#!/usr/bin/env python3
"""Write the ignored OAuth build resource from the build environment."""

import json
import os
from pathlib import Path
import sys
import tempfile


def prepare() -> None:
    values = {
        "client_id": os.environ.get("STAR_ANTIGRAVITY_OAUTH_CLIENT_ID", "").strip(),
        "client_secret": os.environ.get("STAR_ANTIGRAVITY_OAUTH_CLIENT_SECRET", "").strip(),
    }
    if not all(values.values()):
        raise ValueError("缺少 OAuth 构建环境变量：需要 STAR_ANTIGRAVITY_OAUTH_CLIENT_ID 和 STAR_ANTIGRAVITY_OAUTH_CLIENT_SECRET。")
    if (not values["client_id"].endswith(".apps.googleusercontent.com")
            or len(values["client_id"]) > 1024 or len(values["client_secret"]) > 8192
            or any(ord(c) <= 32 or ord(c) >= 127 for v in values.values() for c in v)):
        raise ValueError("OAuth 构建配置格式不正确；配置值未输出。")

    root = Path(__file__).resolve().parent.parent
    directory = root / ".secrets"
    if directory.is_symlink():
        raise ValueError("OAuth 构建配置目录不能是符号链接。")
    directory.mkdir(mode=0o700, exist_ok=True)
    target = directory / "antigravity-oauth.json"
    if target.is_symlink():
        raise ValueError("OAuth 构建配置文件不能是符号链接。")
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n", dir=directory,
                                         prefix="oauth-", suffix=".tmp", delete=False) as stream:
            temporary = Path(stream.name)
            os.chmod(temporary, 0o600)
            json.dump(values, stream, ensure_ascii=True)
            stream.write("\n")
        os.replace(temporary, target)
        temporary = None
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    # Hosted Windows runners may default to cp1252 even when the file is UTF-8.
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    try:
        prepare()
    except (OSError, ValueError):
        # Neither exceptions nor paths should expose the build environment.
        print("无法准备 OAuth 构建配置。请检查两个构建环境变量及 .secrets 目录权限；配置值未输出。", file=sys.stderr)
        raise SystemExit(1)
    print("OAuth 构建配置已准备完成；配置值未输出。")
