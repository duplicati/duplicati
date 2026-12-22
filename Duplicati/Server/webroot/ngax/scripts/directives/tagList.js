// Edits a list of tags as text, with the tags separated by commas.
// A tag cannot hold a comma, as the server stores the tags as one comma-separated text.
backupApp.directive('tagList', function() {
    return {
        restrict: 'A',
        require: 'ngModel',
        link: function(scope, element, attr, ctrl) {
            ctrl.$parsers.push(function(txt) {
                var seen = {};
                return (txt || '').split(',')
                    .map(function(x) { return x.trim(); })
                    .filter(function(x) {
                        if (x.length == 0 || seen[x])
                            return false;
                        seen[x] = true;
                        return true;
                    });
            });

            ctrl.$formatters.push(function(src) {
                return (src || []).join(', ');
            });
        }
    };
});
