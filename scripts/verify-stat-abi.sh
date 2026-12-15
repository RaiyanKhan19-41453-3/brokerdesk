#!/usr/bin/env bash
# Round 47: independently verify the native struct stat ABI with the system C
# headers/compiler on the host running this script. Prints architecture, libc
# version, sizeof(struct stat) and the offsetof() of every field
# LocalDocumentStorage consumes, and fails (exit 1) if any differs from the
# supported glibc layouts the implementation assumes:
#   sizeof = 144 (x86_64) / 128 (aarch64), st_size@48, st_mtim.tv_sec@88,
#   st_mtim.tv_nsec@96, st_mode@24 (x86_64) / @16 (aarch64).
set -euo pipefail

arch="$(uname -m)"
case "$arch" in
  x86_64)  expected_mode=24; expected_size=144 ;;
  aarch64) expected_mode=16; expected_size=128 ;;
  *) echo "verify-stat-abi: unsupported host architecture '$arch' (expected x86_64 or aarch64)" >&2; exit 1 ;;
esac

tmpdir="$(mktemp -d)"
trap 'rm -rf "$tmpdir"' EXIT
cat > "$tmpdir/probe.c" <<'EOF'
#include <sys/stat.h>
#include <stddef.h>
#include <stdio.h>
#include <gnu/libc-version.h>
int main(void) {
  printf("sizeof_stat=%zu\n", sizeof(struct stat));
  printf("offsetof_st_mode=%zu\n", offsetof(struct stat, st_mode));
  printf("offsetof_st_size=%zu\n", offsetof(struct stat, st_size));
  printf("offsetof_st_mtim_sec=%zu\n", offsetof(struct stat, st_mtim.tv_sec));
  printf("offsetof_st_mtim_nsec=%zu\n", offsetof(struct stat, st_mtim.tv_nsec));
  printf("glibc_version=%s\n", gnu_get_libc_version());
  return 0;
}
EOF

cc -O2 -o "$tmpdir/probe" "$tmpdir/probe.c"
out="$("$tmpdir/probe")"
echo "== verify-stat-abi =="
echo "host_arch=$arch"
getconf GNU_LIBC_VERSION | sed 's/^/getconf=/'
echo "$out"

check() { # check <key> <expected>
  if ! grep -qx "$1=$2" <<<"$out"; then
    echo "verify-stat-abi: MISMATCH expected $1=$2 (host_arch=$arch)" >&2
    exit 1
  fi
}
check sizeof_stat "$expected_size"
check offsetof_st_mode "$expected_mode"
check offsetof_st_size 48
check offsetof_st_mtim_sec 88
check offsetof_st_mtim_nsec 96
echo "verify-stat-abi: OK host_arch=$arch sizeof(struct stat)=$expected_size mode@$expected_mode size@48 mtim@88/96"
