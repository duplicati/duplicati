# Restoring a disk image backup from a live system

`duplicati-disk-recovery.sh` restores a disk image backup to a disk of a
machine that is started from a Linux live system, for example the Ubuntu or
Debian live media, or SystemRescue. This is how a machine whose system disk
failed is brought back: start it from the live media, then restore the disk.

## What is needed

- The live system, started on the machine (or virtual machine) to restore.
- The Duplicati command line package for Linux
  (`duplicati-<version>-linux-x64-cli.zip`), for example on a USB stick or
  downloaded in the live system.
- Access to the backup: a storage URL the live system can reach, or a USB disk
  or network share with the backup.

## Usage

```sh
sudo bash duplicati-disk-recovery.sh \
    --cli /media/usb/duplicati-2.4.2.101_canary_2026-12-18-linux-x64-cli.zip \
    --backup "file:///media/usb/backup" \
    --target /dev/sda \
    --temp /media/usb/tmp \
    -- --passphrase=...
```

Without `--disk`, the script lists the disks in the backup and uses the only
one, or asks to choose with `--disk`. Without `--target`, it lists the disks of
the machine. Options after `--` are passed to Duplicati, for example
`--passphrase`, `--dbpath` or the options of the storage.

| Option | Meaning |
| --- | --- |
| `--cli <zip or folder>` | The command line package, or the folder it is extracted to. |
| `--backup <URL>` | The storage URL of the backup. |
| `--disk <path>` | The disk in the backup, the folder that holds its `geometry.json` (e.g. `/dev/sda` or `\\.\PhysicalDrive0`). |
| `--target <device>` | The disk to restore to. All data on it is replaced. |
| `--version <n>` | The backup version; the newest by default. |
| `--temp <folder>` | The folder for temporary files, on a disk that is not the target. |
| `--shrink` | Restore to a disk that is smaller than the one in the backup, see below. |
| `--yes` | Do not ask to confirm the target. |
| `--dry-run` | Print the restore command instead of running it. |

## What the script takes care of

- **Running the tools.** Live systems mount `/run`, `/media` and USB sticks
  with `noexec`, and zip files do not keep the executable bit. The tools are
  copied to the first folder that allows running programs (`/opt`,
  `/usr/local/lib`, then the home folder), and marked executable.
- **Temporary files.** Live systems keep `/tmp` in memory, which can run out
  while a large disk is restored. The script warns about it; use `--temp` with
  a folder on a disk.
- **The target.** It must be a whole disk (not a partition) that is not
  mounted or used as swap, and that holds neither the backup nor the temporary
  folder, also not through a partition, LVM volume or RAID array on it. Links
  such as `/dev/disk/by-id/...` are resolved first. When `lsblk` or `findmnt`
  cannot answer one of these checks, the script stops instead of going on. The
  name of the disk must be typed to confirm it.
- **After the restore.** The partition table is re-read, its type is shown,
  and a GPT disk is checked with `sgdisk -v` when it is installed.

## Restoring to a smaller disk

With `--shrink`, a disk can be restored to a smaller one, for example a 1 TB
hard disk with 200 GB of files to a 500 GB SSD:

1. The disk is restored to a sparse image file in the `--temp` folder. It needs
   about as much space as the data on the disk, on a file system with sparse
   files (not FAT32 or exFAT), and is deleted at the end.
2. The largest NTFS partition is made smaller with `ntfsresize`, by as much as
   is needed. The partitions behind it, such as the recovery partition, are
   moved to the front.
3. The partition table is written to the target with the same disk and
   partition ids, and the partitions are copied.

The target is not written before the partition has been made to fit. When the
files need more space than the target has, or `ntfsresize` finds errors in the
file system, the script stops and the target is unchanged. A target that is
large enough gets the original layout.

It needs `ntfsresize` (package `ntfs-3g`), `sfdisk` and `losetup`. Disks with an
extended partition, or with 4096-byte logical sectors, are not supported, and
only NTFS partitions are made smaller. Windows checks the file system when it
starts for the first time after this. If the recovery environment is not found
after its partition was moved, run `reagentc /disable` and `reagentc /enable`.

## Tests

The scripts are tested with bats: `bats shell-tests`.

# Testing that a disk image backup boots

`duplicati-boot-test.sh` starts a disk from a disk image backup in a qemu
virtual machine and reports whether an operating system came up. Neither the
backup nor the original disk is changed, and the machine has no network, so it
cannot disturb the original.

```sh
bash duplicati-boot-test.sh \
    --cli duplicati-cli \
    --backup "file:///mnt/backup" \
    --disk /dev/sda \
    --work /var/tmp/boot-test \
    --screenshot /var/tmp/server01.png \
    -- --passphrase=... --dbpath=/var/lib/duplicati/server01.sqlite
```

It needs `qemu-system-x86_64` and `qemu-img`, for a UEFI disk also the `ovmf`
(`edk2`) package, and should run where `/dev/kvm` can be used; without it the
machine is emulated, which is many times slower.

By default the disk is served with `serve-disk-image`, and only the blocks the
machine reads are restored. Each read then waits for the backup, so give
`--dbpath` with the local database, and use `--full` when the storage is slow: it
restores the whole disk to the `--work` folder before the machine starts.

**How it decides.** The disk passes (exit code 0) when the machine has written at
least 1 MiB (`--min-writes`) to it. Firmware and boot loaders write little, while
an operating system writes once its disk driver works and its file systems are
mounted. The exit code is 3 when that does not happen within `--timeout` seconds
or the machine stops or restarts, and 1 when the test could not run. This does not
show that the services on the machine work, and a system that writes to the disk
from a repair environment can pass as well, so look at the screenshot.

A UEFI machine starts without the boot entries of the original machine, so it only
finds the fallback boot loader, `\EFI\BOOT\BOOTX64.EFI`. A disk without that file,
as some Linux installations leave it, is reported as not booted, although it starts
on its original machine.

Windows needs the driver for the disk controller to be enabled. When it stops with
`INACCESSIBLE_BOOT_DEVICE`, try another controller with `--bus`: `sata` (the
default), `ide`, `nvme` or `virtio`.
