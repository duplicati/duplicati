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
using System.IO;
using System.Threading;
using Duplicati.Library.RestAPI;
using Duplicati.Server.Database;
using Duplicati.WebserverCore.Abstractions;
using NUnit.Framework;
using Program = Duplicati.Server.Program;

namespace Duplicati.UnitTest;

/// <summary>
/// The temp files are purged on a timer, where an exception that escapes stops the process. The
/// timer can fire while the server stops, after the database connection is closed, which stopped
/// the test host of the integration tests on macOS.
/// </summary>
[TestFixture]
public class PurgeTempFilesTests
{
    private sealed class TestApplicationSettings(string dataFolder) : IApplicationSettings
    {
        public Action? StartOrStopUsageReporter { get; set; }
        public string DataFolder => dataFolder;
        public string Origin { get; set; } = "UnitTest";
        public CancellationToken ApplicationExit => CancellationToken.None;
        public void SignalApplicationExit() { }
        public Library.Interface.ISecretProvider? SecretProvider { get; set; }
        public Library.Interface.ISecretProvider? DefaultSecretProvider { get; set; }
        public bool SettingsEncryptionKeyProvidedExternally { get; set; }
    }

    private string dataFolder = string.Empty;
    private Connection connection = null!;

    [SetUp]
    public void Setup()
    {
        dataFolder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dataFolder);
        var options = new Dictionary<string, string?> { { "disable-default-secret-provider", "true" } };
        connection = Program.GetDatabaseConnection(new TestApplicationSettings(dataFolder), options, true, false);
    }

    [TearDown]
    public void TearDown()
    {
        connection?.Dispose();
        try { Directory.Delete(dataFolder, true); } catch { }
    }

    [Test]
    public void APurgeAfterTheConnectionIsClosedDoesNotThrow()
    {
        connection.Dispose();

        Assert.DoesNotThrow(() => Program.PurgeTempFiles(connection, new Dictionary<string, string?>()));
    }
}
