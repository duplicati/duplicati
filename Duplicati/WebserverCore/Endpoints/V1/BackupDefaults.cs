// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
// 
// Permission is hereby granted, free of charge, to any person obtaining a 
// copy of this software and associated documentation files (the "Software"), 
// to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, 
// and/or sell copies of the Software, and to permit persons to whom the 
// Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in 
// all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS 
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, 
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER 
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING 
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.
using Duplicati.Library.Common.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Duplicati.Library.RestAPI;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.WebserverCore.Abstractions;
using Microsoft.AspNetCore.Mvc;

namespace Duplicati.WebserverCore.Endpoints.V1;

public class BackupDefaults : IEndpointV1
{
    private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType<BackupDefaults>();

    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/backupdefaults", ([FromServices] Connection connection, [FromServices] IHttpContextAccessor http) =>
        {
            http.HttpContext!.Response.ContentType = "application/json";
            return Execute(connection);
        })
        .RequireAuthorization();
    }

    private static string Execute(Connection connection)
    {
        // Start with a scratch object. The global options are listed so the client can show
        // what a new backup inherits, which does not need the values of the secrets
        var o = new JsonObject
        {
            ["ApplicationOptions"] = new JsonArray(
                connection.Settings.Select(n =>
                {
                    var setting = JsonSerializer.SerializeToNode(n, Serializer.JsonOptions)!;
                    setting[nameof(n.Value)] = Connection.MaskPasswordOption(n.Name, n.Value);
                    return setting;
                }).ToArray()
            )
        };

        try
        {
            // Add built-in defaults
            using (var s = new StreamReader(typeof(BackupDefaultsResourceMarker).Assembly.GetManifestResourceStream(typeof(BackupDefaultsResourceMarker), "newbackup.json")!))
                Merge(o, Parse(s.ReadToEnd()));
        }
        catch (Exception e)
        {
            Library.Logging.Log.WriteErrorMessage(LOGTAG, "BackupDefaultsError", e, "Failed to locate embeded backup defaults");
        }

        try
        {
            // Add install defaults/overrides, if present
            var path = SystemIO.IO_OS.PathCombine(Library.AutoUpdater.UpdaterManager.INSTALLATIONDIR, "newbackup.json");
            if (File.Exists(path))
                Merge(o, Parse(File.ReadAllText(path)));
        }
        catch (Exception e)
        {
            Library.Logging.Log.WriteErrorMessage(LOGTAG, "BackupDefaultsError", e, "Failed to process newbackup.json");
        }

        return o.ToJsonString(Serializer.JsonOptions);
    }

    /// <summary>
    /// Parses a file with defaults, which can be written by hand
    /// </summary>
    internal static JsonObject Parse(string text)
        => JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })!.AsObject();

    /// <summary>
    /// Merges values into an object: nested objects are merged, lists are appended and other values replaced.
    /// Null values are ignored.
    /// </summary>
    /// <param name="target">The object to change</param>
    /// <param name="source">The values to add</param>
    internal static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (name, value) in source)
        {
            if (value == null && target.ContainsKey(name))
                continue;

            switch (target[name], value)
            {
                case (JsonObject targetObject, JsonObject sourceObject):
                    Merge(targetObject, sourceObject);
                    break;
                case (JsonArray targetArray, JsonArray sourceArray):
                    foreach (var item in sourceArray)
                        targetArray.Add(item?.DeepClone());
                    break;
                default:
                    target[name] = value?.DeepClone();
                    break;
            }
        }
    }
}
