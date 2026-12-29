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

namespace Duplicati.Library.Backend.Strings;

internal static class RaidDestinations
{
    public static string DestinationShort(int number) => LC.L(@"Destination {0}", number);
    public static string DestinationLong(int number) => LC.L(@"The url of destination {0}. Options for that destination only go in the url, as with any destination url.", number);
    public static string DestinationGap(string missing, string present) => LC.L(@"The option --{0} is given, but --{1} is not. Number the destinations without gaps.", present, missing);
    public static string UnsupportedDestination(int number) => LC.L(@"No backend supports the url of destination {0}", number);
    public static string NestedDestination(int number) => LC.L(@"Destination {0} is itself a RAID destination, which is not supported", number);
    public static string FileNotFound(string name) => LC.L(@"The remote file {0} is not on any destination", name);
}

internal static class Raid0Backend
{
    public static string DisplayName => LC.L(@"RAID 0 (striping)");
    public static string Description(string firstOption, int count) => LC.L(@"This backend spreads the remote files over two or more destinations, so their space adds up. Give the destinations with --{0} and the options that follow it, up to {1}. Each remote file is stored on exactly one destination, so the backup cannot be used if any destination is lost.", firstOption, count);
    public static string TooFewDestinations(string firstOption) => LC.L(@"RAID 0 needs at least two destinations, given with --{0} and the options that follow it", firstOption);
    public static string FileOnSeveralDestinations(string name, string destinations) => LC.L(@"The remote file {0} is on more than one destination ({1}). The first one is used.", name, destinations);
}

internal static class Raid5Backend
{
    public static string DisplayName => LC.L(@"RAID 5 (striping with parity)");
    public static string Description(string firstOption, int minimum, int maximum) => LC.L(@"This backend spreads each remote file over {1} or more destinations with parity, so the backup can still be restored if one destination is lost. The space of one destination is used for the parity. Give the destinations with --{0} and the options that follow it, up to {2}. New backups need every destination.", firstOption, minimum, maximum);
    public static string RebuildShort => LC.L(@"Upload the missing parts to a replaced destination");
    public static string RebuildLong => LC.L(@"Use this option after a lost destination was replaced with an empty one. Each operation that lists the remote files then calculates the parts that are missing from the parts on the other destinations, and uploads them. This downloads every file that lacks a part. A part that turns out to be damaged when a file is read is replaced as well, for instance when the test command reads all files. Nothing is uploaded in a dry run.");
    public static string TooFewDestinations(string firstOption, int minimum) => LC.L(@"RAID 5 needs at least {1} destinations, given with --{0} and the options that follow it", firstOption, minimum);
    public static string DestinationUnavailable(int number, string message) => LC.L(@"Destination {0} cannot be listed, and the files are read from the other destinations. New files cannot be stored until it is back or replaced: {1}", number, message);
    public static string PartsMissing(int count, string option) => LC.L(@"One part is missing for {0} remote files. They can still be read, but not if another destination is lost. Use --{1} to upload the missing parts.", count, option);
    public static string FilesIncomplete(int count, string example) => LC.L(@"More than one part is missing for {0} remote files, so they cannot be read. The first one is {1}.", count, example);
    public static string NoDestinationForPart(int count) => LC.L(@"The file was stored on {0} destinations, and there are fewer now", count);
    public static string RebuildFailed(string name, string message) => LC.L(@"Failed to upload the missing part of {0}: {1}", name, message);
    public static string Rebuilt(int count, int total) => LC.L(@"Uploaded the missing part of {0} of {1} remote files", count, total);
    public static string RemoveFailedUploadFailed(string name, string message) => LC.L(@"Failed to remove the parts of the failed upload of {0}: {1}", name, message);
    public static string DeletePartFailed(string name, int number, string message) => LC.L(@"Failed to delete the unused part {0} on destination {1}: {2}", name, number, message);
    public static string TooFewParts(string name, int count, int needed) => LC.L(@"The remote file {0} cannot be read: {1} of its parts were found, and {2} are needed", name, count, needed);
    public static string PartDamaged(string name, int number) => LC.L(@"The part {0} on destination {1} is damaged", name, number);
    public static string DamagedPartReplaced(string name, int number) => LC.L(@"Replaced the damaged part {0} on destination {1}", name, number);
    public static string ReplaceDamagedPartFailed(string name, int number, string message) => LC.L(@"Failed to replace the damaged part {0} on destination {1}: {2}", name, number, message);
    public static string PartUnusable(int part, string name, int number, string message) => LC.L(@"Part {0} of {1} cannot be read from destination {2}: {3}", part, name, number, message);
    public static string DeleteNeedsAllDestinations(string name, int number, string message) => LC.L(@"The remote file {0} cannot be deleted while destination {1} cannot be listed: {2}", name, number, message);
}
