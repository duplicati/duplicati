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

using System.Collections.Generic;
using System.Linq;
using Duplicati.Library.Interface;
using Duplicati.Library.RestAPI;
using Duplicati.Server.Database;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("PrimaryDestinationSwap")]
public class PrimaryDestinationSwapTests
{
    private const string MainUrl = "ssh://host/main?auth-username=one&auth-password=alpha";
    private const string CopyUrl = "ssh://host/copy?auth-username=two&auth-password=bravo";

    private static Backup CreateJob()
        => new()
        {
            TargetURL = MainUrl,
            ConnectionStringID = 3,
            AdditionalTargetURLs =
            [
                new TargetUrlEntry { TargetUrlKey = "other", TargetUrl = "file:///other" },
                new TargetUrlEntry
                {
                    TargetUrlKey = "copy", TargetUrl = CopyUrl, ConnectionStringID = 7, Mode = "counting", Interval = "1h",
                    Options = new Dictionary<string, object>
                    {
                        ["Count"] = 3,
                        ["sync-database-path"] = "/copy.sqlite",
                        ["dst-options"] = "--auth-password=charlie"
                    }
                }
            ]
        };

    [Test]
    public void TheSecondaryDestinationBecomesTheMainDestinationWithItsCredentials()
    {
        var job = CreateJob();

        PrimaryDestinationSwap.Apply(job, "copy");

        Assert.That(job.TargetURL, Is.EqualTo(CopyUrl));
        Assert.That(job.ConnectionStringID, Is.EqualTo(7));
    }

    [Test]
    public void TheMainDestinationTakesThePlaceKeyAndTriggerOfTheSecondaryDestination()
    {
        var job = CreateJob();

        PrimaryDestinationSwap.Apply(job, "copy");

        var targets = job.AdditionalTargetURLs.ToList();
        Assert.That(targets.Select(x => x.TargetUrlKey), Is.EqualTo(new[] { "other", "copy" }));
        Assert.That(targets[0].TargetUrl, Is.EqualTo("file:///other"));
        Assert.That(targets[1].TargetUrl, Is.EqualTo(MainUrl));
        Assert.That(targets[1].ConnectionStringID, Is.EqualTo(3));
        Assert.That(targets[1].Mode, Is.EqualTo("counting"));
        Assert.That(targets[1].Interval, Is.EqualTo("1h"));
    }

    [Test]
    public void TheOptionsThatReachTheSecondaryDestinationAreNotGivenToTheOldMainDestination()
    {
        var job = CreateJob();

        PrimaryDestinationSwap.Apply(job, "copy");

        Assert.That(job.AdditionalTargetURLs.Last().Options, Is.EqualTo(new Dictionary<string, object> { ["Count"] = 3 }));
    }

    [Test]
    public void ADestinationWithoutACountGetsNoOptions()
    {
        var job = CreateJob();

        PrimaryDestinationSwap.Apply(job, "other");

        Assert.That(job.AdditionalTargetURLs.First().Options, Is.Null);
        Assert.That(job.AdditionalTargetURLs.First().Mode, Is.EqualTo("inline"));
    }

    [Test]
    public void SwappingTwiceRestoresTheUrls()
    {
        var job = CreateJob();

        PrimaryDestinationSwap.Apply(job, "copy");
        PrimaryDestinationSwap.Apply(job, "copy");

        Assert.That(job.TargetURL, Is.EqualTo(MainUrl));
        Assert.That(job.ConnectionStringID, Is.EqualTo(3));
        Assert.That(job.AdditionalTargetURLs.Last().TargetUrl, Is.EqualTo(CopyUrl));
    }

    [TestCase(null, "MakePrimaryDestinationEmpty")]
    [TestCase(" ", "MakePrimaryDestinationEmpty")]
    [TestCase("primary", "MakePrimaryDestinationUnknown")]
    [TestCase("COPY", "MakePrimaryDestinationUnknown")]
    public void AKeyTheJobDoesNotHaveIsRefusedAndTheJobIsNotChanged(string? key, string helpId)
    {
        var job = CreateJob();

        var ex = Assert.Throws<UserInformationException>(() => PrimaryDestinationSwap.Apply(job, key));

        Assert.That(ex!.HelpID, Is.EqualTo(helpId));
        Assert.That(job.TargetURL, Is.EqualTo(MainUrl));
        Assert.That(job.AdditionalTargetURLs.Last().TargetUrl, Is.EqualTo(CopyUrl));
    }
}
