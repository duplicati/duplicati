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
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The agent can send its log, and the log of the server it runs, to syslog, issue #1417
/// </summary>
[TestFixture]
[Category("Agent")]
public class AgentSyslogTests
{
    private sealed class Discard : ILogDestination
    {
        public void WriteMessage(LogEntry entry) { }
    }

    private static Agent.Program.CommandLineArguments Config(string? syslog, LogMessageType level = LogMessageType.Information, string? facility = null)
        => new(
            AgentRegistrationUrl: "",
            AgentSettingsFile: new FileInfo("agent.json"),
            AgentSettingsFilePassphrase: null,
            AgentRegisterOnly: false,
            WebserviceInterface: "loopback",
            WebservicePort: "8210",
            WebservicePassword: "password",
            SettingsEncryptionKey: null,
            WindowsEventLog: "",
            DisableDbEncryption: false,
            DisableDefaultSecretProvider: false,
            DisableSecretProvider: SecretProviderHelper.DisableSecretProviderMode.None,
            WebserviceResetJwtConfig: true,
            WebserviceAllowedHostnames: "127.0.0.1",
            WebserviceApiOnly: true,
            WebserviceDisableSigninTokens: true,
            PingPongKeepalive: false,
            DisablePreSharedKey: false,
            KeepWebservicePassword: false,
            SecretProvider: null,
            SecretProviderCache: SecretProviderHelper.CachingLevel.None,
            SecretProviderPattern: SecretProviderHelper.DEFAULT_PATTERN,
            AllowInsecureDatafolder: false,
            ReducedReporting: null,
            OAuthAllowedServers: null,
            LogSyslog: syslog,
            LogSyslogLevel: level,
            LogSyslogFacility: facility
        );

    private static LogEntry Entry(LogMessageType level, string message)
        => new(message, [], level, "Duplicati.Agent", "AgentTest", null!);

    [Test]
    public async Task TheAgentSendsMessagesOfTheChosenLevelToSyslog()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        using var target = new ControllerMultiLogTarget(new Discard(), LogMessageType.Information, null, null);

        Agent.Program.AddSyslogTarget(target, Config($"udp://127.0.0.1:{port}", LogMessageType.Warning, "local1"));
        target.WriteMessage(Entry(LogMessageType.Information, "Below the level"));
        target.WriteMessage(Entry(LogMessageType.Warning, "At the level"));

        var received = await server.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var text = Encoding.UTF8.GetString(received.Buffer);
        Assert.That(text, Does.StartWith("<140>1 "));
        Assert.That(text, Does.EndWith("[Warning-Duplicati.Agent-AgentTest]: At the level"));
        Assert.That(server.Available, Is.Zero, "Only the message at the chosen level is sent");
    }

    [Test]
    [TestCase(null)]
    [TestCase("")]
    [TestCase("http://127.0.0.1:514")]
    public void WithoutAUsableTargetTheAgentStillStarts(string? syslog)
    {
        using var target = new ControllerMultiLogTarget(new Discard(), LogMessageType.Information, null, null);

        Assert.DoesNotThrow(() => Agent.Program.AddSyslogTarget(target, Config(syslog)));
        Assert.DoesNotThrow(() => target.WriteMessage(Entry(LogMessageType.Error, "Still logged")));
    }

    [Test]
    public void TheServerTheAgentRunsIsNotGivenTheSyslogOptions()
    {
        // The server logs through the agent's target, so passing the options on would send each message twice
        var args = Agent.Program.BuildServerArguments(Config("udp://127.0.0.1:514", LogMessageType.Warning, "local1"), null);

        Assert.That(args.Where(x => x.Contains("syslog")), Is.Empty, string.Join(" ", args));
    }
}
