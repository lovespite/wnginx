"""Dashboard identity and gateway checks. No Windows or domain account is needed."""
import base64
import hashlib
import json
from pathlib import Path
import secrets
import shutil
import subprocess
from urllib.parse import quote


AUTH = "/_wnginx/auth/"
HEADERS = {"X-Wnginx": "1", "Content-Type": "application/json"}


def check_unconfigured_login(request):
    status, headers, _ = request("GET", AUTH + "key")
    assert status == 503 and "Set-Cookie" not in headers
    assert headers["Cache-Control"] == "no-store"


def check_encryption(request):
    status, headers, body = request("GET", AUTH + "key")
    assert status == 200 and headers["Cache-Control"] == "no-store"
    key = json.loads(body)
    assert key["certificate"].startswith("-----BEGIN CERTIFICATE-----") and b"PRIVATE KEY" not in body
    assert key["challenge"] and key["challenge"] != json.loads(request("GET", AUTH + "key")[2])["challenge"]
    if not shutil.which("node.exe"):
        print("SKIP dashboard encryption round-trip: Node.js unavailable")
        return
    # Run the shipped browser code with Web Crypto and the real server key.
    # An empty password fails local validation before any directory bind.
    source = request("GET", "/_wnginx/credentials.js")[2].decode()
    script = r"""
const { X509Certificate, webcrypto } = require("node:crypto");
const assert = require("node:assert/strict");
const key = JSON.parse(require("node:fs").readFileSync(0, "utf8"));
const certificate = new X509Certificate(key.certificate);
const publicKey = certificate.publicKey.export({ type:"spki", format:"der" });
assert.equal(publicKey.toString("base64"), key.publicKey);
const crypto = webcrypto;
const fetch = async () => ({ ok:true, json:async () => key });
""" + source + r"""
for (const input of ["yao_xiaoming", " yao_xiaoming@example.com ", "DOMAIN\\yao_xiaoming"])
  assert.equal(accountName(input), "yao_xiaoming");
for (const input of ["", "@example.com", "DOMAIN\\", "a@b@c"])
  assert.equal(accountName(input), "");
encryptCredentials("example\\测试tester", "")
  .then(data => process.stdout.write(JSON.stringify({...data,remember:true})));
"""
    payload = subprocess.check_output(["node", "-e", script], input=body, timeout=10)
    assert set(json.loads(payload)) == {"encrypted", "remember"}
    assert b"tester" not in payload
    status, _, error = request("POST", AUTH + "login", HEADERS, payload)
    assert status == 400 and "域账号" in json.loads(error)["error"]
    status, _, error = request("POST", AUTH + "login", HEADERS, payload)
    assert status == 400 and "过期" in json.loads(error)["error"]
    print("PASS certificate, frontend RSA-OAEP encryption, backend decryption and single-use challenge")


def check_header_identity(admin, request, configs, proxy, site, cookie, user):
    header = "X-Dashboard-User"
    prefix = "/header-auth"
    route = dict(proxy, name="Header", prefix=prefix, identityTransport="header")
    for mode in ("body", "", None):
        admin("POST", "/api/services", dict(route, identityTransport=mode), expected=400)
    for name in ("hOsT", "Cookie", "Connection", "Authorization", "Content-Length", "Transfer-Encoding",
                 "X-Forwarded-For", "Bad Header", "Name:bad", "X-User\r\nExtra"):
        admin("POST", "/api/services", dict(route, identityParam=name), expected=400)
    admin("POST", "/api/services", dict(route, routeMode="redirect"), expected=400)
    admin("POST", "/api/services", dict(route, kind="static", entry=str(site), port=0), expected=400)

    admin("POST", "/api/services", route)
    initial = configs()[prefix]
    assert initial["identityParam"] == "X-User-Name" and initial["identityEncoding"] == "plain"
    admin("POST", "/api/services", dict(initial, identityParam=header))
    query = "?q=a+b&q=%23&x=%2F&X-Dashboard-User=original"
    spoof = {"x-DASHBOARD-user": "fake", "X-Dashboard-USER": "another", "X_Dashboard_User": "alias"}
    page = {**cookie, **spoof, "Sec-Fetch-Dest": "document"}
    assert request("GET", prefix + "/api", spoof)[0] == 401
    status, meta, _ = request("GET", prefix + "/", {"Sec-Fetch-Dest": "document"})
    assert status == 302 and meta["Location"] == "/_wnginx/?login=" + quote(prefix + "/", safe="")
    status, meta, _ = request("GET", prefix + query, page)
    assert status == 307 and meta["Location"] == prefix + "/" + query
    status, meta, body = request("GET", prefix + "/" + query, page)
    assert status == 200 and "Location" not in meta
    echo = json.loads(body)
    assert echo["path"] == "/" + query
    assert "x_dashboard_user" not in echo["headers"]
    # http.server parses the original UTF-8 header bytes as ISO-8859-1.
    value, = echo["headerValues"][header.lower()]
    assert value.encode("latin1").decode() == user

    saved = configs()[prefix]
    admin("POST", "/api/services", dict(saved, identityEncoding="base64"))
    status, _, body = request("POST", prefix + "/api" + query, {**cookie, **spoof}, b"payload")
    assert status == 200
    echo = json.loads(body)
    assert echo["path"] == "/api" + query and echo["method"] == "POST" and echo["body"] == "payload"
    assert echo["headerValues"][header.lower()] == [base64.b64encode(user.encode()).decode()]
    assert echo["headers"]["cookie"] == "app=keep"


def check_identity(folder: Path, run, stop, admin, request, upstream):
    # Seed a saved identity in the disposable instance. Never bind to a directory.
    domain, user, token = "wnginx.test", "测试+user", secrets.token_hex(32)
    digest = hashlib.sha256((domain.upper() + "\n" + token).encode()).hexdigest()
    ticket = folder / "data & 配置" / "identities" / (digest + ".txt")
    ticket.parent.mkdir(exist_ok=True)
    ticket.write_text(user, encoding="utf-8")
    site = folder / "auth-site"
    site.mkdir()
    (site / "index.html").write_bytes(b"private")
    document = {"Sec-Fetch-Dest": "document"}
    plain = "userName=" + quote(user, safe="")
    key = "account.id_-" + "0" * 52
    encoded = key + "=" + quote(base64.b64encode(user.encode()), safe="")

    def session(value, headers=None, action="session", expected=200):
        status, meta, body = request("POST", AUTH + action, {**HEADERS, **(headers or {})},
                                     json.dumps({"token": value}).encode())
        assert status == expected, (action, expected, status)
        if status == 200:
            assert json.loads(body) == {"userName": user, "token": None}
            if value:
                cookie = meta["Set-Cookie"]
                assert "httponly" in cookie.lower() and token not in cookie
                return {"Cookie": "app=keep; " + cookie.split(";", 1)[0]}

    def configs():
        return {row["config"]["prefix"]: row["config"] for row in admin("GET", "/api/state")["services"]}

    process, _ = run(ldap_domain=domain)
    try:
        check_encryption(request)
        login = AUTH + "login"
        assert request("GET", login)[0] == 405
        for invalid in ({"X-Wnginx": ""}, {"Content-Type": "text/plain"}, {"Origin": "https://other.invalid"}):
            assert request("POST", login, {**HEADERS, **invalid}, b"{}")[0] == 403
        assert request("POST", login, HEADERS, b"{")[0] == 400
        for invalid in ({"userName": "sample", "password": "placeholder"}, {"encrypted": ""}):
            body = json.dumps(dict(invalid, remember=True)).encode()
            status, meta, error = request("POST", login, HEADERS, body)
            assert status == 400 and "Set-Cookie" not in meta and b"placeholder" not in error
        public = configs()["/node2"]
        assert public["requireIdentity"] is False
        assert public["identityTransport"] == "query"
        assert public["identityParam"] == "userName" and public["identityEncoding"] == "plain"
        proxy = {"kind": "proxy", "name": "Protected", "prefix": "/secure", "port": upstream,
                 "requireIdentity": True}
        for invalid in (None, "", "u id", "u&x", "a=b", "字", "x" * 65):
            admin("POST", "/api/services", dict(proxy, identityParam=invalid), expected=400)
        admin("POST", "/api/services", dict(proxy, identityEncoding="invalid"), expected=400)
        admin("POST", "/api/services", proxy)
        admin("POST", "/api/services", dict(proxy, prefix="/direct-auth", routeMode="redirect",
                                             identityParam=key, identityEncoding="base64"))
        admin("POST", "/api/services", {"kind": "static", "name": "Static", "prefix": "/secure-files",
                                        "entry": str(site), "requireIdentity": True, "identityParam": "u"})
        cards = json.loads(request("GET", "/_wnginx/apps.json")[2])
        assert {c["href"] for c in cards if c["requireIdentity"]} == {"/secure/", "/direct-auth/", "/secure-files/"}
        assert request("GET", "/secure/", {"Accept": "application/json"})[0] == 401
        for path in ("/secure/api?userName=fake", "/direct-auth/", "/secure-files/"):
            assert request("GET", path, {"Sec-Fetch-Dest": "empty"})[0] == 401
            status, meta, _ = request("GET", path, document)
            assert status == 302 and meta["Location"] == "/_wnginx/?login=" + quote(path, safe="")
        session(secrets.token_hex(32), expected=401)
        cookie = session(token)
        session(None, cookie)
        # An explicit application credential takes precedence over a valid
        # dashboard cookie, even if the client advertises a page navigation.
        keys = f"/api/services/{configs()['/secure']['id']}/api-keys"
        issued = admin("POST", keys, {"pathPattern": "/secure/api"})
        machine = {**document, **cookie, "X-API-Key": issued["key"]}
        status, meta, body = request("GET", "/secure/api", machine)
        assert status == 200 and "Set-Cookie" not in meta and "Location" not in meta
        assert json.loads(body)["path"] == "/api?userName=api-key%2F" + issued["info"]["id"]
        assert request("GET", "/secure/other", machine)[0] == 403
        admin("POST", keys + "/" + issued["info"]["id"] + "/revoke", {})
        assert request("GET", "/secure/api", machine)[0] == 401
        session(None, cookie)
        for suffix in ("", "?userName=fake", "?userName=fake&userName=other"):
            status, meta, _ = request("GET", "/secure/" + suffix, {**document, **cookie})
            assert status == 307 and meta["Location"] == "/secure/?" + plain, (status, meta)
        status, _, body = request("GET", "/secure/?" + plain, {**document, **cookie})
        assert status == 200 and json.loads(body)["path"] == "/?" + plain
        raw = "q=a+b&q=%23&x=%2F"
        for method in ("GET", "POST"):
            path = "/secure/api?userName=fake&" + raw + "&u%73erName=other"
            status, _, body = request(method, path, cookie, b"body" if method == "POST" else None)
            assert status == 200
            data = json.loads(body)
            assert data["path"] == "/api?" + raw + "&" + plain and data["method"] == method
            assert data["headers"]["cookie"] == "app=keep"
            if method == "POST":
                assert data["body"] == "body"
        public_echo = json.loads(request("GET", "/node2/api?userName=original", cookie)[2])
        assert public_echo["headers"]["cookie"] == "app=keep" and public_echo["path"] == "/node2/api?userName=original"
        status, meta, _ = request("GET", "/direct-auth/?" + raw, {**document, **cookie})
        assert status == 307 and meta["Location"] == f"http://127.0.0.1:{upstream}/?{raw}&{encoded}"
        status, meta, _ = request("GET", "/secure-files/", {**document, **cookie})
        assert status == 307 and meta["Location"] == "/secure-files/?u=" + quote(user, safe="")
        assert request("GET", meta["Location"], {**document, **cookie})[2] == b"private"
        check_header_identity(admin, request, configs, proxy, site, cookie, user)
    finally:
        stop(process)

    process, _ = run(ldap_domain=domain)
    try:
        saved = configs()
        assert saved["/direct-auth"]["identityEncoding"] == "base64"
        assert saved["/secure"]["identityTransport"] == "query"
        header = saved["/header-auth"]
        assert header["identityTransport"] == "header" and header["identityParam"] == "X-Dashboard-User"
        assert header["identityEncoding"] == "base64"
        cookie = session(token)
        assert request("GET", "/secure/api", cookie)[0] == 200
        status, _, body = request("GET", "/header-auth/", {**cookie, **document})
        assert status == 200
        assert json.loads(body)["headerValues"]["x-dashboard-user"] == [base64.b64encode(user.encode()).decode()]
        session(token, cookie, "logout", 204)
        assert not ticket.exists()
        session(token, expected=401)
        session(None, cookie, expected=401)
        assert request("GET", "/secure/api", cookie)[0] == 401
        assert request("GET", "/header-auth/api", cookie)[0] == 401
        for prefix in ("/secure", "/direct-auth", "/secure-files", "/header-auth"):
            admin("POST", f"/api/services/{saved[prefix]['id']}/delete", {})
    finally:
        stop(process)
    print("PASS login safeguards, identity restore, protected routes, query/header encoding and revocation")
