#!/usr/bin/env python3
"""Build one native macOS package. Never commits, publishes or cleans old packages."""
import argparse
import hashlib
import os
from pathlib import Path
import platform
import plistlib
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
BUNDLE_ID = "com.evenstar.star-codex-switcher"
MIN_OS = "15.0"


def run(*args, capture=False, **kwargs):
    result = subprocess.run([str(arg) for arg in args], cwd=ROOT, check=True, text=True,
                            stdout=subprocess.PIPE if capture else None, **kwargs)
    return result.stdout.strip() if capture else None


def plist(path, values):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(plistlib.dumps(values))


def info(version, executable, name, identifier):
    return dict(CFBundleIdentifier=identifier, CFBundleName=name, CFBundleDisplayName=name,
                CFBundleExecutable=executable, CFBundlePackageType="APPL",
                CFBundleVersion=version, CFBundleShortVersionString=version,
                CFBundleDevelopmentRegion="zh_CN", CFBundleLocalizations=["zh_CN"],
                LSMinimumSystemVersion=MIN_OS, NSHighResolutionCapable=True)


def macho_files(root):
    for path in root.rglob("*"):
        if path.is_file() and not path.is_symlink():
            with path.open("rb") as stream:
                magic = stream.read(4)
            if magic in (b"\xcf\xfa\xed\xfe", b"\xfe\xed\xfa\xcf", b"\xca\xfe\xba\xbe", b"\xbe\xba\xfe\xca"):
                yield path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--arch", choices=["arm64", "x64"], required=True)
    parser.add_argument("--distribution", action="store_true", help="Requires own Developer ID, notarization and updater key; never uploads a release")
    args = parser.parse_args()
    if platform.system() != "Darwin":
        parser.error("必须在对应芯片的 macOS 主机运行。")
    native = "arm64" if platform.machine() == "arm64" else "x64"
    if args.arch != native:
        parser.error("必须使用对应芯片原生构建和验证；不使用 Rosetta，也不生成 Universal。")
    swift_arch = "arm64" if args.arch == "arm64" else "x86_64"
    swift_version = run("swift", "--version", capture=True)
    version_match = re.search(r"Swift version (\d+)\.(\d+)", swift_version)
    if not version_match or tuple(map(int, version_match.groups())) < (6, 2):
        parser.error("需要 Swift 6.2 或更新版本。")
    if not run("dotnet", "--version", capture=True).startswith("10."):
        parser.error("需要 .NET 10 SDK。")
    version = ET.parse(ROOT / "windows/Directory.Build.props").findtext(".//Version")
    if not version or not re.fullmatch(r"\d+\.\d+\.\d+", version):
        parser.error("项目版本号无效。")
    identity = os.environ.get("MACOS_SIGNING_IDENTITY", "-")
    key = os.environ.get("SPARKLE_PUBLIC_KEY", "")
    feed = os.environ.get("SPARKLE_FEED_URL", "")
    notary = os.environ.get("MACOS_NOTARY_PROFILE", "")
    if args.distribution and (not identity.startswith("Developer ID Application:") or not key or not notary):
        parser.error("正式包需要自己的 Developer ID、更新公钥和已配置的公证凭据。")
    if bool(key) != bool(feed) or (feed and (not feed.startswith("https://") or not feed.endswith(f"appcast-{args.arch}.xml"))):
        parser.error("更新公钥与地址必须同时配置，地址必须匹配当前芯片的独立 appcast。")
    artifacts = ROOT / "macos/artifacts"
    artifacts.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix=f"build-{args.arch}-", dir=artifacts))
    app = work / "image/Star Codex Switcher.app"
    contents = app / "Contents"
    executable = contents / "MacOS/StarCodexSwitcher"
    backend_app = contents / "Helpers/StarSwitcherBackend.app"
    backend = backend_app / "Contents/MacOS"
    resources = contents / "Resources"
    frameworks = contents / "Frameworks"
    for directory in [executable.parent, backend, resources, frameworks]:
        directory.mkdir(parents=True)
    build_args = ["--configuration", "release", "--arch", swift_arch]
    run("swift", "build", *build_args, "--product", "SwitcherHost")
    run("swift", "build", *build_args, "--product", "StarCodexSwitcher")
    binary = Path(run("swift", "build", *build_args, "--show-bin-path", capture=True))
    run("dotnet", "publish", "macos/Bridge/StarSwitcherBridge.csproj", "-c", "Release", "-r", f"osx-{args.arch}",
        "--self-contained", "true", "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=false", "-p:DebugType=None", "-o", backend)
    shutil.copy2(binary / "StarCodexSwitcher", executable)
    shutil.copy2(binary / "SwitcherHost", backend / "SwitcherHost")
    sparkle = binary / "Sparkle.framework"
    if not sparkle.exists():
        candidates = list((ROOT / ".build/artifacts").glob("**/macos-*/Sparkle.framework"))
        if len(candidates) != 1:
            raise RuntimeError("无法确定已锁定版本的 Sparkle framework。")
        sparkle = candidates[0]
    shutil.copytree(sparkle.resolve(), frameworks / "Sparkle.framework", symlinks=True)
    run("install_name_tool", "-add_rpath", "@executable_path/../Frameworks", executable)
    run("install_name_tool", "-add_rpath", "@executable_path/../Frameworks", backend / "SwitcherHost")
    # New Swift runtime compatibility libraries, if needed, travel inside each app.
    for binary_path, destination in [(executable, frameworks), (backend / "SwitcherHost", backend_app / "Contents/Frameworks")]:
        destination.mkdir(exist_ok=True)
        run("xcrun", "swift-stdlib-tool", "--copy", "--scan-executable", binary_path, "--platform", "macosx", "--destination", destination)
    app_info = info(version, "StarCodexSwitcher", "Star Codex Switcher", BUNDLE_ID)
    app_info.update(CFBundleIconFile="AppIcon", NSPrincipalClass="NSApplication", LSApplicationCategoryType="public.app-category.developer-tools")
    if key:
        app_info.update(SUPublicEDKey=key, SUFeedURL=feed, SUEnableAutomaticChecks=True, SUScheduledCheckInterval=7200)
    plist(contents / "Info.plist", app_info)
    helper_info = info(version, "StarSwitcherBridge", "StarSwitcherBackend", BUNDLE_ID + ".backend")
    helper_info.update(LSUIElement=True)
    plist(backend_app / "Contents/Info.plist", helper_info)
    iconset = work / "AppIcon.iconset"
    iconset.mkdir()
    for size in [16, 32, 128, 256, 512]:
        for scale in [1, 2]:
            name = f"icon_{size}x{size}{'@2x' if scale == 2 else ''}.png"
            run("sips", "-z", size * scale, size * scale, ROOT / "assets/star-codex-switcher-logo.png", "--out", iconset / name, capture=True)
    run("iconutil", "-c", "icns", iconset, "-o", resources / "AppIcon.icns")
    for name in ["codex.png", "antigravity.png"]:
        shutil.copy2(ROOT / "resources/platforms" / name, resources / name)
    for name in ["LICENSE", "THIRD_PARTY_NOTICES.md"]:
        source = ROOT / name
        if source.is_file():
            shutil.copy2(source, resources / name)
    licenses = resources / "Licenses"
    licenses.mkdir()
    for name in ["DotNet-LICENSE.txt", "DotNet-THIRD-PARTY-NOTICES.txt", "Swift-LICENSE.txt", "ZstdSharp-LICENSE.txt"]:
        shutil.copy2(ROOT / "windows/licenses" / name, licenses / name)
    sparkle_license = ROOT / ".build/checkouts/Sparkle/LICENSE"
    if not sparkle_license.is_file():
        raise RuntimeError("Sparkle 许可证缺失，停止打包。")
    shutil.copy2(sparkle_license, licenses / "Sparkle-LICENSE.txt")
    # No fat Mach-O remains, including embedded dependencies. Separate chip packages.
    for binary_path in macho_files(app):
        archs = run("lipo", "-archs", binary_path, capture=True).split()
        if swift_arch not in archs:
            raise RuntimeError(f"组件缺少目标架构：{binary_path.name}")
        if len(archs) > 1:
            thin = binary_path.with_name(binary_path.name + ".thin")
            run("lipo", binary_path, "-thin", swift_arch, "-output", thin)
            thin.chmod(binary_path.stat().st_mode)
            thin.replace(binary_path)
    jit = work / "backend-entitlements.plist"
    plist(jit, {"com.apple.security.cs.allow-jit": True})
    signing = ["--force", "--sign", identity]
    if identity != "-":
        signing += ["--timestamp", "--options", "runtime"]
    # Managed DLLs/config are bundled into the apphost. Current .NET macOS packs
    # link CoreCLR into singlefilehost; any remaining native libraries stay beside
    # it (no first-launch extraction). MacOS contains native code only.
    if any(path.suffix in [".dll", ".json", ".pdb"] for path in backend.iterdir()):
        raise RuntimeError("后端仍有未打包的托管组件，停止签名。")
    # Sign from the inside out; signing a bundle's main executable also signs its
    # enclosing bundle, so defer these until all nested components are complete.
    nested = sorted((p for p in app.rglob("*") if p.is_dir() and not p.is_symlink() and p.suffix in [".app", ".xpc", ".framework"]), key=lambda p: len(p.parts), reverse=True)
    bundle_executables = set()
    for bundle in [*nested, app]:
        is_framework = bundle.suffix == ".framework"
        metadata = bundle / ("Resources/Info.plist" if is_framework else "Contents/Info.plist")
        executable_name = plistlib.loads(metadata.read_bytes())["CFBundleExecutable"]
        bundle_executables.add((bundle / (executable_name if is_framework else "Contents/MacOS/" + executable_name)).resolve())
    for binary_path in macho_files(app):
        if binary_path.resolve() not in bundle_executables:
            run("codesign", *signing, binary_path)
    for bundle in nested:
        extra = ["--entitlements", jit] if bundle == backend_app else []
        run("codesign", *signing, *extra, bundle)
    run("codesign", *signing, app)
    run("codesign", "--verify", "--deep", "--strict", app)
    if args.distribution:
        notarize = work / "notarization.zip"
        run("ditto", "-c", "-k", "--keepParent", app, notarize)
        run("xcrun", "notarytool", "submit", notarize, "--keychain-profile", notary, "--wait", "--timeout", "30m")
        run("xcrun", "stapler", "staple", app)
        run("xcrun", "stapler", "validate", app)
        run("spctl", "--assess", "--type", "execute", app)
    # Mounted DMG entry point matches Cockpit: drag the .app to Applications.
    (app.parent / "Applications").symlink_to("/Applications", target_is_directory=True)
    shutil.copy2(ROOT / "docs/macos-installation.txt", app.parent / "安装说明.txt")
    package = work / f"Star-Codex-Switcher-{version}-macos-{args.arch}{'' if args.distribution else '-preview'}.dmg"
    run("hdiutil", "create", "-volname", "Star Codex Switcher", "-srcfolder", app.parent, "-format", "UDZO", package)
    if args.distribution:
        run("codesign", *signing, package)
        run("xcrun", "notarytool", "submit", package, "--keychain-profile", notary, "--wait", "--timeout", "30m")
        run("xcrun", "stapler", "staple", package)
        run("xcrun", "stapler", "validate", package)
        run("spctl", "--assess", "--type", "open", "--context", "context:primary-signature", package)
    run("python3", "macos/scripts/validate_bundle.py", "--app", app, "--arch", args.arch)
    package.with_suffix(".dmg.sha256").write_text(hashlib.sha256(package.read_bytes()).hexdigest() + "  " + package.name + "\n")
    (artifacts / f"latest-{args.arch}.txt").write_text(str(package) + "\n")
    print(f"本地包：{package}\n正式签名公证：{'是' if args.distribution else '否，仅供验证'}\n未发布。")


if __name__ == "__main__":
    main()
