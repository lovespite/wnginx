"""Windows integration suite. Uses disposable data and briefly enables remote admin on a random port."""
import base64
from datetime import date
import hashlib
import http.client
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
from pathlib import Path
import re
import socket
import subprocess
import sys
import tempfile
import threading
import time
import xml.etree.ElementTree as ET

from static_checks import check_static
from process_checks import check_processes
from package_checks import check_packages
from dashboard_checks import check_dashboard, PNG_URL
from identity_checks import check_identity, check_unconfigured_login
from api_key_checks import check_api_keys
from maintenance_checks import check_maintenance
from news_checks import check_news, read_news
from web_checks import stage_install, check_web_assets

EXE = (Path(sys.argv[1]) if len(sys.argv) > 1 else
       Path(__file__).resolve().parents[1] / "artifacts/win-x64/Wnginx.exe").resolve()
LOCAL = "127.0.0.1"


class Backend(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def do_GET(self):
        if self.path == "/socket":
            key = self.headers["Sec-WebSocket-Key"]
            accept = hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()
            self.send_response(101)
            self.send_header("Upgrade", "websocket")
            self.send_header("Connection", "Upgrade")
            self.send_header("Sec-WebSocket-Accept", base64.b64encode(accept).decode())
            self.end_headers()
            self.wfile.write(b"\x81\x05hello\x88\x00")
            self.close_connection = True
            return
        redirects = {
            "/go": "/login?x=1#top",
            "/internal": f"http://localhost:{self.server.server_port}/login",
            "/prefixed": "/node2/login",
            "/external": "https://example.org/auth",
            "/network": "//example.org/auth",
            "/relative": "login",
        }
        if self.path in redirects:
            self.send_response(302)
            self.send_header("Location", redirects[self.path])
            self.send_header("Set-Cookie", "session=abc; Path=/; HttpOnly")
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        data = json.dumps({
            "path": self.path, "method": self.command,
            "body": self.rfile.read(int(self.headers.get("Content-Length", "0"))).decode(),
            "headers": {k.lower(): v for k, v in self.headers.items()},
            "headerValues": {k.lower(): self.headers.get_all(k) for k in self.headers},
        }).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    do_POST = do_GET


def call(port, method, path, headers=None, body=None, *, host=LOCAL):
    conn = http.client.HTTPConnection(host, port, timeout=15)
    try:
        conn.request(method, path, body=body, headers=headers or {})
        response = conn.getresponse()
        return response.status, response.headers, response.read()
    finally:
        conn.close()


def check_socket(port):
    with socket.create_connection((LOCAL, port), timeout=6) as sock:
        sock.sendall((
            f"GET /node2/socket HTTP/1.1\r\nHost: {LOCAL}:{port}\r\n"
            "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\n"
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"
        ).encode())
        with sock.makefile("rb") as reader:
            status = reader.readline()
            assert b" 101 " in status, status
            while reader.readline() not in (b"\r\n", b""):
                pass
            assert reader.read(7) == b"\x81\x05hello"


def suite(folder: Path, upstream: int):
    with socket.socket() as a, socket.socket() as b:
        a.bind((LOCAL, 0))
        b.bind((LOCAL, 0))
        public, panel = a.getsockname()[1], b.getsockname()[1]

    exe = stage_install(EXE, folder / "install")
    cli = [str(exe), "--data", str(folder / "data & 配置")]
    news = folder / "News & 资讯"
    env_news = folder / "env-news"
    env_news.mkdir()
    (env_news / "env.html").write_bytes(b"<h1>Environment</h1>")
    xml = subprocess.check_output([*cli, "--news-dir", str(news), "--show-task"]).decode("utf-8-sig")
    task = ET.fromstring(xml)
    assert task.findtext(".//{*}LogonType") == "InteractiveToken"
    assert task.findtext(".//{*}RunLevel") == "LeastPrivilege"
    assert task.findtext(".//{*}LogonTrigger/{*}UserId") == task.findtext(".//{*}Principal/{*}UserId")
    assert cli[-1] in task.findtext(".//{*}Arguments")
    assert f'--news-dir "{news}"' in task.findtext(".//{*}Arguments")
    print("PASS current-user task XML (no task installed)")

    def run(*extra, remote_admin=None, news_env=None, ldap_domain=None):
        env = os.environ.copy()
        env.pop("WNGINX_ALLOW_REMOTE_ADMIN", None)
        env.pop("WNGINX_NEWS_DIR", None)
        env.pop("WNGINX_LDAP_DOMAIN", None)
        if ldap_domain is not None:
            env["WNGINX_LDAP_DOMAIN"] = ldap_domain
        if news_env is not None:
            env["WNGINX_NEWS_DIR"] = str(news_env)
        if remote_admin is not None:
            env["WNGINX_ALLOW_REMOTE_ADMIN"] = remote_admin
        process = subprocess.Popen([*cli, *extra], env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                   creationflags=subprocess.CREATE_NO_WINDOW, encoding="utf-8", errors="replace")
        lines = []
        ready = threading.Event()

        def drain():
            for line in process.stdout:
                if not ready.is_set():
                    lines.append(line)
                if "Wnginx ready." in line:
                    ready.set()

        reader = threading.Thread(target=drain, daemon=True)
        reader.start()
        for _ in range(150):
            if ready.wait(.1):
                return process, "".join(lines)
            if process.poll() is not None:
                break
        process.kill()
        process.wait()
        raise RuntimeError([s for s in lines if "Basic Auth" not in s])

    def stop(process):
        try:
            subprocess.run([*cli, "--stop"], check=True, timeout=10)
            assert process.wait(timeout=12) == 0
        finally:
            if process.poll() is None:
                process.kill()
                process.wait()

    def request(method, path, headers=None, body=None):
        return call(public, method, path, headers, body)

    def panel_request(method, path, authenticated=True):
        return call(panel, method, path, auth if authenticated else None)

    def admin(method, path, body=None, expected=200):
        data = json.dumps(body).encode() if body is not None else None
        status, _, result = call(panel, method, path, auth, data)
        assert status == expected, (path, expected, status, result[:500])
        return json.loads(result)

    process, start = run("--listen", f"{LOCAL}:{public}", "--admin-port", str(panel),
                         "--news-dir", str(news), news_env=env_news)
    try:
        password = re.search(r"admin / ([0-9a-f]+)", start)[1]
        auth = {
            "Authorization": "Basic " + base64.b64encode(("admin:" + password).encode()).decode(),
            "Content-Type": "application/json", "X-Wnginx": "1"
        }
        assert call(panel, "GET", "/")[0] == 401
        assert call(panel, "GET", "/api/state", {"Authorization": "Basic eDp5"})[0] == 401
        assert call(panel, "GET", "/", {**auth, "Host": f"invalid.local:{panel}"})[0] == 403
        assert call(panel, "POST", "/api/services", {**auth, "X-Wnginx": ""}, b"{}")[0] == 403
        assert call(panel, "POST", "/api/services", {**auth, "Origin": f"http://{LOCAL}:{public}"}, b"{}")[0] == 403
        check_web_assets(exe.parent, call, public, panel, auth)
        assert request("GET", "/api/state")[0] == 404
        assert admin("GET", "/api/state")["allowRemoteAdmin"] is False
        assert admin("GET", "/api/state")["services"] == []
        print("PASS panel Basic Auth, host/origin controls and separate listeners")
        assert request("GET", "/api/news")[0] == 404
        assert call(panel, "GET", "/api/news")[0] == 401
        assert call(panel, "POST", "/api/news/upload", {**auth, "X-Wnginx": ""}, b"{}")[0] == 403
        assert call(panel, "POST", "/api/news/delete", {**auth, "Origin": f"http://{LOCAL}:{public}"}, b"{}")[0] == 403
        check_news(news, request, admin)
        check_unconfigured_login(request)
        check_dashboard(folder, admin, request, upstream, public, panel, panel_request)
        print("PASS application dashboard, metadata isolation, availability and 307 direct routes")
        check_static(folder, admin, request)
        print("PASS static files, range, SPA and path constraints")
        check_packages(Path(cli[-1]), admin, request, call, panel, auth)
        check_processes(folder, admin, request)

        config = {"kind": "proxy", "name": "One", "prefix": "/node2", "port": upstream, "tags": ["开发", "Dev Tools"]}
        admin("POST", "/api/services", config)
        for bad in (config, dict(config, prefix="/x/"), dict(config, prefix="/x", port=panel),
                    dict(config, prefix="/a/../b"), dict(config, prefix="/x", port=public)):
            admin("POST", "/api/services", bad, expected=400)
        for path in ("/node20", "/Node2/", "/node", "/app.js"):
            assert request("GET", path)[0] == 404, path
        for path in ("/node2/../x", "/node2/%2E./x", "/node2//x", "/node2/a%2fb", "/node2/%5c"):
            assert request("GET", path)[0] == 400, path
        status, headers, _ = request("POST", "/node2?q=hi")
        assert status == 308 and headers["Location"] == "/node2/?q=hi"
        assert json.loads(request("GET", "/node2/")[2])["path"] == "/"
        part = "/api/user?q=a+b&q=%23&x=%2F"
        status, _, body = request("POST", "/node2" + part, {
            "X-Forwarded-Prefix": "/wrong", "X-Forwarded-For": "wrong", "Forwarded": "for=wrong"
        }, b"hello world")
        assert status == 200, (status, body)
        result = json.loads(body)
        assert result["path"] == part and result["method"] == "POST" and result["body"] == "hello world", result
        headers = result["headers"]
        assert headers["x-forwarded-prefix"] == "/node2" and headers["x-forwarded-for"] == LOCAL
        assert headers["x-forwarded-host"] == f"{LOCAL}:{public}" and "forwarded" not in headers
        assert headers["host"] == f"{LOCAL}:{upstream}"
        for path in ("/api/%E4%B8%AD%E6%96%87/%23%3F", "/a%20b", "/100%25"):
            assert json.loads(request("GET", "/node2" + path)[2])["path"] == path
        for path, expected in (("go", "/node2/login?x=1#top"), ("internal", "/node2/login"),
                               ("external", "https://example.org/auth"), ("prefixed", "/node2/login"),
                               ("network", "//example.org/auth"), ("relative", "login")):
            status, headers, _ = request("GET", "/node2/" + path)
            assert status == 302 and headers["Location"] == expected, (path, headers)
            assert headers["Set-Cookie"] == "session=abc; Path=/; HttpOnly"
        check_socket(public)
        print("PASS path boundaries, suffix/query/body, forwarding headers, redirects, cookies, WebSocket")

        admin("POST", "/api/services", dict(config, prefix="/node2/sub"))
        assert json.loads(request("GET", "/node2/sub/hello")[2])["path"] == "/hello"
        first, second = [row["config"] for row in admin("GET", "/api/state")["services"]]
        admin("POST", "/api/services", dict(first, redirectSlash=False, rewriteLocation=False))
        status, _, body = request("POST", "/node2?q=hi", body=b"direct post")
        assert status == 200 and json.loads(body)["path"] == "/?q=hi"
        assert json.loads(body)["body"] == "direct post"
        assert request("GET", "/node2/go")[1]["Location"] == "/login?x=1#top"
        admin("POST", "/api/services", dict(first, stripPrefix=False, redirectSlash=False))
        assert json.loads(request("GET", "/node2")[2])["path"] == "/node2"
        data = json.loads(request("GET", "/node2/hello")[2])
        assert data["path"] == "/node2/hello" and "x-forwarded-prefix" not in data["headers"]
        admin("POST", f"/api/services/{second['id']}/stop", {})
        assert request("GET", "/node2/sub/hello")[0] == 503
        admin("POST", "/api/services", dict(config, prefix="/else", autoStart=False))
        assert request("GET", "/else")[0] == 503
        subprocess.run([*cli, "--login"], check=True, timeout=10)
        for _ in range(40):
            if request("GET", "/node2/sub/hello")[0] == 200:
                break
            time.sleep(.05)
        else:
            raise AssertionError("reload event")
        assert request("GET", "/else")[0] == 503
        print("PASS longest prefix, preserve mode, disabled child, login reload")
        cards = json.loads(request("GET", "/_wnginx/apps.json")[2])
        assert request("POST", cards[0]["clickUrl"], headers={"X-Wnginx-Click": "1"})[0] == 204
        assert request("GET", cards[0]["href"])[0] == 200
        saved_cards = json.loads(request("GET", "/_wnginx/apps.json")[2])
        assert all(c["tags"] == ["开发", "Dev Tools"] for c in saved_cards)
        assert saved_cards[0]["clicks"] > 0 and saved_cards[0]["visits"] > 0
        saved_notice = admin("POST", "/api/notice", {"enabled": True, "title": "服务通知",
            "html": '<p><b>Hello</b>&nbsp;中文<br/><a href="https://example.org/a?x=1&amp;y=2">Link</a></p>'})
        saved_popup = admin("POST", "/api/notice/popup", dict(saved_notice, title="首次打开提示"))
        for html in ("<p> </p>", '<img src="failed"/>', '<a href="javascript:alert(1)">link</a>',
                     '<a href="data:text/html,abc">link</a>', '<p style="color:red">red</p>'):
            admin("POST", "/api/notice", dict(saved_notice, html=html), expected=400)
    finally:
        stop(process)

    check_identity(folder, run, stop, admin, request, upstream)
    check_api_keys(Path(cli[-1]), run, stop, admin, request, upstream, call, panel, auth)
    check_maintenance(run, stop, admin, request, upstream)

    # A second loopback address exercises the wildcard listener without sending credentials off-machine.
    other = "127.0.0.2"
    # An unset domain and a machine-local login domain both disable LDAP-only upgrades.
    machine = os.environ.get("COMPUTERNAME") or socket.gethostname().split(".")[0][:15]
    for value, domain in (("1", None), ("TrUe", machine)):
        process, _ = run(remote_admin=value, ldap_domain=domain)
        try:
            assert read_news(request) == []
            assert call(panel, "GET", "/", host=other)[0] == 401
            status, _, body = call(panel, "GET", "/api/state", auth, host=other)
            assert status == 200 and json.loads(body)["allowRemoteAdmin"] is True
            assert call(panel, "GET", "/api/update", host=other)[0] == 401
            status, _, raw = call(panel, "GET", "/api/update", auth, host=other)
            assert status == 200 and json.loads(raw)["available"] is False
            assert call(panel, "GET", "/api/update/key?id=" + "a" * 32, auth, host=other)[0] == 503
            if domain:
                assert request("GET", "/_wnginx/auth/key")[0] == 200
            for path in ("/api/update/inspect", "/api/update/apply"):
                assert call(panel, "POST", path, auth, b"{}", host=other)[0] == 503
                assert call(panel, "POST", path, {**auth, "X-Wnginx": ""}, b"{}", host=other)[0] == 403
            assert admin("GET", "/api/state")["listen"] == f"http://{LOCAL}:{public}"
            for host in (f"invalid.local:{panel}", f"192.0.2.1:{panel}", f"{other}:{public}"):
                assert call(panel, "GET", "/", {**auth, "Host": host}, host=other)[0] == 403
            headers = {**auth, "Origin": f"http://{other}:{panel}"}
            data = json.dumps(saved_notice).encode()
            assert call(panel, "POST", "/api/notice", headers, data, host=other)[0] == 200
            for bad in ({"Origin": f"http://{LOCAL}:{panel}"}, {"X-Wnginx": ""}):
                assert call(panel, "POST", "/api/notice", {**headers, **bad}, data, host=other)[0] == 403
        finally:
            stop(process)

    process, start = run("--login", news_env=env_news)
    try:
        assert Path(admin("GET", "/api/news")["directory"]) == env_news
        assert read_news(request) == [{"title": "env", "href": "/_wnginx/news/env.html"}]
        assert request("GET", "/_wnginx/news/env.html")[2] == b"<h1>Environment</h1>"
        assert "Basic Auth" not in start
        assert admin("GET", "/api/state")["allowRemoteAdmin"] is False
        assert call(panel, "GET", "/", {**auth, "Host": f"{other}:{panel}"})[0] == 403
        with socket.socket() as probe:
            probe.settimeout(1)
            assert probe.connect_ex((other, panel)) != 0, "remote listener remained open after restart"
        print("PASS opt-in remote admin, authentication, disabled updates without a domain and local-only restart")
        assert len(admin("GET", "/api/state")["services"]) == 3
        assert json.loads(request("GET", "/_wnginx/apps.json")[2]) == saved_cards
        assert json.loads(request("GET", "/_wnginx/notice.json")[2]) == saved_notice
        assert json.loads(request("GET", "/_wnginx/popup.json")[2]) == saved_popup
        print("PASS persisted visits, clicks, rich text, popup publication ID and rejection of unsafe markup")
        assert request("GET", "/node2/sub/hello")[0] == 200
        assert request("GET", "/else")[0] == 503
        print("PASS persisted settings, credentials and selected startup services")
    finally:
        stop(process)

    # Exercise the calendar boundary on our isolated test data without changing the system clock.
    traffic_path = Path(cli[-1]) / "traffic.json"
    traffic = json.loads(traffic_path.read_bytes())
    day = date.today().toordinal() - 1  # .NET DateOnly.DayNumber starts at zero.
    traffic["services"][first["id"]] = {"clicks": 100, "visits": 200, "days": {str(day - 7): 200}}
    traffic["services"][second["id"]] = {"clicks": 1, "visits": 3, "days": {str(day - 6): 2, str(day): 1}}
    traffic_path.write_text(json.dumps(traffic), encoding="utf-8")
    process, _ = run(remote_admin="invalid")
    try:
        assert admin("GET", "/api/state")["allowRemoteAdmin"] is False
        default_news = Path(cli[-1]) / "news"
        admin("POST", "/api/news/upload", {"name": "hello.html", "html": "<p>Hello</p>"})
        assert (default_news / "hello.html").read_bytes() == b"<p>Hello</p>"
        assert read_news(request) == [{"title": "hello", "href": "/_wnginx/news/hello.html"}]
        print("PASS News! defaults to the data directory's news folder")
        recent, past = json.loads(request("GET", "/_wnginx/apps.json")[2])
        assert recent["heat"] == 3 and past["heat"] == 0 and past["visits"] == 200
        assert recent["href"] == "/node2/sub/" and past["href"] == "/node2"
        print("PASS seven-day ranking excludes older visits and preserves lifetime counts")
    finally:
        stop(process)

    # Simulate a pre-gallery installation, including both missing and empty artwork.
    services_path = Path(cli[-1]) / "services.json"
    legacy = json.loads(services_path.read_bytes())
    legacy[0].pop("cardIllustration")
    legacy[0].pop("tags")
    legacy[1]["cardIllustration"] = ""
    legacy[2]["cardIllustration"] = "aurora"
    legacy.append(dict(legacy[2], id="a" * 32, prefix="/custom", cardIcon=PNG_URL, cardIllustration=PNG_URL))
    original = json.dumps(legacy).encode()
    services_path.write_bytes(original)

    # Simulate an installation in which the image directory cannot be created.
    # The old JSON must remain usable after correcting the filesystem problem.
    blocked = folder / "blocked"
    blocked.mkdir()
    (blocked / "services.json").write_bytes(original)
    (blocked / "card-images").write_bytes(b"occupied")
    failed = subprocess.run([str(exe), "--data", str(blocked), "--listen", f"{LOCAL}:{public}",
                             "--admin-port", str(panel)], capture_output=True, timeout=15,
                            creationflags=subprocess.CREATE_NO_WINDOW)
    assert failed.returncode == 1
    assert (blocked / "services.json").read_bytes() == original
    assert (blocked / "card-images").read_bytes() == b"occupied"
    assert next(blocked.glob("services.json.*.bak")).read_bytes() == original
    print("PASS failure to store images leaves the legacy configuration and backup intact")

    process, _ = run()
    try:
        backup, = services_path.parent.glob("services.json.*.bak")
        assert backup.read_bytes() == original
        migrated = json.loads(services_path.read_bytes())
        bindings = [s["cardIllustration"] for s in migrated]
        assert migrated[0]["tags"] == [] and migrated[1]["tags"] == ["开发", "Dev Tools"]
        assert all(bindings) and len(set(bindings)) == 4
        assert bindings[2] == "aurora" and bindings[3] == migrated[3]["cardIcon"]
        assert bindings[3].startswith("/_wnginx/image/") and b"data:image/" not in services_path.read_bytes()
        assert panel_request("GET", bindings[3])[2] == base64.b64decode(PNG_URL.split(",")[1])
        assert request("GET", bindings[3])[0] == 404
        assert [s["config"]["cardIllustration"] for s in admin("GET", "/api/state")["services"]] == bindings
    finally:
        stop(process)
    process, _ = run()
    try:
        assert json.loads(services_path.read_bytes()) == migrated
        assert list(services_path.parent.glob("services.json.*.bak")) == [backup]
        assert panel_request("GET", bindings[3])[0] == 200
        assert [s["config"]["cardIllustration"] for s in admin("GET", "/api/state")["services"]] == bindings
        print("PASS exact legacy backup, inline image migration, preset preservation and stable restart")
    finally:
        stop(process)


if __name__ == "__main__":
    assert os.name == "nt" and EXE.is_file(), "Publish Wnginx.exe on Windows first."
    with tempfile.TemporaryDirectory() as workdir, ThreadingHTTPServer((LOCAL, 0), Backend) as backend:
        threading.Thread(target=backend.serve_forever, daemon=True).start()
        try:
            suite(Path(workdir), backend.server_port)
        finally:
            backend.shutdown()
