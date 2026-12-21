"""Create the identity and launch adapter for a pinned public IB runtime.

Keep the publisher's shader assets, .NET runtime, WinUI dependencies and notices.
Build the adapter from the corresponding IB source before running this script.
"""

import argparse
import hashlib
import json
from pathlib import Path
import zipfile


REPLACEMENTS = (
    "AppxManifest.xml",
    "Register-Player.ps1",
    "VnUpscaler.exe",
    "resources.pri",
    "ui/VnUpscaler.WinUI.dll",
)
MANIFEST = "BUILD-MANIFEST.json"


def digest(content):
    return hashlib.sha256(content).hexdigest()


def main():
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("official_zip", type=Path)
    args.add_argument("adapter_zip", type=Path)
    args.add_argument("output", type=Path)
    files = args.parse_args()
    pins = json.loads((Path(__file__).resolve().parents[1] / "TheOrder.Application/IllusoryBodyRelease.json").read_text(encoding="utf-8"))
    with files.official_zip.open("rb") as archive:
        actual = hashlib.file_digest(archive, "sha256").hexdigest()
    if actual != pins["Current"]["ArchiveSha256"]:
        raise ValueError("The base is not the pinned public IB archive")

    with zipfile.ZipFile(files.official_zip) as official, zipfile.ZipFile(files.adapter_zip) as adapted:
        merged = json.loads(official.read("package/" + MANIFEST))
        delta = json.loads(adapted.read(MANIFEST))
        if merged["source_commit"] != pins["SourceRevision"]:
            raise ValueError("The public IB source revision differs from the release pin")
        assets = merged["files"]
        for name in assets:
            if name.startswith(("effects/", "compiled-effects/")):
                original = official.read("package/" + name)
                rebuilt = adapted.read(name)
                if original.replace(b"\r\n", b"\n") != rebuilt.replace(b"\r\n", b"\n"):
                    raise ValueError(f"IB's render asset differs: {name}")
        if b'Name="VNUpscaler.Player.TheOrder"' not in adapted.read("AppxManifest.xml"):
            raise ValueError("The adapter must have a separate The Order package identity")
        with zipfile.ZipFile(files.output, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as output:
            # The same two inputs must yield the same plugin pin on a later build.
            def write(name, data):
                entry = zipfile.ZipInfo("package/" + name, (1980, 1, 1, 0, 0, 0))
                entry.create_system = 0
                output.writestr(entry, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)

            for name in REPLACEMENTS:
                content = adapted.read(name)
                if digest(content) != delta["files"][name].lower() or name not in assets:
                    raise ValueError(f"Invalid adapter member: {name}")
                assets[name] = digest(content)
                write(name, content)
            for field in ("source_commit", "source_archive", "source_archive_sha256"):
                merged[field] = delta[field]
            merged_manifest = (json.dumps(merged, indent=2) + "\n").encode("utf-8")
            write(MANIFEST, merged_manifest)
    with files.output.open("rb") as archive:
        identity_hash = hashlib.file_digest(archive, "sha256").hexdigest()
    print(json.dumps({
        "revision": merged["source_commit"],
        "source_archive_sha256": merged["source_archive_sha256"],
        "archive_sha256": identity_hash,
        "manifest_sha256": digest(merged_manifest),
        "archive_bytes": files.output.stat().st_size,
        "original_render_assets": sum(name.startswith(("effects/", "compiled-effects/")) for name in assets),
        "replaced_files": REPLACEMENTS,
    }, indent=2))


if __name__ == "__main__":
    main()
