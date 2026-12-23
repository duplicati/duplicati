#!/usr/bin/env bash
#
# Checks that a disk in a disk image backup boots, by starting it in a virtual
# machine with qemu. The machine has no network and cannot change the backup:
#
#  - The disk is served over NBD with "serve-disk-image", read-only, so only the
#    blocks the machine reads are restored. With --full, the whole disk is
#    restored to an image file first, which needs more space but does not make
#    the machine wait for the backup.
#  - The writes of the machine go to a temporary file, which is deleted.
#  - The disk counts as booted when the machine has written to it. Firmware and
#    most boot loaders only read; the operating system writes once it has
#    started its disk driver and mounted its file systems. A machine that stops
#    at a boot error or a blue screen writes little or nothing.
#  - A screenshot is saved, for the cases this cannot tell apart.
#
# Usage: duplicati-boot-test.sh --cli <duplicati-cli> --backup <storage-URL>
#            --disk <path in backup> --work <folder> [--version <n>] [--full]
#            [--firmware auto|bios|uefi] [--bus sata|ide|nvme|virtio]
#            [--memory <MiB>] [--cpus <n>] [--timeout <seconds>]
#            [--min-writes <KiB>] [--settle <seconds>] [--screenshot <file>]
#            [--port <n>] [-- <more Duplicati options>]
#
# The exit code is 0 when the disk booted, 3 when it did not, and 1 when the
# test could not run.

set -euo pipefail

CLI=""
BACKUP_URL=""
DISK=""
WORK=""
VERSION=""
FULL=0
FIRMWARE=auto
BUS=sata
MEMORY=4096
CPUS=2
TIMEOUT=900
MIN_WRITES=1024
SETTLE=20
SCREENSHOT=""
PORT=10819
EXTRA_OPTIONS=()

QEMU=${DUPLICATI_BOOT_TEST_QEMU:-qemu-system-x86_64}
# Folders that hold the UEFI firmware, as packaged by the distributions
OVMF_FOLDERS=${DUPLICATI_BOOT_TEST_OVMF_FOLDERS:-"/usr/share/OVMF /usr/share/edk2/ovmf /usr/share/edk2/x64 /usr/share/edk2-ovmf/x64 /usr/share/qemu"}

RUN_FOLDER=""
SERVER_PID=""
QEMU_PID=""

die() {
    echo "Error: $*" >&2
    exit 1
}

usage() {
    sed -n '2,/^$/p' "$0" | sed 's/^# \{0,1\}//'
    exit "${1:-0}"
}

need_number() {
    if ! [[ "$2" =~ ^[0-9]+$ ]] || [ "$2" -eq 0 ]; then
        die "$1 must be a positive number"
    fi
}

parse_arguments() {
    while [ $# -gt 0 ]; do
        case "$1" in
            --cli) CLI=${2:?--cli needs a value}; shift 2 ;;
            --backup) BACKUP_URL=${2:?--backup needs a value}; shift 2 ;;
            --disk) DISK=${2:?--disk needs a value}; shift 2 ;;
            --work) WORK=${2:?--work needs a value}; shift 2 ;;
            --version) VERSION=${2:?--version needs a value}; shift 2 ;;
            --full) FULL=1; shift ;;
            --firmware) FIRMWARE=${2:?--firmware needs a value}; shift 2 ;;
            --bus) BUS=${2:?--bus needs a value}; shift 2 ;;
            --memory) MEMORY=${2:?--memory needs a value}; shift 2 ;;
            --cpus) CPUS=${2:?--cpus needs a value}; shift 2 ;;
            --timeout) TIMEOUT=${2:?--timeout needs a value}; shift 2 ;;
            --min-writes) MIN_WRITES=${2:?--min-writes needs a value}; shift 2 ;;
            --settle) SETTLE=${2:?--settle needs a value}; shift 2 ;;
            --screenshot) SCREENSHOT=${2:?--screenshot needs a value}; shift 2 ;;
            --port) PORT=${2:?--port needs a value}; shift 2 ;;
            -h|--help) usage 0 ;;
            --) shift; EXTRA_OPTIONS=("$@"); break ;;
            *) die "unknown argument: $1 (see --help)" ;;
        esac
    done

    [ -n "$CLI" ] || die "--cli is required: the duplicati-cli program"
    [ -n "$BACKUP_URL" ] || die "--backup is required: the storage URL of the backup"
    [ -n "$DISK" ] || die "--disk is required: the folder in the backup that holds geometry.json, for example /dev/sda"
    [ -n "$WORK" ] || die "--work is required: a folder for the temporary files, on a disk with enough space"
    if [ -n "$VERSION" ] && ! [[ "$VERSION" =~ ^[0-9]+$ ]]; then
        die "--version must be a number"
    fi
    need_number --memory "$MEMORY"
    need_number --cpus "$CPUS"
    need_number --timeout "$TIMEOUT"
    need_number --min-writes "$MIN_WRITES"
    need_number --port "$PORT"
    [[ "$SETTLE" =~ ^[0-9]+$ ]] || die "--settle must be a number"
    case "$FIRMWARE" in auto|bios|uefi) ;; *) die "--firmware must be auto, bios or uefi" ;; esac
    case "$BUS" in sata|ide|nvme|virtio) ;; *) die "--bus must be sata, ide, nvme or virtio" ;; esac
    command -v "$CLI" >/dev/null || die "the Duplicati command line was not found: $CLI"
    command -v "$QEMU" >/dev/null || die "$QEMU was not found; install qemu"
    command -v qemu-img >/dev/null || die "qemu-img was not found; install the qemu tools"
}

cleanup() {
    local status=$?
    trap - EXIT
    if [ -n "$QEMU_PID" ]; then
        kill "$QEMU_PID" 2>/dev/null || true
        wait "$QEMU_PID" 2>/dev/null || true
    fi
    if [ -n "$SERVER_PID" ]; then
        kill "$SERVER_PID" 2>/dev/null || true
        wait "$SERVER_PID" 2>/dev/null || true
    fi
    [ -z "$RUN_FOLDER" ] || rm -rf "${RUN_FOLDER:?}"
    exit "$status"
}

# Restores the whole disk to an image file, and prints nothing but the output of Duplicati
restore_disk() {
    local args=(restore "$BACKUP_URL" "$DISK/*" "--restore-path=@diskimage-file://$RUN_FOLDER/disk.img" "--tempdir=$RUN_FOLDER/tmp")
    [ -z "$VERSION" ] || args+=("--version=$VERSION")
    local status=0
    "$CLI" "${args[@]}" "${EXTRA_OPTIONS[@]}" || status=$?
    # 2 means that all files were restored, but there were warnings
    case "$status" in 0|2) ;; *) die "the disk could not be restored (exit code $status)" ;; esac
    [ -f "$RUN_FOLDER/disk.img" ] || die "the restore did not write the image file"
}

serve_disk() {
    local args=(serve-disk-image "$BACKUP_URL" "$DISK" "--nbd-image=$RUN_FOLDER/disk.img" "--nbd-listen=127.0.0.1:$PORT"
        --nbd-no-background-restore "--tempdir=$RUN_FOLDER/tmp")
    [ -z "$VERSION" ] || args+=("--version=$VERSION")
    "$CLI" "${args[@]}" "${EXTRA_OPTIONS[@]}" >"$RUN_FOLDER/server.log" 2>&1 &
    SERVER_PID=$!

    local waited=0
    until grep -q "nbd://" "$RUN_FOLDER/server.log"; do
        if ! kill -0 "$SERVER_PID" 2>/dev/null; then
            cat "$RUN_FOLDER/server.log" >&2
            die "the disk could not be served"
        fi
        [ "$waited" -lt "$TIMEOUT" ] || die "the disk was not served within $TIMEOUT seconds"
        sleep 1
        waited=$((waited + 1))
    done
}

# A GPT disk is started with UEFI, an MBR disk with the BIOS. The first partition
# of a GPT disk's protective MBR has type 0xEE, at byte 450.
detect_firmware() {
    [ "$FIRMWARE" = auto ] || return 0
    qemu-img dd -f raw -O raw "if=$1" "of=$RUN_FOLDER/mbr" bs=512 count=1 >/dev/null || die "the first sector of the disk could not be read"
    if [ "$(od -An -tx1 -j450 -N1 "$RUN_FOLDER/mbr" | tr -d ' ')" = ee ]; then
        FIRMWARE=uefi
    else
        FIRMWARE=bios
    fi
}

# Prints the code and the variables file of the UEFI firmware. The variables need
# a file of their own: without one, the firmware keeps them on the tested disk.
find_uefi_firmware() {
    local folder suffix
    for folder in $OVMF_FOLDERS; do
        for suffix in _4M.fd .fd .4m.fd; do
            if [ -f "$folder/OVMF_CODE$suffix" ] && [ -f "$folder/OVMF_VARS$suffix" ]; then
                echo "$folder/OVMF_CODE$suffix"
                echo "$folder/OVMF_VARS$suffix"
                return 0
            fi
        done
    done
    return 1
}

start_machine() {
    local source=$1 firmware
    local args=(-name duplicati-boot-test -m "$MEMORY" -smp "$CPUS" -nic none -display none -vga std -no-reboot
        -device qemu-xhci -device usb-tablet
        -drive "file=$source,format=raw,if=none,id=tested,snapshot=on" -monitor stdio)

    if [ -w /dev/kvm ]; then
        args+=(-accel kvm -cpu host)
    else
        echo "Warning: /dev/kvm cannot be used, so the machine is emulated, which is many times slower; consider a longer --timeout." >&2
        args+=(-accel tcg -cpu max)
    fi

    case "$BUS" in
        sata) args+=(-machine q35 -device "ide-hd,drive=tested,bootindex=1") ;;
        ide) args+=(-machine pc -device "ide-hd,drive=tested,bootindex=1") ;;
        nvme) args+=(-machine q35 -device "nvme,drive=tested,serial=duplicati,bootindex=1") ;;
        virtio) args+=(-machine q35 -device "virtio-blk-pci,drive=tested,bootindex=1") ;;
    esac

    if [ "$FIRMWARE" = uefi ]; then
        firmware=$(find_uefi_firmware) || die "the UEFI firmware was not found; install the ovmf (edk2) package"
        cp "$(sed -n 2p <<<"$firmware")" "$RUN_FOLDER/vars.fd"
        args+=(-drive "if=pflash,format=raw,readonly=on,file=$(sed -n 1p <<<"$firmware")" -drive "if=pflash,format=raw,file=$RUN_FOLDER/vars.fd")
    fi

    # The writes of the machine are kept in TMPDIR
    mkfifo "$RUN_FOLDER/monitor"
    TMPDIR="$RUN_FOLDER/tmp" "$QEMU" "${args[@]}" <"$RUN_FOLDER/monitor" >"$RUN_FOLDER/monitor.log" 2>"$RUN_FOLDER/qemu.log" &
    QEMU_PID=$!
    exec 9>"$RUN_FOLDER/monitor"
}

machine_runs() {
    kill -0 "$QEMU_PID" 2>/dev/null
}

# Sends a command to the monitor; a machine that just stopped is noticed by the caller
monitor() {
    { echo "$1" >&9; } 2>/dev/null || true
}

# Prints the bytes the machine read from or wrote to the tested disk
disk_bytes() {
    local value
    value=$(tr -d '\r' <"$RUN_FOLDER/monitor.log" | sed -n "s/^tested.*[: ]$1=\([0-9]*\).*/\1/p" | tail -n 1)
    echo "${value:-0}"
}

take_screenshot() {
    [ -n "$SCREENSHOT" ] || return 0
    rm -f "$RUN_FOLDER/screen"
    case "$SCREENSHOT" in
        *.png) monitor "screendump $RUN_FOLDER/screen -f png" ;;
        *) monitor "screendump $RUN_FOLDER/screen" ;;
    esac
    for _ in 1 2 3 4 5; do
        sleep 1
        [ ! -s "$RUN_FOLDER/screen" ] || break
    done
    if [ -s "$RUN_FOLDER/screen" ]; then
        cp "$RUN_FOLDER/screen" "$SCREENSHOT"
        echo "Screenshot: $SCREENSHOT"
    else
        echo "Warning: no screenshot could be taken" >&2
    fi
}

# Waits until the machine has written enough, and returns 3 when it does not
watch_machine() {
    local start=$SECONDS written=0
    while [ $((SECONDS - start)) -lt "$TIMEOUT" ]; do
        if ! machine_runs; then
            cat "$RUN_FOLDER/qemu.log" >&2
            echo "NOT BOOTED: the machine stopped or restarted after $((SECONDS - start)) seconds, with $((written / 1024)) KiB written to the disk"
            return 3
        fi
        if [ -n "$SERVER_PID" ] && ! kill -0 "$SERVER_PID" 2>/dev/null; then
            tail -n 20 "$RUN_FOLDER/server.log" >&2
            die "the disk is no longer served"
        fi
        monitor "info blockstats"
        sleep 2
        written=$(disk_bytes wr_bytes)
        if [ "$written" -ge $((MIN_WRITES * 1024)) ]; then
            echo "BOOTED: the machine wrote $((written / 1024)) KiB to the disk after $((SECONDS - start)) seconds (read $(($(disk_bytes rd_bytes) / 1048576)) MiB)"
            sleep "$SETTLE"
            if ! machine_runs; then
                echo "NOT BOOTED: the machine stopped or restarted soon after that"
                return 3
            fi
            take_screenshot
            return 0
        fi
    done

    echo "NOT BOOTED: the machine wrote only $((written / 1024)) KiB to the disk in $TIMEOUT seconds (read $(($(disk_bytes rd_bytes) / 1048576)) MiB)"
    take_screenshot
    return 3
}

main() {
    parse_arguments "$@"
    mkdir -p "$WORK" || die "cannot create $WORK"
    RUN_FOLDER=$(mktemp -d "$(cd "$WORK" && pwd)/boot-test.XXXXXX") || die "cannot write to $WORK"
    mkdir "$RUN_FOLDER/tmp"
    trap cleanup EXIT
    trap 'exit 1' INT TERM
    # Writing to the monitor of a machine that just stopped must fail, not end the
    # script without cleanup. A handler, unlike '', is not inherited by the programs
    trap : PIPE

    local source
    if [ "$FULL" -eq 1 ]; then
        restore_disk
        source="$RUN_FOLDER/disk.img"
    else
        serve_disk
        source="nbd://127.0.0.1:$PORT/disk"
    fi

    detect_firmware "$source"
    echo "Starting $DISK with $FIRMWARE firmware"
    start_machine "$source"
    watch_machine
}

# Only run when executed, so the tests can load the functions
if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    main "$@"
fi
