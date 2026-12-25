"""Exercise frontend updates only on a disposable copy of the published application."""
from html.parser import HTMLParser
from pathlib import Path
import re
import shutil
import xml.etree.ElementTree as ET


def stage_install(exe: Path, install: Path):
    install.mkdir()
    shutil.copy2(exe, install)
    for folder in ("Dashboard", "Panel", "docs"):
        shutil.copytree(exe.parent / folder, install / folder)
    return install / exe.name


def check_web_assets(install, call, public, panel, auth):
    backend = ET.parse(Path(__file__).resolve().parents[1] / "Wnginx.csproj").findtext("PropertyGroup/Version")

    def fetch(port, path, mime):
        headers = auth if port == panel else None
        status, meta, data = call(port, "GET", path, headers)
        assert status == 200 and meta.get_content_type() == mime, (path, status, meta)
        assert meta["Cache-Control"] == "no-store"
        status, meta, body = call(port, "HEAD", path, headers)
        assert status == 200 and not body and int(meta["Content-Length"]) == len(data), (path, status, meta)
        return data

    def check_footer(port, path, frontend):
        html = fetch(port, path, "text/html").decode("utf-8")
        footer = re.search(r"<footer\b[^>]*>(.*?)</footer>", html, re.S)[1]
        assert frontend in footer and f"后端 v{backend}" in footer and "{{" not in footer, footer
        assert "Wnginx" in footer and "©Lovespite" in footer, footer
        assert "Powered by" in footer and 'href="mailto:ruan_xudong@wuxiapptec.com"' in footer, footer
        if port == public:
            assert 'href="/_wnginx/docs/developer-guide.html">Wnginx 应用开发手册📕</a>' in footer, footer

    for port, base, folder, stem, new_version in (
        (public, "/_wnginx/", "Dashboard", "dashboard", "前端 v8.7.6"),
        (panel, "/", "Panel", "app", "前端 v9.8.7"),
    ):
        root = install / folder
        page = root / "index.html"
        source = page.read_text(encoding="utf-8")
        version = re.search(r"前端 v\d+\.\d+\.\d+", source)[0]
        check_footer(port, base, version)
        page.write_text(source.replace(version, new_version), encoding="utf-8")
        check_footer(port, base, new_version)

        js = stem + ".js"
        assert fetch(port, base + js, "text/javascript") == (root / js).read_bytes()
        css = root / (stem + ".css")
        path = base + css.name
        updated = css.read_bytes() + b"\n/* live update */"
        css.write_bytes(updated)
        assert fetch(port, path, "text/css") == updated
        css.unlink()
        headers = auth if port == panel else None
        status, _, error = call(port, "GET", path, headers)
        assert status == 503 and install.parent.name.encode() not in error, (status, error)
        css.write_bytes(updated)
        assert fetch(port, path, "text/css") == updated
        (root / "private.js").write_bytes(b"unlisted")
        assert call(port, "GET", base + "private.js", headers)[0] == 404

    check_footer(public, "/", "前端 v8.7.6")
    check_footer(panel, "/", "前端 v9.8.7")
    guide = "/_wnginx/docs/developer-guide.html"
    source = (install / "docs" / "developer-guide.html").read_bytes()
    nonces = set()
    for _ in range(2):
        status, meta, content = call(public, "GET", guide)
        assert status == 200 and meta.get_content_type() == "text/html"
        assert meta["Cache-Control"] == "no-store" and meta["X-Content-Type-Options"] == "nosniff"
        policy = meta["Content-Security-Policy"]
        nonce = re.search(r"script-src 'nonce-([^']+)'", policy)[1]
        assert f"style-src 'nonce-{nonce}'" in policy and "'unsafe-inline'" not in policy
        assert f'<script nonce="{nonce}">'.encode() in content and f'<style nonce="{nonce}">'.encode() in content
        assert content == source.replace(b"{{nonce}}", nonce.encode())
        nonces.add(nonce)
    assert len(nonces) == 2
    status, meta, body = call(public, "HEAD", guide)
    assert status == 200 and not body and int(meta["Content-Length"]) == len(content)
    assert call(public, "POST", guide)[0] == 405
    assert call(panel, "GET", guide, auth)[0] == 404
    (install / "docs" / "private.html").write_bytes(b"unlisted")
    assert call(public, "GET", "/_wnginx/docs/private.html")[0] == 404
    assert "script-src 'self'" in call(public, "GET", "/")[1]["Content-Security-Policy"]
    print("PASS public developer guide, nonce policy, method checks and asset isolation")
    art = "/_wnginx/art/summit.svg"
    assert fetch(public, art, "image/svg+xml") == fetch(panel, art, "image/svg+xml")
    preview = "/news-preview.html"
    for path in ("/app.js", "/app.css", art, preview):
        assert call(panel, "GET", path)[0] == 401
    assert call(public, "GET", "/_wnginx/app.js")[0] == 404
    assert call(panel, "GET", "/_wnginx/dashboard.js", auth)[0] == 404
    print("PASS independent frontend/backend versions, live updates, missing assets and route isolation")

    assert call(public, "GET", preview)[0] == 404
    assert call(public, "GET", "/_wnginx" + preview)[0] == 404
    assert call(panel, "POST", preview, auth)[0] == 405
    shell = fetch(panel, preview, "text/html").decode("utf-8")
    frames = []

    class PreviewParser(HTMLParser):
        def handle_starttag(self, tag, attrs):
            if tag == "iframe":
                frames.append(dict(attrs))

    parser = PreviewParser()
    parser.feed(shell)
    parser.close()
    frame, = frames
    assert "sandbox" in frame and not frame["sandbox"], frame
    assert not frame.get("src") and not frame.get("srcdoc"), frame

    def policy(path):
        csp = call(panel, "GET", path, auth)[1]["Content-Security-Policy"]
        return {key: set(values) for key, *values in (d.split() for d in csp.split(";") if d.strip())}

    csp = policy(preview)
    assert "'unsafe-inline'" in csp["style-src"] and csp["frame-ancestors"] == csp["frame-src"] == {"'self'"}, csp
    assert f"http://127.0.0.1:{public}/_wnginx/news/" in csp["base-uri"], csp
    assert csp.get("script-src", csp.get("default-src")) == csp["form-action"] == {"'none'"}, csp
    main = policy("/")
    assert main["script-src"] == main["style-src"] == main["form-action"] == {"'self'"}, main
    assert main["frame-ancestors"] == {"'none'"}, main
    print("PASS admin-only News! preview shell, sandbox and isolated content security policies")
