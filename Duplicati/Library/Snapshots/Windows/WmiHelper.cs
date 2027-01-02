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
using System.Linq;
using System.Management;
using System.Runtime.Versioning;

namespace Duplicati.Library.Snapshots.Windows
{
    /// <summary>
    /// Helper methods for reading from WMI
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class WmiHelper
    {
        /// <summary>
        /// Runs a WQL query
        /// </summary>
        /// <param name="wmiNamespace">The WMI namespace to query</param>
        /// <param name="query">The WQL query</param>
        /// <returns>The objects that match the query</returns>
        public static List<ManagementObject> Query(string wmiNamespace, string query)
        {
            using var searcher = new ManagementObjectSearcher(wmiNamespace, query);
            using var result = searcher.Get();
            return result.Cast<ManagementObject>().ToList();
        }

        /// <summary>
        /// Gets the objects of a class that are associated with an object
        /// </summary>
        /// <param name="source">The object to get the associated objects for</param>
        /// <param name="resultClass">The class of the associated objects</param>
        /// <param name="associationClass">The class of the association, or <c>null</c> for any</param>
        /// <returns>The associated objects</returns>
        public static List<ManagementObject> GetAssociated(this ManagementObject source, string resultClass, string? associationClass = null)
        {
            using var result = source.GetRelated(resultClass, associationClass, null, null, null, null, false, null);
            return result.Cast<ManagementObject>().ToList();
        }

        /// <summary>
        /// Gets the value of a property
        /// </summary>
        /// <param name="source">The object to read from</param>
        /// <param name="propertyName">The name of the property</param>
        /// <returns>The value, or <c>null</c> if it is not set or if the object does not have the property</returns>
        public static object? GetValue(this ManagementBaseObject source, string propertyName)
            => source.Properties.Cast<PropertyData>().FirstOrDefault(x => string.Equals(x.Name, propertyName, StringComparison.OrdinalIgnoreCase))?.Value;
    }
}
