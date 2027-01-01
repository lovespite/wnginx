"""ZIP deployment, managed files and rollback on a disposable Windows gateway."""
import base64
import hashlib
import io
import json
from pathlib import Path
import shutil
import stat
import tempfile
import time
from urllib.parse import quote
import zipfile

from dashboard_checks import PNG, PNG_URL
from maintenance_checks import maintenance_window
from process_checks import PYTHON_SITE


def archive(files, compression=zipfile.ZIP_DEFLATED):
    output = io.BytesIO()
    with zipfile.ZipFile(output, "w", compression) as package:
        for path, body in files.items():
            package.writestr(path, body)
    return output.getvalue()


def check_packages(data: Path, admin, request, call, panel, auth):
    def upload(files, config=None, *, kind="static", deploy=False, expected=200, headers=None, **flags):
        path = "/api/packages"
        fields = {key: str(value).lower() for key, value in flags.items()}
        if config is not None:
            fields["config"] = json.dumps(config)
        elif not deploy:
            path += "/inspect?kind=" + kind
        boundary = "WnginxPackageChecks"
        parts = [
            f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'.encode()
            for key, value in fields.items()
        ]
        parts.extend([
            (f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="app.zip"\r\n'
             'Content-Type: application/zip\r\n\r\n').encode(),
            files if isinstance(files, bytes) else archive(files),
            f"\r\n--{boundary}--\r\n".encode(),
        ])
        meta = {**auth, "Content-Type": "multipart/form-data; boundary=" + boundary, **(headers or {})}
        status, _, result = call(panel, "POST", path, meta, b"".join(parts))
        assert status == expected, (path, status, expected, result[:500])
        if expected == 403:
            return
        response = json.loads(result)
        if expected != 200:
            assert response["error"] and response["source"] and response["saved"] is False, response
        elif config is not None or deploy:
            assert response["ok"] and response["id"], response
        return response

    def counts(result, created=0, updated=0, skipped=0, removed=0):
        assert tuple(result[k] for k in ("created", "updated", "skipped", "removed")) == (
            created, updated, skipped, removed), result

    def state(service_id):
        return next(row for row in admin("GET", "/api/state")["services"] if row["config"]["id"] == service_id)

    static = {"name": "ZIP 静态", "prefix": "/zip-web", "kind": "static", "spa": True}
    home = {"index.htm": "home", "assets/main.js": "old", "old.txt": "preserve me"}
    upload(home, static, headers={"X-Wnginx": ""}, expected=403)
    upload(home, headers={"Origin": "http://example.invalid"}, expected=403)
    assert upload(home)["kind"] == "static"
    link = zipfile.ZipInfo("link")
    link.create_system = 3
    link.external_attr = (stat.S_IFLNK | 0o777) << 16
    for invalid in (b"not a zip", {}, {"dist/index.html": "nested"}, {"index.html/": ""},
                    {**home, link: "../settings.json"}, {**home, "INDEX.HTM": "duplicate"},
                    {**home, "assets": "file as parent"}):
        upload(invalid, static, expected=400)
    for bad in ("../outside.txt", r"..\outside.txt", "/root.txt", (data / "absolute.txt").as_posix(),
                "private.txt:stream", "CON.txt", "a./b.txt", "foo /bar.txt", "a/../b.txt"):
        # zipfile normalizes backslashes in ZipInfo on Windows. Keep the actual test name on disk.
        entry = zipfile.ZipInfo()
        entry.filename = bad
        error = upload({**home, entry: "unsafe"}, static, expected=400)
        assert error["source"] == bad, (bad, error)
    assert not any(row["config"]["prefix"] == static["prefix"] for row in admin("GET", "/api/state")["services"])

    # The file itself has a 50 MiB limit, independent of the multipart envelope.
    size = 50 * 1024 * 1024
    overhead = len(archive({"index.html": ""}, zipfile.ZIP_STORED))
    for extra, expected in ((0, 200), (1, 413)):
        payload = archive({"index.html": b"x" * (size - overhead + extra)}, zipfile.ZIP_STORED)
        assert len(payload) == size + extra
        upload(payload, expected=expected)
        del payload
    print("PASS ZIP validation, admin request guards and 50 MiB boundary")

    check_deploy_manifests(upload, admin, request, counts, state)

    deployed = upload(home, static)
    counts(deployed, created=3)
    service_id = deployed["id"]
    static["id"] = service_id
    root = data / "static" / service_id
    endpoint = f"/api/services/{service_id}"
    try:
        row = state(service_id)
        assert Path(row["packageRoot"]) == Path(row["config"]["entry"]) == root
        assert request("GET", "/zip-web/")[2] == b"home"
        assert request("GET", "/zip-web/deep/path", {"Accept": "text/html"})[2] == b"home"
        assert any(card["href"] == "/zip-web/" for card in json.loads(request("GET", "/_wnginx/apps.json")[2]))
        upload({"assets/only.js": "no index"}, static, expected=400)
        corrupt = archive({"index.htm": "CHECKSUM"}, zipfile.ZIP_STORED).replace(b"CHECKSUM", b"CORRUPT!")
        assert "index.htm" in upload(corrupt, static, expected=400)["source"]
        assert (root / "index.htm").read_bytes() == b"home"

        counts(upload({"index.htm": "updated", "new.txt": "new"}, static), created=1, updated=1)
        assert (root / "old.txt").is_file() and request("GET", "/zip-web/")[2] == b"updated"
        backups = data / "backups" / service_id
        assert any(p.read_bytes() == b"home" and json.loads((p.parents[1] / "service.json").read_bytes()) == row["config"]
                   for p in backups.glob("*/site/index.htm"))

        # Force configuration persistence to fail after staging a replacement.
        services = data / "services.json"
        original = services.read_bytes()
        services.chmod(stat.S_IREAD)
        try:
            upload({"index.htm": "bad"}, dict(static, name="failed update"), full=True, expected=500)
        finally:
            services.chmod(stat.S_IWRITE)
        assert services.read_bytes() == original and state(service_id)["config"] == row["config"]
        assert (root / "new.txt").read_bytes() == b"new" and request("GET", "/zip-web/")[2] == b"updated"
        admin("POST", endpoint + "/pause", maintenance_window())
        counts(upload({"index.html": "full"}, static, full=True), created=1, removed=4)
        assert request("GET", "/zip-web/")[0] == 503
        admin("POST", endpoint + "/resume", {})
        assert [p.name for p in root.iterdir()] == ["index.html"]
        assert request("GET", "/zip-web/")[2] == b"full"
        counts(upload({"index.htm": "new extension"}, static), created=1)
        assert (root / "index.html").read_bytes() == b"full"
        assert request("GET", "/zip-web/")[2] == b"new extension"
        config = state(service_id)["config"]
        admin("POST", "/api/services", dict(config, name="renamed", packaged=False, preferHtm=False))
        assert state(service_id)["packageRoot"] == str(root)
        assert request("GET", "/zip-web/spa", {"Accept": "text/html"})[2] == b"new extension"
        admin("POST", "/api/services", dict(config, entry=str(data)), expected=400)
    finally:
        admin("POST", endpoint + "/delete", {})
    print("PASS static ZIP, index.htm and SPA, incremental/full results, backup and failed commit rollback")

    for files, kind, entry in (
        ({"package.json": '{"main":"src/server.js"}', "src/server.js": ""}, "node", "src/server.js"),
        ({"bun.lock": "", "index.ts": ""}, "bun", "index.ts"),
        ({"app.exe": ""}, "exe", "app.exe"),
        ({"wrapper/main.py": ""}, "python", "wrapper/main.py"),
    ):
        suggestion = upload(files, kind="dynamic")
        assert (suggestion["kind"], suggestion["entry"]) == (kind, entry), suggestion
    suggestion = upload({"package.json": '{"scripts":{"start":"node src/main.js --prod"}}',
                         "src/main.js": ""}, kind="dynamic")
    assert suggestion["entry"] == "src/main.js" and suggestion["arguments"] == ["--prod"], suggestion
    script = PYTHON_SITE.replace("cwd=os.getcwd()", 'cwd=os.getcwd(), store=os.environ["WNGINX_DATA_DIR"]')
    site = {"app.py": script, "old.txt": "old", "data/user.ini": "initial", ".env": "KEY=old"}
    suggestion = upload(site, kind="dynamic")
    assert suggestion["kind"] == "python" and suggestion["entry"] == "app.py" and suggestion["port"], suggestion
    dynamic = {key: suggestion[key] for key in ("kind", "entry", "workingDirectory", "arguments", "port")}
    dynamic.update(name="ZIP Python", prefix="/zip-worker", environment={"SITE_TAG": "first"})
    upload(site, dict(dynamic, entry="../settings.json"), expected=400)
    deployed = upload(site, dynamic)
    counts(deployed, created=4)
    service_id = dynamic["id"] = deployed["id"]
    root = data / "servers" / service_id
    endpoint = f"/api/services/{service_id}"

    def running(tag):
        for _ in range(100):
            code, _, body = request("GET", "/zip-worker/")
            if code == 200:
                result = json.loads(body)
                assert result["tag"] == tag and Path(result["cwd"]) == root, result
                assert Path(result["store"]) == root / "data"
                return
            time.sleep(.1)
        raise AssertionError(admin("GET", endpoint + "/logs"))

    try:
        row = state(service_id)
        assert Path(row["packageRoot"]) == root and Path(row["config"]["entry"]) == root / "app.py"
        running("first")
        admin("POST", "/api/services", dict(row["config"], kind="static", entry=str(root)), expected=400)
        admin("POST", "/api/services", dict(row["config"], workingDirectory=str(data)), expected=400)
        files = {f["name"]: f for f in admin("GET", endpoint + "/files?path=")["entries"]}
        assert files["data"]["directory"] and files[".env"]["editable"] and files["app.py"]["editable"]
        assert admin("GET", endpoint + "/files?path=data")["entries"][0]["name"] == "user.ini"
        edit = endpoint + "/text"
        document = admin("GET", edit + "?path=.env")
        assert document["content"] == "KEY=old"
        saved = admin("POST", edit, dict(document, content="KEY=新"))
        assert saved["version"] != document["version"] and (root / ".env").read_bytes() == "KEY=新".encode()
        admin("POST", edit, document, expected=409)
        admin("POST", edit, dict(saved, content="x" * (2 * 1024 * 1024 - 2) + "中"), expected=400)
        assert (root / ".env").read_bytes() == "KEY=新".encode()
        for path in ("../../services.json", r"..\..\settings.json", "data/user.ini:stream", ".env."):
            admin("GET", edit + "?path=" + quote(path, safe=""), expected=400)
            admin("POST", edit, dict(saved, path=path), expected=400)
        admin("GET", endpoint + "/files?path=..", expected=400)
        with tempfile.TemporaryDirectory(dir=root) as temp:
            folder = Path(temp)
            for ext in ("js", "ts", "py", "ini", "env", "cfg", "json", "toml", "xml"):
                (folder / ("测试 & #1." + ext)).write_bytes(b"text")
            (folder / "binary.js").write_bytes(b"\xff\x00")
            (folder / "binary.exe").write_bytes(b"plain bytes")
            for file in folder.iterdir():
                path = file.relative_to(root).as_posix()
                uri = edit + "?path=" + quote(path, safe="")
                if file.stem == "binary":
                    admin("GET", uri, expected=400)
                else:
                    doc = admin("GET", uri)
                    assert doc["content"] == "text" and doc["path"] == path
            ini = folder / "windows.ini"
            ini.write_bytes(b"\xef\xbb\xbfA=1\r\n")
            doc = admin("GET", edit + "?path=" + ini.relative_to(root).as_posix())
            admin("POST", edit, dict(doc, content="B=2\n"))
            assert ini.read_bytes() == b"\xef\xbb\xbfB=2\r\n"

        store = root / "data" / "user.ini"
        store.write_bytes(b"live")
        dynamic["environment"] = {"SITE_TAG": "second"}
        patch = {"app.py": script + "\n# next", "data/user.ini": "incoming", "data/new.cfg": "new"}
        counts(upload(patch, dynamic), updated=1, skipped=2)
        assert store.read_bytes() == b"live" and not (root / "data/new.cfg").exists()
        assert (root / "old.txt").is_file() and (root / ".env").read_bytes() == "KEY=新".encode()
        running("second")
        counts(upload(patch, dynamic, full=True), updated=1, skipped=2, removed=2)
        assert store.read_bytes() == b"live" and not (root / "old.txt").exists() and not (root / ".env").exists()
        counts(upload(patch, dynamic, overwriteData=True), updated=2, created=1)
        assert store.read_bytes() == b"incoming" and (root / "data/new.cfg").read_bytes() == b"new"

        # A process that exits during startup must restore both the old tree and the old live service.
        previous = state(service_id)["config"]
        upload({"app.py": "raise SystemExit(7)", "data/user.ini": "bad"},
               dict(dynamic, name="bad build"), full=True, overwriteData=True, expected=409)
        assert state(service_id)["config"] == previous and (root / "app.py").read_bytes() == patch["app.py"].encode()
        assert store.read_bytes() == b"incoming" and (root / "data/new.cfg").is_file()
        running("second")
        admin("POST", endpoint + "/stop", {})
        counts(upload({"app.py": PYTHON_SITE}, dynamic, full=True, overwriteData=True), updated=1, removed=2)
        assert (root / "data").is_dir() and not any((root / "data").iterdir())
        assert state(service_id)["state"] == "stopped"
    finally:
        admin("POST", endpoint + "/delete", {})
    print("PASS runtime detection, text edits, dynamic data preservation, forced overwrite and launch rollback")


def check_deploy_manifests(upload, admin, request, counts, state):
    manifest = "wnginx.deploy.xml"
    examples = Path(__file__).resolve().parents[1] / "examples"
    demo = {name: (examples / name).read_bytes() for name in (manifest, "site.cjs")}
    sample = upload(demo)
    assert sample["manifest"]["kind"] == "node" and sample["entry"] == "site.cjs"
    if shutil.which("node.exe"):
        demo_id = upload(demo, deploy=True)["id"]
        try:
            reply = json.loads(request("GET", "/demo/api/user")[2])
            assert reply["prefix"] == "/demo" and reply["demo"] and reply["production"]
        finally:
            admin("POST", f"/api/services/{demo_id}/delete", {})

    png = base64.b64decode(PNG)
    image = "assets/card.png"
    card_files = f'iconFile="{image}" illustrationFile="{image}"'
    web_xml = ('<deploy version="1" name="Portal" prefix="/xml-web">'
               f'<static spa="true" directoryBrowsing="true"/><card {card_files}/></deploy>')
    web = {manifest.upper(): web_xml, "index.html": "portal", image: png}
    preview = upload(web, kind="dynamic")["manifest"]
    assert preview["kind"] == "static" and preview["cardIcon"] == preview["cardIllustration"] == PNG_URL
    for attrs, data in (
        ('icon="Hi" ' + card_files, png), ('illustration="orbit" ' + card_files, png),
        ('iconFile="missing.png"', png), ('illustrationFile="../card.png"', png),
        (card_files, b"not a PNG image"),
        (f'iconFile="{image}"', png.ljust(96 * 1024 + 1, b"\0")),
        (f'illustrationFile="{image}"', png.ljust(384 * 1024 + 1, b"\0")),
    ):
        upload({**web, manifest.upper(): web_xml.replace(card_files, attrs), image: data}, expected=400)
    assert not upload({"index.html": "", "nested/" + manifest: "not XML"}).get("manifest")
    upload({"index.html": ""}, deploy=True, expected=400)
    deployed = upload(web, deploy=True)
    service_id = deployed["id"]
    try:
        counts(deployed, created=2)
        config = state(service_id)["config"]
        assert config["name"] == "Portal" and config["spa"] and config["directoryBrowsing"]
        url = "/_wnginx/image/" + hashlib.sha256(png).hexdigest() + ".png"
        assert config["cardIcon"] == config["cardIllustration"] == url
        for path in (url, "/xml-web/" + image):
            status, headers, content = request("GET", path)
            assert status == 200 and headers.get_content_type() == "image/png" and content == png
        assert request("GET", "/xml-web/missing", {"Accept": "text/html"})[2] == b"portal"
        assert request("GET", "/xml-web/" + manifest)[0] == 404
        legacy = Path(config["entry"]) / manifest
        assert not legacy.exists()
        legacy.write_text("legacy copy", encoding="utf-8")
        update = dict(config, entry="", name="Local name", spa=False)
        counts(upload(web, update), updated=2)
        assert not legacy.exists()
        current = state(service_id)["config"]
        assert current["name"] == "Local name" and not current["spa"]
        # A direct update must still validate metadata before touching the live tree.
        upload({manifest: "<bad/>", "index.html": "bad"}, update, expected=400)
        assert request("GET", "/xml-web/")[2] == b"portal"
    finally:
        admin("POST", f"/api/services/{service_id}/delete", {})

    xml = """<deploy version="1" name="示例" prefix="/xml-app" autoStart="false"
        xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
        xsi:noNamespaceSchemaLocation="https://example.invalid/deploy.xsd">
      <process kind="python" entry="src/worker.py" workingDirectory="src">
        <arguments><arg>--message</arg><arg>hello &amp; 世界</arg><arg/></arguments>
        <environment><variable name="SITE_TAG" value="a=b"/></environment>
      </process>
      <route mode="path" stripPrefix="false" redirectSlash="false" rewriteLocation="false"/>
      <identity required="true" transport="header" param="X-User" encoding="base64"/>
      <card title="工作台" icon="Hi" illustration="orbit">
        <description>A &amp; B</description><tag>测试</tag><tag>Demo</tag>
      </card>
    </deploy>"""
    worker = {manifest: xml, "src/worker.py": PYTHON_SITE, "server.js": "not the entry"}
    info = upload(worker)
    defaults = info["manifest"]
    assert info["autoPort"] and defaults["port"] == info["port"] > 0
    fixed = upload({**worker, manifest: xml.replace("<process ", f'<process port="{info["port"]}" ')})
    assert not fixed["autoPort"] and fixed["port"] == info["port"]
    assert (info["kind"], info["entry"], info["workingDirectory"]) == ("python", "src/worker.py", "src")
    assert not any(defaults[k] for k in ("autoStart", "stripPrefix", "redirectSlash", "rewriteLocation"))
    assert defaults["requireIdentity"] and defaults["identityTransport"] == "header"
    assert defaults["identityParam"] == "X-User" and defaults["identityEncoding"] == "base64"
    assert defaults["arguments"] == ["--message", "hello & 世界", ""] and defaults["environment"] == {"SITE_TAG": "a=b"}
    deployed = upload(worker, {"name": "Override", "autoStart": True, "requireIdentity": False})
    service_id = deployed["id"]
    try:
        counts(deployed, created=2)
        row = state(service_id)
        assert row["config"]["name"] == "Override"
        reply = json.loads(request("GET", "/xml-app/test")[2])
        assert reply["path"] == "/xml-app/test" and reply["tag"] == "a=b" and reply["args"] == defaults["arguments"]
        assert Path(reply["cwd"]) == Path(row["packageRoot"]) / "src"
        cards = json.loads(request("GET", "/_wnginx/apps.json")[2])
        card = next(c for c in cards if c["href"] == "/xml-app")
        assert card["title"] == "工作台" and card["description"] == "A & B" and card["tags"] == ["测试", "Demo"]
        assert card["icon"] == "Hi" and card["illustration"].endswith("/orbit.svg")
        assert "environment" not in card and "arguments" not in card
    finally:
        admin("POST", f"/api/services/{service_id}/delete", {})
    print("PASS root deployment manifests, automatic setup, explicit overrides, card and launch options")

    for invalid in (
        "<deploy>", "<!DOCTYPE deploy>" + xml, xml.replace('version="1"', 'version="2"'),
        xml.replace("<card ", '<card unknown="x" '), xml.replace("src/worker.py", "../outside.py"),
        xml.replace("src/worker.py", "missing.py"), xml.replace('workingDirectory="src"', 'workingDirectory=".."'),
        xml.replace("</environment>", '<variable name="site_tag" value="other"/></environment>'),
        xml + " " * (256 * 1024),
        *(xml.replace("SITE_TAG", key) for key in ("host", "PORT", "WNGINX_DATA_DIR", "API_KEY", "PASSWORD", "TOKEN")),
    ):
        assert upload({**worker, manifest: invalid}, kind="dynamic", expected=400)["source"] == manifest
    corrupt = archive({manifest: web_xml, "index.html": "", image: png}, zipfile.ZIP_STORED).replace(b"Portal", b"Portax")
    assert upload(corrupt, deploy=True, expected=400)["source"] == manifest
    print("PASS deployment XML schema, path, environment, DTD, size and CRC checks")


if __name__ == "__main__":
    # Also runnable against a framework-dependent development build, without staging an AOT install.
    import os
    import socket
    import subprocess

    from smoke import EXE, LOCAL, call

    with socket.socket() as a, socket.socket() as b:
        a.bind((LOCAL, 0))
        b.bind((LOCAL, 0))
        public, panel = a.getsockname()[1], b.getsockname()[1]

    def request(method, path, headers=None, body=None):
        return call(public, method, path, headers, body)

    def admin(method, path, body=None, expected=200):
        status, _, result = call(panel, method, path, auth, json.dumps(body).encode() if body is not None else None)
        assert status == expected, (path, expected, status, result[:500])
        return json.loads(result)

    with tempfile.TemporaryDirectory() as tmp:
        data = Path(tmp) / "data & 配置"
        data.mkdir()
        credential = ("admin:" + os.urandom(18).hex()).encode()
        (data / "admin.sha256").write_bytes(hashlib.sha256(credential).digest())
        auth = {"Authorization": "Basic " + base64.b64encode(credential).decode(),
                "Content-Type": "application/json", "X-Wnginx": "1"}
        cli = [str(EXE), "--data", str(data)]
        env = {k: v for k, v in os.environ.items() if not k.startswith("WNGINX_")}
        process = subprocess.Popen([*cli, "--listen", f"{LOCAL}:{public}", "--admin-port", str(panel)], env=env)
        try:
            for _ in range(150):
                assert process.poll() is None, "Wnginx exited during startup"
                try:
                    admin("GET", "/api/state")
                    break
                except ConnectionRefusedError:
                    time.sleep(.1)
            else:
                raise TimeoutError("Wnginx did not become ready")
            check_packages(data, admin, request, call, panel, auth)
        finally:
            try:
                if process.poll() is None:
                    subprocess.run([*cli, "--stop"], check=True, timeout=10)
                    assert process.wait(timeout=12) == 0
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait()
