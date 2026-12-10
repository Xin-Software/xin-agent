#!/usr/bin/env bash
set -euo pipefail

sudo apt-get update -qq
sudo apt-get install -y bubblewrap util-linux

# Exercise the kernel and distribution package as the unprivileged runner.
# Fail here with Bubblewrap's own diagnostic before starting the service suite.
bwrap --unshare-all --unshare-user --disable-userns --die-with-parent \
    --new-session --clearenv --ro-bind /usr /usr --symlink usr/lib /lib \
    --symlink usr/lib64 /lib64 --proc /proc --dev /dev --size 4194304 \
    --tmpfs /tmp --cap-drop ALL --remount-ro / -- /usr/bin/python3 -I -c 'import statistics'
