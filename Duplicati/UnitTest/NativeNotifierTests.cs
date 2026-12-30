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
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Xml.Linq;
using Duplicati.GUI.TrayIcon;
using Duplicati.Library.Snapshots.Windows;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Smoke tests for the native notifier implementations. Only the loading
    /// and the callback wiring are exercised; no notification is shown,
    /// because notification display depends on the session/OS configuration
    /// of the machine running the tests.
    /// </summary>
    [TestFixture]
    [Category("NativeNotifier")]
    public class NativeNotifierTests
    {
        [Test]
        public void NativeNotifierLoadsThroughTheShim()
        {
            if (!OperatingSystem.IsWindows())
                Assert.Ignore("The native notifier is only implemented for Windows");

            var notifier = WindowsShimLoader.NewNativeNotifier();
            Assert.IsNotNull(notifier, "The shim should produce a notifier instance on Windows");

            var clicked = false;
            notifier.NotificationClicked = () => clicked = true;
            Assert.IsNotNull(notifier.NotificationClicked, "The click callback must be storable");

            notifier.NotificationClicked.Invoke();
            Assert.IsTrue(clicked, "The stored callback must be invocable");
        }

        /// <summary>
        /// The interface that Windows calls when a toast is clicked
        /// </summary>
        [ComImport, Guid("53E31837-6600-4A81-9395-75CFFE746F94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface INotificationActivationCallback
        {
            void Activate([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string? invokedArgs, IntPtr data, uint count);
        }

        /// <summary>
        /// Clicking a toast makes Windows create the registered COM class and call it.
        /// The same is done here, without showing a toast.
        /// </summary>
        [Test]
        public void ActivatingAToastRaisesTheClick()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Ignore("Toast notifications are only supported on Windows");
                return;
            }

            var notifier = WindowsShimLoader.NewNativeNotifier();
            using var clicked = new ManualResetEventSlim();
            notifier.NotificationClicked = clicked.Set;

            var classId = (Guid)notifier.GetType().GetProperty("ActivatorClassId")!.GetValue(null)!;
            var appId = (string)notifier.GetType().GetProperty("AppUserModelId")!.GetValue(null)!;
            var activator = (INotificationActivationCallback)Activator.CreateInstance(Type.GetTypeFromCLSID(classId, throwOnError: true)!)!;
            activator.Activate(appId, null, IntPtr.Zero, 0);

            Assert.IsTrue(clicked.Wait(TimeSpan.FromSeconds(10)), "Activating a toast should raise the callback");
        }

        /// <summary>
        /// The IDs must be the ones that Microsoft.Toolkit.Uwp.Notifications 7.1.3 registered, so
        /// that the notification settings of the user stay in effect. The expected values are
        /// what the toolkit made for a program in a plain folder, in Program Files and in a
        /// path that is too long to be used as the ID.
        /// </summary>
        [Test]
        [TestCase(@"C:\toastprobe\out\probe.exe", "C:/toastprobe/out/probe.exe", "24D25A07-84BF-24AE-0FF1-C29A68451157")]
        [TestCase(@"{6D809377-6AF0-444B-8957-A3773F02200E}\ToastProbe\probe.exe", "{6D809377-6AF0-444B-8957-A3773F02200E}/ToastProbe/probe.exe", "3273567B-ECA4-2B25-235E-E38AE0826F2B")]
        [TestCase(@"C:\toastprobe\<152 x a>\probe.exe", "516BBD8732D412E88064ED232ED57443435E9BB3", "966616A1-ED37-1461-185E-272564E5022A")]
        [TestCase("plugins", "plugins", "706C7567-696E-7300-0000-000000000000")]
        public void ToastIdsMatchTheNotificationsToolkit(string applicationId, string expectedAppUserModelId, string expectedClassId)
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Ignore("Toast notifications are only supported on Windows");
                return;
            }

            applicationId = applicationId.Replace("<152 x a>", new string('a', 152));

            var type = WindowsShimLoader.NewNativeNotifier().GetType();
            var appUserModelId = (string)type.GetMethod("CreateAppUserModelId", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [applicationId])!;
            var classId = (Guid)type.GetMethod("CreateActivatorClassId", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [appUserModelId])!;

            Assert.AreEqual(expectedAppUserModelId, appUserModelId);
            Assert.AreEqual(Guid.Parse(expectedClassId), classId);
        }

        /// <summary>
        /// A message can have any text, such as markup characters or a file name with characters
        /// that XML does not allow; Windows does not show a toast with invalid XML
        /// </summary>
        [Test]
        public void ToastXmlAcceptsAnyText()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Ignore("Toast notifications are only supported on Windows");
                return;
            }

            var method = WindowsShimLoader.NewNativeNotifier().GetType().GetMethod("CreateToastXml", BindingFlags.Public | BindingFlags.Static)!;
            var xml = (string)method.Invoke(null, ["A <b> & \"c\"", "bad\u0001 lone\ud800 pair\U0001F600\nline 2"])!;

            var texts = XDocument.Parse(xml).Descendants("text").Select(x => x.Value).ToArray();
            Assert.AreEqual(new[] { "A <b> & \"c\"", "bad lone pair\U0001F600\nline 2" }, texts);
        }

        /// <summary>
        /// The Linux notifier decides what an ActionInvoked signal means. The decision is
        /// reachable without a session bus; the notifier itself is not, because its
        /// constructor takes the session bus connection.
        /// </summary>
        [Test]
        public void ActionInvokedRaisesTheClickOnlyForTheDefaultAction()
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.Ignore("The D-Bus notifier is only supported on Linux");
                return;
            }

            var clicked = 0;
            void OnClicked() => clicked++;

            // The body of the notification was clicked.
            LinuxDBusNotifier.HandleActionInvoked(null, (1u, "default"), OnClicked);
            Assert.AreEqual(1, clicked, "Clicking the notification body should raise the callback");

            // One of the notification's own action buttons was used instead.
            LinuxDBusNotifier.HandleActionInvoked(null, (1u, "open-log"), OnClicked);
            Assert.AreEqual(1, clicked, "Another action must not be reported as a click on the notification");

            // The subscription itself failed; there is no action to report.
            LinuxDBusNotifier.HandleActionInvoked(new InvalidOperationException("bus went away"), default, OnClicked);
            Assert.AreEqual(1, clicked, "A failed subscription must not be reported as a click");
        }

        /// <summary>
        /// A notifier that was never given a callback must not throw when a signal arrives.
        /// </summary>
        [Test]
        public void ActionInvokedWithoutACallbackIsHarmless()
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.Ignore("The D-Bus notifier is only supported on Linux");
                return;
            }

            // Called directly rather than through Assert.DoesNotThrow: the platform guard
            // above does not reach inside a lambda, and the test fails on a throw either way.
            LinuxDBusNotifier.HandleActionInvoked(null, (1u, "default"), null);
        }
    }
}
