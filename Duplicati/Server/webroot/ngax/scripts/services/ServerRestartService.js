// Restarts the server, when the installation supports it
backupApp.service('ServerRestartService', function($rootScope, SystemInfo, BrandingService, AppService, AppUtils, DialogService, gettextCatalog) {

    var systemInfo = SystemInfo.state;
    var confirmationPending = false;
    var lostConnection = false;
    var self = this;

    // True while the restart request is being sent
    this.requestPending = false;

    // True from an accepted restart request until the page has reconnected to the new instance
    this.restarting = false;

    // True if the server can be restarted on this installation
    this.supported = function() {
        return systemInfo.RestartSupported === true;
    };

    // Why the server cannot be restarted, when it cannot
    this.unsupportedReason = function() {
        return systemInfo.RestartUnsupportedReason || null;
    };

    // True if a restart can be requested now; the server refuses it while a task is running or waiting
    this.canRestart = function() {
        return self.supported() && !self.requestPending && !self.restarting;
    };

    $rootScope.$on('serverstatechanged.connectionState', function(event, connectionState) {
        if (!self.restarting)
            return;
        if (connectionState != 'connected') {
            lostConnection = true;
        } else if (lostConnection) {
            lostConnection = false;
            self.restarting = false;
        }
    });

    // Asks for confirmation and restarts the server
    this.restart = function() {
        if (!self.canRestart() || confirmationPending)
            return;

        confirmationPending = true;
        var dialog = DialogService.dialog(
            gettextCatalog.getString('Restart'),
            gettextCatalog.getString('{{appname}} will stop and start again. This is not possible while a backup or another task is running or waiting. Continue?', { appname: BrandingService.state.appName }),
            [gettextCatalog.getString('Cancel'), gettextCatalog.getString('Restart')],
            function(ix) {
                confirmationPending = false;
                if (ix != 1 || !self.canRestart())
                    return;

                self.requestPending = true;
                AppService.post('/serverstate/restart').then(function() {
                    self.requestPending = false;
                    self.restarting = true;
                    lostConnection = false;
                }, function(resp) {
                    self.requestPending = false;
                    AppUtils.connectionError(gettextCatalog.getString('Failed to restart:') + ' ', resp);
                });
            }
        );

        // A dialog closed without a button, such as when all dialogs are dismissed, runs no callback
        dialog.ondismiss = function() {
            confirmationPending = false;
        };
    };
});
