"""Launch real child processes and test them over the public gateway."""

import json
from pathlib import Path
import shutil
import socket
import sys
from tempfile import TemporaryDirectory
import time
from urllib.request import urlopen

from maintenance_checks import maintenance_window


PYTHON_SITE = """
import json, os, sys, time
from http.server import BaseHTTPRequestHandler, HTTPServer

boot = time.time_ns()
class Site(BaseHTTPRequestHandler):
    def do_GET(self):
        data = dict(path=self.path, pid=os.getpid(), boot=boot, args=sys.argv[1:],
                    cwd=os.getcwd(), prefix=os.environ["WNGINX_PREFIX"], tag=os.environ["SITE_TAG"])
        body = json.dumps(data).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

print("site-stdout", flush=True)
print("site-stderr", file=sys.stderr, flush=True)
HTTPServer((os.environ["HOST"], int(os.environ["PORT"])), Site).serve_forever()
"""


JS_SITE = """
const http = require("node:http");
const boot = Date.now();
console.log("site-stdout");
console.error("site-stderr");
http.createServer((req, res) => {
    res.end(JSON.stringify({
        path: req.url, pid: process.pid, boot, args: process.argv.slice(2),
        cwd: process.cwd(), prefix: process.env.WNGINX_PREFIX, tag: process.env.SITE_TAG
    }));
}).listen(Number(process.env.PORT), process.env.HOST);
"""


def check_processes(workdir: Path, admin, request):
    def services():
        return admin("GET", "/api/state")["services"]

    used = {item["config"]["port"] for item in services()}

    def next_port():
        while True:
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
                if port not in used:
                    used.add(port)
                    return port

    with TemporaryDirectory(dir=workdir) as temp:
        folder = Path(temp).resolve()
        cwd = folder / "工作 目录"
        cwd.mkdir()
        py = folder / "test server.py"
        js = folder / "test server.cjs"
        py.write_text(PYTHON_SITE, encoding="utf-8")
        js.write_text(JS_SITE, encoding="utf-8")
        arguments = ["an argument", 'a"b', "中文", "&"]

        for kind in ("python", "exe", "node", "bun"):
            if kind in ("bun", "node") and not shutil.which(kind + ".exe"):
                print(f"SKIP {kind}: runtime unavailable on PATH")
                continue
            entry = {"python": py, "exe": sys.executable, "node": js, "bun": js}[kind]
            prefix = f"/worker/{kind}"
            path = "/api/user?q=one+two&arg=%23"
            admin("POST", "/api/services", {
                "name": f"Test {kind}", "kind": kind, "entry": str(entry),
                "prefix": prefix, "port": next_port(), "autoStart": True,
                "workingDirectory": str(cwd), "environment": {"SITE_TAG": kind},
                "arguments": [str(py), *arguments] if kind == "exe" else arguments,
            })
            service_id, = (item["config"]["id"] for item in services()
                           if item["config"]["prefix"] == prefix)
            endpoint = f"/api/services/{service_id}"

            def state():
                return next(item for item in services() if item["config"]["id"] == service_id)

            def logs():
                return "\n".join(admin("GET", endpoint + "/logs")["lines"])

            def ready():
                # Creation of the process precedes binding of its TCP listener.
                deadline = time.monotonic() + 10
                while True:
                    status, _, body = request("GET", prefix + path)
                    if status == 200:
                        break
                    if time.monotonic() >= deadline or state()["state"] != "running":
                        raise AssertionError((kind, status, body[:200], logs()))
                    time.sleep(0.1)
                response = json.loads(body)
                info = state()
                assert info["state"] == "running" and response["pid"] == info["pid"], info
                assert response["prefix"] == prefix and response["path"] == path, response
                assert response["args"] == arguments and response["tag"] == kind, response
                assert Path(response["cwd"]).samefile(cwd), response
                return response["boot"]

            try:
                initial = ready()
                config = state()["config"]
                admin("POST", "/api/services", dict(config, tags=["研发", kind, "研发"]))
                assert ready() == initial, "Tag changes must not restart the process"
                config = state()["config"]
                assert config["tags"] == ["研发", kind]
                admin("POST", "/api/services", dict(config, cardTitle="Site", cardDescription="updated",
                                                     cardIllustration="grid"))
                assert ready() == initial, "Card edits must not restart the process"
                cards = json.loads(request("GET", "/_wnginx/apps.json")[2])
                assert any(card["title"] == "Site" and card["href"] == prefix + "/"
                           and card["tags"] == ["研发", kind] for card in cards)
                if kind == "python":
                    admin("POST", endpoint + "/pause", maintenance_window())
                    assert request("GET", prefix, {"Accept": "text/html"})[0] == 503
                    assert state()["state"] == "running"
                    with urlopen(f"http://127.0.0.1:{config['port']}{path}", timeout=5) as upstream:
                        assert json.load(upstream)["boot"] == initial
                    admin("POST", endpoint + "/resume", {})
                    assert ready() == initial, "Pausing and resuming must not restart the process"
                    direct = dict(config, routeMode="redirect", arguments=["arg with space", "--test"],
                                  environment={"SITE_TAG": "new=value"})
                    admin("POST", "/api/services", direct)
                    code, headers, _ = request("GET", prefix + path)
                    assert code == 307
                    assert headers["Location"] == f"http://127.0.0.1:{config['port']}{path}"
                    for _ in range(60):
                        if json.loads(request("GET", "/_wnginx/apps.json")[2]):
                            break
                        time.sleep(.1)
                    with urlopen(headers["Location"], timeout=5) as upstream:
                        data = json.load(upstream)
                        assert data["prefix"] == "/" and data["args"] == direct["arguments"]
                        assert data["tag"] == "new=value" and data["boot"] != initial
                    admin("POST", "/api/services", config)
                    assert ready() != initial
                admin("POST", endpoint + "/restart", {})
                restarted = ready()
                assert restarted != initial, kind
                admin("POST", endpoint + "/stop", {})
                stopped = state()
                assert stopped["state"] == "stopped" and stopped["pid"] is None, stopped
                assert request("GET", prefix + path)[0] == 503, kind
                output = logs()
                assert "[stdout] site-stdout" in output and "[stderr] site-stderr" in output, output
                admin("POST", endpoint + "/start", {})
                assert ready() != restarted, kind
            finally:
                admin("POST", endpoint + "/delete", {})
            assert all(item["config"]["id"] != service_id for item in services())
            assert request("GET", prefix + path)[0] == 404, kind
            print(f"PASS {kind} process and gateway")
