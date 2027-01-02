backupApp.controller('HomeController', function ($scope, $q, $location, ServerStatus, SystemInfo, BackupList, AppService, AppUtils, DialogService, LoginAccess, gettextCatalog) {
    $scope.backups = BackupList.watch($scope, updateGroups);
    $scope.SystemInfo = SystemInfo.watch($scope);

    // One backup menu is open at a time, in the plain and in the grouped list
    var openTaskMenu = null;
    $scope.toggleTaskMenu = function(id) {
        openTaskMenu = openTaskMenu == id ? null : id;
    };
    $scope.isTaskMenuOpen = function(id) {
        return openTaskMenu == id;
    };

    // Backups with the same tag form a group (issue #2238). The groups are listed by name,
    // with their backups in the order of the list; a backup with two tags is in both groups.
    var GROUP_BY_TAG_KEY = 'ngax-group-by-tag';
    $scope.view = { groupByTag: localStorage.getItem(GROUP_BY_TAG_KEY) == 'true' };
    $scope.tags = [];
    $scope.groups = [];
    $scope.ungrouped = [];

    $scope.setGroupByTag = function(value) {
        localStorage.setItem(GROUP_BY_TAG_KEY, value ? 'true' : 'false');
    };

    function updateGroups() {
        var byTag = {};
        var ungrouped = [];
        for (var i = 0; i < $scope.backups.length; i++) {
            var item = $scope.backups[i];
            var tags = (item.Backup.Tags || []).filter(function(x) { return x.indexOf('ID=') != 0; });
            if (tags.length == 0)
                ungrouped.push(item);
            for (var j = 0; j < tags.length; j++)
                (byTag[tags[j]] = byTag[tags[j]] || []).push(item);
        }

        $scope.tags = Object.keys(byTag).sort(function(a, b) { return a.localeCompare(b); });
        $scope.groups = $scope.tags.map(function(tag) { return { tag: tag, items: byTag[tag] }; });
        $scope.ungrouped = ungrouped;
    }

    var closedGroups = {};
    $scope.toggleGroup = function(tag) {
        closedGroups[tag] = !closedGroups[tag];
    };
    $scope.isGroupOpen = function(tag) {
        return !closedGroups[tag];
    };

    // The backups of a group that a run would queue: running and queued ones are left out
    $scope.runnableInGroup = function(group) {
        return group.items.filter(function(item) {
            return item.Backup.Enabled !== false && !$scope.isActiveTask(item.Backup.ID) && !$scope.isQueuedTask(item.Backup.ID);
        });
    };

    // The backups are queued one after another, in the order of the group, so they run in that order
    $scope.doRunGroup = function(group) {
        // In the order they were created, as the schedule of the group runs them, whatever the order on the page
        var ids = $scope.runnableInGroup(group)
            .map(function(item) { return item.Backup.ID; })
            .sort(function(a, b) { return parseInt(a, 10) - parseInt(b, 10); });
        var chain = ids.reduce(function(prev, id) {
            return prev.then(function() { return AppService.post('/backup/' + id + '/run'); });
        }, $q.resolve());
        chain.then(askToResumePaused, AppUtils.connectionError);
    };

    // A schedule for a tag runs every backup with the tag. Older servers have no such schedules.
    $scope.groupSchedulesSupported = false;
    $scope.groupSchedules = {};

    function loadGroupSchedules() {
        if (!LoginAccess.isFull())
            return;

        AppService.get('/schedules').then(function(resp) {
            var byTag = {};
            (resp.data || []).forEach(function(schedule) {
                if ((schedule.Tags || []).length == 1)
                    byTag[schedule.Tags[0]] = schedule;
            });
            $scope.groupSchedules = byTag;
            $scope.groupSchedulesSupported = true;
        }, function() {
            $scope.groupSchedulesSupported = false;
        });
    }

    loadGroupSchedules();
    $scope.$on('serverstatechanged.lastDataUpdateId', loadGroupSchedules);

    $scope.doEditGroupSchedule = function(tag) {
        $location.path('/groupschedule/' + encodeURIComponent(tag));
    };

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
        if (entry == null || !hasApiExtension('v1:task:move-waiting') || !LoginAccess.isFull())
            return false;
        var position = entry.position + offset;
        return position >= 0 && position < entry.count;
    };

    $scope.canRemoveQueuedTask = function(id) {
        return queueEntry(id) != null && hasApiExtension('v1:task:remove-waiting') && LoginAccess.canBackup();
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

    function askToResumePaused() {
        if (ServerStatus.state.programState == 'Paused') {
            DialogService.dialog(gettextCatalog.getString('Server paused'), gettextCatalog.getString('Server is currently paused, do you want to resume now?'), [gettextCatalog.getString('No'), gettextCatalog.getString('Yes')], function(ix) {
                if (ix == 1)
                    ServerStatus.resume();
            });

        }
    }

    $scope.doRun = function(id) {
        AppService.post('/backup/' + id + '/run').then(askToResumePaused, function() {});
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
        // The order is a setting of the server, so with the restricted login it is only for this page
        if (LoginAccess.isFull())
            AppService.patch('/serversettings', { 'backup-list-sort-order': orderby });
        BackupList.reload();
    };

    $scope.$on('sortorder_changed', function() {
        $scope.orderBy = $scope.orderByFromState();
    });

    $scope.formatDuration = AppUtils.formatDuration;
});
