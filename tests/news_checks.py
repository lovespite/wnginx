"""News! management and public documents on the disposable gateway."""

import json
import os
from pathlib import Path
import subprocess
import time
from urllib.parse import quote


def read_news(request):
    status, headers, body = request("GET", "/_wnginx/news.json")
    assert status == 200 and headers.get_content_type() == "application/json", (status, headers)
    return json.loads(body)


def check_news(root: Path, request, admin):
    # The missing CLI directory takes precedence over a populated environment directory.
    assert read_news(request) == []
    listing = admin("GET", "/api/news")
    assert Path(listing["directory"]) == root and listing["files"] == []
    name = "快讯 & #1 + 100%.HtM"
    source = "/api/news?name=" + quote(name)
    doc = {"name": name, "html": "<h1>发布</h1>"}
    admin("POST", "/api/news/upload", doc)
    page = root / name
    assert page.read_bytes() == doc["html"].encode()
    entry, = admin("GET", "/api/news")["files"]
    assert entry["name"] == name and entry["size"] == page.stat().st_size and entry["modified"]
    assert admin("GET", source) == doc
    href = "/_wnginx/news/" + quote(name)
    assert read_news(request) == [{"title": page.stem, "href": href}]
    admin("POST", "/api/news/upload", dict(doc, html="<p>duplicate</p>"), expected=409)
    admin("POST", "/api/news/upload", {"name": "bad.html", "html": "<p>bad\0data</p>"}, expected=400)
    assert not (root / "bad.html").exists()
    # One byte over the UTF-8 limit, even though the character count is below it.
    admin("POST", "/api/news/edit", dict(doc, html="x" * (1024 * 1024 - 2) + "中"), expected=400)
    assert page.read_bytes() == doc["html"].encode()
    edited = dict(doc, html="<p>已更新</p>")
    admin("POST", "/api/news/edit", edited)
    assert admin("GET", source) == edited
    status, headers, body = request("GET", href)
    assert status == 200 and body == edited["html"].encode() and "sandbox" in headers["Content-Security-Policy"]
    admin("POST", "/api/news/delete", {"name": name})
    assert not page.exists() and request("GET", href)[0] == 404 and read_news(request) == []
    admin("GET", source, expected=404)
    admin("POST", "/api/news/edit", doc, expected=404)
    admin("POST", "/api/news/delete", {"name": name}, expected=404)

    # Do not silently replace invalid bytes while opening an existing page in the editor.
    page.write_bytes(b"<p>\xff</p>")
    admin("GET", source, expected=400)
    assert page.read_bytes() == b"<p>\xff</p>"
    page.unlink()

    hidden = root / "hidden.htm"
    hidden.write_bytes(b"hidden")
    subprocess.run(["attrib", "+h", str(hidden)], check=True, creationflags=subprocess.CREATE_NO_WINDOW)
    admin("GET", "/api/news?name=hidden.htm", expected=404)
    admin("POST", "/api/news/edit", dict(doc, name=hidden.name), expected=404)
    admin("POST", "/api/news/delete", {"name": hidden.name}, expected=404)
    assert hidden.read_bytes() == b"hidden"

    (root / "private.txt").write_bytes(b"private")
    (root / ".draft.html").write_bytes(b"draft")
    (root / "sub.html").mkdir()
    (root / "sub.html" / "page.html").write_bytes(b"nested")
    (root.parent / "outside.html").write_bytes(b"outside")
    assert read_news(request) == []
    assert admin("GET", "/api/news")["files"] == []
    for bad in ("private.txt", "page.html.exe", ".draft.html", "sub.html/page.html", "../outside.html",
                r"..\outside.html", "private.txt:stream.html", "CON.htm"):
        admin("GET", "/api/news?name=" + quote(bad, safe=""), expected=400)
        for action in ("upload", "edit"):
            admin("POST", "/api/news/" + action, dict(doc, name=bad), expected=400)
        admin("POST", "/api/news/delete", {"name": bad}, expected=400)
    assert (root.parent / "outside.html").read_bytes() == b"outside"
    assert (root / "sub.html" / "page.html").read_bytes() == b"nested"
    assert (root / ".draft.html").read_bytes() == b"draft"
    assert (root / "private.txt").read_bytes() == b"private"
    for path in ("private.txt", ".draft.html", "sub.html/page.html", "sub.html%2Fpage.html", "../outside.html",
                 "%2e%2e%5coutside.html", "private.txt%3Astream.html", "missing.html"):
        assert request("GET", "/_wnginx/news/" + path)[0] in (400, 404), path

    # Deliberately give older files newer modification times.
    pages = []
    for index in range(13):
        page = root / f"article-{index}.html"
        page.write_bytes(b"<p>Article</p>")
        modified = 1700000000 - index
        os.utime(page, (modified, modified))
        pages.insert(0, page.stem)
        time.sleep(.02)  # Keep creation timestamps distinct on Windows.
    special = root / "发布 #1 + 100%.HTML"
    admin("POST", "/api/news/upload", dict(doc, name=special.name))
    # Editing an older page must not move it into the newest 12 public links.
    admin("POST", "/api/news/edit", dict(edited, name="article-0.html"))
    assert request("GET", "/_wnginx/news/article-0.html")[2] == edited["html"].encode()
    files = admin("GET", "/api/news")["files"]
    assert [f["name"] for f in files] == [special.name, *(p + ".html" for p in pages)]
    items = read_news(request)
    assert [item["title"] for item in items] == [special.stem, *pages[:11]], items
    href = items[0]["href"]
    assert href == "/_wnginx/news/" + quote(special.name), href
    status, headers, body = request("GET", href)
    assert status == 200 and headers.get_content_type() == "text/html" and body == doc["html"].encode()
    assert headers.get_content_charset() == "utf-8"
    assert "sandbox" in headers["Content-Security-Policy"]
    for path in ("/_wnginx/news.json", href):
        status, _, body = request("HEAD", path)
        assert status == 200 and not body
        assert request("POST", path)[0] == 405
    special.unlink()
    assert request("GET", href)[0] == 404
    assert [item["title"] for item in read_news(request)] == pages[:12]
    print("PASS News! management, directory precedence, creation order, link limit, encoding and path isolation")
