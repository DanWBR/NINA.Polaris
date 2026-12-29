#!/bin/bash
# Make a kernel without memory compaction keep more RAM free.
#
# Some vendor kernels (6.1.115-vendor-rk35xx on the Orange Pi 5 Pro) are built
# without CONFIG_COMPACTION, so they can't join small free pages into larger
# blocks. Once the free RAM is all in 4 and 8 KB pieces, a USB camera driver
# that asks for 16 KB in one piece makes the kernel kill the largest process,
# which is Polaris, even with plenty of cache left to reclaim (2026-12-28).
#
# The default reserve on that board is 8 MB. A sixteenth of the RAM, up to
# 256 MB, leaves far more blocks of that size. A kernel with compaction doesn't
# need it and is left alone, and so is a reserve that is already larger.
#
# Runs as root before each start of Polaris, and never fails the service.
set -u

PROC="${POLARIS_PROC:-/proc}"
RESERVE="$PROC/sys/vm/min_free_kbytes"

# The kernel only has this file when it is built with compaction.
[ -e "$PROC/sys/vm/compact_memory" ] && exit 0
[ -w "$RESERVE" ] || exit 0

total=$(awk '/^MemTotal:/ {print $2; exit}' "$PROC/meminfo" 2>/dev/null)
current=$(cat "$RESERVE" 2>/dev/null)
case "$total" in ''|*[!0-9]*) exit 0 ;; esac
case "$current" in ''|*[!0-9]*) exit 0 ;; esac

want=$((total / 16))
[ "$want" -gt 262144 ] && want=262144
[ "$want" -gt "$current" ] || exit 0

echo "$want" > "$RESERVE" 2>/dev/null \
    && echo "polaris-memory-reserve: this kernel has no memory compaction, vm.min_free_kbytes $current -> $want"
exit 0
