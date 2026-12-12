"""Python 3.10+ bindings for the standalone EasyGet Agent. No desktop app required."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys


def _host() -> Path | None:
    # Only use the legacy desktop protocol when the caller explicitly selects it.
    override = os.environ.get("EASYGET_AGENT_EXE") or os.environ.get("EASYGET_EXE")
    if override:
        path = Path(override)
        return path if path.is_absolute() and path.is_file() else None

    # Resolve directory junctions so a linked Skill follows its own portable bundle.
    root = Path(__file__).resolve().parents[3]
    build = root / "src/EasyGet.Agent.Cli/bin"
    for path in (root / "runtime/easyget-agent.exe",
                 build / "Release/net8.0-windows/easyget-agent.exe",
                 build / "Debug/net8.0-windows/easyget-agent.exe",
                 root / "artifacts/EasyGet.Agent-win-x64/runtime/easyget-agent.exe"):
        if path.is_file():
            return path
    return None


def _failure(code: str, message: str) -> dict:
    return {"protocol": 1, "ok": False, "error": {"code": code, "message": message}}


def invoke(request: dict) -> dict:
    """Send one JSON request. No URLs or login material are passed as host arguments."""
    if not isinstance(request, dict):
        return _failure("invalid_request", "Expected one JSON object.")
    host = _host()
    if not host:
        return _failure("host_missing", "Build EasyGet.Agent.Cli or set EASYGET_AGENT_EXE to an absolute easyget-agent.exe path.")
    try:
        payload = json.dumps(request, ensure_ascii=False, allow_nan=False).encode("utf-8")
        seconds = request.get("timeoutSeconds", 3600)
        if type(seconds) is not int or not 1 <= seconds <= 86400 or len(payload) > 1048576:
            raise ValueError
    except (TypeError, ValueError):
        return _failure("invalid_request", "Check request size and timeoutSeconds (1-86400).")

    try:
        command = [str(host)]
        if not os.environ.get("EASYGET_AGENT_EXE") and os.environ.get("EASYGET_EXE"):
            command.append("--agent")
        process = subprocess.run(
            command, input=payload, cwd=host.parent,
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            timeout=seconds + 45, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)
        )
        reply = json.loads(process.stdout)
        if isinstance(reply, dict) and reply.get("protocol") == 1 and isinstance(reply.get("ok"), bool):
            return reply
    except subprocess.TimeoutExpired:
        return _failure("host_timeout", "EasyGet did not exit. Check existing files before retrying.")
    except (OSError, ValueError):
        pass
    return _failure("host_error", "Check the EasyGet Agent runtime directory and EASYGET_AGENT_EXE.")


def doctor() -> dict:
    """Check dependencies and supported options without opening the UI."""
    return invoke({"command": "doctor"})


def setup() -> dict:
    """Install only missing yt-dlp and ffmpeg components via EasyGet."""
    return invoke({"command": "setup"})


def _urls(urls: list[str] | str) -> list[str]:
    return [urls] if isinstance(urls, str) else list(urls)


def plan(urls: list[str] | str, *, anonymous: bool = False) -> dict:
    """Resolve engines and authentication policy locally without contacting a site."""
    return invoke({"command": "plan", "urls": _urls(urls), "anonymous": anonymous})


def inspect(urls: list[str] | str, *, anonymous: bool = False, timeout_seconds: int = 180) -> dict:
    """Preview metadata and source formats. Direct routes may return only local hints."""
    return invoke({"command": "inspect", "urls": _urls(urls), "anonymous": anonymous,
                   "timeoutSeconds": timeout_seconds})


def playlist(url: str, *, anonymous: bool = False, timeout_seconds: int = 180) -> dict:
    """List numbered entries and attachment counts without downloading files."""
    return invoke({"command": "playlist", "urls": [url], "anonymous": anonymous,
                   "timeoutSeconds": timeout_seconds})


def download(urls: list[str] | str, *, output_directory: str | None = None,
             format: str | None = None, quality: str | None = None,
             format_id: str | None = None, subtitle: str | None = None,
             anonymous: bool = False, playlist: bool = False, indices: list[int] | None = None,
             include_attachments: bool = False, timeout_seconds: int = 3600) -> dict:
    """Download a batch or selected playlist entries and return verified local file paths."""
    return invoke({"command": "download", "urls": _urls(urls), "outputDirectory": output_directory,
                   "format": format, "quality": quality, "formatId": format_id, "subtitle": subtitle,
                   "anonymous": anonymous, "playlist": playlist, "indices": indices,
                   "includeAttachments": include_attachments, "timeoutSeconds": timeout_seconds})


def _main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    for action in ("doctor", "setup", "json"):
        sub.add_parser(action)
    for action in ("plan", "inspect", "playlist", "download"):
        cmd = sub.add_parser(action)
        cmd.add_argument("urls", nargs="+")
        cmd.add_argument("--anonymous", action="store_true")
        cmd.add_argument("--timeout-seconds", type=int, dest="timeoutSeconds",
                         default=3600 if action == "download" else 180)
        if action == "download":
            cmd.add_argument("--output-directory", "-o", dest="outputDirectory")
            cmd.add_argument("--format")
            cmd.add_argument("--quality")
            cmd.add_argument("--format-id", dest="formatId")
            cmd.add_argument("--subtitle")
            cmd.add_argument("--playlist", action="store_true")
            cmd.add_argument("--indices", type=int, nargs="+")
            cmd.add_argument("--include-attachments", dest="includeAttachments", action="store_true")

    args = vars(parser.parse_args())
    if args["command"] == "json":
        try:
            result = invoke(json.loads(sys.stdin.buffer.read(1048577)))
        except ValueError:
            result = _failure("invalid_request", "Expected one JSON object on stdin.")
    else:
        result = invoke(args)
    sys.stdout.buffer.write(json.dumps(result, ensure_ascii=False).encode("utf-8") + b"\n")
    if result["ok"]:
        return 0
    return 2 if result.get("error", {}).get("code") == "invalid_request" else 1


if __name__ == "__main__":
    raise SystemExit(_main())
