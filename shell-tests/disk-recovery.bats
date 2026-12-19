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
EOF
    # Zip files do not keep the executable bit; the script must set it
    chmod -x "$PACKAGE/duplicati-cli"

    # No folder is mounted from a disk, unless set
    stub findmnt 'case "$*" in *FSTYPE*) echo "${STUB_TMP_FSTYPE:-ext4}";; *SOURCE*) echo "${STUB_SOURCE:-}";; esac'
    stub lsblk 'case "$*" in *MOUNTPOINTS*) echo "${STUB_MOUNTPOINTS:-}";; *PKNAME*) echo "${STUB_PKNAME:-}";; *) echo "lsblk $*";; esac'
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
    run_script STUB_SOURCE="${TARGET}1" STUB_PKNAME="${TARGET#/dev/}"
    [ "$status" -eq 1 ]
    [[ "$output" == *"the backup is on $TARGET"* ]]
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
