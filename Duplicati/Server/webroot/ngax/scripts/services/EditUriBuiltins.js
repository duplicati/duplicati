backupApp.service('EditUriBuiltins', function (AppService, AppUtils, SystemInfo, EditUriBackendConfig, DialogService, $http, $sce, gettextCatalog) {

    EditUriBackendConfig.mergeServerAndPath = function (scope) {
        if ((scope.Server || '') != '') {
            var p = scope.Path;
            scope.Path = scope.Server;
            if ((p || '') != '')
                scope.Path += '/' + p;

            delete scope.Server;
        }
    };

    // All backends with a custom UI must register here
    EditUriBackendConfig.templates['file']        = 'templates/backends/file.html';
    EditUriBackendConfig.templates['s3']          = 'templates/backends/s3.html';
    EditUriBackendConfig.templates['googledrive'] = 'templates/backends/oauth.html';
    EditUriBackendConfig.templates['onedrive']    = 'templates/backends/oauth.html';
    EditUriBackendConfig.templates['onedrivev2']  = 'templates/backends/oauth.html';
    EditUriBackendConfig.templates['sharepoint']  = 'templates/backends/sharepoint.html';
    EditUriBackendConfig.templates['msgroup']     = 'templates/backends/msgroup.html';
    EditUriBackendConfig.templates['openstack']   = 'templates/backends/openstack.html';
    EditUriBackendConfig.templates['azure']       = 'templates/backends/azure.html';
    EditUriBackendConfig.templates['gcs']         = 'templates/backends/gcs.html';
    EditUriBackendConfig.templates['b2']          = 'templates/backends/b2.html';
    EditUriBackendConfig.templates['mega']        = 'templates/backends/mega.html';
    EditUriBackendConfig.templates['jottacloud']  = 'templates/backends/oauth.html';
    EditUriBackendConfig.templates['idrive']      = 'templates/backends/idrive.html';
    EditUriBackendConfig.templates['box']         = 'templates/backends/oauth.html';
    EditUriBackendConfig.templates['dropbox']     = 'templates/backends/oauth.html';
    EditUriBackendConfig.templates['storj']       = 'templates/backends/storj.html';
    EditUriBackendConfig.templates['rclone']      = 'templates/backends/rclone.html';
    EditUriBackendConfig.templates['cos']         = 'templates/backends/cos.html';
    EditUriBackendConfig.templates['aliyunoss']   = 'templates/backends/aliyunoss.html';
    EditUriBackendConfig.templates['e2']          = 'templates/backends/e2.html';
    EditUriBackendConfig.templates['pcloud']      = 'templates/backends/pcloud.html';
    EditUriBackendConfig.templates['smb']         = 'templates/backends/smb.html';
    EditUriBackendConfig.templates['cifs']        = 'templates/backends/smb.html';
    EditUriBackendConfig.templates['filen']       = 'templates/backends/filen.html';
    EditUriBackendConfig.templates['filejump']    = 'templates/backends/filejump.html';
    EditUriBackendConfig.templates['nextcloud']   = 'templates/backends/nextcloud.html';
    EditUriBackendConfig.templates['yandex']      = 'templates/backends/yandex.html';
    EditUriBackendConfig.templates['internxt']    = 'templates/backends/filen.html';
    EditUriBackendConfig.templates['raid0']       = 'templates/backends/raid0.html';
    EditUriBackendConfig.templates['imap']        = 'templates/backends/imap.html';
    EditUriBackendConfig.templates['postgresql']  = 'templates/backends/postgresql.html';
    EditUriBackendConfig.templates['mysql']       = 'templates/backends/mysql.html';

    EditUriBackendConfig.testers['s3'] = function(scope, callback) {

        if (scope.s3_server != 's3.amazonaws.com')
        {
            callback();
            return;
        }

        var dlg = null;

        dlg = DialogService.dialog(gettextCatalog.getString('Testing permissions …'), gettextCatalog.getString('Testing permissions …'), [], null, function () {
            AppService.postJson('/webmodule/s3-iamconfig', {
                's3-operation': 'CanCreateUser',
                's3-username': scope.Username,
                's3-password': scope.Password
            }).then(function (data) {
                dlg.dismiss();

                if (data.data.Result.isroot == 'True') {
                    DialogService.dialog(gettextCatalog.getString('User has too many permissions'), gettextCatalog.getString('The user has too many permissions. Do you want to create a new limited user, with only permissions to the selected path?'), [gettextCatalog.getString('Cancel'), gettextCatalog.getString('No'), gettextCatalog.getString('Yes')], function (ix) {
                        if (ix == 0 || ix == 1) {
                            callback();
                        } else {
                            scope.s3_directCreateIAMUser(function () {
                                scope.s3_bucket_check_name = scope.Server;
                                scope.s3_bucket_check_user = scope.Username;

                                callback();
                            });
                        }
                    });
                } else {
                    callback();
                }
            }, function (data) {
                dlg.dismiss();
                AppUtils.connectionError(data);
            });
        });
    }

    // Loaders are a way for backends to request extra data from the server
    EditUriBackendConfig.loaders['s3'] = function (scope) {
        if (scope.s3_providers == null) {
            AppService.postJson('/webmodule/s3-getconfig', {'s3-config': 'Providers'}).then(function (data) {
                scope.s3_providers = data.data.Result;
                if (scope.s3_server == undefined && scope.s3_server_custom == undefined)
                    scope.s3_server = 's3.amazonaws.com';

            }, AppUtils.connectionError);
        } else {
            if (scope.s3_server == undefined && scope.s3_server_custom == undefined)
                scope.s3_server = 's3.amazonaws.com';
        }

        if (scope.s3_regions == null) {
            AppService.postJson('/webmodule/s3-getconfig', {'s3-config': 'Regions'}).then(function (data) {
                scope.s3_regions = data.data.Result;
                if (scope.s3_region == null && scope.s3_region_custom == undefined)
                    scope.s3_region = '';
            }, AppUtils.connectionError);
        } else {
            if (scope.s3_region == null && scope.s3_region_custom == undefined)
                scope.s3_region = '';
        }

        if (scope.s3_storageclasses == null) {
            AppService.postJson('/webmodule/s3-getconfig', {'s3-config': 'StorageClasses'}).then(function (data) {
                scope.s3_storageclasses = data.data.Result;
                if (scope.s3_storageclass == null && scope.s3_storageclass_custom == undefined)
                    scope.s3_storageclass = '';
            }, AppUtils.connectionError);
        } else {
            if (scope.s3_storageclass == null && scope.s3_storageclass_custom == undefined)
                scope.s3_storageclass = '';
        }

        scope.s3_bucket_check_name = null;
        scope.s3_bucket_check_user = null;

        scope.s3_directCreateIAMUser = function (callback) {

            var dlg = null;

            dlg = DialogService.dialog(gettextCatalog.getString('Creating user …'), gettextCatalog.getString('Creating new user with limited access …'), [], null, function () {
                path = (scope.Server || '') + '/' + (scope.Path || '');

                AppService.postJson('/webmodule/s3-iamconfig', {
                    's3-operation': 'CreateIAMUser',
                    's3-path': path,
                    's3-username': scope.Username,
                    's3-password': scope.Password
                }).then(function (data) {
                    dlg.dismiss();

                    scope.Username = data.data.Result.accessid;
                    scope.Password = data.data.Result.secretkey;

                    DialogService.dialog(gettextCatalog.getString('Created new limited user'), gettextCatalog.getString('New user name is {{user}}.\nUpdated credentials to use the new limited user', {user: data.data.Result.username}), [gettextCatalog.getString('OK')], callback);

                }, function (data) {
                    dlg.dismiss();
                    AppUtils.connectionError(data);
                });
            });
        };

        scope.s3_createIAMPolicy = function () {
            EditUriBackendConfig.validaters['s3'](scope, function () {
                path = (scope.Server || '') + '/' + (scope.Path || '');

                AppService.postJson('/webmodule/s3-iamconfig', {
                    's3-operation': 'GetPolicyDoc',
                    's3-path': path
                }).then(function (data) {
                    DialogService.dialog(gettextCatalog.getString('AWS IAM Policy'), data.data.Result.doc);
                }, AppUtils.connectionError);
            });
        };
    };
	
	EditUriBackendConfig.loaders['storj'] = function (scope) {
        if (scope.storj_satellites == null) {
            AppService.postJson('/webmodule/storj-getconfig', {'storj-config': 'Satellites'}).then(function (data) {
                scope.storj_satellites = data.data.Result;
                if (scope.storj_satellite == undefined && scope.storj_satellite_custom == undefined)
                    scope.storj_satellite = 'us1.storj.io:7777';

            }, AppUtils.connectionError);
        } else {
            if (scope.storj_satellite == undefined && scope.storj_satellite_custom == undefined)
                scope.storj_satellite = 'us1.storj.io:7777';
        }
		
		if (scope.storj_auth_methods == null) {
            AppService.postJson('/webmodule/storj-getconfig', {'storj-config': 'AuthenticationMethods'}).then(function (data) {
                scope.storj_auth_methods = data.data.Result;
                if (scope.storj_auth_method == undefined)
                    scope.storj_auth_method = 'API key';

            }, AppUtils.connectionError);
        } else {
            if (scope.storj_auth_method == undefined)
                scope.storj_auth_method = 'API key';
        }
    };

    EditUriBackendConfig.loaders['oauth-base'] = function (scope) {
        scope.oauth_service_link = 'https://duplicati-oauth-handler.appspot.com/';
        scope.oauth_start_link = scope.oauth_service_link + '?type=' + scope.Backend.Key;

        scope.oauth_service_link_v2 = 'https://oauth-service.duplicati.com/';
        scope.oauth_start_link_v2 = scope.oauth_service_link_v2 + '?type=' + scope.Backend.Key;

        scope.oauth_in_progress = false;

        // Gets the OAuth server url as the browser reads it, or null if it is not an http or https url.
        // The url comes from the server settings or the backup, and is opened in a window,
        // where a url such as "javascript:..." would run as script in this page.
        // The browser ignores some characters when it reads a url, so the url is parsed and not matched as text.
        function parseOAuthServerUrl(url) {
            try {
                var parsed = new URL(url);
                if (parsed.protocol === 'https:' || parsed.protocol === 'http:')
                    return parsed.href;
            } catch (e) {
            }

            return null;
        }
        
        // Checks the url against the OAuth servers that the server was started with.
        // The server sends the list as scheme, host and port, and no list if any server is accepted.
        var systeminfo = SystemInfo.watch(scope);
        function isAllowedOAuthServer(url) {
            var allowed = systeminfo.AllowedOAuthServers;
            if (allowed == null)
                return true;

            var parsed = new URL(url);
            var port = parsed.port !== '' ? parsed.port : (parsed.protocol === 'https:' ? '443' : '80');
            return allowed.indexOf(parsed.protocol + '//' + parsed.hostname.toLowerCase() + ':' + port) >= 0;
        }

        // Handle a global override for OAuth or a local from advanced options
        // This is needed to start the token creation on the non-default OAuth server
        AppService.get('/serversettings').then(function(data) {
            var oauthurl = scope.oauth_global_server;
            if (data.data['--oauth-url'] != null && data.data['--oauth-url'] != '') {
                oauthurl = data.data['--oauth-url'];
                if (oauthurl.endsWith("/refresh"))
                    oauthurl = oauthurl.substr(0, oauthurl.length - 7);
                if (!oauthurl.endsWith("/")) oauthurl += "/";

                // A url that cannot be used is ignored, so the built-in server is used
                oauthurl = parseOAuthServerUrl(oauthurl);
                if (oauthurl != null)
                    scope.oauth_global_server = oauthurl;
            }
            
            if (oauthurl != null && oauthurl != '') {
                if (!oauthurl.endsWith("/")) 
                    oauthurl += "/";
                scope.oauth_service_link = oauthurl;
                scope.oauth_start_link = scope.oauth_service_link + '?type=' + scope.Backend.Key;
            }
        }, AppUtils.connectionError);

        scope.oauth_start_token_creation = function () {
            scope.oauth_start_token_creation_any(scope.oauth_service_link);
        }

        scope.oauth_start_token_creation_v2 = function () {
            scope.oauth_start_token_creation_any(scope.oauth_service_link_v2);
        }

        // Gets the origin of a url, or null if the url is not valid
        var getOrigin = function (url) {
            try { return new URL(url, window.location.href).origin; }
            catch (e) { return null; }
        };

        // Stops waiting for the AuthID from the login window
        var oauthCleanup = null;
        var cancelOAuth = function () {
            if (oauthCleanup != null)
                oauthCleanup();
            oauthCleanup = null;
            scope.oauth_in_progress = false;
        };

        scope.$on('$destroy', cancelOAuth);

        scope.oauth_start_token_creation_any = function (servicelink) {

            cancelOAuth();

            var w = 450;
            var h = 600;

            // Handle local override
            for (var n in scope.AdvancedOptions) {
                if (scope.AdvancedOptions[n].indexOf('--oauth-url=') == 0) {
                    servicelink = scope.AdvancedOptions[n].substr('--oauth-url='.length);
                    if (servicelink.endsWith("/refresh"))
                        servicelink = servicelink.substr(0, servicelink.length - 7);
                }
            }

            if (!servicelink.endsWith("/")) 
                servicelink += "/";

            // Only the url as the browser reads it is opened, and only if it is an http or https url
            var checkedlink = parseOAuthServerUrl(servicelink);
            if (checkedlink == null) {
                DialogService.dialog(
                    gettextCatalog.getString('Invalid OAuth server'),
                    gettextCatalog.getString('The OAuth server url {{server}} is not an http or https url, and is not opened. Check the --oauth-url option on the backup and in the default options on the settings page.', { server: servicelink })
                );
                return false;
            }
            servicelink = checkedlink;

            // The server refuses to send an AuthID to a server it was not started with,
            // so a login on such a server is not started either
            if (!isAllowedOAuthServer(servicelink)) {
                DialogService.dialog(
                    gettextCatalog.getString('OAuth server not allowed'),
                    gettextCatalog.getString('The OAuth server {{server}} is not allowed. Only the built-in OAuth servers are used, unless the server is started with --oauth-allowed-servers listing the additional server.', { server: servicelink })
                );
                return false;
            }

            // The login page sends the AuthID back to this origin, which is not always in the Referer header
            scope.oauth_start_link = servicelink + '?type=' + scope.Backend.Key + '&origin=' + encodeURIComponent(window.location.origin);

            var serverOrigin = getOrigin(servicelink);
            var left = (screen.width / 2) - (w / 2);
            var top = (screen.height / 2) - (h / 2);
            var wnd = window.open(scope.oauth_start_link, '_blank', 'height=' + h + ',width=' + w + ',menubar=0,status=0,titlebar=0,toolbar=0,left=' + left + ',top=' + top)

            // If the window was blocked, the AuthID link opens the login page instead
            if (wnd == null || serverOrigin == null || serverOrigin == 'null')
                return false;

            // The login window sends the AuthID as a message when the login completes.
            // Only a message from the login window, sent by the OAuth server, is accepted,
            // and it is only used as text for the AuthID field.
            var onMessage = function (event) {
                if (event.source !== wnd || event.origin !== serverOrigin || typeof event.data !== 'string')
                    return;

                var authid = event.data.indexOf('authid:') == 0 ? event.data.substr('authid:'.length) : '';

                scope.$apply(function () {
                    if (authid.trim() != '')
                        scope.AuthID = authid;
                    cancelOAuth();
                });
            };

            // Stop waiting if the login window is closed before it has sent the AuthID
            var closeCheck = setInterval(function () {
                if (!wnd.closed)
                    return;

                scope.$apply(cancelOAuth);
            }, 500);

            oauthCleanup = function () {
                clearInterval(closeCheck);
                window.removeEventListener('message', onMessage);
                if (!wnd.closed)
                    wnd.close();
            };

            window.addEventListener('message', onMessage);
            scope.oauth_in_progress = true;

            return false;
        };
    };
  
    EditUriBackendConfig.loaders['googledrive'] = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.loaders['onedrive']    = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.loaders['onedrivev2']  = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.loaders['sharepoint']  = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.loaders['msgroup']     = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.loaders['jottacloud']  = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.loaders['box']         = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.loaders['dropbox']     = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.loaders['pcloud']      = function(scope) {
        if (scope.Server == null || scope.Server == '') {
            scope.Server = 'api.pcloud.com';
        }
        return this['oauth-base'].apply(this, arguments); 
    };
    EditUriBackendConfig.loaders['smb']      = function(scope) {
        if (scope.Transport === undefined || scope.Transport === '') {
            scope.Transport = 'directtcp';
        }
    };
    EditUriBackendConfig.loaders['cifs'] = EditUriBackendConfig.loaders['smb'];

    EditUriBackendConfig.loaders['openstack'] = function (scope) {
        if (scope.openstack_providers == null) {
            AppService.postJson('/webmodule/openstack-getconfig', {'openstack-config': 'Providers'}).then(function (data) {
                scope.openstack_providers = data.data.Result;
                if (scope.openstack_server == undefined && scope.openstack_server_custom == undefined)
                    scope.openstack_server = 'https://identity.api.rackspacecloud.com/';

            }, AppUtils.connectionError);
        } else {
            if (scope.openstack_server == undefined && scope.openstack_server_custom == undefined)
                scope.openstack_server = 'https://identity.api.rackspacecloud.com/';
        }

        if (scope.openstack_versions == null) {
            AppService.postJson('/webmodule/openstack-getconfig', {'openstack-config': 'Versions'}).then(function (data) {
                scope.openstack_versions = data.data.Result;
                if (scope.openstack_version == undefined)
                    scope.openstack_version = 'v2.0';

            }, AppUtils.connectionError);
        } else {
            if (scope.openstack_version == undefined)
                scope.openstack_version = 'v2.0';
        }
    };


    EditUriBackendConfig.loaders['gcs'] = function (scope) {
        if (scope.gcs_locations == null) {
            AppService.postJson('/webmodule/gcs-getconfig', {'gcs-config': 'Locations'}).then(function (data) {
                scope.gcs_locations = data.data.Result;
                for (var k in scope.gcs_locations)
                    if (scope.gcs_locations[k] === null)
                        scope.gcs_locations[k] = '';

                if (scope.gcs_location == undefined && scope.gcs_location_custom == undefined)
                    scope.gcs_location = '';

            }, AppUtils.connectionError);
        }

        if (scope.gcs_storageclasses == null) {
            AppService.postJson('/webmodule/gcs-getconfig', {'gcs-config': 'StorageClasses'}).then(function (data) {
                scope.gcs_storageclasses = data.data.Result;
                for (var k in scope.gcs_storageclasses)
                    if (scope.gcs_storageclasses[k] === null)
                        scope.gcs_storageclasses[k] = '';

                if (scope.gcs_storageclass == undefined && scope.gcs_storageclass == undefined)
                    scope.gcs_storageclass = '';

            }, AppUtils.connectionError);
        }

        this['oauth-base'].apply(this, arguments);
    };
    
        // Parsers take a decomposed uri input and sets up the scope variables
    EditUriBackendConfig.parsers['file'] = function (scope, module, server, port, path, options) {
        if (scope.Path == null && scope.Server == null) {
            var ix = scope.uri.indexOf('?');
            if (ix < 0)
                ix = scope.uri.location;
            scope.Path = scope.uri.substr(0, ix);
        } else if (scope.Server.length == 1) {
            var ix = scope.uri.indexOf('?');
            if (ix < 0)
                ix = scope.uri.location;
            scope.Path = scope.uri.substring(scope.uri.indexOf('://') + 3, ix);
        } else {
            var dirsep = '/';
            var newScopePath = scope.Server;
            if (scope.Path.indexOf('\\') >= 0 || scope.Server.indexOf('\\') >= 0) {
                dirsep = '\\';
            }
            if (scope.Server.substr(scope.Server.length - 1) != dirsep) {
                newScopePath += dirsep;
            }
            if (scope.Path.length > 0) {
                newScopePath += scope.Path;
            }
            scope.Path = newScopePath;
        }

        // The template decides this when it loads, which can be before the destination has been read
        scope.HideFolderBrowser = (scope.Path || '') != '';
    };

    EditUriBackendConfig.parsers['s3'] = function (scope, module, server, port, path, options) {
        if (options['--aws-access-key-id'])
            scope.Username = options['--aws-access-key-id'];
        else if (options['--aws_access_key_id'])
            scope.Username = options['--aws_access_key_id'];
        if (options['--aws-secret-access-key'])
            scope.Password = options['--aws-secret-access-key'];
        else if (options['--aws_secret_access_key'])
            scope.Password = options['--aws_secret_access_key'];

        if (options['--s3-use-rrs'] && !options['--s3-storage-class']) {
            delete options['--s3-use-rrs'];
            options['--s3-storage-class'] = 'REDUCED_REDUNDANCY';
        }

        scope.s3_server = scope.s3_server_custom = options['--s3-server-name'];
        scope.s3_region = scope.s3_region_custom = options['--s3-location-constraint'];

        scope.s3_storageclass = scope.s3_storageclass_custom = options['--s3-storage-class'];

        // There is only the AWS client, so a saved --s3-client is left out when the destination is saved again.
        // The Minio client listed with the v2 API, which the server keeps for --s3-client=minio, so keep that too
        if ((options['--s3-client'] || '').toLowerCase() == 'minio' && !('--s3-list-api-version' in options) && !('--list-api-version' in options))
            options['--s3-list-api-version'] = 'v2';

        var nukeopts = ['--aws-access-key-id', '--aws-secret-access-key', '--aws_access_key_id', '--aws_secret_access_key', '--s3-use-rrs', '--s3-server-name', '--s3-location-constraint', '--s3-storage-class', '--s3-client'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];
    };

    EditUriBackendConfig.parsers['oauth-base'] = function (scope, module, server, port, path, options) {
        if (options['--authid'])
            scope.AuthID = options['--authid'];

        delete options['--authid'];
        if (module !== 'pcloud')
            EditUriBackendConfig.mergeServerAndPath(scope);
    };

    EditUriBackendConfig.parsers['googledrive'] = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.parsers['onedrive']    = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.parsers['onedrivev2']  = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.parsers['sharepoint']  = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.parsers['jottacloud']  = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.parsers['box']         = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.parsers['dropbox']     = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.parsers['pcloud']      = function() { return this['oauth-base'].apply(this, arguments); };
    
    EditUriBackendConfig.parsers['openstack'] = function (scope, module, server, port, path, options) {
        scope.openstack_domainname = options['--openstack-domain-name'];
        scope.openstack_server = scope.openstack_server_custom = options['--openstack-authuri'];
        scope.openstack_version = options['--openstack-version'];
        scope.openstack_tenantname = options['--openstack-tenant-name'];
        scope.openstack_apikey = options['--openstack-apikey'];
        scope.openstack_region = options['--openstack-region'];

        var nukeopts = ['--openstack-domain-name', '--openstack-authuri', '--openstack-tenant-name', '--openstack-apikey', '--openstack-region', '--openstack-version'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];

        EditUriBackendConfig.mergeServerAndPath(scope);
    };

    EditUriBackendConfig.parsers['azure'] = function (scope, module, server, port, path, options) {
        EditUriBackendConfig.mergeServerAndPath(scope);
    };

    EditUriBackendConfig.parsers['msgroup'] = function (scope, module, server, port, path, options) {

        scope.msgroup_group_email = options['--group-email'];

        var nukeopts = ['--group-email'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];

        this['oauth-base'].apply(this, arguments);
    };

    EditUriBackendConfig.parsers['gcs'] = function (scope, module, server, port, path, options) {

        scope.gcs_location = scope.gcs_location_custom = options['--gcs-location'];
        scope.gcs_storageclass = scope.gcs_storageclass_custom = options['--gcs-storage-class'];
        scope.gcs_projectid = options['--gcs-project'];

        var nukeopts = ['--gcs-location', '--gcs-storage-class', '--gcs-project'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];

        this['oauth-base'].apply(this, arguments);
    };

    EditUriBackendConfig.parsers['b2'] = function (scope, module, server, port, path, options) {
        if (options['--b2-accountid'])
            scope.Username = options['--b2-accountid'];
        if (options['--b2-applicationkey'])
            scope.Password = options['--b2-applicationkey'];

        var nukeopts = ['--b2-accountid', '--b2-applicationkey'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];
    };

    EditUriBackendConfig.parsers['e2'] = function (scope, module, server, port, path, options) {
        if (options['--access-key-id'])
            scope.Username = options['--access-key-id'];
        if (options['--access-key-secret'])
            scope.Password = options['--access-key-secret'];

        var nukeopts = ['--access-key-id', '--access-key-secret'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];
    };

    EditUriBackendConfig.parsers['mega'] = function (scope, module, server, port, path, options) {
        EditUriBackendConfig.mergeServerAndPath(scope);
    };

    EditUriBackendConfig.parsers['rclone'] = function (scope, module, server, port, path, options) {
        if (options['--rclone-local-repository'])
            scope.rclone_local_repository = options['--rclone-local-repository'];
        if (options['--rclone-remote-repository'])
            scope.rclone_remote_repository = options['--rclone-remote-repository'];
        if (options['--rclone-remote-path'])
            scope.rclone_remote_path = options['--rclone-remote-path'];

        var nukeopts = ['--rclone-option', '--rclone-executable', '--rclone-local-repository'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];
    }

    EditUriBackendConfig.parsers['storj'] = function (scope, module, server, port, path, options) {
        if (options['--storj-auth-method'])
            scope.storj_auth_method = options['--storj-auth-method'];
        if (options['--storj-satellite'])
            scope.storj_satellite = options['--storj-satellite'];
        if (options['--storj-api-key'])
            scope.storj_api_key = options['--storj-api-key'];
        if (options['--storj-secret'])
            scope.storj_secret = options['--storj-secret'];
        if (options['--storj-secret-verify'])
            scope.storj_secret_verify = options['--storj-secret-verify'];
        if (options['--storj-shared-access'])
            scope.storj_shared_access = options['--storj-shared-access'];
        if (options['--storj-bucket'])
            scope.storj_bucket = options['--storj-bucket'];
        if (options['--storj-folder'])
            scope.storj_folder = options['--storj-folder'];

        var nukeopts = ['--storj-auth-method','--storj-satellite', '--storj-api-key', '--storj-secret', '--storj-secret-verify', '--storj-shared-access', '--storj-bucket', '--storj-folder'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];
    };

    EditUriBackendConfig.parsers['cos'] = function (scope, module, server, port, path, options) {
        if (options['--cos-app-id'])
            scope.cos_app_id = options['--cos-app-id'];
        if (options['--cos-region'])
            scope.cos_region = options['--cos-region'];
        if (options['--cos-secret-id'])
            scope.cos_secret_id = options['--cos-secret-id'];
		if (options['--cos-secret-key'])
            scope.cos_secret_key = options['--cos-secret-key'];
        if (options['--cos-bucket'])
            scope.cos_bucket = options['--cos-bucket'];

        var nukeopts = ['--cos-app-id', '--cos-region', '--cos-secret-id', '--cos-secret-key', '--cos-bucket'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];
		
		EditUriBackendConfig.mergeServerAndPath(scope);
    }

    EditUriBackendConfig.parsers['aliyunoss'] = function (scope, module, server, port, path, options) {
        if (options['--oss-endpoint'])
            scope.oss_endpoint = options['--oss-endpoint'];
        if (options['--oss-region'])
            scope.oss_region = options['--oss-region'];
        if (options['--oss-access-key-id'])
            scope.oss_access_key_id = options['--oss-access-key-id'];
        if (options['--oss-access-key-secret'])
            scope.oss_access_key_secret = options['--oss-access-key-secret'];
        if (options['--oss-bucket-name'])
            scope.oss_bucket_name = options['--oss-bucket-name'];

        var nukeopts = ['--oss-endpoint', '--oss-region', '--oss-access-key-id', '--oss-access-key-secret', '--oss-bucket-name'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];

        EditUriBackendConfig.mergeServerAndPath(scope);
    }

    EditUriBackendConfig.parsers['smb'] = function (scope, module, server, path, port, options) {
        if (options['--transport'])
            scope.Transport = options['--transport'];
        else
            scope.Transport = 'directtcp';
        
        if (options['--auth-domain'])
            scope.Domain = options['--auth-domain'];

        var nukeopts = ['--transport', '--auth-domain'];
        for (var x in nukeopts)
            delete options[nukeopts[x]];
        
        const slashIndex = path.indexOf('/');
        scope.ShareName = slashIndex >= 0 ? path.substring(0, slashIndex).replace(/[/\\]+$/, '') : path.replace(/[/\\]+$/, '');
        scope.Path = slashIndex >= 0 ? path.substring(slashIndex + 1).replace(/[/\\]+$/, '') : "";

    };

    EditUriBackendConfig.parsers['cifs'] = EditUriBackendConfig.parsers['smb'];

    EditUriBackendConfig.parsers['filen'] = function (scope, module, server, path, port, options) {
        var p1 = server ?? '';
        var p2 = path ?? '';
        var combined = p1;
        if (p1.length > 0 && p2.length > 0)
            combined += '/' + p2;
        scope.Path = combined;
    };

    EditUriBackendConfig.parsers['internxt'] = EditUriBackendConfig.parsers['filen'];

    EditUriBackendConfig.parsers['filejump'] = function (scope, module, server, path, port, options) {
        console.log("filejump parser", scope, module, server, path, port, options);
        var p1 = server ?? '';
        var p2 = path ?? '';
        var combined = p1;
        if (p1.length > 0 && p2.length > 0)
            combined += '/' + p2;
        scope.Path = combined;
        scope.ApiToken = options['--api-token'];
        scope.UsernamePasswordAuth = (scope.ApiToken || '').trim() == '';
    }

    // Builders take the scope and produce the uri output
    EditUriBackendConfig.builders['s3'] = function (scope) {
        var opts = {
            's3-server-name': AppUtils.contains_value(scope.s3_providers, scope.s3_server) ? scope.s3_server : scope.s3_server_custom
        };

        if (scope.s3_region != null) {
            opts['s3-location-constraint'] = AppUtils.contains_value(scope.s3_regions, scope.s3_region) ? scope.s3_region : scope.s3_region_custom;}
        else if (scope.s3_region_custom != null) {
            opts['s3-location-constraint'] = scope.s3_region_custom;
        }

        // In case the user has selected a region, we need to choose the region specific endpoint for AWS
        if (opts['s3-server-name'] == 's3.amazonaws.com' && opts['s3-location-constraint'] != null)
            delete opts['s3-server-name'];
        
        if (scope.s3_storageclass != null)
            opts['s3-storage-class'] = AppUtils.contains_value(scope.s3_storageclasses, scope.s3_storageclass) ? scope.s3_storageclass : scope.s3_storageclass_custom;
        else if (scope.s3_storageclass_custom != null)
            opts['s3-storage-class'] = scope.s3_storageclass_custom;

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);

        var url = AppUtils.format('{0}://{1}/{2}{3}',
            scope.Backend.Key,
            scope.Server || '',
            scope.Path || '',
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };


    EditUriBackendConfig.builders['file'] = function (scope) {
        var opts = {}
        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);
        var url = AppUtils.format('file://{0}{1}',
            scope.Path,
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };

    EditUriBackendConfig.builders['oauth-base'] = function (scope) {
        var opts = {
            'authid': scope.AuthID
        }
        EditUriBackendConfig.merge_in_advanced_options(scope, opts, false);

        var url = AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path || '',
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };

    EditUriBackendConfig.builders['pcloud'] = function (scope) {
        var opts = {
            'authid': scope.AuthID
        }
        EditUriBackendConfig.merge_in_advanced_options(scope, opts, false);

        return AppUtils.format('{0}://{1}/{2}{3}',
            scope.Backend.Key,
            scope.Server,
            scope.Path || '',
            AppUtils.encodeDictAsUrl(opts)
        );
    };

    EditUriBackendConfig.builders['googledrive'] = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.builders['onedrive']    = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.builders['onedrivev2']  = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.builders['sharepoint']  = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.builders['msgroup']     = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.builders['jottacloud']  = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.builders['box']         = function() { return this['oauth-base'].apply(this, arguments); };
    EditUriBackendConfig.builders['dropbox']     = function() { return this['oauth-base'].apply(this, arguments); };

    EditUriBackendConfig.builders['openstack'] = function (scope) {
        var opts = {
            'openstack-domain-name': scope.openstack_domainname,
            'openstack-authuri': AppUtils.contains_value(scope.openstack_providers, scope.openstack_server) ? scope.openstack_server : scope.openstack_server_custom,
            'openstack-version': scope.openstack_version,
            'openstack-tenant-name': scope.openstack_tenantname,
            'openstack-apikey': scope.openstack_apikey,
            'openstack-region': scope.openstack_region
        };

        if ((opts['openstack-domain-name'] || '') == '')
            delete opts['openstack-domain-name'];
        if ((opts['openstack-tenant-name'] || '') == '')
            delete opts['openstack-tenant-name'];
        if ((opts['openstack-apikey'] || '') == '')
            delete opts['openstack-apikey'];
        if ((opts['openstack-region'] || '') == '')
            delete opts['openstack-region'];
        if ((opts['openstack-version'] || '') == '')
            delete opts['openstack-version'];

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);

        var url = AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path,
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };

    EditUriBackendConfig.builders['azure'] = function (scope) {
        var opts = {};

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);

        // Slightly better error message
        scope.Folder = scope.Path;

        var url = AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path,
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };

    EditUriBackendConfig.builders['msgroup'] = function (scope) {
        var opts = {
            'group-email': scope.msgroup_group_email,
            'authid': scope.AuthID,
        }

        if ((opts['group-email'] || '') == '')
            delete opts['group-email'];

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, false);

        var url = AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path || '',
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };

    EditUriBackendConfig.builders['gcs'] = function (scope) {
        var opts = {
            'gcs-location': AppUtils.contains_value(scope.gcs_locations, scope.gcs_location) ? scope.gcs_location : scope.gcs_location_custom,
            'gcs-storage-class': AppUtils.contains_value(scope.gcs_storageclasses, scope.gcs_storageclass) ? scope.gcs_storageclass : scope.gcs_storageclass_custom,
            'authid': scope.AuthID,
            'gcs-project': scope.gcs_projectid
        }

        if ((opts['gcs-location'] || '') == '')
            delete opts['gcs-location'];
        if ((opts['gcs-storage-class'] || '') == '')
            delete opts['gcs-storage-class'];
        if ((opts['gcs-project'] || '') == '')
            delete opts['gcs-project'];

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, false);

        var url = AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path || '',
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };

    EditUriBackendConfig.builders['b2'] = function (scope) {
        var opts = {};

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);

        // Slightly better error message
        scope.Folder = scope.Server;

        var url = AppUtils.format('{0}://{1}/{2}{3}',
            scope.Backend.Key,
            scope.Server || '',
            scope.Path || '',
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };

    EditUriBackendConfig.builders['e2'] = function (scope) {
        var opts = {};

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);

        // Slightly better error message
        scope.Folder = scope.Server;

        var url = AppUtils.format('{0}://{1}/{2}{3}',
            scope.Backend.Key,
            scope.Server || '',
            scope.Path || '',
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };

    EditUriBackendConfig.builders['mega'] = function (scope) {
        var opts = {};

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);

        // Slightly better error message
        scope.Folder = scope.Path;

        var url = AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path,
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };

	EditUriBackendConfig.builders['storj'] = function (scope) {
        var opts = {
            'storj-auth-method': scope.storj_auth_method,
            'storj-satellite': scope.storj_satellite,
            'storj-api-key': scope.storj_api_key,
            'storj-secret': scope.storj_secret,
            'storj-shared-access': scope.storj_shared_access,
            'storj-bucket': scope.storj_bucket,
            'storj-folder': scope.storj_folder
        };

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, false);

        var url = AppUtils.format('{0}://storj.io/config{1}',
            scope.Backend.Key,
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    };
	
    EditUriBackendConfig.builders['rclone'] = function (scope) {

        var opts = {
            'rclone-local-repository': scope.rclone_local_repository,
            'rclone-option': scope.rclone_option,
            'rclone-executable': scope.rclone_executable
        };

        if ((opts['rclone-executable'] || '') == '')
            delete opts['rclone-executable'];
        if ((opts['rclone-option'] || '') == '')
            delete opts['rclone-option'];


        EditUriBackendConfig.merge_in_advanced_options(scope, opts, false);

        var url = AppUtils.format('{0}://{1}/{2}{3}',
            scope.Backend.Key,
            scope.Server,
            scope.Path,
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;


    }


    EditUriBackendConfig.builders['cos'] = function (scope) {
        var opts = {
            'cos-app-id': scope.cos_app_id,
            'cos-region': scope.cos_region,
            'cos-secret-id': scope.cos_secret_id,
			'cos-secret-key': scope.cos_secret_key,
			'cos-bucket': scope.cos_bucket
        };

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, false);

        var url = AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path || '',
            AppUtils.encodeDictAsUrl(opts)
        );
		
        return url;
    }
	
    EditUriBackendConfig.builders['aliyunoss'] = function (scope) {
        var opts = {
            'oss-endpoint': scope.oss_endpoint,
            'oss-region': scope.oss_region,
            'oss-access-key-id': scope.oss_access_key_id,
            'oss-access-key-secret': scope.oss_access_key_secret,
            'oss-bucket-name': scope.oss_bucket_name
        };

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, false);

        var url = AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path || '',
            AppUtils.encodeDictAsUrl(opts)
        );

        return url;
    }

    EditUriBackendConfig.builders['smb'] = function (scope) {
        var opts = {
            'transport': scope.Transport,
            'auth-domain': scope.Domain
        };

        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);
        // Remove trailing and leading slashes
        if (scope.ShareName) 
            scope.ShareName = scope.ShareName.replace(/^[/\\]+/, '').replace(/[/\\]+$/, '');
        
        if (scope.Path)
            scope.Path = scope.Path.replace(/^[/\\]+/, '').replace(/[/\\]+$/, '');
        else 
            scope.Path = '';

        return AppUtils.format('{0}://{1}/{2}/{3}/{4}',
            scope.Backend.Key,
            scope.Server,
            scope.ShareName,
            scope.Path,
            AppUtils.encodeDictAsUrl(opts)
        );
    }

    EditUriBackendConfig.builders['cifs'] = EditUriBackendConfig.builders['smb'];

    EditUriBackendConfig.builders['filen'] = function (scope) {
        var opts = {};
        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);
        // Remove trailing and leading slashes        
        if (scope.Path)
            scope.Path = scope.Path.replace(/^[/\\]+/, '').replace(/[/\\]+$/, '');
        else 
            scope.Path = '';

        return AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path,
            AppUtils.encodeDictAsUrl(opts)
        );
    }

    EditUriBackendConfig.builders['internxt'] = EditUriBackendConfig.builders['filen'];

    EditUriBackendConfig.builders['filejump'] = function (scope) {
        var opts = {};
        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);
        // Remove trailing and leading slashes        
        if (scope.Path)
            scope.Path = scope.Path.replace(/^[/\\]+/, '').replace(/[/\\]+$/, '');
        else 
            scope.Path = '';        

        if (scope.UsernamePasswordAuth)
        {
            delete opts['api-token'];
        }
        else
        {
            opts['api-token'] = scope.ApiToken;
            delete opts['auth-username'];
            delete opts['auth-password'];
        }

        return AppUtils.format('{0}://{1}{2}',
            scope.Backend.Key,
            scope.Path,
            AppUtils.encodeDictAsUrl(opts)
        );
    }    

    EditUriBackendConfig.validaters['smb'] = function (scope, continuation) {
        if (EditUriBackendConfig.require_server(scope)
            && EditUriBackendConfig.require_username(scope)
            && EditUriBackendConfig.require_field(scope, 'ShareName', gettextCatalog.getString('Share name')))
            continuation();
    };

    EditUriBackendConfig.validaters['smb'] = EditUriBackendConfig.validaters['cifs'];
    
    EditUriBackendConfig.validaters['filen'] = function (scope, continuation) {
        if (EditUriBackendConfig.require_username_and_password(scope))
            EditUriBackendConfig.recommend_path(scope, continuation);
    };

    EditUriBackendConfig.validaters['internxt'] = EditUriBackendConfig.validaters['filen'];

    EditUriBackendConfig.validaters['filejump'] = function (scope, continuation) {
        if (scope.UsernamePasswordAuth)
        {
            if (EditUriBackendConfig.require_username_and_password(scope))
                EditUriBackendConfig.recommend_path(scope, continuation);
        }
        else
        {
            if (EditUriBackendConfig.require_field(scope, 'ApiToken', gettextCatalog.getString('API Token')))
                EditUriBackendConfig.recommend_path(scope, continuation);
        }
    };

    EditUriBackendConfig.validaters['file'] = function (scope, continuation) {
        if (EditUriBackendConfig.require_path(scope))
            continuation();
    };

    EditUriBackendConfig.validaters['ftp'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_server(scope) &&
            EditUriBackendConfig.require_field(scope, 'Username', gettextCatalog.getString('Username'));

        if (res)
            EditUriBackendConfig.recommend_path(scope, function () {
                if ((scope.Password || '').trim().length == 0)
                    EditUriBackendConfig.show_warning_dialog(gettextCatalog.getString('It is possible to connect to some FTP without a password.\nAre you sure your FTP server supports password-less logins?'), continuation);
                else
                    continuation();
            });
    };

    EditUriBackendConfig.validaters['aftp'] = EditUriBackendConfig.validaters['ftp'];

    EditUriBackendConfig.validaters['ssh'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_server(scope) &&
            EditUriBackendConfig.require_username(scope);

        if (res)
            EditUriBackendConfig.recommend_path(scope, continuation);
    };
    
    EditUriBackendConfig.validaters['webdav'] = function (scope, continuation) {
        var res = EditUriBackendConfig.require_server(scope);
        
        if (res)
            EditUriBackendConfig.recommend_username(scope, () => {
                EditUriBackendConfig.recommend_path(scope, continuation);
            });
    };

    EditUriBackendConfig.validaters['tahoe'] = EditUriBackendConfig.validaters['ssh'];

    EditUriBackendConfig.validaters['pcloud'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_server(scope) &&
            EditUriBackendConfig.require_field(scope, 'AuthID', gettextCatalog.getString('AuthID'));

        if (res)
            EditUriBackendConfig.recommend_path(scope, function() {
                continuation();
            });
    };
    
    EditUriBackendConfig.validaters['authid-base'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_field(scope, 'AuthID', gettextCatalog.getString('AuthID'));

        if (res)
            EditUriBackendConfig.recommend_path(scope, function() {
                
                continuation();
            });
    };

    EditUriBackendConfig.validaters['googledrive'] = EditUriBackendConfig.validaters['authid-base'];
    EditUriBackendConfig.validaters['gcs']         = EditUriBackendConfig.validaters['authid-base'];
    EditUriBackendConfig.validaters['jottacloud']  = EditUriBackendConfig.validaters['authid-base'];
    EditUriBackendConfig.validaters['box']         = EditUriBackendConfig.validaters['authid-base'];
    EditUriBackendConfig.validaters['dropbox']     = EditUriBackendConfig.validaters['authid-base'];
    EditUriBackendConfig.validaters['onedrive']    = EditUriBackendConfig.validaters['authid-base'];
    EditUriBackendConfig.validaters['onedrivev2']  = EditUriBackendConfig.validaters['authid-base'];
    EditUriBackendConfig.validaters['sharepoint']  = EditUriBackendConfig.validaters['authid-base'];
    EditUriBackendConfig.validaters['pcloud']      = EditUriBackendConfig.validaters['pcloud'];
    
    EditUriBackendConfig.validaters['msgroup'] = function (scope, continuation) {

        EditUriBackendConfig.validaters['authid-base'](scope, function () {
            var res =
                EditUriBackendConfig.recommend_field(scope, 'msgroup_group_email', gettextCatalog.getString('Group email'), gettextCatalog.getString('unless you are explicitly specifying --group-id'), continuation);

            if (res)
                continuation();
        });
    };

    EditUriBackendConfig.validaters['azure'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_field(scope, 'Username', gettextCatalog.getString('Account name')) &&
            EditUriBackendConfig.require_field(scope, 'Password', gettextCatalog.getString('Access Key')) &&
            EditUriBackendConfig.require_field(scope, 'Path', gettextCatalog.getString('Container name'));

        if (res)
            continuation();
    };

    EditUriBackendConfig.validaters['openstack'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_field(scope, 'Username', gettextCatalog.getString('Username')) &&
            EditUriBackendConfig.require_field(scope, 'Path', gettextCatalog.getString('Bucket name'));

        if (res && (scope['openstack_server'] || '').trim().length == 0 && (scope['openstack_server_custom'] || '').trim().length == 0)
            res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('You must select or fill in the AuthURI'));

        if (((scope.openstack_version) || '').trim() == 'v3') {
            if (res && (scope.Password || '').trim().length == 0)
                res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('You must enter a password to use v3 API'));

            if (res && ((scope.openstack_domainname) || '').trim().length == 0)
                res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('You must enter a domain name to use v3 API'));

            if (res && ((scope.openstack_tenantname) || '').trim().length == 0)
                res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('You must enter a tenant (aka project) name to use v3 API'));

            if (res && (scope.openstack_apikey || '').trim().length != 0)
                res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('Openstack API key are not supported in v3 keystone API'));


        } else {

            if (((scope.openstack_apikey) || '').trim().length == 0) {

                if (res && (scope.Password || '').trim().length == 0)
                    res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('You must enter either a password or an API key'));

                if (res && ((scope.openstack_tenantname) || '').trim().length == 0)
                    res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('You must enter a tenant name if you do not provide an API key'));

            } else {
                if (res && (scope.Password || '').trim().length != 0)
                    res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('You must enter either a password or an API key, not both'));
            }
        }
        if (res)
            continuation();
    };

    EditUriBackendConfig.validaters['s3'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_field(scope, 'Server', gettextCatalog.getString('Bucket name')) &&
            EditUriBackendConfig.require_field(scope, 'Username', gettextCatalog.getString('AWS Access ID')) &&
            EditUriBackendConfig.require_field(scope, 'Password', gettextCatalog.getString('AWS Access Key'));

        if (res && (scope['s3_server'] || '').trim().length == 0 && (scope['s3_server_custom'] || '').trim().length == 0)
            res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('You must select or fill in the server'));


        if (res) {

            function checkUsernamePrefix() {
                if (scope.Server.toLowerCase().indexOf(scope.Username.toLowerCase()) != 0 && (scope.s3_bucket_check_name != scope.Server || scope.s3_bucket_check_user != scope.Username)) {
                    DialogService.dialog(gettextCatalog.getString('Adjust bucket name?'), gettextCatalog.getString('To prevent bucket naming conflicts, it is recommended to prepend your account ID to the bucket name. Prepend automatically?'), [gettextCatalog.getString('Cancel'), gettextCatalog.getString('No'), gettextCatalog.getString('Yes')], function (ix) {
                        if (ix == 2)
                            scope.Server = scope.Username.toLowerCase() + '-' + scope.Server;
                        if (ix == 1 || ix == 2) {
                            scope.s3_bucket_check_name = scope.Server;
                            scope.s3_bucket_check_user = scope.Username;
                            continuation();
                        }
                    });
                } else {
                    continuation();
                }
            }

            function checkLowerCase() {
                if (scope.Server.toLowerCase() != scope.Server) {
                    DialogService.dialog(gettextCatalog.getString('Adjust bucket name?'), gettextCatalog.getString('The bucket name should be all lower-case, convert automatically?'), [gettextCatalog.getString('Cancel'), gettextCatalog.getString('No'), gettextCatalog.getString('Yes')], function (ix) {
                        if (ix == 2)
                            scope.Server = scope.Server.toLowerCase();

                        if (ix == 1 || ix == 2)
                            checkUsernamePrefix();
                    });
                } else {
                    checkUsernamePrefix();
                }
            };

            checkLowerCase();
        }
    };

    EditUriBackendConfig.validaters['b2'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_field(scope, 'Server', gettextCatalog.getString('Bucket name')) &&
            EditUriBackendConfig.require_field(scope, 'Username', gettextCatalog.getString('B2 Cloud Storage Account ID')) &&
            EditUriBackendConfig.require_field(scope, 'Password', gettextCatalog.getString('B2 Cloud Storage Application Key'));

        if (res) {
            var re = new RegExp('[^A-Za-z0-9-]');
            var bucketname = scope['Server'] || '';
            var ix = bucketname.search(/[^A-Za-z0-9-]/g);

            if (ix >= 0) {
                EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('The \'{{fieldname}}\' field contains an invalid character: {{character}} (value: {{value}}, index: {{pos}})', {
                    value: bucketname[ix].charCodeAt(),
                    pos: ix,
                    character: bucketname[ix],
                    fieldname: gettextCatalog.getString('Bucket name')
                }));
                res = false;
            }
        }

        if (res) {
            var pathname = scope['Path'] || '';
            for (var i = pathname.length - 1; i >= 0; i--) {
                var char = pathname.charCodeAt(i);

                if (char == '\\'.charCodeAt(0) || char == 127 || char < 32) {
                    EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('The \'{{fieldname}}\' field contains an invalid character: {{character}} (value: {{value}}, index: {{pos}})', {
                        value: char,
                        pos: i,
                        character: pathname[i],
                        fieldname: gettextCatalog.getString('Path')
                    }));
                    res = false;
                    break;
                }
            }
        }

        if (res)
            continuation();
    };

    EditUriBackendConfig.validaters['mega'] = function (scope, continuation) {
        scope.Path = scope.Path || '';
        var res =
            EditUriBackendConfig.require_field(scope, 'Username', gettextCatalog.getString('Username')) &&
            EditUriBackendConfig.require_field(scope, 'Password', gettextCatalog.getString('Password'));

        if (res)
            continuation();
    };
	
	EditUriBackendConfig.validaters['storj'] = function (scope, continuation) {
		var res = true;
		
		if(res && !scope['storj_auth_method']){
			res = EditUriBackendConfig.require_field(scope, 'storj_auth_method', gettextCatalog.getString('Authentication method'));
		}

		if(res && scope['storj_auth_method'] == 'Access grant'){
			res = EditUriBackendConfig.require_field(scope, 'storj_shared_access', gettextCatalog.getString('storj_shared_access')) &&
				  EditUriBackendConfig.require_field(scope, 'storj_bucket', gettextCatalog.getString('Bucket name'));
		}
		
		if(res && scope['storj_auth_method'] == 'API key'){
			res = EditUriBackendConfig.require_field(scope, 'storj_api_key', gettextCatalog.getString('API key')) &&
				  EditUriBackendConfig.require_field(scope, 'storj_secret', gettextCatalog.getString('Encryption passphrase')) &&
				  EditUriBackendConfig.require_field(scope, 'storj_bucket', gettextCatalog.getString('Bucket name'));
		}
		
		if(res && scope['storj_auth_method'] == 'API key' && !scope['storj_satellite']){
			res = EditUriBackendConfig.require_field(scope, 'storj_satellite_custom', gettextCatalog.getString('Custom Satellite'));
		}

		if(res && scope['storj_auth_method'] == 'API key' && scope['storj_secret'] != scope['storj_secret_verify'])
			res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('The encryption passphrases do not match'));
		
		var re = new RegExp('^([a-z0-9]+([a-z0-9-][a-z0-9])*)+(.[a-z0-9]+([a-z0-9-][a-z0-9])*)*$');
		if(res && scope['storj_bucket'] && (!re.test(scope['storj_bucket']) || !(scope['storj_bucket'].length > 2 && scope['storj_bucket'].length < 64))){
			res = EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('Bucket name can only be between 3 and 63 characters long and contain only lower-case characters, numbers, periods and dashes'));
		}
		
		if (res)
            continuation();
    };
	
    EditUriBackendConfig.validaters['rclone'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_field(scope, 'Server', gettextCatalog.getString('Remote Repository')) &&
            EditUriBackendConfig.require_field(scope, 'Path', gettextCatalog.getString('Remote Path'));

        if (res)
            continuation();
    };

	EditUriBackendConfig.validaters['cos'] = function (scope, continuation) {
		var res =
            EditUriBackendConfig.require_field(scope, 'cos_app_id', gettextCatalog.getString('cos_app_id')) &&
            EditUriBackendConfig.require_field(scope, 'cos_secret_id', gettextCatalog.getString('cos_secret_id')) &&
            EditUriBackendConfig.require_field(scope, 'cos_secret_key', gettextCatalog.getString('cos_secret_key')) &&
            EditUriBackendConfig.require_field(scope, 'cos_region', gettextCatalog.getString('cos_region')) &&
            EditUriBackendConfig.require_field(scope, 'cos_bucket', gettextCatalog.getString('cos_bucket'));
			
		if (res)
            continuation();
    };
	
    EditUriBackendConfig.validaters['aliyunoss'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_field(scope, 'oss_endpoint', gettextCatalog.getString('oss_endpoint')) &&
            EditUriBackendConfig.require_field(scope, 'oss_access_key_id', gettextCatalog.getString('oss_access_key_id')) &&
            EditUriBackendConfig.require_field(scope, 'oss_access_key_secret', gettextCatalog.getString('oss_access_key_secret')) &&
            EditUriBackendConfig.require_field(scope, 'oss_region', gettextCatalog.getString('oss_region')) &&
            EditUriBackendConfig.require_field(scope, 'oss_bucket_name', gettextCatalog.getString('oss_bucket_name'));

        if (res)
            continuation();
    };

    EditUriBackendConfig.validaters['e2'] = function (scope, continuation) {
        var res =
            EditUriBackendConfig.require_field(scope, 'Username', gettextCatalog.getString('IDrive e2 Access Key ID')) &&
            EditUriBackendConfig.require_field(scope, 'Password', gettextCatalog.getString('IDrive e2 Access Key Secret')) &&
            EditUriBackendConfig.require_field(scope, 'Server', gettextCatalog.getString('Bucket name'));

        if (res) {
            var re = new RegExp('[^A-Za-z0-9-]');
            var bucketname = scope['Server'] || '';
            var ix = bucketname.search(/[^A-Za-z0-9-]/g);

            if (ix >= 0) {
                EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('The \'{{fieldname}}\' field contains an invalid character: {{character}} (value: {{value}}, index: {{pos}})', {
                    value: bucketname[ix].charCodeAt(),
                    pos: ix,
                    character: bucketname[ix],
                    fieldname: gettextCatalog.getString('Bucket name')
                }));
                res = false;
            }
        }

        if (res) {
            var pathname = scope['Path'] || '';
            for (var i = pathname.length - 1; i >= 0; i--) {
                var char = pathname.charCodeAt(i);

                if (char == '\\'.charCodeAt(0) || char == 127 || char < 32) {
                    EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('The \'{{fieldname}}\' field contains an invalid character: {{character}} (value: {{value}}, index: {{pos}})', {
                        value: char,
                        pos: i,
                        character: pathname[i],
                        fieldname: gettextCatalog.getString('Path')
                    }));
                    res = false;
                    break;
                }
            }
        }

        if (res)
            continuation();
    };

    // Nextcloud and ownCloud keep the files of a user under this WebDAV path
    var NEXTCLOUD_FILES_PATH = /^remote\.php\/dav\/files\/([^/]+)\/?(.*)$/;

    // Yandex Disk serves WebDAV on one fixed host, always over SSL
    var YANDEX_DISK_HOST = 'webdav.yandex.ru';
    var YANDEX_DISK_HOSTS = [YANDEX_DISK_HOST, 'webdav.yandex.com'];

    // A WebDAV url on the Yandex Disk host opens in the Yandex Disk form, and a WebDAV url to
    // the files of the user it signs in as opens in the Nextcloud form
    EditUriBackendConfig.alternates['webdav'] = function (parts) {
        if (YANDEX_DISK_HOSTS.indexOf((parts['server-name'] || '').toLowerCase()) >= 0)
            return 'yandex';

        var match = NEXTCLOUD_FILES_PATH.exec(parts['server-path'] || '');
        if (match == null || parts['--auth-username'] == null)
            return null;

        var user;
        try {
            user = decodeURIComponent(match[1]);
        } catch (e) {
            return null;
        }

        return user == parts['--auth-username'] ? 'nextcloud' : null;
    };

    // The path can be encoded in the url, depending on what wrote it
    var webdav_source_text = function (parts, path) {
        try {
            path = decodeURIComponent(path || '');
        } catch (e) {
        }
        return (parts['server-name'] || '') + (path ? '/' + path : '');
    };

    EditUriBackendConfig.sources['webdav'] = function (parts) {
        return webdav_source_text(parts, parts['server-path']);
    };

    // The path to the files of the user is the same for every folder, so only the folder is shown
    EditUriBackendConfig.sources['nextcloud'] = function (parts) {
        return webdav_source_text(parts, NEXTCLOUD_FILES_PATH.exec(parts['server-path'])[2]);
    };

    EditUriBackendConfig.loaders['nextcloud'] = function (scope) {
        // A destination that was not a WebDAV one before uses SSL, as Nextcloud and ownCloud
        // servers on the internet do; a stored WebDAV url keeps its own setting
        if (!/^webdavs?:\/\//i.test(scope.uri || ''))
            scope.UseSSL = true;
    };

    EditUriBackendConfig.parsers['nextcloud'] = function (scope, module, server, path, port, options) {
        var match = NEXTCLOUD_FILES_PATH.exec(options['server-path'] || '');
        scope.Path = match == null ? '' : match[2];
    };

    EditUriBackendConfig.builders['nextcloud'] = function (scope) {
        var opts = {};
        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);

        var folder = (scope.Path || '').replace(/^[/\\]+/, '');

        return AppUtils.format('webdav://{0}{1}/remote.php/dav/files/{2}/{3}{4}',
            scope.Server || '',
            (scope.Port || '') == '' ? '' : ':' + scope.Port,
            encodeURIComponent(scope.Username || ''),
            folder,
            AppUtils.encodeDictAsUrl(opts)
        );
    };

    EditUriBackendConfig.validaters['nextcloud'] = function (scope, continuation) {
        if (EditUriBackendConfig.require_server(scope) && EditUriBackendConfig.require_username_and_password(scope))
            EditUriBackendConfig.recommend_path(scope, continuation);
    };

    // RAID 0 spreads the remote files over two or more destinations. Each destination is a
    // full url in its own numbered option, numbered from one without gaps
    var RAID0_DESTINATION_PREFIX = 'raid0-destination-';
    var RAID0_MAX_DESTINATIONS = 10;

    // The server sends a stored destination as a row of asterisks, and puts the stored url back
    // by the number of its option when the backup is saved
    var raid0_is_masked = function (url) {
        return /^\*{4,}$/.test((url || '').trim());
    };

    // The number of the last destination that the server still holds as asterisks, or 0
    var raid0_last_masked = function (destinations) {
        var last = 0;
        for (var i = 0; i < destinations.length; i++)
            if (raid0_is_masked(destinations[i].url))
                last = i + 1;
        return last;
    };

    EditUriBackendConfig.loaders['raid0'] = function (scope) {
        if (scope.raid0_destinations == null || scope.raid0_destinations.length == 0)
            scope.raid0_destinations = [{ url: '' }, { url: '' }];

        scope.raid0_max_destinations = RAID0_MAX_DESTINATIONS;
        scope.raid0_add = function () {
            if (scope.raid0_destinations.length < RAID0_MAX_DESTINATIONS)
                scope.raid0_destinations.push({ url: '' });
        };
        // Removing a destination before a stored one would give the stored one another number,
        // and the server would then put a different url back
        scope.raid0_can_remove = function (index) {
            return scope.raid0_destinations.length > 2 && index >= raid0_last_masked(scope.raid0_destinations);
        };
        scope.raid0_remove = function (index) {
            if (scope.raid0_can_remove(index))
                scope.raid0_destinations.splice(index, 1);
        };
    };

    EditUriBackendConfig.parsers['raid0'] = function (scope, module, server, port, path, options) {
        var destinations = [];
        for (var i = 1; i <= RAID0_MAX_DESTINATIONS; i++) {
            var key = '--' + RAID0_DESTINATION_PREFIX + i;
            if ((options[key] || '') != '')
                destinations.push({ url: options[key] });
            delete options[key];
        }

        while (destinations.length < 2)
            destinations.push({ url: '' });

        scope.raid0_destinations = destinations;
    };

    EditUriBackendConfig.builders['raid0'] = function (scope) {
        var opts = {};
        EditUriBackendConfig.merge_in_advanced_options(scope, opts, false);

        // The fields are the destinations; numbered options left in the advanced options would add to them
        for (var k in opts)
            if (k.indexOf(RAID0_DESTINATION_PREFIX) == 0)
                delete opts[k];

        // Each destination keeps the number of its place in the list, so a stored destination sent
        // as asterisks keeps its number. Empty places are only allowed after the last destination
        var destinations = scope.raid0_destinations || [];
        for (var n = 0; n < destinations.length; n++) {
            var url = (destinations[n].url || '').trim();
            if (url != '')
                opts[RAID0_DESTINATION_PREFIX + (n + 1)] = url;
        }

        return AppUtils.format('{0}://{1}', scope.Backend.Key, AppUtils.encodeDictAsUrl(opts));
    };

    EditUriBackendConfig.validaters['raid0'] = function (scope, continuation) {
        var destinations = scope.raid0_destinations || [];
        var count = 0;
        for (var n = 0; n < destinations.length; n++)
            if ((destinations[n].url || '').trim() != '')
                count = n + 1;

        if (count < 2)
            return EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('RAID 0 needs at least two destinations'));

        for (var i = 0; i < count; i++) {
            var url = (destinations[i].url || '').trim();
            var number = i + 1;
            if (url == '')
                return EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('Destination {{number}} is empty. Fill it in, or remove it', { number: number }));
            if (raid0_is_masked(url))
                continue;
            if (!/^[a-z0-9+.-]+:\/\//i.test(url))
                return EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('Destination {{number}} is not a URL', { number: number }));
            if (/^raid0:\/\//i.test(url))
                return EditUriBackendConfig.show_error_dialog(gettextCatalog.getString('Destination {{number}} is itself a RAID destination, which is not supported', { number: number }));
        }

        continuation();
    };

    // The mail folder can have any character in it, so it is encoded in the url
    var imap_encode_folder = function (folder) {
        return (folder || '').replace(/^\/+/, '').split('/').map(encodeURIComponent).join('/');
    };

    var imap_decode_folder = function (path) {
        try {
            return decodeURIComponent(path || '');
        } catch (e) {
            return path;
        }
    };

    EditUriBackendConfig.sources['imap'] = function (parts) {
        var folder = imap_decode_folder(parts['server-path']);
        return parts['server-name'] + (folder == '' ? '' : '/' + folder);
    };

    EditUriBackendConfig.loaders['imap'] = function (scope) {
        // A new source starts with SSL
        if ((scope.uri || '') == '')
            scope.UseSSL = true;
    };

    EditUriBackendConfig.parsers['imap'] = function (scope, module, server, path) {
        scope.Path = imap_decode_folder(path);
    };

    EditUriBackendConfig.builders['imap'] = function (scope) {
        return EditUriBackendConfig.defaultbuilder(angular.extend({}, scope, { Path: imap_encode_folder(scope.Path) }));
    };

    EditUriBackendConfig.validaters['imap'] = function (scope, continuation) {
        if (EditUriBackendConfig.require_server(scope) && EditUriBackendConfig.require_username_and_password(scope))
            continuation();
    };

    // The url of a database source has no server part, so everything is an option with the type as
    // its prefix. The fields are the options with a field in the form, in the order they are
    // written to the url, and the mode is the one the server uses when the url has none
    var register_database_source = function (key, fields, defaultSslMode) {
        var certificate = fields[fields.length - 1];

        var scope_name = function (field) {
            return key + '_' + field.replace(/-/g, '_');
        };

        EditUriBackendConfig.sources[key] = function (parts) {
            return (parts['--' + key + '-host'] || '') + '/' + (parts['--' + key + '-database'] || '');
        };

        EditUriBackendConfig.loaders[key] = function (scope) {
            scope[scope_name('sslmode')] = scope[scope_name('sslmode')] || defaultSslMode;
            scope[scope_name('uses_certificate')] = function () {
                return (scope[scope_name('sslmode')] || '').indexOf('verify') == 0 || (scope[scope_name(certificate)] || '') != '';
            };
        };

        EditUriBackendConfig.parsers[key] = function (scope, module, server, path, port, options) {
            fields.forEach(function (field) {
                var name = '--' + key + '-' + field;
                scope[scope_name(field)] = options[name];
                delete options[name];
            });
            scope[scope_name('sslmode')] = scope[scope_name('sslmode')] || defaultSslMode;
        };

        EditUriBackendConfig.builders[key] = function (scope) {
            var advanced = {};
            EditUriBackendConfig.merge_in_advanced_options(scope, advanced, false);
            // Set by the form of another type, and not an option here
            delete advanced['use-ssl'];

            var opts = {};
            fields.forEach(function (field) {
                var value = scope[scope_name(field)];
                if ((value || '') != '')
                    opts[key + '-' + field] = value;
            });
            for (var k in advanced)
                if (opts[k] == null)
                    opts[k] = advanced[k];

            return key + '://' + AppUtils.encodeDictAsUrl(opts);
        };

        EditUriBackendConfig.validaters[key] = function (scope, continuation) {
            if (EditUriBackendConfig.require_field(scope, scope_name('host'), gettextCatalog.getString('Server')) &&
                EditUriBackendConfig.require_field(scope, scope_name('database'), gettextCatalog.getString('Database')) &&
                EditUriBackendConfig.require_field(scope, scope_name('username'), gettextCatalog.getString('Username')))
                continuation();
        };
    };

    register_database_source('postgresql', ['host', 'port', 'database', 'username', 'password', 'sslmode', 'sslrootcert-content'], 'require');
    register_database_source('mysql', ['host', 'port', 'database', 'username', 'password', 'sslmode', 'sslca-content'], 'required');

    EditUriBackendConfig.loaders['yandex'] = function (scope) {
        scope.UseSSL = true;
    };

    EditUriBackendConfig.parsers['yandex'] = function (scope) {
        scope.UseSSL = true;
    };

    EditUriBackendConfig.builders['yandex'] = function (scope) {
        var opts = {};
        EditUriBackendConfig.merge_in_advanced_options(scope, opts, true);
        // Yandex Disk only accepts SSL, even if the advanced options turn it off
        opts['use-ssl'] = 'true';

        var folder = (scope.Path || '').replace(/^[/\\]+/, '');

        return AppUtils.format('webdav://{0}/{1}{2}',
            YANDEX_DISK_HOST,
            folder,
            AppUtils.encodeDictAsUrl(opts)
        );
    };

    EditUriBackendConfig.validaters['yandex'] = function (scope, continuation) {
        if (EditUriBackendConfig.require_username_and_password(scope))
            EditUriBackendConfig.recommend_path(scope, continuation);
    };
});
