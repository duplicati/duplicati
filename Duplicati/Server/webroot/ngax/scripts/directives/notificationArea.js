backupApp.directive('notificationArea', function() {
  return {
    restrict: 'E',
    templateUrl: 'templates/notificationarea.html',
    controller: function($scope, $location, $timeout, gettextCatalog, NotificationService, ServerStatus, AppService, AppUtils, DialogService, UpdateInstallService, LoginAccess) {
        $scope.Notifications = NotificationService.watch($scope);
        $scope.state = ServerStatus.watch($scope);
        $scope.updateInstall = UpdateInstallService;
        $scope.doDismiss = function(id) {
            // The restricted login can not remove a notification for the others, so it is only hidden here
            if (!LoginAccess.isFull())
                return NotificationService.hide([id]);

            AppService.delete('/notification/' + id).then(
                function() { }, // Don't care, the message will be removed
                function(resp) {
                    // Most likely there was a sync problem, so attempt to reload
                    NotificationService.refresh_notifications();
                }
            );
        };

        $scope.doDismissAll = function() {
            if (!LoginAccess.isFull())
                return NotificationService.hide($scope.Notifications.map(function(x) { return x.ID; }));

            AppService.delete('/notifications').then(
                function() { }, // Don't care, the messages will be removed
                function(resp) {
                    // Most likely there was a sync problem, so attempt to reload
                    NotificationService.refresh_notifications();
                }
            );
        };

        $scope.doShowLog = function(backupid) {
            AppService.get('/backup/' + backupid + '/isactive').then(
                function() {
                    $location.path('/log/' + backupid);
                },

                function(resp) {

                    if (resp.status == 404) {
                        if ((parseInt(backupid) + '') != backupid)
                            DialogService.dialog(gettextCatalog.getString('Error'), gettextCatalog.getString('The backup was temporary and does not exist anymore, so the log data is lost'));
                        else
                            DialogService.dialog(gettextCatalog.getString('Error'), gettextCatalog.getString('The backup is missing, has it been deleted?'));
                    } else {
                        AppUtils.connectionError(gettextCatalog.getString('Failed to find backup: '), resp);
                    }

                }
            );
        };

        $scope.doRepair = function(backupid) {
            AppService.post('/backup/' + backupid + '/repair');
            $location.path('/');
        };

        $scope.doShowUpdate = function(id) {
            $location.path('/updatechangelog'); 
        };

        $scope.doDownloadRestore = function(item) {
            var id = item.Action.substr('restore:download:'.length);
            AppService.get_restore_download_url(id).then(
                function(url) {
                    item.DownloadLink = $scope.DownloadLink = url;
                },
                function(resp) {
                    DialogService.dialog(gettextCatalog.getString('Error'), gettextCatalog.getString('Failed to get the download URL: {{message}}', { message: AppService.responseErrorMessage(resp) }));
                }
            );
        };

        $scope.doDownloadBugreport = function(item) {
            var id = item.Action.substr('bug-report:created:'.length);
            AppService.get_bugreport_url(id).then(
                function(url) {
                    item.DownloadLink = $scope.DownloadLink = url;
                },
                function(resp) {
                    DialogService.dialog(gettextCatalog.getString('Error'), gettextCatalog.getString('Failed to get bug report URL: {{message}}', { message: AppService.responseErrorMessage(resp) }));
                }
            );
        };
    }
  }
});
