#!/usr/bin/env bash
# Builds a small library that, preloaded into PostgreSQL, makes every fdatasync() sleep for a fixed time and report success.
# PostgreSQL syncs its WAL with fdatasync() (wal_sync_method fdatasync, the Linux default); data files use fsync(), which
# stays as it is. With the data directory in memory, a WAL sync then costs the set time and nothing else.
#   build-syncdelay.sh <microseconds> <output.so>
# x86-64 Linux only. Needs `as` and `ld` (binutils), no C compiler and no libc. Used by Experiments/e21-commit-traffic/run.sh
# and by compose.syncdelay.yml.
set -euo pipefail
if [ $# -ne 2 ] || ! [[ $1 =~ ^(0|[1-9][0-9]*)$ ]] || [ "$1" -gt 999999 ]; then
    echo 'Usage: build-syncdelay.sh <microseconds, 0 to 999999> <output.so>' >&2; exit 2
fi
[ "$(uname -m)" = x86_64 ] || { echo 'build-syncdelay.sh: x86-64 only' >&2; exit 2; }
object=$(mktemp)
trap 'rm -f "$object"' EXIT
# fdatasync() that sleeps for NS nanoseconds, continues after a signal, and reports success.
as --defsym NS=$(($1 * 1000)) -o "$object" <<'ASM'
        .globl fdatasync
        .type fdatasync, @function
fdatasync:
        push $NS
        push $0
1:      mov $35, %eax           # nanosleep(rsp, rsp): the kernel writes the rest of the time back
        mov %rsp, %rdi
        mov %rsp, %rsi
        syscall
        cmp $-4, %rax           # EINTR
        je 1b
        add $16, %rsp
        xor %eax, %eax
        ret
        .section .note.GNU-stack, "", @progbits
ASM
mkdir -p "$(dirname "$2")"
ld -shared -o "$2" "$object"
chmod 644 "$2"
