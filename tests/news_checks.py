"""Public News! links and document serving on the disposable gateway."""

import json
import os
from pathlib import Path
import time
from urllib.parse import quote


def read_news(request):
    status, headers, body = request("GET", "/_wnginx/news.json")
    assert status == 200 and headers.get_content_type() == "application/json", (status, headers)
    return json.loads(body)


def check_news(root: Path, request):
    # The missing CLI directory takes precedence over a populated environment directory.
    assert read_news(request) == []
    root.mkdir()
    (root / "private.txt").write_bytes(b"private")
    (root / ".draft.html").write_bytes(b"draft")
    (root / "sub.html").mkdir()
    (root / "sub.html" / "page.html").write_bytes(b"nested")
    (root.parent / "outside.html").write_bytes(b"outside")
    assert read_news(request) == []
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
    html = "<h1>发布</h1>".encode()
    special.write_bytes(html)
    items = read_news(request)
    assert [item["title"] for item in items] == [special.stem, *pages[:11]], items
    href = items[0]["href"]
    assert href == "/_wnginx/news/" + quote(special.name), href
    status, headers, body = request("GET", href)
    assert status == 200 and headers.get_content_type() == "text/html" and body == html
    assert headers.get_content_charset() == "utf-8"
    assert "sandbox" in headers["Content-Security-Policy"]
    for path in ("/_wnginx/news.json", href):
        status, _, body = request("HEAD", path)
        assert status == 200 and not body
        assert request("POST", path)[0] == 405
    special.unlink()
    assert request("GET", href)[0] == 404
    assert [item["title"] for item in read_news(request)] == pages[:12]
    print("PASS News! directory precedence, creation order, link limit, encoding and path isolation")
