// What the login of this page is allowed to do (issue #2901). The server refuses most requests of
// the restricted login, so the pages use this to leave out what would only give an error.
backupApp.service('LoginAccess', function(AppService) {
    var levels = ['Read', 'Backup', 'Restore', 'Full'];

    // An older server does not report a level, and has no restricted login
    var level = 'Full';
    var restoreRoots = [];

    // The folders the login can restore to, besides the original location
    this.restoreRoots = function() { return restoreRoots; };

    function hasLevel(needed) {
        return levels.indexOf(level) >= levels.indexOf(needed);
    }

    this.isFull = function() { return level == 'Full'; };
    this.canBackup = function() { return hasLevel('Backup'); };
    this.canRestore = function() { return hasLevel('Restore'); };
    this.canPickRestoreFolder = function() { return level == 'Full' || restoreRoots.length > 0; };

    // Tells if the login can use the page with the path
    this.canOpen = function(path) {
        if (level == 'Full' || path == '' || path == '/' || path == '/home' || path == '/about')
            return true;

        return hasLevel('Restore') && (path == '/restorestart' || path.indexOf('/restore/') == 0);
    };

    // Resolves when the level is known. The server checks each request, so if the level
    // can not be read, everything is shown.
    this.ready = AppService.post('/auth/status').then(function(resp) {
        var data = resp.data || {};
        if (levels.indexOf(data.accessLevel) >= 0) {
            level = data.accessLevel;
            restoreRoots = data.restoreRoots || [];
        }
    }, function() { });
});
