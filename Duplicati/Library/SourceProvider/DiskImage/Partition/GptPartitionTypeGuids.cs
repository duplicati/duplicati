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

using System;
using System.Collections.Generic;
using Duplicati.Library.SourceProvider.DiskImage.General;

namespace Duplicati.Library.SourceProvider.DiskImage.Partition;

/// <summary>
/// Provides bidirectional mapping between GPT partition type GUIDs and <see cref="PartitionType"/> values.
/// </summary>
internal static class GptPartitionTypeGuids
{
    // GPT partition type GUIDs as constants for maintainability
    private static readonly Guid EfiSystemGuid = Guid.Parse("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    private static readonly Guid MicrosoftReservedGuid = Guid.Parse("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");
    private static readonly Guid MicrosoftBasicDataGuid = Guid.Parse("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    private static readonly Guid WindowsRecoveryGuid = Guid.Parse("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");
    private static readonly Guid LinuxFilesystemGuid = Guid.Parse("0FC63DAF-8483-4772-8E79-3D69D8477DE4");
    private static readonly Guid LinuxSwapGuid = Guid.Parse("0657FD6D-A4AB-43C4-84E5-0933C84B4F4F");
    private static readonly Guid LinuxLvmGuid = Guid.Parse("E6D6D379-F507-44C2-A23C-238F2A3DF928");
    private static readonly Guid LinuxRaidGuid = Guid.Parse("A19D880F-05FC-4D3B-A006-743F0F84911E");
    private static readonly Guid AppleHfsGuid = Guid.Parse("48465300-0000-11AA-AA11-00306543ECAC");
    private static readonly Guid AppleApfsGuid = Guid.Parse("7C3457EF-0000-11AA-AA11-00306543ECAC");
    private static readonly Guid AppleBootGuid = Guid.Parse("426F6F74-0000-11AA-AA11-00306543ECAC");
    private static readonly Guid BiosBootGuid = Guid.Parse("21686148-6449-6E6F-744E-656564454649");

    /// <summary>
    /// Checks if a partition type is used for Linux partitions that hold a filesystem. Besides the general
    /// type, these are the types that name the use of the partition (the Discoverable Partitions Specification).
    /// </summary>
    /// <param name="typeGuid">The partition type GUID, in upper case.</param>
    /// <returns>True if the partition can hold a Linux filesystem.</returns>
    public static bool IsLinuxData(string typeGuid) => typeGuid is
        "0FC63DAF-8483-4772-8E79-3D69D8477DE4" // Linux filesystem
        or "44479540-F297-41B2-9AF7-D131D5F0458A" // Root (x86)
        or "4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709" // Root (x86-64)
        or "B921B045-1DF0-41C3-AF44-4C6F280D3FAE" // Root (ARM64)
        or "8484680C-9521-48C6-9C11-B0720656F69E" // /usr (x86-64)
        or "933AC7E1-2EB4-4F13-B844-0E14E2AEF915" // /home
        or "3B8F8425-20E0-4F3B-907F-1A25A76F98E8" // /srv
        or "4D21B016-B534-45C2-A9FB-5C16E091FD2D" // /var
        or "7EC6F557-3BC5-4ACA-B293-16EF5DF639D1" // /var/tmp
        or "BC13C2FF-59E6-4262-A352-B275FD6F7172"; // Extended boot loader

    /// <summary>
    /// Maps a GPT partition type GUID to the corresponding <see cref="PartitionType"/>.
    /// </summary>
    /// <param name="typeGuid">The partition type GUID.</param>
    /// <returns>The corresponding <see cref="PartitionType"/>, or <see cref="PartitionType.Unknown"/> if not recognized.</returns>
    public static PartitionType ToPartitionType(Guid typeGuid)
    {
        // Normalize to uppercase string for comparison
        var guidString = typeGuid.ToString().ToUpperInvariant();

        return guidString switch
        {
            "C12A7328-F81F-11D2-BA4B-00A0C93EC93B" => PartitionType.EFI,
            "E3C9E316-0B5C-4DB8-817D-F92DF00215AE" => PartitionType.MicrosoftReserved,
            "EBD0A0A2-B9E5-4433-87C0-68B6B72699C7" => PartitionType.Primary, // Microsoft Basic Data
            "DE94BBA4-06D1-4D40-A16A-BFD50179D6AC" => PartitionType.Recovery, // Windows Recovery
            "0FC63DAF-8483-4772-8E79-3D69D8477DE4" => PartitionType.LinuxFilesystem,
            "0657FD6D-A4AB-43C4-84E5-0933C84B4F4F" => PartitionType.LinuxSwap,
            "E6D6D379-F507-44C2-A23C-238F2A3DF928" => PartitionType.LinuxLVM,
            "A19D880F-05FC-4D3B-A006-743F0F84911E" => PartitionType.LinuxRAID,
            "48465300-0000-11AA-AA11-00306543ECAC" => PartitionType.AppleHFS,
            "7C3457EF-0000-11AA-AA11-00306543ECAC" => PartitionType.AppleAPFS,
            "426F6F74-0000-11AA-AA11-00306543ECAC" => PartitionType.AppleBoot,
            "21686148-6449-6E6F-744E-656564454649" => PartitionType.BIOSBoot,
            _ => PartitionType.Unknown
        };
    }

    /// <summary>
    /// Maps a <see cref="PartitionType"/> to the corresponding GPT partition type GUID.
    /// </summary>
    /// <param name="partitionType">The partition type.</param>
    /// <returns>The corresponding GPT partition type GUID, or the Microsoft Basic Data GUID as the default.</returns>
    public static Guid ToGuid(PartitionType partitionType)
    {
        return partitionType switch
        {
            PartitionType.EFI => EfiSystemGuid,
            PartitionType.MicrosoftReserved => MicrosoftReservedGuid,
            PartitionType.Recovery => WindowsRecoveryGuid,
            PartitionType.LinuxFilesystem => LinuxFilesystemGuid,
            PartitionType.LinuxSwap => LinuxSwapGuid,
            PartitionType.LinuxLVM => LinuxLvmGuid,
            PartitionType.LinuxRAID => LinuxRaidGuid,
            PartitionType.AppleHFS => AppleHfsGuid,
            PartitionType.AppleAPFS => AppleApfsGuid,
            PartitionType.AppleBoot => AppleBootGuid,
            PartitionType.BIOSBoot => BiosBootGuid,
            _ => MicrosoftBasicDataGuid  // Microsoft Basic Data (default for Primary and others)
        };
    }

    /// <summary>
    /// Gets the GPT partition type GUID to write for a restored partition: the one
    /// recorded in the backup, or the one for the partition type when the backup did
    /// not record it.
    /// </summary>
    /// <param name="recordedGuid">The partition type GUID recorded in the backup, if any.</param>
    /// <param name="partitionType">The partition type.</param>
    /// <returns>The GPT partition type GUID to write.</returns>
    public static Guid ToGuid(Guid? recordedGuid, PartitionType partitionType)
        // An all-zero type GUID marks an unused entry
        => recordedGuid is Guid guid && guid != Guid.Empty ? guid : ToGuid(partitionType);
}
