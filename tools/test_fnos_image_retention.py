"""Isolation tests for best-effort LMM image retention."""
import importlib.util
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("image_retention", ROOT / "fnos/cmd/image_retention.py")
g = importlib.util.module_from_spec(spec)
spec.loader.exec_module(g)


class ImageRetentionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.compose = Path(self.temp.name) / "media-auth.compose.yaml"
        self.compose.write_text("\n".join([
            "services:",
            "  server:",
            "    image: ghcr.io/xiaoxuan19911030-commits/localmediamanager-server:2.3.8",
            "  gateway:",
            "    image: ghcr.io/xiaoxuan19911030-commits/localmediamanager-gateway:2.3.8",
            "  edge:",
            "    image: ghcr.io/xiaoxuan19911030-commits/localmediamanager-remote-edge:2.3.8",
            "",
        ]), encoding="utf-8")

    def tearDown(self):
        self.temp.cleanup()

    def test_prerelease_release_tag_is_recognized(self):
        self.compose.write_text("\n".join([
            "services:",
            "  server:",
            "    image: ghcr.io/xiaoxuan19911030-commits/localmediamanager-server:3.5.7-1",
            "  gateway:",
            "    image: ghcr.io/xiaoxuan19911030-commits/localmediamanager-gateway:3.5.7-1",
            "  edge:",
            "    image: ghcr.io/xiaoxuan19911030-commits/localmediamanager-remote-edge:3.5.7-1",
            "",
        ]), encoding="utf-8")
        self.assertEqual(g.target_refs(self.compose), {
            f"{g.REGISTRY}localmediamanager-server:3.5.7-1",
            f"{g.REGISTRY}localmediamanager-gateway:3.5.7-1",
            f"{g.REGISTRY}localmediamanager-remote-edge:3.5.7-1",
        })

    def test_keeps_current_and_two_newest_versions(self):
        refs = {f"{g.REGISTRY}{service}:{version}" for service in g.SERVICES for version in ("2.3.8", "2.3.7", "2.3.6", "2.3.5")}
        removed = []
        def fake_run(args, timeout=20):
            if args[:2] == ["image", "ls"]:
                return subprocess.CompletedProcess(args, 0, "\n".join(sorted(refs)) + "\n", "")
            if args[:2] == ["ps", "-a"]:
                return subprocess.CompletedProcess(args, 0, "", "")
            if args[:2] == ["image", "rm"]:
                removed.append(args[2])
                return subprocess.CompletedProcess(args, 0, "", "")
            raise AssertionError(args)
        with patch.object(g, "run", side_effect=fake_run):
            result = g.cleanup(self.compose)
        expected = sorted(ref for ref in refs if ref.endswith(":2.3.5"))
        self.assertEqual(result, expected)
        self.assertEqual(removed, expected)

    def test_running_container_is_never_removed(self):
        old = f"{g.REGISTRY}localmediamanager-server:2.3.5"
        refs = {old, f"{g.REGISTRY}localmediamanager-server:2.3.8"}
        removed = []
        def fake_run(args, timeout=20):
            if args[:2] == ["image", "ls"]:
                return subprocess.CompletedProcess(args, 0, "\n".join(sorted(refs)) + "\n", "")
            if args[:2] == ["ps", "-a"]:
                return subprocess.CompletedProcess(args, 0, "container-id\n" if args[-1] == old else "", "")
            if args[:2] == ["image", "rm"]:
                removed.append(args[2])
                return subprocess.CompletedProcess(args, 0, "", "")
            raise AssertionError(args)
        with patch.object(g, "run", side_effect=fake_run):
            self.assertEqual(g.cleanup(self.compose), [])
        self.assertEqual(removed, [])

    def test_partial_image_listing_skips_all_cleanup(self):
        def fake_run(args, timeout=20):
            if args[:2] == ["image", "ls"]:
                if "localmediamanager-gateway:*" in args:
                    return subprocess.CompletedProcess(args, 1, "", "daemon unavailable")
                return subprocess.CompletedProcess(args, 0, "ghcr.io/xiaoxuan19911030-commits/localmediamanager-server:2.3.5\n", "")
            if args[:2] == ["image", "rm"]:
                raise AssertionError("cleanup must stop when one service listing fails")
            raise AssertionError(args)
        with patch.object(g, "run", side_effect=fake_run):
            self.assertEqual(g.cleanup(self.compose), [])
    def test_docker_failure_is_nonfatal_and_does_not_use_compose(self):
        with patch.object(g, "run", side_effect=OSError("docker unavailable")):
            self.assertEqual(g.cleanup(self.compose), [])
        source = (ROOT / "fnos/cmd/image_retention.py").read_text(encoding="utf-8")
        self.assertNotIn('["compose"', source)
        self.assertNotIn('["image", "pull"', source)
        self.assertNotIn('["image", "load"', source)
        self.assertNotIn('["image", "prune"', source)


if __name__ == "__main__":
    unittest.main()