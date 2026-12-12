#!/usr/bin/env python3
"""Verify exact QDK 2.5.3 package ranges and extract the validated data payload."""
import gzip
import io
from pathlib import Path
import re
import subprocess
import sys
import tarfile


def number(pattern, text):
    match = re.search(pattern, text, flags=re.MULTILINE)
    if not match:
        raise ValueError(f"Missing QPKG header field: {pattern!r}")
    return int(match.group(1))


def main():
    package = Path(sys.argv[1]).resolve()
    destination = Path(sys.argv[2]).resolve()
    raw = package.read_bytes()
    head = raw[:65536]
    header_length = number(rb"^[ \t]*script_len=(\d+)[ \t]*$", head)
    header = raw[:header_length]
    assert header.startswith(b"#!/bin/sh") and header.endswith(b"exit 1\n"), "Invalid script boundary"
    control_length = number(rb"offset=\$\(/usr/bin/expr \$script_len \+ (\d+)\)", header)
    data_length = number(rb"offset=\$\(/usr/bin/expr \$offset \+ (\d+)\)", header)
    assert header_length > 0 and control_length > 0 and data_length > 0
    data_start = header_length + control_length
    data_end = data_start + data_length
    assert data_end <= len(raw), "QPKG truncated"
    # QDK stores a tar archive containing a compressed control archive.
    with tarfile.open(fileobj=io.BytesIO(raw[header_length:data_start]), mode="r:") as outer:
        files = [m for m in outer.getmembers() if m.isfile() and m.name.endswith(".tar.gz")]
        assert len(files) == 1, "Expected one control archive"
        control_bytes = outer.extractfile(files[0]).read()
    with tarfile.open(fileobj=io.BytesIO(control_bytes), mode="r:gz") as control:
        files = {Path(m.name).name: m for m in control.getmembers() if m.isfile()}
        assert {"qpkg.cfg", "package_routines", "qinstall.sh"} <= files.keys(), "Missing QPKG control files"
        config = control.extractfile(files["qpkg.cfg"]).read()
        assert b'QPKG_NAME="IscsiTargetsQnap"' in config
        assert b'QPKG_SERVICE_PROGRAM="IscsiTargetsQnap.sh"' in config
    compressed = raw[data_start:data_end]
    # Verify the generated installer's byte-count extraction, including the
    # real pipe behavior, rather than relying on an offset-only inspection.
    assert re.search(rb"head -c " + str(data_length).encode() + rb" >", header), "Exact-byte installer extraction not present"
    with subprocess.Popen(["dd", f"if={package}", f"bs={data_start}", "skip=1"],
                          stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as dd:
        extracted = subprocess.run(["head", "-c", str(data_length)], stdin=dd.stdout,
                                   stdout=subprocess.PIPE, check=True).stdout
        dd.stdout.close()
        dd.wait(timeout=10)
    assert extracted == compressed, "Installer extraction did not reproduce payload"
    # Exact gzip length and CRC/ISIZE are verified by gzip.decompress.
    payload = gzip.decompress(compressed)
    with tarfile.open(fileobj=io.BytesIO(payload), mode="r:") as archive:
        archive.extractall(destination, filter="data")
    print(f"QPKG control and payload verified: {package.name} ({len(raw)} bytes, {data_length} compressed data bytes)")


if __name__ == "__main__":
    main()
