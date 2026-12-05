backupApp.controller('BackupLogController', function($scope, $routeParams, AppUtils, AppService, DialogService, LogService, BackupList, gettextCatalog) {
    $scope.BackupID = $routeParams.backupid;

    const PAGE_SIZE = 15;

    $scope.$watch('Page', function() {
        if ($scope.Page == 'remote' && $scope.RemoteData == null)
            $scope.LoadMoreRemoteData();
    });

    $scope.parseTimestampToSeconds = function(ts) {
        return moment(ts).format('YYYY-MM-DD HH:mm:ss');
    }

    $scope.gettextCatalog = gettextCatalog;

    $scope.formatDuration = AppUtils.formatDuration;
    $scope.formatSize = AppUtils.formatSizeString;

    $scope.Page = 'general';

    // The log of the backup together with the server log for the backup (#1152), paged by time:
    // the server gives the offset of the next page, or null when there are no older entries
    $scope.GeneralNextOffset = null;
    $scope.LoadMoreGeneralData = function() {
        if ($scope.LoadingData)
            return;

        $scope.LoadingData = true;
        var url = '/backup/' + $scope.BackupID + '/combined-log?pagesize=' + PAGE_SIZE
            + ($scope.GeneralNextOffset == null ? '' : ('&offset=' + $scope.GeneralNextOffset));
        AppService.get(url).then(function(resp) {
            $scope.LoadingData = false;
            var page = resp.data;
            var current = page.Entries || [];
            for (var i in current) {
                // Only the log of the backup holds results; the server log holds messages
                if (current[i].Source != 'Backup')
                    continue;

                try {
                    current[i].Result = JSON.parse(current[i].Message);
                    current[i].Formatted = JSON.stringify(current[i].Result, null, 2);
                }
                catch (err) {
                    // catch block meant to be empty (avoiding eslint warning)
                    // it is empty because if a result fails to be parsed, it was
                    // probably stored in the old format and thus should be displayed
                    // with a single gray code box.
                }
            }

            $scope.GeneralData = ($scope.GeneralData || []).concat(current);
            $scope.GeneralNextOffset = page.NextOffset;
            $scope.GeneralDataComplete = page.NextOffset == null;
            $scope.BackupLogUnavailableReason = page.BackupLogAvailable ? null : page.BackupLogUnavailableReason;
            $scope.Backup = BackupList.lookup[$scope.BackupID];
        }, function(resp) {
            $scope.LoadingData = false;
            DialogService.dialog(gettextCatalog.getString('Error'), gettextCatalog.getString('Failed to connect: {{message}}', { message: AppService.responseErrorMessage(resp) }));
        });
    };
    $scope.LoadMoreRemoteData = function() {
        LogService.LoadMoreData('/backup/' + $scope.BackupID + '/remotelog', $scope.RemoteData, 'ID', PAGE_SIZE)
            .then(function(result) {
                if (!result)
                    return;

                $scope.RemoteData = result.current;
                $scope.RemoteDataComplete = result.complete;
                $scope.Backup = BackupList.lookup[$scope.BackupID];
                $scope.$digest();
            });
    };

    $scope.ResultIcon = function (parsedResult) {
        if (parsedResult == 'Success') {
            return 'fa fa-check-circle success-color';
        } else if (parsedResult == 'Warning') {
            return 'fa fa-exclamation-circle warning-color';
        } else if (parsedResult == 'Error') {
            return 'fa fa-times-circle error-color';
        } else if (parsedResult == 'Fatal') {
            return 'fa fa-exclamation-triangle fatal-color';
        } else {
            return 'fa fa-question-circle';
        }
    };

    $scope.LoadMoreGeneralData();
    $scope.Backup = BackupList.lookup[$scope.BackupID];

});
