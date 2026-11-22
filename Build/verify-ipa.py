"""Inspect a compiled IPA without pretending this verifies Apple's signing trust."""
from pathlib import Path, PurePosixPath
import hashlib
import json
import plistlib
import struct
import sys
import zipfile

source = Path(sys.argv[1]).resolve()
with zipfile.ZipFile(source) as archive:
    names = archive.namelist()
    if any(PurePosixPath(n).is_absolute() or ".." in PurePosixPath(n).parts for n in names):
        raise SystemExit("Unsafe archive path")
    if any(n.lower().endswith((".swift", ".p12", ".mobileprovision", ".p8")) for n in names):
        # A signed export may legitimately include embedded.mobileprovision. This check is for our unsigned output.
        raise SystemExit("Unexpected source or signing material in the unsigned app")
    app = "Payload/BommenkopControl.app/"
    info = plistlib.loads(archive.read(app + "Info.plist"))
    if info["CFBundleIdentifier"] != "com.arcanoxis.bommenkop.control":
        raise SystemExit("Wrong bundle identity")
    binary = archive.read(app + info["CFBundleExecutable"])
    if len(binary) < 32:
        raise SystemExit("Missing native executable")
    magic, cpu = struct.unpack("<II", binary[:8])
    if magic != 0xFEEDFACF or cpu != 0x0100000C:
        raise SystemExit("Expected a native arm64 Mach-O device executable")
    report = {
        "file": source.name,
        "size": source.stat().st_size,
        "sha256": hashlib.sha256(source.read_bytes()).hexdigest(),
        "bundleIdentifier": info["CFBundleIdentifier"],
        "version": info["CFBundleShortVersionString"],
        "minimumIOS": info.get("MinimumOSVersion"),
        "nativeArchitecture": "arm64",
        "sourceFilesIncluded": False,
        "signing": "Unsigned — must be signed for the iPhone before installation",
        "entries": len(names),
    }
destination = source.with_suffix(".verification.json")
destination.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
print(json.dumps(report, indent=2))
