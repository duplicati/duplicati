#!/usr/bin/env bats
#
# Tests for Tools/DiskImageRecovery/duplicati-boot-test.sh. qemu and the Duplicati
# command line are replaced by stand-ins that record how they were called.

SCRIPT="$BATS_TEST_DIRNAME/../Tools/DiskImageRecovery/duplicati-boot-test.sh"

setup() {
    STUBS="$BATS_TEST_TMPDIR/bin"
    CALLS="$BATS_TEST_TMPDIR/calls"
    WORK="$BATS_TEST_TMPDIR/work"
    mkdir -p "$STUBS" "$BATS_TEST_TMPDIR/ovmf"
    : > "$CALLS"
    touch "$BATS_TEST_TMPDIR/ovmf/OVMF_CODE.fd" "$BATS_TEST_TMPDIR/ovmf/OVMF_VARS.fd"

    stub duplicati-cli '
for a in "$@"; do echo "cli [$a]" >> "$CALLS"; done
[ -z "${STUB_SERVE_FAIL:-}" ] || { echo "no such backup"; exit 100; }
case "$1" in
    restore) for a in "$@"; do case "$a" in --restore-path=*) touch "${a#*file://}" ;; esac; done ;;
    serve-disk-image) echo "Serving the disk at nbd://127.0.0.1:10819/disk"; exec sleep 60 ;;
esac'
    # The first sector has the partition type STUB_TYPE
    stub qemu-img 'for a in "$@"; do case "$a" in of=*) { head -c 450 /dev/zero; printf "\\x${STUB_TYPE:-ee}"; head -c 61 /dev/zero; } > "${a#of=}" ;; esac; done'
    # Reports STUB_WRITTEN bytes; stops at once when STUB_STOPS is set, and
    # no longer reads its monitor when STUB_CLOSES is set
    stub qemu-system-x86_64 '
for a in "$@"; do echo "qemu [$a]" >> "$CALLS"; done
[ -z "${STUB_STOPS:-}" ] || exit 0
[ -z "${STUB_CLOSES:-}" ] || exec sleep 60 <&-
while read -r command file rest; do
    case "$command" in
        info) printf "tested (#block1): nbd://x (raw)\n    Attached to: x\ntested: rd_bytes=5242880 wr_bytes=%s rd_operations=1\r\n" "${STUB_WRITTEN:-0}" ;;
        screendump) echo picture > "$file" ;;
    esac
done'
}

stub() {
    printf '#!/bin/bash\n%s\n' "$2" > "$STUBS/$1"
    chmod +x "$STUBS/$1"
}

run_script() {
    run env PATH="$STUBS:/usr/bin:/bin" CALLS="$CALLS" DUPLICATI_BOOT_TEST_OVMF_FOLDERS="$BATS_TEST_TMPDIR/ovmf" "$@" \
        bash "$SCRIPT" --cli duplicati-cli --backup file:///mnt/backup --disk /dev/sda --work "$WORK" --settle 0 --timeout 6 "${ARGS[@]}"
}

@test "requires the backup, the disk and the work folder" {
    run bash "$SCRIPT" --cli x --backup file:///x --disk /dev/sda
    [ "$status" -eq 1 ]
    [[ "$output" == *"--work is required"* ]]
    ARGS=(--firmware coreboot)
    run_script
    [ "$status" -eq 1 ]
    [[ "$output" == *"--firmware must be"* ]]
}

@test "a machine that writes to its disk has booted" {
    ARGS=(--version 2 --screenshot "$BATS_TEST_TMPDIR/screen.png" -- --passphrase=x)
    run_script STUB_WRITTEN=2097152
    [ "$status" -eq 0 ]
    [[ "$output" == *"BOOTED: the machine wrote 2048 KiB"* ]]
    [ -s "$BATS_TEST_TMPDIR/screen.png" ]
    grep -qxF 'cli [serve-disk-image]' "$CALLS"
    grep -qxF 'cli [--version=2]' "$CALLS"
    grep -qxF 'cli [--passphrase=x]' "$CALLS"
    # The disk is not writable, and the machine has no network
    ! grep -q 'nbd-allow-write' "$CALLS"
    grep -qF 'snapshot=on' "$CALLS"
    grep -qxF 'qemu [none]' "$CALLS"
    # Nothing is left behind
    [ -z "$(ls -A "$WORK")" ]
}

@test "a machine that only reads has not booted" {
    ARGS=()
    run_script STUB_WRITTEN=4096
    [ "$status" -eq 3 ]
    [[ "$output" == *"NOT BOOTED: the machine wrote only 4 KiB"* ]]
}

@test "a machine that stops has not booted" {
    ARGS=()
    run_script STUB_STOPS=1
    [ "$status" -eq 3 ]
    [[ "$output" == *"NOT BOOTED: the machine stopped or restarted"* ]]
}

@test "a monitor that is closed does not end the script without cleanup" {
    ARGS=()
    run_script STUB_CLOSES=1
    [ "$status" -eq 3 ]
    [[ "$output" == *"NOT BOOTED"* ]]
    [ -z "$(ls -A "$WORK")" ]
}

@test "the firmware follows the partition table" {
    ARGS=()
    run_script STUB_WRITTEN=2097152 STUB_TYPE=ee
    grep -q 'if=pflash' "$CALLS"
    : > "$CALLS"
    run_script STUB_WRITTEN=2097152 STUB_TYPE=07
    [ "$status" -eq 0 ]
    ! grep -q 'if=pflash' "$CALLS"
}

@test "--full restores the disk before the machine starts" {
    ARGS=(--full)
    run_script STUB_WRITTEN=2097152
    [ "$status" -eq 0 ]
    grep -qxF 'cli [restore]' "$CALLS"
    ! grep -q 'serve-disk-image' "$CALLS"
}

@test "a backup that cannot be read is an error, not a failed boot" {
    ARGS=()
    run_script STUB_SERVE_FAIL=1
    [ "$status" -eq 1 ]
    [[ "$output" == *"no such backup"* ]]
}
