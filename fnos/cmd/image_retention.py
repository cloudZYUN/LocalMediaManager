#!/usr/bin/python3
"""Best-effort retention for LMM release image tags after a successful upgrade.

This helper is deliberately narrower than a general Docker cleanup tool.  It
only considers the three versioned LMM repositories, keeps the target release
and two newest discovered releases, and never makes cleanup failure fatal.
"""
import pathlib
import re
import subprocess

DOCKER = "/usr/bin/docker"
REGISTRY = "ghcr.io/xiaoxuan19911030-commits/"
SERVICES = (
    "localmediamanager-server",
    "localmediamanager-gateway",
    "localmediamanager-remote-edge",
)
REF_RE = re.compile(
    r"^" + re.escape(REGISTRY) + r"(localmediamanager-(?:server|gateway|remote-edge)):([0-9]+\.[0-9]+\.[0-9]+(?:-[0-9]+)?)$"
)


def run(args, timeout=20):
    return subprocess.run(
        [DOCKER, *args],
        text=True,
        capture_output=True,
        timeout=timeout,
        env={"PATH": "/usr/sbin:/usr/bin:/sbin:/bin"},
    )


def target_refs(compose_path=None):
    path = pathlib.Path(compose_path or pathlib.Path(__file__).with_name("media-auth.compose.yaml"))
    try:
        text = path.read_text(encoding="utf-8")
    except OSError:
        return set()
    return {
        match.group(0)
        for line in text.splitlines()
        for match in [REF_RE.match(line.strip().removeprefix("image:").strip())]
        if match
    }


def list_lmm_refs():
    refs = set()
    for service in SERVICES:
        result = run([
            "image",
            "ls",
            "--filter",
            "reference=" + REGISTRY + service + ":*",
            "--format",
            "{{.Repository}}:{{.Tag}}",
        ])
        if result.returncode:
            return None
        refs.update(
            line.strip()
            for line in result.stdout.splitlines()
            if REF_RE.match(line.strip())
        )
    return refs


def container_uses(reference):
    try:
        result = run(["ps", "-a", "--filter", "ancestor=" + reference, "--quiet"])
    except (OSError, subprocess.TimeoutExpired):
        return True
    return result.returncode != 0 or bool(result.stdout.strip())


def remove(reference):
    try:
        return run(["image", "rm", reference]).returncode == 0
    except (OSError, subprocess.TimeoutExpired):
        return False


def cleanup(compose_path=None, keep_history=2):
    """Remove only old, unused LMM release tags; always return success."""
    try:
        current = target_refs(compose_path)
        if not current:
            return []
        available = list_lmm_refs()
        if available is None:
            return []
        versions = sorted(
            {REF_RE.match(ref).group(2) for ref in available},
            key=lambda value: tuple(int(part) for part in value.split(".")),
            reverse=True,
        )
        keep_versions = set(versions[: keep_history + 1])
        keep_versions.update(REF_RE.match(ref).group(2) for ref in current)
        removed = []
        for reference in sorted(available):
            match = REF_RE.match(reference)
            if not match or match.group(2) in keep_versions or reference in current:
                continue
            if container_uses(reference):
                continue
            if remove(reference):
                removed.append(reference)
        return removed
    except Exception:
        # Retention is post-success housekeeping.  Never turn a successful
        # App Center upgrade into a failed upgrade because Docker cleanup is
        # unavailable or a tag is already gone.
        return []


if __name__ == "__main__":
    cleanup()
    raise SystemExit(0)
