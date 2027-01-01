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
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Duplicati.Library.AutoUpdater;

/// <summary>
/// Derives the properties a silent MSI upgrade needs to keep the current install configuration.
/// A silent install cannot read them itself: AppSearch runs after the early RemoveExistingProducts
/// has removed the previous version, and with it the recorded values.
/// </summary>
public static class WindowsMsiProperties
{
    /// <summary>
    /// The registry key the installer records its state in, below HKLM\SOFTWARE
    /// </summary>
    private const string InstallStateKey = @"SOFTWARE\DuplicatiTeam\Duplicati\InstallState";

    /// <summary>
    /// The registry key below HKCU with the marker for the startup entry of the current user only
    /// </summary>
    private const string UserStartupKey = @"Software\DuplicatiTeam\Duplicati\UserStartupShortcut";

    /// <summary>
    /// The upgrade code of the installer, which finds the installed product whatever its version
    /// </summary>
    internal const string UpgradeCode = "{1C94BC5A-2BF2-4273-9D8F-2CB30E780D16}";

    /// <summary>
    /// The installer feature with the desktop shortcut
    /// </summary>
    internal const string DesktopShortcutFeature = "DuplicatiDesktopShortCutFeature";

    /// <summary>
    /// The installer feature with the Program Menu shortcut
    /// </summary>
    internal const string ProgramMenuShortcutFeature = "DuplicatiProgramMenuShortCutFeature";

    /// <summary>
    /// The installer feature with the startup entry for every user
    /// </summary>
    internal const string StartupFeature = "DuplicatiStartupShortCutFeature";

    /// <summary>
    /// The installer feature with the startup entry of the installing user only
    /// </summary>
    internal const string UserStartupFeature = "DuplicatiUserStartupShortCutFeature";

    /// <summary>
    /// The installer features that only create a shortcut or a startup entry
    /// </summary>
    internal static readonly IReadOnlyList<string> ShortcutFeatures =
    [
        DesktopShortcutFeature,
        ProgramMenuShortcutFeature,
        StartupFeature,
        UserStartupFeature
    ];

    /// <summary>
    /// What is known about the current installation
    /// </summary>
    /// <param name="ServiceMarker">True if the installer recorded that it installed the service</param>
    /// <param name="TlsServiceCerts">True if the installer recorded certificates for the service</param>
    /// <param name="TlsUserCerts">True if the installer recorded certificates for the user</param>
    /// <param name="UserStartupMarker">True if the current user has the marker for a startup entry of their own</param>
    /// <param name="InstalledShortcutFeatures">The shortcut features that are installed, or <c>null</c> if that could not be read</param>
    internal sealed record InstallState(
        bool ServiceMarker,
        bool TlsServiceCerts,
        bool TlsUserCerts,
        bool UserStartupMarker,
        IReadOnlyCollection<string>? InstalledShortcutFeatures);

    /// <summary>
    /// Derives the properties for the running installation
    /// </summary>
    /// <param name="host">The host environment</param>
    /// <param name="installDir">The install folder</param>
    /// <returns>The properties to pass to msiexec</returns>
    public static Dictionary<string, string> Derive(HostEnvironment host, string installDir)
    {
        if (!OperatingSystem.IsWindows())
            return new Dictionary<string, string>();

        return Derive(host, installDir, new InstallState(
            ReadMarker("ServiceInstalled"),
            ReadMarker("TlsCertsServiceInstalled"),
            ReadMarker("TlsCertsUserInstalled"),
            ReadUserStartupMarker(),
            ReadInstalledShortcutFeatures()));
    }

    /// <summary>
    /// Derives the properties for an installation in the given state
    /// </summary>
    /// <param name="host">The host environment</param>
    /// <param name="installDir">The install folder</param>
    /// <param name="state">What is known about the installation</param>
    /// <returns>The properties to pass to msiexec</returns>
    internal static Dictionary<string, string> Derive(HostEnvironment host, string installDir, InstallState state)
    {
        var props = new Dictionary<string, string>();

        // A trailing backslash before the closing quote would be swallowed by the command line parser
        props["INSTALLLOCATION"] = installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var serviceInstalled = host.Supervisor == SupervisorKind.WindowsService || state.ServiceMarker;
        var tlsServiceCerts = state.TlsServiceCerts;
        var tlsUserCerts = state.TlsUserCerts;

        // FORSERVICE is never passed: it disables every shortcut feature, also the ones listed in ADDLOCAL,
        // and the installer dialog creates the shortcuts for a service install as well.
        // The features not listed in ADDLOCAL stay out without it.
        var shortcuts = GetShortcutFeatures(state, serviceInstalled);
        if (shortcuts.Contains(UserStartupFeature))
            props["STARTUP_FOR_CURRENT_USER"] = "1";

        if (serviceInstalled)
        {
            var features = new List<string> { "DuplicatiCore" };
            features.AddRange(shortcuts);
            features.Add("DuplicatiServiceFeature");
            if (tlsServiceCerts || tlsUserCerts)
                features.Add("DuplicatiTlsCertsFeature");

            props["ADDLOCAL"] = string.Join(",", features);
            props["DUPLICATI_SERVICE_SELECTED"] = "1";
            props["INSTALLASSERVICE"] = "true";
        }
        else if (tlsUserCerts)
        {
            // Without ADDLOCAL the installer picks the features itself, but the certificates
            // are not in its default set, so here the features must be listed
            var features = new List<string> { "DuplicatiCore" };
            features.AddRange(shortcuts);
            features.Add("DuplicatiTlsCertsFeature");

            props["ADDLOCAL"] = string.Join(",", features);
        }

        if (tlsServiceCerts || tlsUserCerts)
            props["INSTALL_TLS_CERTS"] = "1";

        return props;
    }

    /// <summary>
    /// Gets the shortcut features the upgrade must install to keep the shortcuts of the installation
    /// </summary>
    /// <param name="state">What is known about the installation</param>
    /// <param name="serviceInstalled">True if the installation has the service</param>
    /// <returns>The shortcut features, in the order of <see cref="ShortcutFeatures"/></returns>
    private static List<string> GetShortcutFeatures(InstallState state, bool serviceInstalled)
    {
        var features = new List<string>();
        var installed = state.InstalledShortcutFeatures;
        if (installed == null)
        {
            // Without the feature states there is no telling which shortcuts exist, so this is the fixed
            // set from before they were read: a service install has had no startup entry
            features.Add(ProgramMenuShortcutFeature);
            if (!serviceInstalled)
                features.Add(state.UserStartupMarker ? UserStartupFeature : StartupFeature);

            return features;
        }

        if (installed.Contains(DesktopShortcutFeature))
            features.Add(DesktopShortcutFeature);
        if (installed.Contains(ProgramMenuShortcutFeature))
            features.Add(ProgramMenuShortcutFeature);

        // The startup entry of one user is in the registry of that user. The marker is only found when this
        // process runs as that user, and a service does not, so there the feature state tells of the entry.
        // An installer that runs as another account leaves the entry of the user in place and writes one
        // for its own account, which is never used; the feature is kept all the same, as without it
        // the entry of the user would stay behind when the user uninstalls.
        if (state.UserStartupMarker || installed.Contains(UserStartupFeature))
            features.Add(UserStartupFeature);
        else if (installed.Contains(StartupFeature))
            features.Add(StartupFeature);

        return features;
    }

    /// <summary>
    /// Reads the marker the installer writes when Duplicati is started at logon for the installing user only.
    /// It is in HKCU, so it is only found when this process runs as that user.
    /// </summary>
    /// <returns><c>true</c> if the marker is set</returns>
    [SupportedOSPlatform("windows")]
    private static bool ReadUserStartupMarker()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(UserStartupKey, false);
            return key?.GetValue("Enabled") as string == "1";
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Asks Windows Installer which of the shortcut features of the installed product are installed
    /// </summary>
    /// <returns>The installed shortcut features, or <c>null</c> if no installed product was found or it could not be asked</returns>
    [SupportedOSPlatform("windows")]
    internal static IReadOnlyCollection<string>? ReadInstalledShortcutFeatures()
    {
        try
        {
            // A product code is a GUID in braces, 38 characters and the terminator
            var productCode = new char[39];
            if (MsiEnumRelatedProducts(UpgradeCode, 0, 0, productCode) != 0)
                return null;

            var product = new string(productCode, 0, 38);
            var installed = new List<string>();
            foreach (var feature in ShortcutFeatures)
                if (MsiQueryFeatureState(product, feature) == InstallStateLocal)
                    installed.Add(feature);

            return installed;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The feature state of a feature that is installed on the local disk
    /// </summary>
    private const int InstallStateLocal = 3;

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "MsiEnumRelatedProductsW")]
    private static extern uint MsiEnumRelatedProducts(string upgradeCode, uint reserved, uint productIndex, [Out] char[] productCode);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "MsiQueryFeatureStateW")]
    private static extern int MsiQueryFeatureState(string product, string feature);

    [SupportedOSPlatform("windows")]
    private static bool ReadMarker(string name)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(InstallStateKey, false);
            var value = key?.GetValue(name) as string;
            return !string.IsNullOrWhiteSpace(value) && value != "0";
        }
        catch
        {
            return false;
        }
    }
}
