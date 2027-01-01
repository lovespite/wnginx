"""Per-route maintenance windows on the disposable gateway."""
from datetime import datetime, timedelta, timezone
from html import unescape
import json
import re
import socket
import time


def maintenance_window(start=-60, end=600):
    now = datetime.now(timezone(timedelta(hours=5, minutes=30)))
    return {"start": (now + timedelta(seconds=start)).isoformat(timespec="milliseconds"),
            "end": (now + timedelta(seconds=end)).isoformat(timespec="milliseconds"),
            "reason": "更新 A & B\n<script>alert(1)</script>"}


def check_maintenance(run, stop, admin, request, upstream):
    def state(prefix):
        return next(row for row in admin("GET", "/api/state")["services"] if row["config"]["prefix"] == prefix)

    def card(prefix):
        return next(c for c in json.loads(request("GET", "/_wnginx/apps.json")[2]) if c["href"] == prefix + "/")

    def instant(value):
        return datetime.fromisoformat(value.replace("Z", "+00:00"))

    prefix = "/maintenance"
    child = prefix + "/direct"
    path = prefix + "/api"
    page = {"Accept": "text/html"}
    message = "应用维护中，暂停服务"
    process, _ = run()
    try:
        proxy = {"name": "Maintenance", "prefix": prefix, "port": upstream, "kind": "proxy"}
        admin("POST", "/api/services", dict(proxy, requireIdentity=True))
        admin("POST", "/api/services", dict(proxy, prefix=child, routeMode="redirect"))
        config = state(prefix)["config"]
        service = f"/api/services/{config['id']}"
        direct = f"/api/services/{state(child)['config']['id']}"
        key = admin("POST", service + "/api-keys", {"pathPattern": path})["key"]
        window = maintenance_window()
        for missing in window:
            invalid = window.copy()
            del invalid[missing]
            admin("POST", service + "/pause", invalid, expected=400)
        for invalid in (dict(window, reason=None), dict(window, reason=" \n "), dict(window, reason="x" * 501),
                        dict(window, start=window["start"].split("+")[0]), dict(window, start=window["end"]),
                        maintenance_window(300, 60), maintenance_window(-120, -60)):
            admin("POST", service + "/pause", invalid, expected=400)
        assert request("GET", path)[0] == 401
        admin("POST", service + "/pause", window)
        # A stale editor saving unrelated metadata must not lift the pause.
        admin("POST", "/api/services", dict(config, cardTitle="Updated"))
        row = state(prefix)
        assert row["state"] == "active" and row["maintenanceStatus"] == "paused"
        assert row["config"]["maintenance"]["reason"] == window["reason"]
        assert card(prefix)["paused"] is True and "paused" not in card(child)
        assert request("GET", child)[0] == 307
        status, headers, body = request("GET", prefix, page)
        assert status == 503 and "Location" not in headers and headers.get_content_type() == "text/html"
        assert headers["Cache-Control"] == "no-store" and 0 < int(headers["Retry-After"]) <= 600
        html = body.decode()
        assert message in html and "<script>alert" not in html and window["reason"] in unescape(html)
        dates = re.findall(r'<time\b[^>]*datetime="([^"]+)"', unescape(html))
        assert list(map(instant, dates)) == [instant(window["start"]), instant(window["end"])]
        status, meta, empty = request("HEAD", prefix, page)
        assert status == 503 and not empty and meta["Content-Type"] == headers["Content-Type"]
        assert int(meta["Content-Length"]) == len(body)
        status, meta, body = request("POST", path, {"Sec-Fetch-Dest": "document"})
        assert status == 503 and meta.get_content_type() == "text/html" and message in body.decode()
        for method, headers in (("POST", {}), ("GET", {"Accept": "application/json"}),
                                ("GET", {**page, "X-API-Key": key})):
            status, meta, body = request(method, path, headers)
            assert status == 503 and meta.get_content_type() == "application/json"
            assert meta["Cache-Control"] == "no-store" and 0 < int(meta["Retry-After"]) <= 600
            info = json.loads(body)
            assert info["message"] == message and info["reason"] == window["reason"]
            assert all(instant(info[field]) == instant(window[field]) for field in ("start", "end"))
        status, meta, body = request("HEAD", path)
        assert status == 503 and meta["Retry-After"] and not body
        assert request("GET", path, {"X-API-Key": "wsk-invalid"})[0] == 401
        assert request("GET", prefix, {"X-API-Key": key})[0] == 403
        assert state(prefix)["visits"] == 0

        # The gateway still has a working maintenance page if the backend
        # temporarily stops listening. Keep the card until the window ends.
        with socket.socket() as offline:
            offline.bind(("127.0.0.1", 0))
            admin("POST", "/api/services", dict(config, port=offline.getsockname()[1]))
            assert card(prefix)["paused"] is True
            assert request("GET", path, page)[0] == 503
            admin("POST", "/api/services", row["config"])
    finally:
        stop(process)

    process, _ = run()
    try:
        assert json.loads(request("GET", path)[2])["reason"] == window["reason"]
        admin("POST", service + "/resume", {})
        admin("POST", "/api/services", row["config"])
        assert not state(prefix).get("maintenanceStatus") and "paused" not in card(prefix)
        assert request("GET", path)[0] == 401
        assert request("GET", path, {"X-API-Key": key})[0] == 200

        admin("POST", direct + "/pause", maintenance_window(120, 600))
        assert "paused" not in card(child)
        admin("POST", direct + "/resume", {})
        assert not state(child).get("maintenanceStatus") and request("GET", child)[0] == 307

        # Exercise both boundaries without restarting the gateway or changing its clock.
        admin("POST", direct + "/pause", maintenance_window(1.5, 3))
        assert state(child)["maintenanceStatus"] == "scheduled" and request("GET", child)[0] == 307
        deadline = time.monotonic() + 8
        for expected in (503, 307):
            while True:
                status, headers, _ = request("GET", child, page)
                if status == expected:
                    break
                assert time.monotonic() < deadline, (expected, status)
                time.sleep(.1)
            if status == 503:
                assert "Location" not in headers and state(child)["maintenanceStatus"] == "paused"
        assert not state(child).get("maintenanceStatus")
        for endpoint in (direct, service):
            admin("POST", endpoint + "/delete", {})
    finally:
        stop(process)
    print("PASS maintenance validation, HTML/JSON, nested routes, API keys, persistence and timed recovery")
