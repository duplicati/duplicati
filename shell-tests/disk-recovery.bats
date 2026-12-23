#!/usr/bin/env bats
#
# Tests for Tools/DiskImageRecovery/duplicati-disk-recovery.sh. The system tools
# it calls (lsblk, findmnt, blkid, blockdev, sgdisk) and the Duplicati command
# line are replaced by stand-ins on the path, which record how they were called.

SCRIPT="$BATS_TEST_DIRNAME/../Tools/DiskImageRecovery/duplicati-disk-recovery.sh"

setup() {
    STUBS="$BATS_TEST_TMPDIR/bin"
    CALLS="$BATS_TEST_TMPDIR/calls"
    mkdir -p "$STUBS"
    : > "$CALLS"

    # The command line package: a folder with a duplicati-cli that records its
    # arguments, and lists two disks for "find"
    PACKAGE="$BATS_TEST_TMPDIR/package"
    mkdir -p "$PACKAGE"
    cat > "$PACKAGE/duplicati-cli" <<EOF
#!/bin/bash
for a in "\$@"; do echo "cli [\$a]" >> "$CALLS"; done
if [ "\$1" = find ]; then
    echo "Listing contents 0 (12/19/2026 10:00:00):"
    printf '%s\n' \${STUB_DISKS:-/dev/sda/geometry.json /dev/sdb/geometry.json}
fi
[ "\$1" != restore ] || exit "\${STUB_RESTORE_STATUS:-0}"
EOF
    # Zip files do not keep the executable bit; the script must set it
    chmod -x "$PACKAGE/duplicati-cli"

    # No folder is mounted from a disk, unless set
    # STUB_SOURCE is the device that holds the backup, STUB_TMP_SOURCE the one that
    # holds the temporary folder; both default to a folder that is not on a disk
    stub findmnt 'case "$*" in *FSTYPE*) echo "${STUB_TMP_FSTYPE:-ext4}";; *SOURCE*/scratch*) echo "${STUB_TMP_SOURCE:-tmpfs}";; *SOURCE*/mnt/backup*) echo "${STUB_SOURCE:-tmpfs}";; *SOURCE*) echo tmpfs;; esac'
    # STUB_ANCESTORS lists the devices below the backup or temporary folder device
    stub lsblk '
case "$*" in
    *" -s "*KNAME*) printf "%s\n" ${STUB_ANCESTORS:-} ;;
    *TYPE*" /"*) echo "${STUB_TYPE:-disk}" ;;
    *KNAME*) basename "${@: -1}" ;;
    *MOUNTPOINT*) [ -z "${STUB_LSBLK_FAIL:-}" ] || { echo "lsblk: unknown column" >&2; exit 1; }; echo "${STUB_MOUNTPOINTS:-}" ;;
    *) echo "lsblk $*" ;;
esac'
    stub blockdev 'echo "blockdev $*" >> "'"$CALLS"'"'
    stub blkid 'echo gpt'
    stub sgdisk 'echo "sgdisk $*" >> "'"$CALLS"'"; echo "No problems found."'

    # A block device stands in for the target disk; /dev/loop0 exists on most systems,
    # otherwise any block device under /dev is used
    TARGET=$(find /dev -maxdepth 1 -type b 2>/dev/null | head -n 1)

    export DUPLICATI_RECOVERY_CLI_FOLDERS="$BATS_TEST_TMPDIR/opt"
}

stub() {
    printf '#!/bin/bash\n%s\n' "$2" > "$STUBS/$1"
    chmod +x "$STUBS/$1"
}

run_script() {
    run env PATH="$STUBS:/usr/bin:/bin" HOME="$BATS_TEST_TMPDIR" "$@" bash "$SCRIPT" --cli "$PACKAGE" --backup "file:///mnt/backup" "${ARGS[@]}"
}

@test "requires the command line package and the backup URL" {
    run bash "$SCRIPT" --backup file:///x
    [ "$status" -eq 1 ]
    [[ "$output" == *"--cli is required"* ]]

    run bash "$SCRIPT" --cli "$PACKAGE"
    [ "$status" -eq 1 ]
    [[ "$output" == *"--backup is required"* ]]

    run bash "$SCRIPT" --cli "$PACKAGE" --backup file:///x --version abc
    [ "$status" -eq 1 ]
    [[ "$output" == *"--version must be a number"* ]]
}

@test "lists the disks in the backup when there is more than one" {
    ARGS=()
    run_script
    [ "$status" -eq 1 ]
    [[ "$output" == *"  /dev/sda"* ]]
    [[ "$output" == *"  /dev/sdb"* ]]
    [[ "$output" == *"choose one with --disk"* ]]
    grep -q '^cli \[find\]$' "$CALLS"
    grep -q '^cli \[\*geometry.json\]$' "$CALLS"
}

@test "installs the command line tools where they can run, with the executable bit set" {
    ARGS=(--disk /dev/sda)
    run_script
    [ -x "$BATS_TEST_TMPDIR/opt/cli/duplicati-cli" ]
    [[ "$output" == *"Using $BATS_TEST_TMPDIR/opt/cli/duplicati-cli"* ]]
}

@test "skips folders where programs cannot be created" {
    [ "$(id -u)" -ne 0 ] || skip "root can write to read-only folders"
    mkdir -p "$BATS_TEST_TMPDIR/readonly"
    chmod 555 "$BATS_TEST_TMPDIR/readonly"
    export DUPLICATI_RECOVERY_CLI_FOLDERS="$BATS_TEST_TMPDIR/readonly/sub $BATS_TEST_TMPDIR/second"
    ARGS=(--disk /dev/sda)
    run_script
    [[ "$output" == *"Using $BATS_TEST_TMPDIR/second/cli/duplicati-cli"* ]]
}

@test "uses the only disk in the backup and asks for a target" {
    ARGS=()
    run_script STUB_DISKS=/dev/nvme0n1/geometry.json
    [ "$status" -eq 1 ]
    [[ "$output" == *"Disk in the backup: /dev/nvme0n1"* ]]
    [[ "$output" == *"choose the disk to restore to with --target"* ]]
}

@test "warns when the temporary folder is in memory" {
    ARGS=(--disk /dev/sda)
    run_script STUB_TMP_FSTYPE=tmpfs
    [[ "$output" == *"is kept in memory (tmpfs)"* ]]
}

@test "refuses a target that is not a block device" {
    ARGS=(--disk /dev/sda --target "$BATS_TEST_TMPDIR/file" --yes)
    touch "$BATS_TEST_TMPDIR/file"
    run_script
    [ "$status" -eq 1 ]
    [[ "$output" == *"is not a block device"* ]]
}

@test "refuses a target that is mounted" {
    [ -n "$TARGET" ] || skip "no block device"
    ARGS=(--disk /dev/sda --target "$TARGET" --yes --dry-run)
    run_script STUB_MOUNTPOINTS=/media/data
    [ "$status" -eq 1 ]
    [[ "$output" == *"is in use; unmount it first: /media/data"* ]]
    ! grep -q '^cli \[restore\]$' "$CALLS"
}

@test "refuses a target that holds the backup" {
    [ -n "$TARGET" ] || skip "no block device"
    ARGS=(--disk /dev/sda --target "$TARGET" --yes --dry-run)
    run_script STUB_SOURCE="${TARGET}1" STUB_ANCESTORS="${TARGET#/dev/}1 ${TARGET#/dev/}"
    [ "$status" -eq 1 ]
    [[ "$output" == *"the backup is on $TARGET"* ]]
}

@test "refuses a target given by a link to the disk that holds the backup" {
    [ -n "$TARGET" ] || skip "no block device"
    ln -s "$TARGET" "$BATS_TEST_TMPDIR/by-id-disk"
    ARGS=(--disk /dev/sda --target "$BATS_TEST_TMPDIR/by-id-disk" --yes --dry-run)
    run_script STUB_SOURCE="${TARGET}1" STUB_ANCESTORS="${TARGET#/dev/}1 ${TARGET#/dev/}"
    [ "$status" -eq 1 ]
    [[ "$output" == *"the backup is on $TARGET"* ]]
    ! grep -q '^cli \[restore\]$' "$CALLS"
}

@test "refuses a target with the backup on a volume that uses one of its partitions" {
    [ -n "$TARGET" ] || skip "no block device"
    ARGS=(--disk /dev/sda --target "$TARGET" --yes --dry-run)
    run_script STUB_SOURCE=/dev/mapper/vg-backup STUB_ANCESTORS="dm-0 ${TARGET#/dev/}2 ${TARGET#/dev/}"
    [ "$status" -eq 1 ]
    [[ "$output" == *"the backup is on $TARGET"* ]]
}

@test "refuses a target that holds the temporary folder" {
    [ -n "$TARGET" ] || skip "no block device"
    mkdir -p "$BATS_TEST_TMPDIR/scratch"
    ARGS=(--disk /dev/sda --target "$TARGET" --temp "$BATS_TEST_TMPDIR/scratch" --yes --dry-run)
    run_script STUB_TMP_SOURCE="${TARGET}3" STUB_ANCESTORS="${TARGET#/dev/}3 ${TARGET#/dev/}"
    [ "$status" -eq 1 ]
    [[ "$output" == *"the temporary folder is on $TARGET"* ]]
}

@test "refuses a partition as the target" {
    [ -n "$TARGET" ] || skip "no block device"
    ARGS=(--disk /dev/sda --target "$TARGET" --yes --dry-run)
    run_script STUB_TYPE=part
    [ "$status" -eq 1 ]
    [[ "$output" == *"is a partition; give the whole disk"* ]]
}

@test "stops when lsblk cannot tell whether the target is in use" {
    [ -n "$TARGET" ] || skip "no block device"
    ARGS=(--disk /dev/sda --target "$TARGET" --yes --dry-run)
    run_script STUB_LSBLK_FAIL=1
    [ "$status" -eq 1 ]
    [[ "$output" == *"cannot check whether $TARGET is in use"* ]]
    ! grep -q '^cli \[restore\]$' "$CALLS"
}

@test "stops when it cannot tell which device holds the backup" {
    [ -n "$TARGET" ] || skip "no block device"
    ARGS=(--disk /dev/sda --target "$TARGET" --yes --dry-run)
    stub findmnt 'case "$*" in *FSTYPE*) echo ext4;; *SOURCE*/mnt/backup*) exit 1;; *SOURCE*) echo tmpfs;; esac'
    run_script
    [ "$status" -eq 1 ]
    [[ "$output" == *"cannot tell which device holds /mnt/backup"* ]]
}

@test "asks to type the target name" {
    [ -n "$TARGET" ] || skip "no block device"
    ARGS=(--disk /dev/sda --target "$TARGET" --dry-run)
    run env PATH="$STUBS:/usr/bin:/bin" HOME="$BATS_TEST_TMPDIR" bash -c "echo wrong | bash '$SCRIPT' --cli '$PACKAGE' --backup file:///mnt/backup --disk /dev/sda --target '$TARGET' --dry-run"
    [ "$status" -eq 1 ]
    [[ "$output" == *"not confirmed"* ]]

    run env PATH="$STUBS:/usr/bin:/bin" HOME="$BATS_TEST_TMPDIR" bash -c "echo '$TARGET' | bash '$SCRIPT' --cli '$PACKAGE' --backup file:///mnt/backup --disk /dev/sda --target '$TARGET' --dry-run"
    [ "$status" -eq 0 ]
}

@test "builds the restore command" {
    [ -n "$TARGET" ] || skip "no block device"
    mkdir -p "$BATS_TEST_TMPDIR/scratch"
    ARGS=(--disk /dev/sda --target "$TARGET" --version 2 --temp "$BATS_TEST_TMPDIR/scratch" --yes --dry-run -- --passphrase=secret)
    run_script
    [ "$status" -eq 0 ]
    [[ "$output" == *"duplicati-cli restore file:///mnt/backup /dev/sda/\\*"* ]]
    [[ "$output" == *"--restore-path=@diskimage://$TARGET"* ]]
    [[ "$output" == *"--overwrite=true"* ]]
    [[ "$output" == *"--diskimage-restore-skip-zero-blocks=true"* ]]
    [[ "$output" == *"--version=2"* ]]
    [[ "$output" == *"--tempdir=$BATS_TEST_TMPDIR/scratch"* ]]
    [[ "$output" == *"--passphrase=secret"* ]]
    [[ "$output" == *"blockdev --rereadpt $TARGET"* ]]
    # A dry run does not restore
    ! grep -q '^cli \[restore\]$' "$CALLS"
}

@test "runs the restore and checks the partition table" {
    [ -n "$TARGET" ] || skip "no block device"
    ARGS=(--disk /dev/sda --target "$TARGET" --yes)
    run_script
    [ "$status" -eq 0 ]
    grep -q '^cli \[restore\]$' "$CALLS"
    grep -q '^cli \[/dev/sda/\*\]$' "$CALLS"
    grep -q "^blockdev --rereadpt $TARGET\$" "$CALLS"
    grep -q "^sgdisk -v $TARGET\$" "$CALLS"
    [[ "$output" == *"Partition table on $TARGET: gpt"* ]]
}

@test "checks the disk after a restore with warnings, but not after a failed one" {
    [ -n "$TARGET" ] || skip "no block device"
    ARGS=(--disk /dev/sda --target "$TARGET" --yes)
    run_script STUB_RESTORE_STATUS=2
    [ "$status" -eq 0 ]
    [[ "$output" == *"finished with warnings"* ]]
    grep -q "^sgdisk -v $TARGET\$" "$CALLS"

    : > "$CALLS"
    run_script STUB_RESTORE_STATUS=100
    [ "$status" -eq 1 ]
    [[ "$output" == *"exited with code 100"* ]]
    ! grep -q '^sgdisk' "$CALLS"
}

# Prints a GPT layout as sfdisk --dump does: EFI, reserved, Windows and recovery partition
windows_layout() {
    cat <<'EOF'
label: gpt
label-id: 11B3F97F-114A-437A-8052-64863273E72E
device: disk.img
unit: sectors
first-lba: 2048
last-lba: 2047966
sector-size: 512

disk.img1 : start=        2048, size=      204800, type=C12A7328-F81F-11D2-BA4B-00A0C93EC93B, uuid=1412D955-4AE9-4CC7-802C-895D90042EF1, name="EFI size=5 : start=7"
disk.img2 : start=      206848, size=       32768, type=E3C9E316-0B5C-4DB8-817D-F92DF00215AE, uuid=4C178064-0B7E-4C64-A428-87D03E14A21A
disk.img3 : start=      239616, size=     1433600, type=EBD0A0A2-B9E5-4433-87C0-68B6B72699C7, uuid=B31FA582-FAB4-4D5A-B71B-C5E52C065A4D
disk.img4 : start=     1673216, size=      307200, type=DE94BBA4-06D1-4D40-A16A-BFD50179D6AC, uuid=C923E7EA-D6CE-4BD5-A7D7-A3AD1BD3A0C0, attrs="RequiredPartition GUID:63"
EOF
}

@test "--shrink needs a temporary folder" {
    ARGS=(--disk /dev/sda --shrink)
    run_script
    [ "$status" -eq 1 ]
    [[ "$output" == *"--shrink needs --temp"* ]]
}

@test "--shrink makes one partition smaller and moves the ones behind it" {
    source "$SCRIPT"
    # The script has a function "run" of its own, so the one of bats cannot be used here
    local output
    output=$(plan_layout 3 $((600 * 2048)) < <(windows_layout))
    [[ "$output" != *"last-lba"* ]]
    [[ "$output" == *'1 : start=2048, size=204800, type=C12A7328-F81F-11D2-BA4B-00A0C93EC93B, uuid=1412D955-4AE9-4CC7-802C-895D90042EF1, name="EFI size=5 : start=7"'* ]]
    [[ "$output" == *"3 : start=239616, size=679936, type=EBD0"* ]]
    [[ "$output" == *"4 : start=919552, size=307200, type=DE94"*'attrs="RequiredPartition GUID:63"'* ]]
    # The second GPT needs the last 33 sectors
    [ $((919552 + 307200)) -le $((600 * 2048 - 33)) ]
}

@test "--shrink keeps the layout when the target is large enough" {
    source "$SCRIPT"
    [ "$(plan_layout 3 $((1000 * 2048)) < <(windows_layout) | layout_partitions)" = "$(windows_layout | layout_partitions)" ]
}

@test "--shrink refuses a target that cannot hold the other partitions" {
    source "$SCRIPT"
    if plan_layout 3 $((200 * 2048)) < <(windows_layout); then false; fi
    # Without an NTFS partition there is nothing to make smaller
    if plan_layout 0 $((600 * 2048)) < <(windows_layout); then false; fi
}

# Runs restore_shrunk on image files. The restore makes a disk with the layout in
# LAYOUT, and writes the number of each partition to its first sector
run_shrunk() {
    TEMP="$BATS_TEST_TMPDIR/scratch: 1"
    IMAGE="$BATS_TEST_TMPDIR/target.img"
    mkdir -p "$TEMP"
    truncate -s 32M "$IMAGE"
    printf 'old data' | dd of="$IMAGE" bs=1M seek=1 conv=notrunc status=none
    stub blockdev 'case "$1" in --getss) echo 512 ;; --getsz) echo $(($(stat -c %s "$2") / 512)) ;; esac'
    stub losetup 'case "$1" in --find) echo /dev/loop-test ;; esac'
    stub blkid 'exit 2'
    run env PATH="$STUBS:$PATH:/usr/sbin:/sbin" LAYOUT="$LAYOUT" bash -c '
        source "$1"
        TARGET=$2 TEMP_DIR=$3 BACKUP_URL=file:///x DISK=/dev/sda
        run_restore() {
            truncate -s 24M "$SHRINK_IMAGE"
            sfdisk --quiet "$SHRINK_IMAGE" <<<"$LAYOUT"
            local i
            for i in $(seq 1 "$(grep -c "^size" <<<"$LAYOUT")"); do
                echo "partition $i" | dd of="$SHRINK_IMAGE" bs=1M seek="$i" conv=notrunc status=none
            done
        }
        restore_shrunk cli' _ "$SCRIPT" "$IMAGE" "$TEMP"
}

@test "--shrink copies each partition of a disk with more than 9 partitions" {
    command -v sfdisk >/dev/null || [ -x /usr/sbin/sfdisk ] || skip "no sfdisk"
    LAYOUT="label: gpt"
    for i in $(seq 1 12); do LAYOUT+=$'\nsize=1M'; done
    run_shrunk
    [ "$status" -eq 0 ]
    for i in $(seq 1 12); do
        [ "$(dd if="$IMAGE" bs=1M skip="$i" count=1 status=none | head -n 1 | tr -d '\0')" = "partition $i" ]
    done
    [ -z "$(ls -A "$TEMP")" ]
}

@test "--shrink does not write to the target when no partitions are found" {
    command -v sfdisk >/dev/null || [ -x /usr/sbin/sfdisk ] || skip "no sfdisk"
    LAYOUT="label: gpt"
    run_shrunk
    [ "$status" -eq 1 ]
    [[ "$output" == *"no partitions were found"* ]]
    [ "$(dd if="$IMAGE" bs=1M skip=1 count=1 status=none | tr -d '\0')" = "old data" ]
    [ "$(tr -d '\0' < "$IMAGE" | wc -c)" -eq 8 ]
}
