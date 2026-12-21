#!/usr/bin/env bash
#
# Restores a disk image backup to a disk from a Linux live system, such as the
# Ubuntu or Debian live media or SystemRescue. It handles what makes such a
# restore fail in a live system:
#
#  - The command line tools are run from a folder that allows executing them;
#    live systems often mount /run, /media and USB sticks with noexec.
#  - The temporary files go to a folder on a disk when one is given, as the
#    live system keeps /tmp in memory.
#  - The target must be a disk that is not mounted and is not the disk holding
#    the backup, and it is confirmed by typing its name.
#  - After the restore, the partition table is re-read and checked.
#
# Usage: duplicati-disk-recovery.sh --cli <folder|zip> --backup <storage-URL>
#            [--disk <path in backup>] [--target <device>] [--version <n>]
#            [--temp <folder>] [--yes] [--dry-run] [-- <more Duplicati options>]
#
# With --dry-run, the commands are printed instead of run, except for listing
# the disks in the backup.

set -euo pipefail

CLI_SOURCE=""
BACKUP_URL=""
DISK=""
TARGET=""
VERSION=""
TEMP_DIR=""
ASSUME_YES=0
DRY_RUN=0
EXTRA_OPTIONS=()

# Folders tried, in order, for the command line tools; the first one where a
# file can be created and executed is used
CLI_FOLDERS=${DUPLICATI_RECOVERY_CLI_FOLDERS:-"/opt/duplicati-recovery /usr/local/lib/duplicati-recovery $HOME/duplicati-recovery"}

die() {
    echo "Error: $*" >&2
    exit 1
}

usage() {
    sed -n '2,/^$/p' "$0" | sed 's/^# \{0,1\}//'
    exit "${1:-0}"
}

parse_arguments() {
    while [ $# -gt 0 ]; do
        case "$1" in
            --cli) CLI_SOURCE=${2:?--cli needs a value}; shift 2 ;;
            --backup) BACKUP_URL=${2:?--backup needs a value}; shift 2 ;;
            --disk) DISK=${2:?--disk needs a value}; shift 2 ;;
            --target) TARGET=${2:?--target needs a value}; shift 2 ;;
            --version) VERSION=${2:?--version needs a value}; shift 2 ;;
            --temp) TEMP_DIR=${2:?--temp needs a value}; shift 2 ;;
            --yes) ASSUME_YES=1; shift ;;
            --dry-run) DRY_RUN=1; shift ;;
            -h|--help) usage 0 ;;
            --) shift; EXTRA_OPTIONS=("$@"); break ;;
            *) die "unknown argument: $1 (see --help)" ;;
        esac
    done

    [ -n "$CLI_SOURCE" ] || die "--cli is required: the Duplicati command line package (zip) or the folder it is extracted to"
    [ -n "$BACKUP_URL" ] || die "--backup is required: the storage URL of the backup"
    if [ -n "$VERSION" ] && ! [[ "$VERSION" =~ ^[0-9]+$ ]]; then
        die "--version must be a number"
    fi
    return 0
}

# Prints the command, and runs it unless this is a dry run
run() {
    printf '+'
    printf ' %q' "$@"
    printf '\n'
    if [ "$DRY_RUN" -eq 0 ]; then
        "$@"
    fi
}

# Finds a folder where files can be created and executed
find_executable_folder() {
    local folder probe
    for folder in $CLI_FOLDERS; do
        mkdir -p "$folder" 2>/dev/null || continue
        probe="$folder/.exec-probe-$$"
        if printf '#!/bin/sh\nexit 0\n' > "$probe" 2>/dev/null && chmod +x "$probe" && "$probe" 2>/dev/null; then
            rm -f "$probe"
            echo "$folder"
            return 0
        fi
        rm -f "$probe" 2>/dev/null || true
    done
    return 1
}

# Places the command line tools in a folder that allows executing them, and
# prints the path of duplicati-cli
install_cli() {
    local folder target
    folder=$(find_executable_folder) || die "no folder allows executing programs; tried: $CLI_FOLDERS"
    target="$folder/cli"

    if [ -x "$target/duplicati-cli" ]; then
        echo "$target/duplicati-cli"
        return 0
    fi

    rm -rf "${target:?}"
    mkdir -p "$target"
    if [ -d "$CLI_SOURCE" ]; then
        cp -R "$CLI_SOURCE"/. "$target"/
    elif [ -f "$CLI_SOURCE" ]; then
        local extract="$folder/extract-$$"
        mkdir -p "$extract"
        if command -v unzip >/dev/null; then
            unzip -q "$CLI_SOURCE" -d "$extract"
        else
            python3 -m zipfile -e "$CLI_SOURCE" "$extract"
        fi
        # The package holds a single top-level folder
        local inner
        inner=$(find "$extract" -mindepth 1 -maxdepth 1 -type d | head -n 1)
        cp -R "${inner:-$extract}"/. "$target"/
        rm -rf "${extract:?}"
    else
        die "the command line package was not found: $CLI_SOURCE"
    fi

    # Zip files do not keep the executable bit
    chmod -R a+rX "$target"
    find "$target" -maxdepth 1 -type f \( -name 'duplicati-*' -o -name 'Duplicati.*' ! -name '*.dll' ! -name '*.json' ! -name '*.pdb' \) -exec chmod a+x {} +
    [ -x "$target/duplicati-cli" ] || die "duplicati-cli is not in the command line package"
    echo "$target/duplicati-cli"
}

# Checks that the temporary folder is not kept in memory
check_temp_folder() {
    local folder=${TEMP_DIR:-${TMPDIR:-/tmp}} fstype
    fstype=$(findmnt -n -o FSTYPE --target "$folder" 2>/dev/null || true)
    if [ "$fstype" = "tmpfs" ] || [ "$fstype" = "ramfs" ]; then
        echo "Warning: the temporary folder $folder is kept in memory ($fstype). Restoring a large disk can run out of memory;" >&2
        echo "         use --temp with a folder on a disk that is not the target." >&2
    fi
    if [ -n "$TEMP_DIR" ]; then
        mkdir -p "$TEMP_DIR" || die "cannot create the temporary folder $TEMP_DIR"
    fi
}

# Prints the disks in the backup, one per line: the paths of their geometry.json without the file name
list_disks() {
    local cli=$1
    local args=(find "$BACKUP_URL" "*geometry.json" --console-log-level=Warning)
    [ -n "$VERSION" ] && args+=("--version=$VERSION")
    "$cli" "${args[@]}" "${EXTRA_OPTIONS[@]}" | sed -n 's#^\(.*\)[/\\]geometry\.json\( .*\)\{0,1\}$#\1#p' | sort -u
}

# Prints the kernel names of the device that holds a path and of all devices
# below it, one per line, e.g. dm-0, sda2 and sda for a folder on LVM on /dev/sda2.
# Prints nothing for a folder that is not on a block device (tmpfs, NFS).
# Stops when it cannot tell, so a failed check never lets the restore go on.
devices_of_path() {
    local source
    source=$(findmnt -n -o SOURCE --target "$1" 2>/dev/null) || true
    [ -n "$source" ] || die "cannot tell which device holds $1"
    # btrfs shows the subvolume after the device: /dev/sda2[/@home]
    source=${source%%\[*}
    case "$source" in
        /dev/*) ;;
        *) return 0 ;;
    esac
    lsblk -n -r -s -o KNAME "$source" 2>/dev/null || die "cannot list the devices below $source (lsblk failed)"
}

# Stops when a path is on the target disk or on a partition, volume or array that uses it
check_not_on_target() {
    local what=$1 path=$2 target_name=$3 devices
    devices=$(devices_of_path "$path") || exit 1
    if grep -qx "$target_name" <<<"$devices"; then
        die "$what is on $TARGET, which would be overwritten"
    fi
}

check_target() {
    [ -e "$TARGET" ] || die "$TARGET does not exist"
    # /dev/disk/by-id/... and other links are resolved, so the checks compare the real device
    TARGET=$(readlink -f "$TARGET") || die "cannot resolve $TARGET"
    [ -b "$TARGET" ] || die "$TARGET is not a block device"

    local type target_name
    type=$(lsblk -d -n -o TYPE "$TARGET" 2>/dev/null) || die "cannot read the type of $TARGET (lsblk failed)"
    case "$type" in
        disk|loop) ;;
        part) die "$TARGET is a partition; give the whole disk, for example /dev/sda" ;;
        *) die "$TARGET is a $type device, not a disk" ;;
    esac
    target_name=$(lsblk -d -n -r -o KNAME "$TARGET" 2>/dev/null) || die "cannot read the name of $TARGET (lsblk failed)"

    # Neither the disk nor any of its partitions may be mounted or used as swap.
    # MOUNTPOINT, not MOUNTPOINTS: older lsblk versions do not know the latter.
    local mounted
    mounted=$(lsblk -n -r -o MOUNTPOINT "$TARGET" 2>/dev/null) || die "cannot check whether $TARGET is in use (lsblk failed)"
    mounted=$(echo "$mounted" | grep -v '^\s*$' || true)
    [ -z "$mounted" ] || die "$TARGET is in use; unmount it first: $(echo "$mounted" | tr '\n' ' ')"

    # The backup and the temporary folder must not be on the target
    local backup_path=${BACKUP_URL#file://}
    if [ "$backup_path" != "$BACKUP_URL" ] || [ -e "$BACKUP_URL" ]; then
        check_not_on_target "the backup" "${backup_path%%\?*}" "$target_name"
    fi
    check_not_on_target "the temporary folder" "${TEMP_DIR:-${TMPDIR:-/tmp}}" "$target_name"
}

confirm() {
    [ "$ASSUME_YES" -eq 1 ] && return 0
    echo
    lsblk -o NAME,SIZE,MODEL,SERIAL,FSTYPE "$TARGET" 2>/dev/null || true
    echo
    echo "All data on $TARGET is replaced with $DISK from the backup."
    local answer
    read -r -p "Type the name of the target ($TARGET) to continue: " answer
    [ "$answer" = "$TARGET" ] || die "not confirmed"
}

restore() {
    local cli=$1
    local args=(restore "$BACKUP_URL" "$DISK/*"
        "--restore-path=@diskimage://$TARGET"
        --overwrite=true
        --diskimage-restore-skip-zero-blocks=true)
    [ -n "$VERSION" ] && args+=("--version=$VERSION")
    [ -n "$TEMP_DIR" ] && args+=("--tempdir=$TEMP_DIR")
    run "$cli" "${args[@]}" "${EXTRA_OPTIONS[@]}"
}

verify() {
    run blockdev --rereadpt "$TARGET" || true
    if [ "$DRY_RUN" -eq 1 ]; then
        return 0
    fi

    local pttype
    pttype=$(blkid -o value -s PTTYPE "$TARGET" 2>/dev/null || true)
    echo "Partition table on $TARGET: ${pttype:-none}"
    if [ "$pttype" = "gpt" ] && command -v sgdisk >/dev/null; then
        sgdisk -v "$TARGET"
    fi
    lsblk -o NAME,SIZE,FSTYPE,LABEL,PARTUUID "$TARGET" || true
}

main() {
    parse_arguments "$@"
    check_temp_folder

    local cli
    cli=$(install_cli)
    echo "Using $cli"

    if [ -z "$DISK" ]; then
        local disks
        disks=$(list_disks "$cli")
        [ -n "$disks" ] || die "the backup holds no disk images"
        if [ "$(echo "$disks" | wc -l)" -eq 1 ]; then
            DISK=$disks
        else
            echo "The backup holds these disks:"
            while IFS= read -r line; do echo "  $line"; done <<<"$disks"
            die "choose one with --disk"
        fi
    fi
    echo "Disk in the backup: $DISK"

    if [ -z "$TARGET" ]; then
        echo "Disks on this machine:"
        lsblk -d -o NAME,SIZE,MODEL,SERIAL,TYPE | sed 's/^/  /'
        die "choose the disk to restore to with --target, for example --target /dev/sda"
    fi

    check_target
    confirm
    restore "$cli"
    verify
    echo "Done. Check the restored disk before booting from it."
}

# Only run when executed, so the tests can load the functions
if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    main "$@"
fi
