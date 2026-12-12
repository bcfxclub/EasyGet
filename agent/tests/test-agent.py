"""Offline acceptance tests for the standalone Agent (Python 3.10+, yt-dlp and ffmpeg).

Run python agent/tests/test-agent.py after publishing agent/runtime or building
EasyGet.Agent.Cli in Release. EASYGET_AGENT_EXE can select another standalone build.
"""
from concurrent.futures import ThreadPoolExecutor
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

AGENT = Path(__file__).resolve().parents[1]
SCRIPT = Path("skills/easyget-download/scripts/easyget.py")
EXE = "easyget-agent.exe"
DEVELOPMENT = Path("src/EasyGet.Agent.Cli/bin/Release/net8.0-windows")
sys.dont_write_bytecode = True
sys.path.insert(0, str((AGENT / SCRIPT).parent))
import easyget


class IsolatedAgent(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="easyget-smoke-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.output = str(self.root / "下载 100%")
        self.home = self.root / "临时配置"
        self.home.mkdir()
        # Disable session reuse in the profile as well, so the Agent need not read desktop login policy.
        self.settings = b'{"maxConcurrentDownloads":1,"smartCookieEnabled":false,"agentUseLocalSessions":false}'
        (self.home / "config.json").write_bytes(self.settings)
        environment = patch.dict(os.environ, EASYGET_AGENT_HOME=str(self.home),
                                 NO_PROXY="localhost,127.0.0.1", PYTHONDONTWRITEBYTECODE="1")
        environment.start()
        self.addCleanup(environment.stop)
        os.environ.pop("EASYGET_EXE", None)

    def host(self):
        override = os.environ.get("EASYGET_AGENT_EXE")
        if override:
            path = Path(override)
        else:
            path = AGENT / "runtime" / EXE
            if not path.is_file():
                path = AGENT / DEVELOPMENT / EXE
        self.assertTrue(path.is_absolute() and path.is_file(),
                        "Publish agent/runtime, build EasyGet.Agent.Cli in Release or set EASYGET_AGENT_EXE")
        self.assertNotEqual("easyget.exe", path.name.lower(), "Use the standalone Agent, not the desktop executable")
        return path

    def invoke(self, command, request, expected_exit=0):
        payload = request if isinstance(request, bytes) else json.dumps(request, ensure_ascii=False).encode("utf-8")
        process = subprocess.run(command, input=payload, cwd=self.root, capture_output=True, timeout=60)
        self.assertNotIn(b"private-value", process.stdout + process.stderr)
        self.assertEqual(expected_exit, process.returncode)
        # A second JSON object or log line on stdout must fail the test.
        result = json.loads(process.stdout.decode("utf-8"))
        self.assertEqual(1, result["protocol"])
        self.assertIs(result["ok"], expected_exit == 0)
        return result

    def copy_script(self, folder="standalone"):
        script = self.root / folder / SCRIPT
        script.parent.mkdir(parents=True)
        shutil.copyfile(AGENT / SCRIPT, script)
        return [sys.executable, "-B", str(script), "json"]


class AgentProtocol(IsolatedAgent):
    def test_agent_reads_isolated_settings_without_writing_desktop_state(self):
        config = self.home / "config.json"
        request = {"command": "doctor", "anonymous": True}
        tools = self.invoke([self.host()], request)["tools"]
        self.assertEqual(1, tools["parallelism"])
        self.assertFalse(tools["smartCookie"])
        self.assertFalse(tools["agentUseLocalSessions"])
        self.assertEqual(self.settings, config.read_bytes())
        for name in ("config.backup.json", "queue-state.json", "history.db"):
            self.assertFalse((self.home / name).exists(), name)

    def test_relocated_runtime_accepts_utf8_json_without_desktop_or_flags(self):
        source = self.host()
        runtime = self.root / "standalone/runtime"
        runtime.mkdir(parents=True)
        host = runtime / EXE
        shutil.copyfile(source, host)
        # Copy build dependencies only. Never copy local settings, logs or credentials.
        for pattern in ("*.dll", "easyget-agent.deps.json", "easyget-agent.runtimeconfig.json",
                        "runtimes/*/native/*.dll"):
            for dependency in source.parent.glob(pattern):
                if dependency.name.lower() in {"easyget.dll", "presentationcore.dll", "presentationframework.dll"}:
                    continue
                target = runtime / dependency.relative_to(source.parent)
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(dependency, target)
        manifest = runtime / "easyget-agent.runtimeconfig.json"
        if manifest.exists():
            self.assertNotIn("Microsoft.WindowsDesktop.App", manifest.read_text(encoding="utf-8"))
        cli = self.copy_script()
        os.environ.pop("EASYGET_AGENT_EXE", None)
        request = {"command": "inspect", "anonymous": True,
                   "urls": ["http://127.0.0.1/示例文件.txt?signature=private-value"]}
        reply = self.invoke([host], request)
        self.assertEqual("示例文件", reply["items"][0]["title"])
        self.assertEqual("anonymous", reply["items"][0]["access"])
        self.assertEqual(reply, self.invoke([host, "json"], request))
        self.assertEqual(reply, self.invoke(cli, request))
        os.environ["EASYGET_AGENT_EXE"] = str(host)
        self.assertEqual(reply, self.invoke(self.copy_script("detached"), request))

    def test_cli_rejects_malformed_or_unsupported_input_without_echo(self):
        for scenario, payload in {
            "malformed": b'{"command":',
            "multiple": b'{"command":"doctor","anonymous":true}\n{}',
            "unexpected_field": {"command": "doctor", "anonymous": True, "password": "private-value"},
        }.items():
            with self.subTest(scenario=scenario):
                reply = self.invoke([self.host()], payload, expected_exit=2)
                self.assertEqual("invalid_request", reply["error"]["code"])

    def test_missing_runtime_does_not_probe_desktop_or_ignore_an_invalid_override(self):
        cli = self.copy_script()
        os.environ.pop("EASYGET_AGENT_EXE", None)
        standalone = self.root / "standalone"
        for folder in (self.root, standalone):
            for location in ("", "bin/Release/net8.0-windows", "bin/Debug/net8.0-windows"):
                desktop = folder / location / "EasyGet.exe"
                desktop.parent.mkdir(parents=True, exist_ok=True)
                desktop.write_bytes(b"Not an executable")
        request = {"command": "plan", "anonymous": True, "urls": ["http://127.0.0.1/file.txt"]}
        missing = self.invoke(cli, request, expected_exit=1)
        self.assertEqual("host_missing", missing["error"]["code"])

        # A broken explicit path must not select either a bundled runtime or a legacy override.
        (standalone / "runtime").mkdir()
        (standalone / "runtime" / EXE).write_bytes(b"Not an executable")
        os.environ["EASYGET_AGENT_EXE"] = str(self.root / "absent" / EXE)
        os.environ["EASYGET_EXE"] = str(standalone / "EasyGet.exe")
        missing = self.invoke(cli, request, expected_exit=1)
        self.assertEqual("host_missing", missing["error"]["code"])


class Handler(SimpleHTTPRequestHandler):
    barrier = threading.Barrier(2)

    def log_message(self, *args):
        pass

    def do_GET(self):
        if self.path.startswith("/status/"):
            self.send_error(int(self.path.split("/")[-1].split(".")[0]))
            return
        if self.path == "/concurrent.txt":
            self.barrier.wait(10)
        if self.path == "/slow.txt":
            time.sleep(4)
            return
        super().do_GET()


class AgentSmoke(IsolatedAgent):
    def setUp(self):
        super().setUp()
        server = ThreadingHTTPServer(("127.0.0.1", 0), partial(Handler, directory=self.root))
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.base = f"http://127.0.0.1:{server.server_port}"

    def test_cli_reports_partial_success_with_nonzero_exit(self):
        data = "本机测试".encode("utf-8")
        (self.root / "样本.txt").write_bytes(data)
        reply = self.invoke([self.host()], {
            "command": "download", "anonymous": True, "outputDirectory": self.output,
            "urls": [self.base + "/样本.txt?signature=private-value", self.base + "/status/404.txt"],
            "timeoutSeconds": 15,
        }, expected_exit=1)
        good, bad = reply["items"]
        self.assertEqual("unavailable", bad["error"]["code"])
        self.assertEqual([], bad["files"])
        self.assertEqual(len(data), good["bytes"])
        saved = Path(good["files"][0])
        self.assertEqual(Path(self.output), saved.parent)
        self.assertEqual(data, saved.read_bytes())

    def test_partial_batch_and_no_token_echo(self):
        data = b"test-data" * 4096
        (self.root / "file.txt").write_bytes(data)
        url = self.base + "/file.txt?signature=private-value"
        status = [400, 401, 404, 410, 429]
        result = easyget.download([url, url] + [self.base + f"/status/{s}.txt" for s in status],
                                  anonymous=True, output_directory=self.output, timeout_seconds=30)
        self.assertFalse(result["ok"])
        self.assertNotIn("private-value", json.dumps(result))
        first, *failures = result["items"]
        self.assertEqual(data, Path(first["files"][0]).read_bytes())
        self.assertEqual([3, 4, 5, 6, 7], [item["index"] for item in failures])
        self.assertEqual(["invalid_link", "authentication_required", "unavailable",
                          "unavailable", "rate_limited"], [item["error"]["code"] for item in failures])
        self.assertEqual(1, len(list(Path(self.output).iterdir())))

    def test_concurrent_hosts_reserve_distinct_files(self):
        (self.root / "concurrent.txt").write_text("control")
        def run(_):
            return easyget.download(self.base + "/concurrent.txt", output_directory=self.output,
                                    anonymous=True, timeout_seconds=20)
        with ThreadPoolExecutor(2) as pool:
            replies = list(pool.map(run, range(2)))
        self.assertTrue(all(reply["ok"] for reply in replies), replies)
        files = {Path(reply["items"][0]["files"][0]) for reply in replies}
        self.assertEqual(2, len(files))
        self.assertTrue(all(file.read_text() == "control" for file in files))

    def test_timeout_stops_transfer(self):
        result = easyget.download(self.base + "/slow.txt", output_directory=self.output,
                                  anonymous=True, timeout_seconds=1)
        self.assertEqual("timeout", result["items"][0]["error"]["code"])
        self.assertFalse(list(Path(self.output).iterdir()))

    def test_real_download_and_remux(self):
        ffmpeg = shutil.which("ffmpeg")
        self.assertIsNotNone(ffmpeg, "ffmpeg is required on PATH to generate local test media")
        status = easyget.doctor()
        self.assertTrue(status.get("tools", {}).get("ready"), status)
        video = self.root / "sample.mp4"
        subprocess.run([ffmpeg, "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24",
                        "-f", "lavfi", "-i", "sine=f=880", "-t", "2", "-c:v", "libx264", "-g", "24",
                        "-c:a", "aac", str(video)], check=True)
        subprocess.run([ffmpeg, "-v", "error", "-i", str(video), "-c", "copy", "-f", "hls",
                        "-hls_time", "1", "stream.m3u8"], cwd=self.root, check=True)
        url = self.base + "/sample.mp4"
        info = easyget.inspect(url, anonymous=True)
        self.assertTrue(info["ok"], info)
        result = easyget.download([url, self.base + "/stream.m3u8"], output_directory=self.output,
                                  anonymous=True, format="mp4", timeout_seconds=90)
        self.assertTrue(result["ok"], result)
        audio = easyget.download(url, output_directory=self.output, anonymous=True, format="mp3",
                                 timeout_seconds=90)
        self.assertTrue(audio["ok"], audio)
        for item, suffix in zip(result["items"] + audio["items"], [".mp4", ".mp4", ".mp3"], strict=True):
            file = Path(item["files"][0])
            self.assertEqual(suffix, file.suffix)
            self.assertGreater(item["bytes"], 0)
            self.assertEqual(file.stat().st_size, item["bytes"])
            subprocess.run([ffmpeg, "-v", "error", "-xerror", "-i", str(file), "-f", "null", "-"], check=True)


if __name__ == "__main__":
    unittest.main(verbosity=2)
