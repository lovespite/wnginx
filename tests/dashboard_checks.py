"""Public dashboard and direct-port redirect checks for the isolated smoke suite."""

import base64
import hashlib
import json
from pathlib import Path
import socket
import sys
from tempfile import TemporaryDirectory
import time


PNG = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
PNG_URL = "data:image/png;base64," + PNG
FIELDS = {"title", "description", "icon", "illustration", "href", "mode", "tags", "requireIdentity",
          "clickUrl", "clicks", "visits", "heat"}
CLICK_HEADERS = {"X-Wnginx-Click": "1"}


def check_notice(admin, fetch):
    api = "/api/notice"
    popup_api = api + "/popup"

    def public_notice(name="notice"):
        return json.loads(fetch(f"/_wnginx/{name}.json", "application/json"))

    initial = admin("GET", api)
    initial_popup = admin("GET", popup_api)
    hidden = {"enabled": False, "title": "", "html": ""}
    assert public_notice() == public_notice("popup") == hidden
    try:
        draft = {"enabled": False, "title": "Private draft", "html": "<p>Private content</p>"}
        saved = admin("POST", api, draft)
        assert saved == admin("GET", api)
        assert saved["title"] == draft["title"] and "Private content" in saved["html"]
        assert public_notice() == hidden, "disabled notice leaked draft content"

        live = {"enabled": True, "title": "上线通知", "html": "<p><strong>Welcome</strong> to Wnginx</p>"}
        saved = admin("POST", api, live)
        assert saved == admin("GET", api) == public_notice()
        assert saved["enabled"] is True and saved["title"] == live["title"]
        assert "<strong>Welcome</strong>" in saved["html"] and "Wnginx" in saved["html"]

        assert admin("POST", popup_api, draft) == admin("GET", popup_api) == draft
        assert public_notice("popup") == hidden
        popup = admin("POST", popup_api, dict(live, title="更新提示"))
        assert popup["publicationId"] and popup["html"] == saved["html"]
        assert popup == public_notice("popup") == admin("GET", popup_api)
        admin("POST", popup_api, dict(popup, html="<script>alert(1)</script>"), expected=400)
        assert public_notice("popup") == popup
        # Republishing even the exact same content must prompt users again.
        updated = admin("POST", popup_api, popup)
        assert updated["publicationId"] != popup["publicationId"]
        assert updated == public_notice("popup")
        assert admin("POST", popup_api, dict(updated, enabled=False)) == dict(live, title="更新提示", enabled=False)
        assert public_notice("popup") == hidden and public_notice() == saved

        unsafe = dict(live, html='<p onclick="alert(1)">Text<script>alert(2)</script></p>')
        try:
            canonical = admin("POST", api, unsafe)
        except AssertionError as failure:
            # The smoke helper asserts the HTTP status and reports (path, expected, actual, body).
            detail = failure.args[0] if failure.args else None
            if not isinstance(detail, tuple) or detail[:3] != (api, 200, 400):
                raise
            assert public_notice() == saved
        else:
            assert canonical == admin("GET", api) == public_notice()
            html = canonical["html"].lower()
            assert "<script" not in html and "onclick=" not in html, html
    finally:
        admin("POST", popup_api, initial_popup)
        admin("POST", api, initial)
    assert public_notice() == public_notice("popup") == hidden


def check_dashboard(workdir: Path, admin, request, upstream: int, public: int, panel: int, panel_request):
    def fetch(path, mime):
        status, headers, data = request("GET", path)
        assert status == 200 and headers.get_content_type() == mime, (path, status, headers)
        return data

    def cards(*expected):
        deadline = time.monotonic() + 5
        while True:
            result = json.loads(fetch("/_wnginx/apps.json", "application/json"))
            assert isinstance(result, list), type(result)
            for card in result:
                assert FIELDS <= set(card) <= FIELDS | {"symbol"}, card.keys()
                assert card["requireIdentity"] is False
                assert isinstance(card["tags"], list) and all(isinstance(t, str) for t in card["tags"])
                assert isinstance(card["clickUrl"], str) and card["clickUrl"].startswith("/_wnginx/")
                for key in ("clicks", "visits", "heat"):
                    assert type(card[key]) is int and card[key] >= 0, (key, card[key])
                assert card["heat"] <= card["visits"]
                values = "\n".join(str(value) for value in card.values())
                for private in ("private-arg", "secret-value", "private-folder", str(workdir),
                                f":{panel}", "data:image/", "internal-name", "offline-private"):
                    assert private not in values, private
            by_href = {card["href"]: card for card in result}
            assert len(by_href) == len(result), "duplicate dashboard href"
            heat = [card["heat"] for card in result]
            assert heat == sorted(heat, reverse=True), heat
            if set(by_href) == set(expected):
                return by_href
            assert time.monotonic() < deadline, (list(by_href), expected)
            time.sleep(.1)

    def configs():
        return [row["config"] for row in admin("GET", "/api/state")["services"]]

    def create(config):
        admin("POST", "/api/services", config)
        return next(c["id"] for c in configs() if c["prefix"] == config["prefix"])

    def counts(card, clicks, visits):
        # This fresh instance only contains visits in the current seven-day window.
        actual = (card["clicks"], card["visits"], card["heat"])
        assert actual == (clicks, visits, visits), (card["href"], actual, clicks, visits)

    assert not configs(), "dashboard checks require a fresh instance"
    for path in ("/", "/_wnginx/"):
        assert b"<html" in fetch(path, "text/html").lower(), path
    assert b"<svg" in fetch("/_wnginx/art/orbit.svg", "image/svg+xml")
    cards()
    check_notice(admin, fetch)

    # Newly created services of a single type should use the whole pool before
    # any preset repeats, regardless of how many times the list is refreshed.
    presets = admin("GET", "/api/state")["illustrations"]
    assert len(presets) >= 12
    try:
        for index in range(len(presets)):
            create({"kind": "proxy", "name": f"Auto {index}", "prefix": f"/auto-{index}", "port": upstream})
        automatic = configs()
        assert {c["cardIllustration"] for c in automatic} == set(presets)
        by_url = cards(*(c["prefix"] + "/" for c in automatic))
        for c in automatic:
            assert c["tags"] == by_url[c["prefix"] + "/"]["tags"] == []
            url = by_url[c["prefix"] + "/"]["illustration"]
            assert url == f"/_wnginx/art/{c['cardIllustration']}.svg"
            assert b"<svg" in fetch(url, "image/svg+xml")
        original = automatic[0]
        admin("POST", "/api/services", dict(original, cardIllustration="", cardDescription="edited"))
        assert cards(*by_url) == {key: dict(value, description="edited") if key == "/auto-0/" else value
                                 for key, value in by_url.items()}
        create({"kind": "proxy", "name": "Extra", "prefix": "/extra", "port": upstream})
        assert configs()[-1]["cardIllustration"] in presets
    finally:
        for config in configs():
            admin("POST", f"/api/services/{config['id']}/delete", {})
    print("PASS complete preset gallery, automatic allocation and stable editing")

    raw_tags = [" API ", "api", "", "   ", "  QA  Lab ", "qa  lab", " 研发 · 工具 ",
                "C++/C# & F#", "a,b;c", "Équipe", "équipe", "🌊"]
    clean_tags = ["API", "QA  Lab", "研发 · 工具", "C++/C# & F#", "a,b;c", "Équipe", "🌊"]
    # The boundary is 32 UTF-16 code units (two per supplementary-plane emoji).
    limit = ["🌊" * 16] + [f"Tag {i}" for i in range(23)]
    with TemporaryDirectory(dir=workdir) as folder:
        root = Path(folder).resolve()
        (root / "index.html").write_text("<title>Tags</title>", encoding="utf-8")
        site = {"kind": "static", "name": "Labels", "prefix": "/labels", "entry": str(root)}
        try:
            for invalid in (None, [None], ["ok", None], ["x\ny"], ["x\0y"], ["x\ty"],
                            ["x" * 33], ["🌊" * 16 + "x"], limit + ["One more"]):
                admin("POST", "/api/services", dict(site, tags=invalid), expected=400)
            assert not configs()
            create(dict(site, tags=limit + [" TAG 1 ", "", "Tag 2"]))
            saved, = configs()
            before = cards("/labels/")["/labels/"]
            assert saved["tags"] == before["tags"] == limit
            admin("POST", "/api/services", dict(saved, tags=["bad\nedit"]), expected=400)
            assert configs() == [saved]
            for tags, expected_tags in ((raw_tags, clean_tags), ([], [])):
                admin("POST", "/api/services", dict(saved, tags=tags, cardIllustration=""))
                updated, = configs()
                assert updated["cardIllustration"] == saved["cardIllustration"]
                assert updated["tags"] == expected_tags
                assert cards("/labels/")["/labels/"] == dict(before, tags=expected_tags)

            # Disabled definitions validate all launch kinds without running a script or program.
            for kind in ("node", "bun", "python", "exe"):
                if kind == "exe":
                    source = Path(sys.executable)
                else:
                    source = root / ("empty.py" if kind == "python" else "empty.js")
                    source.touch()
                service_id = create({"kind": kind, "entry": str(source), "name": kind, "prefix": "/" + kind,
                                     "autoStart": False, "port": upstream, "tags": ["offline-private", *raw_tags]})
                saved = next(c for c in configs() if c["id"] == service_id)
                assert saved["tags"] == ["offline-private", *clean_tags]
                cards("/labels/")
                admin("POST", f"/api/services/{service_id}/delete", {})
        finally:
            for config in configs():
                admin("POST", f"/api/services/{config['id']}/delete", {})
    print("PASS tag limits, normalization, clearing, stable artwork and disabled launch kinds")

    common = {
        "kind": "proxy", "name": "Gallery", "port": upstream, "prefix": "/gallery",
        "tags": raw_tags,
        "workingDirectory": str(workdir / "private-folder"),
        "arguments": ["private-arg"], "environment": {"TOKEN": "secret-value"},
        "cardIcon": "🌄", "cardIllustration": "summit", "cardDescription": "画廊 · 预览",
    }
    try:
        for invalid in (
            dict(common, routeMode="unknown"),
            dict(common, prefix="/"),
            dict(common, prefix="/_wnginx"),
            dict(common, prefix="/_wnginx/apps"),
            {"kind": "static", "name": "Files", "prefix": "/files", "entry": str(workdir),
             "routeMode": "redirect"},
        ):
            admin("POST", "/api/services", invalid, expected=400)
        assert not configs()

        gallery_id = create(common)
        create(dict(common, name="internal-name", prefix="/direct", routeMode="redirect", tags=["Initial"],
                    cardTitle="My app", cardIcon=PNG_URL, cardIllustration=PNG_URL))
        uploaded = next(c for c in configs() if c["prefix"] == "/direct")
        png = base64.b64decode(PNG)
        filename = hashlib.sha256(png).hexdigest() + ".png"
        image_url = "/_wnginx/image/" + filename
        data_dir = workdir / "data & 配置"
        image = data_dir / "card-images" / filename
        assert uploaded["cardIcon"] == uploaded["cardIllustration"] == image_url
        assert panel_request("GET", image_url, authenticated=False)[0] == 401
        for invalid in (PNG_URL.replace("image/png", "image/jpeg"), "data:image/png;base64,!",
                        "/_wnginx/image/" + "0" * 64 + ".png", "/_wnginx/image/../services.json"):
            admin("POST", "/api/services", dict(uploaded, cardIllustration=invalid), expected=400)
        assert next(c for c in configs() if c["id"] == uploaded["id"]) == uploaded
        # A normal edit round-trips both references. An empty illustration keeps the previous upload.
        for tags, artwork in ((["Edited"], image_url), (["Direct"], "")):
            admin("POST", "/api/services", dict(uploaded, tags=tags, cardIllustration=artwork))
            saved = next(c for c in configs() if c["id"] == uploaded["id"])
            assert saved == dict(uploaded, tags=tags)
        shared_id = create(dict(common, prefix="/shared-image", autoStart=False, cardIllustration=PNG_URL))
        assert list(image.parent.iterdir()) == [image] and image.read_bytes() == png
        stored = json.loads((data_dir / "services.json").read_bytes())
        assert stored == configs() and "data:image/" not in json.dumps(stored)
        # Hold an unused loopback port without listening, so an unrelated service cannot take it.
        with socket.socket() as unreachable:
            unreachable.bind(("127.0.0.1", 0))
            offline_id = create(dict(common, prefix="/offline", tags=["offline-private"],
                                     port=unreachable.getsockname()[1]))
            visible = cards("/gallery/", "/direct/")
            gallery = visible["/gallery/"]
            assert gallery["tags"] == clean_tags
            assert gallery["mode"] == "path" and gallery["title"] == common["name"], gallery
            assert gallery["icon"] == common["cardIcon"], gallery
            assert gallery["description"] == common["cardDescription"], gallery
            assert gallery["illustration"].startswith("/_wnginx/art/summit.svg"), gallery
            assert b"<svg" in fetch(gallery["illustration"], "image/svg+xml")
            direct = visible["/direct/"]
            assert direct["tags"] == ["Direct"]
            assert direct["mode"] == "redirect" and direct["title"] == "My app", direct
            assert direct["icon"] == direct["illustration"] == image_url
            status, image_headers, body = request("GET", image_url)
            assert status == 200 and image_headers.get_content_type() == "image/png" and body == png
            revalidate = {"If-None-Match": image_headers["ETag"]}
            assert request("GET", image_url, headers=revalidate)[0] == 304
            assert request("HEAD", image_url)[2] == b""

            counts(gallery, 0, 0)
            counts(direct, 0, 0)
            click = gallery["clickUrl"]
            assert request("POST", click)[0] == 403
            status, _, data = request("POST", click, headers=CLICK_HEADERS)
            assert status == 204 and not data
            assert request("GET", "/gallery/site.css")[0] == 200
            assert request("GET", gallery["href"], headers={"Sec-Fetch-Dest": "script"})[0] == 200
            counts(cards("/gallery/", "/direct/")["/gallery/"], 1, 0)
            assert request("GET", gallery["href"])[0] == 200
            ranked = cards("/gallery/", "/direct/")
            assert list(ranked) == ["/gallery/", "/direct/"]
            counts(ranked["/gallery/"], 1, 1)
            for _ in range(2):
                assert request("GET", direct["href"])[0] == 307
            ranked = cards("/gallery/", "/direct/")
            assert list(ranked) == ["/direct/", "/gallery/"]
            counts(ranked["/direct/"], 0, 2)

            admin("POST", f"/api/services/{gallery_id}/stop", {})
            assert cards("/direct/")["/direct/"]["tags"] == ["Direct"]
            assert request("POST", click, headers=CLICK_HEADERS)[0] == 404
            assert request("GET", gallery["href"])[0] == 503
            admin("POST", f"/api/services/{gallery_id}/start", {})
            restored = cards("/gallery/", "/direct/")["/gallery/"]
            assert restored["tags"] == clean_tags
            counts(restored, 1, 1)
            admin("POST", f"/api/services/{offline_id}/delete", {})

        origin = f"http://127.0.0.1:{upstream}"
        for method, target, suffix in (
            ("GET", "/direct", "/"),
            ("GET", "/direct/", "/"),
            ("GET", "/direct?a=1&a=2", "/?a=1&a=2"),
            ("POST", "/direct/api/a%20b?x=%2F+y&x=2", "/api/a%20b?x=%2F+y&x=2"),
        ):
            status, headers, _ = request(method, target, headers={"X-Forwarded-Host": "spoof.invalid"},
                                         body=b"preserve body" if method == "POST" else None)
            assert status == 307 and headers["Location"] == origin + suffix, (target, status, headers)
        assert request("GET", "/direct2")[0] == 404
        status, headers, _ = request("GET", "/direct/", headers={"Host": f"spoof.invalid:{public}"})
        assert status == 307 and headers["Location"] == origin + "/", (status, headers)

        # Only a disabled service still refers to the image. The editor must retain access.
        admin("POST", f"/api/services/{uploaded['id']}/delete", {})
        assert request("GET", image_url)[0] == 404 and image.is_file()
        assert request("GET", image_url, headers=revalidate)[0] == 404
        status, headers, body = panel_request("GET", image_url)
        assert status == 200 and headers.get_content_type() == "image/png" and body == png
        admin("POST", f"/api/services/{shared_id}/delete", {})
        assert not image.exists() and panel_request("GET", image_url)[0] == 404
        assert request("GET", image_url)[0] == 404
        print("PASS uploaded image references, validation, deduplication, access and cleanup")
    finally:
        for config in configs():
            admin("POST", f"/api/services/{config['id']}/delete", {})
    cards()
