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

internal static class Raid0Backend
{
    public static string DisplayName => LC.L(@"RAID 0 (striping)");
    public static string Description(string firstOption, int count) => LC.L(@"This backend spreads the remote files over two or more destinations, so their space adds up. Give the destinations with --{0} and the options that follow it, up to {1}. Each remote file is stored on exactly one destination, so the backup cannot be used if any destination is lost.", firstOption, count);
    public static string DestinationShort(int number) => LC.L(@"Destination {0}", number);
    public static string DestinationLong(int number) => LC.L(@"The url of destination {0}. Options for that destination only go in the url, as with any destination url.", number);
    public static string TooFewDestinations(string firstOption) => LC.L(@"RAID 0 needs at least two destinations, given with --{0} and the options that follow it", firstOption);
    public static string DestinationGap(string missing, string present) => LC.L(@"The option --{0} is given, but --{1} is not. Number the destinations without gaps.", present, missing);
    public static string UnsupportedDestination(int number) => LC.L(@"No backend supports the url of destination {0}", number);
    public static string NestedDestination(int number) => LC.L(@"Destination {0} is itself a RAID destination, which is not supported", number);
    public static string FileOnSeveralDestinations(string name, string destinations) => LC.L(@"The remote file {0} is on more than one destination ({1}). The first one is used.", name, destinations);
    public static string FileNotFound(string name) => LC.L(@"The remote file {0} is not on any destination", name);
}
