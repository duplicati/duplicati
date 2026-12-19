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
using System.Threading.Tasks;
using Duplicati.Agent;
using Duplicati.Library.RemoteControl;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Agent")]
public class AgentRegistrationSettingsTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"duplicati-agent-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [Test]
    public async Task ClaimedSettings_ArePersistedEncryptedAndAppliedOnceServerIsReadyThenCleared()
    {
        var settingsPath = Path.Combine(_tempDir, "agent.json");
        const string passphrase = "test-passphrase-for-agent";

        var initial = Settings.Load(settingsPath, passphrase);
        var claimed = new ClaimedClientData(
            JWT: "jwt-token-1",
            ServerUrl: "https://console.example.com",
            CertificateUrl: "https://console.example.com/certs",
            ServerCertificates: [],
            LocalEncryptionKey: "db-enc-key",
            StatusMessage: null,
            Settings: new Dictionary<string, string?>
            {
                [ControlRequestMessage.ReportUrlKey] = "https://console.example.com/report",
                [ControlRequestMessage.SettingsVersionKey] = "42"
            });

        // Register step persists settings immediately without waiting for local server (allows register-only to exit)
        var persisted = Agent.Program.PersistClaimedRegistration(initial, claimed);
        Assert.IsNotNull(persisted.GetPendingSettings());

        // PendingSettings must be encrypted on disk at the same protection level as JWT
        var rawDiskText = await File.ReadAllTextAsync(settingsPath);
        Assert.That(rawDiskText, Does.Not.Contain("https://console.example.com/report"));
        Assert.IsTrue(Settings.IsEncrypted(settingsPath));

        // Simulate restart: load saved settings and apply once server is ready
        var reloaded = Settings.Load(settingsPath, passphrase);
        KeepRemoteConnection.ControlMessage? received = null;
        var applied = await Agent.Program.ApplyPendingSettingsAsync(
            reloaded,
            settingsPath,
            passphrase,
            (msg, _) =>
            {
                received = msg;
                msg.Respond(new ControlResponseMessage(true, null, null));
                return Task.FromResult(true);
            },
            CancellationToken.None);

        Assert.IsTrue(applied);
        Assert.IsNotNull(received);
        Assert.AreEqual(ControlRequestMessage.UpdateSettingsCommand, received!.ControlRequestMessage.Command);
        Assert.AreEqual("https://console.example.com/report", received.ControlRequestMessage.Parameters[ControlRequestMessage.ReportUrlKey]);

        // Pending settings must now be cleared while JWT remains intact
        var afterApply = Settings.Load(settingsPath, passphrase);
        Assert.IsNull(afterApply.GetPendingSettings());
        Assert.AreEqual("jwt-token-1", afterApply.JWT);
    }

    [Test]
    public async Task ClaimedSettings_RetainedOnErrorOrCancellationAndAppliedOnRetry()
    {
        var settingsPath = Path.Combine(_tempDir, "agent.json");
        var initial = Settings.Load(settingsPath, null);
        var claimed = new ClaimedClientData(
            JWT: "jwt-token-2",
            ServerUrl: "https://console.example.com",
            CertificateUrl: "https://console.example.com/certs",
            ServerCertificates: [],
            LocalEncryptionKey: null,
            StatusMessage: null,
            Settings: new Dictionary<string, string?>
            {
                [ControlRequestMessage.ReportUrlKey] = "https://console.example.com/report"
            });

        var persisted = Agent.Program.PersistClaimedRegistration(initial, claimed);

        // 1. Handler throws error -> pending settings must be kept for retry
        var failedApply = await Agent.Program.ApplyPendingSettingsAsync(
            persisted,
            settingsPath,
            null,
            (_, _) => throw new InvalidOperationException("server not ready"),
            CancellationToken.None);
        Assert.IsFalse(failedApply);
        Assert.IsNotNull(Settings.Load(settingsPath, null).GetPendingSettings());

        // 2. Handler reports failure via ControlResponseMessage(false) without throwing (real RemoteControllerHandler behavior) -> still kept
        var rejectedApply = await Agent.Program.ApplyPendingSettingsAsync(
            Settings.Load(settingsPath, null),
            settingsPath,
            null,
            (msg, _) =>
            {
                msg.Respond(new ControlResponseMessage(false, null, "db write failed"));
                return Task.FromResult(true);
            },
            CancellationToken.None);
        Assert.IsFalse(rejectedApply);
        Assert.IsNotNull(Settings.Load(settingsPath, null).GetPendingSettings());

        // 3. Handler reports not dispatched (e.g. shutdown before server ready) -> still kept
        var droppedApply = await Agent.Program.ApplyPendingSettingsAsync(
            Settings.Load(settingsPath, null),
            settingsPath,
            null,
            (_, _) => Task.FromResult(false),
            CancellationToken.None);
        Assert.IsFalse(droppedApply);
        Assert.IsNotNull(Settings.Load(settingsPath, null).GetPendingSettings());

        // 4. Cancellation propagates without clearing pending settings
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await Agent.Program.ApplyPendingSettingsAsync(
                Settings.Load(settingsPath, null),
                settingsPath,
                null,
                (_, ct) => Task.FromCanceled<bool>(ct),
                cts.Token));
        Assert.IsNotNull(Settings.Load(settingsPath, null).GetPendingSettings());

        // 5. Subsequent start succeeds via ControlResponseMessage(true) and clears pending settings
        var retryApply = await Agent.Program.ApplyPendingSettingsAsync(
            Settings.Load(settingsPath, null),
            settingsPath,
            null,
            (msg, _) =>
            {
                msg.Respond(new ControlResponseMessage(true, null, null));
                return Task.FromResult(true);
            },
            CancellationToken.None);
        Assert.IsTrue(retryApply);
        Assert.IsNull(Settings.Load(settingsPath, null).GetPendingSettings());
    }

    [Test]
    public async Task ClaimedRegistration_WithoutSettings_DoesNotInvokeHandler()
    {
        var settingsPath = Path.Combine(_tempDir, "agent.json");
        var initial = Settings.Load(settingsPath, null);
        var claimed = new ClaimedClientData(
            JWT: "jwt-token-3",
            ServerUrl: "https://console.example.com",
            CertificateUrl: "https://console.example.com/certs",
            ServerCertificates: [],
            LocalEncryptionKey: null,
            StatusMessage: null,
            Settings: null);

        var persisted = Agent.Program.PersistClaimedRegistration(initial, claimed);
        var invoked = false;
        var applied = await Agent.Program.ApplyPendingSettingsAsync(
            persisted,
            settingsPath,
            null,
            (_, _) =>
            {
                invoked = true;
                return Task.FromResult(true);
            },
            CancellationToken.None);

        Assert.IsFalse(applied);
        Assert.IsFalse(invoked);
    }
}
