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

extern alias Helper;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Utility;
using JsonSignature;
using Helper::Duplicati.UpdateHelper;
using Helper::Duplicati.UpdateHelper.Installers;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;
using StringAssert = NUnit.Framework.Legacy.StringAssert;
using HelperJob = Helper::Duplicati.Library.AutoUpdater.UpdateJob;
using HelperMessageDto = Helper::Duplicati.Library.AutoUpdater.HelperMessage;
using HelperProtocol = Helper::Duplicati.Library.AutoUpdater.UpdateHelperProtocol;
using HelperRestart = Helper::Duplicati.Library.AutoUpdater.RestartInstruction;
using HelperResult = Helper::Duplicati.Library.AutoUpdater.InstallResult;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Tests for the automatic update installation: support detection, host detection,
    /// the pending record, the protocol shared with the helper, and the helper itself.
    /// </summary>
    [TestFixture]
    [Category("UpdateInstall")]
    public class UpdateInstallTests
    {
        private static HostEnvironment MakeHost(SupervisorKind supervisor, bool interactive, string? systemdRun, string? appImage)
            => new HostEnvironment(
                Origin: "Server",
                Supervisor: supervisor,
                ParentPid: supervisor == SupervisorKind.ServiceWrapper ? 4242 : -1,
                ProcessPath: "/opt/duplicati/duplicati-server",
                Arguments: ["--webservice-port=8200", "--ping-pong-keepalive=true"],
                SystemdUnit: supervisor == SupervisorKind.Systemd ? "duplicati.service" : null,
                SystemdUserUnit: false,
                SystemdRunPath: systemdRun,
                LaunchdLabel: "com.duplicati.server.launchagent",
                LaunchdUid: 501,
                WindowsServiceName: supervisor == SupervisorKind.WindowsService ? "Duplicati" : null,
                AppImagePath: appImage,
                InteractiveSession: interactive);

        [Test]
        public void SupportedFormatsAreAccepted()
        {
            var host = MakeHost(SupervisorKind.None, true, null, "/home/me/Duplicati.AppImage");
            foreach (var format in new[] { "zip", "appimage", "msi", "deb", "rpm", "pkg", "dmg" })
            {
                var support = UpdateInstallSupport.Evaluate($"linux-x64-gui.{format}", host, helperExists: true, updatesDisabled: false, isPrivileged: false);
                Assert.IsTrue(support.Supported, $"{format}: {support.Reason}");
                Assert.AreEqual(format, support.PackageFormat);
            }
        }

        [TestCase("linux-x64-gui.docker")]
        [TestCase("linux-arm64-gui.spk")]
        [TestCase("linux-x64-gui.qpkg")]
        [TestCase("")]
        [TestCase("debug")]
        public void UnsupportedPackageTypesAreRefusedWithAReason(string packageTypeId)
        {
            var host = MakeHost(SupervisorKind.None, true, null, null);
            var support = UpdateInstallSupport.Evaluate(packageTypeId, host, helperExists: true, updatesDisabled: false, isPrivileged: true);
            Assert.IsFalse(support.Supported);
            Assert.IsFalse(string.IsNullOrWhiteSpace(support.Reason));
        }

        [Test]
        public void RootFormatsNeedRootOrAnInteractiveSession()
        {
            var headless = MakeHost(SupervisorKind.None, false, null, null);
            var desktop = MakeHost(SupervisorKind.None, true, null, null);

            Assert.IsFalse(UpdateInstallSupport.Evaluate("linux-x64-gui.deb", headless, true, false, false).Supported);
            Assert.IsTrue(UpdateInstallSupport.Evaluate("linux-x64-gui.deb", headless, true, false, true).Supported);
            Assert.IsTrue(UpdateInstallSupport.Evaluate("linux-x64-gui.deb", desktop, true, false, false).Supported);
            Assert.IsTrue(UpdateInstallSupport.Evaluate("linux-x64-gui.zip", headless, true, false, false).Supported);
        }

        [Test]
        public void OtherPreconditionsAreChecked()
        {
            var host = MakeHost(SupervisorKind.None, true, null, null);
            Assert.IsFalse(UpdateInstallSupport.Evaluate("linux-x64-gui.zip", host, helperExists: false, updatesDisabled: false, isPrivileged: true).Supported);
            Assert.IsFalse(UpdateInstallSupport.Evaluate("linux-x64-gui.zip", host, helperExists: true, updatesDisabled: true, isPrivileged: true).Supported);
            Assert.IsFalse(UpdateInstallSupport.Evaluate("linux-x64-gui.appimage", host, true, false, true).Supported, "appimage without a path");

            var systemdWithoutRun = MakeHost(SupervisorKind.Systemd, false, null, null);
            var systemdWithRun = MakeHost(SupervisorKind.Systemd, false, "/usr/bin/systemd-run", null);
            Assert.IsFalse(UpdateInstallSupport.Evaluate("linux-x64-gui.deb", systemdWithoutRun, true, false, true).Supported);
            Assert.IsTrue(UpdateInstallSupport.Evaluate("linux-x64-gui.deb", systemdWithRun, true, false, true).Supported);

            var service = MakeHost(SupervisorKind.WindowsService, false, null, null);
            Assert.IsTrue(UpdateInstallSupport.Evaluate("win-x64-gui.msi", service, true, false, true).Supported);
            Assert.IsFalse(UpdateInstallSupport.Evaluate("win-x64-gui.deb", service, true, false, true).Supported);
        }

        [Test]
        public void RestartNeedsNoUpdateChecksOrRoot()
        {
            var headless = MakeHost(SupervisorKind.None, false, null, null);
            // A restart installs nothing, so a root package on a headless host can be restarted
            Assert.IsTrue(UpdateInstallSupport.EvaluateRestart("linux-x64-gui.deb", headless, helperExists: true, isPrivileged: false).Supported);
            // A development build has no package, but the running program can still be started again
            Assert.IsTrue(UpdateInstallSupport.EvaluateRestart("debug", headless, helperExists: true, isPrivileged: false).Supported);
            Assert.IsTrue(UpdateInstallSupport.EvaluateRestart("win-x64-gui.msi", MakeHost(SupervisorKind.WindowsService, false, null, null), helperExists: true, isPrivileged: true).Supported);
        }

        [TestCase("linux-x64-gui.docker")]
        [TestCase("linux-arm64-gui.spk")]
        [TestCase("linux-x64-gui.qpkg")]
        public void RestartIsLeftToTheExternalSupervisor(string packageTypeId)
        {
            var support = UpdateInstallSupport.EvaluateRestart(packageTypeId, MakeHost(SupervisorKind.None, true, null, null), helperExists: true, isPrivileged: true);
            Assert.IsFalse(support.Supported);
            Assert.IsFalse(string.IsNullOrWhiteSpace(support.Reason));
        }

        [Test]
        public void RestartPreconditionsAreChecked()
        {
            var host = MakeHost(SupervisorKind.None, true, null, null);
            Assert.IsFalse(UpdateInstallSupport.EvaluateRestart("linux-x64-gui.zip", host, helperExists: false, isPrivileged: false).Supported, "no helper");
            Assert.IsFalse(UpdateInstallSupport.EvaluateRestart("linux-x64-gui.appimage", host, true, false).Supported, "appimage without a path");
            Assert.IsFalse(UpdateInstallSupport.EvaluateRestart("linux-x64-gui.zip", host with { ProcessPath = "" }, true, false).Supported, "nothing to start again");

            Assert.IsFalse(UpdateInstallSupport.EvaluateRestart("linux-x64-gui.deb", MakeHost(SupervisorKind.Systemd, false, null, null), true, true).Supported);
            Assert.IsTrue(UpdateInstallSupport.EvaluateRestart("linux-x64-gui.deb", MakeHost(SupervisorKind.Systemd, false, "/usr/bin/systemd-run", null), true, true).Supported);
        }

        [Test]
        public void RestartThroughASupervisorNeedsPrivileges()
        {
            var systemUnit = MakeHost(SupervisorKind.Systemd, false, "/usr/bin/systemd-run", null);
            Assert.IsFalse(UpdateInstallSupport.EvaluateRestart("linux-x64-gui.deb", systemUnit, true, false).Supported, "a system unit cannot be stopped without root");
            Assert.IsTrue(UpdateInstallSupport.EvaluateRestart("linux-x64-gui.deb", systemUnit with { SystemdUserUnit = true }, true, false).Supported, "a user unit belongs to its user");

            var service = MakeHost(SupervisorKind.WindowsService, false, null, null);
            Assert.IsFalse(UpdateInstallSupport.EvaluateRestart("win-x64-gui.msi", service, true, false).Supported, "the service could not be started again");
            Assert.IsTrue(UpdateInstallSupport.EvaluateRestart("win-x64-gui.msi", service, true, true).Supported);
        }

        [TestCase("/system.slice/duplicati.service", "duplicati.service", false)]
        [TestCase("/user.slice/user-1000.slice/user@1000.service/app.slice/duplicati.service", "duplicati.service", true)]
        [TestCase("/user.slice/user-1000.slice/session-2.scope", null, false)]
        public void SystemdUnitIsReadFromTheCgroupPath(string path, string? expectedUnit, bool expectedUser)
        {
            var parsed = HostEnvironment.ParseSystemdUnitFromCgroupPath(path);
            if (expectedUnit == null)
            {
                Assert.IsNull(parsed);
                return;
            }

            Assert.IsNotNull(parsed);
            Assert.AreEqual(expectedUnit, parsed!.Value.Unit);
            Assert.AreEqual(expectedUser, parsed.Value.UserUnit);
        }

        [Test]
        public void RestartInstructionFollowsTheSupervisor()
        {
            var standalone = MakeHost(SupervisorKind.None, true, null, null).CreateRestartInstruction();
            Assert.AreEqual(UpdateHelperProtocol.RestartSpawn, standalone.Kind);
            Assert.AreEqual("/opt/duplicati/duplicati-server", standalone.Executable);
            Assert.AreEqual(2, standalone.Arguments.Length);

            var appImage = MakeHost(SupervisorKind.None, true, null, "/home/me/Duplicati.AppImage").CreateRestartInstruction();
            Assert.AreEqual("/home/me/Duplicati.AppImage", appImage.Executable, "the AppImage is spawned, not the extracted binary");

            var systemd = MakeHost(SupervisorKind.Systemd, false, "/usr/bin/systemd-run", null).CreateRestartInstruction();
            Assert.AreEqual(UpdateHelperProtocol.RestartSystemd, systemd.Kind);
            Assert.AreEqual("duplicati.service", systemd.SystemdUnit);

            var launchd = MakeHost(SupervisorKind.Launchd, true, null, null).CreateRestartInstruction();
            Assert.AreEqual(UpdateHelperProtocol.RestartLaunchd, launchd.Kind);
            Assert.AreEqual("com.duplicati.server.launchagent", launchd.LaunchdLabel);
            Assert.AreEqual(501, launchd.LaunchdUid);

            var service = MakeHost(SupervisorKind.WindowsService, false, null, null).CreateRestartInstruction();
            Assert.AreEqual(UpdateHelperProtocol.RestartWindowsService, service.Kind);
            Assert.AreEqual("Duplicati", service.WindowsServiceName);

            var wrapperHost = MakeHost(SupervisorKind.ServiceWrapper, false, null, null);
            var wrapper = wrapperHost.CreateRestartInstruction();
            Assert.AreEqual(UpdateHelperProtocol.RestartSpawn, wrapper.Kind);
            Assert.IsFalse(wrapper.Arguments.Any(x => x.StartsWith("--ping-pong-keepalive")), "the wrapper adds the keepalive option itself");
            CollectionAssert.AreEqual(new[] { Environment.ProcessId, 4242 }, wrapperHost.GetWaitPids());
            CollectionAssert.AreEqual(new[] { 4242 }, wrapperHost.GetTerminatePids());
            Assert.IsTrue(wrapperHost.ServerExitsWhenParentExits);
            Assert.IsFalse(MakeHost(SupervisorKind.Systemd, false, null, null).ServerExitsBySelf);
            Assert.IsTrue(MakeHost(SupervisorKind.None, false, null, null).ServerExitsBySelf);
        }

        [Test]
        public void HostKindIsReadFromTheDeclaringHost()
        {
            var previousKind = Environment.GetEnvironmentVariable(HostEnvironment.HostKindEnvName);
            var previousPid = Environment.GetEnvironmentVariable(HostEnvironment.HostPidEnvName);
            var previousName = Environment.GetEnvironmentVariable(HostEnvironment.HostNameEnvName);
            try
            {
                Environment.SetEnvironmentVariable(HostEnvironment.HostKindEnvName, HostEnvironment.HostKindServiceWrapper);
                Environment.SetEnvironmentVariable(HostEnvironment.HostPidEnvName, "4242");
                Environment.SetEnvironmentVariable(HostEnvironment.HostNameEnvName, null);
                var wrapper = HostEnvironment.Detect("Server", ["--ping-pong-keepalive=true"]);
                Assert.AreEqual(SupervisorKind.ServiceWrapper, wrapper.Supervisor);
                Assert.AreEqual(4242, wrapper.ParentPid);

                Environment.SetEnvironmentVariable(HostEnvironment.HostKindEnvName, HostEnvironment.HostKindWindowsService);
                Environment.SetEnvironmentVariable(HostEnvironment.HostPidEnvName, null);
                Environment.SetEnvironmentVariable(HostEnvironment.HostNameEnvName, "Duplicati.Agent");
                var service = HostEnvironment.Detect("Agent", []);
                Assert.AreEqual(SupervisorKind.WindowsService, service.Supervisor);
                Assert.AreEqual("Duplicati.Agent", service.WindowsServiceName);

                // The ping-pong option alone no longer implies a wrapper
                Environment.SetEnvironmentVariable(HostEnvironment.HostKindEnvName, null);
                Environment.SetEnvironmentVariable(HostEnvironment.HostNameEnvName, null);
                if (!OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INVOCATION_ID")))
                    Assert.AreNotEqual(SupervisorKind.ServiceWrapper, HostEnvironment.Detect("Server", ["--ping-pong-keepalive=true"]).Supervisor);
            }
            finally
            {
                Environment.SetEnvironmentVariable(HostEnvironment.HostKindEnvName, previousKind);
                Environment.SetEnvironmentVariable(HostEnvironment.HostPidEnvName, previousPid);
                Environment.SetEnvironmentVariable(HostEnvironment.HostNameEnvName, previousName);
            }
        }

        [Test]
        public void PendingRecordRoundTrips()
        {
            using var tmp = new Library.Utility.TempFolder();
            var updates = PendingInstallStore.GetUpdatesFolder(tmp);
            Assert.IsTrue(Directory.Exists(updates));
            Assert.IsNull(PendingInstallStore.Read(updates));

            var record = new PendingInstallRecord
            {
                TargetVersion = "2.2.0.100",
                PreviousVersion = "2.2.0.99",
                HelperPid = 1234,
                HelperListenPipe = "duplicati-update-helper-1234",
                HelperDirectory = Path.Combine(updates, "helper-x"),
                PackagePath = Path.Combine(updates, "pkg.zip"),
                ResultFile = Path.Combine(updates, "helper-x", "install-result.json"),
                MarkerFolder = updates,
                StartedUtc = new DateTime(2026, 10, 26, 12, 0, 0, DateTimeKind.Utc),
                RestartKind = UpdateHelperProtocol.RestartSpawn,
            };
            PendingInstallStore.Write(updates, record);

            var read = PendingInstallStore.Read(updates);
            Assert.IsNotNull(read);
            Assert.AreEqual(record.TargetVersion, read!.TargetVersion);
            Assert.AreEqual(record.HelperPid, read.HelperPid);
            Assert.AreEqual(record.HelperListenPipe, read.HelperListenPipe);
            Assert.AreEqual(record.StartedUtc, read.StartedUtc);

            PendingInstallStore.Delete(updates);
            Assert.IsNull(PendingInstallStore.Read(updates));
        }

        [Test]
        public void ServerAndHelperAgreeOnTheWireFormat()
        {
            // The server serializes with reflection, the helper with a source generated context
            var serverMessage = new HelperMessage
            {
                Type = UpdateHelperProtocol.TypeJob,
                ProtocolVersion = UpdateHelperProtocol.ProtocolVersion,
                Pid = 77,
                Version = "2.2.0.99",
                Job = new UpdateJob
                {
                    PackagePath = "/tmp/pkg.zip",
                    PackageLength = 42,
                    PackageSha256 = "abc=",
                    PackageTypeId = "linux-x64-gui.zip",
                    SignedManifest = "//SIGJSONv1: aGVhZGVy.c2ln\n{}",
                    InstallDir = "/opt/duplicati",
                    TargetVersion = "2.2.0.100",
                    CurrentVersion = "2.2.0.99",
                    WaitPids = [1, 2],
                    TerminatePids = [3],
                    TerminateProcessNames = ["Duplicati.GUI.TrayIcon"],
                    Restart = new RestartInstruction { Kind = UpdateHelperProtocol.RestartSystemd, SystemdUnit = "duplicati.service" },
                    MsiProperties = new Dictionary<string, string> { ["INSTALLLOCATION"] = @"C:\Program Files\Duplicati 2" },
                    ResultFile = "/tmp/result.json",
                    LogFile = "/tmp/helper.log",
                    MarkerFolder = "/tmp",
                    PortableMode = true,
                    InteractiveSession = true,
                }
            };

            var line = JsonSerializer.Serialize(serverMessage);
            var helperMessage = JsonSerializer.Deserialize(line, Helper::Duplicati.UpdateHelper.HelperJsonContext.Default.HelperMessage);
            Assert.IsNotNull(helperMessage?.Job);
            Assert.AreEqual(HelperProtocol.TypeJob, helperMessage!.Type);
            Assert.AreEqual(42, helperMessage.Job!.PackageLength);
            Assert.AreEqual("linux-x64-gui.zip", helperMessage.Job.PackageTypeId);
            Assert.AreEqual(serverMessage.Job.SignedManifest, helperMessage.Job.SignedManifest);
            CollectionAssert.AreEqual(new[] { 1, 2 }, helperMessage.Job.WaitPids);
            Assert.AreEqual("duplicati.service", helperMessage.Job.Restart.SystemdUnit);
            Assert.AreEqual(@"C:\Program Files\Duplicati 2", helperMessage.Job.MsiProperties["INSTALLLOCATION"]);
            Assert.IsTrue(helperMessage.Job.PortableMode);

            var reply = JsonSerializer.Serialize(new HelperMessageDto { Type = HelperProtocol.TypeAbort, ProtocolVersion = 1, Pid = 5, Reason = "nope" }, Helper::Duplicati.UpdateHelper.HelperJsonContext.Default.HelperMessage);
            var serverReply = JsonSerializer.Deserialize<HelperMessage>(reply);
            Assert.AreEqual(UpdateHelperProtocol.TypeAbort, serverReply!.Type);
            Assert.AreEqual("nope", serverReply.Reason);

            var result = JsonSerializer.Serialize(new HelperResult { Success = false, Stage = "install", Error = "boom", CleanupPaths = ["/tmp/x.old"] }, Helper::Duplicati.UpdateHelper.HelperJsonContext.Default.InstallResult);
            var serverResult = JsonSerializer.Deserialize<InstallResult>(result);
            Assert.IsFalse(serverResult!.Success);
            Assert.AreEqual("install", serverResult.Stage);
            CollectionAssert.AreEqual(new[] { "/tmp/x.old" }, serverResult.CleanupPaths);
        }

        private static WindowsMsiProperties.InstallState MakeInstallState(bool tlsServiceCerts, bool tlsUserCerts, bool userStartupMarker, string[]? shortcutFeatures)
            => new WindowsMsiProperties.InstallState(
                ServiceMarker: false,
                TlsServiceCerts: tlsServiceCerts,
                TlsUserCerts: tlsUserCerts,
                UserStartupMarker: userStartupMarker,
                InstalledShortcutFeatures: shortcutFeatures);

        private static Dictionary<string, string> DeriveMsiProperties(SupervisorKind supervisor, WindowsMsiProperties.InstallState state)
            => WindowsMsiProperties.Derive(MakeHost(supervisor, supervisor != SupervisorKind.WindowsService, null, null), @"C:\Program Files\Duplicati 2", state);

        [Test]
        public void MsiUpgradeOfAServiceKeepsTheShortcutsThatAreInstalled()
        {
            var props = DeriveMsiProperties(SupervisorKind.WindowsService,
                MakeInstallState(false, false, false, ["DuplicatiDesktopShortCutFeature", "DuplicatiProgramMenuShortCutFeature", "DuplicatiStartupShortCutFeature"]));

            Assert.AreEqual(
                "DuplicatiCore,DuplicatiDesktopShortCutFeature,DuplicatiProgramMenuShortCutFeature,DuplicatiStartupShortCutFeature,DuplicatiServiceFeature",
                props["ADDLOCAL"]);
            // FORSERVICE disables the shortcut features in the installer, also the ones in ADDLOCAL
            Assert.IsFalse(props.ContainsKey("FORSERVICE"));
            Assert.IsFalse(props.ContainsKey("STARTUP_FOR_CURRENT_USER"));
            Assert.AreEqual("1", props["DUPLICATI_SERVICE_SELECTED"]);
            Assert.AreEqual("true", props["INSTALLASSERVICE"]);
        }

        [Test]
        public void MsiUpgradeOfAServiceAddsNoShortcutThatIsNotInstalled()
        {
            var props = DeriveMsiProperties(SupervisorKind.WindowsService,
                MakeInstallState(true, false, false, ["DuplicatiProgramMenuShortCutFeature"]));

            Assert.AreEqual("DuplicatiCore,DuplicatiProgramMenuShortCutFeature,DuplicatiServiceFeature,DuplicatiTlsCertsFeature", props["ADDLOCAL"]);
            Assert.IsFalse(props.ContainsKey("FORSERVICE"));
            Assert.AreEqual("1", props["INSTALL_TLS_CERTS"]);

            props = DeriveMsiProperties(SupervisorKind.WindowsService, MakeInstallState(false, false, false, []));

            Assert.AreEqual("DuplicatiCore,DuplicatiServiceFeature", props["ADDLOCAL"]);
            Assert.IsFalse(props.ContainsKey("FORSERVICE"));
        }

        [Test]
        public void MsiUpgradeOfAServiceKeepsTheStartupEntryOfOneUser()
        {
            // The service does not run as the user who owns the entry and cannot read the marker, so the feature state decides
            var props = DeriveMsiProperties(SupervisorKind.WindowsService,
                MakeInstallState(false, false, false, ["DuplicatiProgramMenuShortCutFeature", WindowsMsiProperties.UserStartupFeature]));

            Assert.AreEqual("DuplicatiCore,DuplicatiProgramMenuShortCutFeature,DuplicatiUserStartupShortCutFeature,DuplicatiServiceFeature", props["ADDLOCAL"]);
            Assert.AreEqual("1", props["STARTUP_FOR_CURRENT_USER"]);
            Assert.IsFalse(props.ContainsKey("FORSERVICE"));
        }

        [Test]
        public void MsiUpgradeKeepsTheStartupEntryOfTheUserWhoRunsIt()
        {
            // With the service marker the installation has the service, also when the server is run by the user
            // The marker decides also when the feature state was lost
            var state = MakeInstallState(false, false, true, []) with { ServiceMarker = true };
            var props = DeriveMsiProperties(SupervisorKind.None, state);

            Assert.AreEqual("DuplicatiCore,DuplicatiUserStartupShortCutFeature,DuplicatiServiceFeature", props["ADDLOCAL"]);
            Assert.AreEqual("1", props["STARTUP_FOR_CURRENT_USER"]);
            Assert.IsFalse(props.ContainsKey("FORSERVICE"));
        }

        [Test]
        public void MsiUpgradeOfAServiceWithUnknownShortcutsKeepsTheProgramMenuShortcut()
        {
            var props = DeriveMsiProperties(SupervisorKind.WindowsService, MakeInstallState(false, false, false, null));

            Assert.AreEqual("DuplicatiCore,DuplicatiProgramMenuShortCutFeature,DuplicatiServiceFeature", props["ADDLOCAL"]);
            // With FORSERVICE the installer would leave out the shortcut that ADDLOCAL names
            Assert.IsFalse(props.ContainsKey("FORSERVICE"));
            Assert.AreEqual(@"C:\Program Files\Duplicati 2", props["INSTALLLOCATION"]);
        }

        [Test]
        public void MsiUpgradeWithoutAServiceLeavesTheFeaturesToTheInstaller()
        {
            var props = DeriveMsiProperties(SupervisorKind.None, MakeInstallState(false, false, false, ["DuplicatiDesktopShortCutFeature"]));
            CollectionAssert.AreEquivalent(new[] { "INSTALLLOCATION" }, props.Keys);

            props = DeriveMsiProperties(SupervisorKind.None, MakeInstallState(false, false, true, [WindowsMsiProperties.UserStartupFeature]));
            CollectionAssert.AreEquivalent(new[] { "INSTALLLOCATION", "STARTUP_FOR_CURRENT_USER" }, props.Keys);
        }

        [Test]
        public void MsiUpgradeWithUserCertificatesKeepsTheShortcutsThatAreInstalled()
        {
            var props = DeriveMsiProperties(SupervisorKind.None,
                MakeInstallState(false, true, false, ["DuplicatiDesktopShortCutFeature", "DuplicatiProgramMenuShortCutFeature", "DuplicatiStartupShortCutFeature"]));

            Assert.AreEqual(
                "DuplicatiCore,DuplicatiDesktopShortCutFeature,DuplicatiProgramMenuShortCutFeature,DuplicatiStartupShortCutFeature,DuplicatiTlsCertsFeature",
                props["ADDLOCAL"]);
            Assert.AreEqual("1", props["INSTALL_TLS_CERTS"]);
            Assert.IsFalse(props.ContainsKey("STARTUP_FOR_CURRENT_USER"));

            props = DeriveMsiProperties(SupervisorKind.None, MakeInstallState(false, true, true, ["DuplicatiDesktopShortCutFeature", WindowsMsiProperties.UserStartupFeature]));

            Assert.AreEqual("DuplicatiCore,DuplicatiDesktopShortCutFeature,DuplicatiUserStartupShortCutFeature,DuplicatiTlsCertsFeature", props["ADDLOCAL"]);
            Assert.AreEqual("1", props["STARTUP_FOR_CURRENT_USER"]);

            props = DeriveMsiProperties(SupervisorKind.None, MakeInstallState(false, true, false, []));

            Assert.AreEqual("DuplicatiCore,DuplicatiTlsCertsFeature", props["ADDLOCAL"]);
        }

        [Test]
        public void MsiUpgradeWithUserCertificatesAndUnknownShortcutsInstallsTheUsualOnes()
        {
            var props = DeriveMsiProperties(SupervisorKind.None, MakeInstallState(false, true, false, null));
            Assert.AreEqual("DuplicatiCore,DuplicatiProgramMenuShortCutFeature,DuplicatiStartupShortCutFeature,DuplicatiTlsCertsFeature", props["ADDLOCAL"]);

            props = DeriveMsiProperties(SupervisorKind.None, MakeInstallState(false, true, true, null));
            Assert.AreEqual("DuplicatiCore,DuplicatiProgramMenuShortCutFeature,DuplicatiUserStartupShortCutFeature,DuplicatiTlsCertsFeature", props["ADDLOCAL"]);
            Assert.AreEqual("1", props["STARTUP_FOR_CURRENT_USER"]);
        }

        [Test]
        [Platform("Win")]
        public void TheInstalledShortcutFeaturesCanBeAskedFor()
        {
            if (!OperatingSystem.IsWindows())
                return;

            // The answer depends on the machine: null without an installed Duplicati, otherwise a subset of the features
            var installed = WindowsMsiProperties.ReadInstalledShortcutFeatures();
            if (installed != null)
                CollectionAssert.IsSubsetOf(installed, WindowsMsiProperties.ShortcutFeatures);
        }

        /// <summary>
        /// Finds the folder with the sources of the Windows installer, by walking up from the test folder
        /// </summary>
        /// <returns>The folder, or <c>null</c> if the tests do not run from a source tree</returns>
        private static string? FindInstallerSourceFolder()
        {
            for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "ReleaseBuilder", "Resources", "Windows", "TrayIcon");
                if (File.Exists(Path.Combine(candidate, "UpgradeData.wxi")))
                    return candidate;
            }

            return null;
        }

        [Test]
        public void TheUpgradeCodeAndTheFeaturesAreTheOnesOfTheInstaller()
        {
            var folder = FindInstallerSourceFolder();
            if (folder == null)
                Assert.Ignore("The installer sources were not found from the test folder");

            // The installed product is found by the upgrade code, so with another one the shortcuts are never read
            var upgradeData = File.ReadAllText(Path.Combine(folder!, "UpgradeData.wxi"));
            var upgradeCode = System.Text.RegularExpressions.Regex.Match(upgradeData, "<\\?define\\s+UpgradeCode\\s*=\\s*\"([^\"]+)\"");
            Assert.IsTrue(upgradeCode.Success, "No upgrade code in UpgradeData.wxi");
            Assert.AreEqual("{" + upgradeCode.Groups[1].Value + "}", WindowsMsiProperties.UpgradeCode);

            // A feature that the installer does not have makes msiexec refuse ADDLOCAL
            var features = System.Xml.Linq.XDocument.Load(Path.Combine(folder!, "Duplicati.wxs"))
                .Descendants()
                .Where(x => x.Name.LocalName == "Feature")
                .Select(x => (string?)x.Attribute("Id"))
                .ToHashSet();

            foreach (var feature in WindowsMsiProperties.ShortcutFeatures)
                Assert.IsTrue(features.Contains(feature), $"The installer has no feature {feature}");
        }

        [Test]
        public void MsiPropertyValuesAreQuotedTheWayMsiexecExpects()
        {
            var args = MsiInstaller.BuildArguments(
                @"C:\Users\Some User\AppData\Roaming\Duplicati\updates\duplicati.msi",
                @"C:\Users\Some User\AppData\Roaming\Duplicati\updates\helper-1\msiexec.log",
                new Dictionary<string, string>
                {
                    ["INSTALLLOCATION"] = @"C:\Program Files\Duplicati 2",
                    ["ADDLOCAL"] = "DuplicatiCore,DuplicatiServiceFeature",
                    ["QUOTED"] = "a \"b\" c",
                });

            Assert.AreEqual(
                @"/i ""C:\Users\Some User\AppData\Roaming\Duplicati\updates\duplicati.msi"" /qn /norestart"
                + @" /l*v ""C:\Users\Some User\AppData\Roaming\Duplicati\updates\helper-1\msiexec.log"""
                + @" REBOOT=ReallySuppress"
                + @" INSTALLLOCATION=""C:\Program Files\Duplicati 2"""
                + @" ADDLOCAL=""DuplicatiCore,DuplicatiServiceFeature"""
                + @" QUOTED=""a """"b"""" c""",
                args);
        }

        [TestCase("")]
        [TestCase("/x")]
        [TestCase("A B")]
        [TestCase("A=B")]
        [TestCase("A\"B")]
        [TestCase("1A")]
        public void MsiPropertyNamesThatAreNotIdentifiersAreRefused(string name)
        {
            Assert.Throws<ArgumentException>(() => MsiInstaller.BuildArguments(
                @"C:\updates\duplicati.msi",
                @"C:\updates\msiexec.log",
                new Dictionary<string, string> { [name] = "1" }));
        }

        [Test]
        public void MsiexecIsStartedWithoutALogWhenThereIsNoLogFolder()
            => Assert.AreEqual(
                @"/i ""C:\updates\duplicati.msi"" /qn /norestart REBOOT=ReallySuppress",
                MsiInstaller.BuildArguments(@"C:\updates\duplicati.msi", null, new Dictionary<string, string>()));

        [Test]
        public void MsiPackagePathsMustBeOnALocalDrive()
        {
            Assert.AreEqual(@"C:\updates\duplicati.msi", MsiInstaller.StripDrivePrefix(@"\\?\C:\updates\duplicati.msi"));
            Assert.Throws<IOException>(() => MsiInstaller.StripDrivePrefix(@"\\?\UNC\server\share\duplicati.msi"));
            Assert.Throws<IOException>(() => MsiInstaller.StripDrivePrefix(@"\\server\share\duplicati.msi"));
            Assert.Throws<IOException>(() => MsiInstaller.StripDrivePrefix(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\duplicati.msi"));
        }

        [Test]
        [Platform("Win")]
        public void MsiPackagePathIsResolvedThroughAJunction()
        {
            if (!OperatingSystem.IsWindows())
                return;

            using var tmp = new TempFolder();
            var target = Path.Combine(tmp, "target");
            var other = Path.Combine(tmp, "other");
            var junction = Path.Combine(tmp, "updates");
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(target, "duplicati.msi"), "target");
            File.WriteAllText(Path.Combine(other, "duplicati.msi"), "other");

            var io = new Duplicati.Library.Common.IO.SystemIOWindows();
            io.CreateJunction(junction, target);
            var packagePath = Path.Combine(junction, "duplicati.msi");

            using var hold = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var resolved = MsiInstaller.ResolveLocalPath(hold.SafeFileHandle);

            Directory.Delete(junction);
            io.CreateJunction(junction, other);

            Assert.AreEqual("other", File.ReadAllText(packagePath), "The junction should point to the other folder");
            Assert.AreEqual("target", File.ReadAllText(resolved));
            Assert.Throws<IOException>(() => Directory.Move(target, target + "-moved"), "The folder should be held by the open package");
        }

        private const string PackageTypeId = "linux-x64-gui.zip";

        /// <summary>
        /// The key that signs test manifests; the install folders carry its public half as the OEM key file
        /// </summary>
        private static readonly RSA TestKey = RSA.Create(2048);
        /// <summary>
        /// Parsed public half of <see cref="TestKey"/>
        /// </summary>
        private static readonly RsaPublicKey TestPublicKey = RsaPublicKey.ParseXml(TestKey.ToXmlString(false))!;
        /// <summary>
        /// A key the helper does not trust
        /// </summary>
        private static readonly RSA OtherKey = RSA.Create(2048);

        private const UnixFileMode Mode0755 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        private const UnixFileMode Mode0644 = UnixFileMode.UserRead | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

        /// <summary>
        /// Creates a signed manifest listing the package, in the format the server downloads
        /// </summary>
        private static string CreateSignedManifest(string packagePath, string packageTypeId, string version, RSA key)
        {
            long length;
            string sha256;
            using (var fs = File.OpenRead(packagePath))
            {
                length = fs.Length;
                sha256 = Convert.ToBase64String(SHA256.HashData(fs));
            }

            var info = new UpdateInfo(2, "https://example.com/incompatible", "Test " + version, version, DateTime.UtcNow, "canary", null, null, 2,
                [new PackageEntry(["https://example.com/" + Path.GetFileName(packagePath)], length, "", sha256, packageTypeId)],
                "https://example.com/download");

            using var source = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(info));
            using var target = new MemoryStream();
            JSONSignature.SignAsync(source, target, [new JSONSignature.SignOperation(JSONSignature.RSA_SHA256, key.ToXmlString(false), key.ToXmlString(true))]).Await();
            return Encoding.UTF8.GetString(target.ToArray());
        }

        /// <summary>
        /// Creates an install folder with a package type id and some files
        /// </summary>
        private static string CreateInstallDir(string root, string name, string marker)
        {
            var dir = Path.Combine(root, name);
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            File.WriteAllText(Path.Combine(dir, "package_type_id.txt"), PackageTypeId);
            File.WriteAllText(Path.Combine(dir, TrustedKeys.OemKeyFilename), TestKey.ToXmlString(false));
            File.WriteAllText(Path.Combine(dir, "duplicati-server"), marker);
            File.WriteAllText(Path.Combine(dir, "sub", "lib.dll"), marker);
            return dir;
        }

        /// <summary>
        /// Creates a zip with one top-level folder, like the release builder does
        /// </summary>
        private static string CreateZipPackage(string root, string packageTypeId, string marker)
        {
            var zipPath = Path.Combine(root, "update.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                const string top = "duplicati-2.2.0.100_canary_2026-10-26-linux-x64-gui/";
                AddEntry(zip, top + "package_type_id.txt", packageTypeId, false);
                AddEntry(zip, top + "duplicati-server", marker, true);
                AddEntry(zip, top + "newfile.txt", marker, false);
                AddEntry(zip, top + "sub/lib.dll", marker, false);
            }
            return zipPath;
        }

        private static void AddEntry(ZipArchive zip, string name, string content, bool executable)
        {
            var entry = zip.CreateEntry(name);
            entry.ExternalAttributes = Convert.ToInt32(executable ? "755" : "644", 8) << 16;
            using var s = entry.Open();
            var bytes = Encoding.UTF8.GetBytes(content);
            s.Write(bytes, 0, bytes.Length);
        }

        private static HelperJob MakeZipJob(string installDir, string zipPath, bool portable)
            => MakeJob(installDir, zipPath, PackageTypeId, portable);

        private static HelperJob MakeJob(string installDir, string packagePath, string packageTypeId, bool portable)
        {
            using var fs = File.OpenRead(packagePath);
            return new HelperJob
            {
                PackagePath = packagePath,
                PackageLength = fs.Length,
                PackageSha256 = Convert.ToBase64String(SHA256.HashData(fs)),
                PackageTypeId = packageTypeId,
                SignedManifest = CreateSignedManifest(packagePath, packageTypeId, "2.2.0.100", TestKey),
                InstallDir = installDir + Path.DirectorySeparatorChar,
                TargetVersion = "2.2.0.100",
                CurrentVersion = "2.2.0.99",
                Restart = new HelperRestart { Kind = HelperProtocol.RestartNone },
                ResultFile = Path.Combine(Path.GetDirectoryName(installDir)!, "install-result.json"),
                LogFile = Path.Combine(Path.GetDirectoryName(installDir)!, "helper.log"),
                MarkerFolder = Path.GetDirectoryName(installDir)!,
                PortableMode = portable,
                WaitForExitTimeoutSeconds = 5,
                WaitForStartTimeoutSeconds = 5,
            };
        }

        [Test]
        public void ZipInstallerSwapsTheInstallFolder()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);

            using var log = new Helper::Duplicati.UpdateHelper.HelperLog();
            var installer = new ZipInstaller(log);
            Assert.IsNull(installer.Prepare(job));
            installer.Install(job);

            Assert.AreEqual("new", File.ReadAllText(Path.Combine(installDir, "duplicati-server")));
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(installDir, "sub", "lib.dll")));
            Assert.IsTrue(File.Exists(Path.Combine(installDir, "newfile.txt")));
            Assert.IsFalse(Directory.GetDirectories(tmp).Any(x => Path.GetFileName(x).StartsWith(".duplicati.update-")), "staging folder is removed");
            var oldDir = Directory.GetDirectories(tmp).SingleOrDefault(x => Path.GetFileName(x).StartsWith("duplicati.old-"));
            Assert.IsNotNull(oldDir, "the old folder is kept until the new instance runs");
            CollectionAssert.AreEqual(new[] { oldDir }, installer.CleanupPaths, "the new instance deletes the old folder");
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(oldDir!, "duplicati-server")));

            if (!OperatingSystem.IsWindows())
                Assert.IsTrue(File.GetUnixFileMode(Path.Combine(installDir, "duplicati-server")).HasFlag(UnixFileMode.UserExecute), "execute bit restored from the zip");
        }

        [Test]
        public void ZipInstallerRefusesAPackageForAnotherInstallation()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var zipPath = CreateZipPackage(tmp, "win-x64-gui.zip", "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);

            using var log = new Helper::Duplicati.UpdateHelper.HelperLog();
            var problem = new ZipInstaller(log).Prepare(job);
            Assert.IsNotNull(problem);
            StringAssert.Contains("win-x64-gui.zip", problem ?? "");
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(installDir, "duplicati-server")), "nothing changed");
        }

        [Test]
        public void ZipInstallerKeepsTheDataFolderInPortableMode()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            Directory.CreateDirectory(Path.Combine(installDir, "data"));
            File.WriteAllText(Path.Combine(installDir, "data", "Duplicati-server.sqlite"), "precious");
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: true);

            using var log = new Helper::Duplicati.UpdateHelper.HelperLog();
            var installer = new ZipInstaller(log);
            Assert.IsNull(installer.Prepare(job));
            installer.Install(job);

            Assert.AreEqual("new", File.ReadAllText(Path.Combine(installDir, "duplicati-server")));
            Assert.AreEqual("precious", File.ReadAllText(Path.Combine(installDir, "data", "Duplicati-server.sqlite")));
            Assert.IsFalse(installer.CanRollback, "files were copied in place, there is nothing to swap back");
        }

        [Test]
        public void ZipInstallerRollsBackAfterASwap()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);

            using var log = new Helper::Duplicati.UpdateHelper.HelperLog();
            var installer = new ZipInstaller(log);
            Assert.IsNull(installer.Prepare(job));
            installer.Install(job);
            Assert.IsTrue(installer.CanRollback);
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(installDir, "duplicati-server")));

            installer.Rollback(job);

            Assert.AreEqual("old", File.ReadAllText(Path.Combine(installDir, "duplicati-server")));
            Assert.IsFalse(File.Exists(Path.Combine(installDir, "newfile.txt")));
            Assert.IsFalse(installer.CanRollback);
            var failedDir = Directory.GetDirectories(tmp).SingleOrDefault(x => Path.GetFileName(x).StartsWith("duplicati.failed-"));
            Assert.IsNotNull(failedDir, "the failed install is kept for inspection and listed for cleanup");
            CollectionAssert.AreEqual(new[] { failedDir }, installer.CleanupPaths);
        }

        [Test]
        public void FindPackageRootHandlesBothLayouts()
        {
            using var tmp = new Library.Utility.TempFolder();
            var flat = Path.Combine(tmp, "flat");
            Directory.CreateDirectory(flat);
            File.WriteAllText(Path.Combine(flat, "package_type_id.txt"), PackageTypeId);
            Assert.AreEqual(flat, ZipInstaller.FindPackageRoot(flat));

            var nested = Path.Combine(tmp, "nested");
            var inner = Path.Combine(nested, "duplicati-x");
            Directory.CreateDirectory(inner);
            File.WriteAllText(Path.Combine(inner, "package_type_id.txt"), PackageTypeId);
            Assert.AreEqual(inner, ZipInstaller.FindPackageRoot(nested));

            var empty = Path.Combine(tmp, "empty");
            Directory.CreateDirectory(empty);
            Assert.Throws<InvalidOperationException>(() => ZipInstaller.FindPackageRoot(empty));
        }

        /// <summary>
        /// Plays the server side of the handshake against the helper session running in-process,
        /// then lets the helper perform a zip install with nothing to wait for and nothing to restart.
        /// </summary>
        [Test]
        public void HelperHandshakeAndInstallEndToEnd()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);

            var pipeName = "dup-test-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            const string secret = "s3cret";

            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var log = new Helper::Duplicati.UpdateHelper.HelperLog();
            var session = new Helper::Duplicati.UpdateHelper.HelperSession(log);

            var helperTask = Task.Run(() => session.Handshake(pipeName, secret));

            pipe.WaitForConnectionAsync().Wait(TimeSpan.FromSeconds(30));
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

            var hello = JsonSerializer.Deserialize<HelperMessage>(reader.ReadLine()!)!;
            Assert.AreEqual(UpdateHelperProtocol.TypeHello, hello.Type);
            Assert.AreEqual(secret, hello.Secret);
            Assert.AreEqual(Environment.ProcessId, hello.Pid);

            // Hand over the job as the server would: serialized with the server-side types
            var serverJob = JsonSerializer.Deserialize<UpdateJob>(JsonSerializer.Serialize(job, Helper::Duplicati.UpdateHelper.HelperJsonContext.Default.UpdateJob))!;
            writer.WriteLine(JsonSerializer.Serialize(new HelperMessage { Type = UpdateHelperProtocol.TypeJob, ProtocolVersion = UpdateHelperProtocol.ProtocolVersion, Pid = Environment.ProcessId, Job = serverJob }));

            var ready = JsonSerializer.Deserialize<HelperMessage>(reader.ReadLine()!)!;
            Assert.AreEqual(UpdateHelperProtocol.TypeReady, ready.Type, ready.Reason ?? "");

            writer.WriteLine(JsonSerializer.Serialize(new HelperMessage { Type = UpdateHelperProtocol.TypeGo, ProtocolVersion = UpdateHelperProtocol.ProtocolVersion, Pid = Environment.ProcessId }));

            Assert.IsTrue(helperTask.Wait(TimeSpan.FromSeconds(30)));
            var handshake = helperTask.Result;
            Assert.IsNotNull(handshake, "the helper should have accepted the job");

            var ok = session.Perform(handshake!.Value.Job, handshake.Value.Installer, DateTime.UtcNow);
            Assert.IsTrue(ok);

            Assert.AreEqual("new", File.ReadAllText(Path.Combine(installDir, "duplicati-server")));
            var result = PendingInstallStore.ReadResult(job.ResultFile);
            Assert.IsNotNull(result);
            Assert.IsTrue(result!.Success, result.Error ?? "");
            Assert.AreEqual("2.2.0.100", result.TargetVersion);
        }

        /// <summary>
        /// Drives a published helper executable through the real launcher: stdin secret, pipe handshake,
        /// pending record, zip install, result file. Needs the helper published as a single file, pointed
        /// to by the DUPLICATI_UPDATE_HELPER_EXE environment variable; skipped otherwise.
        /// </summary>
        [Test]
        public void PublishedHelperProcessEndToEnd()
        {
            var helperExe = Environment.GetEnvironmentVariable("DUPLICATI_UPDATE_HELPER_EXE");
            if (string.IsNullOrWhiteSpace(helperExe) || !File.Exists(helperExe))
                Assert.Ignore("Set DUPLICATI_UPDATE_HELPER_EXE to a published update helper to run this test");

            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var updatesFolder = PendingInstallStore.GetUpdatesFolder(tmp);
            Directory.CreateDirectory(updatesFolder);
            // The package lives in the updates folder, where the server downloads it; completion only deletes it there
            var zipPath = CreateZipPackage(updatesFolder, PackageTypeId, "new");
            var host = MakeHost(SupervisorKind.None, true, null, null) with { ProcessPath = "" };

            long length;
            string sha256;
            using (var fs = File.OpenRead(zipPath))
            {
                length = fs.Length;
                sha256 = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(fs));
            }

            var messages = new List<string>();
            var request = new UpdateLaunchRequest(
                PackagePath: zipPath,
                PackageLength: length,
                PackageSha256: sha256,
                PackageTypeId: PackageTypeId,
                SignedManifest: CreateSignedManifest(zipPath, PackageTypeId, "2.2.0.100", TestKey),
                TargetVersion: "2.2.0.100",
                CurrentVersion: "2.2.0.99",
                Host: host,
                InstallDir: installDir,
                HelperSourcePath: helperExe,
                WaitPids: [],
                TerminatePids: [],
                UpdatesFolder: updatesFolder,
                MsiProperties: new Dictionary<string, string>(),
                PortableMode: false,
                FinalCheck: () => null,
                RestartOnly: false);

            var launched = UpdateHelperLauncher.LaunchAsync(request, messages.Add, CancellationToken.None).Await();
            Assert.Greater(launched.HelperPid, 0);
            Assert.IsNotNull(PendingInstallStore.Read(updatesFolder));

            // Nothing to wait for and nothing to restart, so the helper installs and exits on its own
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (DateTime.UtcNow < deadline && !File.Exists(launched.Record.ResultFile))
                Thread.Sleep(200);

            var result = PendingInstallStore.ReadResult(launched.Record.ResultFile);
            Assert.IsNotNull(result, "the helper wrote no result; messages: " + string.Join("; ", messages));
            Assert.IsTrue(result!.Success, result.Error ?? "");
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(installDir, "duplicati-server")));

            var completed = UpdateInstallCompletion.CompleteAsync(updatesFolder, launched.Record, "2.2.0.100", messages.Add, CancellationToken.None).Await();
            Assert.IsTrue(completed.Success, completed.Error ?? "");
            Assert.IsNull(PendingInstallStore.Read(updatesFolder), "the record is removed after completion");
            Assert.IsFalse(Directory.Exists(launched.Record.HelperDirectory), "the helper folder is removed after a successful install");
            Assert.IsFalse(File.Exists(zipPath), "the package is removed after completion");
            Assert.IsFalse(Directory.GetDirectories(tmp).Any(x => Path.GetFileName(x).StartsWith("duplicati.old-")), "the old folder is removed through the cleanup list");
        }

        /// <summary>
        /// Drives the handshake with a job the helper should refuse and returns the abort reason
        /// </summary>
        private static string AbortReasonFor(HelperJob job)
        {
            var pipeName = "dup-test-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var log = new HelperLog();
            var session = new HelperSession(log);
            var helperTask = Task.Run(() => session.Handshake(pipeName, "x"));

            pipe.WaitForConnectionAsync().Wait(TimeSpan.FromSeconds(30));
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            reader.ReadLine();

            var serverJob = JsonSerializer.Deserialize<UpdateJob>(JsonSerializer.Serialize(job, HelperJsonContext.Default.UpdateJob))!;
            writer.WriteLine(JsonSerializer.Serialize(new HelperMessage { Type = UpdateHelperProtocol.TypeJob, ProtocolVersion = UpdateHelperProtocol.ProtocolVersion, Pid = Environment.ProcessId, Job = serverJob }));

            var reply = JsonSerializer.Deserialize<HelperMessage>(reader.ReadLine()!)!;
            Assert.AreEqual(UpdateHelperProtocol.TypeAbort, reply.Type, reply.Reason ?? "");
            Assert.IsTrue(helperTask.Wait(TimeSpan.FromSeconds(30)));
            Assert.IsNull(helperTask.Result);
            return reply.Reason ?? "";
        }

        /// <summary>
        /// Creates a restart job; there is no package
        /// </summary>
        private static HelperJob MakeRestartJob(string root, HelperRestart restart)
            => new HelperJob
            {
                InstallDir = root + Path.DirectorySeparatorChar,
                TargetVersion = "2.2.0.99",
                CurrentVersion = "2.2.0.99",
                Restart = restart,
                RestartOnly = true,
                ResultFile = Path.Combine(root, "restart-result.json"),
                MarkerFolder = root,
                WaitForStartTimeoutSeconds = 30,
            };

        /// <summary>
        /// Drives the handshake with a job the helper should accept, and returns what the helper will perform
        /// </summary>
        private static (HelperJob Job, IInstaller Installer) AcceptedJobFor(HelperJob job)
        {
            var pipeName = "dup-test-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var log = new HelperLog();
            var session = new HelperSession(log);
            var helperTask = Task.Run(() => session.Handshake(pipeName, "x"));

            pipe.WaitForConnectionAsync().Wait(TimeSpan.FromSeconds(30));
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            reader.ReadLine();

            var serverJob = JsonSerializer.Deserialize<UpdateJob>(JsonSerializer.Serialize(job, HelperJsonContext.Default.UpdateJob))!;
            writer.WriteLine(JsonSerializer.Serialize(new HelperMessage { Type = UpdateHelperProtocol.TypeJob, ProtocolVersion = UpdateHelperProtocol.ProtocolVersion, Pid = Environment.ProcessId, Job = serverJob }));

            var reply = JsonSerializer.Deserialize<HelperMessage>(reader.ReadLine()!)!;
            Assert.AreEqual(UpdateHelperProtocol.TypeReady, reply.Type, reply.Reason ?? "");
            writer.WriteLine(JsonSerializer.Serialize(new HelperMessage { Type = UpdateHelperProtocol.TypeGo, ProtocolVersion = UpdateHelperProtocol.ProtocolVersion, Pid = Environment.ProcessId }));

            Assert.IsTrue(helperTask.Wait(TimeSpan.FromSeconds(30)));
            Assert.IsNotNull(helperTask.Result, "the helper should have accepted the job");
            return helperTask.Result!.Value;
        }

        [Test]
        public void HelperAcceptsARestartJobWithoutAPackage()
        {
            using var tmp = new Library.Utility.TempFolder();
            var job = MakeRestartJob(tmp, new HelperRestart { Kind = HelperProtocol.RestartSpawn, Executable = "/opt/duplicati/duplicati-server" });

            var accepted = AcceptedJobFor(job);
            Assert.IsTrue(accepted.Job.RestartOnly);
            Assert.IsInstanceOf<RestartOnlyInstaller>(accepted.Installer, "a restart must not get a package installer");
        }

        [Test]
        public void HelperRefusesARestartJobWithNothingToStart()
        {
            using var tmp = new Library.Utility.TempFolder();
            var reason = AbortReasonFor(MakeRestartJob(tmp, new HelperRestart { Kind = HelperProtocol.RestartNone }));
            StringAssert.Contains("how to start", reason);
        }

        /// <summary>
        /// Performs a restart whose new instance exits with an error: the helper reports the failed start,
        /// and nothing in the install folder is touched
        /// </summary>
        [Test]
        public void HelperRestartReportsAFailedStartWithoutInstalling()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var (exe, args) = OperatingSystem.IsWindows()
                ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), new[] { "/c", "exit 3" })
                : ("/bin/sh", new[] { "-c", "exit 3" });
            var job = MakeRestartJob(tmp, new HelperRestart { Kind = HelperProtocol.RestartSpawn, Executable = exe, Arguments = args });

            using var log = new HelperLog();
            var ok = new HelperSession(log).Perform(job, new RestartOnlyInstaller(), DateTime.UtcNow);

            Assert.IsFalse(ok);
            var result = PendingInstallStore.ReadResult(job.ResultFile);
            Assert.IsNotNull(result);
            Assert.AreEqual("start", result!.Stage);
            StringAssert.Contains("exited with code 3", result.Error ?? "");
            Assert.IsFalse(result.RolledBack);
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(installDir, "duplicati-server")));
        }

        [Test]
        public void RestartJobCarriesNoPackageAndKeepsTheTrayIcon()
        {
            var host = MakeHost(SupervisorKind.WindowsService, false, null, null);
            var request = UpdateLaunchRequest.ForRestart("2.2.0.99", "win-x64-gui.msi", host, "C:\\Program Files\\Duplicati 2", "helper.exe", "C:\\data\\updates", false, () => null);
            var job = UpdateHelperLauncher.CreateJob(request, "C:\\data\\updates\\helper-1");

            Assert.IsTrue(job.RestartOnly);
            Assert.AreEqual("", job.PackagePath);
            Assert.AreEqual("", job.SignedManifest);
            Assert.AreEqual("2.2.0.99", job.TargetVersion);
            Assert.AreEqual(job.CurrentVersion, job.TargetVersion);
            // An MSI install closes the tray icon in service mode; a restart replaces no files
            Assert.IsEmpty(job.TerminateProcessNames);
            Assert.AreEqual(HelperProtocol.RestartWindowsService, job.Restart.Kind);
            Assert.AreEqual("Duplicati", job.Restart.WindowsServiceName);
            CollectionAssert.AreEqual(new[] { Environment.ProcessId }, job.WaitPids);
        }

        [Test]
        public void PendingRestartRecordRoundTrips()
        {
            using var tmp = new Library.Utility.TempFolder();
            PendingInstallStore.Write(tmp, new PendingInstallRecord { TargetVersion = "2.2.0.99", PreviousVersion = "2.2.0.99", RestartOnly = true });
            var read = PendingInstallStore.Read(tmp);
            Assert.IsNotNull(read);
            Assert.IsTrue(read!.RestartOnly);
        }

        [Test]
        public void HelperAbortsWhenTheJobHashDiffersFromTheManifest()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);
            job.PackageSha256 = Convert.ToBase64String(new byte[32]);

            StringAssert.Contains("signed manifest", AbortReasonFor(job));
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(installDir, "duplicati-server")), "nothing changed");
        }

        [Test]
        public void HelperAbortsWhenThePackageChangedAfterSigning()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);

            // Flip the last byte, keeping the length
            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.ReadWrite))
            {
                fs.Seek(-1, SeekOrigin.End);
                var b = fs.ReadByte();
                fs.Seek(-1, SeekOrigin.End);
                fs.WriteByte((byte)(b ^ 0xff));
            }

            StringAssert.Contains("SHA256", AbortReasonFor(job));
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(installDir, "duplicati-server")), "nothing changed");
        }

        [Test]
        public void HelperAbortsWhenTheManifestIsSignedByAnUnknownKey()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);
            job.SignedManifest = CreateSignedManifest(zipPath, PackageTypeId, "2.2.0.100", OtherKey);

            StringAssert.Contains("trusted key", AbortReasonFor(job));
        }

        [Test]
        public void HelperAbortsWhenTheManifestIsForAnotherVersion()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);
            job.SignedManifest = CreateSignedManifest(zipPath, PackageTypeId, "2.2.0.101", TestKey);

            StringAssert.Contains("version", AbortReasonFor(job));
        }

        [Test]
        public void HelperAbortsWithoutASignedManifest()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateInstallDir(tmp, "duplicati", "old");
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);
            job.SignedManifest = "";

            StringAssert.Contains("manifest", AbortReasonFor(job));
        }

        [Test]
        public void SignedManifestVerifierAgreesWithTheServerLibrary()
        {
            using var tmp = new Library.Utility.TempFolder();
            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var text = CreateSignedManifest(zipPath, PackageTypeId, "2.2.0.100", TestKey);
            var keys = TrustedKeys.Parse(TestKey.ToXmlString(false));

            var info = SignedManifest.Verify(text, keys);
            Assert.AreEqual("2.2.0.100", info.Version);
            Assert.AreEqual(PackageTypeId, info.Packages![0].PackageTypeId);
            Assert.AreEqual(new FileInfo(zipPath).Length, info.Packages[0].Length);

            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(text)))
                Assert.IsTrue(JSONSignature.VerifyAtLeastOne(ms, [new JSONSignature.VerifyOperation(JSONSignature.RSA_SHA256, TestKey.ToXmlString(false))]), "the server library verifies the same text");

            var tampered = text.Replace("2.2.0.100", "2.2.0.101");
            NUnit.Framework.Assert.Throws<CryptographicException>(() => SignedManifest.Verify(tampered, keys));
            NUnit.Framework.Assert.Throws<CryptographicException>(() => SignedManifest.Verify(text, TrustedKeys.Parse(OtherKey.ToXmlString(false))));
            NUnit.Framework.Assert.Throws<CryptographicException>(() => SignedManifest.Verify("{\"Version\":\"2.2.0.100\"}", keys));

            // Two keys can sign; one trusted key is enough
            using var bothSource = new MemoryStream(Encoding.UTF8.GetBytes("{\"Version\":\"9\",\"Packages\":[]}"));
            using var bothTarget = new MemoryStream();
            JSONSignature.SignAsync(bothSource, bothTarget, [
                new JSONSignature.SignOperation(JSONSignature.RSA_SHA256, OtherKey.ToXmlString(false), OtherKey.ToXmlString(true)),
                new JSONSignature.SignOperation(JSONSignature.RSA_SHA256, TestKey.ToXmlString(false), TestKey.ToXmlString(true))]).Await();
            Assert.AreEqual("9", SignedManifest.Verify(Encoding.UTF8.GetString(bothTarget.ToArray()), keys).Version);
        }

        private static string CreateSafeOemDir(string root, string name = "install")
        {
            var dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir);
            var oemPath = Path.Combine(dir, TrustedKeys.OemKeyFilename);
            File.WriteAllText(oemPath, TestKey.ToXmlString(false));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir, Mode0755);
                File.SetUnixFileMode(oemPath, Mode0644);
            }
            return dir;
        }

        private static (string Log, InvalidOperationException Error) ExpectRejectedOemLoad(Func<HelperLog, IReadOnlyList<RsaPublicKey>> load)
        {
            using var logDir = new Library.Utility.TempFolder();
            var logPath = Path.Combine(logDir, "helper.log");
            InvalidOperationException? caught = null;
            using (var capture = new HelperLog())
            {
                capture.Redirect(logPath);
                caught = NUnit.Framework.Assert.Throws<InvalidOperationException>(() => load(capture));
            }
            Assert.IsNotNull(caught);
            return (File.ReadAllText(logPath), caught!);
        }

        [Test]
        public void HelperCarriesTheBuiltInSigningKeys()
        {
            using var tmp = new Library.Utility.TempFolder();
            using var log = new HelperLog();

            var builtIn = TrustedKeys.Load(log, tmp);
            Assert.IsNotEmpty(builtIn, "the embedded key resource is present in the helper");

            var serverKeys = AutoUpdateSettings.SignKeys.Select(k => RsaPublicKey.ParseXml(k.ToXmlString(false))!).ToList();
            Assert.IsNotEmpty(serverKeys);
            foreach (var k in serverKeys)
                Assert.IsTrue(builtIn.Any(b => b.Matches(k)), "the helper trusts every key the server trusts");

            // An OEM key file in a valid install folder replaces the built-in keys
            var installDir = CreateSafeOemDir(tmp);
            var oem = TrustedKeys.Load(log, installDir);
            Assert.AreEqual(1, oem.Count);
            Assert.IsTrue(oem[0].Matches(TestPublicKey));
        }

        [Test]
        public void InvalidOrDirectoryOemKeyFileFailsExplicitly()
        {
            using var tmp = new Library.Utility.TempFolder();
            var emptyDir = Path.Combine(tmp, "empty-key");
            Directory.CreateDirectory(emptyDir);
            var emptyKeyPath = Path.Combine(emptyDir, TrustedKeys.OemKeyFilename);
            File.WriteAllText(emptyKeyPath, "not-a-valid-key");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(emptyDir, Mode0755);
                File.SetUnixFileMode(emptyKeyPath, Mode0644);
            }

            var (emptyLog, emptyErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, emptyDir));
            StringAssert.Contains("does not contain any valid public keys", emptyErr.Message);
            StringAssert.Contains("does not contain any valid public keys", emptyLog);

            var dirAsKey = Path.Combine(tmp, "dir-as-key");
            Directory.CreateDirectory(Path.Combine(dirAsKey, TrustedKeys.OemKeyFilename));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(dirAsKey, Mode0755);

            var (dirLog, dirErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, dirAsKey));
            StringAssert.Contains(TrustedKeys.OemKeyFilename, dirErr.Message);
            StringAssert.Contains(dirErr.Message, dirLog);
            if (!OperatingSystem.IsWindows())
                StringAssert.Contains("not a regular file", dirErr.Message);
        }

        [Test]
        [NonParallelizable]
        public void OemKeyWithNonFullyQualifiedInstallDirFailsExplicitly()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateSafeOemDir(tmp);
            var previousDir = Environment.CurrentDirectory;
            Environment.CurrentDirectory = Path.GetDirectoryName(installDir)!;
            try
            {
                var (capturedLog, error) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, Path.GetFileName(installDir)));
                StringAssert.Contains("not fully qualified", error.Message);
                StringAssert.Contains("not fully qualified", capturedLog);

                if (OperatingSystem.IsWindows())
                {
                    var driveRelative = Path.DirectorySeparatorChar + Path.GetFileName(installDir);
                    var (rootedLog, rootedErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, driveRelative));
                    StringAssert.Contains("not fully qualified", rootedErr.Message);
                    StringAssert.Contains("not fully qualified", rootedLog);
                }
            }
            finally
            {
                Environment.CurrentDirectory = previousDir;
            }
        }

        [Test]
        public void OemKeyInSymlinkOrJunctionInstallDirIsLoadedFromTheResolvedFolder()
        {
            using var tmp = new Library.Utility.TempFolder();
            var targetDir = CreateSafeOemDir(tmp, "real-install");
            var emptyTargetDir = Path.Combine(tmp, "empty-install");
            Directory.CreateDirectory(emptyTargetDir);

            var linkDir = Path.Combine(tmp, "linked-install");
            var emptyLinkDir = Path.Combine(tmp, "linked-empty");
            if (OperatingSystem.IsWindows())
            {
                new SystemIOWindows().CreateJunction(linkDir, targetDir);
                new SystemIOWindows().CreateJunction(emptyLinkDir, emptyTargetDir);
            }
            else
            {
                Directory.CreateSymbolicLink(linkDir, targetDir);
                Directory.CreateSymbolicLink(emptyLinkDir, emptyTargetDir);
            }

            try
            {
                // Without an OEM key file, a symlinked install folder still loads the built-in keys
                using var log = new HelperLog();
                var builtInViaLink = TrustedKeys.Load(log, emptyLinkDir);
                Assert.IsNotEmpty(builtInViaLink);
                Assert.IsFalse(builtInViaLink.Any(k => k.Matches(TestPublicKey)));

                // With an OEM key file present, the link is followed, with and without a trailing separator
                foreach (var dir in new[] { linkDir, linkDir + Path.DirectorySeparatorChar })
                {
                    var viaLink = TrustedKeys.Load(log, dir);
                    Assert.AreEqual(1, viaLink.Count);
                    Assert.IsTrue(viaLink[0].Matches(TestPublicKey));
                }

                // The checks apply to the folder the link resolves to
                if (!OperatingSystem.IsWindows())
                {
                    if (!ProcessInfo.IsPrivileged())
                    {
                        var (_, ownerErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, linkDir, "linux-x64-gui.deb"));
                        StringAssert.Contains("root (uid 0) ownership is required", ownerErr.Message);
                    }

                    File.SetUnixFileMode(targetDir, Mode0755 | UnixFileMode.OtherWrite);
                    var (_, modeErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, linkDir));
                    StringAssert.Contains("insecure write permissions", modeErr.Message);
                }
            }
            finally
            {
                if (OperatingSystem.IsWindows())
                {
                    if (Directory.Exists(linkDir))
                        Directory.Delete(linkDir, recursive: false);
                    if (Directory.Exists(emptyLinkDir))
                        Directory.Delete(emptyLinkDir, recursive: false);
                }
            }
        }

        [Test]
        public void SymlinkOrDanglingOemKeyFileFailsExplicitly()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = Path.Combine(tmp, "install");
            Directory.CreateDirectory(installDir);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(installDir, Mode0755);

            var targetKey = Path.Combine(tmp, "external-key.txt");
            File.WriteAllText(targetKey, TestKey.ToXmlString(false));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(targetKey, Mode0644);

            var oemLink = Path.Combine(installDir, TrustedKeys.OemKeyFilename);
            try
            {
                File.CreateSymbolicLink(oemLink, targetKey);
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
            {
                Assert.Ignore($"Creating file symlinks on Windows requires elevated privileges or Developer Mode: {ex.Message}");
            }

            var (_, symlinkErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, installDir));
            StringAssert.Contains("symbolic link", symlinkErr.Message);

            // Even a dangling symlink must fail explicitly rather than falling back to built-in keys
            File.Delete(targetKey);
            var (_, danglingErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, installDir));
            StringAssert.Contains("symbolic link", danglingErr.Message);
        }

        [Test]
        public void PackageVerifierAbortsWithExplicitMessageWhenOemKeyIsRejected()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateSafeOemDir(tmp);
            File.WriteAllText(Path.Combine(installDir, TrustedKeys.OemKeyFilename), "not-a-valid-key");

            var zipPath = CreateZipPackage(tmp, PackageTypeId, "new");
            var job = MakeZipJob(installDir, zipPath, portable: false);

            using var log = new HelperLog();
            var problem = PackageVerifier.Verify(log, job);
            Assert.IsNotNull(problem);
            StringAssert.Contains("does not contain any valid public keys", problem!);
            StringAssert.Contains("does not contain any valid public keys", AbortReasonFor(job));
        }

        [Test]
        public void OemKeyInLongInstallPathIsLoaded()
        {
            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateSafeOemDir(tmp, Path.Combine(new string('a', 150), new string('b', 150)));
            Assert.IsTrue(installDir.Length > 260);

            using var log = new HelperLog();
            var keys = TrustedKeys.Load(log, installDir);
            Assert.AreEqual(1, keys.Count);
            Assert.IsTrue(keys[0].Matches(TestPublicKey));
        }

        [Test]
        public void LongWindowsPathsGetTheExtendedPrefix()
        {
            var tail = new string('a', 260);
            Assert.AreEqual(@"C:\Duplicati", TrustedKeys.ToWindowsApiPath(@"C:\Duplicati"));
            Assert.AreEqual(@"\\?\C:\" + tail, TrustedKeys.ToWindowsApiPath(@"C:\" + tail));
            Assert.AreEqual(@"\\?\UNC\server\share\" + tail, TrustedKeys.ToWindowsApiPath(@"\\server\share\" + tail));
            Assert.AreEqual(@"\\?\C:\" + tail, TrustedKeys.ToWindowsApiPath(@"\\?\C:\" + tail));
        }

        [Test]
        public void IsSystemPackageTypeMatchesUnixRootFormats()
        {
            Assert.IsTrue(TrustedKeys.IsSystemPackageType("linux-x64-gui.deb"));
            Assert.IsTrue(TrustedKeys.IsSystemPackageType("linux-x64-gui.RPM"));
            Assert.IsTrue(TrustedKeys.IsSystemPackageType("osx-arm64-gui.pkg"));
            Assert.IsFalse(TrustedKeys.IsSystemPackageType("linux-x64-gui.zip"));
            Assert.IsFalse(TrustedKeys.IsSystemPackageType("osx-arm64-gui.dmg"));
            Assert.IsFalse(TrustedKeys.IsSystemPackageType("linux-x64-gui.appimage"));
            Assert.IsFalse(TrustedKeys.IsSystemPackageType("win-x64-gui.msi"));
            Assert.IsFalse(TrustedKeys.IsSystemPackageType("linux-x64-gui.qpkg"));
            Assert.IsFalse(TrustedKeys.IsSystemPackageType(null));
            Assert.IsFalse(TrustedKeys.IsSystemPackageType(""));
        }

        [Test]
        public void IsTrustedUnixOwnerEnforcesRootWhenRequired()
        {
            Assert.IsTrue(TrustedKeys.IsTrustedUnixOwner(ownerUid: 0, currentUid: 0, requireRoot: true));
            Assert.IsTrue(TrustedKeys.IsTrustedUnixOwner(ownerUid: 0, currentUid: 1000, requireRoot: true));
            Assert.IsTrue(TrustedKeys.IsTrustedUnixOwner(ownerUid: 0, currentUid: 1000, requireRoot: false));
            Assert.IsTrue(TrustedKeys.IsTrustedUnixOwner(ownerUid: 1000, currentUid: 1000, requireRoot: false));
            Assert.IsFalse(TrustedKeys.IsTrustedUnixOwner(ownerUid: 1000, currentUid: 1000, requireRoot: true));
            Assert.IsFalse(TrustedKeys.IsTrustedUnixOwner(ownerUid: 1000, currentUid: 0, requireRoot: true));
            Assert.IsFalse(TrustedKeys.IsTrustedUnixOwner(ownerUid: 1001, currentUid: 1000, requireRoot: false));
            Assert.IsFalse(TrustedKeys.IsTrustedUnixOwner(ownerUid: 1001, currentUid: 1000, requireRoot: true));
            Assert.IsFalse(TrustedKeys.IsTrustedUnixOwner(ownerUid: -1, currentUid: 1000, requireRoot: false));
            Assert.IsFalse(TrustedKeys.IsTrustedUnixOwner(ownerUid: 1000, currentUid: -1, requireRoot: false));
            Assert.IsFalse(TrustedKeys.IsTrustedUnixOwner(ownerUid: -1, currentUid: -1, requireRoot: false));
        }

        [Test]
        public void GetUnixFileOwnerIdReadsOwnerWithoutFollowingSymlinks()
        {
            if (OperatingSystem.IsWindows())
                Assert.Ignore("Unix file ownership checks apply on Linux and macOS only");

            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateSafeOemDir(tmp);
            var oemPath = Path.Combine(installDir, TrustedKeys.OemKeyFilename);

            Assert.AreEqual(0, TrustedKeys.GetUnixFileOwnerId("/"));
            Assert.AreEqual(ProcessInfo.UnixUserId(), TrustedKeys.GetUnixFileOwnerId(installDir));
            Assert.AreEqual(ProcessInfo.UnixUserId(), TrustedKeys.GetUnixFileOwnerId(oemPath));
            Assert.IsNull(TrustedKeys.GetUnixFileOwnerId(Path.Combine(installDir, "missing")));

            if (!ProcessInfo.IsPrivileged())
            {
                var rootLink = Path.Combine(tmp, "root-link");
                Directory.CreateSymbolicLink(rootLink, "/");
                try
                {
                    Assert.AreEqual(ProcessInfo.UnixUserId(), TrustedKeys.GetUnixFileOwnerId(rootLink));
                    Assert.AreEqual(ProcessInfo.UnixUserId(), TrustedKeys.GetUnixFileOwnerId(rootLink + Path.DirectorySeparatorChar));
                }
                finally
                {
                    File.Delete(rootLink);
                }
            }
        }

        [Test]
        public void OemKeyUnixPermissionsAndOwnershipAreEnforced()
        {
            if (OperatingSystem.IsWindows())
            {
                Assert.Ignore("Unix permission and owner checks apply on Linux and macOS only");
                return;
            }

            using var tmp = new Library.Utility.TempFolder();
            var installDir = CreateSafeOemDir(tmp);
            var oemPath = Path.Combine(installDir, TrustedKeys.OemKeyFilename);
            using var log = new HelperLog();

            // System packages (.deb/.rpm/.pkg) require root ownership on Unix even with safe 0755/0644 permissions
            if (!ProcessInfo.IsPrivileged())
            {
                var (nonRootLog, nonRootErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, installDir, "linux-x64-gui.deb"));
                StringAssert.Contains("root", nonRootErr.Message);
                StringAssert.Contains("root", nonRootLog);

                var userOwnedPortable = TrustedKeys.Load(log, installDir, "linux-x64-gui.zip");
                Assert.AreEqual(1, userOwnedPortable.Count);
                Assert.IsTrue(userOwnedPortable[0].Matches(TestPublicKey));
            }

            // World-writable OEM key is always rejected
            File.SetUnixFileMode(oemPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite);
            var (otherWritableLog, otherWritableErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, installDir));
            StringAssert.Contains("insecure write permissions", otherWritableErr.Message);
            StringAssert.Contains("insecure write permissions", otherWritableLog);

            // Group-writable OEM key is rejected for system packages by permissions (not masked by owner checks),
            // while still allowed for non-system user installs (umask 0002)
            File.SetUnixFileMode(oemPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
            var (groupWritableLog, groupWritableErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, installDir, "linux-x64-gui.deb"));
            StringAssert.Contains("insecure write permissions", groupWritableErr.Message);
            StringAssert.Contains("insecure write permissions", groupWritableLog);

            if (!ProcessInfo.IsPrivileged())
            {
                var groupWritablePortable = TrustedKeys.Load(log, installDir, "linux-x64-gui.zip");
                Assert.AreEqual(1, groupWritablePortable.Count);
                Assert.IsTrue(groupWritablePortable[0].Matches(TestPublicKey));
            }

            // World-writable install folder itself must also be rejected even when oem-update-key.txt has safe mode
            File.SetUnixFileMode(oemPath, Mode0644);
            File.SetUnixFileMode(installDir, Mode0755 | UnixFileMode.OtherWrite);
            var (_, dirWritableErr) = ExpectRejectedOemLoad(l => TrustedKeys.Load(l, installDir));
            StringAssert.Contains("insecure write permissions", dirWritableErr.Message);
        }

        [Test]
        public void CleanupOnlyDeletesPathsNearTheInstallation()
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "dup-cleanup-test"));
            var updates = Path.Combine(root, "data", "updates");
            var record = new PendingInstallRecord
            {
                InstallDir = Path.Combine(root, "opt", "duplicati") + Path.DirectorySeparatorChar,
                AppImagePath = Path.Combine(root, "apps", "Duplicati.AppImage"),
            };

            Assert.IsTrue(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "opt", "duplicati.old-abcd1234"), record, updates));
            Assert.IsTrue(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "opt", "duplicati.failed-abcd1234"), record, updates));
            Assert.IsTrue(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "opt", "duplicati", "Duplicati.dll.old-abcd1234"), record, updates));
            Assert.IsTrue(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "apps", "Duplicati.AppImage.old-abcd1234"), record, updates));
            Assert.IsTrue(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(updates, "helper-abcd1234"), record, updates));

            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "opt", "duplicati"), record, updates), "the install folder itself");
            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "opt"), record, updates));
            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "opt", "other.old-abcd1234"), record, updates));
            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "apps", "Duplicati.AppImage"), record, updates));
            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "data"), record, updates));
            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "home", "user", ".ssh"), record, updates));
            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath("", record, updates));

            // A macOS bundle: the install folder is Name.app/Contents/MacOS and the leftover is next to the bundle
            var bundleRecord = new PendingInstallRecord { InstallDir = Path.Combine(root, "Applications", "Duplicati.app", "Contents", "MacOS") + Path.DirectorySeparatorChar };
            Assert.IsTrue(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "Applications", "Duplicati.app.old-abcd1234"), bundleRecord, updates));
            Assert.IsTrue(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "Applications", "Duplicati.app.failed-abcd1234"), bundleRecord, updates));
            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "Applications", "Other.app.old-abcd1234"), bundleRecord, updates));
            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "Applications.old-abcd1234"), bundleRecord, updates));
            Assert.IsFalse(UpdateInstallCompletion.IsAllowedCleanupPath(Path.Combine(root, "Applications", "Duplicati.app"), bundleRecord, updates));
        }

        private static void SendStarted(string pipeName, int pid)
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect(10000);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            writer.WriteLine(JsonSerializer.Serialize(new HelperMessage { Type = UpdateHelperProtocol.TypeStarted, ProtocolVersion = UpdateHelperProtocol.ProtocolVersion, Pid = pid, Version = "x" }));
        }

        [Test]
        public void StartedReportsFromUnrelatedProcessesAreIgnored()
        {
            using var tmp = new Library.Utility.TempFolder();
            using var log = new HelperLog();
            using var listener = new StartedListener(log, tmp);
            listener.AcceptPid = pid => pid == 4242;

            SendStarted(listener.PipeName, 1);
            Assert.IsFalse(listener.Wait(TimeSpan.FromSeconds(2), () => false), "an unrelated report over the pipe is ignored");

            var marker = Path.Combine(tmp, UpdateHelperProtocol.StartedMarkerPrefix + Environment.ProcessId + ".json");
            File.WriteAllText(marker, JsonSerializer.Serialize(new HelperMessage { Type = UpdateHelperProtocol.TypeStarted, Pid = 7 }));
            Assert.IsFalse(listener.Wait(TimeSpan.FromSeconds(2), () => false), "an unrelated marker is ignored");
            Assert.IsFalse(File.Exists(marker), "the rejected marker is removed");

            SendStarted(listener.PipeName, 4242);
            Assert.IsTrue(listener.Wait(TimeSpan.FromSeconds(10), () => false), "the listener still accepts the related report");
        }

        [Test]
        public void ParentProcessIdsAreResolvedForAnyPid()
        {
            var parent = ProcessInfo.GetParentProcessId();
            Assert.Greater(parent, 0);
            Assert.AreEqual(parent, ProcessInfo.GetParentProcessId(Environment.ProcessId));

            Assert.AreEqual(true, ProcessControl.IsDescendantOf(Environment.ProcessId, Environment.ProcessId));
            Assert.AreEqual(true, ProcessControl.IsDescendantOf(Environment.ProcessId, parent));
            // The parent is not below this process; on Windows the tree may not resolve, which reads as null
            Assert.AreNotEqual(true, ProcessControl.IsDescendantOf(parent, Environment.ProcessId));
        }

        private const string DmgPackageTypeId = "osx-arm64-gui.dmg";

        /// <summary>
        /// Creates a minimal application bundle with a package type id and a marker file
        /// </summary>
        private static string CreateAppBundle(string root, string name, string marker, string packageTypeId)
        {
            var app = Path.Combine(root, name);
            var macos = Path.Combine(app, "Contents", "MacOS");
            Directory.CreateDirectory(macos);
            File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), "<plist version=\"1.0\"><dict/></plist>");
            File.WriteAllText(Path.Combine(macos, "package_type_id.txt"), packageTypeId);
            File.WriteAllText(Path.Combine(macos, "duplicati"), marker);
            File.WriteAllText(Path.Combine(macos, TrustedKeys.OemKeyFilename), TestKey.ToXmlString(false));
            return app;
        }

        /// <summary>
        /// Creates a disk image holding an application bundle, like the release builder does
        /// </summary>
        private static string CreateDmg(string root, string marker, string packageTypeId)
        {
            var src = Path.Combine(root, "dmg-src");
            Directory.CreateDirectory(src);
            CreateAppBundle(src, "Duplicati.app", marker, packageTypeId);

            var created = Path.Combine(root, "created.dmg");
            var dmg = Path.Combine(root, "update.dmg");

            // Creating an image fails now and then on a busy machine ("Resource busy"), so it is
            // tried a few times. The messages are kept, as hdiutil gives no reason with -quiet.
            const int attempts = 5;
            for (var attempt = 1; ; attempt++)
            {
                var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/hdiutil") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in new[] { "create", "-srcfolder", src, "-volname", "Duplicati Test", "-format", "UDZO", created })
                    psi.ArgumentList.Add(a);
                using var p = System.Diagnostics.Process.Start(psi)!;
                var stdout = p.StandardOutput.ReadToEndAsync();
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode == 0)
                    break;

                var message = $"hdiutil create failed with exit code {p.ExitCode}: {err} {stdout.Result}";
                Assert.Less(attempt, attempts, message);
                TestContext.Progress.WriteLine($"Attempt {attempt}: {message}");
                File.Delete(created);
                Thread.Sleep(TimeSpan.FromSeconds(2 * attempt));
            }

            // The diskimages-helper that hdiutil starts can keep the image open with a lock for
            // minutes after hdiutil has exited. .NET takes a shared lock to read a file, so opening
            // the image then fails with "being used by another process". A copy is a new file
            // without the lock, and cp reads the image without taking a lock
            var cp = new System.Diagnostics.ProcessStartInfo("/bin/cp") { UseShellExecute = false, RedirectStandardError = true };
            cp.ArgumentList.Add(created);
            cp.ArgumentList.Add(dmg);
            using (var p = System.Diagnostics.Process.Start(cp)!)
            {
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                Assert.AreEqual(0, p.ExitCode, "cp failed: " + err);
            }

            return dmg;
        }

        /// <summary>
        /// Creates an executable script in a folder
        /// </summary>
        private static void CreateExecutable(string folder, string name, string body)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        [Test]
        public void SystemFoldersAreSearchedBeforeThePath()
        {
            if (OperatingSystem.IsWindows())
                Assert.Ignore("Uses the Unix system folders");

            using var tempFolder = new TempFolder();
            string tmp = tempFolder;
            var onlyInPath = "duplicati-test-" + Guid.NewGuid().ToString("N");
            CreateExecutable(tmp, "sh", "exit 1");
            CreateExecutable(tmp, onlyInPath, "exit 1");

            var previous = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", tmp + ":" + previous);

                var system = Shell.FindSystem("sh");
                Assert.IsTrue(system == "/usr/bin/sh" || system == "/bin/sh", $"Found {system}");
                Assert.AreEqual(system, Shell.Find("sh"));
                Assert.AreEqual(system, HostEnvironment.FindExecutable("sh"));

                // The package tools are only looked up in the system folders
                Assert.IsNull(Shell.FindSystem(onlyInPath));
                Assert.AreEqual(Path.Combine(tmp, onlyInPath), Shell.Find(onlyInPath));
                Assert.AreEqual(Path.Combine(tmp, onlyInPath), HostEnvironment.FindExecutable(onlyInPath));
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", previous);
            }
        }

        [Test]
        public void InstallScriptUsesAFixedPath()
        {
            if (OperatingSystem.IsWindows())
                Assert.Ignore("Runs a /bin/sh script");

            using var tempFolder = new TempFolder();
            string tmp = tempFolder;
            var bin = Path.Combine(tmp, "bin");
            Directory.CreateDirectory(bin);
            var marker = Path.Combine(tmp, "path-command-was-run");
            foreach (var name in new[] { "mktemp", "cp", "sha256sum", "rm", "rmdir", "cat" })
                CreateExecutable(bin, name, $"echo {name} >> '{marker}'; exit 1");

            var package = Path.Combine(tmp, "package.deb");
            File.WriteAllText(package, "package content");
            var job = new HelperJob
            {
                PackagePath = package,
                PackageSha256 = Convert.ToBase64String(SHA256.HashData(File.ReadAllBytes(package))),
            };

            // The install command is run with the same PATH as the rest of the script
            var script = ElevatedPackage.BuildScript(job, "deb", $"cat {ElevatedPackage.PackageVariable}", "");
            using var log = new HelperLog();
            var environment = new Dictionary<string, string> { ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH") };
            var result = Shell.Run(log, "/bin/sh", ["-c", script], environment, TimeSpan.FromMinutes(1));

            Assert.IsFalse(File.Exists(marker), "A command from the inherited PATH was run");
            Assert.IsTrue(result.Success, result.StdErr);
            Assert.AreEqual("package content", result.StdOut.Trim());
        }

        [Test]
        public void BundleRootIsFoundFromTheInstallFolder()
        {
            using var tmp = new Library.Utility.TempFolder();
            var app = CreateAppBundle(tmp, "Duplicati.app", "x", DmgPackageTypeId);
            var macos = Path.Combine(app, "Contents", "MacOS") + Path.DirectorySeparatorChar;

            Assert.AreEqual(app, DmgInstaller.FindBundleRoot(macos));
            Assert.AreEqual(app, DmgInstaller.FindBundleRoot(app));
            Assert.IsNull(DmgInstaller.FindBundleRoot(tmp));

            var notABundle = Path.Combine(tmp, "Other.app", "Contents", "MacOS");
            Directory.CreateDirectory(notABundle);
            Assert.IsNull(DmgInstaller.FindBundleRoot(notABundle), "a folder named .app without an Info.plist is not a bundle");
        }

        [Test]
        public void DmgInstallerSwapsTheBundleAndRollsBack()
        {
            if (!OperatingSystem.IsMacOS())
                Assert.Ignore("Disk images need hdiutil");

            using var tmp = new Library.Utility.TempFolder();
            var apps = Path.Combine(tmp, "apps");
            Directory.CreateDirectory(apps);
            var app = CreateAppBundle(apps, "Duplicati.app", "old", DmgPackageTypeId);
            var dmg = CreateDmg(tmp, "new", DmgPackageTypeId);
            var job = MakeJob(Path.Combine(app, "Contents", "MacOS"), dmg, DmgPackageTypeId, portable: false);

            using var log = new HelperLog();
            var installer = new DmgInstaller(log);
            Assert.IsNull(installer.Prepare(job));
            installer.Install(job);

            Assert.AreEqual("new", File.ReadAllText(Path.Combine(app, "Contents", "MacOS", "duplicati")));
            Assert.AreEqual(DmgPackageTypeId, File.ReadAllText(Path.Combine(app, "Contents", "MacOS", "package_type_id.txt")));
            var old = Directory.GetDirectories(apps).Single(d => Path.GetFileName(d).StartsWith("Duplicati.app.old-"));
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(old, "Contents", "MacOS", "duplicati")));
            CollectionAssert.Contains(installer.CleanupPaths, old);
            Assert.IsFalse(Directory.GetDirectories(apps).Any(d => Path.GetFileName(d).Contains(".update-")), "no staging folder is left");
            Assert.IsTrue(installer.CanRollback);

            installer.Rollback(job);
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(app, "Contents", "MacOS", "duplicati")));
            Assert.IsFalse(Directory.Exists(old));
            var failed = Directory.GetDirectories(apps).Single(d => Path.GetFileName(d).StartsWith("Duplicati.app.failed-"));
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(failed, "Contents", "MacOS", "duplicati")));
            CollectionAssert.Contains(installer.CleanupPaths, failed);
            CollectionAssert.DoesNotContain(installer.CleanupPaths, old);
        }

        [Test]
        public void DmgInstallerRefusesAnImageForAnotherInstallation()
        {
            if (!OperatingSystem.IsMacOS())
                Assert.Ignore("Disk images need hdiutil");

            using var tmp = new Library.Utility.TempFolder();
            var apps = Path.Combine(tmp, "apps");
            Directory.CreateDirectory(apps);
            var app = CreateAppBundle(apps, "Duplicati.app", "old", DmgPackageTypeId);
            var dmg = CreateDmg(tmp, "new", "osx-x64-gui.dmg");
            var job = MakeJob(Path.Combine(app, "Contents", "MacOS"), dmg, DmgPackageTypeId, portable: false);

            using var log = new HelperLog();
            var problem = new DmgInstaller(log).Prepare(job);
            StringAssert.Contains("osx-x64-gui.dmg", problem ?? "");
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(app, "Contents", "MacOS", "duplicati")));

            var notInBundle = MakeJob(apps, dmg, DmgPackageTypeId, portable: false);
            StringAssert.Contains("application bundle", new DmgInstaller(log).Prepare(notInBundle) ?? "");
        }

        [Test]
        public void IsServerRunningReturnsFalseWhenNoLockFileExistsAndDoesNotCreateOne()
        {
            using var tmp = new Library.Utility.TempFolder();

            Assert.IsFalse(Duplicati.Library.AutoUpdater.Program.IsServerRunning(tmp));
            Assert.IsFalse(Directory.Exists(Path.Combine(tmp, "control_dir_v2")));
            Assert.IsFalse(File.Exists(Path.Combine(tmp, "control_dir_v2", "lock_v2")));
        }

        [Test]
        public void IsServerRunningIgnoresLegacyRootLockFile()
        {
            using var tmp = new Library.Utility.TempFolder();
            var legacyLock = Path.Combine(tmp, "lock_v2");

            using var holder = HoldExclusiveLockForTest(legacyLock);
            Assert.IsFalse(Duplicati.Library.AutoUpdater.Program.IsServerRunning(tmp));
        }

        [Test]
        public void IsServerRunningReturnsFalseForStaleUnlockedLockFile()
        {
            using var tmp = new Library.Utility.TempFolder();
            var controlDir = Path.Combine(tmp, "control_dir_v2");
            Directory.CreateDirectory(controlDir);
            File.WriteAllText(Path.Combine(controlDir, "lock_v2"), "999999");

            Assert.IsFalse(Duplicati.Library.AutoUpdater.Program.IsServerRunning(tmp));
        }

        [Test]
        public void IsServerRunningDetectsActiveSingleInstanceLockAndRelease()
        {
            using var tmp = new Library.Utility.TempFolder();

            if (OperatingSystem.IsWindows())
            {
                using (var instance = new Duplicati.Server.SingleInstance(tmp))
                {
                    Assert.IsTrue(instance.IsFirstInstance);
                    Assert.IsTrue(Duplicati.Library.AutoUpdater.Program.IsServerRunning(tmp));
                }

                Assert.IsFalse(Duplicati.Library.AutoUpdater.Program.IsServerRunning(tmp));
            }
            else
            {
                // On Linux and macOS, POSIX lockf locks are per-process, so hold the lock from a child PID
                var lockPath = Path.Combine(tmp, "control_dir_v2", "lock_v2");
                using (HoldExclusiveLockForTest(lockPath))
                {
                    Assert.IsTrue(Duplicati.Library.AutoUpdater.Program.IsServerRunning(tmp));
                }

                Assert.IsFalse(Duplicati.Library.AutoUpdater.Program.IsServerRunning(tmp));
            }
        }

        private static IDisposable HoldExclusiveLockForTest(string lockPath)
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
                return File.Open(lockPath, FileMode.Create, FileAccess.Write, FileShare.None);
            }

            var psi = new System.Diagnostics.ProcessStartInfo("python3")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(
                "import fcntl, os, sys; " +
                "os.makedirs(os.path.dirname(sys.argv[1]), exist_ok=True); " +
                "f = open(sys.argv[1], 'w'); " +
                "fcntl.lockf(f, fcntl.LOCK_EX | fcntl.LOCK_NB); " +
                "print('LOCKED', flush=True); " +
                "sys.stdin.read()");
            psi.ArgumentList.Add(lockPath);

            System.Diagnostics.Process? process;
            try
            {
                process = System.Diagnostics.Process.Start(psi);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Assert.Ignore($"python3 lock helper could not be started: {ex.Message}");
                throw;
            }

            if (process == null)
            {
                Assert.Ignore("python3 lock helper could not be started");
                throw new InvalidOperationException("python3 lock helper could not be started");
            }

            var readyTask = process.StandardOutput.ReadLineAsync();
            if (!readyTask.Wait(TimeSpan.FromSeconds(10)) || readyTask.Result != "LOCKED")
            {
                try { process.Kill(); } catch { }
                var stderr = process.StandardError.ReadToEnd();
                process.Dispose();
                Assert.Fail($"Lock helper did not acquire POSIX lockf lock: {stderr}");
            }

            return new ChildProcessLockHolder(process);
        }

        private sealed class ChildProcessLockHolder(System.Diagnostics.Process process) : IDisposable
        {
            public void Dispose()
            {
                try
                {
                    process.StandardInput.Close();
                    if (!process.WaitForExit(5000))
                        process.Kill();
                }
                catch
                {
                    try { process.Kill(); } catch { }
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }
}
