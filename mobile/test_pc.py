"""Derleme sunucusunda bilgisayar programının yerine geçer: gerçek arayüzü sunar, kodu 135790."""
import json, pathlib, sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
WEB = pathlib.Path(__file__).parent.parent / "src" / "wwwroot"
TYPES = {".html": "text/html; charset=utf-8", ".js": "text/javascript", ".css": "text/css", ".png": "image/png", ".jpg": "image/jpeg"}
class H(BaseHTTPRequestHandler):
    def reply(self, code, data=b"", kind="application/json"):
        self.send_response(code); self.send_header("Content-Type", kind); self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data)
        print(self.command, self.path, code, flush=True)
    def do_GET(self):
        p = self.path.split("?")[0]
        if p == "/api/hello": return self.reply(200, b'{"app":"league-away"}')
        if p == "/api/static": return self.reply(200, b'{"data":null,"presets":[]}')
        f = WEB / ("index.html" if p == "/" else p.lstrip("/"))
        return self.reply(200, f.read_bytes(), TYPES[f.suffix]) if f.parent == WEB and f.is_file() else self.reply(404)
    def do_POST(self):
        b = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        if self.path == "/api/code": return self.reply(200, b'{"token":"citoken123"}') if b.get("code") == "135790" else self.reply(401)
        if self.path == "/api/pair": return self.reply(204 if b.get("token") == "citoken123" else 401)
        self.reply(404)
    def log_message(self, *a): pass
ThreadingHTTPServer(("0.0.0.0", 8777), H).serve_forever()
