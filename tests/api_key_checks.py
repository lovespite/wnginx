"""Application keys on a disposable gateway with no Windows login configured."""
import base64
import json
from pathlib import Path
from urllib.parse import quote


def check_api_keys(data: Path, run, stop, admin, request, upstream, call, panel, auth):
    def create(config):
        admin("POST", "/api/services", config)
        return next(row["config"] for row in admin("GET", "/api/state")["services"]
                    if row["config"]["prefix"] == config["prefix"])

    process, _ = run()
    try:
        proxy = {"kind": "proxy", "name": "Key test", "port": upstream, "prefix": "/application"}
        app = create(dict(proxy, requireIdentity=True))
        child = create(dict(proxy, prefix="/application/api/child"))
        service = f"/api/services/{app['id']}"
        keys = service + "/api-keys"
        child_keys = f"/api/services/{child['id']}/api-keys"
        spec = {"pathPattern": "/application/api/*", "note": "库存同步"}
        payload = json.dumps(spec).encode()
        assert call(panel, "GET", keys)[0] == 401
        assert call(panel, "POST", keys, body=payload)[0] == 401
        for bad in ({"X-Wnginx": ""}, {"Origin": "https://other.invalid"}, {"Content-Type": "text/plain"}):
            assert call(panel, "POST", keys, {**auth, **bad}, payload)[0] == 403
        for pattern in (None, "", "api/*", "/*", "/application2/*", "/application*",
                        "/application/../*", "/application/./*", "/application//api",
                        "/application/%2f", "/application/a\\b", "/application/api?x=*",
                        "/application/#x", "/application/a\nb", "/application/" + "a" * 500):
            admin("POST", keys, {"pathPattern": pattern}, expected=400)
        for note in ("a\nb", "x" * 201):
            admin("POST", keys, dict(spec, note=note), expected=400)
        assert admin("GET", keys) == []

        status, headers, body = call(panel, "POST", keys, auth, payload)
        assert status == 200 and headers["Cache-Control"] == "no-store"
        result = json.loads(body)
        assert set(result) == {"key", "info"}
        issued, key = result["info"], result["key"]
        assert key.startswith("wsk-") and len(key) > 32
        assert set(issued) == {"id", "maskedKey", "pathPattern", "note", "createdAt"}
        assert issued["pathPattern"] == spec["pathPattern"] and issued["note"] == spec["note"]
        assert issued["id"] and issued["createdAt"]
        mask = issued["maskedKey"]
        assert mask[:5] == key[:5] and mask[-5:] == key[-5:]
        assert mask[5:-5] and not any(c.isascii() and c.isalnum() for c in mask[5:-5])
        assert admin("GET", keys) == [issued] and admin("GET", child_keys) == []

        path = "/application/api/orders/42"
        bearer = {"Authorization": "Bearer " + key}
        alternate = {"X-API-Key": key}
        assert call(panel, "GET", keys, bearer)[0] == 401
        assert request("GET", path)[0] == 401
        assert request("GET", path + "?api_key=" + key)[0] == 401
        for bad in ({"Authorization": "Bearer wsk-invalid", "Accept": "text/html"},
                    {"X-API-Key": key[:-1] + ("a" if key[-1] != "a" else "b")}, {**bearer, **alternate},
                    {**alternate, "x-api-key": key}, {**bearer, "authorization": "Bearer " + key}):
            assert request("GET", path, bad)[0] == 401
        for denied in ("/application/api", "/application/apix/a", "/application/API/a",
                       "/application/other?path=/application/api/read", "/application/api/child/info",
                       "/application/api/%252e%252e/other", "/node2/api/orders/42", "/_wnginx/apps.json"):
            assert request("GET", denied, bearer)[0] == 403, denied
        for invalid in ("/application/api/%2e%2e/other", "/application/api/a%2fb"):
            assert request("GET", invalid, bearer)[0] == 400

        identity = "api-key/" + issued["id"]
        query = "?userName=fake&q=a+b&q=%23&u%73erName=other"
        status, headers, body = request("POST", path + query, bearer, b"order")
        assert status == 200 and headers["Cache-Control"] == "no-store" and key.encode() not in body
        echo = json.loads(body)
        assert echo["path"] == "/api/orders/42?q=a+b&q=%23&userName=" + quote(identity, safe="")
        assert echo["body"] == "order" and "authorization" not in echo["headers"]
        assert request("GET", "/application/api/", alternate)[0] == 200
        status, _, body = request("GET", path, {**alternate, "Authorization": "Bearer upstream-token"})
        assert status == 200 and json.loads(body)["headers"]["authorization"] == "Bearer upstream-token"
        assert key.encode() not in body
        for endpoint in ("/api/state", keys, service + "/logs"):
            assert key.encode() not in call(panel, "GET", endpoint, auth)[2]
        assert key.encode() not in request("GET", "/_wnginx/apps.json")[2]

        # A nested public mount keeps its own credentials, even under the parent's wildcard.
        nested = "/application/api/child"
        other = {"Authorization": "Bearer upstream-token", "X-API-Key": "upstream-key"}
        echo = json.loads(request("GET", nested + "/info", other)[2])
        assert echo["headers"]["authorization"] == other["Authorization"]
        assert echo["headers"]["x-api-key"] == other["X-API-Key"]
        second = admin("POST", child_keys, {"pathPattern": nested + "/*/info"})
        child_header = {"X-API-Key": second["key"]}
        status, _, body = request("GET", nested + "/a/b/info", child_header)
        assert status == 200 and second["key"].encode() not in body
        assert request("GET", nested + "/a/b/info/more", child_header)[0] == 403
        assert request("GET", nested + "/a/b/info/more")[0] == 200
        admin("POST", child_keys + "/" + issued["id"] + "/revoke", {}, expected=404)

        admin("POST", "/api/services", dict(app, identityTransport="header", identityParam="X-App-User",
                                            identityEncoding="base64", stripPrefix=False))
        status, _, body = request("GET", path, {**alternate, "X-App-User": "spoof", "X_App_User": "alias"})
        assert status == 200 and key.encode() not in body
        echo = json.loads(body)
        assert echo["path"] == path and "x-api-key" not in echo["headers"] and "x_app_user" not in echo["headers"]
        assert echo["headerValues"]["x-app-user"] == [base64.b64encode(identity.encode()).decode()]

        exact = admin("POST", keys, {"pathPattern": path})
        exact_header = {"X-API-Key": exact["key"]}
        assert exact["key"] != key and exact["info"]["id"] != issued["id"]
        assert request("GET", path + "?query=1", exact_header)[0] == 200
        assert request("GET", path + "/", exact_header)[0] == 403
        revoke = keys + "/" + exact["info"]["id"] + "/revoke"
        assert call(panel, "POST", revoke, {**auth, "X-Wnginx": ""}, b"{}")[0] == 403
        assert admin("POST", revoke, {})["ok"]
        assert request("GET", path, exact_header)[0] == 401
        assert request("GET", path, bearer)[0] == 200
        assert admin("GET", keys) == [issued]

        site = data.parent / "api-files"
        site.mkdir()
        (site / "状态.json").write_bytes(b"{}")
        files = create({"name": "Static API", "kind": "static", "entry": str(site),
                        "prefix": "/files-api", "requireIdentity": True})
        static_service = f"/api/services/{files['id']}"
        resource = "/files-api/状态.json"
        static_key = admin("POST", static_service + "/api-keys", {"pathPattern": resource})["key"]
        assert request("GET", quote(resource))[0] == 401
        assert request("GET", quote(resource), {"X-API-Key": static_key})[2] == b"{}"
        assert request("GET", "/files-api/other.json", {"X-API-Key": static_key})[0] == 403
        admin("POST", static_service + "/delete", {})
    finally:
        stop(process)

    for file in [*data.glob("*.json"), *(data / "logs").glob("*.log")]:
        contents = file.read_bytes()
        assert all(value.encode() not in contents for value in (key, exact["key"], second["key"], static_key)), file

    process, _ = run()
    try:
        assert admin("GET", keys) == [issued]
        assert request("GET", path, bearer)[0] == 200
        assert request("GET", path, exact_header)[0] == 401
        admin("POST", "/api/services", dict(app, routeMode="redirect"))
        admin("POST", keys, spec, expected=400)
        assert request("GET", path, bearer)[0] == 403
        admin("POST", keys + "/" + issued["id"] + "/revoke", {})
        assert admin("GET", keys) == []
        admin("POST", f"/api/services/{child['id']}/delete", {})
        replaced = create(dict(proxy, prefix=nested))
        assert request("GET", nested + "/a/b/info", child_header)[0] == 401
        admin("POST", f"/api/services/{replaced['id']}/delete", {})
        admin("POST", service + "/delete", {})
    finally:
        stop(process)
    print("PASS API key issuance, server masking, path and application isolation, identity, restart and revocation")
