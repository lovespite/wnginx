"""Windows self-upgrade integration tests for the isolated builds from run_update_checks.py.

Only use ZIP fixtures built with the offline authenticator. Both server instances run
in temporary directories. The panel briefly listens on all adapters, and all clients
connect via loopback. Node.js encrypts the fixture credentials with Web Crypto.
"""
import base64
from datetime import datetime
import hashlib
import http.client
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import tempfile
import time
import zipfile

from package_checks import archive
from process_checks import PYTHON_SITE
from smoke import LOCAL, call

OTHER = "127.0.0.2"
DOMAIN = "WNGINX.TEST"
USER = "tester"
PASSWORD = "fixture-pass"
OPERATOR = DOMAIN + "\\" + USER
APPLY = "/api/update/apply"
KEY = "/api/update/key?id="


def encrypted(key, password=PASSWORD):
    """Use the same challenge and RSA-OAEP payload format as Dashboard/credentials.js."""
    script = r"""
const { subtle } = require("node:crypto").webcrypto;
const { publicKey, challenge, userName, password } = JSON.parse(require("node:fs").readFileSync(0, "utf8"));
(async () => {
    const key = await subtle.importKey("spki", Buffer.from(publicKey, "base64"),
        {name:"RSA-OAEP", hash:"SHA-256"}, false, ["encrypt"]);
    const clear = Buffer.from(JSON.stringify({challenge, userName, password}));
    const cipher = await subtle.encrypt({name:"RSA-OAEP"}, key, clear);
    process.stdout.write(Buffer.from(cipher).toString("base64"));
})();
"""
    assert key["challenge"] and key["certificate"].startswith("-----BEGIN CERTIFICATE-----")
    payload = json.dumps(dict(key, userName=USER, password=password)).encode()
    return subprocess.check_output(["node", "-e", script], input=payload, timeout=10).decode()


def wait_until(check, timeout=15):
    deadline = time.monotonic() + timeout
    while True:
        try:
            result = check()
            if result:
                return result
        except (OSError, http.client.HTTPException) as error:
            result = error
        if time.monotonic() > deadline:
            raise AssertionError(("Timed out waiting for", check, result))
        time.sleep(.15)


def suite(root: Path, current: Path, newer: Path, bad_start: Path | None = None):
    # Never direct fixture credentials at a regular release or the user's configured domain.
    marker = current.parent / ".wnginx-test-fixture"
    if not marker.is_file() or marker.read_text(encoding="ascii").strip() != hashlib.sha256(current.read_bytes()).hexdigest():
        raise SystemExit("Use tests/run_update_checks.py to build isolated offline authentication fixtures.")
    install, data, news = root / "Wnginx 测试", root / "data & 配置", root / "新闻"
    manifest = "wnginx.update.json"
    with zipfile.ZipFile(current) as package:
        package.extractall(install)
        before = json.loads(package.read(manifest))["version"]
    with zipfile.ZipFile(newer) as package:
        metadata = json.loads(package.read(manifest))
        after = metadata["version"]
        new_css = package.read("Panel/app.css")
        new_exe = package.read("Wnginx.exe")
        contents = {name: package.read(name) for name in package.namelist()}
        damaged = archive({**contents, "Panel/app.js": b"bad"})
        wrong_protocol = archive({**contents, manifest: json.dumps(dict(metadata, protocol="1"))})
        del contents
    assert tuple(map(int, after.split("."))) > tuple(map(int, before.split(".")))
    exe = install / "Wnginx.exe"
    updater = install / "Wnginx.Updater.exe"
    css = install / "Panel/app.css"
    css.write_bytes(css.read_bytes() + b"\n/* previous local style */")
    unrelated = install / "local.txt"
    unrelated.write_bytes(b"local")
    data.mkdir()
    news.mkdir()
    (news / "news.html").write_bytes(b"news")
    credential = ("admin:" + secrets.token_hex(18)).encode()
    (data / "admin.sha256").write_bytes(hashlib.sha256(credential).digest())
    with socket.socket() as a, socket.socket() as b, socket.socket() as c:
        for sock in (a, b, c):
            sock.bind((LOCAL, 0))
        gateway, panel, child = (sock.getsockname()[1] for sock in (a, b, c))
    auth = {"Authorization": "Basic " + base64.b64encode(credential).decode(),
            "X-Wnginx": "1", "Content-Type": "application/json"}

    def api(path="/api/update", payload=None, *, expected=(200,), headers=None, host=LOCAL, port=panel):
        meta = {**auth, "Origin": f"http://{host}:{port}", **(headers or {})}
        if isinstance(payload, bytes):
            meta["Content-Type"] = "multipart/form-data; boundary=UpdateChecks"
            body = (b'--UpdateChecks\r\nContent-Disposition: form-data; name="file"; filename="release.zip"\r\n'
                    b'Content-Type: application/zip\r\n\r\n' + payload + b"\r\n--UpdateChecks--\r\n")
        else:
            body = None if payload is None else json.dumps(payload).encode()
        status, response, result = call(port, "GET" if body is None else "POST", path, meta, body, host=host)
        assert status in expected, (path, status, result[:500])
        if path.startswith(KEY) and status == 200:
            assert response["Cache-Control"] == "no-store"
        if status == 403:
            assert "WWW-Authenticate" not in response
        return json.loads(result) if result else None

    def inspect(host=LOCAL):
        report = api("/api/update/inspect", newer.read_bytes(), host=host)
        assert report["version"] == after and report["size"] == newer.stat().st_size, report
        return report["id"]

    def approval(ticket, host=LOCAL):
        return {"id": ticket, "encrypted": encrypted(api(KEY + ticket, host=host))}

    def apply(ticket, outcome, host=LOCAL):
        with socket.create_connection((host, panel), timeout=5) as probe:
            source_ip = probe.getsockname()[0]
        result = api(APPLY, approval(ticket, host), host=host, expected=(202,),
                     headers={"X-Forwarded-For": "192.0.2.7"})
        assert result == {"id": ticket}, result

        def completed():
            state = api(host=host)
            last = state.get("last")
            if last and last["id"] == ticket and last["state"] != "pending":
                assert last["state"] == outcome and last["message"], state
                assert last["operator"] == OPERATOR and last["clientIp"] == source_ip, state
                assert datetime.fromisoformat(last["time"].replace("Z", "+00:00")).tzinfo, state
                return state

        return wait_until(completed, timeout=90)

    cli = [str(exe), "--data", str(data)]
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("WNGINX_")}
    env["WNGINX_ALLOW_REMOTE_ADMIN"] = "1"
    process = subprocess.Popen([*cli, "--news-dir", str(news), "--listen", f"{LOCAL}:{gateway}",
                                "--admin-port", str(panel)], cwd=root, env=dict(env, WNGINX_LDAP_DOMAIN=DOMAIN),
                               creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        state = wait_until(api)
        assert state["version"] == before and state["available"], state
        assert call(panel, "GET", "/api/update")[0] == 401
        assert call(panel, "GET", "/api/update", host=OTHER)[0] == 401
        assert api(host=OTHER)["available"]
        assert call(gateway, "GET", "/api/update")[0] == 404
        for path, payload in (("/api/update/inspect", b"bad"), ("/api/update/apply", {})):
            api(path, payload, expected=(403,), headers={"X-Wnginx": ""})
            api(path, payload, expected=(403,), headers={"Origin": f"http://{LOCAL}:{gateway}"})
        for invalid in (b"bad", archive({"../escape": b"x"}), damaged, wrong_protocol, current.read_bytes()):
            api("/api/update/inspect", invalid, expected=(400, 409))
        api(KEY + secrets.token_hex(16), expected=(400, 404, 409))
        assert process.poll() is None
        print("PASS update authentication, gateway isolation, request guards, ZIP checks and version gate")

        # Both switches intentionally disagree with the saved automatic startup preferences.
        worker = root / "worker.py"
        worker.write_text(PYTHON_SITE, encoding="utf-8")
        api("/api/services", {"name": "Worker", "prefix": "/worker", "kind": "exe",
                              "entry": sys.executable, "arguments": [str(worker)], "port": child,
                              "autoStart": False, "environment": {"SITE_TAG": "update"}})
        api("/api/services", {"name": "Paused", "prefix": "/paused", "kind": "static",
                              "entry": str(news), "directoryBrowsing": True, "autoStart": True})
        rows = {s["config"]["prefix"]: s["config"]["id"] for s in api("/api/state")["services"]}
        api(f"/api/services/{rows['/worker']}/start", {})
        api(f"/api/services/{rows['/paused']}/stop", {})
        saved = {p: p.read_bytes() for p in (data / "admin.sha256", data / "settings.json",
                                             data / "services.json", updater, unrelated, news / "news.html")}

        def check_instance():
            assert all(path.read_bytes() == content for path, content in saved.items())
            assert Path(api("/api/news")["directory"]) == news
            assert call(gateway, "GET", "/_wnginx/news/news.html")[2] == b"news"
            assert call(gateway, "GET", "/paused/")[0] == 503

            def running():
                status, _, body = call(gateway, "GET", "/worker/")
                if status == 200:
                    return json.loads(body)["boot"]

            return wait_until(running)

        boot = check_instance()
        old_exe, old_css = exe.read_bytes(), css.read_bytes()
        # A real dashboard session from the offline fixture cannot authorize an upgrade.
        def dashboard_key():
            status, _, body = call(gateway, "GET", "/_wnginx/auth/key")
            assert status == 200
            return json.loads(body)

        def dashboard_login(cipher):
            return call(gateway, "POST", "/_wnginx/auth/login", {
                "Content-Type": "application/json", "X-Wnginx": "1",
            }, json.dumps({"encrypted": cipher, "remember": False}).encode())

        status, meta, _ = dashboard_login(encrypted(dashboard_key()))
        assert status == 200
        cookie = {"Cookie": meta["Set-Cookie"].split(";", 1)[0]}
        ticket = inspect(OTHER)
        assert call(panel, "GET", KEY + ticket, cookie, host=OTHER)[0] == 401
        api(APPLY, {"id": ticket}, headers=cookie, expected=(400,), host=OTHER)
        api(APPLY, {"id": ticket, "encrypted": encrypted(dashboard_key())}, expected=(400, 403))
        assert dashboard_login(approval(ticket)["encrypted"])[0] == 400

        # A failed password must consume the nonce even when a corrected ciphertext is supplied.
        key = api(KEY + ticket, host=OTHER)
        rejected = {"id": ticket, "encrypted": encrypted(key, "wrong")}
        api(APPLY, rejected, host=OTHER, expected=(403,))
        api(APPLY, rejected, host=OTHER, expected=(400,))
        api(APPLY, {"id": ticket, "encrypted": encrypted(key)}, host=OTHER, expected=(400,))
        api(APPLY, dict(approval(ticket), operator="forged"), expected=(400, 403))
        stale = approval(ticket)
        ticket = inspect()
        api(APPLY, dict(stale, id=ticket), expected=(400, 403))
        assert process.poll() is None and check_instance() == boot
        print("PASS domain confirmation, single-use and task-bound challenges, dashboard isolation and operator guards")

        ticket = inspect()
        request = approval(ticket)
        moved = updater.rename(install / "updater.offline")
        try:
            # The worker inside the incoming ZIP must never act as a fallback.
            api(APPLY, request, expected=(400, 404, 409))
        finally:
            moved.rename(updater)
        assert process.poll() is None and check_instance() == boot
        print("PASS unavailable installed updater keeps the current instance serving")

        ticket = inspect()
        stage = install / ".wnginx-update" / ticket / "stage" / "Panel" / "app.js"
        assert stage.is_file()
        stage.write_bytes(b"/* changed after inspection */")
        api(APPLY, approval(ticket), expected=(400, 409))
        assert process.poll() is None and check_instance() == boot
        print("PASS staged content is checked again before the old instance shuts down")

        # A different --data directory permits another instance, but both share the same binaries.
        ticket = inspect()
        with socket.socket() as a, socket.socket() as b:
            a.bind((LOCAL, 0))
            b.bind((LOCAL, 0))
            other_gateway, other_panel = a.getsockname()[1], b.getsockname()[1]
        other_data = root / "second instance"
        other_data.mkdir()
        (other_data / "admin.sha256").write_bytes(saved[data / "admin.sha256"])
        other_cli = [str(exe), "--data", str(other_data)]
        second = subprocess.Popen([*other_cli, "--listen", f"{LOCAL}:{other_gateway}",
                                   "--admin-port", str(other_panel)], cwd=root, env=env,
                                  creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            wait_until(lambda: call(other_panel, "GET", "/api/state")[0] == 401)
            disabled = api(host=OTHER, port=other_panel)
            assert not disabled["available"] and disabled["reason"], disabled
            for path, body in ((KEY + ticket, None), ("/api/update/inspect", b"invalid"),
                               (APPLY, {"id": ticket, "encrypted": "invalid"})):
                api(path, body, host=OTHER, port=other_panel, expected=(503,))
            api(APPLY, approval(ticket), expected=(400, 409))
            assert process.poll() is None and check_instance() == boot
            assert second.poll() is None and call(other_panel, "GET", "/api/state")[0] == 401
        finally:
            try:
                subprocess.run([*other_cli, "--stop"], capture_output=True, timeout=10)
                second.wait(timeout=15)
            finally:
                if second.poll() is None:
                    second.kill()
                    second.wait()
        print("PASS missing domain disables updates and shared installation gate keeps both instances running")

        ticket = inspect()
        # Windows permits reads but denies replacement of this open resource.
        with css.open("rb"):
            restored = apply(ticket, "rolledBack")
        assert process.wait(timeout=10) == 0
        assert restored["version"] == before and exe.read_bytes() == old_exe and css.read_bytes() == old_css
        restarted = check_instance()
        assert restarted != boot
        print("PASS independent updater rolls back a locked asset and restores manual run states")

        if bad_start:
            # The fixture has valid PE metadata but advertises a different version at runtime.
            # Keep the unchanged configuration open to rule out needless rewrites on rollback.
            ticket = api("/api/update/inspect", bad_start.read_bytes())["id"]
            with (data / "services.json").open("rb"):
                restored = apply(ticket, "rolledBack")
            assert restored["version"] == before and exe.read_bytes() == old_exe and css.read_bytes() == old_css
            assert check_instance() != restarted
            print("PASS new process failed readiness, original binary and configuration recovered")

        ticket = inspect(OTHER)
        upgraded = apply(ticket, "succeeded", host=OTHER)
        assert upgraded["version"] == after and exe.read_bytes() == new_exe and css.read_bytes() == new_css
        assert f"后端 v{after}" in call(panel, "GET", "/", auth)[2].decode()
        assert check_instance() != restarted
        backup = install / ".wnginx-update" / ticket / "backup"
        assert (backup / "Wnginx.exe").read_bytes() == old_exe
        assert (backup / "Panel/app.css").read_bytes() == old_css
        assert (data / "updates" / ticket / "services.json").read_bytes() == saved[data / "services.json"]
        history = (data / "updates/history.log").read_text(encoding="utf-8")
        success, = (line for line in history.splitlines() if "succeeded" in line)
        assert ticket in success and OPERATOR in success and upgraded["last"]["clientIp"] in success
        assert PASSWORD not in history and "forged" not in history and "192.0.2.7" not in history
        assert PASSWORD not in (data / "updates/last.json").read_text(encoding="utf-8")
        api(KEY + ticket, expected=(400, 404, 409))
        api("/api/update/inspect", current.read_bytes(), expected=(400, 409))
        print("PASS upgraded EXE and assets, preserved data, news path, credentials, updater and manual states")
    finally:
        # The replacement is no longer our direct child. Address only this test's data directory.
        try:
            if exe.is_file():
                subprocess.run([*cli, "--stop"], timeout=10, capture_output=True)
            process.wait(timeout=15)
            wait_until(lambda: not exe.exists() or release_exe(exe))
        finally:
            if process.poll() is None:
                process.kill()
                process.wait()


def release_exe(exe):
    # The named stop event returns before the last image mapping is released.
    exe.unlink()
    return True


if __name__ == "__main__":
    if os.name != "nt" or len(sys.argv) not in (3, 4):
        raise SystemExit("Windows: python tests/update_checks.py <installed.zip> <newer.zip> [bad-start.zip]")
    with tempfile.TemporaryDirectory() as folder:
        suite(Path(folder), *(Path(arg).resolve() for arg in sys.argv[1:]))
