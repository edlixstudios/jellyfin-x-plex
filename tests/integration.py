"""Install, update and exercise the plugin against an isolated Jellyfin and TLS fixture."""
import http.client
import json
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from scripts.package import PLUGIN_GUID, package

FIXTURE_MANIFEST = "https://plex.tv/releases/latest/download/manifest.json"
FIRST = "0.1.0.0"
SECOND = "0.1.0.1"
PREFIX = f"plex-bridge-test-{os.getpid()}"


def run(*args, capture=False, check=True):
    return subprocess.run(args, cwd=ROOT, check=check, text=True, capture_output=capture)


class UnexpectedResponse(AssertionError):
    def __init__(self, status, message):
        super().__init__(message)
        self.status = status


def wait_for(fn, message, timeout=60):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            if value := fn():
                return value
        except UnexpectedResponse as error:
            if error.status != 503:
                raise
        except (urllib.error.URLError, ConnectionError, http.client.RemoteDisconnected):
            pass
        time.sleep(0.5)
    raise AssertionError(message)


class Jellyfin:
    def __init__(self, base):
        self.base = base
        self.token = ""

    def request(self, path, method="GET", data=None, expected=200, token=None, headers=None, raw=False):
        token = self.token if token is None else token
        authorization = ('MediaBrowser Client="Plex Bridge Tests", Device="Docker", '
                         f'DeviceId="plex-bridge-test", Version="1.0", Token="{token}"')
        payload = None if data is None else json.dumps(data).encode()
        endpoint = urllib.parse.urljoin(self.base + "/", path.lstrip("/"))
        request = urllib.request.Request(endpoint, data=payload, method=method, headers={
            "Authorization": authorization,
            "Content-Type": "application/json",
            **(headers or {}),
        })
        try:
            response = urllib.request.urlopen(request, timeout=35)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            value = response.read()
            if response.status != expected:
                raise UnexpectedResponse(response.status, f"{method} {urllib.parse.urlsplit(path).path} returned {response.status}, expected {expected}: "
                                     f"{value[:300].decode(errors='replace')}")
            assert b"fixture-media-secret" not in value and b"fixture-account-secret" not in value
            return value if raw or not value else json.loads(value)

    def login(self, username, password):
        return self.request("Users/AuthenticateByName", "POST", {"Username": username, "Pw": password})["AccessToken"]

    def items(self, kind):
        return self.request(f"Items?Recursive=true&IncludeItemTypes={kind}&Fields=Overview,Path,MediaSources")["Items"]

    def state(self):
        return self.request("PlexBridge/Status")

    def restart(self, name):
        run("docker", "restart", name, capture=True)
        self.base = jellyfin_url(name)

    def sync(self, path="Sync", selections=None):
        preceding = self.state()["lastSync"]
        self.request("PlexBridge/" + path, "POST" if selections is None else "PUT", selections, expected=202)
        return wait_for(lambda: self._finished_sync(preceding), "Plex sync did not finish", timeout=90)

    def _finished_sync(self, preceding):
        state = self.state()
        if state["taskState"] == "Idle":
            if state["taskFailed"]:
                raise AssertionError("Jellyfin marked the Plex sync as failed.")
            if state["lastSync"] != preceding:
                return state["lastSync"]
        return None


def build_releases(work):
    previous = None
    for version in (FIRST, SECOND):
        directory = work / f"v{version}"
        run("dotnet", "publish", "Jellyfin.Plugin.PlexBridge", "-c", "Release", f"-p:Version={version}",
            "-o", str(directory / "dll"))
        package("test/plex-bridge", version, directory / "dll" / "Jellyfin.Plugin.PlexBridge.dll", directory,
                previous, "https://plex.tv/releases/download")
        previous = directory / "manifest.json"
    (work / "release.txt").write_text(FIRST)


def exercise(jf, work, name, fixture):
    jf.request("Startup/User", "POST", {"Name": "plex-admin", "Password": "fixture-password"}, expected=204)
    jf.request("Startup/Complete", "POST", expected=204)
    jf.token = jf.login("plex-admin", "fixture-password")
    jf.request("Repositories", "POST", [{"Name": "Plex Bridge Test", "Url": FIXTURE_MANIFEST, "Enabled": True}], expected=204)
    install_path = ("Packages/Installed/Plex%20Bridge?assemblyGuid=" + PLUGIN_GUID
                    + "&repositoryUrl=" + urllib.parse.quote(FIXTURE_MANIFEST, safe=""))
    assert any(item["name"] == "Plex Bridge" for item in jf.request("Packages")), (
        "Plex Bridge is missing from this Jellyfin server's plugin catalog"
    )
    jf.request(install_path, "POST", expected=204)
    jf.restart(name)
    state = wait_for(jf.state, "Plugin did not load after catalog installation")
    assert state["proxyReady"] and state["username"] is None
    pages = jf.request("web/ConfigurationPages?enableInMainMenu=false")
    assert any(page["Name"] == "PlexBridge" for page in pages)
    assert b"Plex verbinden" in jf.request("web/ConfigurationPage?name=PlexBridge", raw=True)

    login = jf.request("PlexBridge/Login", "POST")
    assert login["url"].startswith("https://app.plex.tv/auth#?")
    assert jf.request("PlexBridge/Login/Check", "POST")["state"] == "pending"
    (work / "approved").touch()
    wait_for(lambda: jf.request("PlexBridge/Login/Check", "POST")["state"] == "connected", "Plex login did not complete")
    assert jf.state()["username"] == "Plex-Testkonto"

    sources = jf.request("PlexBridge/Sources")
    assert len(sources["sections"]) == 2, sources
    selection = [{"serverId": item["serverId"], "sectionId": item["sectionId"]} for item in sources["sections"]]
    synced = jf.sync("Selection", selection)
    assert not synced["errors"] and synced["titles"] == 2, synced
    def scanned(title, kind):
        return next((item for item in jf.items(kind) if item["Name"] == title), None)

    movie = wait_for(lambda: scanned("Plex Testfilm", "Movie"), "Movie metadata was not scanned")
    series = wait_for(lambda: scanned("Plex Testserie", "Series"), "Series metadata was not scanned")
    episode = wait_for(lambda: scanned("Erste Episode", "Episode"), "Episode metadata was not scanned")
    assert movie["Name"] == "Plex Testfilm" and movie.get("Overview") == "Beschreibung aus Plex", {key: movie.get(key) for key in ("Name", "Overview", "Path")}
    assert series["Name"] == "Plex Testserie" and episode["Name"] == "Erste Episode", (series["Name"], episode["Name"])
    cover = f"Items/{movie['Id']}/Images/Primary"
    assert jf.request(cover, raw=True)
    tag = movie["ImageTags"]["Primary"]
    assert jf.request(f"{cover}?tag={tag}", token="", raw=True)
    jf.request(cover, token="", expected=404)
    jf.request(f"{cover}?tag=invalid", token="", expected=404)
    movie_url = f"Items/{movie['Id']}"
    playback_url = movie_url + "/PlaybackInfo"
    slow_probe = work / "slow-probe"

    def probe_paths():
        return re.findall(r"^Slow Plex media request: (.+)$", run("docker", "logs", fixture, capture=True).stdout, re.M)

    def probe_requests():
        return len(probe_paths())

    slow_probe.touch()
    try:
        before = probe_requests()
        started = time.monotonic()
        playback = jf.request(playback_url)
        first = time.monotonic() - started
        probed = probe_requests()
        assert probed == before + 1, "The first PlaybackInfo must probe the film on demand"
        started = time.monotonic()
        repeated = jf.request(playback_url, "POST", {})
        print(f"With slow Plex media: first PlaybackInfo {first:.2f}s, repeat {time.monotonic() - started:.2f}s", flush=True)
        assert probe_requests() == probed, "Repeated PlaybackInfo contacted Plex again to probe the same file"
        assert repeated["MediaSources"][0]["MediaStreams"] == playback["MediaSources"][0]["MediaStreams"]
    finally:
        slow_probe.unlink()
    (source,) = playback["MediaSources"]
    assert "mp4" in source["Container"].split(",") and source["Path"] == "", source
    assert {stream["Type"] for stream in source["MediaStreams"]} >= {"Video", "Audio"}
    movie_id = movie["Id"]
    stream_url = f"Videos/{movie_id}/stream.mp4?static=true&mediaSourceId={source['Id']}"
    original = (work / "video.mp4").read_bytes()
    assert jf.request(stream_url, raw=True) == original
    assert jf.request(stream_url, expected=206, headers={"Range": "bytes=2048-4095"}, raw=True) == original[2048:4096]
    jf.request(stream_url, token="", expected=404)

    jf.request("Users/New", "POST", {"Name": "plex-restricted", "Password": "test-restricted"})
    user = next(user for user in jf.request("Users") if user["Name"] == "plex-restricted")
    policy = user["Policy"]
    policy["EnableAllFolders"] = False
    policy["EnabledFolders"] = []
    jf.request(f"Users/{user['Id']}/Policy", "POST", policy, expected=204)
    restricted = jf.login("plex-restricted", "test-restricted")
    jf.request(f"{cover}?tag={tag}", token=restricted, expected=404)
    jf.request(stream_url, token=restricted, expected=404)
    jf.request(f"Items/{movie_id}/PlaybackInfo", token=restricted, expected=404)
    jf.request("PlexBridge/Status", token=restricted, expected=403)
    jf.request(f"Videos/{movie_id}/master.m3u8?mediaSourceId={source['Id']}", token=restricted, expected=404)

    transcoding = jf.request(f"Items/{movie_id}/PlaybackInfo", "POST", {
        "EnableDirectPlay": False,
        "EnableDirectStream": False,
        "EnableTranscoding": True,
        "AllowVideoStreamCopy": False,
        "AllowAudioStreamCopy": False,
        "MaxStreamingBitrate": 1500000,
        "DeviceProfile": {
            "Name": "HLS test",
            "MaxStreamingBitrate": 1500000,
            "TranscodingProfiles": [
                {"Container": "ts", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac",
                 "Protocol": "hls", "Context": "Streaming", "MaxAudioChannels": "2"}
            ],
        },
    })
    transcode_url = transcoding["MediaSources"][0]["TranscodingUrl"]
    master = jf.request(transcode_url, raw=True).decode()
    playlist_url = next(line for line in master.splitlines() if line and not line.startswith("#"))
    playlist = jf.request(urllib.parse.urljoin(transcode_url, playlist_url), raw=True).decode()
    segment_url = next(line for line in playlist.splitlines() if line and not line.startswith("#"))
    assert jf.request(urllib.parse.urljoin(urllib.parse.urljoin(transcode_url, playlist_url), segment_url), raw=True)
    print("Verified catalog installation, Plex sign-in, both library types, streaming, seek, HLS and user permissions.", flush=True)

    if os.getenv("PLEX_BRIDGE_BROWSER_TEST") == "1":
        server_id = jf.request("System/Info/Public")["Id"]
        run("node", str(ROOT / "tests" / "browser.cjs"), jf.base, movie_id, server_id)

    (work / "renamed").touch()
    (work / "unavailable").touch()
    assert jf.sync()["errors"]
    assert jf.items("Movie")[0]["Name"] == "Plex Testfilm"
    (work / "unavailable").unlink()
    assert not jf.sync()["errors"]
    renamed = wait_for(lambda: next((item for item in jf.items("Movie") if item["Name"] == "Umbenannter Testfilm"), None),
                       "Renamed movie was not scanned")
    assert renamed["Name"] == "Umbenannter Testfilm" and renamed["Id"] == movie_id

    # Simulate updating from catalogs that predate the saved Plex item ID.
    legacy_catalogs = {}
    for catalog in (work / "jellyfin" / "plugins" / "configurations" / "plex-bridge" / "catalog").glob("*.json"):
        entries = json.loads(catalog.read_text())
        for entry in entries:
            if match := re.fullmatch(r"/library/parts/(101|301)/1/file\.mp4", entry["PartPath"]):
                legacy_catalogs[match[1]] = catalog
                entry.pop("RatingKey", None)
        if catalog in legacy_catalogs.values():
            catalog.write_text(json.dumps(entries))
    assert set(legacy_catalogs) == {"101", "301"}
    jf.restart(name)
    before_repair = wait_for(jf.state, "Plugin did not restore the legacy catalog")
    assert before_repair["proxyReady"]

    (work / "replaced").touch()
    moved_section = work / "moved-section"
    moved_section.touch()
    try:
        jf.request(stream_url, expected=404, headers={"Range": "bytes=1-9"}, raw=True)
        assert any(entry["PartPath"] == "/library/parts/101/1/file.mp4"
                   for entry in json.loads(legacy_catalogs["101"].read_text()))
    finally:
        moved_section.unlink()
    assert jf.request(stream_url, expected=206, headers={"Range": "bytes=1-9"}, raw=True) == original[1:10]
    episode_url = f"Videos/{episode['Id']}/stream.mp4?static=true&mediaSourceId={episode['Id']}"
    assert jf.request(episode_url, expected=206, headers={"Range": "bytes=1-9"}, raw=True) == original[1:10]
    for key, catalog in legacy_catalogs.items():
        assert any(entry.get("RatingKey") == key and entry["PartPath"] == f"/library/parts/{key}/2/file.mp4"
                   for entry in json.loads(catalog.read_text()))
    assert jf.state()["lastSync"] == before_repair["lastSync"]
    unavailable_part = work / "unavailable-part"
    slow_probe.touch()
    try:
        unavailable_part.touch()
        jf.request(playback_url)
        failed = probe_requests()
        assert failed > probed, "PlaybackInfo must probe a changed Plex part"
        unavailable_part.unlink()
        jf.request(playback_url)
        recovered = probe_requests()
        assert recovered > failed, "A failed probe must be retried"
        jf.request(playback_url)
        assert probe_requests() == recovered, "The recovered probe should be reused"
    finally:
        unavailable_part.unlink(missing_ok=True)
        slow_probe.unlink()

    (work / "release.txt").write_text(SECOND)
    assert any(version["version"] == SECOND for item in jf.request("Packages") if item["name"] == "Plex Bridge"
               for version in item["versions"])
    jf.request(install_path, "POST", expected=204)
    jf.restart(name)
    assert wait_for(jf.state, "Plugin did not load after the update")["username"] == "Plex-Testkonto"
    plugins = jf.request("Plugins")
    assert any(plugin["Id"].replace("-", "") == PLUGIN_GUID.replace("-", "") and plugin["Version"] == SECOND for plugin in plugins)
    assert jf.items("Movie")[0]["Id"] == movie_id
    lookups = run("docker", "logs", fixture, capture=True).stdout.count("Plex item metadata lookup: 101")
    assert jf.request(stream_url, expected=206, headers={"Range": "bytes=1-9"}, raw=True) == original[1:10]
    assert run("docker", "logs", fixture, capture=True).stdout.count("Plex item metadata lookup: 101") == lookups
    (work / "overview-movies").touch()
    assert jf.sync()["titles"] == 5
    wait_for(lambda: len(jf.items("Movie")) == 4, "Movies for the overview were not scanned")
    overview = "Items?Recursive=true&IncludeItemTypes=Movie&SortBy=SortName&Limit=10"
    before = probe_requests()
    slow_probe.touch()
    try:
        assert not jf.request(overview, token=restricted)["Items"]
        cards = jf.request(overview)["Items"]
        assert len(cards) == 4 and cards[0]["Id"] == movie_id
        jf.request(movie_url)
        # Give any background probe time to claim the fixture's single read slot.
        time.sleep(0.5)
        started = time.monotonic()
        cold = jf.request(f"Items/{cards[3]['Id']}/PlaybackInfo")
        assert cold["MediaSources"][0]["MediaStreams"]
        paths = probe_paths()[before:]
        print(f"PlaybackInfo after browsing with constrained Plex: {time.monotonic() - started:.2f}s, reads {paths}", flush=True)
        assert paths == ["/library/parts/104/1/file.mp4"], "Browsing triggered Plex media reads alongside playback"
    finally:
        slow_probe.unlink()
    assert jf.request(stream_url, expected=206, headers={"Range": "bytes=1-9"}, raw=True) == original[1:10]

    (work / "removed").touch()
    assert not jf.sync()["errors"]
    wait_for(lambda: not jf.items("Movie"), "Removed movie was not cleared from Jellyfin")
    jf.request("PlexBridge/Connection", "DELETE", expected=204)
    assert not jf.state()["username"]
    wait_for(lambda: not jf.items("Episode"), "Disconnected library was not cleared from Jellyfin")
    assert not list((work / "jellyfin").rglob("account.json"))
    print("Verified sync recovery and rename, catalog update with persistent account, removal and disconnect.", flush=True)


def jellyfin_url(name):
    port = run("docker", "port", name, "8096/tcp", capture=True).stdout.strip().rsplit(":", 1)[1]
    return "http://127.0.0.1:" + port


def main():
    name = PREFIX + "-jf"
    fixture = PREFIX + "-fixture"
    network = PREFIX + "-net"
    subnet = f"10.163.{random.randrange(10, 250)}"
    address = subnet + ".10"
    hostname = address.replace(".", "-") + ".fixture.plex.direct"
    with tempfile.TemporaryDirectory(prefix=PREFIX) as directory:
        work = Path(directory)
        try:
            build_releases(work)
            shutil.copyfile(ROOT / "tests" / "plex_fixture.py", work / "plex_fixture.py")
            run("openssl", "req", "-x509", "-nodes", "-newkey", "rsa:2048", "-days", "1",
                "-subj", "/CN=plex.tv", "-addext", f"subjectAltName=DNS:plex.tv,DNS:clients.plex.tv,DNS:{hostname}",
                "-keyout", str(work / "tls.key"), "-out", str(work / "tls.pem"), capture=True)
            run("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=480x270:rate=24",
                "-f", "lavfi", "-i", "sine=frequency=440", "-t", "8", "-c:v", "libx264", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-movflags", "+faststart", str(work / "video.mp4"))
            run("ffmpeg", "-hide_banner", "-loglevel", "error", "-i", str(work / "video.mp4"), "-frames:v", "1",
                str(work / "poster.png"))
            run("docker", "network", "create", "--subnet", subnet + ".0/24", network, capture=True)
            run("docker", "run", "-d", "--name", fixture, "--network", network, "--ip", address,
                "-v", f"{work}:/fixture:ro", "python:3.13-alpine", "python", "/fixture/plex_fixture.py", hostname, address, capture=True)
            (work / "jellyfin").mkdir()
            (work / "cache").mkdir()
            run("docker", "run", "-d", "--name", name, "--network", network,
                "--user", f"{os.getuid()}:{os.getgid()}",
                "--add-host", f"plex.tv:{address}", "--add-host", f"clients.plex.tv:{address}",
                "--add-host", f"{hostname}:{address}", "-p", "127.0.0.1::8096",
                "-e", "SSL_CERT_FILE=/fixture.crt", "-v", f"{work / 'tls.pem'}:/fixture.crt:ro",
                "-v", f"{work / 'jellyfin'}:/config", "-v", f"{work / 'cache'}:/cache", f"jellyfin/jellyfin:{os.getenv('JELLYFIN_TEST_VERSION', '12.4')}", capture=True)
            jf = Jellyfin(jellyfin_url(name))
            wait_for(lambda: jf.request("Startup/User"), "Jellyfin did not start")
            exercise(jf, work, name, fixture)
            log = run("docker", "logs", name, capture=True)
            assert all(secret not in log.stdout + log.stderr for secret in ("fixture-account-secret", "fixture-media-secret"))
        except Exception:
            log = run("docker", "logs", "--tail", "95", name, capture=True, check=False)
            print(log.stdout + log.stderr, file=sys.stderr)
            raise
        finally:
            run("docker", "rm", "-f", name, fixture, capture=True, check=False)
            run("docker", "network", "rm", network, capture=True, check=False)


if __name__ == "__main__":
    main()
