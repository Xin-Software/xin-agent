"""Measure a freshly installed web process without a browser or execution server."""

import http.cookiejar
import os
from pathlib import Path
import statistics
import subprocess
import sys
import tempfile
import time
from urllib.request import build_opener, HTTPCookieProcessor

binary = Path(sys.argv[1]).resolve()
samples = []
for i in range(5):
    with tempfile.TemporaryDirectory() as root:
        start = time.perf_counter()
        proc = subprocess.Popen(
            [binary, "--no-browser", "--port", "0"],
            env=dict(os.environ, XDG_CONFIG_HOME=root),
            stdout=subprocess.PIPE,
            text=True,
        )
        try:
            proc.stdout.readline()
            proc.stdout.readline()
            entry = proc.stdout.readline().strip()
            opener = build_opener(HTTPCookieProcessor(http.cookiejar.CookieJar()))
            with opener.open(entry) as response:
                assert b"Saved servers" in response.read()
            samples.append((time.perf_counter() - start) * 1000)
            if i == 4:

                def ticks():
                    return sum(
                        map(
                            int,
                            Path(f"/proc/{proc.pid}/stat").read_text().split()[13:15],
                        )
                    )

                before = ticks()
                time.sleep(60)
                rss = next(
                    s
                    for s in Path(f"/proc/{proc.pid}/status").read_text().splitlines()
                    if s.startswith("VmRSS")
                )
                print(
                    rss,
                    "idle CPU seconds",
                    (ticks() - before) / os.sysconf("SC_CLK_TCK"),
                )
        finally:
            proc.terminate()
            proc.wait(10)
print(
    "Start to first authenticated HTML (ms)",
    samples,
    "median",
    statistics.median(samples),
)
print("Executable bytes", binary.stat().st_size)
