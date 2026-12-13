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
using System.IO;
using System.Linq;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;
using System.Threading.Tasks;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    public class RunScriptTests : BasicSetupHelper
    {
        [Test]
        [Category("Border")]
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        public async Task RunScriptAfterAsync(int exitCode)
        {
            const string expectedMessage = "Hello";
            var expectedFile = Path.Combine(this.RESTOREFOLDER, "hello.txt");
            var customCommands = new List<string>
            {
                $"echo {expectedMessage}>\"{expectedFile}\""
            };

            var options = new Dictionary<string, string?>(this.TestOptions);
            options["run-script-after"] = CreateScript(exitCode, null, null, 0, customCommands);
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });

                switch (exitCode)
                {
                    case 0:
                    case 1:
                        Assert.AreEqual(0, backupResults.Errors.Count());
                        Assert.AreEqual(0, backupResults.Warnings.Count());
                        break;
                    case 2:
                    case 3:
                        Assert.AreEqual(0, backupResults.Errors.Count());
                        Assert.AreEqual(1, backupResults.Warnings.Count());
                        break;
                    default:
                        Assert.AreEqual(1, backupResults.Errors.Count());
                        Assert.AreEqual(0, backupResults.Warnings.Count());
                        break;
                }
                // run script after does not set interrupted flag
                Assert.IsFalse(backupResults.Interrupted);

                string[] targetEntries = Directory.EnumerateFileSystemEntries(this.RESTOREFOLDER).ToArray();
                Assert.AreEqual(1, targetEntries.Length);
                Assert.AreEqual(expectedFile, targetEntries[0]);

                string[] lines = File.ReadAllLines(expectedFile);
                Assert.AreEqual(1, lines.Length);
                Assert.AreEqual(expectedMessage, lines[0]);
            }
        }

        [Test]
        [Category("Border")]
        [TestCase(0, 0, "Backup completed successfully!")]
        [TestCase(1, 1, "Backup was stopped before it completed")]
        [TestCase(4, 3, "Backup completed with errors")]
        [TestCase(5, 3, "Backup was stopped before it completed")]
        public void CommandLineBackupReportsTheResultOfTheScript(int scriptExitCode, int expectedExitCode, string expectedMessage)
        {
            File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "content");

            var options = new Dictionary<string, string?>(TestOptions)
            {
                ["run-script-before"] = CreateScript(scriptExitCode),
                ["run-script-timeout"] = "5s",
            };
            var args = new[] { "backup", "file://" + TARGETFOLDER, DATAFOLDER }
                .Concat(options.Select(x => $"--{x.Key}={x.Value}"))
                .ToArray();

            using var output = new StringWriter();
            using var errors = new StringWriter();
            var exitCode = Duplicati.CommandLine.Program.RunCommandLine(output, errors, _ => { }, args);

            var lines = output.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
            Assert.AreEqual(expectedExitCode, exitCode, output.ToString() + errors.ToString());
            Assert.That(lines, Does.Contain(expectedMessage), output.ToString());
            if (expectedMessage != "Backup completed successfully!")
                Assert.That(lines, Does.Not.Contain("Backup completed successfully!"), output.ToString());
        }

        [Test]
        [Category("Border")]
        public async Task RunScriptBeforeAsync()
        {
            var blocksize = 10 * 1024;
            var options = new Dictionary<string, string?>(TestOptions);
            options["blocksize"] = blocksize.ToString() + "b";
            options["run-script-timeout"] = "5s";

            BorderTests.WriteTestFilesToFolder(DATAFOLDER, blocksize, 0);

            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                Assert.AreEqual(0, res.Errors.Count());
                Assert.AreEqual(0, res.Warnings.Count());
                if (res.ParsedResult != ParsedResultType.Success)
                    throw new Exception("Unexpected result from base backup");
            }

            options["run-script-before"] = CreateScript(0);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Success)
                    throw new Exception("Unexpected result from backup with return code 0");
                if (res.ExaminedFiles <= 0)
                    throw new Exception("Backup did not examine any files for code 0?");
            }

            options["run-script-before"] = CreateScript(1);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Success)
                    throw new Exception("Unexpected result from backup with return code 1");
                if (res.ExaminedFiles > 0)
                    throw new Exception("Backup did examine files for code 1?");
            }

            options["run-script-before"] = CreateScript(2);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Warning)
                    throw new Exception("Unexpected result from backup with return code 2");
                if (res.ExaminedFiles <= 0)
                    throw new Exception("Backup did not examine any files for code 2?");
            }

            options["run-script-before"] = CreateScript(3);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Warning)
                    throw new Exception("Unexpected result from backup with return code 3");
                if (res.ExaminedFiles > 0)
                    throw new Exception("Backup did examine files for code 3?");
            }

            options["run-script-before"] = CreateScript(4);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Error)
                    throw new Exception("Unexpected result from backup with return code 4");
                if (res.ExaminedFiles <= 0)
                    throw new Exception("Backup did not examine any files for code 4?");
            }

            foreach (int exitCode in new[] { 5, 6, 10, 99 })
            {
                options["run-script-before"] = CreateScript(exitCode);
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
                {
                    var res = await c.BackupAsync(new string[] { DATAFOLDER });
                    if (res.ParsedResult != ParsedResultType.Error)
                        throw new Exception($"Unexpected result from backup with return code {exitCode}");
                    if (res.ExaminedFiles > 0)
                        throw new Exception($"Backup did examine files for code {exitCode}?");
                }
            }

            options["run-script-before"] = CreateScript(2, "TEST WARNING MESSAGE");
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Warning)
                    throw new Exception("Unexpected result from backup with return code 2");
                if (res.ExaminedFiles <= 0)
                    throw new Exception("Backup did examine files for code 2?");
                if (!res.Warnings.Any(x => x.IndexOf("TEST WARNING MESSAGE", StringComparison.Ordinal) >= 0))
                    throw new Exception("Found no warning message in output for code 2");
            }

            options["run-script-before"] = CreateScript(3, "TEST WARNING MESSAGE");
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Warning)
                    throw new Exception("Unexpected result from backup with return code 3");
                if (res.ExaminedFiles > 0)
                    throw new Exception("Backup did examine files for code 3?");
                if (!res.Warnings.Any(x => x.IndexOf("TEST WARNING MESSAGE", StringComparison.Ordinal) >= 0))
                    throw new Exception("Found no warning message in output for code 3");
            }

            options["run-script-before"] = CreateScript(4, "TEST ERROR MESSAGE");
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Error)
                    throw new Exception("Unexpected result from backup with return code 4");
                if (res.ExaminedFiles <= 0)
                    throw new Exception("Backup did examine files for code 4?");
                if (!res.Errors.Any(x => x.IndexOf("TEST ERROR MESSAGE", StringComparison.Ordinal) >= 0))
                    throw new Exception("Found no error message in output for code 4");
            }

            options["run-script-before"] = CreateScript(5, "TEST ERROR MESSAGE");
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Error)
                    throw new Exception("Unexpected result from backup with return code 5");
                if (res.ExaminedFiles > 0)
                    throw new Exception("Backup did examine files for code 5?");
                if (!res.Errors.Any(x => x.IndexOf("TEST ERROR MESSAGE", StringComparison.Ordinal) >= 0))
                    throw new Exception("Found no error message in output for code 5");
            }

            options["run-script-before"] = CreateScript(0, sleeptime: 10);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new string[] { DATAFOLDER });
                if (res.ParsedResult != ParsedResultType.Warning)
                    throw new Exception("Unexpected result from backup with timeout script");
                if (res.ExaminedFiles <= 0)
                    throw new Exception("Backup did not examine any files after timeout?");
            }
        }

        private static void AssertWithMessage(IEnumerable<string> messages, int count)
        {
            if (messages.Count() != count)
            {
                string message = string.Join(Environment.NewLine, messages);
                Assert.Fail($"Expected {count} messages, but got {messages.Count()}:\n{message}");
            }
        }

        [Test]
        [Category("Border")]
        public async Task RunScriptReportsRunningPhaseAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions);
            options["run-script-before"] = CreateScript(0);
            options["run-script-post-backup"] = CreateScript(0);
            options["run-script-after"] = CreateScript(0);

            var observedPhases = new List<OperationPhase>();
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                c.OnOperationStarted += results =>
                {
                    if (results is BasicResults basicResults)
                        basicResults.OperationProgressUpdater.PhaseChanged += (phase, _) => observedPhases.Add(phase);
                };

                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
            }

            Assert.AreEqual(3, observedPhases.Count(phase => phase == OperationPhase.RunScript_Running),
                "Expected each configured run-script callback to report that a script is running.");
        }

        [Test]
        [Category("Border")]
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        public async Task RunScriptParsedResultAsync(int exitCode)
        {
            var parsedResultFile = Path.Combine(this.RESTOREFOLDER, "result.txt");
            var customCommands = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                customCommands.Add($"echo %DUPLICATI__PARSED_RESULT%>\"{parsedResultFile}\"");
            }
            else
            {
                customCommands.Add($"echo $DUPLICATI__PARSED_RESULT>\"{parsedResultFile}\"");
            }

            var options = new Dictionary<string, string?>(this.TestOptions);
            options["run-script-before"] = this.CreateScript(exitCode);
            options["run-script-after"] = this.CreateScript(0, null, null, 0, customCommands);
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });

                bool expectBackup;
                string expectedParsedResult;
                switch (exitCode)
                {
                    case 0: // OK, run operation                    
                        if (OperatingSystem.IsWindows())
                        {
                            // Windows reports warnings due to CI test mounted folders
                            AssertWithMessage(backupResults.Errors, 0);
                        }
                        else
                        {
                            TestUtils.AssertResults(backupResults);
                        }
                        expectBackup = true;
                        expectedParsedResult = ParsedResultType.Success.ToString();
                        break;
                    case 1: // OK, don't run operation
                        TestUtils.AssertResults(backupResults);
                        Assert.IsTrue(backupResults.Interrupted);
                        expectBackup = false;
                        expectedParsedResult = ParsedResultType.Success.ToString();
                        break;
                    case 2: // Warning, run operation
                        AssertWithMessage(backupResults.Errors, 0);
                        AssertWithMessage(backupResults.Warnings, 1);
                        Assert.IsFalse(backupResults.Interrupted);
                        expectBackup = true;
                        expectedParsedResult = ParsedResultType.Warning.ToString();
                        break;
                    case 3: // Warning, don't run operation
                        AssertWithMessage(backupResults.Errors, 0);
                        AssertWithMessage(backupResults.Warnings, 1);
                        Assert.IsTrue(backupResults.Interrupted);
                        expectBackup = false;
                        expectedParsedResult = ParsedResultType.Warning.ToString();
                        break;
                    case 4: // Error, run operation
                        AssertWithMessage(backupResults.Errors, 1);
                        AssertWithMessage(backupResults.Warnings, 0);
                        Assert.IsFalse(backupResults.Interrupted);
                        expectBackup = true;
                        expectedParsedResult = ParsedResultType.Error.ToString();
                        break;
                    default: // Error don't run operation
                        AssertWithMessage(backupResults.Errors, 1);
                        AssertWithMessage(backupResults.Warnings, 0);
                        Assert.IsTrue(backupResults.Interrupted);
                        expectBackup = false;
                        expectedParsedResult = ParsedResultType.Error.ToString();
                        break;
                }

                var targetEntries = Directory.EnumerateFileSystemEntries(this.TARGETFOLDER);
                if (expectBackup)
                {
                    // We expect a dblock, dlist, and dindex file.
                    Assert.AreEqual(3, targetEntries.Count());
                }
                else
                {
                    Assert.AreEqual(0, targetEntries.Count());
                }

                var lines = File.ReadAllLines(parsedResultFile);
                Assert.AreEqual(1, lines.Length);
                Assert.AreEqual(expectedParsedResult, lines[0]);
            }
        }

        [Test]
        [Category("Border")]
        public async Task CustomRemoteURLAsync()
        {
            var customTargetFolder = Path.Combine(this.TARGETFOLDER, "destination");
            Directory.CreateDirectory(customTargetFolder);

            var customCommands = new List<string>
            {
                $"echo --remoteurl = \"{customTargetFolder}\""
            };

            var options = new Dictionary<string, string?>(this.TestOptions);
            options["run-script-before"] = CreateScript(0, null, null, 0, customCommands);
            using (var c = new Library.Main.Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            string[] targetEntries = Directory.EnumerateFileSystemEntries(this.TARGETFOLDER).ToArray();
            Assert.AreEqual(1, targetEntries.Length);
            Assert.AreEqual(customTargetFolder, targetEntries[0]);

            // We expect a dblock, dlist, and dindex file.
            IEnumerable<string> customTargetEntries = Directory.EnumerateFileSystemEntries(customTargetFolder);
            Assert.AreEqual(3, customTargetEntries.Count());
        }

        [Test]
        [Category("Border")]
        public async Task CustomLocalPathAsync()
        {
            var customSourceFolder = Path.Combine(this.DATAFOLDER, "source2");
            Directory.CreateDirectory(customSourceFolder);
            var expectedFile = Path.Combine(customSourceFolder, "file2.txt");
            File.WriteAllText(expectedFile, "some content");

            var customCommands = new List<string>
            {
                $"echo --localpath=\"{customSourceFolder}\""
            };

            var options = new Dictionary<string, string?>(this.TestOptions);
            options["run-script-before"] = CreateScript(0, null, null, 0, customCommands);
            using (var c = new Library.Main.Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
                Assert.AreEqual(1, backupResults.ExaminedFiles);
            }

            using (var c = new Library.Main.Controller("file://" + this.TARGETFOLDER, this.TestOptions, null))
            {
                // Restore to a specific folder so we don't mess up original, 
                // or just restore exactly since it's a test environment.
                var restoreOptions = new Dictionary<string, string?>(this.TestOptions);
                restoreOptions["restore-path"] = this.RESTOREFOLDER;
                var c2 = new Library.Main.Controller("file://" + this.TARGETFOLDER, restoreOptions, null);
                var restoreResults = await c2.RestoreAsync(new[] { expectedFile });
                Assert.AreEqual(0, restoreResults.Errors.Count());
                Assert.AreEqual(0, restoreResults.Warnings.Count());
                Assert.AreEqual(1, restoreResults.RestoredFiles);
            }
        }

        [Test]
        [Category("Border")]
        public async Task ScriptOptionChangesAreLoggedAsync()
        {
            // A script can set secrets in options of any type, so no value is logged
            var values = new[] { "FromScript", "ScriptSecret123", "TelegramSecret456" };
            var customTargetFolder = Path.Combine(this.TARGETFOLDER, "destination");
            Directory.CreateDirectory(customTargetFolder);
            var customSourceFolder = Path.Combine(this.DATAFOLDER, "source2");
            Directory.CreateDirectory(customSourceFolder);
            File.WriteAllText(Path.Combine(customSourceFolder, "file2.txt"), "some content");

            var customCommands = new List<string>
            {
                $"echo --backup-name={values[0]}",
                $"echo --passphrase={values[1]}",
                $"echo --send-telegram-api-key={values[2]}",
                $"echo --remoteurl=\"file://{customTargetFolder}\"",
                $"echo --localpath=\"{customSourceFolder}\""
            };

            var options = new Dictionary<string, string?>(this.TestOptions);
            options["run-script-before"] = CreateScript(0, null, null, 0, customCommands);
            using (var c = new Library.Main.Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                // The Telegram key is set without a channel, so the option check warns that it does nothing
                Assert.That(backupResults.Warnings.ToList(), Has.Count.EqualTo(1).And.All.Contains("--send-telegram-api-key has no effect"));

                var messages = backupResults.Messages.ToList();
                Assert.That(messages, Has.Some.Contains("-ScriptChangedOptions]")
                    .And.Contains("--backup-name")
                    .And.Contains("--passphrase")
                    .And.Contains("--send-telegram-api-key"));
                Assert.That(messages, Has.Some.Contains("-ScriptChangedRemoteUrl]").And.EndsWith("destination"));
                Assert.That(messages, Has.Some.Contains("-ScriptChangedLocalPath]").And.EndsWith(customSourceFolder));
                foreach (var value in values)
                    Assert.That(messages, Has.None.Contains(value));
            }
        }

        [Test]
        [Category("Border")]
        public async Task CustomFilterAsync()
        {
            var expectedFilter = ".*b.*";
            var parsedResultFileAfter = Path.Combine(this.RESTOREFOLDER, "result_after.txt");
            var parsedResultFilePostBackup = Path.Combine(this.RESTOREFOLDER, "result_post_backup.txt");

            var customCommandsBefore = new List<string>
            {
                $"echo --filter=\"+{expectedFilter}\""
            };

            var customCommandsAfter = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                customCommandsAfter.Add($"echo %DUPLICATI__filter%>\"{parsedResultFileAfter}\"");
            }
            else
            {
                customCommandsAfter.Add($"echo \"$DUPLICATI__filter\">\"{parsedResultFileAfter}\"");
            }

            var customCommandsPostBackup = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                customCommandsPostBackup.Add($"echo %DUPLICATI__filter%>\"{parsedResultFilePostBackup}\"");
            }
            else
            {
                customCommandsPostBackup.Add($"echo \"$DUPLICATI__filter\">\"{parsedResultFilePostBackup}\"");
            }

            var options = new Dictionary<string, string?>(this.TestOptions);
            options["run-script-before"] = CreateScript(0, null, null, 0, customCommandsBefore);
            options["run-script-after"] = CreateScript(0, null, null, 0, customCommandsAfter);
            options["run-script-post-backup"] = CreateScript(0, null, null, 0, customCommandsPostBackup);

            using (var c = new Library.Main.Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            var linesAfter = File.ReadAllLines(parsedResultFileAfter);
            Assert.AreEqual(1, linesAfter.Length);
            Assert.IsTrue(linesAfter[0].Contains(expectedFilter, StringComparison.OrdinalIgnoreCase),
                $"Expected the after-script filter output to contain '{expectedFilter}', but got: '{linesAfter[0]}'");

            var linesPostBackup = File.ReadAllLines(parsedResultFilePostBackup);
            Assert.AreEqual(1, linesPostBackup.Length);
            Assert.IsTrue(linesPostBackup[0].Contains(expectedFilter, StringComparison.OrdinalIgnoreCase),
                $"Expected the post-backup-script filter output to contain '{expectedFilter}', but got: '{linesPostBackup[0]}'");
        }

        [Test]
        [Category("Border")]
        public async Task CommandLineFilterSeenByScriptsAsync()
        {
            var expectedFilter = "+*b*";
            var parsedResultFileAfter = Path.Combine(this.RESTOREFOLDER, "result_after_cmdline.txt");
            var parsedResultFilePostBackup = Path.Combine(this.RESTOREFOLDER, "result_post_backup_cmdline.txt");

            var customCommandsAfter = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                customCommandsAfter.Add($"echo %DUPLICATI__filter%>\"{parsedResultFileAfter}\"");
            }
            else
            {
                customCommandsAfter.Add($"echo \"$DUPLICATI__filter\">\"{parsedResultFileAfter}\"");
            }

            var customCommandsPostBackup = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                customCommandsPostBackup.Add($"echo %DUPLICATI__filter%>\"{parsedResultFilePostBackup}\"");
            }
            else
            {
                customCommandsPostBackup.Add($"echo \"$DUPLICATI__filter\">\"{parsedResultFilePostBackup}\"");
            }

            var options = new Dictionary<string, string?>(this.TestOptions);
            options["run-script-after"] = CreateScript(0, null, null, 0, customCommandsAfter);
            options["run-script-post-backup"] = CreateScript(0, null, null, 0, customCommandsPostBackup);

            using (var c = new Library.Main.Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var filter = new Library.Utility.FilterExpression("*b*", true);
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER }, filter);
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            var linesAfter = File.ReadAllLines(parsedResultFileAfter);
            Assert.AreEqual(1, linesAfter.Length);
            Assert.IsTrue(linesAfter[0].Contains(expectedFilter, StringComparison.OrdinalIgnoreCase));

            var linesPostBackup = File.ReadAllLines(parsedResultFilePostBackup);
            Assert.AreEqual(1, linesPostBackup.Length);
            Assert.IsTrue(linesPostBackup[0].Contains(expectedFilter, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Runs a backup with a script that copies the result file it is handed, and returns the copy's contents
        /// </summary>
        /// <param name="scriptOption">The option that registers the script</param>
        /// <param name="format">The result output format</param>
        /// <param name="reduced">Whether reduced reporting is on</param>
        /// <returns>The contents of the result file the script received</returns>
        private async Task<string> CaptureResultFileAsync(string scriptOption, string format, bool reduced)
        {
            var captured = Path.Combine(RESTOREFOLDER, $"result-{Guid.NewGuid():N}.txt");
            var copyCommand = OperatingSystem.IsWindows()
                ? $"copy \"%DUPLICATI__RESULTFILE%\" \"{captured}\""
                : $"cp \"$DUPLICATI__RESULTFILE\" \"{captured}\"";

            File.WriteAllText(Path.Combine(DATAFOLDER, "patient John Doe.txt"), "data");

            var options = new Dictionary<string, string?>(TestOptions)
            {
                [scriptOption] = CreateScript(0, null, null, 0, new List<string> { copyCommand }),
                ["run-script-result-output-format"] = format,
                // Verbose lines name every file that is included, so the full result file is known to hold paths
                ["run-script-log-level"] = "Verbose"
            };
            if (reduced)
                options["reduced-reporting"] = "true";

            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new[] { DATAFOLDER });
                Assert.AreEqual(0, res.Errors.Count());
            }

            Assert.IsTrue(File.Exists(captured), "The script did not receive a result file");
            return File.ReadAllText(captured);
        }

        /// <summary>
        /// A script command that appends the event, the operation and the backup sources it sees to a file
        /// </summary>
        /// <param name="file">The file to append to</param>
        /// <returns>The command</returns>
        private static string AppendBackupSourcesCommand(string file)
            => OperatingSystem.IsWindows()
                ? $"echo %DUPLICATI__EVENTNAME% %DUPLICATI__OPERATIONNAME%=%DUPLICATI__BACKUP_SOURCES%>>\"{file}\""
                : $"echo \"$DUPLICATI__EVENTNAME $DUPLICATI__OPERATIONNAME=$DUPLICATI__BACKUP_SOURCES\" >>\"{file}\"";

        [Test]
        [Category("Border")]
        public async Task ScriptsSeeTheBackupSourcesAsync()
        {
            var seen = Path.Combine(RESTOREFOLDER, "backup-sources.txt");
            var sampleFile = Path.Combine(DATAFOLDER, "sample.txt");
            File.WriteAllText(sampleFile, "data");
            var script = CreateScript(0, null, null, 0, new List<string> { AppendBackupSourcesCommand(seen) });

            // A backup that is not started by the server has its sources as the local path
            var options = new Dictionary<string, string?>(TestOptions)
            {
                ["run-script-before"] = script,
                ["run-script-after"] = script
            };
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new[] { DATAFOLDER });
                Assert.AreEqual(0, res.Errors.Count());
                Assert.AreEqual(0, res.Warnings.Count());
            }

            // The server passes the sources of the job to every operation, here a restore of one file
            var sources = string.Join(Path.PathSeparator.ToString(), DATAFOLDER, Path.Combine(BASEFOLDER, "other-source"));
            options["restore-path"] = Path.Combine(RESTOREFOLDER, "restored");
            options[Options.BACKUP_SOURCES_OPTION] = sources;
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.RestoreAsync(new[] { sampleFile });
                Assert.AreEqual(0, res.Errors.Count());
                // The option is internal, so it is not warned about as unsupported
                Assert.AreEqual(0, res.Warnings.Count(), string.Join(Environment.NewLine, res.Warnings));
                Assert.AreEqual(1, res.RestoredFiles);
            }

            Assert.That(File.ReadAllLines(seen), Is.EqualTo(new[] {
                $"BEFORE Backup={DATAFOLDER}",
                $"AFTER Backup={DATAFOLDER}",
                $"BEFORE Restore={sources}",
                $"AFTER Restore={sources}"
            }));
        }

        [Test]
        [Category("Border")]
        public async Task BackupSourcesAreLeftOutWithReducedReportingAsync()
        {
            var seen = Path.Combine(RESTOREFOLDER, "backup-sources.txt");
            File.WriteAllText(Path.Combine(DATAFOLDER, "sample.txt"), "data");

            var options = new Dictionary<string, string?>(TestOptions)
            {
                ["run-script-before"] = CreateScript(0, null, null, 0, new List<string> { AppendBackupSourcesCommand(seen) }),
                ["reduced-reporting"] = "true",
                [Options.BACKUP_SOURCES_OPTION] = DATAFOLDER
            };
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new[] { DATAFOLDER });
                Assert.AreEqual(0, res.Errors.Count());
            }

            // Like the local path, the sources are content that the reduced form leaves out
            Assert.That(File.ReadAllLines(seen), Is.EqualTo(new[] { "BEFORE Backup=" }));
        }

        [Test]
        [Category("Border")]
        [TestCase("run-script-after", "Duplicati")]
        [TestCase("run-script-after", "Json")]
        [TestCase("run-script-post-backup", "Duplicati")]
        [TestCase("run-script-post-backup", "Json")]
        public async Task ResultFileIsReducedWithReducedReportingAsync(string scriptOption, string format)
        {
            // The full file holds the paths, so their absence below is due to the reduction
            var full = await CaptureResultFileAsync(scriptOption, format, reduced: false);
            Assert.IsTrue(full.Contains("John Doe"), "The full result file was expected to name the source files");

            var reduced = await CaptureResultFileAsync(scriptOption, format, reduced: true);
            Assert.IsFalse(string.IsNullOrWhiteSpace(reduced));

            // JSON escapes the path separators, so both forms of each folder are checked
            foreach (var secret in new[] { "John Doe", DATAFOLDER, TARGETFOLDER, RESTOREFOLDER, Path.GetFileName(DATAFOLDER.TrimEnd(Path.DirectorySeparatorChar)) })
            {
                Assert.IsFalse(reduced.Contains(secret), $"The reduced result file contains \"{secret}\"");
                Assert.IsFalse(reduced.Contains(secret.Replace("\\", "\\\\")), $"The reduced result file contains \"{secret}\" in escaped form");
            }

            // The counters and the reduced log lines are kept
            Assert.IsTrue(reduced.Contains("ExaminedFiles"), "The reduced result file was expected to hold the counters");
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(reduced, @"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} [+-]\d{2} - \[Verbose-[^\s\]]+\]"), "The reduced result file was expected to hold reduced log lines");
            Assert.IsFalse(reduced.Contains("Including path"), "The reduced result file holds message text");
        }

        [Test]
        [Category("Border")]
        [TestCase("run-script-before", 3, true)]
        [TestCase("run-script-before", 5, true)]
        [TestCase("run-script-before-required", 1, true)]
        // Exit code 1 asks to skip the run without a warning, which is not reported
        [TestCase("run-script-before", 1, false)]
        public async Task ReportIsSentWhenScriptStopsOperationAsync(string scriptOption, int exitCode, bool expectReport)
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            using var listener = new System.Net.HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            var received = new System.Collections.Concurrent.ConcurrentQueue<string?>();
            // Stop() aborts the pending wait before IsListening turns false, so a flag set beforehand marks the abort as expected
            var stopping = false;
            var serve = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    System.Net.HttpListenerContext context;
                    try { context = await listener.GetContextAsync(); }
                    catch (Exception) when (System.Threading.Volatile.Read(ref stopping)) { return; }

                    received.Enqueue(context.Request.RawUrl);
                    context.Response.StatusCode = 200;
                    context.Response.Close();
                }
            });

            var options = new Dictionary<string, string?>(this.TestOptions);
            options[scriptOption] = CreateScript(exitCode);
            options["send-http-url"] = $"http://localhost:{port}/report";
            options["send-http-level"] = "all";
            options["send-http-retries"] = "0";
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                try { await c.BackupAsync(new[] { this.DATAFOLDER }); }
                catch (UserInformationException) { }
            }

            System.Threading.Volatile.Write(ref stopping, true);
            listener.Stop();
            await serve;

            Assert.That(received, Is.EqualTo(expectReport ? new[] { "/report" } : Array.Empty<string>()), "Unexpected reports about the stopped backup");
        }

        [Test]
        [Category("Border")]
        [TestCase(false, "BEFORE")]
        [TestCase(true, "BEFORE one,two")]
        public async Task RunsPowerShellScriptOnWindowsAsync(bool withArguments, string expectedContent)
        {
            if (!OperatingSystem.IsWindows())
                Assert.Ignore("PowerShell scripts are only wrapped on Windows");

            var outputFile = Path.Combine(this.RESTOREFOLDER, "powershell.txt");
            var script = Path.GetFullPath(Path.Combine(DATAFOLDER, "run-script.ps1"));
            File.WriteAllLines(script, new[]
            {
                $"Set-Content -LiteralPath '{outputFile}' -Value \"$env:DUPLICATI__EVENTNAME $($args -join ',')\".Trim()",
                "exit 2"
            });

            var options = new Dictionary<string, string?>(this.TestOptions);
            options["run-script-timeout"] = "60s";
            if (withArguments)
            {
                options["run-script-before"] = $"\"{script}\" one two";
                options["run-script-with-arguments"] = "true";
            }
            else
            {
                options["run-script-before"] = script;
            }

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var res = await c.BackupAsync(new[] { this.DATAFOLDER });

                // Exit code 2 from the script is a warning, so the exit code reached Duplicati
                Assert.AreEqual(ParsedResultType.Warning, res.ParsedResult, string.Join(Environment.NewLine, res.Errors.Concat(res.Warnings)));
                Assert.That(res.Warnings.Single(), Does.Contain(script));
            }

            Assert.IsTrue(File.Exists(outputFile), "The PowerShell script did not run");
            Assert.AreEqual(expectedContent, File.ReadAllText(outputFile).Trim());
        }

        [Test]
        [Category("Border")]
        public void OutputOfFailedRequiredScriptIsReported()
        {
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["run-script-before-required"] = CreateScript(3, "network is down", "LOG:INFO trying to connect")
            };

            var log = new System.Collections.Concurrent.ConcurrentQueue<string?>();
            using (Library.Logging.Log.StartScope(entry => log.Enqueue(entry.FormattedMessage)))
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var ex = Assert.CatchAsync<UserInformationException>(async () => await c.BackupAsync(new[] { this.DATAFOLDER }));
                Assert.AreEqual("RunScriptInvalidExitCode", ex!.HelpID);
                Assert.That(ex.Message, Does.Contain("network is down"));
            }

            Assert.That(log, Has.Some.EqualTo("trying to connect"), "The output with a log prefix should be logged");
            Assert.That(log, Has.Some.Contains("network is down"), "The error output should be logged");
        }

        private string CreateScript(int exitcode, string? stderr = null, string? stdout = null, int sleeptime = 0, List<string>? customCommands = null)
        {
            var id = Guid.NewGuid().ToString("N").Substring(0, 6);
            if (OperatingSystem.IsWindows())
            {
                var commands = customCommands ?? new List<string>();
                if (!string.IsNullOrWhiteSpace(stdout))
                    commands.Add($@"echo {stdout}");
                if (!string.IsNullOrWhiteSpace(stderr))
                    commands.Add($@"echo {stderr} 1>&2");
                if (sleeptime > 0)
                    commands.Add($@"sleep {sleeptime}");

                commands.Add($"exit {exitcode}");

                var filename = Path.GetFullPath(Path.Combine(DATAFOLDER, $"run-script-{id}.bat"));
                File.WriteAllLines(filename, commands);

                return filename;
            }
            else
            {
                var commands = new List<string>() { "#!/bin/sh" };

                if (customCommands != null)
                    commands.AddRange(customCommands);

                if (!string.IsNullOrWhiteSpace(stdout))
                    commands.Add($@"echo {stdout}");
                if (!string.IsNullOrWhiteSpace(stderr))
                    commands.Add($@"(>&2 echo {stderr})");
                if (sleeptime > 0)
                    commands.Add($@"sleep {sleeptime}");

                commands.Add($"exit {exitcode}");
                var filename = Path.GetFullPath(Path.Combine(DATAFOLDER, $"run-script-{id}.sh"));
                File.WriteAllLines(filename, commands);

                System.Diagnostics.Process.Start("chmod", $@"+x ""{filename}""").WaitForExit();

                return filename;
            }
        }
    }
}
