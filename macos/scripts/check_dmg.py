#!/usr/bin/env python3
"""Verify the mounted delivery image and the copied application, including paths with spaces."""
import argparse
import os
from pathlib import Path
import plistlib
import subprocess
import tempfile
import time
from validate_bundle import validate

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--arch", choices=["arm64", "x64"], required=True)
args = parser.parse_args()
root = Path(__file__).resolve().parents[2]
package = Path((root / f"macos/artifacts/latest-{args.arch}.txt").read_text().strip())
subprocess.run(["hdiutil", "verify", str(package)], check=True)
# DiskImages can briefly reject a new image while the CI host releases a device.
# Retry only explicit resource-busy failures, never corrupt/invalid images.
for attempt in range(5):
    attached = subprocess.run(["hdiutil", "attach", "-readonly", "-nobrowse", "-plist", str(package)],
                              capture_output=True, env={**os.environ, "LC_ALL": "C"})
    if attached.returncode == 0:
        break
    diagnostic = attached.stderr.decode("utf-8", errors="replace")
    if attempt == 4 or not any(message in diagnostic for message in ("Resource temporarily unavailable", "Resource busy")):
        raise RuntimeError("DMG mount failed: " + diagnostic)
    print(f"DiskImages temporarily busy; retry {attempt + 1}/4", flush=True)
    time.sleep(2 * (attempt + 1))
mounted = plistlib.loads(attached.stdout)
mounts = [entry for entry in mounted["system-entities"] if "mount-point" in entry]
assert len(mounts) == 1
volume = Path(mounts[0]["mount-point"])
try:
    assert (volume / "Applications").is_symlink()
    assert (volume / "Applications").readlink() == Path("/Applications")
    assert (volume / "安装说明.txt").read_bytes() == (root / "docs/macos-installation.txt").read_bytes(), "DMG 安装说明缺失或与下载文档不一致"
    source = volume / "Star Codex Switcher.app"
    destination = Path(tempfile.mkdtemp(prefix="star-mac-install-中文 空格-")) / source.name
    subprocess.run(["ditto", str(source), str(destination)], check=True)
    validate(destination, args.arch)
    # A replacement of the .app is the same operation used for a manual upgrade.
    subprocess.run(["ditto", str(source), str(destination)], check=True)
    subprocess.run(["codesign", "--verify", "--deep", "--strict", str(destination)], check=True)
    print("PASS: mounted DMG, Chinese installation guide, Applications entry, copied app and replacement installation.")
finally:
    subprocess.run(["hdiutil", "detach", str(volume)], check=True)
