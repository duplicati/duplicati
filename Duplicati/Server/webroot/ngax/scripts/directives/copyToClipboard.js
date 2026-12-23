// Copies the text of the element named by copy-target when the element is clicked.
// copy-success and copy-error are evaluated with e = { trigger, clearSelection }.
backupApp.directive('copyToClipboard', function() {
    return {
        restrict: 'A',
        link: function(scope, element, attrs) {
            function report(expression, e) {
                if (expression)
                    scope.$apply(function() { scope.$eval(expression, { e: e }); });
            }

            // navigator.clipboard is missing when the page is served over plain http
            // from another machine, so select the text and copy it the old way there
            function copyBySelection(target) {
                if (!target.select)
                    return false;
                target.select();
                try {
                    return document.execCommand('copy');
                } catch (ex) {
                    return false;
                }
            }

            element.on('click', function(evt) {
                evt.preventDefault();
                var target = document.querySelector(attrs.copyTarget);
                var e = {
                    trigger: element[0],
                    clearSelection: function() {
                        if (target && target.setSelectionRange)
                            target.setSelectionRange(0, 0);
                        window.getSelection().removeAllRanges();
                    }
                };

                if (target == null) {
                    report(attrs.copyError, e);
                    return;
                }

                var text = target.value != null ? target.value : target.textContent;
                if (navigator.clipboard && window.isSecureContext)
                    navigator.clipboard.writeText(text).then(
                        function() { report(attrs.copySuccess, e); },
                        function() { report(copyBySelection(target) ? attrs.copySuccess : attrs.copyError, e); });
                else
                    report(copyBySelection(target) ? attrs.copySuccess : attrs.copyError, e);
            });
        }
    };
});
