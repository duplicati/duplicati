// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Utility;

namespace Duplicati.Proprietary.LicenseChecker;

public static class LicenseHelper
{
    private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType(typeof(LicenseHelper));
    private static readonly object _licenseLock = new();
    private static LicenseData? _cachedLicenseData;
    private static string? _remoteClientLicenseKey;
    private static bool _isInitialized;

    public static void SetRemoteClientLicenseKey(string? key)
    {
        lock (_licenseLock)
        {
            if (_remoteClientLicenseKey != key)
            {
                _remoteClientLicenseKey = key;
                _cachedLicenseData = null; // Force reload
                _isInitialized = false;
            }
        }
    }

    public static void ReloadLicense()
    {
        lock (_licenseLock)
        {
            _cachedLicenseData = null;
            _isInitialized = false;
        }
    }

    public static LicenseData? LicenseData
    {
        get
        {
            lock (_licenseLock)
            {
                if (!_isInitialized)
                {
                    _cachedLicenseData = LoadLicenseData();
                    _isInitialized = true;
                }
                return _cachedLicenseData;
            }
        }
    }

    private static LicenseData? LoadLicenseData()
    {
        // Priority: File > Environment > ClientLicenseKey (server-provided)
        // Local license always takes precedence over server-provided license
        // Check for a license file in the installation directory (highest priority)
        var key = GetLicenseFileKey();

        // Check for a license key in the environment variables
        if (string.IsNullOrWhiteSpace(key))
            key = Environment.GetEnvironmentVariable("DUPLICATI_LICENSE_KEY");

        // Fall back to server-provided license key (lowest priority)
        if (string.IsNullOrWhiteSpace(key))
            key = _remoteClientLicenseKey;

        if (string.IsNullOrWhiteSpace(key))
            return null;

        try
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return LicenseChecker.ObtainLicenseAsync(key, ct.Token).Await();
        }
        catch (Exception ex)
        {
            // A defective license must not break the application; treat it as unlicensed
            Library.Logging.Log.WriteWarningMessage(LOGTAG, "InvalidLicense", ex, "The configured license could not be validated and is ignored: {0}", (ex.InnerException ?? ex).Message);
            return null;
        }
    }

    /// <summary>
    /// Gets the license key from the license file in the installation directory, if present.
    /// The file may contain inline license data (base64: or jwt: prefixed), otherwise the file path is returned.
    /// </summary>
    private static string? GetLicenseFileKey()
    {
        var keyfilepath = Path.Combine(UpdaterManager.INSTALLATIONDIR, "license.key");
        if (!File.Exists(keyfilepath))
            return null;

        // Fallback to assume we have a direct license key
        var key = $"file://{keyfilepath}";

        try
        {
            // Probe if the file has base64 encoded data
            var content = File.ReadAllText(keyfilepath);
            if (content.TrimStart().StartsWith("base64:", StringComparison.OrdinalIgnoreCase) || content.TrimStart().StartsWith("jwt:", StringComparison.OrdinalIgnoreCase))
                key = content;
        }
        catch (Exception ex)
        {
            Library.Logging.Log.WriteVerboseMessage(LOGTAG, "FailedToLoadLicenseFile", ex, "Failed to open the existing license file, check permissions");
        }

        return key;
    }

    /// <summary>
    /// Gets the local license data (from file or environment only, ignoring server-provided license).
    /// Used for SystemInfo to report local license status.
    /// </summary>
    public static LicenseData? GetLocalLicenseData()
    {
        // Check for a license file in the installation directory
        var key = GetLicenseFileKey();

        // Check for a license key in the environment variables
        if (string.IsNullOrWhiteSpace(key))
            key = Environment.GetEnvironmentVariable("DUPLICATI_LICENSE_KEY");

        if (string.IsNullOrWhiteSpace(key))
            return null;

        try
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return LicenseChecker.ObtainLicenseAsync(key, ct.Token).Await();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Gets the remote (server-provided) license data only.
    /// Used for OnConnect metadata to report remote license status.
    /// </summary>
    public static LicenseData? GetRemoteLicenseData()
    {
        string? key;
        lock (_licenseLock)
        {
            key = _remoteClientLicenseKey;
        }

        if (string.IsNullOrWhiteSpace(key))
            return null;

        try
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return LicenseChecker.ObtainLicenseAsync(key, ct.Token).Await();
        }
        catch
        {
            return null;
        }
    }

    public static int AvailableOffice365UserSeats => GetFeatureSeats(DuplicatiLicenseFeatures.Office365Users);
    public static int AvailableOffice365GroupSeats => GetFeatureSeats(DuplicatiLicenseFeatures.Office365Groups);
    public static int AvailableOffice365SiteSeats => GetFeatureSeats(DuplicatiLicenseFeatures.Office365Sites);

    public static int AvailableGoogleWorkspaceUserSeats => GetFeatureSeats(DuplicatiLicenseFeatures.GoogleWorkspaceUsers);
    public static int AvailableGoogleWorkspaceGroupSeats => GetFeatureSeats(DuplicatiLicenseFeatures.GoogleWorkspaceGroups);
    public static int AvailableGoogleWorkspaceSharedDriveSeats => GetFeatureSeats(DuplicatiLicenseFeatures.GoogleWorkspaceSharedDrives);
    public static int AvailableGoogleWorkspaceSiteSeats => GetFeatureSeats(DuplicatiLicenseFeatures.GoogleWorkspaceSites);

    public static bool IsOffice365Enabled =>
        AvailableOffice365UserSeats > 0 ||
        AvailableOffice365GroupSeats > 0 ||
        AvailableOffice365SiteSeats > 0;

    public static bool IsGoogleWorkspaceEnabled =>
        AvailableGoogleWorkspaceUserSeats > 0 ||
        AvailableGoogleWorkspaceGroupSeats > 0 ||
        AvailableGoogleWorkspaceSharedDriveSeats > 0 ||
        AvailableGoogleWorkspaceSiteSeats > 0;

    private static Dictionary<string, int> UnlicensedSeats = new Dictionary<string, int>
    {
#if DEBUG
        { DuplicatiLicenseFeatures.Office365Users, 100 },
        { DuplicatiLicenseFeatures.Office365Groups, 100 },
        { DuplicatiLicenseFeatures.Office365Sites, 100 },
        { DuplicatiLicenseFeatures.GoogleWorkspaceUsers, 100 },
        { DuplicatiLicenseFeatures.GoogleWorkspaceGroups, 100 },
        { DuplicatiLicenseFeatures.GoogleWorkspaceSharedDrives, 100 },
        { DuplicatiLicenseFeatures.GoogleWorkspaceSites, 100 }
#else
        { DuplicatiLicenseFeatures.Office365Users, 5 },
        { DuplicatiLicenseFeatures.Office365Groups, 5 },
        { DuplicatiLicenseFeatures.Office365Sites, 5 },
        { DuplicatiLicenseFeatures.GoogleWorkspaceUsers, 5 },
        { DuplicatiLicenseFeatures.GoogleWorkspaceGroups, 5 },
        { DuplicatiLicenseFeatures.GoogleWorkspaceSharedDrives, 5 },
        { DuplicatiLicenseFeatures.GoogleWorkspaceSites, 5 }
#endif
    };

    private static int GetDefaultSeats(string feature)
        => UnlicensedSeats.GetValueOrDefault(feature, 0);

    private static int GetFeatureSeats(string feature)
        => TryGetLicensedSeats(feature, out var seats) ? seats : GetDefaultSeats(feature);

    /// <summary>
    /// Gets the seats the license grants for a feature
    /// </summary>
    /// <param name="feature">The license feature, see <see cref="DuplicatiLicenseFeatures"/></param>
    /// <param name="seats">The licensed seats</param>
    /// <returns><c>false</c> when no license decides the seats, so the test license applies</returns>
    private static bool TryGetLicensedSeats(string feature, out int seats)
    {
        seats = 0;
        var data = LicenseData;
        return data != null && int.TryParse(data.Features.GetValueOrDefault(feature, "0"), out seats);
    }

    /// <summary>
    /// Whether the seats for a feature come from the built-in test license, which grants a few
    /// seats for evaluation when no license covers the feature
    /// </summary>
    /// <param name="feature">The license feature, see <see cref="DuplicatiLicenseFeatures"/></param>
    /// <returns><c>true</c> if the feature runs on the test license</returns>
    public static bool IsTestLicense(string feature)
        => !TryGetLicensedSeats(feature, out _) && GetDefaultSeats(feature) > 0;
}
