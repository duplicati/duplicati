backupApp.controller('HomeController', function ($scope, $location, ServerStatus, SystemInfo, BackupList, AppService, AppUtils, DialogService, gettextCatalog) {
    $scope.backups = BackupList.watch($scope);
    $scope.SystemInfo = SystemInfo.watch($scope);

    $scope.folderContext = null;

    $scope.orderByFromState = function()
    {
        return ServerStatus.state.orderBy;
    }

    $scope.orderBy = null;

    $scope.openFolderContext = function(path) {
        BackupList.getFolderContext(path).then(function(context) {
            $scope.folderContext = context;
        });
    };

    // The progress of the running task of a backup, or null if none runs or it has not reported any
    $scope.taskProgress = function(id) {
        var tasks = ServerStatus.state.activeTasks || [];
        for (var i = 0; i < tasks.length; i++)
            if (tasks[i].Item2 == id)
                return ServerStatus.state.taskProgress[tasks[i].Item1];
        return null;
    };

    // A run of a backup that is already running or queued is not queued again,
    // so the home page shows the state instead of the run link
    $scope.isActiveTask = function(id) {
        var tasks = ServerStatus.state.activeTasks || [];
        for (var i = 0; i < tasks.length; i++)
            if (tasks[i].Item2 == id)
                return true;
        return false;
    };

    $scope.isQueuedTask = function(id) {
        var queue = ServerStatus.state.schedulerQueueIds || [];
        for (var i = 0; i < queue.length; i++)
            if (queue[i].Item2 == id)
                return true;
        return false;
    };

    // A queued backup can be moved in the queue or taken out of it (issue #3710).
    // The place is counted among the waiting tasks, as the server counts it.
    function queueEntry(id) {
        var queue = ServerStatus.state.schedulerQueueIds || [];
        for (var i = 0; i < queue.length; i++)
            if (queue[i].Item2 == id)
                return { taskId: queue[i].Item1, position: i, count: queue.length };
        return null;
    }

    function hasApiExtension(name) {
        return ($scope.SystemInfo.APIExtensions || []).indexOf(name) >= 0;
    }

    // Older servers cannot move a waiting task, and stopping one there does nothing
    $scope.canMoveQueuedTask = function(id, offset) {
        var entry = queueEntry(id);
        if (entry == null || !hasApiExtension('v1:task:move-waiting'))
            return false;
        var position = entry.position + offset;
        return position >= 0 && position < entry.count;
    };

    $scope.canRemoveQueuedTask = function(id) {
        return queueEntry(id) != null && hasApiExtension('v1:task:remove-waiting');
    };

    $scope.moveQueuedTask = function(id, offset) {
        if (!$scope.canMoveQueuedTask(id, offset))
            return;
        var entry = queueEntry(id);
        AppService.post('/task/' + entry.taskId + '/move?position=' + (entry.position + offset)).then(function() {}, AppUtils.connectionError);
    };

    $scope.removeQueuedTask = function(id) {
        var entry = queueEntry(id);
        if (entry == null)
            return;
        AppService.post('/task/' + entry.taskId + '/stop').then(function() {}, AppUtils.connectionError);
    };

    $scope.doRun = function(id) {
        AppService.post('/backup/' + id + '/run').then(function() {
            if (ServerStatus.state.programState == 'Paused') {
                DialogService.dialog(gettextCatalog.getString('Server paused'), gettextCatalog.getString('Server is currently paused, do you want to resume now?'), [gettextCatalog.getString('No'), gettextCatalog.getString('Yes')], function(ix) {
                    if (ix == 1)
                        ServerStatus.resume();
                });

            }
        }, function() {});
    };

    $scope.doRestore = function(id) {
        $location.path('/restore/' + id);
    };

    $scope.doEdit = function(id) {
        $location.path('/edit/' + id);
    };

    $scope.doExport = function(id) {
        $location.path('/export/' + id);
    };

    $scope.doCompact = function(id) {
        AppService.post('/backup/' + id + '/compact');
    };

    $scope.doDelete = function(id, name) {
        $location.path('/delete/' + id);
    };

    $scope.doLocalDb = function(id) {
        $location.path('/localdb/' + id);
    };

    $scope.doRepairLocalDb = function(id, name) {
        AppService.post('/backup/' + id + '/repair');
    };

    $scope.doVerifyRemote = function(id, name) {
        AppService.post('/backup/' + id + '/verify');
    };

    $scope.doShowLog = function(id, name) {
        $location.path('/log/' + id);
    };

    $scope.doCommandLine = function(id, name) {
        $location.path('/commandline/' + id);
    };

    $scope.doCreateBugReport = function(id, name) {
        AppService.post('/backup/' + id + '/createreport');
    };
    
    $scope.doApplyOrder = function (orderby)
    {
        ServerStatus.state.orderBy = orderby;
        AppService.patch('/serversettings', { 'backup-list-sort-order': orderby });
        BackupList.reload();
    };

    $scope.$on('sortorder_changed', function() {
        $scope.orderBy = $scope.orderByFromState();
    });

    $scope.formatDuration = AppUtils.formatDuration;
});
