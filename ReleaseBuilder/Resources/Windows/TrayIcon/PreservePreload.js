// Keeps a preload.json in the install folder across a major upgrade.
//
// The previous version is removed early (RemoveExistingProducts runs before
// InstallInitialize), and its uninstall deletes preload.json from the install
// folder, as the packages remove the file that INSTALL_PRELOAD=true copies
// there. A file the user placed there is deleted with it, and the new version
// does not put it back unless INSTALL_PRELOAD=true is given again.
//
// SavePreloadJson runs right before RemoveExistingProducts and keeps the
// content of the file in PRELOAD_BACKUP. It is an immediate action, so it runs
// non-elevated and can only read the file, which the users of the machine can.
// RestorePreloadJson runs deferred and elevated after InstallFiles, and writes
// the content back into the install folder of the new version, unless a file
// is already there (one copied with INSTALL_PRELOAD=true wins).
//
// preload.json can hold secrets, so the properties that carry the content are
// listed in MsiHiddenProperties and are not written to the install log. A
// failure leaves the install as it was before: the file is lost, but the
// install does not fail.
//
// This version removes the file itself with DeletePreloadJson, only when the
// product is removed and not when it is removed by an upgrade, so upgrades
// from this version on leave the file as it is. The restore is only needed
// when upgrading from an older version, whose uninstall deletes the file.
//
// The package tells the script where to look with these properties:
//   PRELOAD_FOLDER_PROPERTY   - the Program Files folder property of the package
//   PRELOAD_FOLDER_NAME       - the name of the default install folder
//   PRELOAD_LOCATION_KEY      - the HKLM key with the InstallLocation value
//                               that the previous version recorded
//   PRELOAD_LOCATION_VIEW     - "64" to read the 64-bit registry view

var FILE_NAME = "preload.json";

// Writes a line to the install log
function log(text) {
    try {
        var record = Session.Installer.CreateRecord(1);
        record.StringData(1) = "PreservePreload: " + text;
        Session.Message(0x04000000, record);
    } catch (e) {
    }
}

function withSlash(dir) {
    return dir.charAt(dir.length - 1) == "\\" ? dir : dir + "\\";
}

// Reads the install folder that the previous version recorded, or "" if there is none
function readRecordedLocation() {
    try {
        var key = Session.Property("PRELOAD_LOCATION_KEY");
        if (!key)
            return "";

        var locator = new ActiveXObject("WbemScripting.SWbemLocator");
        var ctx = null;
        if (Session.Property("PRELOAD_LOCATION_VIEW") == "64") {
            ctx = new ActiveXObject("WbemScripting.SWbemNamedValueSet");
            ctx.Add("__ProviderArchitecture", 64);
            ctx.Add("__RequiredArchitecture", true);
        }
        var services = locator.ConnectServer(".", "root\\default", "", "", null, null, 0, ctx);
        var provider = services.Get("StdRegProv");
        var inParams = provider.Methods_.Item("GetStringValue").InParameters.SpawnInstance_();
        inParams.hDefKey = 0x80000002; // HKLM
        inParams.sSubKeyName = key;
        inParams.sValueName = "InstallLocation";
        var result = provider.ExecMethod_("GetStringValue", inParams, 0, ctx);
        return result.ReturnValue == 0 && result.sValue ? result.sValue : "";
    } catch (e) {
        return "";
    }
}

// The folders the previous version can be installed in, the most specific first
function candidateFolders() {
    var folders = [];
    var add = function (dir) {
        if (dir)
            folders.push(withSlash(dir));
    };

    // A folder given on the command line, or picked up by the UI sequence
    add(Session.Property("INSTALLLOCATION"));
    add(Session.Property("PREVIOUS_INSTALLLOCATION"));
    // The folder recorded by the previous version (AppSearch has not run yet
    // in the execute sequence when the UI sequence did not run)
    add(readRecordedLocation());
    // The default folder
    var programFiles = Session.Property(Session.Property("PRELOAD_FOLDER_PROPERTY"));
    if (programFiles)
        add(withSlash(programFiles) + Session.Property("PRELOAD_FOLDER_NAME"));

    return folders;
}

// Immediate action, before RemoveExistingProducts
function SavePreloadJson() {
    try {
        // Only the content read here is written back, never a value given on the command line
        Session.Property("PRELOAD_BACKUP") = "";
        if (!Session.Property("PREVIOUSVERSIONSINSTALLED"))
            return;

        var fso = new ActiveXObject("Scripting.FileSystemObject");
        var folders = candidateFolders();
        for (var i = 0; i < folders.length; i++) {
            var path = folders[i] + FILE_NAME;
            if (!fso.FileExists(path))
                continue;

            var stream = new ActiveXObject("ADODB.Stream");
            stream.Type = 1; // binary
            stream.Open();
            var data = null;
            try {
                stream.LoadFromFile(path);
                if (stream.Size > 0)
                    data = stream.Read();
            } finally {
                stream.Close();
            }

            if (data == null) {
                log("Found an empty " + path + ", nothing to keep");
                return;
            }

            var element = new ActiveXObject("MSXML2.DOMDocument").createElement("b");
            element.dataType = "bin.base64";
            element.nodeTypedValue = data;
            Session.Property("PRELOAD_BACKUP") = element.text;
            log("Keeping " + path + " for the upgrade");
            return;
        }
    } catch (e) {
        log("Could not read preload.json: " + e.message);
    }
}

// Deferred action, after InstallFiles. CustomActionData is "<install folder>|<base64 content>".
function RestorePreloadJson() {
    try {
        var data = Session.Property("CustomActionData");
        var sep = data.indexOf("|");
        if (sep <= 0 || sep == data.length - 1)
            return;

        var path = withSlash(data.substring(0, sep)) + FILE_NAME;
        var fso = new ActiveXObject("Scripting.FileSystemObject");
        if (fso.FileExists(path)) {
            log(path + " is there, so the kept file is not written");
            return;
        }

        var element = new ActiveXObject("MSXML2.DOMDocument").createElement("b");
        element.dataType = "bin.base64";
        element.text = data.substring(sep + 1);

        var stream = new ActiveXObject("ADODB.Stream");
        stream.Type = 1; // binary
        stream.Open();
        try {
            stream.Write(element.nodeTypedValue);
            stream.SaveToFile(path, 1); // adSaveCreateNotExist
        } finally {
            stream.Close();
        }
        log("Restored " + path);
    } catch (e) {
        log("Could not restore preload.json: " + e.message);
    }
}

// Deferred action, when the product is removed and not upgraded. CustomActionData is the install folder.
function DeletePreloadJson() {
    try {
        var folder = Session.Property("CustomActionData");
        if (!folder)
            return;

        var path = withSlash(folder) + FILE_NAME;
        var fso = new ActiveXObject("Scripting.FileSystemObject");
        if (!fso.FileExists(path))
            return;

        fso.DeleteFile(path, true);
        log("Deleted " + path);
    } catch (e) {
        log("Could not delete preload.json: " + e.message);
    }
}
