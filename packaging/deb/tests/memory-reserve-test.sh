#!/usr/bin/env bash
# Test for polaris-memory-reserve.sh. It works on a stand-in for /proc in a temp
# directory, so the reserve of the machine that runs it doesn't change.
#
#   bash packaging/deb/tests/memory-reserve-test.sh
set -u

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="$HERE/../opt/polaris/bin/polaris-memory-reserve.sh"
[ -r "$SCRIPT" ] || { echo "cannot read $SCRIPT"; exit 2; }

W=$(mktemp -d); trap 'rm -rf "$W"' EXIT
fails=0

# check <what> <MemTotal kB> <reserve before> <reserve after> [compaction]
check() {
    rm -rf "$W/proc"; mkdir -p "$W/proc/sys/vm"
    printf 'MemTotal:       %s kB\nMemFree:        1000 kB\n' "$2" > "$W/proc/meminfo"
    echo "$3" > "$W/proc/sys/vm/min_free_kbytes"
    [ "${5:-}" = compaction ] && touch "$W/proc/sys/vm/compact_memory"
    POLARIS_PROC="$W/proc" bash "$SCRIPT" > "$W/out" 2>&1; rc=$?
    got=$(cat "$W/proc/sys/vm/min_free_kbytes")
    if [ "$rc" = 0 ] && [ "$got" = "$4" ]; then echo "  ok   $1"
    else echo "  FAIL $1: rc=$rc, $3 -> $got, expected $4"; fails=$((fails + 1)); fi
}

check "a 4 GB board gets a sixteenth of its RAM"        4007936  8192   250496
check "a 2 GB board gets less"                          2000000  5600   125000
check "a 1 GB board gets less still"                    1000000  4000   62500
check "a 16 GB board stops at 256 MB"                   16000000 11000  262144
check "a larger reserve set by the user stays"          4007936  300000 300000
check "a kernel with compaction is left alone"          4007936  8192   8192 compaction
check "an unreadable size changes nothing"              unknown  8192   8192

rm -rf "$W/proc"; mkdir -p "$W/proc"
POLARIS_PROC="$W/proc" bash "$SCRIPT" && echo "  ok   a host without the setting doesn't fail the service" \
    || { echo "  FAIL a missing setting failed the service"; fails=$((fails + 1)); }

[ "$fails" -eq 0 ] && echo "ALL OK" || echo "$fails FAILED"
exit "$fails"
