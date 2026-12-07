// Starts and cancels automatic update installs, and describes their progress
backupApp.service('UpdateInstallService', function(ServerStatus, SystemInfo, BrandingService, AppService, AppUtils, DialogService, gettextCatalog) {

    // The updater states that belong to an install started from the UI
    var INSTALL_STATES = ['Downloading', 'Verifying', 'LaunchingHelper', 'Installing'];

    var serverState = ServerStatus.state;
    var systemInfo = SystemInfo.state;
    var confirmationPending = false;
    var self = this;

    // True while the install or cancel request is being sent
    this.requestPending = false;

    // True if the server can install updates on this installation
    this.installSupported = function() {
        return systemInfo.UpdateInstallSupported === true;
    };

    // Why the server cannot install updates, when it cannot
    this.unsupportedReason = function() {
        return systemInfo.UpdateInstallUnsupportedReason || null;
    };

    // True if an update is available and can be installed now
    this.canInstall = function() {
        return self.installSupported() && !!serverState.updatedVersion && serverState.updaterState == 'Waiting' && !self.requestPending;
    };

    // True while an install runs
    this.installing = function() {
        return INSTALL_STATES.indexOf(serverState.updaterState) >= 0;
    };

    // True while the install can still be cancelled; once the helper is told to go it cannot
    this.canCancel = function() {
        return self.installing() && serverState.updaterState != 'Installing' && !self.requestPending;
    };

    // A description of the current install step
    this.stateLabel = function() {
        switch (serverState.updaterState) {
            case 'Downloading':
                return gettextCatalog.getString('Downloading update …');
            case 'Verifying':
                return gettextCatalog.getString('Verifying update …');
            case 'LaunchingHelper':
                return gettextCatalog.getString('Preparing the update installer …');
            case 'Installing':
                return gettextCatalog.getString('{{appname}} is restarting to install the update. This page reconnects when it is back.', { appname: BrandingService.state.appName });
            default:
                return null;
        }
    };

    function send(path, errorText) {
        self.requestPending = true;
        AppService.post(path).then(function() {
            self.requestPending = false;
        }, function(resp) {
            self.requestPending = false;
            AppUtils.connectionError(errorText, resp);
        });
    }

    // Asks for confirmation and starts the install
    this.install = function() {
        if (!self.canInstall() || confirmationPending)
            return;
        var version = serverState.updatedVersion;

        confirmationPending = true;
        var dialog = DialogService.dialog(
            gettextCatalog.getString('Install update'),
            gettextCatalog.getString('{{appname}} will download {{version}}, stop and restart to install it. New backups will not start while the update is prepared. Continue?', { appname: BrandingService.state.appName, version: version }),
            [gettextCatalog.getString('Cancel'), gettextCatalog.getString('Install update')],
            function(ix) {
                confirmationPending = false;
                // The state may have changed while the dialog was open
                if (ix != 1 || !self.canInstall() || serverState.updatedVersion != version)
                    return;

                send('/updates/install', gettextCatalog.getString('Failed to install the update:') + ' ');
            }
        );

        // A dialog closed without a button, such as when all dialogs are dismissed, runs no callback
        dialog.ondismiss = function() {
            confirmationPending = false;
        };
    };

    // Cancels a running install, before the helper takes over
    this.cancel = function() {
        if (!self.canCancel())
            return;

        send('/updates/cancel-install', gettextCatalog.getString('Failed to cancel the update:') + ' ');
    };
});
