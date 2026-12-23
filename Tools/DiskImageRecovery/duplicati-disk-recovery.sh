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
#  - With --shrink, a disk can be restored to a smaller one: the largest NTFS
#    partition is made smaller, and the partitions behind it are moved.
#
# Usage: duplicati-disk-recovery.sh --cli <folder|zip> --backup <storage-URL>
#            [--disk <path in backup>] [--target <device>] [--version <n>]
#            [--temp <folder>] [--shrink] [--yes] [--dry-run]
#            [-- <more Duplicati options>]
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
SHRINK=0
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
            --shrink) SHRINK=1; shift ;;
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
    if [ "$SHRINK" -eq 1 ]; then
        [ -n "$TEMP_DIR" ] || die "--shrink needs --temp: the disk is first restored to an image file in that folder"
        local tool
        for tool in ntfsresize sfdisk losetup; do
            command -v "$tool" >/dev/null || die "--shrink needs $tool, which is not installed"
        done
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

# Runs the command line with the extra options. It exits with 2 when all files were
# restored, but there were warnings
run_restore() {
    local status=0
    run "$@" "${EXTRA_OPTIONS[@]}" || status=$?
    if [ "$status" -eq 2 ]; then
        echo "Warning: the restore finished with warnings, see above" >&2
        return 0
    fi
    [ "$status" -eq 0 ] || echo "The command line exited with code $status" >&2
    return "$status"
}

restore() {
    local cli=$1
    local args=(restore "$BACKUP_URL" "$DISK/*"
        "--restore-path=@diskimage://$TARGET"
        --overwrite=true
        --diskimage-restore-skip-zero-blocks=true)
    [ -n "$VERSION" ] && args+=("--version=$VERSION")
    [ -n "$TEMP_DIR" ] && args+=("--tempdir=$TEMP_DIR")
    run_restore "$cli" "${args[@]}" || die "the disk could not be restored"
}

# Reads a disk layout as printed by "sfdisk --dump", and prints the layout for a
# disk of the given number of sectors, as input for sfdisk. When the partitions do
# not fit, the partition with the given number is made smaller and the partitions
# behind it are moved to the front by the same amount, in whole MiB, so they stay
# aligned. All other fields (type, id, name, attributes) are kept.
plan_layout() {
    local number=$1 sectors=$2
    awk -v number="$number" -v sectors="$sectors" '
        function field(line, name,    value) {
            match(line, name "= *[0-9]+")
            value = substr(line, RSTART, RLENGTH)
            sub(".*= *", "", value)
            return value + 0
        }
        /^label:/ { gpt = /gpt/ }
        # The last usable sector of the old disk does not hold for the new one
        /^(label|label-id|unit|first-lba):/ { print; next }
        / : start=/ {
            count++
            lines[count] = $0
            starts[count] = field($0, "start")
            sizes[count] = field($0, "size")
            # The number of the partition is at the end of its name
            name = $0; sub(" *: start=.*", "", name)
            match(name, /[0-9]+$/); numbers[count] = substr(name, RSTART) + 0
            if (numbers[count] == number) shrink = count
            if (starts[count] + sizes[count] > end) end = starts[count] + sizes[count]
        }
        END {
            # A GPT keeps its second copy in the last 33 sectors
            usable = sectors - (gpt ? 33 : 0)
            cut = end > usable ? int((end - usable + 2047) / 2048) * 2048 : 0
            if (cut > 0 && (!shrink || sizes[shrink] <= cut)) exit 1
            print ""
            for (i = 1; i <= count; i++) {
                start = starts[i]; size = sizes[i]
                if (cut > 0 && i == shrink) size -= cut
                else if (cut > 0 && starts[i] > starts[shrink]) start -= cut
                match(lines[i], "size= *[0-9]+")
                rest = substr(lines[i], RSTART + RLENGTH)
                printf "%d : start=%d, size=%d%s\n", numbers[i], start, size, rest
            }
        }'
}

# Prints the number, start and size in sectors of the partitions of a layout. The
# number is all digits at the end of the name, which can be a path with any characters
layout_partitions() {
    awk '
        match($0, / *: start= *[0-9]+, size= *[0-9]+/) {
            name = substr($0, 1, RSTART - 1)
            fields = substr($0, RSTART, RLENGTH)
            if (!match(name, /[0-9]+$/)) next
            number = substr(name, RSTART)
            gsub(/[^0-9]+/, " ", fields)
            split(fields, values, " ")
            print number, values[1], values[2]
        }'
}

LOOP=""
SHRINK_IMAGE=""

shrink_cleanup() {
    [ -z "$LOOP" ] || losetup -d "$LOOP" 2>/dev/null || true
    [ -z "$SHRINK_IMAGE" ] || rm -f "$SHRINK_IMAGE"
}

# Attaches a range of sectors of the image as a device, whose name is put in LOOP
attach() {
    LOOP=$(losetup --find --show --offset "$(($1 * 512))" --sizelimit "$(($2 * 512))" "$SHRINK_IMAGE") || die "cannot attach the image file"
}

detach() {
    losetup -d "$LOOP"
    LOOP=""
}

# Restores the disk to an image file, makes its largest NTFS partition small
# enough for the target, and copies the partitions to the target
restore_shrunk() {
    local cli=$1 dump plan number start size new_start new_size minimum type
    [ "$(blockdev --getss "$TARGET")" = 512 ] || die "--shrink supports only disks with 512-byte logical sectors"

    SHRINK_IMAGE="$TEMP_DIR/duplicati-shrink-$$.img"
    trap shrink_cleanup EXIT
    local args=(restore "$BACKUP_URL" "$DISK/*" "--restore-path=@diskimage-file://$(cd "$TEMP_DIR" && pwd)/$(basename "$SHRINK_IMAGE")" "--tempdir=$TEMP_DIR")
    [ -n "$VERSION" ] && args+=("--version=$VERSION")
    run_restore "$cli" "${args[@]}" || die "the disk could not be restored; nothing was written to $TARGET"
    if [ "$DRY_RUN" -eq 1 ]; then
        echo "The partitions are then made to fit, and copied to $TARGET"
        return 0
    fi

    dump=$(sfdisk --dump "$SHRINK_IMAGE") || die "cannot read the partition table of the restored disk"
    if grep -qiE '^label: dos' <<<"$dump" && grep -qiE 'type= *(5|f|85)(,|$)' <<<"$dump"; then
        die "--shrink does not support disks with an extended partition"
    fi
    [ -n "$(layout_partitions <<<"$dump")" ] || die "no partitions were found on the restored disk; nothing was written to $TARGET"

    # The largest NTFS partition is the one to make smaller
    local shrink=0 largest=0
    while read -r number start size; do
        attach "$start" "$size"
        type=$(blkid -p -o value -s TYPE "$LOOP" 2>/dev/null || true)
        detach
        if [ "$type" = ntfs ] && [ "$size" -gt "$largest" ]; then
            shrink=$number
            largest=$size
        fi
    done < <(layout_partitions <<<"$dump")

    plan=$(plan_layout "$shrink" "$(blockdev --getsz "$TARGET")" <<<"$dump") || die "the disk cannot be made to fit on $TARGET: it needs a larger NTFS partition to take the space from"

    new_size=$(layout_partitions <<<"$plan" | awk -v n="$shrink" '$1 == n { print $3 }')
    if [ "$shrink" -ne 0 ] && [ "$new_size" -lt "$largest" ]; then
        start=$(layout_partitions <<<"$dump" | awk -v n="$shrink" '$1 == n { print $2 }')
        attach "$start" "$largest"
        local info
        info=$(ntfsresize --info --no-progress-bar "$LOOP" 2>&1) || { echo "$info" >&2; die "partition $shrink cannot be made smaller; nothing was written to $TARGET"; }
        minimum=$(sed -n 's/^You might resize at \([0-9]*\) bytes.*/\1/p' <<<"$info")
        [ -n "$minimum" ] || { echo "$info" >&2; die "cannot tell how small partition $shrink can be; nothing was written to $TARGET"; }
        if [ "$minimum" -gt $((new_size * 512)) ]; then
            die "the files on partition $shrink need $((minimum / 1048576)) MiB, but only $((new_size / 2048)) MiB fit on $TARGET; nothing was written to it"
        fi
        echo "Partition $shrink is made smaller, from $((largest / 2048)) to $((new_size / 2048)) MiB"
        ntfsresize --no-progress-bar --size "$((new_size * 512))" "$LOOP" < <(yes y) || die "partition $shrink could not be made smaller; nothing was written to $TARGET"
        detach
    fi

    # The start of the disk holds the boot code, and on an MBR disk also what a boot loader keeps before the first partition
    wipefs -a -q "$TARGET" || die "cannot clear $TARGET"
    local first=1
    if grep -qiE '^label: dos' <<<"$dump"; then
        first=$(layout_partitions <<<"$dump" | awk 'NR == 1 || $2 < min { min = $2 } END { print min }')
    fi
    dd if="$SHRINK_IMAGE" of="$TARGET" bs=440 count=1 conv=notrunc status=none
    if [ "$first" -gt 1 ]; then
        dd if="$SHRINK_IMAGE" of="$TARGET" bs=512 skip=1 seek=1 count="$((first - 1))" conv=notrunc status=none
    fi
    sfdisk --quiet --no-reread --wipe never "$TARGET" <<<"$plan" || die "cannot write the partition table to $TARGET"

    while read -r number start size; do
        read -r new_start new_size < <(layout_partitions <<<"$plan" | awk -v n="$number" '$1 == n { print $2, $3 }')
        echo "Copying partition $number ($((new_size / 2048)) MiB)"
        dd if="$SHRINK_IMAGE" of="$TARGET" bs=1M iflag=skip_bytes,count_bytes,fullblock oflag=seek_bytes \
            skip="$((start * 512))" seek="$((new_start * 512))" count="$((new_size * 512))" conv=notrunc status=none
        [ "$start" -eq "$new_start" ] || move_boot_sector "$new_start" "$new_size"
    done < <(layout_partitions <<<"$dump")
    sync
}

# NTFS and FAT32 store the start of their partition in the boot sector, and a copy
# of that sector, which must be changed when the partition is moved
move_boot_sector() {
    local start=$1 size=$2 copy sector
    case "$(dd if="$TARGET" bs=512 skip="$start" count=1 status=none | tr -d '\0' | LC_ALL=C grep -aoE 'NTFS    |FAT32   ' | head -n 1)" in
        NTFS*) copy=$((start + size - 1)) ;;
        FAT32*) copy=$((start + 6)) ;;
        *) return 0 ;;
    esac
    for sector in "$start" "$copy"; do
        # shellcheck disable=SC2059 # the format is the four bytes, lowest first
        printf "$(printf '\\x%02x\\x%02x\\x%02x\\x%02x' $((start & 255)) $((start >> 8 & 255)) $((start >> 16 & 255)) $((start >> 24 & 255)))" |
            dd of="$TARGET" bs=1 seek="$((sector * 512 + 28))" conv=notrunc status=none
    done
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
    if [ "$SHRINK" -eq 1 ]; then
        restore_shrunk "$cli"
    else
        restore "$cli"
    fi
    verify
    echo "Done. Check the restored disk before booting from it."
}

# Only run when executed, so the tests can load the functions
if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    main "$@"
fi
