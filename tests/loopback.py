"""Run MyRDP's desktop smoke checks against a temporary SSH and SFTP server."""
import asyncio
import ctypes
import os
from pathlib import Path
import secrets
import sys
import tempfile

import asyncssh
from offscreen import smoke


def video_fixture(exe, output, pixel):
    """Encode a generated solid frame using the packaged hardware encoder."""
    dll = ctypes.WinDLL(str(Path(exe).resolve(strict=True).with_name("LanMedia.dll")))
    dll.OpenVideo.restype = ctypes.c_void_p
    dll.CloseVideo.argtypes = [ctypes.c_void_p]
    dll.ConvertVideo.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_int]
    encoder = dll.OpenVideo(1280, 720, 1)
    if not encoder:
        raise RuntimeError("H.264 hardware required for --media")
    try:
        rgb = bytes(pixel) * (1280 * 720)
        packet = ctypes.create_string_buffer(4 * 1024 * 1024)
        count = dll.ConvertVideo(encoder, rgb, 1280 * 4, packet, len(packet))
        if not 0 < count <= len(packet):
            raise RuntimeError("No H.264 sample")
        output.write_bytes(packet.raw[:count])
    finally:
        dll.CloseVideo(encoder)


class TestServer(asyncssh.SSHServer):
    def begin_auth(self, username):
        return True

    def password_auth_supported(self):
        return True

    def validate_password(self, username, password):
        return username == "smoke" and secrets.compare_digest(password, TOKEN)

    def public_key_auth_supported(self):
        return True

    def validate_public_key(self, username, key):
        return username == "smoke" and key == CLIENT_KEY.convert_to_public()


async def echo(process):
    # This fixture never executes a shell or commands.
    process.stdout.write("MyRDP loopback ready\r\n")
    while True:
        try:
            line = await process.stdin.readline()
        except asyncssh.TerminalSizeChanged:
            # Opening and closing the preview strip resizes the terminal.
            continue
        if not line:
            return
        if line.strip() == "ping":
            process.stdout.write("loopback-ok\r\n")
        elif line.strip() == "resized":
            process.stdout.write("resize-ok\r\n")
        elif line.strip() == "agent-check":
            process.stdout.write("agent-loopback-ok\r\n")
        elif line.strip() == "interactive-check":
            process.stdout.write("agent-input-ok\r\n")
        elif line.strip() == "paste-ž-文-'quoted'-ok":
            process.stdout.write("paste-roundtrip-ok\r\n")


TOKEN = secrets.token_urlsafe(24)
CLIENT_KEY = asyncssh.generate_private_key("ssh-ed25519")


async def main():
    key = asyncssh.generate_private_key("ssh-ed25519")
    with tempfile.TemporaryDirectory(prefix="MyRDP-fixture-") as directory:
        root = Path(directory) / "sftp"
        root.mkdir()
        client_key = Path(directory) / "temporary-key"
        CLIENT_KEY.write_private_key(client_key)
        async with asyncssh.create_server(
            TestServer, "127.0.0.1", 0, server_host_keys=[key],
            process_factory=echo, sftp_factory=lambda ch: asyncssh.SFTPServer(ch, chroot=str(root))
        ) as server:
            env = dict(os.environ, MYRDP_TEST_PORT=str(server.get_port()),
                       MYRDP_TEST_KEY=key.get_fingerprint(), MYRDP_TEST_TOKEN=TOKEN,
                       MYRDP_CLIENT_KEY=str(client_key))
            if "--media" in sys.argv[2:]:
                output = Path(directory) / "generated.h264"
                video_fixture(sys.argv[1], output, [0, 96, 235, 255])
                video_fixture(sys.argv[1], output.with_suffix(".black"), [0, 0, 0, 255])
                env["MYRDP_TEST_VIDEO"] = str(output)
            code = await asyncio.to_thread(smoke, sys.argv[1], env)
            if code:
                raise SystemExit(code)
            assert (root / "transfer.bin").read_bytes() == b"MyRDP transfer"
            print("PASS loopback server received test file")


if __name__ == "__main__":
    asyncio.run(main())
