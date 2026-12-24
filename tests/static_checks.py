"""End-to-end checks for a static mount on the running Wnginx gateway."""

from pathlib import Path
from tempfile import TemporaryDirectory
from urllib.parse import quote
import json


def check_static(workdir: Path, admin, request):
    def expect(path, code, *, method="GET", headers=None, content=None):
        status, response_headers, body = request(method, path, headers=headers)
        allowed = (code,) if isinstance(code, int) else code
        assert status in allowed, (method, path, status, allowed, body[:120])
        if content is not None:
            assert body == content, (method, path, body[:120], content[:120])
        return response_headers

    with TemporaryDirectory(dir=workdir) as temp:
        root = Path(temp).resolve() / "web 静态"
        (root / "guide").mkdir(parents=True)
        home = b"<!doctype html><title>Docs home</title>"
        guide = b"<!doctype html><title>Guide</title>"
        asset = b"body { margin: 0; }"
        (root / "index.html").write_bytes(home)
        (root / "guide" / "index.html").write_bytes(guide)
        (root / "样式 file.css").write_bytes(asset)
        (root / ".hidden.txt").write_bytes(b"hidden")
        (root.parent / "outside.txt").write_bytes(b"outside")

        admin("POST", "/api/services", {
            "name": "Static checks", "kind": "static", "entry": str(root),
            "prefix": "/docs", "autoStart": True, "spa": True,
        })
        service_id, = (
            entry["config"]["id"] for entry in admin("GET", "/api/state")["services"]
            if entry["config"]["prefix"] == "/docs"
        )
        endpoint = f"/api/services/{service_id}"
        try:
            def on_dashboard():
                cards = json.loads(request("GET", "/_wnginx/apps.json")[2])
                return any(card["href"] == "/docs/" for card in cards)

            assert on_dashboard()
            (root / "index.html").rename(root / "unpublished.html")
            assert not on_dashboard()
            (root / "unpublished.html").rename(root / "index.html")
            headers = expect("/docs?lang=en", 308)
            assert headers["Location"] == "/docs/?lang=en", headers
            headers = expect("/docs/", 200, content=home)
            assert headers.get_content_type() == "text/html", headers
            headers = expect("/docs/guide?a=1&b=2", 308)
            assert headers["Location"] == "/docs/guide/?a=1&b=2", headers
            expect("/docs/guide/", 200, content=guide)
            headers = expect("/docs/", 200, method="HEAD", content=b"")
            assert headers["Content-Length"] == str(len(home)), headers
            headers = expect("/docs/", 405, method="POST")
            assert {"GET", "HEAD"} <= set(headers["Allow"].replace(" ", "").split(",")), headers

            css = "/docs/" + quote("样式 file.css")
            headers = expect(css, 200, content=asset)
            assert headers.get_content_type() == "text/css", headers
            headers = expect(css, 206, headers={"Range": "bytes=2-6"}, content=asset[2:7])
            assert headers["Content-Range"] == f"bytes 2-6/{len(asset)}", headers
            expect(css, 416, headers={"Range": "bytes=999-"})

            html = {"Accept": "text/html,application/xhtml+xml", "Sec-Fetch-Mode": "navigate"}
            expect("/docs/guide/new/page", 200, headers=html, content=home)
            expect("/docs/missing.js", 404, headers=html)
            expect("/docs/missing", 404, headers={"Accept": "*/*"})
            expect("/docs/missing", 404, headers={"Accept": "text/html", "Sec-Fetch-Mode": "cors"})
            for path in (
                ".hidden.txt", "%2ehidden.txt", "../outside.txt", "%2e%2e/outside.txt",
                "..%5coutside.txt", "..%2foutside.txt", "index.html::$DATA", "CON.txt",
            ):
                expect("/docs/" + path, (400, 404), headers=html)

            admin("POST", endpoint + "/stop", {})
            assert not on_dashboard()
            expect("/docs/", 503)
            admin("POST", endpoint + "/start", {})
            expect("/docs/", 200, content=home)
        finally:
            admin("POST", endpoint + "/delete", {})

        assert all(entry["config"]["id"] != service_id
                   for entry in admin("GET", "/api/state")["services"])
        expect("/docs/", 404)
