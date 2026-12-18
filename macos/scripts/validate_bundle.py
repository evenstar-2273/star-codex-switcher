#!/usr/bin/env python3
"""Inspect a packaged app, then exercise its real entry points with an empty store."""
import argparse
import json
import os
from pathlib import Path
import plistlib
import subprocess
import tempfile
import time
from build import BUNDLE_ID, MIN_OS, macho_files


def run(*args):
    return subprocess.check_output([str(x) for x in args], text=True).strip()


def validate(app, arch):
    contents = app / "Contents"
    info = plistlib.loads((contents / "Info.plist").read_bytes())
    assert info["CFBundleIdentifier"] == BUNDLE_ID
    assert info["CFBundleExecutable"] == "StarCodexSwitcher"
    assert info["LSMinimumSystemVersion"] == MIN_OS
    expected = "arm64" if arch == "arm64" else "x86_64"
    native = list(macho_files(app))
    assert native, "No native app executable"
    for binary in native:
        assert run("lipo", "-archs", binary).split() == [expected], f"Wrong architecture: {binary.name}"
        libraries = run("otool", "-L", binary).splitlines()[1:]
        for library in libraries:
            location = library.strip().split(" (", 1)[0]
            assert location.startswith(("/usr/lib/", "/System/Library/", "@rpath/", "@loader_path/", "@executable_path/")), f"External developer dependency: {binary.name}"
    run("codesign", "--verify", "--deep", "--strict", app)
    backend = contents / "Helpers/StarSwitcherBackend.app/Contents/MacOS"
    assert (backend / "SwitcherHost").is_file()
    # Current .NET macOS singlefilehost statically includes CoreCLR; a separate
    # libcoreclr.dylib is not required. Verify embedded framework assemblies and
    # execute the actual backend below with SDK/runtime discovery disabled.
    assert b"System.Private.CoreLib.dll" in (backend / "StarSwitcherBridge").read_bytes(), "Bundled .NET framework missing"
    assert (contents / "Resources/AppIcon.icns").is_file()
    for name in ["codex.png", "antigravity.png"]:
        assert (contents / "Resources" / name).read_bytes().startswith(b"\x89PNG\r\n\x1a\n")
    assert (contents / "Frameworks/Sparkle.framework").exists()
    root = Path(tempfile.mkdtemp(prefix="star-mac-smoke-")).resolve()
    environment = dict(os.environ)
    for key in ["DOTNET_ROOT", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64", "SDKROOT", "SWIFT_ROOT", "DYLD_LIBRARY_PATH", "DYLD_FRAMEWORK_PATH", "CODEX_CLI_PATH"]:
        environment.pop(key, None)
    environment.update(PATH="/usr/bin:/bin:/usr/sbin:/sbin", CODEX_HOME=str(root / "codex"),
                       CODEX_SWITCHER_DATA_HOME=str(root / "accounts"), STAR_MAC_SMOKE_REPORT=str(root / "ui-ready.json"))
    empty_runtime = root / "no-system-dotnet"
    empty_runtime.mkdir()
    environment.update(DOTNET_ROOT=str(empty_runtime), DOTNET_ROOT_ARM64=str(empty_runtime),
                       DOTNET_ROOT_X64=str(empty_runtime), DOTNET_MULTILEVEL_LOOKUP="0")
    # An empty store must initialize without Codex CLI, Codex Desktop, SDKs or login.
    bridge = subprocess.Popen([str(backend / "StarSwitcherBridge")], env=environment,
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    try:
        import selectors
        selector = selectors.DefaultSelector()
        selector.register(bridge.stdout, selectors.EVENT_READ)
        deadline = time.monotonic() + 35
        state = None
        while time.monotonic() < deadline:
            if not selector.select(timeout=1):
                continue
            line = bridge.stdout.readline()
            assert line, "Bridge exited before state"
            message = json.loads(line)
            assert message.get("kind") != "fatal", "Native bridge initialization failed"
            if message.get("kind") == "state":
                state = message["state"]
                if not state["isMutating"]:
                    break
        assert state is not None and not state.get("error") and not state["accounts"], "Fresh install must show an empty account list"
    finally:
        bridge.stdin.close()
        try:
            bridge.wait(timeout=12)
        except subprocess.TimeoutExpired:
            bridge.kill()
            bridge.wait()
            raise AssertionError("Bridge must shut down on application exit")
    assert bridge.returncode == 0
    # Preserve an unrelated user setting across opening the actual packaged UI.
    marker = root / "accounts/upgrade-preservation.txt"
    marker.write_text("PRESERVE-USER-DATA")
    app_process = subprocess.Popen([str(contents / "MacOS/StarCodexSwitcher"), "--smoke-test"], env=environment,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)
    try:
        _, diagnostics = app_process.communicate(timeout=40)
        assert app_process.returncode == 0, "Packaged SwiftUI entry point failed: " + diagnostics[-3000:]
    except subprocess.TimeoutExpired:
        app_process.terminate()
        app_process.wait(timeout=5)
        raise AssertionError("Native UI startup did not complete")
    report = json.loads((root / "ui-ready.json").read_text())
    assert report["accounts"] == 0 and report["antigravity"] == 0 and report["ready"] is True and report["error"] is None
    deadline = time.monotonic() + 12
    while time.monotonic() < deadline:
        result = subprocess.run(["/bin/ps", "-p", str(report["backendPID"]), "-o", "stat="], capture_output=True, text=True)
        if result.returncode != 0 or not result.stdout.strip() or result.stdout.strip().startswith("Z"):
            break
        time.sleep(0.2)
    else:
        raise AssertionError("The packaged app left an account backend running after exit")
    assert marker.read_text() == "PRESERVE-USER-DATA"
    print(f"PASS: {arch}, {len(native)} native components; bundled runtime, clean startup, native window and preserved data.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--arch", choices=["arm64", "x64"], required=True)
    arguments = parser.parse_args()
    validate(arguments.app.resolve(), arguments.arch)
