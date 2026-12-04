#!/usr/bin/env python3
"""Verify the mounted delivery image and the copied application, including paths with spaces."""
import argparse
from pathlib import Path
import plistlib
import subprocess
import tempfile
from validate_bundle import validate

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--arch", choices=["arm64", "x64"], required=True)
args = parser.parse_args()
root = Path(__file__).resolve().parents[2]
package = Path((root / f"macos/artifacts/latest-{args.arch}.txt").read_text().strip())
mounted = plistlib.loads(subprocess.check_output(["hdiutil", "attach", "-readonly", "-nobrowse", "-plist", str(package)]))
mounts = [entry for entry in mounted["system-entities"] if "mount-point" in entry]
assert len(mounts) == 1
volume = Path(mounts[0]["mount-point"])
try:
    assert (volume / "Applications").is_symlink()
    assert (volume / "Applications").readlink() == Path("/Applications")
    source = volume / "Star Codex Switcher.app"
    destination = Path(tempfile.mkdtemp(prefix="star-mac-install-中文 空格-")) / source.name
    subprocess.run(["ditto", str(source), str(destination)], check=True)
    validate(destination, args.arch)
    # A replacement of the .app is the same operation used for a manual upgrade.
    subprocess.run(["ditto", str(source), str(destination)], check=True)
    subprocess.run(["codesign", "--verify", "--deep", "--strict", str(destination)], check=True)
    print("PASS: mounted DMG, Applications entry, copied app and replacement installation.")
finally:
    subprocess.run(["hdiutil", "detach", str(volume)], check=True)
