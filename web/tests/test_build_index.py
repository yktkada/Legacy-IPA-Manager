"""Unit tests for web/scripts/build_index.py (run: python3 -m unittest discover -s web/tests -p "test_*.py")."""
from __future__ import annotations

import bz2
import codecs
import gzip
import hashlib
import json
import pathlib
import sys
import tempfile
import unittest
from unittest import mock

SCRIPTS_DIR = pathlib.Path(__file__).resolve().parents[1] / "scripts"
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))

import build_index as bi  # noqa: E402


class _FakeResponse:
    def __init__(self, data: bytes) -> None:
        self._data = data

    def __enter__(self) -> "_FakeResponse":
        return self

    def __exit__(self, *exc_info: object) -> bool:
        return False

    def read(self) -> bytes:
        return self._data


def _repo(name: str = "bigboss") -> dict:
    return {
        "name": name,
        "baseUrl": "http://example.test/repo",
        "layout": "flat",
        "suite": None,
        "component": None,
        "architecture": "iphoneos-arm",
        "priority": 2,
    }


class ParseControlStanzasTests(unittest.TestCase):
    def test_fields_continuation_and_duplicate_keys(self) -> None:
        text = (
            "Package: com.example.first\n"
            "NAME: Example\n"
            "Version: 1.0\n"
            "Description: first line\n"
            " second line\n"
            "\tthird line\n"
            "Version: 9.9\n"
            "InvalidLineWithoutColon\n"
            "\n"
            "Package: com.example.second\n"
            "Version: 2.0\n"
        )
        stanzas = bi.parse_control_stanzas(text)
        self.assertEqual(len(stanzas), 2)
        first = stanzas[0]
        self.assertEqual(first["package"], "com.example.first")
        self.assertEqual(first["name"], "Example")
        # Duplicate key: first value wins (matches Python reference behaviour)
        self.assertEqual(first["version"], "1.0")
        self.assertEqual(first["description"], "first line\nsecond line\nthird line")
        self.assertEqual(stanzas[1]["package"], "com.example.second")
        self.assertEqual(stanzas[1]["version"], "2.0")


class DecompressAutoTests(unittest.TestCase):
    SAMPLE = "Package: com.example.app\r\nVersion: 1.0\r\n"

    def test_gzip_roundtrip_strips_utf8_bom(self) -> None:
        data = gzip.compress(codecs.BOM_UTF8 + self.SAMPLE.encode("utf-8"))
        self.assertEqual(bi.decompress_auto(data), self.SAMPLE)

    def test_bzip2_roundtrip(self) -> None:
        data = bz2.compress(self.SAMPLE.encode("utf-8"))
        self.assertEqual(bi.decompress_auto(data), self.SAMPLE)

    def test_plain_bytes_roundtrip(self) -> None:
        self.assertEqual(bi.decompress_auto(self.SAMPLE.encode("utf-8")), self.SAMPLE)

    def test_truncated_bzip2_raises(self) -> None:
        full = bz2.compress(b"Package: a\n" * 500)
        truncated = full[: len(full) // 2]
        with self.assertRaisesRegex(RuntimeError, "Truncated bzip2 stream"):
            bi.decompress_auto(truncated)

    def test_max_bytes_enforced(self) -> None:
        payload = b"A" * 4096
        with self.assertRaisesRegex(RuntimeError, "bzip2 exceeds limit"):
            bi.decompress_auto(bz2.compress(payload), max_bytes=1024)
        with self.assertRaisesRegex(RuntimeError, "gzip exceeds limit"):
            bi.decompress_auto(gzip.compress(payload), max_bytes=1024)
        with self.assertRaisesRegex(RuntimeError, "Plain index exceeds limit"):
            bi.decompress_auto(payload, max_bytes=1024)


class FetchRepoLiveTests(unittest.TestCase):
    def _patch_candidates(self, url: str = "http://example.test/Packages"):
        return mock.patch.object(bi, "candidate_urls", return_value=[url])

    def test_empty_parse_raises_and_is_not_treated_as_success(self) -> None:
        html = b"<html><body>upstream error page</body></html>"
        fake_sleep = mock.MagicMock()
        with self._patch_candidates(), \
                mock.patch.object(bi.urllib.request, "urlopen", return_value=_FakeResponse(html)) as urlopen, \
                mock.patch.object(bi.time, "sleep", fake_sleep):
            with self.assertRaisesRegex(RuntimeError, "No valid packages parsed"):
                bi.fetch_repo_live(_repo(), retries=2)
        self.assertEqual(urlopen.call_count, 2)
        # 2 attempts -> 1 backoff sleep
        self.assertEqual(fake_sleep.call_count, 1)

    def test_valid_packages_parsed(self) -> None:
        packages = (
            "Package: com.example.tweak\n"
            "Name: Example Tweak\n"
            "Version: 1.2-3\n"
            "Section: Tweaks\n"
            "Description: hello\n"
            " world\n"
            "Depends: firmware (>= 5.0), mobilesubstrate\n"
            "Pre-Depends: cy+os.ios (>= 4.0)\n"
            "Provides: virtual.pkg (= 1.0)\n"
            "Filename: debs/tweak.deb\n"
            "Size: 12345\n"
            "SHA256: abcdef\n"
            "Architecture: iphoneos-arm\n"
        )
        data = gzip.compress(packages.encode("utf-8"))
        with self._patch_candidates(), \
                mock.patch.object(bi.urllib.request, "urlopen", return_value=_FakeResponse(data)) as urlopen:
            tuples = bi.fetch_repo_live(_repo())
        self.assertEqual(urlopen.call_count, 1)
        self.assertEqual(len(tuples), 1)
        row = tuples[0]
        self.assertEqual(row[0], "com.example.tweak")
        self.assertEqual(row[1], "Example Tweak")
        self.assertEqual(row[2], "1.2-3")
        self.assertEqual(row[5], "firmware (>= 5.0), mobilesubstrate")
        self.assertEqual(row[6], "cy+os.ios (>= 4.0)")
        self.assertEqual(row[7], "virtual.pkg (= 1.0)")
        self.assertEqual(row[8], "debs/tweak.deb")
        self.assertEqual(row[9], 12345)
        self.assertEqual(row[10], "abcdef")
        self.assertEqual(row[11], "5.0")
        self.assertEqual(row[12], "iphoneos-arm")


class WriteOutputsTests(unittest.TestCase):
    def test_manifest_records_missing_repos(self) -> None:
        repo = _repo("bigboss")
        tuples = [["com.a", "A", "1.0", "", "", "", "", "", "debs/a.deb", 10, "", "", "iphoneos-arm"]]
        with tempfile.TemporaryDirectory() as tmp:
            out = pathlib.Path(tmp)
            bi.write_outputs(out, [repo], {"bigboss": (tuples, None)}, missing_repos=["saurik"])
            manifest = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
            raw = (out / "bigboss.json").read_bytes()

        self.assertTrue(manifest["partial"])
        self.assertEqual(manifest["missingRepos"], ["saurik"])
        self.assertEqual(manifest["totalPackages"], 1)
        self.assertEqual(len(manifest["repos"]), 1)
        entry = manifest["repos"][0]
        self.assertEqual(entry["file"], "bigboss.json")
        self.assertEqual(entry["pkgCount"], 1)
        self.assertEqual(entry["sha256"], hashlib.sha256(raw).hexdigest())
        self.assertEqual(entry["bytes"], len(raw))

    def test_manifest_partial_false_without_missing(self) -> None:
        repo = _repo("bigboss")
        tuples = [["com.a", "A", "1.0", "", "", "", "", "", "debs/a.deb", 10, "", "", "iphoneos-arm"]]
        with tempfile.TemporaryDirectory() as tmp:
            out = pathlib.Path(tmp)
            bi.write_outputs(out, [repo], {"bigboss": (tuples, "2026-12-24T00:00:00+00:00")})
            manifest = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
        self.assertFalse(manifest["partial"])
        self.assertEqual(manifest["missingRepos"], [])
        self.assertEqual(manifest["repos"][0]["fetchedAt"], "2026-12-24T00:00:00+00:00")


if __name__ == "__main__":
    unittest.main()