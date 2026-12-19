// Edits the schedule that runs every backup with one tag (issue #2238)
backupApp.controller('GroupScheduleController', function($scope, $routeParams, $location, AppService, AppUtils, DialogService, gettextCatalog) {
    $scope.AppUtils = AppUtils;
    $scope.Tag = $routeParams.tag;
    $scope.Schedule = null;
    $scope.Existing = null;

    var ALL_DAYS = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'];

    function defaultTime() {
        var now = new Date();
        var time = new Date(now.getFullYear(), now.getMonth(), now.getDate(), 13, 0, 0);
        if (time < now)
            time.setDate(time.getDate() + 1);
        return time;
    }

    AppService.get('/schedules').then(function(resp) {
        // Only a schedule for this tag alone is edited here; one that also has other tags is not
        var existing = (resp.data || []).filter(function(x) {
            return (x.Tags || []).length == 1 && x.Tags[0] == $scope.Tag;
        })[0] || null;

        $scope.Existing = existing;
        $scope.Schedule = existing == null
            ? { Time: defaultTime(), Repeat: '1D', AllowedDays: ALL_DAYS.slice() }
            : { Time: AppUtils.parseDate(existing.Time), Repeat: existing.Repeat, AllowedDays: (existing.AllowedDays || []).slice() };
        if ($scope.Schedule.AllowedDays.length == 0)
            $scope.Schedule.AllowedDays = ALL_DAYS.slice();
    }, AppUtils.connectionError);

    $scope.toggleAllowedDays = function(value) {
        var lst = $scope.Schedule.AllowedDays;
        var ix = lst.indexOf(value);
        if (ix > -1)
            lst.splice(ix, 1);
        else
            lst.push(value);
    };

    $scope.save = function() {
        if ($scope.Schedule.AllowedDays.length == 0) {
            DialogService.dialog(gettextCatalog.getString('No days selected'), gettextCatalog.getString('Select at least one day the backups may run on'));
            return;
        }

        var body = {
            Tags: [$scope.Tag],
            Time: $scope.Schedule.Time,
            Repeat: $scope.Schedule.Repeat,
            AllowedDays: $scope.Schedule.AllowedDays
        };

        var request = $scope.Existing == null
            ? AppService.postJson('/schedules', body)
            : AppService.put('/schedule/' + $scope.Existing.ID, body);

        request.then(function() {
            $location.path('/home');
        }, AppUtils.connectionError);
    };

    $scope.remove = function() {
        DialogService.dialog(gettextCatalog.getString('Delete schedule'), gettextCatalog.getString('Do you want to delete the schedule for the group {{tag}}?', { tag: $scope.Tag }), [gettextCatalog.getString('No'), gettextCatalog.getString('Yes')], function(ix) {
            if (ix == 1)
                AppService.delete('/schedule/' + $scope.Existing.ID).then(function() {
                    $location.path('/home');
                }, AppUtils.connectionError);
        });
    };

    $scope.cancel = function() {
        $location.path('/home');
    };
});
