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
using System.Globalization;
using System.Linq;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

#nullable enable

namespace Duplicati.UnitTest
{
    [TestFixture]
    public class OptionsTests
    {
        [Test]
        [Category("Options")]
        public void ProblematicIdentifierCharactersAreFound()
        {
            CollectionAssert.IsEmpty(Options.GetProblematicIdentifierCharacters(null));
            CollectionAssert.IsEmpty(Options.GetProblematicIdentifierCharacters("DB-3"));
            CollectionAssert.IsEmpty(Options.GetProblematicIdentifierCharacters("office-pc.example.com"));
            CollectionAssert.AreEqual(new[] { '_' }, Options.GetProblematicIdentifierCharacters("my_backup"));
            CollectionAssert.AreEqual(new[] { ',', '@', '*' }, Options.GetProblematicIdentifierCharacters("a,b@c,*"), "Each character is reported once, in order");
            CollectionAssert.AreEquivalent(new[] { ';', '\'', '"' }, Options.GetProblematicIdentifierCharacters("x;'\""));
            CollectionAssert.AreEquivalent(new[] { '/', '%', ' ', '\t' }, Options.GetProblematicIdentifierCharacters("my/id %20\tx"), "URL delimiters, whitespace and control characters are problematic");
            Assert.That(Options.DescribeIdentifierCharacter(' '), Is.EqualTo("space"));
            Assert.That(Options.DescribeIdentifierCharacter('\n'), Is.EqualTo("U+000A"));
            Assert.That(Options.DescribeIdentifierCharacter('_'), Is.EqualTo("'_'"));
            // Regex and JSON metacharacters are covered as well
            CollectionAssert.AreEquivalent(new[] { ':', '{', '}', '\\', '/', '|', '^', '$', '+' }, Options.GetProblematicIdentifierCharacters(":{}\\/|^$+"));
        }


        private static Options CreateOptions(IDictionary<string, string?>? values = null)
        {
            if (values is null)
                return new Options(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));

            return new Options(new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The option had the description of --repair-only-paths
        /// </summary>
        [Test]
        [Category("Options")]
        public void RepairForceBlockUseHasItsOwnDescription()
        {
            var options = CreateOptions().SupportedCommands.ToDictionary(x => x.Name);

            Assert.That(options["repair-force-block-use"].ShortDescription, Is.Not.EqualTo(options["repair-only-paths"].ShortDescription));
            Assert.That(options["repair-force-block-use"].LongDescription, Is.Not.EqualTo(options["repair-only-paths"].LongDescription));
        }

        [Test]
        [Category("Options")]
        public void BlocksizeDefaultsToOneMegabyte()
        {
            var options = CreateOptions();

            Assert.That(options.Blocksize, Is.EqualTo(1024 * 1024));
        }

        [Test]
        [Category("Options")]
        public void BlocksizeThrowsWhenBelowMinimum()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "blocksize", "512b" }
            });

            Assert.That(() => _ = options.Blocksize, Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        [Category("Options")]
        public void BlocksizeThrowsWhenAboveMaximum()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "blocksize", "5gb" }
            });

            Assert.That(() => _ = options.Blocksize, Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        [Category("Options")]
        public void HasBlocksizeReflectsPresenceOfValue()
        {
            var withoutValue = CreateOptions();
            var withValue = CreateOptions(new Dictionary<string, string?>
            {
                { "blocksize", "8mb" }
            });

            Assert.That(withoutValue.HasBlocksize, Is.False);
            Assert.That(withValue.HasBlocksize, Is.True);
        }

        [Test]
        [Category("Options")]
        public void RestoreCacheMaxDefaultsToRatioOfBlocksize()
        {
            var options = CreateOptions();

            Assert.That(options.RestoreCacheMax, Is.EqualTo(4096));
        }

        [Test]
        [Category("Options")]
        public void RestoreCacheMaxThrowsWhenSmallerThanBlocksize()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "restore-cache-max", "512kb" }
            });

            Assert.That(() => _ = options.RestoreCacheMax, Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        [Category("Options")]
        public void RestoreCacheMaxAllowsExplicitZero()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "restore-cache-max", "0" }
            });

            Assert.That(options.RestoreCacheMax, Is.EqualTo(0));
        }

        [Test]
        [Category("Options")]
        public void RestoreCacheEvictDefaultsToFiftyPercent()
        {
            var options = CreateOptions();

            Assert.That(options.RestoreCacheEvict, Is.EqualTo(0.5f));
        }

        [Test]
        [Category("Options")]
        public void RestoreCacheEvictParsesValidPercentage()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "restore-cache-evict", "25" }
            });

            Assert.That(options.RestoreCacheEvict, Is.EqualTo(0.25f));
        }

        [Test]
        [Category("Options")]
        public void RestoreCacheEvictThrowsOnInvalidNumber()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "restore-cache-evict", "abc" }
            });

            Assert.That(() => _ = options.RestoreCacheEvict, Throws.TypeOf<ArgumentException>());
        }

        [Test]
        [Category("Options")]
        public void RestoreCacheEvictThrowsOnPercentageOutOfRange()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "restore-cache-evict", "150" }
            });

            Assert.That(() => _ = options.RestoreCacheEvict, Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        [Category("Options")]
        public void BackupTestPercentageDefaultsToPointOne()
        {
            var options = CreateOptions();

            Assert.That(options.BackupTestPercentage, Is.EqualTo(0.1m));
        }

        [Test]
        [Category("Options")]
        public void BackupTestPercentageThrowsOnInvalidNumber()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "backup-test-percentage", "not-a-number" }
            });

            Assert.That(() => _ = options.BackupTestPercentage, Throws.TypeOf<ArgumentException>());
        }

        [Test]
        [Category("Options")]
        public void BackupTestPercentageThrowsWhenOutOfRange()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "backup-test-percentage", "150" }
            });

            Assert.That(() => _ = options.BackupTestPercentage, Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        [Category("Options")]
        public void TheRangeOfTheBackupTestPercentageIsTheOneItsAccessorChecks()
        {
            // The range is published to clients, so it has to say what the accessor accepts:
            // both bounds are accepted and a value just outside them is not
            var range = CreateOptions().SupportedCommands.Single(x => x.Name == "backup-test-percentage").ValueRange;
            Assert.That(range, Is.Not.Null);

            var minimum = decimal.Parse(range!.Minimum!, CultureInfo.InvariantCulture);
            var maximum = decimal.Parse(range.Maximum!, CultureInfo.InvariantCulture);

            foreach (var value in new[] { minimum, maximum })
                Assert.That(ReadBackupTestPercentage(value), Is.EqualTo(value));

            foreach (var value in new[] { minimum - 0.001m, maximum + 0.001m })
                Assert.That(() => ReadBackupTestPercentage(value), Throws.TypeOf<ArgumentOutOfRangeException>(), $"{value} was accepted");

            static decimal ReadBackupTestPercentage(decimal value)
                => CreateOptions(new Dictionary<string, string?>
                {
                    { "backup-test-percentage", value.ToString(CultureInfo.InvariantCulture) }
                }).BackupTestPercentage;
        }

        [Test]
        [Category("Options")]
        public void TheRangeOfTheRestoreCacheEvictIsTheOneItsAccessorChecks()
        {
            var range = GetValueRange("restore-cache-evict");
            var minimum = int.Parse(range.Minimum!, CultureInfo.InvariantCulture);
            var maximum = int.Parse(range.Maximum!, CultureInfo.InvariantCulture);

            foreach (var value in new[] { minimum, maximum })
                Assert.That(ReadRestoreCacheEvict(value), Is.EqualTo(value / 100f));

            foreach (var value in new[] { minimum - 1, maximum + 1 })
                Assert.That(() => ReadRestoreCacheEvict(value), Throws.TypeOf<ArgumentOutOfRangeException>(), $"{value} was accepted");

            static float ReadRestoreCacheEvict(int value)
                => CreateOptions(new Dictionary<string, string?>
                {
                    { "restore-cache-evict", value.ToString(CultureInfo.InvariantCulture) }
                }).RestoreCacheEvict;
        }

        [Test]
        [Category("Options")]
        public void TheRangeOfTheRestoreTestSamplePercentIsTheOneItsAccessorChecks()
        {
            var range = GetValueRange("restore-test-sample-percent");
            var minimum = double.Parse(range.Minimum!, CultureInfo.InvariantCulture);
            var maximum = double.Parse(range.Maximum!, CultureInfo.InvariantCulture);

            foreach (var value in new[] { minimum, maximum })
                Assert.That(ReadRestoreTestSamplePercent(value), Is.EqualTo(value));

            foreach (var value in new[] { minimum - 0.001, maximum + 0.001 })
                Assert.That(() => ReadRestoreTestSamplePercent(value), Throws.TypeOf<UserInformationException>(), $"{value} was accepted");

            static double ReadRestoreTestSamplePercent(double value)
                => CreateOptions(new Dictionary<string, string?>
                {
                    { "restore-test-sample-percent", value.ToString(CultureInfo.InvariantCulture) }
                }).RestoreTestSamplePercent;
        }

        [Test]
        [Category("Options")]
        public void TheRangeOfTheCpuIntensityIsTheOneItsAccessorClampsTo()
        {
            // A value outside the range is not rejected but read as the nearest bound,
            // so the range is what the accessor can return
            var range = GetValueRange("cpu-intensity");
            var minimum = int.Parse(range.Minimum!, CultureInfo.InvariantCulture);
            var maximum = int.Parse(range.Maximum!, CultureInfo.InvariantCulture);

            foreach (var value in new[] { minimum, maximum })
                Assert.That(ReadCpuIntensity(value), Is.EqualTo(value));

            Assert.That(ReadCpuIntensity(minimum - 1), Is.EqualTo(minimum));
            Assert.That(ReadCpuIntensity(maximum + 1), Is.EqualTo(maximum));

            static int ReadCpuIntensity(int value)
                => CreateOptions(new Dictionary<string, string?>
                {
                    { "cpu-intensity", value.ToString(CultureInfo.InvariantCulture) }
                }).CPUIntensity;
        }

        /// <summary>
        /// The options whose accessor moves a value below a smallest one up to it, and how to read each
        /// </summary>
        private static readonly Dictionary<string, Func<Options, long>> OptionsWithASmallestValue = new()
        {
            ["keep-versions"] = x => x.KeepVersions,
            ["retention-policy-minimum-versions"] = x => x.RetentionPolicyMinimumVersions,
            ["number-of-retries"] = x => x.NumberOfRetries,
            ["backup-test-samples"] = x => x.BackupTestSampleCount,
            ["concurrency-block-hashers"] = x => x.ConcurrencyBlockHashers,
            ["concurrency-compressors"] = x => x.ConcurrencyCompressors,
            ["concurrency-fileprocessors"] = x => x.ConcurrencyFileprocessors,
            [Options.SYNC_KEEP_SNAPSHOTS_OPTION] = x => x.SyncKeepSnapshots,
        };

        private static IEnumerable<string> NamesOfOptionsWithASmallestValue => OptionsWithASmallestValue.Keys;

        [Test]
        [Category("Options")]
        [TestCaseSource(nameof(NamesOfOptionsWithASmallestValue))]
        public void TheRangeOfAnOptionWithASmallestValueIsTheOneItsAccessorClampsTo(string name)
        {
            // Only the smallest value is published, and a value below it is read as it
            var range = GetValueRange(name);
            Assert.That(range.Maximum, Is.Null);
            var minimum = long.Parse(range.Minimum!, CultureInfo.InvariantCulture);

            Assert.That(Read(minimum), Is.EqualTo(minimum));
            Assert.That(Read(minimum + 1), Is.EqualTo(minimum + 1));
            Assert.That(Read(minimum - 1), Is.EqualTo(minimum));

            long Read(long value)
                => OptionsWithASmallestValue[name](CreateOptions(new Dictionary<string, string?>
                {
                    { name, value.ToString(CultureInfo.InvariantCulture) }
                }));
        }

        /// <summary>
        /// Returns the range an option publishes, failing the test if it publishes none
        /// </summary>
        private static CommandLineArgumentRange GetValueRange(string name)
        {
            var range = CreateOptions().SupportedCommands.Single(x => x.Name == name).ValueRange;
            Assert.That(range, Is.Not.Null, $"{name} has no ValueRange");
            return range!;
        }

        [Test]
        [Category("Options")]
        public void BackupTestSampleCountIsClampedToZero()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "backup-test-samples", "-5" }
            });

            Assert.That(options.BackupTestSampleCount, Is.EqualTo(0));
        }

        [Test]
        [Category("Options")]
        public void IgnoreFilenamesDefaultsToCachedirTag()
        {
            var options = CreateOptions();

            Assert.That(options.IgnoreFilenames, Is.EquivalentTo(new[] { "CACHEDIR.TAG" }));
        }

        [Test]
        [Category("Options")]
        public void IndexfilePolicyReflectsProvidedValue()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "index-file-policy", "lookup" }
            });

            Assert.That(options.IndexfilePolicy, Is.EqualTo(Options.IndexFileStrategy.Lookup));
        }

        [Test]
        [Category("Options")]
        public void RestoreVolumeCacheHintDefaultsToUnlimited()
        {
            var options = CreateOptions();

            Assert.That(options.RestoreVolumeCacheHint, Is.EqualTo(-1L));
        }

        [Test]
        [Category("Options")]
        public void RestoreVolumeCacheMinFreeDefaultsToOneGigabyte()
        {
            var options = CreateOptions();

            Assert.That(options.RestoreVolumeCacheMinFree, Is.EqualTo(1L * 1024 * 1024 * 1024));
        }

        [Test]
        [Category("Options")]
        public void RestoreVolumeCacheMinFreeBareNumberTreatedAsGigabytes()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "restore-volume-cache-min-free", "2" }
            });

            Assert.That(options.RestoreVolumeCacheMinFree, Is.EqualTo(2L * 1024 * 1024 * 1024));
        }

        [Test]
        [Category("Options")]
        public void RestorePreAllocateDefaultsToFalse()
        {
            var options = CreateOptions();

            Assert.That(options.RestorePreAllocate, Is.False);
        }

        [Test]
        [Category("Options")]
        public void RestorePreAllocateReadsTheRegisteredOptionName()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "restore-preallocate-size", "true" }
            });

            Assert.That(options.RestorePreAllocate, Is.True);
        }

        [Test]
        [Category("Options")]
        public void RestorePreAllocateCanBeDisabledExplicitly()
        {
            var options = CreateOptions(new Dictionary<string, string?>
            {
                { "restore-preallocate-size", "false" }
            });

            Assert.That(options.RestorePreAllocate, Is.False);
        }

        [Test]
        [Category("Options")]
        public void RestorePreAllocateOptionIsRegistered()
        {
            // Guards against the accessor reading a key that is not a registered option name,
            // which silently makes the option a no-op.
            var options = CreateOptions();

            Assert.That(
                options.SupportedCommands.Any(x => x.Name == "restore-preallocate-size"),
                Is.True);
        }

        [Test]
        [Category("Options")]
        [TestCase("backup-test-percentage")]
        [TestCase("restore-test-sample-percent")]
        public void ADecimalOptionIsValidated(string optionname)
        {
            // Both options throw when the value is read, so the validation that runs first
            // has to report it. Without a branch for the decimal type it reported nothing.
            var argument = CreateOptions().SupportedCommands.Single(x => x.Name == optionname);

            Assert.That(
                CommandLineArgumentValidator.ValidateOptionValue(argument, optionname, "not-a-number"),
                Is.Not.Null);
        }

        [Test]
        [Category("Options")]
        [TestCase("backup-test-percentage")]
        [TestCase("restore-test-sample-percent")]
        public void ADecimalOptionAcceptsTheValuesItsAccessorAccepts(string optionname)
        {
            var argument = CreateOptions().SupportedCommands.Single(x => x.Name == optionname);

            // An empty value makes both accessors use their default, a grouped value is read by
            // decimal.Parse and an exponent is read by double.TryParse, so none of them may warn.
            foreach (var value in new string?[] { null, "", "0", "0.1", ".5", "100", " 0.1 ", "+0.1", "1,000", "1e2" })
                Assert.That(
                    CommandLineArgumentValidator.ValidateOptionValue(argument, optionname, value),
                    Is.Null,
                    $"The value \"{value}\" was reported as invalid");
        }

        [Test]
        [Category("Options")]
        public void TheDecimalOptionsAreTheOnesThisCovers()
        {
            // A new decimal option would need its accessor checked against the styles the
            // validator uses, so this fails when one is added.
            var declared = CreateOptions().SupportedCommands
                .Where(x => x.Type == CommandLineArgument.ArgumentType.Decimal)
                .Select(x => x.Name)
                .OrderBy(x => x, StringComparer.Ordinal);

            CollectionAssert.AreEqual(
                new[] { "backup-test-percentage", "restore-test-sample-percent" },
                declared.ToArray());
        }

        [Test]
        [Category("Options")]
        [TestCase(null)]
        [TestCase("")]
        [TestCase(" ")]
        public void AnEmptyAttributeExclusionIsNotReportedAsInvalid(string? value)
        {
            // The new UI sends an empty value to clear the exclusions a backup inherits from the
            // server settings, and an empty value excludes nothing, so it must not warn on every run.
            var argument = CreateOptions().SupportedCommands.Single(x => x.Name == "exclude-files-attributes");

            Assert.That(
                CommandLineArgumentValidator.ValidateOptionValue(argument, "exclude-files-attributes", value),
                Is.Null);
            Assert.That(Library.Common.IO.ExtendedFileAttributes.Parse(value!), Is.EqualTo(System.IO.FileAttributes.None));
        }

        [Test]
        [Category("Options")]
        [TestCase("hidden")]
        [TestCase("Hidden,System")]
        [TestCase(" hidden , system ")]
        [TestCase("hidden,")]
        [TestCase(",hidden,,system")]
        public void AttributeExclusionsAreValidatedAsTheyAreParsed(string value)
        {
            // The parser skips empty entries and spaces, so the validator does too
            var argument = CreateOptions().SupportedCommands.Single(x => x.Name == "exclude-files-attributes");

            Assert.That(
                CommandLineArgumentValidator.ValidateOptionValue(argument, "exclude-files-attributes", value),
                Is.Null);
        }

        [Test]
        [Category("Options")]
        [TestCase("hidden,nonsense")]
        [TestCase("nonsense")]
        public void AnUnknownAttributeIsStillReported(string value)
        {
            var argument = CreateOptions().SupportedCommands.Single(x => x.Name == "exclude-files-attributes");

            Assert.That(
                CommandLineArgumentValidator.ValidateOptionValue(argument, "exclude-files-attributes", value),
                Is.Not.Null);
        }
    }
}
