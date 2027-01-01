"""Isolated TLS fixture for Plex sign-in, a media server and a plugin repository."""
import json
import re
import ssl
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

ROOT = Path("/fixture")
SERVER = "test-plex-server"
ACCOUNT_TOKEN = "fixture-account-secret"
MEDIA_TOKEN = "fixture-media-secret"
HOST = sys.argv[1]
ADDRESS = sys.argv[2]
VIDEO_SLOT = threading.Lock()


def media(key):
    revision = 2 if key in (101, 301) and (ROOT / "replaced").exists() else 1
    return {"Media": [{"Part": [{"key": f"/library/parts/{key}/{revision}/file.mp4"}]}]}


class Fixture(BaseHTTPRequestHandler):
    def respond(self, status, data=b"", media_type="application/json", headers=None):
        self.send_response(status)
        self.send_header("Content-Type", media_type)
        self.send_header("Content-Length", str(len(data)))
        for key, value in (headers or {}).items():
            self.send_header(key, value)
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(data)

    def json(self, data, status=200):
        self.respond(status, json.dumps(data).encode())

    def do_POST(self):
        if urlsplit(self.path).path == "/api/v2/pins":
            self.json({"id": 17, "code": "test_pin", "expiresAt": "2099-01-01T00:00:00Z"}, 201)
        else:
            self.respond(404)

    def do_HEAD(self):
        self.do_GET()

    def do_GET(self):
        url = urlsplit(self.path)
        path = url.path

        if path == "/releases/latest/download/manifest.json":
            release = (ROOT / "release.txt").read_text().strip()
            self.send_response(302)
            self.send_header("Location", f"/releases/download/v{release}/manifest.json")
            self.end_headers()
        elif re.fullmatch(r"/releases/download/v0\.1\.0\.[01]/(?:manifest\.json|PlexBridge_0\.1\.0\.[01]\.zip)", path):
            version, filename = path.rsplit("/", 2)[1:]
            self.respond(200, (ROOT / version / filename).read_bytes(),
                         "application/json" if filename.endswith(".json") else "application/zip")
        elif path == "/api/v2/pins/17":
            token = ACCOUNT_TOKEN if (ROOT / "approved").exists() else None
            self.json({"id": 17, "code": "test_pin", "expiresAt": "2099-01-01T00:00:00Z", "authToken": token})
        elif path in ("/api/v2/user", "/api/v2/resources"):
            if self.headers.get("X-Plex-Token") != ACCOUNT_TOKEN:
                self.respond(401)
            elif path.endswith("/user"):
                self.json({"username": "Plex-Testkonto"})
            else:
                self.json([{
                    "clientIdentifier": SERVER, "name": "Plex Test", "provides": "server", "owned": True,
                    "accessToken": MEDIA_TOKEN,
                    "connections": [{"uri": f"https://{HOST}", "address": ADDRESS, "local": True, "relay": False}],
                }])
        elif path == "/identity":
            self.json({"MediaContainer": {"machineIdentifier": SERVER}})
        elif self.headers.get("X-Plex-Token") != MEDIA_TOKEN:
            self.respond(401)
        elif path == "/library/sections":
            self.json({"MediaContainer": {"size": 2, "Directory": [
                {"key": "1", "title": "Filme", "type": "movie"},
                {"key": "2", "title": "Serien", "type": "show"},
            ]}})
        elif re.fullmatch(r"/library/sections/[12]/all", path):
            self.metadata(parse_qs(url.query))
        elif path in ("/library/metadata/101", "/library/metadata/301"):
            key = int(path.rsplit("/", 1)[-1])
            section = 1 if key == 101 and not (ROOT / "moved-section").exists() else 2
            print(f"Plex item metadata lookup: {key}", flush=True)
            self.json({"MediaContainer": {"size": 1, "librarySectionID": section,
                                           "Metadata": [{"ratingKey": str(key), **media(key)}]}})
        elif re.fullmatch(r"/library/metadata/[123][0-9][0-9]/thumb/1", path):
            self.respond(200, (ROOT / "poster.png").read_bytes(), "image/png")
        elif path in ("/library/parts/101/1/file.mp4", "/library/parts/301/1/file.mp4") and (ROOT / "replaced").exists():
            self.respond(404)
        elif re.fullmatch(r"/library/parts/(?:10[1-4]|301)/[12]/file\.mp4", path):
            self.video()
        else:
            self.respond(404)

    def metadata(self, query):
        media_type = query["type"][0]
        if (ROOT / "unavailable").exists() and media_type == "1":
            self.respond(503)
            return
        movie_title = "Umbenannter Testfilm" if (ROOT / "renamed").exists() else "Plex Testfilm"
        metadata = {
            "1": [] if (ROOT / "removed").exists() else [
                {"ratingKey": "101", "title": movie_title, "summary": "Beschreibung aus Plex", "year": 2024,
                 "thumb": "/library/metadata/101/thumb/1", **media(101)},
            ],
            "2": [{"ratingKey": "201", "title": "Plex Testserie"}],
            "3": [{"ratingKey": "202", "title": "Staffel 1", "parentRatingKey": "201", "index": 1}],
            "4": [{"ratingKey": "301", "title": "Erste Episode", "parentRatingKey": "202",
                   "grandparentRatingKey": "201", "parentIndex": 1, "index": 1, **media(301)}],
        }[media_type]
        if media_type == "1" and metadata and (ROOT / "overview-movies").exists():
            metadata.extend({"ratingKey": str(key), "title": f"Weiterer Testfilm {key}", **media(key)}
                            for key in range(102, 105))
        self.json({"MediaContainer": {"size": len(metadata), "totalSize": len(metadata), "offset": 0, "Metadata": metadata}})

    def video(self):
        if (ROOT / "slow-probe").exists():
            # Model Plex with limited throughput shared across concurrent reads.
            with VIDEO_SLOT:
                print(f"Slow Plex media request: {urlsplit(self.path).path}", flush=True)
                if (ROOT / "unavailable-part").exists():
                    self.respond(503)
                    return
                time.sleep(1)
                self.send_video()
        else:
            self.send_video()

    def send_video(self):
        original = (ROOT / "video.mp4").read_bytes()
        range_header = self.headers.get("Range")
        if not range_header:
            self.respond(200, original, "video/mp4", {"Accept-Ranges": "bytes"})
            return
        match = re.fullmatch(r"bytes=(\d+)-(\d*)", range_header)
        if not match:
            self.respond(416, headers={"Content-Range": f"bytes */{len(original)}"})
            return
        start = int(match[1])
        end = min(int(match[2]) if match[2] else len(original) - 1, len(original) - 1)
        if start > end:
            self.respond(416, headers={"Content-Range": f"bytes */{len(original)}"})
            return
        self.respond(206, original[start:end + 1], "video/mp4",
                     {"Accept-Ranges": "bytes", "Content-Range": f"bytes {start}-{end}/{len(original)}"})

    def log_message(self, _format, *_args):
        pass


server = ThreadingHTTPServer(("0.0.0.0", 443), Fixture)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain(ROOT / "tls.pem", ROOT / "tls.key")
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()
