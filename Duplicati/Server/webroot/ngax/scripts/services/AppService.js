backupApp.service('AppService', function ($http, $cookies, $q, DialogService, appConfig) {
    this.apiurl = '../api/v1';
    this.access_token = null;
    this.access_token_promise = null;
    this.redirecting_to_login = false;

    const self = this;

    function loginRequired() {
        DialogService.dismissAll();
        DialogService.accept('Not logged in', function () {
            window.location = appConfig.login_url;
        });
    }

    function isRefreshStatusCode(status) {
        return status === 400 || status === 401 || status === 415;
    }

    function isRefreshUrl(url) {
        if (!url)
            return false;

        if (url.indexOf('/auth/refresh/logout') >= 0)
            return false;

        if (url.indexOf('/api/v1/auth/refresh') >= 0 || url.indexOf('/auth/refresh') >= 0)
            return true;

        return false;
    }

    this.isRefreshFailureResponse = function(response) {
        return response != null
            && isRefreshStatusCode(response.status)
            && isRefreshUrl(response.config && response.config.url);
    };

    function clearAuthState() {
        self.clearAccessToken();
        localStorage.removeItem('v1:persist:duplicati:refreshNonce');
    }

    function redirectToLogin() {
        if (self.redirecting_to_login)
            return;

        self.redirecting_to_login = true;
        window.location.href = '/login.html';
    }

    function handleRefreshFailure(response) {
        if (response != null)
            response.refreshAuthFailure = true;

        clearAuthState();
        redirectToLogin();
    }


    var setupConfig = function (method, options, data, targeturl) {
        options = options || {};
        options.method = options.method || method;
        options.responseType = options.responseType || 'json';
        options.headers = options.headers || {};
        if (options.headers['Content-Type'] == null) 
            options.headers['Content-Type'] = 'application/json; charset=utf-8';        
        if (self.access_token != null) 
            options.headers['Authorization'] = `Bearer ${self.access_token}`;
        
        // Disable cache in IE
        if (method == "GET" || method == "HEAD") {
            options.headers['Cache-Control'] = 'no-cache';
            options.headers['Pragma'] = 'no-cache';
        }

        if (($cookies.get('ui-locale') || '').trim().length > 0)
            options.headers['X-UI-Language'] = $cookies.get('ui-locale');

        return options;
    };

    // Input is a function that returns a promise (e.g. $http.get)
    // The function is called and the promise is returned, but if the response is 401, 
    // the current token is removed and a new is obtained
    // If the new token is obtained, the input function is called again, retrying the operation
    // If the new token is not obtained, the user is redirected to the login page
    var installResponseHook = function (promiseAction) {
        var deferred = $q.defer();

        promiseAction().then(
            response => { deferred.resolve(response) },

            response => {
                if (response.status == 401) {
                        
                    // If we have a token, we should remove it and obtain a new one
                    if (self.access_token != null) {
                        self.access_token = null;
                        self.access_token_promise = null;
                    }

                    // If we are already getting a token, this call will return a shared promise
                    self.getAccessToken().then(
                        () => { 
                            // Got a new token, retry the operation
                            promiseAction().then(
                                response2 => deferred.resolve(response2),
                                response2 => { 
                                    deferred.reject(response2);
                                }
                            ); 
                        }, 
                        refreshResponse => {
                            // If the refresh endpoint itself failed in a terminal auth state,
                            // do not hide it behind the original response.
                            if (self.isRefreshFailureResponse(refreshResponse)) {
                                deferred.reject(refreshResponse);
                            } else {
                                // Fail, but report the original failed response, not the refresh response
                                deferred.reject(response);
                            }
                        }
                    );

                } else {
                    // Non-authentication error
                    deferred.reject(response);
                }
            }
        );

        return deferred.promise;
    };

    this.clearAccessToken = function () {
        self.access_token = null;
        self.access_token_promise = null;
    }

    // Returns a promise that resolves to the access token
    this.getAccessToken = function () {
        if (self.access_token != null) {
            var deferred = $q.defer();
            deferred.resolve(this.access_token);    
            return deferred.promise;

        } else if (self.access_token_promise != null) {
            return self.access_token_promise;
        } else {
            var deferred = $q.defer();
            self.access_token_promise = deferred.promise;

            const storedNonce = localStorage.getItem('v1:persist:duplicati:refreshNonce');
            const body = storedNonce ? { Nonce: storedNonce } : {};
            const refreshUrl = self.apiurl + '/auth/refresh';
            const refreshConfig = setupConfig('POST', {}, body, refreshUrl);

            $http.post(refreshUrl, body, refreshConfig)
                .then(function (response) {
                    self.access_token = response.data.AccessToken;
                    self.access_token_promise = null;
                    if (response.data.RefreshNonce)
                        localStorage.setItem('v1:persist:duplicati:refreshNonce', response.data.RefreshNonce);
                    deferred.resolve(self.access_token);
                }, function (response) {
                    // Failed to get a new token, clear the old one
                    self.access_token = null;
                    self.access_token_promise = null;
                    
                    // Explicit terminal auth failures for /auth/refresh should not be retried.
                    if (self.isRefreshFailureResponse(response)) {
                        handleRefreshFailure(response);
                    }
                    // Auth error, refresh token invalid
                    else if (response.status == 401)
                        loginRequired();

                    deferred.reject(response);
                });

            return deferred.promise;
        }
    }
    
    this.get = function (url, options) {
        let rurl = url;
        if (!url.startsWith('http')) {
            rurl = this.apiurl + url;
        }

        return this.getAccessToken().then(() => installResponseHook(() => $http.get(rurl, setupConfig('GET', options, null, rurl))));
    };

    this.patch = function (url, data, options) {
        var rurl = this.apiurl + url;
        options = options || {};
        return this.getAccessToken().then(() => installResponseHook(() => $http.patch(rurl, data, setupConfig('PATCH', options, data, rurl))));
    };

    this.post = function (url, data, options) {
        var rurl = this.apiurl + url;
        options = options || {};
        return this.getAccessToken().then(() => installResponseHook(() => $http.post(rurl, data, setupConfig('POST', options, data, rurl))));
    };

    this.postJson = function (url, data, options) {        
        var rurl = this.apiurl + url;
        options = options || {};
        options.headers = options.headers || {};
        options.headers['Content-Type'] = 'application/json; charset=utf-8';
        return this.getAccessToken().then(() => installResponseHook(() => $http.post(rurl, data, setupConfig('POST', options, data, rurl))));
    };

    // Posts to version 2 of the API, which has some calls that version 1 does not have
    this.postV2 = function (url, data) {
        var rurl = this.apiurl.replace(/v1$/, 'v2') + url;
        return this.getAccessToken().then(() => installResponseHook(() => $http.post(rurl, data, setupConfig('POST', {}, data, rurl))));
    };

    // Calls version 2 of the API and resolves with the data of the answer.
    // An error of version 2 has the status 200, with the error in the answer.
    this.requestV2 = function (method, url, data) {
        var rurl = this.apiurl.replace(/v1$/, 'v2') + url;
        return this.getAccessToken().then(() => installResponseHook(() => {
            var config = setupConfig(method, {}, data, rurl);
            config.url = rurl;
            config.data = data;
            return $http(config);
        })).then(resp => resp.data.Success === false ? $q.reject(resp) : resp.data.Data);
    };

    this.put = function (url, data, options) {
        var rurl = this.apiurl + url;
        options = options || {};
        return this.getAccessToken().then(() => installResponseHook(() => $http.put(rurl, data, setupConfig('PUT', options, data, rurl))));
    };

    this.delete = function (url, options) {
        var rurl = this.apiurl + url;
        options = options || {};
        return this.getAccessToken().then(() => installResponseHook(() => $http.delete(rurl, setupConfig('DELETE', options, null, rurl))));
    };

    // Gets the exported backup configuration as a file, and resolves with the file contents and name.
    // The passphrase is sent in the request body, so it is not part of an address.
    this.export_backup = function (backupid, passphrase, exportPasswords) {
        var encrypted = (passphrase || '').trim().length > 0;
        return this.post('/backup/' + encodeURIComponent(backupid) + '/export', {
            ExportPasswords: exportPasswords === true,
            Passphrase: encrypted ? passphrase : null
        }, { responseType: 'blob' }).then(resp => {
            var filename = 'duplicati-config.json' + (encrypted ? '.aes' : '');
            var match = /filename=([^;]+)/.exec(resp.headers('Content-Disposition') || '');
            if (match != null) {
                try { filename = decodeURIComponent(match[1].trim()); } catch (e) { }
            }

            return { data: resp.data, filename: filename };
        });
    }

    
    this.get_bugreport_url = function (reportid) {
        var deferred = $q.defer();
        this.post("/auth/issuetoken/bugreport?id=" + encodeURIComponent(reportid)).then(
            resp => {
                var rurl = this.apiurl + '/bugreport/' + reportid;
                rurl += '?token=' + encodeURIComponent(resp.data.Token);
                deferred.resolve(rurl);
            },
            resp => deferred.reject(resp)
        );

        return deferred.promise;
    }

    this.get_restore_download_url = function (id) {
        var deferred = $q.defer();
        this.post("/auth/issuetoken/restore-download?id=" + encodeURIComponent(id)).then(
            resp => {
                var rurl = this.apiurl + '/restore-download/' + id;
                rurl += '?token=' + encodeURIComponent(resp.data.Token);
                deferred.resolve(rurl);
            },
            resp => deferred.reject(resp)
        );

        return deferred.promise;
    }

    this.responseErrorMessage = function (resp) {
        if (resp == null) {
            return '';
        }
        if (typeof resp === 'string' || resp instanceof String) {
            return resp;
        }
        var message = resp.statusText;
        if (resp.data != null) {
            // Different ways to communicate error message (this should be refactored in the server at some point)
            if (resp.data.Message != null) {
                message = resp.data.Message;
            } else if (resp.data.Error != null) {
                message = resp.data.Error;
            } else if (resp.data.message != null) {
                message = resp.data.message;
            } else if (resp.data.reason != null) {
                message = resp.data.reason;
            }
        }
        return message;
    };
});
