"""Exercise the installed binary on an 80x24 PTY with no Python on PATH."""

import fcntl
import os
from pathlib import Path
import pty
import select
import struct
import subprocess
import sys
import termios
import time


def measure(binary, view="servers", expected=b"Server connections"):
    master, slave = pty.openpty()
    fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack("HHHH", 24, 80, 0, 0))
    env = {k: v for k, v in os.environ.items() if k in ("HOME", "XDG_CONFIG_HOME")}
    started = time.monotonic()
    proc = subprocess.Popen(
        [binary, view],
        stdin=slave,
        stdout=slave,
        stderr=slave,
        env=dict(env, TERM="xterm-256color", PATH="/no-system-python", LANG="C.UTF-8"),
    )
    os.close(slave)
    def read_until(marker):
        output = bytearray()
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline and proc.poll() is None:
            if select.select([master], [], [], 0.1)[0]:
                output.extend(os.read(master, 65536))
                if marker in output:
                    return
        raise AssertionError((marker, bytes(output[-4000:])))

    try:
        read_until(expected)
        elapsed = time.monotonic() - started
        rss = next(
            l
            for l in Path(f"/proc/{proc.pid}/status").read_text().splitlines()
            if l.startswith("VmRSS:")
        )
        print(f"{view} visible in {elapsed:.3f}s; {rss}")
        if view == "pending":
            os.write(master, b"\x1b")  # Close request list before quitting the workspace.
            read_until(b"Sessions")
        os.write(master, b"\x11")  # Ctrl+Q
        deadline = time.monotonic() + 5
        while proc.poll() is None and time.monotonic() < deadline:
            if select.select([master], [], [], 0.1)[0]:
                try:
                    os.read(master, 65536)
                except OSError:
                    break
        assert proc.wait(1) == 0
    finally:
        if proc.poll() is None:
            proc.kill()
        proc.wait()
        os.close(master)


if __name__ == "__main__":
    measure(sys.argv[1])
