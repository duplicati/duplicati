backupApp.controller('StateController', function($scope, $timeout, ServerStatus, BackupList, AppService, AppUtils, DialogService, gettextCatalog) {
    $scope.state = ServerStatus.watch($scope);
    $scope.backups = BackupList.watch($scope);
    $scope.ServerStatus = ServerStatus;

    // Every running task with what the status bar shows about it; the first is in the bar
    // itself, and the others are in the list below it
    $scope.tasks = [];
    $scope.showOtherTasks = false;
    var stopRequested = {};

    var updateTasks = function() {
        $scope.tasks = $scope.state.activeTasks.map(function(task) {
            var progress = $scope.state.taskProgress[task.Item1];
            var display = describeProgress(progress);
            return {
                id: task.Item1,
                backup: BackupList.lookup[task.Item2],
                phase: progress == null ? '' : (progress.Phase || ''),
                text: display.text,
                progress: display.progress,
                stopping: stopRequested[task.Item1] === true
            };
        });
        if ($scope.tasks.length < 2)
            $scope.showOtherTasks = false;

        $scope.nextTask = ($scope.state.schedulerQueueIds == null || $scope.state.schedulerQueueIds.length == 0) ? null : BackupList.lookup[$scope.state.schedulerQueueIds[0].Item2];
        $scope.nextScheduledTask = ($scope.state.proposedSchedule == null || $scope.state.proposedSchedule.length == 0) ? null : BackupList.lookup[$scope.state.proposedSchedule[0].Item1];
        $scope.nextScheduledTime = ($scope.state.proposedSchedule == null || $scope.state.proposedSchedule.length == 0) ? null : $scope.state.proposedSchedule[0].Item2;
    };

    $scope.$on('backuplistchanged', updateTasks);
    $scope.$on('serverstatechanged', updateTasks);
    $scope.$on('serverstatechanged.pauseTimeRemain', function() { $timeout(function() {$scope.$digest(); }) });

    $scope.sendResume = function() {
        ServerStatus.resume().then(function() {}, AppUtils.connectionError);
    };

    // Gives the text for the progress of a task, and how far it is from 0 to 1, or -1 if that is not known
    function describeProgress(pgEvent) {
        var text = gettextCatalog.getString('Running …');
        var pg = -1;
        if (pgEvent != null)
        {
            text = ServerStatus.progress_state_text[pgEvent.Phase || ''] || pgEvent.Phase;


            if (pgEvent.Phase == 'Backup_ProcessingFiles' || pgEvent.Phase == 'Restore_DownloadingRemoteFiles') {
                if (pgEvent.StillCounting) {
                    text = gettextCatalog.getString('Counting ({{files}} files found, {{size}})', { files: AppUtils.formatCount(pgEvent.TotalFileCount), size: AppUtils.formatSizeString(pgEvent.TotalFileSize) });
                    pg = 0;
                } else {
                    var unaccountedbytes = (pgEvent.CurrentFilecomplete) ? 0 : pgEvent.CurrentFileoffset;
                    // Without the file scanner, the totals are those of the previous backup,
                    // so the files processed can pass them, and they can be 0
                    var filesleft = Math.max(0, pgEvent.TotalFileCount - pgEvent.ProcessedFileCount);
                    var sizeleft = Math.max(0, pgEvent.TotalFileSize - pgEvent.ProcessedFileSize - unaccountedbytes);
                    pg = (pgEvent.ProcessedFileSize + unaccountedbytes) / pgEvent.TotalFileSize;

                    if (pgEvent.ProcessedFileCount == 0 || !(pgEvent.TotalFileSize > 0))
                        pg = 0;
                    else if (pg >= 0.90)
                        pg = 0.90;

                    // If we have a speed append it
                    var speed_txt = (pgEvent.BackendSpeed < 0) ? "" : " at "+AppUtils.formatSizeString(pgEvent.BackendSpeed)+"/s";

                    var restoring_text = pgEvent.Phase == 'Restore_DownloadingRemoteFiles' ? 'Restoring: ' : '';

                    // Finally construct the whole text
                    text = gettextCatalog.getString(restoring_text + '{{files}} files ({{size}}) to go {{speed_txt}}', { files: AppUtils.formatCount(filesleft), size: AppUtils.formatSizeString(sizeleft), speed_txt: speed_txt});
                }
            }
            else if (pgEvent.Phase == 'Backup_Finalize' || pgEvent.Phase == 'Backup_WaitForUpload')
            {
                pg = 0.90;
            }
            else if (pgEvent.Phase == 'Backup_Delete' || pgEvent.Phase == 'Backup_Compact')
            {
                pg = 0.95;
            }
            else if (pgEvent.Phase == 'Backup_VerificationUpload' || pgEvent.Phase == 'Backup_PostBackupVerify')
            {
                pg = 0.98;
            }
            else if (pgEvent.Phase == 'Backup_Complete' || pgEvent.Phase == 'Backup_WaitForUpload')
            {
                pg = 1;
            }
            else if (pgEvent.Phase == 'Backup_RemoteSynchronization')
            {
                if (pgEvent.TotalFileCount > 0) {
                    var filesleft = pgEvent.TotalFileCount - pgEvent.ProcessedFileCount;
                    var sizeleft = pgEvent.TotalFileSize - pgEvent.ProcessedFileSize;
                    pg = pgEvent.OverallProgress > 0 ? pgEvent.OverallProgress : 0;

                    var speed_txt = (pgEvent.BackendSpeed < 0) ? "" : " at "+AppUtils.formatSizeString(pgEvent.BackendSpeed)+"/s";
                    text = gettextCatalog.getString('Synchronizing remote destination: {{files}} files ({{size}}) to go{{speed_txt}}', { files: AppUtils.formatCount(filesleft), size: AppUtils.formatSizeString(sizeleft), speed_txt: speed_txt});
                }
            }
            else if (pgEvent.OverallProgress > 0) {
                pg = pgEvent.OverallProgress;
            }
        }

        return { text: text, progress: pg };
    }

    $scope.$watch('state.taskProgress', updateTasks);

    $scope.toggleOtherTasks = function() {
        $scope.showOtherTasks = !$scope.showOtherTasks;
    };

    function markStopping(tasks) {
        tasks.forEach(function(task) { stopRequested[task.id] = true; });
        updateTasks();
    }

    $scope.stopDialog = function(task) {
        var taskId = task.id;
        var txt = task.phase;

        // The tasks waiting behind this one can be removed with it, so they do not start one by one
        var waiting = ($scope.state.schedulerQueueIds || []).length;

        // That stops every running task, so the button has to say so when there are more
        var severalRunning = $scope.tasks.length > 1;

        function handleClick(ix) {
            if (ix == 0)
            {
                AppService.post('/task/' + taskId + '/stop');
                markStopping([task]);
            }
            else if (ix == 1) {
                AppService.post('/task/' + taskId + '/abort');
                markStopping([task]);
            }
            else if (ix == 2 && (waiting > 0 || severalRunning)) {
                AppService.post('/tasks/stop');
                markStopping($scope.tasks);
            }
        };

        var buttons = [gettextCatalog.getString("Stop after the current file"), gettextCatalog.getString("Terminate")];
        if (severalRunning)
            buttons.push(gettextCatalog.getString("Stop all tasks"));
        else if (waiting > 0)
            buttons.push(gettextCatalog.getString("Stop and remove the waiting tasks"));
        buttons.push(gettextCatalog.getString("Cancel"));

        var waitingText = waiting > 0
            ? ' ' + gettextCatalog.getPlural(waiting, "One more task is waiting to run, and can be removed from the queue.", "{{$count}} more tasks are waiting to run, and can be removed from the queue.", {})
            : '';

        if (txt.indexOf('Backup_') == 0)
        {
            DialogService.dialog(
                gettextCatalog.getString("Stop running backup"),
                gettextCatalog.getString("You can stop the backup after any file uploads currently in progress have finished. If you terminate the backup, the next run will need to recover from a failed backup.") + waitingText,
                buttons,
                handleClick
            );
        }
        else
        {
            DialogService.dialog(
                gettextCatalog.getString("Stop running task"),
                gettextCatalog.getString("You can stop the task immediately, or allow the process to continue its current file and then stop. If you terminate the task, the backup could be left in an inconsistent state.") + waitingText,
                buttons,
                handleClick
            );
        }
    };

    updateTasks();
});
