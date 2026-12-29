"""Exercise the production archive writer on corresponding source and isolated fixtures."""
import sys
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZipFile

root = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(root / "tools"))
from build_windows import package, payload, check_pe

def rejects(test):
    try:
        test()
    except RuntimeError:
        return
    raise AssertionError("An invalid input was accepted")

with TemporaryDirectory(prefix="fusion-pack-") as d:
    base = Path(d)
    check = base / "sample"
    check.mkdir()
    rejects(lambda: payload(check))
    rejects(lambda: payload(base / "missing"))
    (check / "ConFig").mkdir()
    (check / "ConFig/settings.json").write_text("{}", encoding="ascii")
    rejects(lambda: payload(check))
    rejects(lambda: check_pe(check / "ConFig/settings.json", 0x8664))
    print("PASS missing folder, empty folder, user config and non-PE rejection")

    source = root / "upstream/rbtray"
    archive = base / "rbtray-source.zip"
    for name in ["..", "a/b", "a\\b", "", "\u00e9"]:
        rejects(lambda: package(source, archive, name))
    if archive.exists():
        raise AssertionError("Invalid prefix left an archive")
    print("PASS prefix checks including non-ASCII")
    duplicate = base / "case"
    duplicate.mkdir()
    for name in ("test.txt", "TEST.txt"):
        (duplicate / name).touch()
    if len(list(duplicate.iterdir())) == 2:
        rejects(lambda: payload(duplicate))
        print("PASS case collision rejection")
    else:
        print("SKIP case collision fixture on case-insensitive filesystem")
    count = package(source, archive, "rbtray")
    with ZipFile(archive) as z:
        expected = {"rbtray/" + f.relative_to(source).as_posix(): f for f in source.rglob("*") if f.is_file()}
        assert count == len(expected) and set(z.namelist()) == set(expected)
        assert "rbtray/LICENSE.txt" in expected and "rbtray/TrayPolicy.h" in expected
        assert all(z.read(member) == f.read_bytes() for member, f in expected.items())
        assert z.testzip() is None
    print(f"PASS RBTray source ZIP round trip, {count} members, CRC, bytes and SHA-256")
