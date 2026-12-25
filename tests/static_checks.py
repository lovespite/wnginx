"""End-to-end checks for a static mount on the running Wnginx gateway."""

from html.parser import HTMLParser
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
from urllib.parse import quote, unquote, urljoin


class Listing(HTMLParser):
    def __init__(self, path):
        super().__init__()
        self.path = path
        self.links = {}
        self.text = ""

    def handle_starttag(self, tag, attrs):
        if tag == "a" and (href := dict(attrs).get("href")):
            url = urljoin(self.path, href)
            self.links[unquote(url)] = url

    def handle_data(self, data):
        self.text += data


def check_static(workdir: Path, admin, request):
    def expect(path, code, *, method="GET", headers=None, content=None):
        status, response_headers, body = request(method, path, headers=headers)
        allowed = (code,) if isinstance(code, int) else code
        assert status in allowed, (method, path, status, allowed, body[:120])
        if content is not None:
            assert body == content, (method, path, body[:120], content[:120])
        return response_headers

    html = {"Accept": "text/html,application/xhtml+xml", "Sec-Fetch-Mode": "navigate"}

    def listing(path):
        status, headers, body = request("GET", path, headers=html)
        assert status == 200 and headers.get_content_type() == "text/html", (path, status, headers)
        assert headers["Cache-Control"] == "no-store" and headers["X-Content-Type-Options"] == "nosniff"
        page = Listing(path)
        page.feed(body.decode("utf-8"))
        page.close()
        return page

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
        config, = (
            entry["config"] for entry in admin("GET", "/api/state")["services"]
            if entry["config"]["prefix"] == "/docs"
        )
        service_id = config["id"]
        endpoint = f"/api/services/{service_id}"
        try:
            def on_dashboard():
                cards = json.loads(request("GET", "/_wnginx/apps.json")[2])
                return any(card["href"] == "/docs/" for card in cards)

            assert config["directoryBrowsing"] is False and on_dashboard()
            (root / "index.html").rename(root / "unpublished.html")
            assert not on_dashboard()
            expect("/docs/", 404, headers=html)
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

            downloads = root / "下载 #1"
            (downloads / "empty").mkdir(parents=True)
            report = downloads / "报告 &amp; 100% #1.txt"
            report.write_bytes(b"report")
            (downloads / "data.unknown_type").write_bytes(b"data")
            (root / ".private").mkdir()
            hidden = root / "hidden-file.txt"
            hidden.write_bytes(b"hidden")
            subprocess.run(["attrib", "+h", str(hidden)], check=True, creationflags=subprocess.CREATE_NO_WINDOW)
            folder = "/docs/" + downloads.name + "/"
            expect(quote(folder), 404)
            expect(quote(folder), 200, headers=html, content=home)

            # Existing directories without an index take priority over SPA fallback.
            admin("POST", "/api/services", dict(config, directoryBrowsing=True))
            expect("/docs/", 200, headers=html, content=home)
            expect("/docs/guide/", 200, headers=html, content=guide)
            expect("/docs/guide/new/page", 200, headers=html, content=home)
            files = listing(quote(folder))
            assert "/docs/" in files.links and report.name in files.text, files.links
            expect(files.links[folder + report.name], 200, content=b"report")
            assert "data.unknown_type" in files.text and folder + "data.unknown_type" not in files.links
            expect(quote(folder) + "data.unknown_type", 404)
            empty = listing(files.links[folder + "empty/"])
            assert folder in empty.links and report.name not in empty.text
            headers = expect(quote(folder), 200, method="HEAD", content=b"")
            assert headers["Content-Length"] == str(len(request("GET", quote(folder))[2]))
            expect(quote(folder), 405, method="POST")

            admin("POST", "/api/services", dict(config, directoryBrowsing=True, spa=False))
            # An existing but protected index must not expose sibling names.
            subprocess.run(["attrib", "+h", str(root / "index.html")], check=True, creationflags=subprocess.CREATE_NO_WINDOW)
            expect("/docs/", 404, headers=html)
            assert not on_dashboard()
            (root / "index.html").unlink()
            assert on_dashboard()
            page = listing("/docs/")
            assert "/" not in page.links and "/docs/guide/" in page.links, page.links
            assert report.name not in page.text and str(root) not in page.text
            for name in (".hidden.txt", ".private", hidden.name, "outside.txt"):
                assert name not in page.text and not any(name in url for url in page.links), name
            expect(page.links[folder], 200)
            expect(page.links["/docs/样式 file.css"], 200, content=asset)
            expect("/docs/missing/", 404, headers=html)
            expect("/docs/.private/", 404, headers=html)
            expect("/docs/" + hidden.name, 404)
            admin("POST", "/api/services", dict(config, directoryBrowsing=True, requireIdentity=True))
            expect("/docs/", 401, headers={"Accept": "application/json"})
            expect(quote(folder), 302, headers=html)
            admin("POST", "/api/services", dict(config, directoryBrowsing=False))
            expect("/docs/", 404, headers=html)
            assert not on_dashboard()
        finally:
            admin("POST", endpoint + "/delete", {})

        assert all(entry["config"]["id"] != service_id
                   for entry in admin("GET", "/api/state")["services"])
        expect("/docs/", 404)
