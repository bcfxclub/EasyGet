#!/usr/bin/env python3
"""EasyGet Douyin sidecar prototype.

This wrapper keeps EasyGet isolated from the third-party downloader. It builds
a temporary config, invokes douyin-downloader-promax as a subprocess, and emits
machine-readable JSON events on stdout.
"""

from __future__ import annotations

import argparse
import contextlib
import io
import json
import os
import re
import runpy
import stat
import subprocess
import sys
import tempfile
import time
import traceback
import unicodedata
import uuid
from datetime import date
from pathlib import Path
from typing import Any, Dict, Iterable, List, Optional, Sequence, Tuple


DOWNLOADER_MISSING = (
    "douyin-downloader-promax root not found. Pass --downloader-root "
    "or set DOUYIN_DOWNLOADER_PROMAX_ROOT."
)
KNOWN_NUMBER_MODES = ("post", "like", "mix", "music", "collect", "collectmix", "allmix")
KNOWN_AUTHOR_DIRECTORY_MODES = ("nickname", "sec_uid", "nickname_uid", "user_sec_uid")
MANIFEST_FILE_NAME = "download_manifest.jsonl"
MANIFEST_SNAPSHOT_PREFIX = "download_manifest.easyget-"
MAX_MANIFEST_SUMMARY_ITEMS = 5
MAX_AUTHOR_SUMMARY_ITEMS = 5
MAX_MANIFEST_TEXT_LENGTH = 300
PRIMARY_MEDIA_SUFFIXES = (".mp4", ".mov", ".m4v", ".flv", ".jpg", ".jpeg", ".png", ".webp", ".gif", ".mp3", ".m4a")
SECONDARY_NAME_MARKERS = ("_cover", "_avatar", "_music", "_data", "_comments", "_room", ".transcript")
SECONDARY_OUTPUT_SUFFIXES = {".json", ".txt", ".srt"}
COUNT_RE = re.compile(
    r"Total:\s*(?P<total>\d+),\s*Success:\s*(?P<success>\d+),\s*"
    r"Failed:\s*(?P<failed>\d+),\s*Skipped:\s*(?P<skipped>\d+)",
    re.IGNORECASE,
)
COOKIE_NAME_RE = re.compile(r"^[A-Za-z0-9!#$%&'*+\-.^_`|~]+$")
DATE_FILTER_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
RAW_COOKIE_CLI_ERROR = "Raw Cookie command-line input is not supported; use --cookie-env or --cookie-file."
DEFAULT_DOUYIN_TEMPLATE = "{date}_{title}_{id}"
ALLOWED_TEMPLATE_VARIABLES = {
    "id",
    "title",
    "author",
    "author_id",
    "date",
    "year",
    "month",
    "day",
    "time",
    "hour",
    "minute",
    "second",
    "timestamp",
    "type",
    "mode",
}
UNSAFE_TEMPLATE_CHARACTERS = set('/\\:*?"<>|#')
PHASE_ONE_IMPORT_MODULES = (
    "config",
    "auth.cookie_manager",
    "core.api_client",
    "core.url_parser",
    "storage.file_manager",
    "storage.database",
)
SIDECAR_STATE_DIR_NAME = ".easyget-douyin-sidecar"
DISCOVERY_PLACEHOLDER_URL = "https://www.douyin.com"
MAX_DISCOVERY_EVENT_ITEMS = 20


class CookieSourceError(ValueError):
    """Raised for CLI cookie source errors that should be returned as JSONL."""


class TemplateValidationError(ValueError):
    """Raised for unsafe CLI naming templates that should be returned as JSONL."""


def parse_cookie(cookie: str) -> Dict[str, str]:
    """Parse either a JSON cookie object or a Cookie header string."""
    if not cookie:
        return {}

    raw = cookie.strip()
    if not raw:
        return {}

    if raw.startswith("{"):
        try:
            loaded = json.loads(raw)
        except json.JSONDecodeError as exc:
            raise ValueError(f"cookie JSON is invalid: {exc}") from exc
        if not isinstance(loaded, dict):
            raise ValueError("cookie JSON must be an object")
        return _sanitize_cookie_map(loaded)

    parsed: Dict[str, str] = {}
    for chunk in raw.split(";"):
        item = chunk.strip()
        if not item or "=" not in item:
            continue
        key, value = item.split("=", 1)
        key = key.strip()
        if not COOKIE_NAME_RE.match(key):
            continue
        parsed[key] = value.strip()
    return parsed


def _sanitize_cookie_map(cookies: Dict[Any, Any]) -> Dict[str, str]:
    sanitized: Dict[str, str] = {}
    for raw_key, raw_value in cookies.items():
        if not isinstance(raw_key, str):
            continue
        key = raw_key.strip()
        if not COOKIE_NAME_RE.match(key):
            continue
        sanitized[key] = "" if raw_value is None else str(raw_value).strip()
    return sanitized


def normalize_modes(mode: str) -> List[str]:
    modes = [part.strip().lower() for part in (mode or "post").split(",") if part.strip()]
    if not modes or modes == ["auto"]:
        return ["post"]
    return modes


def normalize_author_dir(value: str) -> str:
    candidate = (value or "").strip().lower()
    if candidate in KNOWN_AUTHOR_DIRECTORY_MODES:
        return candidate
    return "nickname"


def normalize_video_quality(quality: str) -> str:
    normalized = (quality or "").strip().lower()
    if normalized in ("", "best", "highest"):
        return "highest"
    if normalized == "lowest":
        return "lowest"
    if normalized in ("1080", "1080p"):
        return "1080p"
    if normalized in ("720", "720p"):
        return "720p"
    if normalized in ("480", "480p"):
        return "480p"
    if normalized in ("1440", "1440p"):
        return "1440p"
    if normalized in ("540", "540p"):
        return "540p"
    if normalized in ("360", "360p"):
        return "360p"
    return "highest"


def normalize_date_filter(value: str, option_name: str) -> str:
    normalized = (value or "").strip()
    if not normalized:
        return ""
    if not DATE_FILTER_RE.match(normalized):
        raise ValueError(f"{option_name} must use YYYY-MM-DD format.")
    try:
        date.fromisoformat(normalized)
    except ValueError as exc:
        raise ValueError(f"{option_name} must be a real date in YYYY-MM-DD format.") from exc
    return normalized


def normalize_template(value: str, field_name: str, strict: bool = True) -> str:
    normalized = (value or "").strip()
    if not normalized:
        return DEFAULT_DOUYIN_TEMPLATE

    error = validate_template(normalized)
    if error:
        if strict:
            raise TemplateValidationError(f"{field_name} {error}")
        return DEFAULT_DOUYIN_TEMPLATE

    return normalized


def validate_template(template: str) -> str:
    if len(template) > 200:
        return "must be 200 characters or fewer."

    if any(character in UNSAFE_TEMPLATE_CHARACTERS for character in template):
        return "contains an unsafe character."

    if any(unicodedata.category(character) == "Cc" for character in template):
        return "contains a control character."

    if ".." in template:
        return "contains path traversal syntax."

    has_id = False
    index = 0
    while index < len(template):
        character = template[index]
        if character == "}":
            return "contains a malformed placeholder."

        if character != "{":
            index += 1
            continue

        close_index = template.find("}", index + 1)
        if close_index < 0:
            return "contains a malformed placeholder."

        variable = template[index + 1:close_index]
        if not variable or "{" in variable or "}" in variable:
            return "contains a malformed placeholder."

        if variable not in ALLOWED_TEMPLATE_VARIABLES:
            return "contains an unknown variable."

        has_id = has_id or variable == "id"
        index = close_index + 1

    if not has_id:
        return "must contain {id}."

    return ""


def build_config(
    *,
    url: str,
    output_dir: Path,
    cookie: str = "",
    proxy: str = "",
    mode: str = "post",
    limit: int = 1,
    quality: str = "best",
    include_cover: bool = False,
    include_avatar: bool = False,
    include_music: bool = False,
    include_json: bool = False,
    include_comments: bool = False,
    comment_include_replies: bool = False,
    max_comments: int = 0,
    comment_page_size: int = 20,
    enable_database: bool = False,
    incremental: bool = False,
    browser_fallback: bool = False,
    start_time: str = "",
    end_time: str = "",
    download_pinned: bool = False,
    filename_template: str = "",
    folder_template: str = "",
    author_dir: str = "nickname",
    group_by_mode: bool = True,
    thread: int = 3,
    live_max_duration_seconds: int = 0,
    live_chunk_size: int = 65536,
    live_idle_timeout_seconds: int = 30,
) -> Dict[str, Any]:
    modes = normalize_modes(mode)
    count = max(0, int(limit))
    numbers = {name: count if name in modes else 0 for name in KNOWN_NUMBER_MODES}
    increase = {name: bool(incremental and name in modes) for name in ("post", "like", "mix", "music")}
    for options in (numbers, increase):
        options["allmix"] = options["mix"]

    database_path = output_dir.expanduser().resolve() / SIDECAR_STATE_DIR_NAME / "dy_downloader.db"
    filters = {
        "start_time": normalize_date_filter(start_time, "--start-time"),
        "end_time": normalize_date_filter(end_time, "--end-time"),
    }
    normalized_filename_template = normalize_template(filename_template, "--filename-template")
    normalized_folder_template = normalize_template(folder_template, "--folder-template")

    enable_browser_fallback = bool(browser_fallback)

    def positive(value: int, default: int) -> int:
        number = int(value or default)
        return number if number > 0 else default

    config = {
        "link": [url],
        "path": str(output_dir),
        "music": bool(include_music),
        "cover": bool(include_cover),
        "avatar": bool(include_avatar),
        "json": bool(include_json),
        "video_quality": normalize_video_quality(quality),
        "folderstyle": True,
        "filename_template": normalized_filename_template,
        "folder_template": normalized_folder_template,
        "author_dir": normalize_author_dir(author_dir),
        "group_by_mode": bool(group_by_mode),
        "mode": modes,
        "number": numbers,
        "increase": increase,
        "thread": max(1, int(thread or 3)),
        "retry_times": 3,
        "rate_limit": 2,
        "proxy": proxy or "",
        "database": bool(enable_database or incremental),
        "database_path": str(database_path),
        "progress": {"quiet_logs": True},
        "transcript": {
            "enabled": False,
            "model": "gpt-4o-mini-transcribe",
            "output_dir": "",
            "response_formats": ["txt", "json"],
            "api_url": "https://api.openai.com/v1/audio/transcriptions",
            "api_key_env": "OPENAI_API_KEY",
            "api_key": "",
            "upload_audio_only": True,
        },
        "browser_fallback": {
            "enabled": enable_browser_fallback,
            "headless": not enable_browser_fallback,
            "max_scrolls": 240 if enable_browser_fallback else 60,
            "idle_rounds": 8 if enable_browser_fallback else 6,
            "wait_timeout_seconds": 600 if enable_browser_fallback else 300,
        },
        "live": {
            "max_duration_seconds": max(0, int(live_max_duration_seconds or 0)),
            "chunk_size": positive(live_chunk_size, 65536),
            "idle_timeout_seconds": positive(live_idle_timeout_seconds, 30),
        },
        "comments": {
            "enabled": bool(include_comments),
            "include_replies": bool(comment_include_replies),
            "max_comments": max(0, int(max_comments or 0)),
            "page_size": min(20, max(1, int(comment_page_size or 20))),
        },
        "notifications": {
            "enabled": False,
            "on_success": False,
            "on_failure": False,
            "providers": [],
        },
        "cookies": parse_cookie(cookie),
    }
    config.update({key: value for key, value in filters.items() if value})
    if download_pinned:
        config["download_pinned"] = True
    return config


def build_config_from_args(args: argparse.Namespace, output_dir: Path) -> Tuple[Dict[str, Any], Dict[str, Any], List[str]]:
    cookie_text, cookie_source = resolve_cookie_source(args)
    # Only forward downloader options. Runner settings and credential sources stay local.
    options = (
        "proxy", "mode", "limit", "quality", "include_cover", "include_avatar", "include_music",
        "include_json", "include_comments", "comment_include_replies", "max_comments", "comment_page_size",
        "enable_database", "incremental", "browser_fallback", "start_time", "end_time", "download_pinned",
        "filename_template", "folder_template", "author_dir", "group_by_mode", "thread",
        "live_max_duration_seconds", "live_chunk_size", "live_idle_timeout_seconds",
    )
    config = build_config(
        url=args.url or DISCOVERY_PLACEHOLDER_URL, output_dir=output_dir, cookie=cookie_text,
        **{name: getattr(args, name) for name in options},
    )
    return config, cookie_source, cookie_redaction_secrets(cookie_text, config)


def resolve_cookie_source(args: argparse.Namespace) -> Tuple[str, Dict[str, Any]]:
    legacy_cookie = getattr(args, "cookie", "") or ""
    if legacy_cookie:
        raise CookieSourceError(RAW_COOKIE_CLI_ERROR)

    cookie_env = (getattr(args, "cookie_env", "") or "").strip()
    cookie_file = (getattr(args, "cookie_file", "") or "").strip()
    if cookie_env and cookie_file:
        raise CookieSourceError("Only one cookie source may be selected: use --cookie-env or --cookie-file, not both.")

    if cookie_env:
        if cookie_env not in os.environ:
            raise CookieSourceError(f"Cookie environment variable is not set: {cookie_env}.")
        value = os.environ.get(cookie_env, "")
        if not value or not value.strip():
            raise CookieSourceError(f"Cookie environment variable is empty: {cookie_env}.")
        return value.strip(), {
            "source": "env",
            "env": cookie_env,
            "present": True,
            "redacted": True,
        }

    if cookie_file:
        path = Path(cookie_file).expanduser()
        try:
            resolved = path.resolve()
        except OSError:
            resolved = path
        if not path.is_file():
            raise CookieSourceError(f"Cookie file does not exist: {resolved}.")
        try:
            value = path.read_text(encoding="utf-8")
        except OSError as exc:
            raise CookieSourceError(f"Cookie file could not be read: {resolved}.") from exc
        if not value or not value.strip():
            raise CookieSourceError(f"Cookie file is empty: {resolved}.")
        return value.strip(), {
            "source": "file",
            "path": str(resolved),
            "present": True,
            "redacted": True,
        }

    return "", {
        "source": "none",
        "present": False,
        "redacted": False,
    }


def explicit_secure_cookie_source_requested(args: argparse.Namespace) -> bool:
    return bool((getattr(args, "cookie_env", "") or "").strip() or (getattr(args, "cookie_file", "") or "").strip())


def cookie_redaction_secrets(cookie_text: str, config: Dict[str, Any]) -> List[str]:
    cookies = config.get("cookies") if isinstance(config, dict) else {}
    secrets: List[str] = []
    if isinstance(cookies, dict):
        for value in cookies.values():
            if value:
                secrets.append(str(value))
    if cookie_text:
        secrets.append(cookie_text)
    return _dedupe([secret for secret in secrets if secret])


def redact_text(text: str, secrets: Sequence[str]) -> str:
    redacted = text or ""
    for secret in secrets:
        if secret:
            redacted = redacted.replace(secret, "***")
    return redacted


def make_progress_event(
    *,
    percent: float,
    downloaded_bytes: int = 0,
    total_bytes: int = 0,
    speed_bytes_per_sec: int = 0,
    eta_seconds: Optional[int] = None,
    message: str = "",
    details: Optional[Dict[str, Any]] = None,
) -> Dict[str, Any]:
    event: Dict[str, Any] = {
        "event": "progress",
        "percent": max(0, min(100, percent)),
        "downloaded_bytes": int(downloaded_bytes),
        "total_bytes": int(total_bytes),
        "speed_bytes_per_sec": int(speed_bytes_per_sec),
        "eta_seconds": eta_seconds,
    }
    if message:
        event["message"] = message
    if details is not None:
        event["details"] = details
    return event


def make_log_event(message: str, details: Optional[Dict[str, Any]] = None) -> Dict[str, Any]:
    event: Dict[str, Any] = {"event": "log", "message": message}
    if details is not None:
        event["details"] = details
    return event


def make_failed_event(
    error: str,
    *,
    details: Optional[Dict[str, Any]] = None,
    event_name: str = "failed",
) -> Dict[str, Any]:
    event: Dict[str, Any] = {
        "event": event_name,
        "error": error,
        "message": error,
        "reason": error,
    }
    if details is not None:
        event["details"] = details
    return event


def make_success_event(
    *,
    title: str,
    output_file_path: str,
    file_size_bytes: int,
    duration_seconds: float = 0,
    thumbnail_url: Optional[str] = None,
    details: Optional[Dict[str, Any]] = None,
) -> Dict[str, Any]:
    event: Dict[str, Any] = {
        "event": "success",
        "title": title,
        "platform": "douyin",
        "duration_seconds": duration_seconds,
        "thumbnail_url": thumbnail_url,
        "file_size_bytes": int(file_size_bytes),
        "output_file_path": output_file_path,
    }
    if details is not None:
        event["details"] = details
    return event


def redact_config(config: Dict[str, Any]) -> Dict[str, Any]:
    safe = dict(config)
    cookies = safe.get("cookies")
    if isinstance(cookies, dict):
        safe["cookies"] = {key: ("***" if value else "") for key, value in cookies.items()}
    if "@" in str(config.get("proxy") or ""):
        safe["proxy"] = "***"
    return safe


def find_downloader_root(explicit_root: str = "") -> Optional[Path]:
    candidates: List[Path] = []
    if explicit_root:
        candidates.append(Path(explicit_root))

    env_root = os.environ.get("DOUYIN_DOWNLOADER_PROMAX_ROOT")
    if env_root:
        candidates.append(Path(env_root))

    here = Path(__file__).resolve()
    starts = [Path.cwd().resolve(), here.parent]
    for start in starts:
        candidates.extend(_candidate_roots_from(start))

    seen = set()
    for candidate in candidates:
        resolved = candidate.expanduser().resolve()
        key = str(resolved).lower()
        if key in seen:
            continue
        seen.add(key)
        if (resolved / "run.py").exists():
            return resolved
    return None


def _candidate_roots_from(start: Path) -> Iterable[Path]:
    for base in (start, *start.parents):
        yield base / "douyin-downloader-promax"
        yield base / "GitRepositories" / "douyin-downloader-promax"
        yield base / "05_ThirdPartyRepos" / "GitRepositories" / "douyin-downloader-promax"
        if base.parent != base:
            yield base.parent / "05_ThirdPartyRepos" / "GitRepositories" / "douyin-downloader-promax"


def planned_command(
    python_exe: str, downloader_root: Optional[Path], config_path: Path,
    output_dir: Path, args: Optional[argparse.Namespace] = None,
) -> List[str]:
    run_py = (downloader_root or Path("<douyin-downloader-promax>")) / "run.py"
    command = [python_exe, str(run_py), "-c", str(config_path), "-p", str(output_dir)]
    if args is None or not is_discovery_request(args):
        return command
    if args.hot_board is not None:
        return [*command, "--hot-board", str(args.hot_board)]
    return [*command, "--search", args.search, "--search-max", str(args.search_max)]


def resolve_downloader_python(python_exe: str, downloader_root: Optional[Path]) -> str:
    explicit = (python_exe or "").strip()
    if explicit:
        return explicit

    if downloader_root is not None:
        candidates = (
            downloader_root / ".venv" / "Scripts" / "python.exe",
            downloader_root / "venv" / "Scripts" / "python.exe",
            downloader_root / ".venv" / "bin" / "python",
            downloader_root / "venv" / "bin" / "python",
        )
        for candidate in candidates:
            if candidate.exists():
                return str(candidate.resolve())

    return sys.executable


def write_json_config(config: Dict[str, Any], config_path: Path) -> None:
    config_path.parent.mkdir(parents=True, exist_ok=True)
    config_path.write_text(json.dumps(config, ensure_ascii=False, indent=2), encoding="utf-8")
    if os.name != "nt":
        try:
            os.chmod(config_path, 0o600)
        except OSError:
            pass


def manifest_line_count(output_dir: Path) -> int:
    manifest = output_dir / MANIFEST_FILE_NAME
    if not manifest.exists():
        return 0
    try:
        with manifest.open("r", encoding="utf-8") as handle:
            return sum(1 for _ in handle)
    except OSError:
        return 0


def manifest_output_files(
    output_dir: Path, start_line: int = 0, *, start_byte: int = 0,
) -> Tuple[List[str], List[Dict[str, Any]]]:
    """Read newly appended JSONL entries without rescanning a long prior history."""
    root = output_dir.resolve()
    manifest = root / MANIFEST_FILE_NAME
    files: Dict[str, None] = {}
    entries: List[Dict[str, Any]] = []
    try:
        with manifest.open("rb") as handle:
            if start_byte:
                # An interrupted trailing record may have been completed after the
                # bookmark. Never decode its suffix or claim it as a new item.
                handle.seek(start_byte - 1)
                if handle.read(1) not in (b"\n", b"\r"):
                    handle.readline()
            for index, line in enumerate(handle):
                if index < start_line:
                    continue
                entry = parse_manifest_entry(line.decode("utf-8"))
                if entry is None:
                    continue
                entries.append(entry)
                paths = entry.get("file_paths") or []
                if not isinstance(paths, list):
                    continue
                for raw_path in paths:
                    if isinstance(raw_path, str):
                        path = _output_path(root, root / raw_path)
                        if path:
                            files[str(path)] = None
    except OSError:
        return [], []
    return list(files), entries


def parse_manifest_entry(line: str) -> Optional[Dict[str, Any]]:
    if not line.strip():
        return None
    try:
        entry = json.loads(line)
    except json.JSONDecodeError:
        return None
    if not isinstance(entry, dict):
        return None
    return entry


def build_manifest_summary_details(output_dir: Path, entries: Sequence[Dict[str, Any]]) -> Dict[str, Any]:
    media_type_counts: Dict[str, int] = {}
    manifest_items: List[Dict[str, Any]] = []
    for entry in entries:
        media_type = normalize_manifest_media_type(entry.get("media_type"))
        media_type_counts[media_type] = media_type_counts.get(media_type, 0) + 1
        if len(manifest_items) < MAX_MANIFEST_SUMMARY_ITEMS:
            manifest_items.append(summarize_manifest_item(entry, media_type))

    return {
        "manifest_path": write_manifest_snapshot(output_dir, entries),
        "manifest_item_count": len(entries),
        "media_type_counts": media_type_counts,
        "manifest_items": manifest_items,
        "author_summaries": build_author_summaries(entries),
    }


def build_author_summaries(entries: Sequence[Dict[str, Any]]) -> List[Dict[str, Any]]:
    authors: Dict[str, Dict[str, Any]] = {}
    for entry in entries:
        author_name = str(entry.get("author_name") or "").strip()
        if not author_name:
            continue

        key = author_name.casefold()
        if key not in authors:
            authors[key] = {
                "author_name": truncate_manifest_text(author_name),
                "work_count": 0,
            }
        authors[key]["work_count"] += 1

    return sorted(
        authors.values(),
        key=lambda author: (-int(author["work_count"]), str(author["author_name"])),
    )[:MAX_AUTHOR_SUMMARY_ITEMS]


def write_manifest_snapshot(output_dir: Path, entries: Sequence[Dict[str, Any]]) -> str:
    if not entries:
        return ""

    timestamp = time.strftime("%Y%m%dT%H%M%SZ", time.gmtime())
    try:
        output_dir.mkdir(parents=True, exist_ok=True)
    except OSError:
        return ""

    for _ in range(5):
        snapshot = output_dir / f"{MANIFEST_SNAPSHOT_PREFIX}{timestamp}-{uuid.uuid4().hex[:8]}.jsonl"
        try:
            with snapshot.open("x", encoding="utf-8", newline="\n") as handle:
                for entry in entries:
                    handle.write(json.dumps(entry, ensure_ascii=False))
                    handle.write("\n")
            return str(snapshot.resolve())
        except FileExistsError:
            continue
        except OSError:
            return ""
    return ""


def normalize_manifest_media_type(value: Any) -> str:
    media_type = str(value).strip().lower() if value is not None else ""
    return media_type or "unknown"


def summarize_manifest_item(entry: Dict[str, Any], media_type: str) -> Dict[str, Any]:
    item: Dict[str, Any] = {}
    for key in ("aweme_id", "date", "publish_timestamp", "recorded_at", "author_name", "desc"):
        value = entry.get(key)
        if value is None:
            continue
        item[key] = truncate_manifest_text(value)

    item["media_type"] = media_type

    tags = entry.get("tags")
    if isinstance(tags, list):
        item["tags"] = [truncate_manifest_text(value) for value in tags if value is not None]

    file_names = summarize_manifest_file_names(entry.get("file_names"))
    if file_names:
        item["file_names"] = file_names

    item["file_count"] = manifest_file_count(entry, file_names)
    return item


def summarize_manifest_file_names(value: Any) -> List[str]:
    if not isinstance(value, list):
        return []
    names: List[str] = []
    for raw_name in value:
        if raw_name is None:
            continue
        text = str(raw_name).replace("\\", "/").rstrip("/")
        name = text.rsplit("/", 1)[-1] if text else ""
        if name:
            names.append(truncate_manifest_text(name))
    return names


def manifest_file_count(entry: Dict[str, Any], file_names: Sequence[str]) -> int:
    file_paths = entry.get("file_paths")
    if isinstance(file_paths, list):
        return len(file_paths)
    if file_names:
        return len(file_names)
    return 0


def truncate_manifest_text(value: Any) -> Any:
    if isinstance(value, (int, float, bool)):
        return value
    text = str(value)
    if len(text) <= MAX_MANIFEST_TEXT_LENGTH:
        return text
    return text[:MAX_MANIFEST_TEXT_LENGTH]


def _output_path(root: Path, path: Path, since: Optional[float] = None) -> Optional[Path]:
    """Use the same containment, internal-state and file rules for scans and manifests."""
    try:
        resolved = path.resolve()
        parts = resolved.relative_to(root).parts
        if not is_supported_output_file(resolved):
            return None
        if any(part == SIDECAR_STATE_DIR_NAME or part.startswith(f"{SIDECAR_STATE_DIR_NAME}-") for part in parts):
            return None
        info = resolved.stat()
        if stat.S_ISREG(info.st_mode) and (since is None or info.st_mtime + 1 >= since):
            return resolved
    except (OSError, RuntimeError, ValueError):
        return None
    return None


def scan_recent_output_files(output_dir: Path, since_timestamp: float) -> List[str]:
    root = output_dir.resolve()
    files = (
        str(resolved) for path in root.rglob("*") if is_supported_output_file(path)
        if (resolved := _output_path(root, path, since_timestamp))
    )
    return list(dict.fromkeys(files))


def is_supported_output_file(path: Path) -> bool:
    suffix = path.suffix.lower()
    if suffix in PRIMARY_MEDIA_SUFFIXES:
        return True

    if suffix in SECONDARY_OUTPUT_SUFFIXES:
        name = path.name.lower()
        return any(marker in name for marker in SECONDARY_NAME_MARKERS)

    return False


def _dedupe(values: Sequence[str]) -> List[str]:
    return list(dict.fromkeys(values))


def existing_output_files(output_files: Sequence[str]) -> List[str]:
    return _dedupe([raw_path for raw_path in output_files if Path(raw_path).is_file()])


def parse_counts(output: str) -> Optional[Dict[str, int]]:
    matches = list(COUNT_RE.finditer(output or ""))
    if not matches:
        return None
    match = matches[-1]
    return {key: int(match.group(key)) for key in ("total", "success", "failed", "skipped")}


def choose_primary_output_file(output_files: Sequence[str]) -> str:
    if not output_files:
        return ""

    def rank(raw_path: str) -> Tuple[int, int]:
        path = Path(raw_path)
        name = path.name.lower()
        suffix = path.suffix.lower()
        is_secondary = any(marker in name for marker in SECONDARY_NAME_MARKERS)
        try:
            suffix_rank = PRIMARY_MEDIA_SUFFIXES.index(suffix)
        except ValueError:
            suffix_rank = len(PRIMARY_MEDIA_SUFFIXES)
        return (1 if is_secondary else 0, suffix_rank)

    return min(output_files, key=rank)


def file_size(path_text: str) -> int:
    if not path_text:
        return 0
    try:
        return Path(path_text).stat().st_size
    except OSError:
        return 0


def build_success_summary(
    *,
    url: str,
    output_dir: Path,
    output_files: Sequence[str],
    manifest_entries: Sequence[Dict[str, Any]],
    counts: Dict[str, int],
    return_code: int,
    config: Optional[Dict[str, Any]] = None,
) -> Dict[str, Any]:
    primary_file = choose_primary_output_file(output_files)
    manifest_entry = manifest_entries[0] if manifest_entries else {}
    metadata = load_first_metadata_file(output_files)
    transcript_files = transcript_output_files(output_files)
    title = str(
        metadata.get("desc")
        or manifest_entry.get("desc")
        or (Path(primary_file).stem if primary_file else url)
    )
    duration_seconds = extract_duration_seconds(metadata)
    thumbnail_url = extract_thumbnail_url(metadata)
    details = {
        "return_code": return_code,
        "counts": counts,
        "output_files": list(output_files),
        "manifest_entries": len(manifest_entries),
        **build_manifest_summary_details(output_dir, manifest_entries),
    }
    if transcript_files:
        details["transcript_file_count"] = len(transcript_files)
        details["transcript_files"] = transcript_files
    live_room_summary = metadata.get("live_room_summary")
    if isinstance(live_room_summary, dict) and live_room_summary:
        details["live_room"] = live_room_summary
    database_summary = build_database_summary(config or {})
    if database_summary:
        details["database"] = database_summary

    return make_success_event(
        title=title,
        output_file_path=primary_file,
        file_size_bytes=file_size(primary_file),
        duration_seconds=duration_seconds,
        thumbnail_url=thumbnail_url,
        details=details,
    )


def build_database_summary(config: Dict[str, Any]) -> Dict[str, Any]:
    enabled = bool(config.get("database"))
    raw_path = str(config.get("database_path") or "").strip()
    if not enabled and not raw_path:
        return {}

    summary: Dict[str, Any] = {"enabled": enabled}
    if raw_path:
        path = Path(raw_path).expanduser()
        try:
            path = path.resolve()
        except OSError:
            pass
        summary["path"] = str(path)
        summary["exists"] = path.is_file()
    else:
        summary["path"] = ""
        summary["exists"] = False

    return summary


def transcript_output_files(output_files: Sequence[str]) -> List[str]:
    return [
        path
        for path in output_files
        if Path(path).name.lower().endswith((".transcript.txt", ".transcript.json", ".transcript.srt"))
    ]


def load_first_metadata_file(output_files: Sequence[str]) -> Dict[str, Any]:
    live_room_metadata: Dict[str, Any] = {}
    for raw_path in output_files:
        path = Path(raw_path)
        name = path.name.lower()
        if path.suffix.lower() != ".json":
            continue
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            continue
        if not isinstance(data, dict):
            continue
        if name.endswith("_data.json"):
            return data
        if name.endswith("_room.json") and not live_room_metadata:
            live_room_metadata = normalize_live_room_metadata(data)
    return live_room_metadata


def normalize_live_room_metadata(data: Dict[str, Any]) -> Dict[str, Any]:
    room = data.get("room") if isinstance(data.get("room"), dict) else {}
    user = data.get("user") if isinstance(data.get("user"), dict) else {}
    normalized: Dict[str, Any] = {"live_room": data}
    title = room.get("title")
    if isinstance(title, str) and title.strip():
        normalized["desc"] = title.strip()
    nickname = user.get("nickname")
    if isinstance(nickname, str) and nickname.strip():
        normalized["author_name"] = nickname.strip()
    live_room_summary = summarize_live_room_metadata(data)
    if live_room_summary:
        normalized["live_room_summary"] = live_room_summary
    return normalized


def summarize_live_room_metadata(data: Dict[str, Any]) -> Dict[str, Any]:
    room = data.get("room") if isinstance(data.get("room"), dict) else {}
    user = data.get("user") if isinstance(data.get("user"), dict) else {}
    summary: Dict[str, Any] = {}

    title = room.get("title")
    if isinstance(title, str) and title.strip():
        summary["title"] = title.strip()

    nickname = user.get("nickname")
    if isinstance(nickname, str) and nickname.strip():
        summary["author_name"] = nickname.strip()

    status = parse_live_room_status(room.get("status"))
    if status is not None:
        summary["status"] = status
        summary["status_text"] = format_live_room_status(status)

    return summary


def parse_live_room_status(value: Any) -> Optional[int]:
    try:
        return int(value)
    except (TypeError, ValueError):
        return None


def format_live_room_status(status: int) -> str:
    if status == 2:
        return "直播中"
    if status == 4:
        return "未开播"
    return f"状态 {status}"


def extract_duration_seconds(metadata: Dict[str, Any]) -> float:
    video = metadata.get("video") if isinstance(metadata.get("video"), dict) else {}
    raw_duration = video.get("duration") or metadata.get("duration")
    try:
        duration = float(raw_duration)
    except (TypeError, ValueError):
        return 0
    if duration > 1000:
        return round(duration / 1000, 3)
    return duration


def extract_thumbnail_url(metadata: Dict[str, Any]) -> Optional[str]:
    video = metadata.get("video") if isinstance(metadata.get("video"), dict) else {}
    cover = video.get("cover") if isinstance(video.get("cover"), dict) else {}
    url_list = cover.get("url_list") or cover.get("urlList")
    if isinstance(url_list, list):
        for item in url_list:
            if isinstance(item, str) and item:
                return item
    return None


def tail_text(text: str, limit: int = 2400) -> str:
    normalized = (text or "").strip()
    if len(normalized) <= limit:
        return normalized
    return normalized[-limit:]


def format_failure_output(text: str, limit: int = 2400) -> str:
    normalized = (text or "").strip()
    lowered = normalized.lower()
    if any(token in lowered for token in ("loginrequired", "login required", "请先登录", "登录态")):
        detail = ""
        for line in normalized.splitlines():
            stripped = line.strip()
            if not stripped:
                continue
            if "请先登录" in stripped:
                detail = stripped
                break
        if not detail:
            for line in normalized.splitlines():
                stripped = line.strip()
                if "login required" in stripped.lower():
                    detail = stripped
                    break
        suffix = f" 原始信息：{detail}" if detail else ""
        return f"抖音 Cookie 或登录态可能失效，请在设置中更新 Cookie 后重试。{suffix}"

    if "playwright is not installed" in lowered:
        return "抖音登录浏览器依赖 Playwright 未安装；请先使用手动 Cookie，或安装浏览器依赖后重试。"

    if "modulenotfounderror" in lowered:
        match = re.search(r"No module named ['\"]([^'\"]+)['\"]", normalized)
        module = f"：{match.group(1)}" if match else ""
        return f"抖音专项引擎 Python 依赖缺失{module}，请运行 sidecar 自检或重新安装依赖。"

    return tail_text(normalized, limit=limit)


def classify_no_output_failure(output: str) -> Optional[str]:
    normalized = output or ""
    if "Cookies may be invalid or incomplete" in normalized:
        return "Douyin Cookie may be invalid or incomplete. Please update Cookie and retry."
    return None


def emit_sample(args: argparse.Namespace) -> List[Dict[str, Any]]:
    output_dir = Path(args.output_dir).expanduser().resolve()
    output_dir.mkdir(parents=True, exist_ok=True)
    sample_path = output_dir / "easyget_douyin_sidecar_sample.json"
    sample_payload = {
        "source": "easyget-douyin-sidecar",
        "kind": "sample",
        "url": args.url,
    }
    sample_path.write_text(json.dumps(sample_payload, ensure_ascii=False, indent=2), encoding="utf-8")

    return [
        make_progress_event(
            percent=10,
            message="emit_sample",
            details={"url": args.url},
        ),
        make_success_event(
            title="EasyGet Douyin sidecar sample",
            output_file_path=str(sample_path.resolve()),
            file_size_bytes=file_size(str(sample_path.resolve())),
            duration_seconds=0,
            thumbnail_url=None,
            details={"kind": "sample"},
        ),
    ]


def is_discovery_request(args: argparse.Namespace) -> bool:
    return getattr(args, "hot_board", None) is not None or getattr(args, "search", None) is not None


def discovery_type(args: argparse.Namespace) -> str:
    return "hot_board" if getattr(args, "hot_board", None) is not None else "search"


def discovery_plan(args: argparse.Namespace) -> Dict[str, Any]:
    if discovery_type(args) == "hot_board":
        return {
            "type": "hot_board",
            "limit": int(args.hot_board),
        }
    return {
        "type": "search",
        "keyword": args.search,
        "search_max": int(args.search_max),
    }


def dry_run(args: argparse.Namespace) -> List[Dict[str, Any]]:
    output_dir = Path(args.output_dir).expanduser().resolve()
    config, cookie_source, _ = build_config_from_args(args, output_dir)
    root = find_downloader_root(args.downloader_root)
    python = resolve_downloader_python(args.python, root)
    path = output_dir / SIDECAR_STATE_DIR_NAME / "config.json"
    details = {
        "downloader_root": str(root) if root else None,
        "planned_command": planned_command(python, root, path, output_dir, args),
        "config": redact_config(config),
        "cookie_source": cookie_source,
        "runner_options": compatibility_options(args),
        "runner_mode": select_runner_mode(args),
    }
    if is_discovery_request(args):
        details["discovery"] = discovery_plan(args)
    return [make_log_event("dry_run", details=details)]


def self_test_imports(args: argparse.Namespace) -> Tuple[List[Dict[str, Any]], int]:
    downloader_root = find_downloader_root(args.downloader_root)
    if downloader_root is None:
        return [
            make_failed_event(
                DOWNLOADER_MISSING,
                details={
                    "step": "self_test_locate_downloader",
                    "imports_ok": False,
                    "checked_modules": list(PHASE_ONE_IMPORT_MODULES),
                    "failed_modules": list(PHASE_ONE_IMPORT_MODULES),
                },
            )
        ], 2

    downloader_python = resolve_downloader_python(args.python, downloader_root)
    results, captured_output = import_phase_one_modules(downloader_root, downloader_python)
    failed = {name: error for name, error in results.items() if error}
    details = {
        "step": "self_test_imports",
        "downloader_root": str(downloader_root),
        "python_executable": downloader_python,
        "imports_ok": not failed,
        "checked_modules": list(results.keys()),
        "failed_modules": list(failed.keys()),
        "errors": failed,
    }
    if captured_output:
        details["captured_output"] = tail_text(captured_output, limit=1200)

    if failed:
        return [
            make_failed_event(
                "douyin-downloader-promax import self-test failed.",
                details=details,
            )
        ], 2

    return [
        make_success_event(
            title="EasyGet Douyin sidecar import self-test",
            output_file_path="",
            file_size_bytes=0,
            details=details,
        )
    ], 0


def import_phase_one_modules(downloader_root: Path, python_exe: str) -> Tuple[Dict[str, str], str]:
    root = downloader_root.resolve()
    modules_json = json.dumps(list(PHASE_ONE_IMPORT_MODULES))
    script = r"""
import contextlib
import importlib
import io
import json
import os
import sys

root = sys.argv[1]
modules = json.loads(sys.argv[2])
results = {}
stdout_buffer = io.StringIO()
stderr_buffer = io.StringIO()

os.chdir(root)
sys.path.insert(0, root)
with contextlib.redirect_stdout(stdout_buffer), contextlib.redirect_stderr(stderr_buffer):
    for module_name in modules:
        try:
            importlib.import_module(module_name)
            results[module_name] = ""
        except Exception as exc:
            results[module_name] = f"{type(exc).__name__}: {exc}"

print(json.dumps({
    "results": results,
    "captured_output": "\n".join(
        part for part in (stdout_buffer.getvalue(), stderr_buffer.getvalue()) if part
    ).strip(),
}, ensure_ascii=True))
"""

    try:
        completed = subprocess.run(
            [python_exe, "-c", script, str(root), modules_json],
            cwd=str(root),
            env=downloader_subprocess_env(),
            text=True,
            capture_output=True,
            encoding="utf-8",
            errors="replace",
            timeout=30,
            check=False,
        )
    except Exception as exc:
        return (
            {module_name: f"{type(exc).__name__}: {exc}" for module_name in PHASE_ONE_IMPORT_MODULES},
            "",
        )

    if completed.returncode != 0:
        output = "\n".join(part for part in (completed.stdout, completed.stderr) if part).strip()
        error = format_failure_output(output) or f"self-test import subprocess exited with code {completed.returncode}"
        return ({module_name: error for module_name in PHASE_ONE_IMPORT_MODULES}, output)

    try:
        payload = json.loads(completed.stdout.strip())
    except json.JSONDecodeError:
        output = "\n".join(part for part in (completed.stdout, completed.stderr) if part).strip()
        error = format_failure_output(output) or "self-test import subprocess returned invalid JSON."
        return ({module_name: error for module_name in PHASE_ONE_IMPORT_MODULES}, output)

    raw_results = payload.get("results")
    if not isinstance(raw_results, dict):
        error = "self-test import subprocess returned invalid results."
        return ({module_name: error for module_name in PHASE_ONE_IMPORT_MODULES}, "")

    results = {
        module_name: str(raw_results.get(module_name) or "")
        for module_name in PHASE_ONE_IMPORT_MODULES
    }
    return results, str(payload.get("captured_output") or "")


@contextlib.contextmanager
def _runner_config(config: Dict[str, Any], output: Path, keep: bool, discovery: bool):
    """Keep sensitive settings out of the media tree even when debug output is requested."""
    if keep:
        name = "last-discovery-config.json" if discovery else "last-config.json"
        debug_path = output / SIDECAR_STATE_DIR_NAME / name
        safe = redact_config(config)
        write_json_config(safe, debug_path)
        if not config.get("cookies") and safe == config:
            yield debug_path
            return
    with tempfile.TemporaryDirectory(prefix=".easyget-douyin-sidecar-") as temp_dir:
        path = Path(temp_dir) / "config.json"
        write_json_config(config, path)
        yield path


def run_real(args: argparse.Namespace) -> Tuple[List[Dict[str, Any]], int]:
    output = Path(args.output_dir).expanduser().resolve()
    output.mkdir(parents=True, exist_ok=True)
    try:
        config, _, secrets = build_config_from_args(args, output)
    except ValueError as exc:
        return [make_failed_event(str(exc), details={"step": "parse_arguments"})], 2

    discovery = is_discovery_request(args)
    details = {"discovery": discovery_plan(args)} if discovery else {}
    root = find_downloader_root(args.downloader_root)
    if root is None:
        return [make_failed_event(DOWNLOADER_MISSING, details={"step": "locate_downloader", **details})], 2

    start_byte = 0 if discovery else file_size(str(output / MANIFEST_FILE_NAME))
    started = time.time()
    label = "Discovery" if discovery else "Downloader"
    progress = make_progress_event(
        percent=5, message=f"starting_{label.lower()}", details={"downloader_root": str(root), **details},
    )
    mode = select_runner_mode(args)
    python = resolve_downloader_python(args.python, root)
    timeout = args.timeout if args.timeout and args.timeout > 0 else None
    with _runner_config(config, output, args.keep_temp_config, discovery) as path:
        command = planned_command(python, root, path, output, args)
        try:
            if mode == "in-process":
                completed = run_downloader_in_process_args(root, command[2:])
                command = list(completed.args)
            else:
                completed = subprocess.run(
                    command, cwd=str(root), env=downloader_subprocess_env(),
                    text=True, capture_output=True, encoding="utf-8", errors="replace", timeout=timeout, check=False,
                )
        except subprocess.TimeoutExpired as exc:
            step = "discovery_timeout" if discovery else "download_timeout"
            error = redact_text(tail_text(str(exc)), secrets)
            event = make_failed_event(
                f"{label} timed out after {timeout} seconds. {error}",
                details={**details, "step": step, "planned_command": command, "runner_mode": mode},
            )
            return [progress, event], 1

        text = redact_text("\n".join(filter(None, (completed.stdout, completed.stderr))), secrets)
        details.update(planned_command=command, runner_mode=mode, return_code=completed.returncode)
        if discovery:
            event = _discovery_summary(args, output, started, text, details)
        else:
            event = _download_summary(args.url, output, start_byte, started, config, text, details)
        exit_code = completed.returncode or (0 if event["event"] == "success" else 1)
        return [progress, event], exit_code


def _failure(step: str, error: str, details: Dict[str, Any], tail: str = "") -> Dict[str, Any]:
    context = {**details, "step": step}
    if tail:
        context["captured_output_tail"] = tail
    return make_failed_event(error, details=context)


def _discovery_summary(
    args: argparse.Namespace, output: Path, started: float, text: str, details: Dict[str, Any],
) -> Dict[str, Any]:
    status = details["return_code"]
    if status:
        error = format_failure_output(text) or f"Discovery exited with code {status}"
        return _failure("discovery_failed", error, details)

    path = find_discovery_output_path(output, discovery_type(args), started)
    if path is None:
        return _failure("discovery_no_output", "Discovery completed with no JSONL output.", details, tail_text(text))
    try:
        return make_discovery_result_event(
            args, path, read_jsonl_items(path), details["planned_command"], details["runner_mode"], status,
        )
    except ValueError as exc:
        return _failure("discovery_read_output", str(exc), {**details, "output_file_path": str(path)})


def find_discovery_output_path(output_dir: Path, mode: str, start_timestamp: float) -> Optional[Path]:
    subdir_name = "hot_board" if mode == "hot_board" else "search"
    subdir = output_dir / subdir_name
    if not subdir.is_dir():
        return None

    root = output_dir.resolve()
    latest = None
    for path in subdir.glob("*.jsonl"):
        try:
            resolved = path.resolve()
            resolved.relative_to(root)
            info = resolved.stat()
        except (OSError, RuntimeError, ValueError):
            continue
        if not stat.S_ISREG(info.st_mode) or info.st_mtime < start_timestamp - 1:
            continue
        candidate = (info.st_mtime, path.name, resolved)
        if latest is None or candidate > latest:
            latest = candidate
    return latest[2] if latest else None


def read_jsonl_items(path: Path) -> Iterable[Any]:
    try:
        with path.open("r", encoding="utf-8") as source:
            for number, line in enumerate(source, start=1):
                if not line.strip():
                    continue
                try:
                    yield json.loads(line)
                except json.JSONDecodeError as exc:
                    raise ValueError(f"Discovery output contains invalid JSON at line {number}: {path}") from exc
    except (OSError, UnicodeError) as exc:
        raise ValueError(f"Discovery output could not be read: {path}") from exc


def make_discovery_result_event(
    args: argparse.Namespace,
    output_path: Path,
    items: Iterable[Any],
    command: Sequence[str],
    runner_mode: str,
    return_code: int,
) -> Dict[str, Any]:
    mode = discovery_type(args)
    preview_items = []
    item_count = 0
    for item in items:
        item_count += 1
        if len(preview_items) < MAX_DISCOVERY_EVENT_ITEMS:
            preview_items.append(normalize_discovery_item(item, mode))
    output_file_path = str(output_path.resolve())
    details: Dict[str, Any] = {
        "kind": "discovery",
        "discovery_type": mode,
        "output_file_path": output_file_path,
        "item_count": item_count,
        "items": preview_items,
        "items_truncated": item_count > len(preview_items),
        "planned_command": list(command),
        "runner_mode": runner_mode,
        "return_code": return_code,
    }
    if mode == "hot_board":
        details["limit"] = int(args.hot_board)
        title = "EasyGet Douyin hot board discovery"
    else:
        details["keyword"] = args.search
        details["search_max"] = int(args.search_max)
        title = "EasyGet Douyin search discovery"

    return make_success_event(
        title=title,
        output_file_path=output_file_path,
        file_size_bytes=file_size(output_file_path),
        details=details,
    )


def normalize_discovery_item(item: Any, mode: str) -> Dict[str, Any]:
    if not isinstance(item, dict):
        return {"value": item}

    if mode == "hot_board":
        normalized = {
            key: item[key]
            for key in ("word", "hot_value", "position", "sentence_id", "event_time")
            if key in item
        }
        return normalized

    author = item.get("author")
    if not isinstance(author, dict):
        author = item.get("author_user_info")
    if not isinstance(author, dict):
        author = {}

    aweme_id = string_or_empty(item.get("aweme_id") or item.get("id"))
    desc = string_or_empty(item.get("desc") or item.get("description"))
    sec_uid = string_or_empty(item.get("sec_uid") or author.get("sec_uid"))
    author_nickname = string_or_empty(author.get("nickname") or author.get("unique_id"))
    share_info = item.get("share_info") if isinstance(item.get("share_info"), dict) else {}
    url = string_or_empty(item.get("url") or item.get("share_url") or share_info.get("share_url"))
    if not url and aweme_id:
        url = f"https://www.douyin.com/video/{aweme_id}"

    normalized = {
        "aweme_id": aweme_id,
        "sec_uid": sec_uid,
        "desc": desc,
        "author_nickname": author_nickname,
        "url": url,
    }
    return normalized


def string_or_empty(value: Any) -> str:
    return "" if value is None else str(value)


def _download_summary(
    url: str, output: Path, start_byte: int, started: float, config: Dict[str, Any],
    text: str, details: Dict[str, Any],
) -> Dict[str, Any]:
    files, entries = manifest_output_files(output, start_byte=start_byte)
    files = existing_output_files(files or scan_recent_output_files(output, started))
    counts = parse_counts(text)
    if counts is None:
        inferred = len(entries) or int(bool(files))
        counts = {"total": inferred, "success": inferred, "failed": 0, "skipped": 0}

    status = details["return_code"]
    if status == 0 and files and counts["success"]:
        return build_success_summary(
            url=url, output_dir=output, output_files=files, manifest_entries=entries,
            counts=counts, return_code=status, config=config,
        )

    details.update(output_files=files, counts={**counts, "failed": max(1, counts["failed"])})
    if status:
        error = format_failure_output(text) or f"Downloader exited with code {status}"
        return _failure("download_failed", error, details)

    tail = tail_text(text)
    error = classify_no_output_failure(tail)
    if error is None:
        error = "Downloader completed with no output files or successful downloads."
        if tail:
            error += f"\n{tail}"
    return _failure("download_no_outputs", error, details, tail)


def select_runner_mode(args: argparse.Namespace) -> str:
    requested = getattr(args, "runner_mode", "auto")
    if requested != "auto":
        return requested
    return "subprocess"


def downloader_subprocess_env() -> Dict[str, str]:
    env = os.environ.copy()
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONUTF8"] = "1"
    env.setdefault("PYTHONUNBUFFERED", "1")
    return env


def run_downloader_in_process_args(
    downloader_root: Path,
    command_args: Sequence[str],
) -> subprocess.CompletedProcess:
    run_py = downloader_root / "run.py"
    command = [sys.executable, str(run_py), *command_args]
    stdout_buffer = io.StringIO()
    stderr_buffer = io.StringIO()
    original_cwd = Path.cwd()
    original_argv = sys.argv[:]
    original_path = sys.path[:]
    return_code = 0

    try:
        os.chdir(downloader_root)
        sys.argv = [str(run_py), *command_args]
        root_text = str(downloader_root)
        sys.path[:] = [root_text, *[entry for entry in sys.path if entry != root_text]]
        with contextlib.redirect_stdout(stdout_buffer), contextlib.redirect_stderr(stderr_buffer):
            try:
                runpy.run_path(str(run_py), run_name="__main__")
            except SystemExit as exc:
                return_code = system_exit_code(exc)
                if return_code == 1 and exc.code not in (None, 0, 1):
                    print(str(exc.code), file=sys.stderr)
            except Exception:
                return_code = 1
                traceback.print_exc(file=sys.stderr)
    finally:
        os.chdir(original_cwd)
        sys.argv = original_argv
        sys.path[:] = original_path

    return subprocess.CompletedProcess(
        args=command,
        returncode=return_code,
        stdout=stdout_buffer.getvalue(),
        stderr=stderr_buffer.getvalue(),
    )


def system_exit_code(exc: SystemExit) -> int:
    code = exc.code
    if code is None:
        return 0
    if isinstance(code, int):
        return code
    return 1


def compatibility_options(args: argparse.Namespace) -> Dict[str, str]:
    options = {
        "format": args.format,
        "quality": args.quality,
        "title": args.title,
        "runner_mode": args.runner_mode,
    }
    return {key: value for key, value in options.items() if value}


def write_events(events: List[Dict[str, Any]], output_format: str) -> None:
    if output_format == "json":
        print(json.dumps(events[-1], ensure_ascii=True), flush=True)
        return
    for event in events:
        print(json.dumps(event, ensure_ascii=True), flush=True)


def parse_args(argv: Optional[Sequence[str]] = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="EasyGet Douyin sidecar prototype")
    parser.add_argument("--url", default="", help="Douyin URL to download")
    parser.add_argument("--output-dir", required=True, help="Directory for downloaded files")
    parser.add_argument("--cookie", default="", help=argparse.SUPPRESS)
    parser.add_argument("--cookie-env", default="", help="Read Cookie header string or JSON object from this environment variable")
    parser.add_argument("--cookie-file", default="", help="Read Cookie header string or JSON object from this file")
    parser.add_argument("--proxy", default="", help="HTTP/HTTPS proxy, for example http://127.0.0.1:7890")
    parser.add_argument("--mode", default="post", help="User modes for profile downloads, for example post, like,mix,music, collect, or collectmix")
    parser.add_argument("--limit", type=int, default=1, help="Per-mode item limit; 0 means unlimited")
    parser.add_argument("--include-cover", action="store_true", help="Download cover images when supported")
    parser.add_argument("--include-avatar", action="store_true", help="Download author avatar images when supported")
    parser.add_argument("--include-music", action="store_true", help="Download music/audio side outputs when supported")
    parser.add_argument("--include-json", action="store_true", help="Save raw JSON metadata when supported")
    parser.add_argument("--include-comments", action="store_true", help="Collect comments when supported")
    parser.add_argument("--comment-include-replies", action="store_true", help="Collect second-level replies for comments")
    parser.add_argument("--max-comments", type=int, default=0, help="Maximum comments per work; 0 means unlimited")
    parser.add_argument("--comment-page-size", type=int, default=20, help="Comment API page size, from 1 to 20")
    parser.add_argument("--enable-database", action="store_true", help="Enable local SQLite deduplication/history database")
    parser.add_argument("--incremental", action="store_true", help="Enable incremental download for supported batch modes")
    parser.add_argument("--browser-fallback", action="store_true", help="Enable visible browser fallback for profile pagination or verification")
    parser.add_argument("--live-max-duration-seconds", type=int, default=0, help="Live recording duration limit in seconds; 0 records until stream ends")
    parser.add_argument("--live-chunk-size", type=int, default=65536, help="Live recording stream chunk size in bytes")
    parser.add_argument("--live-idle-timeout-seconds", type=int, default=30, help="Live recording idle timeout in seconds")
    parser.add_argument("--start-time", default="", help="Pass through third-party start_time filter value")
    parser.add_argument("--end-time", default="", help="Pass through third-party end_time filter value")
    parser.add_argument("--download-pinned", action="store_true", help="Include pinned posts in third-party downloads")
    parser.add_argument("--filename-template", default="", help="Third-party filename_template; must contain {id}")
    parser.add_argument("--folder-template", default="", help="Third-party folder_template; must contain {id}")
    parser.add_argument("--author-dir", default="nickname", help="Author directory style: nickname, sec_uid, nickname_uid, user_sec_uid")
    parser.add_argument("--no-group-by-mode", dest="group_by_mode", action="store_false", help="Do not create post/like/mix/music mode subdirectories")
    parser.add_argument("--thread", type=int, default=3, help="Third-party downloader concurrency thread count")
    parser.add_argument("--hot-board", type=int, nargs="?", const=0, default=None, help="Export Douyin hot board items; optional value limits item count, 0 means unlimited")
    parser.add_argument("--search", default=None, help="Export Douyin search results for this keyword")
    parser.add_argument("--search-max", type=int, default=50, help="Maximum search results; 0 means unlimited")
    parser.add_argument("--format", default="", help="Accepted for EasyGet C# runner compatibility; currently ignored")
    parser.add_argument("--quality", default="", help="Map EasyGet quality to third-party video_quality")
    parser.add_argument("--title", default="", help="Accepted for EasyGet C# runner compatibility; currently ignored")
    parser.add_argument("--downloader-root", default="", help="Path to douyin-downloader-promax")
    parser.add_argument("--python", default="", help="Python executable used for the third-party runner; defaults to the downloader venv when present")
    parser.add_argument("--timeout", type=int, default=0, help="Downloader timeout in seconds; 0 disables timeout")
    parser.add_argument("--dry-run", action="store_true", help="Emit planned config/command without downloading")
    parser.add_argument("--emit-sample", action="store_true", help="Emit deterministic sample JSONL and create a sample file")
    parser.add_argument("--self-test-imports", action="store_true", help="Verify phase-one downloader imports in the current runtime")
    parser.add_argument("--keep-temp-config", action="store_true", help="Keep last config under output-dir state folder for debugging")
    parser.add_argument(
        "--runner-mode",
        choices=("auto", "subprocess", "in-process"),
        default="auto",
        help="Downloader invocation mode; auto uses the downloader Python environment for dependency isolation",
    )
    parser.add_argument("--output-format", choices=("jsonl", "json"), default="jsonl")
    parser.set_defaults(group_by_mode=True)
    args = parser.parse_args(argv)
    args.url = (args.url or "").strip()
    if args.search is not None:
        args.search = args.search.strip()
    if args.hot_board is not None and args.search is not None:
        parser.error("--hot-board and --search cannot be used together")
    if args.search is not None and not args.search:
        parser.error("--search keyword cannot be empty")
    if not args.url and not (is_discovery_request(args) or args.self_test_imports):
        parser.error("--url is required unless --hot-board or --search is used")
    for key, minimum in (("hot_board", 0), ("search_max", 1), ("limit", 0), ("thread", 1), ("max_comments", 0)):
        value = getattr(args, key)
        if value is not None and value < minimum:
            parser.error(f"--{key.replace('_', '-')} must be >= {minimum}")
    if args.comment_page_size < 1 or args.comment_page_size > 20:
        parser.error("--comment-page-size must be between 1 and 20")
    return args


def raw_cookie_argument_requested(argv: Sequence[str]) -> bool:
    return any(arg == "--cookie" or arg.startswith("--cookie=") for arg in argv)


def preparse_output_format(argv: Sequence[str]) -> str:
    for index, arg in enumerate(argv):
        if arg == "--output-format=json":
            return "json"
        if arg == "--output-format" and index + 1 < len(argv) and argv[index + 1] == "json":
            return "json"
    return "jsonl"


def main(argv: Optional[Sequence[str]] = None) -> int:
    try:
        raw_argv = list(sys.argv[1:] if argv is None else argv)
        if raw_cookie_argument_requested(raw_argv):
            write_events(
                [make_failed_event(RAW_COOKIE_CLI_ERROR, details={"step": "parse_arguments"})],
                preparse_output_format(raw_argv),
            )
            return 2

        args = parse_args(raw_argv)
        if getattr(args, "cookie", ""):
            resolve_cookie_source(args)
        if explicit_secure_cookie_source_requested(args) and (args.emit_sample or args.self_test_imports):
            resolve_cookie_source(args)
        if args.emit_sample:
            events, exit_code = emit_sample(args), 0
        elif args.self_test_imports:
            events, exit_code = self_test_imports(args)
        elif args.dry_run:
            events, exit_code = dry_run(args), 0
        else:
            events, exit_code = run_real(args)
        write_events(events, args.output_format)
        return exit_code
    except (CookieSourceError, TemplateValidationError) as exc:
        step = "resolve_cookie_source" if isinstance(exc, CookieSourceError) else "parse_arguments"
        write_events([make_failed_event(str(exc), details={"step": step})], args.output_format)
        return 2
    except Exception as exc:
        fallback = make_failed_event(str(exc), details={"step": "sidecar_exception"})
        print(json.dumps(fallback, ensure_ascii=True), flush=True)
        return 1
    except KeyboardInterrupt:
        fallback = make_failed_event("cancelled by user", event_name="cancelled")
        print(json.dumps(fallback, ensure_ascii=True), flush=True)
        return 130


if __name__ == "__main__":
    raise SystemExit(main())
