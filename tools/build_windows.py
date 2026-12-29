"""Build and inspect a fresh AppGroup Fusion tree. No UI, installation, group writes or real hosts."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
from xml.etree import ElementTree as ET
from zipfile import ZipFile, ZIP_DEFLATED

SOURCE = Path(__file__).resolve().parents[1]
VERSION = ET.parse(SOURCE / "upstream/AppGroup/AppGroup/AppGroup.csproj").findtext(".//ReleaseVersion")
BUNDLE = f"AppGroup-Fusion-{VERSION}-win-x64"
INSTALLER = f"AppGroup-Setup-v{VERSION}-x64.exe"
SIGNAL = "EmbedExtensions: 7 extensions, 21 files, 8 resource files, 0 root xbf"
CHECKS = ["tests/popup/check_popup.py", "tests/tray/check_tray.py",
          "tests/strip/verify_strip.py", "tests/settings/check.py", "tests/release/check_package.py"]


def require(value, message):
    if not value:
        raise RuntimeError(message)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def payload(folder):
    require(folder.is_dir(), f"Missing folder {folder}")
    result = {}
    for path in sorted(folder.rglob("*")):
        require(not path.is_symlink(), f"Unexpected link {path}")
        if not path.is_file():
            continue
        member = path.relative_to(folder).as_posix()
        require(member.isascii() and "\\" not in member, f"Invalid archive name {member!r}")
        require(member.split("/")[0].lower() != "config", f"Refusing to ship user data {member}")
        result[member] = path
    require(result and len(set(k.lower() for k in result)) == len(result), "Empty or ambiguous file list")
    return result


def package(folder, archive, prefix):
    require(prefix.isascii() and prefix and "/" not in prefix and "\\" not in prefix and prefix not in (".",".."), "Invalid prefix")
    entries = {prefix + "/" + n: p for n, p in payload(folder).items()}
    with ZipFile(archive, "x", compression=ZIP_DEFLATED, compresslevel=9) as z:
        for name, file in entries.items():
            z.write(file, name)
    with ZipFile(archive, "r") as z:
        require(z.namelist() == list(entries) and z.testzip() is None, "ZIP integrity failure")
        for name, file in entries.items():
            with z.open(name) as item:
                require(hashlib.file_digest(item, "sha256").hexdigest() == sha(file), f"Archive mismatch {name}")
    return len(entries)


def check_pe(path, machine):
    with path.open("rb") as f:
        require(f.read(2) == b"MZ", str(path))
        f.seek(0x3C)
        f.seek(struct.unpack("<I", f.read(4))[0])
        require(f.read(4) == b"PE\0\0" and struct.unpack("<H", f.read(2))[0] == machine,
                f"Incorrect machine architecture {path}")


def source_check(root):
    app = root / "upstream/AppGroup/AppGroup"
    project = ET.parse(app / "AppGroup.csproj")
    for name in ("ReleaseVersion", "Version", "FileVersion", "AssemblyVersion"):
        expected = VERSION + (".0" if name in ("FileVersion", "AssemblyVersion") else "")
        require(project.findtext(".//" + name) == expected, name)
    require(ET.parse(app / "Package.appxmanifest").find("{*}Identity").get("Version") == VERSION + ".0", "MSIX version")
    for manifest in (app / "app.manifest", root / "upstream/RightGravityStrip/app.manifest"):
        require(ET.parse(manifest).find("{*}assemblyIdentity").get("version") == VERSION + ".0", str(manifest))
    extensions = [r.attrib["Include"] for r in project.findall(".//ProjectReference") if r.get("OutputItemType") == "ExtensionDll"]
    require(len(set(extensions)) == 7 and all((app / ext.replace("\\","/")).is_file() for ext in extensions),
            "Extension project references")
    for file in root.rglob("*"):
        if file.suffix in (".csproj", ".vcxproj", ".xaml", ".manifest", ".appxmanifest"):
            ET.parse(file)
    iss = (root / "installer/AppGroupUnified.iss").read_text(encoding="utf-8-sig")
    ps = (root / "installer/Install-AppGroupFusion.ps1").read_text(encoding="utf-8-sig")
    require(f'#define MyAppVersion "{VERSION}"' in iss and f'$Version = "{VERSION}"' in ps, "Installer versions")
    require("taskkill" not in (iss+ps).lower() and "stop-process" not in ps.lower(), "Unsafe upgrade")
    require("PrepareToInstall" in iss and "InitializeUninstall" in iss and "Assert-FusionClosed" in ps, "Installer guard")
    for f in ("licenses/LICENSE-AppGroup-MIT.txt","licenses/LICENSE-RBTray-GPL2.txt","upstream/rbtray/LICENSE.txt",
              "upstream/rbtray/TrayPolicy.h","upstream/rbtray/RBTray.sln"):
        require((root / f).is_file(), f)
    print(f"PASS Fusion {VERSION} versions, XML, 7 extension projects, notices and installer guards", flush=True)


def build(stage, toolset, iscc):
    require(os.name == "nt", "Windows x64 with .NET 8, the VS x64 developer shell and Inno Setup 6 is required.")
    require(stage.is_absolute() and str(stage).isascii() and len(str(stage)) <= 40 and not stage.exists(),
            "Choose a NEW short absolute ASCII path, e.g. D:\\AF212")
    require(not stage.is_relative_to(SOURCE) and not SOURCE.is_relative_to(stage), "Keep the stage outside the input.")
    for cmd in ("dotnet", "MSBuild.exe", "cl.exe", iscc):
        require(shutil.which(cmd), f"Missing {cmd}. Run in the x64 Native Tools Command Prompt.")
    stage.mkdir(parents=True)
    logs = stage / "TEST_EVIDENCE"
    logs.mkdir()
    # Build nothing in the supplied copy. Reject non-ASCII names before compilation.
    skip = shutil.ignore_patterns(".git", ".vs", "bin", "obj", "native_artifacts","config","__pycache__","*.log","x64","x86")
    for part in ("upstream", "installer", "licenses", "tests", "tools"):
        shutil.copytree(SOURCE / part, stage / part, ignore=skip)
    payload(stage)
    source_check(stage)
    dist = stage / "dist"
    dist.mkdir()
    native = stage / "upstream/AppGroup/AppGroup/native_artifacts"
    native.mkdir()
    env = os.environ.copy()
    env.update(PYTHONUTF8="1", DOTNET_CLI_UI_LANGUAGE="en", DOTNET_NOLOGO="1")
    # Keep build-generated dependency cache paths short even for non-ASCII user profiles.
    env["NUGET_PACKAGES"] = os.environ.get("AF_NUGET_PACKAGES") or str(stage / "nuget")
    if not (stage / "NuGet.config").exists():
        cfg = '<?xml version="1.0" encoding="utf-8"?>\n<configuration><packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" /></packageSources></configuration>\n'
        (stage / "NuGet.config").write_text(cfg, encoding="utf-8")
    for key in ("TEMP", "TMP"):
        env[key] = str(stage / "tmp")
    (stage / "tmp").mkdir()
    (stage / "global.json").write_text(json.dumps({"sdk":{"version":"8.0.100","rollForward":"latestFeature"}}),encoding="ascii")

    def run(label, *args):
        args = [str(a) for a in args]
        log = logs / (label + ".log")
        command = subprocess.list2cmdline(args)
        print(command, flush=True)
        with log.open("wb") as out:
            out.write((f"cwd={stage}\n{command}\n").encode())
            out.flush()
            result = subprocess.run(args, cwd=stage, env=env, stdout=out, stderr=subprocess.STDOUT, check=False)
            out.write(f"\nexit={result.returncode}\n".encode())
        require(result.returncode == 0, f"{label} failed. See {log}")
        return log

    run("00-tools", "dotnet", "--info")
    for n, check in enumerate(CHECKS):
        run(f"01-check-{n}", sys.executable, "-B", check)
    run("02-languages", sys.executable, "-B", "upstream/AppGroup/tools/check_languages.py",
        "upstream/AppGroup/AppGroup/Languages")
    run("03-policy-build", "cl.exe", "/nologo", "/std:c++14", "/EHsc", "/W4", "tests/tray/PolicyTests.cpp",
        "/Fe:PolicyTests.exe")
    run("04-policy-test", stage / "PolicyTests.exe")
    for key in ("popup","tray","settings"):
        run("05-"+key, "dotnet", "run", "-c", "Release", "--project", f"tests/{key}/{key.title()}Probe.csproj")
    # Capture corresponding GPL sources before any build can add compiler output.
    gpl = dist / "rbtray-source.zip"
    package(stage / "upstream/rbtray", gpl, "rbtray")
    for arch, width, machine in (("x64", "64", 0x8664), ("x86", "32", 0x14c)):
        run("06-rbtray-"+arch, "MSBuild.exe", "upstream/rbtray/RBTray.sln", "-t:Rebuild",
            "-p:Configuration=Release", "-p:Platform="+arch, "-p:PlatformToolset="+toolset, "-m:1")
        for file, dest in (("RBTray.exe","AppGroupTrayHost"+width+".exe"), ("RBHook.dll","RBHook"+width+".dll")):
            binary = stage / "upstream/rbtray" / arch / file
            check_pe(binary, machine)
            shutil.copy2(binary, native / dest)

    helper = stage / "strip"
    run("07-strip", "dotnet", "build", "upstream/RightGravityStrip/RightGravityStrip.csproj", "-c", "Release",
        "-p:Platform=x64", "-o", helper)
    (native / "rightstrip").mkdir()
    for filename in ("RightGravityStrip.exe", "RightGravityStrip.exe.config"):
        shutil.copy2(helper / filename, native / "rightstrip" / filename)
    check_pe(helper / "RightGravityStrip.exe", 0x8664)
    run("08-strip-logic", helper / "RightGravityStrip.exe", "--test-logic")

    project = "upstream/AppGroup/AppGroup/AppGroup.csproj"
    options = ["-p:Platform=x64","-p:EnableCoreMrtTooling=false","-p:PublishReadyToRun=false"]
    run("09-debug","dotnet","build",project,"-c","Debug",*options)
    release = dist / BUNDLE
    log = run("10-release-publish","dotnet","publish",project,"-c","Release","-r","win-x64",
              "--self-contained","true","-o",release,*options)
    require(SIGNAL.encode() in log.read_bytes(), "Unexpected embed counts. Inspect " + str(log))
    check_pe(release / "AppGroup.exe", 0x8664)
    require((release / "System.Private.CoreLib.dll").is_file(), "Missing self-contained runtime")
    run("11-embedded","dotnet","run","--no-build","-c","Release","--project","tests/popup/PopupProbe.csproj",
        "--","--published",release,VERSION)
    for member, src in payload(native).items():
        require(sha(src) == sha(release / "native" / member), "Published native file differs " + member)
    (logs / "12-native.tsv").write_text("path\tbytes\tsha256\n" + "".join(
        f"{p}\t{p.stat().st_size}\t{sha(p)}\n" for p in payload(release / "native").values()),encoding="utf-8")
    shutil.copytree(stage / "licenses",release / "licenses")
    shutil.copy2(gpl,release / "licenses" / gpl.name)
    shutil.copy2(stage / "installer/Install-AppGroupFusion.ps1",release)
    shutil.copy2(stage / "installer/README.md",release)
    portable = dist / (BUNDLE + ".zip")
    count = package(release,portable,BUNDLE)
    run("13-inno", iscc, stage / "installer/AppGroupUnified.iss")
    files = [portable,dist / INSTALLER,gpl]
    rows = [(p,p.stat().st_size,sha(p)) for p in files]
    require(all(n > 0 and sha(p) == digest for p,n,digest in rows), "Final checksum mismatch")
    (dist / "SHA256SUMS.txt").write_text("".join(f"{digest}  {p.name}\n" for p,n,digest in rows),encoding="ascii")
    report = "path\tbytes\tsha256\n" + "".join(f"{p}\t{n}\t{digest}\n" for p,n,digest in rows)
    (dist / "RELEASE.tsv").write_text(report,encoding="ascii")
    print(f"PASS {count} portable entries verified. No install, real hosts or popup run.\n{report}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--stage", type=Path, help=r"Fresh ASCII path outside sources, e.g. D:\AF212")
    parser.add_argument("--toolset", default="v145", help="VS platform toolset")
    parser.add_argument("--iscc", default="ISCC.exe", help="Inno Setup compiler on PATH or absolute path")
    parser.add_argument("--check-only", action="store_true")
    opt = parser.parse_args()
    if sys.version_info < (3,11) or not __debug__:
        parser.error("Use Python 3.11 or later without -O.")
    if opt.check_only:
        source_check(SOURCE)
    elif opt.stage:
        build(opt.stage, opt.toolset, opt.iscc)
    else:
        parser.error("Specify --stage or --check-only")
