// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

using Duplicati.Library.Localization.Short;

namespace Duplicati.Library.SourceProvider.DiskImage.General;

/// <summary>
/// Localization strings for the DiskImage module.
/// </summary>
internal static class Strings
{
    /// <summary>
    /// Display name for the source provider.
    /// </summary>
    public static string ProviderDisplayName => LC.L("Disk Image Provider");

    /// <summary>
    /// Description for the source provider.
    /// </summary>
    public static string ProviderDescription => LC.L(
        "Expose disks, partitions, and filesystems as a virtual folder structure.");

    /// <summary>
    /// Error message when the partition to back up is not on the disk.
    /// </summary>
    /// <param name="partition">The path segment of the partition, such as part_GPT_1.</param>
    /// <param name="devicePath">The path of the disk.</param>
    public static string SourcePartitionNotFound(string partition, string devicePath) => LC.L(
        "The partition {0} is not on the disk {1}. Select the partition to back up again.", partition, devicePath);

    /// <summary>
    /// Error message when the partition to back up is named for another kind of partition table than the disk has.
    /// </summary>
    /// <param name="partition">The path segment of the partition, such as part_MBR_1.</param>
    /// <param name="devicePath">The path of the disk.</param>
    /// <param name="tableType">The kind of partition table that the disk has.</param>
    public static string SourcePartitionTableMismatch(string partition, string devicePath, string tableType) => LC.L(
        "The partition {0} is not on the disk {1}, which has a {2} partition table. The disk was changed, or this version reads its partition table in another way. Select the partition to back up again.", partition, devicePath, tableType);

    /// <summary>
    /// Display name for the restore provider.
    /// </summary>
    public static string RestoreProviderDisplayName => LC.L("Disk Image Restore Provider");

    /// <summary>
    /// Description for the restore provider.
    /// </summary>
    public static string RestoreProviderDescription => LC.L(
        "Restore disk images to physical disks, partitions, and filesystems.");

    /// <summary>
    /// Short description for the auto unmount option.
    /// </summary>
    public static string DiskRestoreAutoUnmountShort => LC.L("Auto unmount target disk.");

    /// <summary>
    /// Long description for the auto unmount option.
    /// </summary>
    public static string DiskRestoreAutoUnmountLong => LC.L("If set, the target disk will automatically unmount all volumes, pull the disk offline, and clear the readonly attributes before restore operations. This is a requirement for restore on Windows.");

    /// <summary>
    /// Short description for the skip partition table option.
    /// </summary>
    public static string DiskRestoreSkipPartitionTableShort => LC.L("Skip partition table restore.");

    /// <summary>
    /// Long description for the skip partition table option.
    /// </summary>
    public static string DiskRestoreSkipPartitionTableLong => LC.L("If set, the partition table (MBR/GPT) will not be restored, only the data within partitions.");

    /// <summary>
    /// Short description for the skip size validation option.
    /// </summary>
    public static string DiskRestoreSkipSizeValidationShort => LC.L("Skip target size validation.");

    /// <summary>
    /// Long description for the skip size validation option.
    /// </summary>
    public static string DiskRestoreSkipSizeValidationLong => LC.L("If set, the target disk size will not be validated against the source size before restoring.");

    /// <summary>
    /// Short description for the skip zero blocks option.
    /// </summary>
    public static string DiskRestoreSkipZeroBlocksShort => LC.L("Skip writing zero blocks that are already zero on the target disk.");

    /// <summary>
    /// Long description for the skip zero blocks option.
    /// </summary>
    public static string DiskRestoreSkipZeroBlocksLong => LC.L("A disk restore writes every block, including the blocks of unused space that contain only zeros. If set, such a block is first read from the target disk and is only written if the target does not already contain zeros there. This makes restores to new, trimmed or thinly provisioned disks faster and keeps thin virtual disks small, but it adds a read for each zero block, which can make restores to disks that contain old data slower. It does not apply to image file targets, which always skip such blocks unless the image is preallocated.");

    /// <summary>
    /// Short description for the restore disk GUID option.
    /// </summary>
    public static string DiskRestoreDiskGuidShort => LC.L("The GPT disk GUID to write on restore.");

    /// <summary>
    /// Long description for the restore disk GUID option.
    /// </summary>
    public static string DiskRestoreDiskGuidLong => LC.L("A whole-disk restore writes the GPT disk GUID recorded in the backup. Backups made before the disk GUID was recorded get a new random GUID, and Windows boot configuration that refers to the disk then fails with 0xc000000e. Use this option to write the given GUID instead, for example the one shown by Get-Disk on the original system. It has no effect on MBR disks or when the partition table is not restored.");

    /// <summary>
    /// Short description for the image preallocate option.
    /// </summary>
    public static string DiskRestoreImagePreallocateShort => LC.L("Reserve the full size of the image file.");

    /// <summary>
    /// Long description for the image preallocate option.
    /// </summary>
    public static string DiskRestoreImagePreallocateLong => LC.L("By default, a restored image file is created as a sparse file, so regions that contain only zeros do not use disk space. If set, the full size of a raw image is reserved up front instead, where the platform supports it. VHD, VHDX and VMDK images only store the used parts of the disk.");

    /// <summary>
    /// Short description for the image format option.
    /// </summary>
    public static string DiskRestoreImageFormatShort => LC.L("File format of the image file.");

    /// <summary>
    /// Long description for the image format option.
    /// </summary>
    public static string DiskRestoreImageFormatLong => LC.L("The file format to write the image in: a raw disk image, a dynamic VHD or VHDX file, or a monolithic sparse VMDK file. With auto, a new image is written as VHD, VHDX or VMDK when the file name ends in .vhd, .vhdx or .vmdk, and as a raw image otherwise; an existing image keeps its format.");

    /// <summary>
    /// Display name for the image file restore provider.
    /// </summary>
    public static string ImageFileRestoreProviderDisplayName => LC.L("Disk Image File Restore Provider");

    /// <summary>
    /// Description for the image file restore provider.
    /// </summary>
    public static string ImageFileRestoreProviderDescription => LC.L(
        "Restore disk images to raw, VHD, VHDX, or VMDK image files.");

    /// <summary>
    /// Error message for when platform is not supported.
    /// </summary>
    public static string PlatformNotSupported => LC.L("Disk image operations are only supported on Windows, macOS, and Linux.");

    /// <summary>
    /// Error message for when restore target device is not found.
    /// </summary>
    public static string RestoreTargetNotFound(string target) => LC.L("Restore target device not found: {0}", target);

    /// <summary>
    /// Error message for when restore target is too small.
    /// </summary>
    public static string RestoreTargetTooSmall(long targetSize, long sourceSize) => LC.L("Restore target device is too small. Target: {0} bytes, Source: {1} bytes.", targetSize, sourceSize);

    /// <summary>
    /// Error message for when overwrite option is not set.
    /// </summary>
    public static string RestoreOverwriteNotSet => LC.L("The overwrite option must be set to restore to a disk image target. Use --overwrite to enable.");

    /// <summary>
    /// Error message for when device cannot be opened for writing.
    /// </summary>
    public static string RestoreDeviceNotWriteable(string devicePath, string reason) => LC.L("Failed to open device for write access: {0}, {1}", devicePath, reason);

    /// <summary>
    /// Error message for when restore path is invalid.
    /// </summary>
    public static string RestoreInvalidPath(string path) => LC.L("Invalid restore path: {0}", path);

    /// <summary>
    /// Display name for the web module.
    /// </summary>
    public static string WebModuleDisplayName => LC.L("Disk Image Web Module");

    /// <summary>
    /// Description for the web module.
    /// </summary>
    public static string WebModuleDescription => LC.L("Provides web-based access to disk image operations.");

    /// <summary>
    /// Short description for the web module operation option.
    /// </summary>
    public static string WebModuleOperationShort => LC.L("The operation to perform.");

    /// <summary>
    /// Long description for the web module operation option.
    /// </summary>
    public static string WebModuleOperationLong => LC.L("The operation to perform in the web module.");

    /// <summary>
    /// Short description for the web module URL option.
    /// </summary>
    public static string WebModuleURLShort => LC.L("The URL to use.");

    /// <summary>
    /// Long description for the web module URL option.
    /// </summary>
    public static string WebModuleURLLong => LC.L("The URL to use for the web module operation.");

    /// <summary>
    /// Short description for the web module path option.
    /// </summary>
    public static string WebModulePathShort => LC.L("The path to use.");

    /// <summary>
    /// Long description for the web module path option.
    /// </summary>
    public static string WebModulePathLong => LC.L("The path to use for the web module operation.");

    /// <summary>
    /// Short description for the filesystem unknown option.
    /// </summary>
    public static string DiskImageFilesystemUnknownShort => LC.L("Treat filesystem as unknown.");

    /// <summary>
    /// Long description for the filesystem unknown option.
    /// </summary>
    public static string DiskImageFilesystemUnknownLong => LC.L("If set, the filesystem on partitions will be treated as unknown, rather than trying to detect it. This forces raw block-based backup instead of filesystem-aware backup.");

    /// <summary>
    /// Short description for the filesystem parsed option.
    /// </summary>
    public static string DiskImageFilesystemParsedShort => LC.L("Enable filesystem-aware backup.");

    /// <summary>Short description for the immutable source option.</summary>
    public static string DiskImageSourceImmutableShort => LC.L("The source does not change during the backup.");

    /// <summary>Long description for the immutable source option.</summary>
    public static string DiskImageSourceImmutableLong => LC.L("Set this only if every source disk is an immutable, point-in-time copy for the entire backup. It allows optimizations that can lose data if the source changes during the backup. Currently, it enables skipping the unused space of supported LVM volumes when diskimage-filesystem-parsed is also set. This option does not create a snapshot or freeze the source. Do not set it for a live disk.");

    /// <summary>
    /// Long description for the filesystem parsed option.
    /// </summary>
    public static string DiskImageFilesystemParsedLong => LC.L("If set, the filesystem on partitions will be parsed, rather than treating the disk as a raw block device. This enables filesystem-aware backup instead of raw block-based backup. The free space of NTFS, FAT32, ext2, ext3 and ext4 filesystems is not read and is restored as zeros. For ext2, ext3 and ext4, this requires that the filesystem is not mounted and was unmounted cleanly. The content of Linux swap partitions is not read either, unless it holds a hibernated system.");

    /// <summary>
    /// Gets the short description for the NTFS skip-system-files option.
    /// </summary>
    public static string DiskImageNtfsSkipSystemFilesShort => LC.L("Skip page, hibernation and shadow copy files on NTFS.");

    /// <summary>
    /// Gets the long description for the NTFS skip-system-files option.
    /// </summary>
    public static string DiskImageNtfsSkipSystemFilesLong => LC.L("If set together with --diskimage-filesystem-parsed, the clusters of pagefile.sys, hiberfil.sys and swapfile.sys in the volume root and of the VSS shadow copy storage files in System Volume Information are not read and are restored as zeros. Windows recreates these files; existing shadow copies on the restored volume are lost. Each VSS snapshot creates new storage files, so without this option every backup reads them again.");
}
