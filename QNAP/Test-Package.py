#!/usr/bin/env python3
"""Exercise the packaged executable on Linux without access to physical hardware."""
import json
import os
from pathlib import Path
import socket
import struct
import subprocess
import sys
import tempfile
import time


def recv_exact(sock, length):
    data = bytearray()
    while len(data) < length:
        chunk = sock.recv(length - len(data))
        if not chunk:
            raise EOFError("connection closed in a PDU")
        data.extend(chunk)
    return bytes(data)


def send_pdu(sock, opcode, flags, data=b"", login=False):
    header = bytearray(48)
    header[0], header[1] = opcode, flags
    header[5:8] = len(data).to_bytes(3, "big")
    if login:
        header[8:14] = b"\x80\x00\x00\x00\x00\x01"
    struct.pack_into(">I", header, 16, 1)
    struct.pack_into(">I", header, 24, 100)
    if not login and opcode == 0x44:
        struct.pack_into(">I", header, 20, 0xFFFFFFFF)
    sock.sendall(header + data + bytes((-len(data)) % 4))


def receive_pdu(sock):
    header = recv_exact(sock, 48)
    length = int.from_bytes(header[5:8], "big")
    assert length <= 1024 * 1024
    data = recv_exact(sock, (length + 3) & ~3)[:length]
    return header, data


def main():
    binary = str(Path(sys.argv[1]).resolve())
    with tempfile.TemporaryDirectory(prefix="qpkg-smoke-") as tmp:
        env = dict(os.environ, ISCSI_TARGETS_CONFIG_DIR=tmp)
        subprocess.run([binary, "--init"], env=env, check=True, timeout=15)
        path = Path(tmp) / "config.json"
        config = json.loads(path.read_text())
        assert config["Port"] == 3261 and config["BindAddress"] == "127.0.0.1"
        assert config["AllowedTargets"] == [] and config["AllowedClients"] == []
        # Avoid any collision with services running on the CI host.
        with socket.socket() as reservation:
            reservation.bind(("127.0.0.1", 0))
            config["Port"] = reservation.getsockname()[1]
        path.write_text(json.dumps(config))
        original = path.read_bytes()
        subprocess.run([binary, "--init"], env=env, check=True, timeout=15)
        assert path.read_bytes() == original, "init overwrote existing config"
        process = subprocess.Popen([binary, "--console"], env=env)
        sock = None
        try:
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline:
                if process.poll() is not None:
                    raise RuntimeError(f"service exited: {process.returncode}")
                try:
                    sock = socket.create_connection(("127.0.0.1", config["Port"]), timeout=3)
                    break
                except OSError:
                    time.sleep(0.1)
            if sock is None:
                raise RuntimeError("service did not listen")
            sock.settimeout(5)
            send_pdu(sock, 0x43, 0x87,
                     b"InitiatorName=iqn.2026-12.local:package-test\0SessionType=Discovery\0AuthMethod=None\0HeaderDigest=None\0DataDigest=None\0",
                     login=True)
            header, _ = receive_pdu(sock)
            assert header[0] & 0x3F == 0x23 and header[36:38] == b"\0\0", "discovery login"
            send_pdu(sock, 0x44, 0x80, b"SendTargets=All\0")
            header, data = receive_pdu(sock)
            assert header[0] & 0x3F == 0x24 and b"TargetName=" not in data, "default must export nothing"
            # Keep the discovery connection open during shutdown to verify cancellation.
            process.terminate()
            assert process.wait(timeout=15) == 0, "SIGTERM did not stop service cleanly"
            assert sock.recv(1) == b"", "connection was not closed"
        finally:
            if sock is not None:
                sock.close()
            if process.poll() is None:
                process.kill()
                process.wait(timeout=10)
        print("Extracted QPKG executable: config preservation, live discovery, safe empty exports and SIGTERM shutdown passed")


if __name__ == "__main__":
    main()
