/* Use this same entry for /node1:8888 and /node2:8889. Enable prefix stripping. */
const http = require("node:http");
const port = Number(process.env.PORT || 8888);
const prefix = process.env.WNGINX_PREFIX || "/";
if (!/^\/[a-zA-Z0-9_/-]*$/.test(prefix)) throw new Error("Invalid prefix");
const base = prefix === "/" ? "/" : prefix + "/";

http.createServer((req, res) => {
  const path = req.url.split("?")[0];
  if (path === "/api/user") {
    res.writeHead(200, { "Content-Type": "application/json; charset=utf-8" });
    res.end(JSON.stringify({
      port, prefix, received: req.url,
      ...(process.argv.includes("--demo") ? { demo: true, production: process.env.NODE_ENV === "production" } : {}),
      forwardedPrefix: req.headers["x-forwarded-prefix"] || ""
    }));
  } else if (path === "/" || path === "/account/details") {
    res.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
    res.end('<!doctype html><html lang="zh-CN"><meta charset="utf-8">' +
      '<base href="' + base + '"><title>Wnginx 路径验证</title>' +
      '<h1>' + base + ' → 127.0.0.1:' + port + '</h1>' +
      '<nav><a href="./">首页</a> · <a href="account/details">深层链接</a> · ' +
      '<a href="api/user?source=link">查看 JSON</a></nav><pre>请求中…</pre>' +
      '<script>fetch("api/user?source=fetch").then(r=>r.json()).then(data=>' +
      'document.querySelector("pre").textContent=JSON.stringify(data,null,2))</script></html>');
  } else {
    res.writeHead(404).end();
  }
}).listen(port, process.env.HOST || "127.0.0.1", () => console.log("Serving", base, port));
