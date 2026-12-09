import hashlib
import json
import tempfile
import unittest
import zipfile
from pathlib import Path

from scripts.package import PLUGIN_DLL, PLUGIN_GUID, package


class PackageTests(unittest.TestCase):
    def test_builds_catalog_for_installation_and_update(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            dll = root / PLUGIN_DLL
            dll.write_bytes(b"synthetic plugin")
            first = package("demo/plex-bridge", "0.1.0.0", dll, root / "first")
            manifest = first.with_name("manifest.json")
            second = package("demo/plex-bridge", "0.1.0.1", dll, root / "second", manifest)
            (plugin,) = json.loads(second.with_name("manifest.json").read_text())
            self.assertEqual(plugin["guid"], PLUGIN_GUID)
            latest, previous = plugin["versions"]
            self.assertEqual(previous["version"], "0.1.0.0")
            self.assertEqual(latest["targetAbi"], "12.0.0.0")
            self.assertEqual(latest["sourceUrl"], f"https://github.com/demo/plex-bridge/releases/download/v0.1.0.1/{second.name}")
            self.assertEqual(latest["checksum"], hashlib.md5(second.read_bytes(), usedforsecurity=False).hexdigest())
            with zipfile.ZipFile(second) as archive:
                self.assertEqual(archive.namelist(), [PLUGIN_DLL])
                self.assertEqual(archive.read(PLUGIN_DLL), dll.read_bytes())
            with self.assertRaises(ValueError):
                package("demo/plex-bridge", "0.1.0.0", dll, root / "older", manifest)


if __name__ == "__main__":
    unittest.main()
