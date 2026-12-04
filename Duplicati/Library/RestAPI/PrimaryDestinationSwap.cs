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

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Duplicati.Library.Interface;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;

namespace Duplicati.Library.RestAPI;

/// <summary>
/// Making a secondary destination of a job the main destination. The swap is made on the stored job,
/// so the credentials of the two destinations never pass through the client.
/// </summary>
public static class PrimaryDestinationSwap
{
    /// <summary>
    /// The query parameter of the request that names the destination
    /// </summary>
    public const string QueryParameter = "destination";

    /// <summary>
    /// The API extension that signals a secondary destination can be made the main destination
    /// </summary>
    public const string ApiExtension = "v1:backup:make-primary";

    /// <summary>
    /// The option of a secondary destination that holds the number of backups between synchronizations
    /// </summary>
    private const string CountOption = "count";

    /// <summary>
    /// Makes a secondary destination the main destination of the job. The main destination takes its
    /// place in the list, with its key and its synchronization trigger. The other options of the
    /// secondary destination describe how to reach it, and are not given to the destination that replaces it.
    /// </summary>
    /// <param name="backup">The job, which is changed</param>
    /// <param name="destination">The url key of the secondary destination</param>
    /// <exception cref="UserInformationException">When the job has no secondary destination with the key</exception>
    public static void Apply(IBackup backup, string? destination)
    {
        if (string.IsNullOrWhiteSpace(destination))
            throw new UserInformationException("No destination is named.", "MakePrimaryDestinationEmpty");

        var targets = (backup.AdditionalTargetURLs ?? []).ToList();
        var index = targets.FindIndex(x => string.Equals(x.TargetUrlKey, destination, StringComparison.Ordinal));
        if (index < 0)
            throw new UserInformationException($"The job has no secondary destination with the key: {destination}", "MakePrimaryDestinationUnknown");

        var promoted = targets[index];
        if (string.IsNullOrWhiteSpace(promoted.TargetUrl))
            throw new UserInformationException("The secondary destination has no URL.", "MakePrimaryDestinationWithoutUrl");

        var trigger = (promoted.Options ?? [])
            .Where(x => string.Equals(x.Key, CountOption, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(x => x.Key, x => x.Value);

        targets[index] = new TargetUrlEntry
        {
            TargetUrlKey = promoted.TargetUrlKey,
            TargetUrl = backup.TargetURL,
            ConnectionStringID = backup.ConnectionStringID,
            Mode = promoted.Mode,
            Interval = promoted.Interval,
            Options = trigger.Count == 0 ? null : trigger
        };

        backup.TargetURL = promoted.TargetUrl;
        backup.ConnectionStringID = promoted.ConnectionStringID;
        backup.AdditionalTargetURLs = targets;
    }
}
