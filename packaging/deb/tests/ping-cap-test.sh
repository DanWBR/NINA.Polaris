#!/usr/bin/env bash
# The postinst puts cap_net_raw back on ping when an image lost it.
#
# The Wi-Fi watchdog pings the gateway of a newly joined network as the polaris
# user. The Orange Pi 5 Pro image (v0.98.276) shipped /usr/bin/ping without its
# cap_net_raw file capability, so ping failed with "Operation not permitted"
# and the rig went back to its hotspot after every return to a saved network.
#
# Runs the postinst's PING block against a stand-in binary in a temp directory,
# reached through a symlink like /usr/bin/ping on a merged-/usr system. Needs
# root (setcap) and a filesystem with extended attributes, e.g. WSL's /tmp:
#
#   sudo bash packaging/deb/tests/ping-cap-test.sh
set -u

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
POSTINST="$HERE/../DEBIAN/postinst"
[ -r "$POSTINST" ] || { echo "cannot read $POSTINST"; exit 2; }
command -v setcap >/dev/null 2>&1 && command -v getcap >/dev/null 2>&1 \
    || { echo "setcap/getcap not installed (libcap2-bin)"; exit 2; }
[ "$(id -u)" = 0 ] || { echo "run as root: setcap needs it"; exit 2; }

W=$(mktemp -d)
trap 'rm -rf "$W"' EXIT
fails=0
ok()  { echo "  ok   $1"; }
bad() { echo "  FAIL $1"; fails=$((fails + 1)); }

start=$(grep -n '# PING: the Wi-Fi watchdog' "$POSTINST" | cut -d: -f1)
end=$(grep -n '# ---- 1. System user ----' "$POSTINST" | cut -d: -f1)
[ -n "$start" ] && [ -n "$end" ] || { echo "cannot find the PING block in postinst"; exit 2; }

mkdir -p "$W/usr/bin" "$W/bin"
cp /bin/true "$W/bin/ping"
ln -s "$W/bin/ping" "$W/usr/bin/ping"
sed -n "${start},$((end - 1))p" "$POSTINST" \
  | sed -e "s#/usr/bin/ping#$W/usr/bin/ping#g" > "$W/block.sh"

echo "--- ping without the capability ---"
setcap -r "$W/bin/ping" 2>/dev/null || true
out=$(bash -e "$W/block.sh" 2>&1)
if getcap "$W/bin/ping" | grep -q cap_net_raw; then ok "cap_net_raw restored on the real file behind the symlink"
else bad "cap_net_raw still missing: $(getcap "$W/bin/ping")"; fi
case "$out" in *"restored cap_net_raw"*) ok "says what it did" ;; *) bad "printed: $out" ;; esac

echo "--- ping that already has it ---"
out=$(bash -e "$W/block.sh" 2>&1)
[ -z "$out" ] && ok "second run is silent" || bad "second run printed: $out"
getcap "$W/bin/ping" | grep -q cap_net_raw && ok "capability kept" || bad "capability lost"

echo "--- ping missing ---"
rm -f "$W/bin/ping"
if bash -e "$W/block.sh" >/dev/null 2>&1; then ok "a missing ping does not fail the postinst"
else bad "the block failed without ping"; fi

echo
[ "$fails" = 0 ] && echo "all passed" || echo "$fails failed"
[ "$fails" = 0 ]
