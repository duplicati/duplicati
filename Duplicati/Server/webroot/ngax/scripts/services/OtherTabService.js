backupApp.service('OtherTabService', function($rootScope) {
    // The tray icon finds the tab of the user interface by this invisible character at the end of the page title,
    // so it can show that tab instead of opening a new one. A tab that is not the one in use leaves it out.
    var TITLE_MARK = '\u2063';

    // The user interfaces of the same server (ngax and ngclient) tell each other on this channel when a tab opens
    var CHANNEL_NAME = 'duplicati-ui';

    var state = { openElsewhere: false };
    var id = Math.random().toString(36).slice(2) + Date.now().toString(36);
    var channel = typeof BroadcastChannel === 'function' ? new BroadcastChannel(CHANNEL_NAME) : null;

    function announce() {
        if (channel)
            channel.postMessage({ type: 'opened', id: id });
    }

    if (channel) {
        // The newest tab is the one in use: it is the one in front, as it was just opened.
        // An older tab is left open, so nothing typed in it is lost, and can be taken back with useHere.
        channel.onmessage = function(e) {
            if (e.data && e.data.type === 'opened' && e.data.id !== id && !state.openElsewhere)
                $rootScope.$applyAsync(function() { state.openElsewhere = true; });
        };
        announce();
    }

    this.state = state;

    this.titleMark = function() {
        return state.openElsewhere ? '' : TITLE_MARK;
    };

    this.useHere = function() {
        state.openElsewhere = false;
        announce();
    };
});
