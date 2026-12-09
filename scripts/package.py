"""Produce the ZIP and the Jellyfin catalog manifest from a published plugin DLL."""
import argparse
import hashlib
import json
import re
import xml.etree.ElementTree as ET
import zipfile
from datetime import datetime, timezone
from pathlib import Path

PLUGIN_GUID = "ce0e6185-84e2-4c7f-b0a2-fac57204ac6c"
PLUGIN_DLL = "Jellyfin.Plugin.PlexBridge.dll"
PROJECT = Path(__file__).resolve().parents[1] / "Jellyfin.Plugin.PlexBridge" / "Jellyfin.Plugin.PlexBridge.csproj"


def version_tuple(value):
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){3}", value):
        raise ValueError(f"Expected a four-part version, got {value!r}")
    return tuple(map(int, value.split(".")))


def package(repository, version, dll, output, previous=None, base_url=None):
    if not re.fullmatch(r"[a-zA-Z0-9-]+/[a-zA-Z0-9._-]+", repository):
        raise ValueError("Expected GitHub owner/repository.")
    new_version = version_tuple(version)
    if dll.name != PLUGIN_DLL or not dll.is_file():
        raise ValueError(f"Expected the published {PLUGIN_DLL}.")
    owner, _ = repository.split("/")
    controller = ET.parse(PROJECT).find(".//PackageReference[@Include='Jellyfin.Controller']")
    target_abi = controller.attrib["Version"] + ".0"
    metadata = {
        "guid": PLUGIN_GUID,
        "name": "Plex Bridge",
        "description": "Importiert Filme und Serien von Plex Media Server in Jellyfin.",
        "overview": "Plex-Filme und -Serien in Jellyfin ansehen",
        "owner": owner,
        "category": "General",
    }
    history = []
    if previous:
        published = json.loads(previous.read_text(encoding="utf-8"))
        if len(published) != 1 or published[0]["guid"] != PLUGIN_GUID:
            raise ValueError("The previous manifest belongs to a different plugin.")
        history = published[0]["versions"]
        if any(version_tuple(entry["version"]) >= new_version for entry in history):
            raise ValueError("A stable release must increase the plugin version.")

    output.mkdir(parents=True, exist_ok=True)
    artifact = output / f"PlexBridge_{version}.zip"
    with zipfile.ZipFile(artifact, "w", zipfile.ZIP_DEFLATED) as archive:
        archive.write(dll, PLUGIN_DLL)
    base = base_url or f"https://github.com/{repository}/releases/download"
    entry = {
        "version": version,
        "changelog": f"Plex Bridge {version}",
        "targetAbi": target_abi,
        "sourceUrl": f"{base}/v{version}/{artifact.name}",
        "checksum": hashlib.md5(artifact.read_bytes(), usedforsecurity=False).hexdigest(),
        "timestamp": datetime.now(timezone.utc).isoformat(timespec="seconds").replace("+00:00", "Z"),
    }
    metadata["versions"] = [entry, *history]
    manifest = output / "manifest.json"
    manifest.write_text(json.dumps([metadata], ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return artifact


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repository", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--dll", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--previous", type=Path)
    args = parser.parse_args()
    package(args.repository, args.version, args.dll, args.output, args.previous)
