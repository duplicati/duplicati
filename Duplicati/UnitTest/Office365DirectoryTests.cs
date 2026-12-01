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

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.Office365;
using Duplicati.Proprietary.Office365.SourceItems;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Backs up and restores the Microsoft Entra ID directory of a simulated tenant
/// </summary>
[NonParallelizable]
public class Office365DirectoryTests
{
    private const string GRAPH = "https://graph.simulated.test";
    private const string V1 = "/v1.0";
    private const string DELETED_ITEMS = "/v1.0/directory/deletedItems";
    private const string DELETED_POLICIES = "/beta/identity/conditionalAccess/deletedItems/policies";
    private const string DELETED_LOCATIONS = "/beta/identity/conditionalAccess/deletedItems/namedLocations";

    /// <summary>
    /// Answers the Graph requests for the directory of a simulated tenant. The directory is
    /// kept as the JSON objects of each collection, so that a request the provider makes is
    /// answered from its path alone and the fake needs to know nothing of the object types.
    /// </summary>
    private sealed class FakeDirectory : HttpMessageHandler
    {
        /// <summary>
        /// The objects of each collection, by the path that lists it
        /// </summary>
        public readonly Dictionary<string, List<JsonObject>> Collections = new();
        /// <summary>
        /// The single objects, by their path
        /// </summary>
        public readonly Dictionary<string, JsonObject> Singletons = new();
        /// <summary>
        /// The IDs of the referenced objects, by the path of the reference collection
        /// </summary>
        public readonly Dictionary<string, List<string>> References = new();
        /// <summary>
        /// The deleted objects with the collection they were in, by the path of the deleted items
        /// </summary>
        public readonly Dictionary<string, List<(string Collection, JsonObject Object)>> DeletedItems = new()
        {
            [DELETED_ITEMS] = [],
            [DELETED_POLICIES] = [],
            [DELETED_LOCATIONS] = [],
        };
        /// <summary>
        /// The path prefixes that are answered with an access denied error
        /// </summary>
        public readonly HashSet<string> Refused = [];
        /// <summary>
        /// The path prefixes that are answered as features the tenant has no license for
        /// </summary>
        public readonly HashSet<string> Unlicensed = [];
        /// <summary>
        /// The actions posted to an object, such as assigning a license
        /// </summary>
        public readonly List<(string Path, JsonObject Body)> Actions = [];
        /// <summary>
        /// The requests that changed the directory
        /// </summary>
        public readonly List<string> Changes = [];
        /// <summary>
        /// The requests the fake has no answer for
        /// </summary>
        public readonly List<string> UnexpectedRequests = [];
        /// <summary>
        /// Whether batch requests are answered
        /// </summary>
        public bool BatchSupported = true;
        /// <summary>
        /// The number of batch requests received
        /// </summary>
        public int BatchRequests;
        /// <summary>
        /// The number of requests received that were not part of a batch
        /// </summary>
        public int DirectRequests;
        /// <summary>
        /// How many more times a request, given as the method and the path, is answered with a server error
        /// </summary>
        public readonly Dictionary<string, int> ServerErrors = [];
        /// <summary>
        /// The number of times a request that has server errors set up was received
        /// </summary>
        public readonly Dictionary<string, int> ServerErrorRequests = [];

        private int _nextId;

        public FakeDirectory()
        {
            // Every collection and policy the provider reads exists, and is empty
            foreach (var collection in DirectoryCollections.All)
                Collections[V1 + collection.ListUrl.Split('?')[0]] = [];

            foreach (var policy in DirectoryCollections.Policies)
                if (policy.IsCollection)
                    Collections[V1 + policy.Url] = [];
                else
                    Singletons[V1 + policy.Url] = new JsonObject { ["id"] = policy.Name };

            Collections[$"{V1}/roleManagement/directory/roleEligibilityScheduleRequests"] = [];
        }

        public List<JsonObject> Users => Collections[$"{V1}/users"];
        public List<JsonObject> Groups => Collections[$"{V1}/groups"];
        public List<JsonObject> Applications => Collections[$"{V1}/applications"];
        public List<JsonObject> ServicePrincipals => Collections[$"{V1}/servicePrincipals"];
        public List<JsonObject> NamedLocations => Collections[$"{V1}/identity/conditionalAccess/namedLocations"];
        public List<JsonObject> Policies => Collections[$"{V1}/identity/conditionalAccess/policies"];
        public List<JsonObject> RoleAssignments => Collections[$"{V1}/roleManagement/directory/roleAssignments"];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            lock (Collections)
            {
                DirectRequests++;
                var (status, content) = Handle(request.Method.Method, request.RequestUri!.PathAndQuery, string.IsNullOrEmpty(body) ? null : JsonNode.Parse(body));

                var failing = $"{request.Method.Method} {Uri.UnescapeDataString(request.RequestUri!.AbsolutePath)}";
                if (ServerErrors.TryGetValue(failing, out var remaining))
                {
                    ServerErrorRequests[failing] = ServerErrorRequests.GetValueOrDefault(failing) + 1;
                    if (remaining > 0)
                    {
                        ServerErrors[failing] = remaining - 1;
                        (status, content) = Error(HttpStatusCode.InternalServerError, "generalException", "Unexpected response from the back-end service.");
                    }
                }
                var response = new HttpResponseMessage(status);
                if (content != null)
                    response.Content = new StringContent(content.ToJsonString(), Encoding.UTF8, "application/json");
                return response;
            }
        }

        private static string Parent(string path) => path[..path.LastIndexOf('/')];
        private static string Last(string path) => path[(path.LastIndexOf('/') + 1)..];
        private static JsonObject? Find(List<JsonObject> items, string id) => items.FirstOrDefault(x => x["id"]?.GetValue<string>() == id);
        private static JsonObject List(IEnumerable<JsonNode> items)
            => new() { ["@odata.context"] = $"{GRAPH}/v1.0/$metadata#collection", ["value"] = new JsonArray(items.Select(x => x.DeepClone()).ToArray()) };
        private static (HttpStatusCode, JsonNode?) Error(HttpStatusCode status, string code, string message)
            => (status, new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

        private (HttpStatusCode Status, JsonNode? Content) Handle(string method, string pathAndQuery, JsonNode? body)
        {
            var path = Uri.UnescapeDataString(pathAndQuery.Split('?')[0]);

            if (method == "POST" && path == $"{V1}/$batch")
            {
                // A batch is one request, whatever it holds
                DirectRequests--;
                BatchRequests++;
                if (!BatchSupported)
                    return Error(HttpStatusCode.NotFound, "BadRequest", "Batching is not supported");

                var responses = new JsonArray();
                foreach (var item in body!["requests"]!.AsArray())
                {
                    var (status, content) = Handle(item!["method"]!.GetValue<string>(), V1 + item["url"]!.GetValue<string>(), null);
                    responses.Add(new JsonObject { ["id"] = item["id"]!.GetValue<string>(), ["status"] = (int)status, ["body"] = content });
                }
                return (HttpStatusCode.OK, new JsonObject { ["responses"] = responses });
            }

            if (Refused.Any(x => path.StartsWith(x, StringComparison.Ordinal)))
                return Error(HttpStatusCode.Forbidden, "Authorization_RequestDenied", "Insufficient privileges to complete the operation.");

            if (Unlicensed.Any(x => path.StartsWith(x, StringComparison.Ordinal)))
                return Error(HttpStatusCode.BadRequest, "AadPremiumLicenseRequired", "The tenant needs to have Microsoft Entra ID P2 or Microsoft Entra ID Governance license.");

            if (method != "GET")
                Changes.Add($"{method} {path}");

            // Adding a reference, or setting a single one such as the manager
            if (path.EndsWith("/$ref", StringComparison.Ordinal) && (method == "POST" || method == "PUT"))
            {
                var references = References.TryGetValue(Parent(path), out var existing) ? existing : References[Parent(path)] = [];
                var id = Last(body!["@odata.id"]!.GetValue<string>());
                if (method == "PUT")
                    references.Clear();
                else if (references.Contains(id))
                    return Error(HttpStatusCode.BadRequest, "Request_BadRequest", "One or more added object references already exist for the following modified properties: 'members'.");

                references.Add(id);
                return (HttpStatusCode.NoContent, null);
            }

            // The deleted items
            foreach (var (root, deleted) in DeletedItems)
            {
                if (!path.StartsWith(root + "/", StringComparison.Ordinal))
                    continue;

                var rest = path[(root.Length + 1)..];
                var id = rest.Split('/')[0];
                var index = deleted.FindIndex(x => x.Object["id"]!.GetValue<string>() == id);
                if (index < 0)
                    return Error(HttpStatusCode.NotFound, "Request_ResourceNotFound", $"Resource '{id}' does not exist");

                if (method == "GET" && rest == id)
                    return (HttpStatusCode.OK, deleted[index].Object.DeepClone());

                if (method == "POST" && rest == $"{id}/restore")
                {
                    var (collection, restored) = deleted[index];
                    deleted.RemoveAt(index);
                    Collections[collection].Add(restored);
                    return (HttpStatusCode.OK, restored.DeepClone());
                }
            }

            if (Collections.TryGetValue(path, out var items))
            {
                if (method == "GET")
                    return (HttpStatusCode.OK, List(items));
                if (method == "POST")
                    return Create(path, items, body!.AsObject());
            }

            if (method == "GET" && Singletons.TryGetValue(path, out var singleton))
                return (HttpStatusCode.OK, singleton.DeepClone());

            if (method == "GET" && References.TryGetValue(path, out var ids))
                return (HttpStatusCode.OK, List(ids.Select(x => new JsonObject { ["@odata.type"] = "#microsoft.graph.user", ["id"] = x, ["displayName"] = $"Name of {x}" })));

            // A service principal by the ID of its application
            var byAppId = Regex.Match(path, @"^/v1\.0/servicePrincipals\(appId='([^']+)'\)$");
            if (method == "GET" && byAppId.Success)
                return ServicePrincipals.FirstOrDefault(x => x["appId"]?.GetValue<string>() == byAppId.Groups[1].Value) is { } principal
                    ? (HttpStatusCode.OK, principal.DeepClone())
                    : Error(HttpStatusCode.NotFound, "Request_ResourceNotFound", "Resource does not exist");

            // An object of a collection
            if (Collections.TryGetValue(Parent(path), out var siblings))
            {
                var found = Find(siblings, Last(path));
                if (method == "GET")
                    return found == null
                        ? Error(HttpStatusCode.NotFound, "Request_ResourceNotFound", $"Resource '{Last(path)}' does not exist")
                        : (HttpStatusCode.OK, found.DeepClone());

                if (method == "PATCH")
                {
                    // Updating an authentication context that does not exist creates it
                    if (found == null && Parent(path).EndsWith("/authenticationContextClassReferences", StringComparison.Ordinal))
                        siblings.Add(found = new JsonObject { ["id"] = Last(path) });
                    if (found == null)
                        return Error(HttpStatusCode.NotFound, "Request_ResourceNotFound", $"Resource '{Last(path)}' does not exist");

                    foreach (var (name, value) in body!.AsObject())
                        found[name] = value?.DeepClone();
                    return (HttpStatusCode.NoContent, null);
                }
            }

            // Something below an object: a related collection, or an action
            if (Collections.TryGetValue(Parent(Parent(path)), out var owners) && Find(owners, Last(Parent(path))) != null)
            {
                if (method == "GET")
                    return (HttpStatusCode.OK, List([]));

                if (method == "POST" && Last(path) is "assignLicense" or "updateAllowedCombinations")
                {
                    Actions.Add((path, body!.AsObject()));
                    return (HttpStatusCode.OK, new JsonObject());
                }

                if (method == "POST")
                    return Create(path, Collections[path] = [], body!.AsObject());
            }

            UnexpectedRequests.Add($"{method} {path}");
            return Error(HttpStatusCode.NotFound, "Request_ResourceNotFound", "Unknown request");
        }

        private (HttpStatusCode, JsonNode?) Create(string path, List<JsonObject> items, JsonObject body)
        {
            var created = (JsonObject)body.DeepClone();
            if (created["id"] == null)
                created["id"] = $"new-{++_nextId}";
            if (path == $"{V1}/applications")
                created["appId"] = $"new-app-{_nextId}";

            items.Add(created);
            return (HttpStatusCode.Created, created.DeepClone());
        }
    }

    /// <summary>
    /// Builds a path from its segments, ending with a separator for a folder
    /// </summary>
    private static string P(bool folder, params string[] segments)
        => string.Join(Path.DirectorySeparatorChar, segments) + (folder ? Path.DirectorySeparatorChar.ToString() : "");

    private static Dictionary<string, string?> Options()
        => new()
        {
            ["office365-tenant-id"] = "tenant",
            ["office365-client-id"] = "client",
            ["office365-client-secret"] = "secret",
            ["office365-graph-base-url"] = GRAPH,
            ["store-metadata-content-in-database"] = "true",
        };

    private static JsonObject Json(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>
    /// A file of the directory as the source provider presents it
    /// </summary>
    private sealed record SourceFile(ISourceProviderEntry Entry, Dictionary<string, string?> Metadata);

    /// <summary>
    /// Lists the files below an entry, by their path with forward slashes
    /// </summary>
    private static async Task ListFilesAsync(ISourceProviderEntry folder, Dictionary<string, SourceFile> result)
    {
        await foreach (var entry in folder.Enumerate(CancellationToken.None))
        {
            if (entry.IsFolder)
                await ListFilesAsync(entry, result);
            else
                // The provider is mounted at the root, so the paths start with a separator
                result[entry.Path.Replace(Path.DirectorySeparatorChar, '/').TrimStart('/')] = new SourceFile(entry, await entry.GetMinorMetadata(CancellationToken.None));
        }
    }

    private static async Task<string> ReadAsync(SourceFile file)
    {
        using var stream = await file.Entry.OpenRead(CancellationToken.None);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    /// <summary>
    /// Enumerates the directory of the simulated tenant the way a backup does
    /// </summary>
    /// <param name="graph">The simulated tenant</param>
    /// <param name="read">Reads from the files found, while the provider is alive</param>
    /// <param name="minimumLevel">The lowest level of the messages to return</param>
    /// <returns>The messages written at that level or above</returns>
    private static async Task<List<LogEntry>> EnumerateDirectoryAsync(FakeDirectory graph, LogMessageType minimumLevel, Func<Dictionary<string, SourceFile>, Task> read)
    {
        var options = Options();
        options["office365-included-root-types"] = "Directory";

        var messages = new List<LogEntry>();
        using (Log.StartIsolatingScope(true))
        using (Log.StartScope(messages.Add, x => x.Level >= minimumLevel))
        using (Office365TestSupport.UseGraphHandler(graph))
        using (var provider = new SourceProvider("office365://", "", options))
        {
            var files = new Dictionary<string, SourceFile>();
            await foreach (var root in provider.EnumerateAsync(CancellationToken.None))
                await ListFilesAsync(root, files);

            await read(files);
        }

        return messages;
    }

    /// <summary>
    /// Restores entries into the directory, the way the restore hands them to the provider
    /// </summary>
    /// <param name="graph">The simulated tenant</param>
    /// <param name="extraOptions">Options to add to those of the restore</param>
    /// <param name="entries">The restored files with their item type, the ID of their object, and their content</param>
    /// <returns>The warnings and errors written during the restore</returns>
    private static async Task<List<LogEntry>> RestoreDirectoryAsync(FakeDirectory graph, Dictionary<string, string?> extraOptions, IEnumerable<(string[] Path, SourceItemType Type, string Id, string Content)> entries)
    {
        var options = Options();
        options["overwrite"] = "true";
        foreach (var (key, value) in extraOptions)
            options[key] = value;

        var messages = new List<LogEntry>();
        using (Log.StartIsolatingScope(true))
        using (Log.StartScope(messages.Add, x => x.Level >= LogMessageType.Warning))
        using (Office365TestSupport.UseGraphHandler(graph))
        using (var provider = new RestoreProvider($"office365://{Uri.EscapeDataString(P(true, "directory"))}", options))
        {
            await provider.Initialize(CancellationToken.None);
            Assert.That(provider.RestoreTarget?.Type, Is.EqualTo(SourceItemType.MetaRootDirectory), "The restore target is the directory");

            foreach (var (segments, type, id, content) in entries)
            {
                var path = P(false, ["directory", .. segments]);
                using (var stream = await provider.OpenWrite(path, CancellationToken.None))
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(content));

                var metadata = new Dictionary<string, string?> { ["o365:v"] = "1", ["o365:Type"] = type.ToString(), ["o365:Id"] = id, ["o365:Name"] = $"Name of {id}" };
                await provider.WriteMetadata(path, metadata, false, false, false, CancellationToken.None);
            }

            await provider.Finalize(null, true, CancellationToken.None);
        }

        return messages;
    }

    private static readonly Dictionary<string, string?> NO_EXTRA_OPTIONS = new();

    private static IEnumerable<string> Errors(IEnumerable<LogEntry> messages)
        => messages.Where(x => x.Level == LogMessageType.Error).Select(x => x.FormattedMessage);

    [Test]
    [Category("Office365")]
    public void DirectoryIsNotIncludedByDefault()
    {
        var parsed = OptionsHelper.ParseAndValidateOptions("office365://", Options());
        Assert.That(parsed.IncludedRootTypes, Does.Not.Contain(Office365MetaType.Directory), "Existing backups do not start reading the directory");
        Assert.That(parsed.IncludedDirectoryTypes, Is.EquivalentTo(Enum.GetValues<Office365DirectoryType>()), "Every part of the directory is read once it is included");
    }

    [Test]
    [Category("Office365")]
    public async Task DirectoryIsEnumeratedAsOneFilePerObject()
    {
        var graph = new FakeDirectory();
        graph.Users.Add(Json("""{"id":"u1","displayName":"Ada","userPrincipalName":"ada@example.com","createdDateTime":"2024-01-01T00:00:00Z","manager":{"@odata.type":"#microsoft.graph.user","id":"u2"},"manager@odata.context":"ctx","accountEnabled":true}"""));
        graph.Users.Add(Json("""{"id":"u2","displayName":"Bo","userPrincipalName":"bo@example.com","accountEnabled":true}"""));
        graph.Groups.Add(Json("""{"id":"g1","displayName":"Staff","securityEnabled":true,"mailEnabled":false,"groupTypes":[]}"""));
        graph.References[$"{V1}/groups/g1/members"] = ["u2", "u1"];
        graph.Policies.Add(Json("""{"id":"p1","displayName":"Require MFA","state":"enabled"}"""));
        graph.Refused.Add($"{V1}/devices");

        string user = "", members = "", owners = "";
        var paths = new List<string>();
        Dictionary<string, string?> userMetadata = new(), membersMetadata = new();
        var messages = await EnumerateDirectoryAsync(graph, LogMessageType.Warning, async files =>
        {
            paths.AddRange(files.Keys);
            user = await ReadAsync(files["directory/users/u1/user.json"]);
            members = await ReadAsync(files["directory/groups/g1/members.json"]);
            owners = await ReadAsync(files["directory/groups/g1/owners.json"]);
            userMetadata = files["directory/users/u1/user.json"].Metadata;
            membersMetadata = files["directory/groups/g1/members.json"].Metadata;
        });

        Assert.That(graph.UnexpectedRequests, Is.Empty);
        Assert.That(paths, Is.SupersetOf(new[]
        {
            "directory/users/u1/user.json",
            "directory/users/u2/user.json",
            "directory/groups/g1/group.json",
            "directory/groups/g1/members.json",
            "directory/groups/g1/owners.json",
            "directory/conditionalAccessPolicies/p1.json",
            "directory/policies/authorizationPolicy.json",
            "directory/policies/groupSettings.json",
        }));
        Assert.That(paths.Where(x => x.StartsWith("directory/devices/", StringComparison.Ordinal)), Is.Empty);

        var parsedUser = Json(user);
        Assert.That(parsedUser.Select(x => x.Key), Is.EqualTo(new[] { "accountEnabled", "createdDateTime", "displayName", "id", "manager", "userPrincipalName" }), "The properties are in name order and the annotations are left out");
        Assert.That(parsedUser["manager"]!["id"]!.GetValue<string>(), Is.EqualTo("u2"));
        Assert.That(parsedUser["manager"]!["@odata.type"]!.GetValue<string>(), Is.EqualTo("#microsoft.graph.user"), "The type of a referenced object is kept");
        Assert.That(userMetadata["o365:Type"], Is.EqualTo("DirectoryUserObject"));
        Assert.That(userMetadata["o365:Id"], Is.EqualTo("u1"));
        Assert.That(userMetadata["o365:Name"], Is.EqualTo("Ada"));

        Assert.That(JsonNode.Parse(members)!.AsArray().Select(x => x!["id"]!.GetValue<string>()), Is.EqualTo(new[] { "u1", "u2" }), "The members are in ID order");
        Assert.That(membersMetadata["o365:Type"], Is.EqualTo("DirectoryGroupMembers"), "The members of a directory group are not picked up by the group content restore");
        Assert.That(membersMetadata["o365:Id"], Is.EqualTo("g1"));
        Assert.That(JsonNode.Parse(owners)!.AsArray(), Is.Empty);

        Assert.That(messages.Select(x => x.FormattedMessage), Has.Exactly(1).Contains("devices"), "A collection that is refused is reported once");
        Assert.That(messages, Has.Count.EqualTo(1));
    }

    [Test]
    [Category("Office365")]
    public async Task MissingLicenseIsNotAWarning()
    {
        var graph = new FakeDirectory();
        graph.Users.Add(Json("""{"id":"u1","displayName":"Ada","userPrincipalName":"ada@example.com","accountEnabled":true}"""));
        graph.Unlicensed.Add($"{V1}/roleManagement/directory/roleEligibilitySchedules");
        graph.Unlicensed.Add($"{V1}/policies/roleManagementPolicies");
        graph.Refused.Add($"{V1}/devices");

        var paths = new List<string>();
        var messages = await EnumerateDirectoryAsync(graph, LogMessageType.Information, files =>
        {
            paths.AddRange(files.Keys);
            return Task.CompletedTask;
        });

        Assert.That(graph.UnexpectedRequests, Is.Empty);
        Assert.That(paths, Does.Contain("directory/users/u1/user.json"), "The rest of the directory is backed up");
        Assert.That(paths.Where(x => x.StartsWith("directory/roleEligibilitySchedules/", StringComparison.Ordinal)), Is.Empty);

        var warnings = messages.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.FormattedMessage).ToList();
        Assert.That(warnings, Has.Count.EqualTo(1), "Only the collection that lacks a permission is a warning");
        Assert.That(warnings[0], Does.Contain("devices"));

        var notLicensed = messages.Where(x => x.Id == "DirectoryCollectionNotLicensed").ToList();
        Assert.That(notLicensed.Select(x => x.Level), Is.All.EqualTo(LogMessageType.Information));
        Assert.That(notLicensed.Select(x => x.FormattedMessage), Has.Exactly(1).Contains("roleEligibilitySchedules"), "A collection the tenant has no license for is reported once");
        Assert.That(notLicensed.Select(x => x.FormattedMessage), Has.Exactly(1).Contains("roleManagementPolicies"));
        Assert.That(notLicensed, Has.Count.EqualTo(2));
    }

    [Test]
    [Category("Office365")]
    public async Task UnchangedDirectoryObjectIsStoredAsTheSameContent()
    {
        var first = new FakeDirectory();
        first.Groups.Add(Json("""{"id":"g1","displayName":"Staff","description":"All staff"}"""));
        first.References[$"{V1}/groups/g1/members"] = ["u1", "u2", "u3"];

        // The same directory, returned in another order and from another request
        var second = new FakeDirectory();
        second.Groups.Add(Json("""{"@odata.id":"groups/g1","description":"All staff","displayName":"Staff","id":"g1"}"""));
        second.References[$"{V1}/groups/g1/members"] = ["u3", "u1", "u2"];

        var content = new List<(string Group, string Members)>();
        foreach (var graph in new[] { first, second })
            await EnumerateDirectoryAsync(graph, LogMessageType.Warning, async files =>
                content.Add((await ReadAsync(files["directory/groups/g1/group.json"]), await ReadAsync(files["directory/groups/g1/members.json"]))));

        Assert.That(content[1], Is.EqualTo(content[0]));
    }

    [Test]
    [Category("Office365")]
    public async Task RelatedCollectionsAreReadInBatches()
    {
        var graph = new FakeDirectory();
        for (var i = 0; i < 5; i++)
        {
            graph.Groups.Add(Json($$"""{"id":"g{{i}}","displayName":"Group {{i}}"}"""));
            graph.References[$"{V1}/groups/g{i}/members"] = [$"u{i}"];
        }

        var members = new List<string>();
        await EnumerateDirectoryAsync(graph, LogMessageType.Warning, async files =>
        {
            var before = graph.DirectRequests;
            var related = files.Where(x => x.Key.StartsWith("directory/groups/", StringComparison.Ordinal) && !x.Key.EndsWith("/group.json", StringComparison.Ordinal)).ToList();
            var read = await Task.WhenAll(related.Select(x => ReadAsync(x.Value)));
            members.AddRange(related.Zip(read).Where(x => x.First.Key.EndsWith("/members.json", StringComparison.Ordinal)).OrderBy(x => x.First.Key, StringComparer.Ordinal).Select(x => x.Second));

            Assert.That(related, Has.Count.EqualTo(10));
            Assert.That(graph.DirectRequests, Is.EqualTo(before), "The members and owners are not requested one by one");
        });

        Assert.That(graph.BatchRequests, Is.EqualTo(1), "The ten collections are read with one batch request");
        Assert.That(members.Select(x => JsonNode.Parse(x)!.AsArray().Single()!["id"]!.GetValue<string>()), Is.EqualTo(new[] { "u0", "u1", "u2", "u3", "u4" }));
        Assert.That(graph.UnexpectedRequests, Is.Empty);
    }

    [Test]
    [Category("Office365")]
    public async Task ServerErrorIsRetriedForReadRequestsOnly()
    {
        var graph = new FakeDirectory();
        graph.Users.Add(Json("""{"id":"u1","displayName":"Ada","userPrincipalName":"ada@example.com","accountEnabled":true}"""));
        graph.Groups.Add(Json("""{"id":"g1","displayName":"Staff"}"""));
        graph.References[$"{V1}/groups/g1/members"] = ["u1"];

        // The listing is answered on the second attempt. The batch is a POST, which is
        // not sent again, so the members are read with a request of their own.
        var listUsers = $"GET {V1}/users";
        var batch = $"POST {V1}/$batch";
        graph.ServerErrors[listUsers] = 1;
        graph.ServerErrors[batch] = 1;

        var paths = new List<string>();
        var members = "";
        var messages = await EnumerateDirectoryAsync(graph, LogMessageType.Warning, async files =>
        {
            paths.AddRange(files.Keys);
            members = await ReadAsync(files["directory/groups/g1/members.json"]);
        });

        Assert.That(paths, Does.Contain("directory/users/u1/user.json"), "The listing that failed once is in the backup");
        Assert.That(graph.ServerErrorRequests[listUsers], Is.GreaterThanOrEqualTo(2), "The read request is sent again");
        Assert.That(graph.ServerErrorRequests[batch], Is.EqualTo(1), "A request that is not a read is not sent again");
        Assert.That(JsonNode.Parse(members)!.AsArray().Single()!["id"]!.GetValue<string>(), Is.EqualTo("u1"));
        Assert.That(messages, Is.Empty);
        Assert.That(graph.UnexpectedRequests, Is.Empty);
    }

    [Test]
    [Category("Office365")]
    public async Task RelatedCollectionsAreReadOneByOneWhenBatchingFails()
    {
        var graph = new FakeDirectory { BatchSupported = false };
        graph.Groups.Add(Json("""{"id":"g1","displayName":"Staff"}"""));
        graph.References[$"{V1}/groups/g1/members"] = ["u1"];

        var members = "";
        var messages = await EnumerateDirectoryAsync(graph, LogMessageType.Warning, async files => members = await ReadAsync(files["directory/groups/g1/members.json"]));

        Assert.That(JsonNode.Parse(members)!.AsArray().Single()!["id"]!.GetValue<string>(), Is.EqualTo("u1"));
        Assert.That(messages, Is.Empty);
    }

    [Test]
    [Category("Office365")]
    public async Task UsersAreUpdatedBroughtBackOrCreated()
    {
        var graph = new FakeDirectory();
        graph.Users.Add(Json("""{"id":"u-existing","displayName":"Renamed since","userPrincipalName":"existing@example.com"}"""));
        graph.DeletedItems[DELETED_ITEMS].Add(($"{V1}/users", Json("""{"id":"u-deleted","displayName":"Deleted","userPrincipalName":"deleted@example.com"}""")));

        var messages = await RestoreDirectoryAsync(graph, NO_EXTRA_OPTIONS, [
            (["users", "u-existing", "user.json"], SourceItemType.DirectoryUserObject, "u-existing",
                """{"id":"u-existing","displayName":"Existing","userPrincipalName":"existing@example.com","mailNickname":"existing","accountEnabled":true,"jobTitle":null,"manager":{"id":"u-gone"},"assignedLicenses":[{"skuId":"sku-direct","disabledPlans":[]},{"skuId":"sku-group","disabledPlans":[]}],"licenseAssignmentStates":[{"skuId":"sku-direct","assignedByGroup":null},{"skuId":"sku-group","assignedByGroup":"g-license"}]}"""),
            (["users", "u-deleted", "user.json"], SourceItemType.DirectoryUserObject, "u-deleted",
                """{"id":"u-deleted","displayName":"Deleted","userPrincipalName":"deleted@example.com","mailNickname":"deleted","accountEnabled":true}"""),
            (["users", "u-gone", "user.json"], SourceItemType.DirectoryUserObject, "u-gone",
                """{"id":"u-gone","displayName":"Gone","userPrincipalName":"gone@example.com","mailNickname":"gone","accountEnabled":true,"createdDateTime":"2024-01-01T00:00:00Z"}"""),
            (["groups", "g-gone", "group.json"], SourceItemType.DirectoryGroupObject, "g-gone",
                """{"id":"g-gone","displayName":"Staff","mailNickname":"staff","mailEnabled":false,"securityEnabled":true,"groupTypes":[],"visibility":null}"""),
            (["groups", "g-gone", "members.json"], SourceItemType.DirectoryGroupMembers, "g-gone",
                """[{"id":"u-existing"},{"id":"u-deleted"},{"id":"u-gone"}]"""),
            (["groups", "g-gone", "owners.json"], SourceItemType.DirectoryGroupOwners, "g-gone",
                """[{"id":"u-gone"}]"""),
        ]);

        Assert.That(Errors(messages), Is.Empty);
        Assert.That(graph.UnexpectedRequests, Is.Empty);

        Assert.That(graph.Users.Select(x => x["id"]!.GetValue<string>()), Is.EquivalentTo(new[] { "u-existing", "u-deleted", "new-1" }));
        Assert.That(graph.DeletedItems[DELETED_ITEMS], Is.Empty, "The deleted user is brought back, which keeps its ID");

        var existing = graph.Users.Single(x => x["id"]!.GetValue<string>() == "u-existing");
        Assert.That(existing["displayName"]!.GetValue<string>(), Is.EqualTo("Existing"), "The existing user is updated from the backup");
        Assert.That(existing.ContainsKey("id") && !existing.ContainsKey("jobTitle"), Is.True, "A property that is empty in the backup is not sent");

        var created = graph.Users.Single(x => x["id"]!.GetValue<string>() == "new-1");
        Assert.That(created["userPrincipalName"]!.GetValue<string>(), Is.EqualTo("gone@example.com"));
        Assert.That(created["passwordProfile"]!["forceChangePasswordNextSignIn"]!.GetValue<bool>(), Is.True);
        Assert.That(created["passwordProfile"]!["password"]!.GetValue<string>(), Has.Length.EqualTo(32));
        Assert.That(created.ContainsKey("createdDateTime"), Is.False, "Only the properties that can be written are sent");

        var group = graph.Groups.Single();
        var groupId = group["id"]!.GetValue<string>();
        Assert.That(graph.References[$"{V1}/groups/{groupId}/members"], Is.EquivalentTo(new[] { "u-existing", "u-deleted", "new-1" }), "The member that was created again is added by its new ID");
        Assert.That(graph.References[$"{V1}/groups/{groupId}/owners"], Is.EqualTo(new[] { "new-1" }));
        Assert.That(graph.References[$"{V1}/users/u-existing/manager"], Is.EqualTo(new[] { "new-1" }), "The manager that was created again is set by its new ID");

        var license = graph.Actions.Single(x => x.Path == $"{V1}/users/u-existing/assignLicense");
        Assert.That(license.Body["addLicenses"]!.AsArray().Select(x => x!["skuId"]!.GetValue<string>()), Is.EqualTo(new[] { "sku-direct" }), "A license inherited from a group is not assigned to the user");

        var warnings = messages.Select(x => x.FormattedMessage).ToList();
        Assert.That(warnings, Has.Exactly(1).Contains("random password"));
        Assert.That(warnings.Any(x => x.Contains(created["passwordProfile"]!["password"]!.GetValue<string>())), Is.False, "The password is not written to the log");
        Assert.That(warnings, Has.Exactly(1).Contains("The group Name of g-gone was created again"));
        Assert.That(warnings, Has.Count.EqualTo(2));
    }

    [Test]
    [Category("Office365")]
    public async Task ObjectsThatCannotBeCreatedAreReported()
    {
        var graph = new FakeDirectory();
        var messages = await RestoreDirectoryAsync(graph, NO_EXTRA_OPTIONS, [
            (["users", "u-synced", "user.json"], SourceItemType.DirectoryUserObject, "u-synced",
                """{"id":"u-synced","displayName":"Synced","userPrincipalName":"synced@example.com","mailNickname":"synced","accountEnabled":true,"onPremisesSyncEnabled":true}"""),
            (["users", "u-guest", "user.json"], SourceItemType.DirectoryUserObject, "u-guest",
                """{"id":"u-guest","displayName":"Guest","userPrincipalName":"guest_other.com#EXT#@example.com","mailNickname":"guest","accountEnabled":true,"userType":"Guest"}"""),
            (["groups", "g-list", "group.json"], SourceItemType.DirectoryGroupObject, "g-list",
                """{"id":"g-list","displayName":"List","mailNickname":"list","mailEnabled":true,"securityEnabled":false,"groupTypes":[]}"""),
            (["devices", "d1", "device.json"], SourceItemType.DirectoryDeviceObject, "d1", """{"id":"d1","displayName":"Laptop"}"""),
            (["policies", "authorizationPolicy.json"], SourceItemType.DirectoryPolicy, "authorizationPolicy", """{"id":"authorizationPolicy"}"""),
        ]);

        Assert.That(Errors(messages), Is.Empty);
        Assert.That(graph.Changes, Is.Empty, "Nothing is written to the directory");
        Assert.That(graph.UnexpectedRequests, Is.Empty);

        var warnings = messages.Select(x => x.FormattedMessage).ToList();
        Assert.That(warnings, Has.Exactly(1).Contains("synchronized from an on-premises directory"));
        Assert.That(warnings, Has.Exactly(1).Contains("has to be invited again"));
        Assert.That(warnings, Has.Exactly(1).Contains("has to be created in Exchange"));
        Assert.That(warnings, Has.Exactly(1).Contains("1 devices, 1 tenant-wide policies"));
        Assert.That(warnings, Has.Count.EqualTo(4), "Every item is accounted for, so none is reported as left over");
    }

    [Test]
    [Category("Office365")]
    public async Task ExistingObjectsAreLeftAloneWhenIgnoringExisting()
    {
        var graph = new FakeDirectory();
        graph.Users.Add(Json("""{"id":"u1","displayName":"Current"}"""));
        graph.Groups.Add(Json("""{"id":"g1","displayName":"Current group"}"""));

        var messages = await RestoreDirectoryAsync(graph, new() { ["office365-ignore-existing"] = "true" }, [
            (["users", "u1", "user.json"], SourceItemType.DirectoryUserObject, "u1",
                """{"id":"u1","displayName":"Backup","userPrincipalName":"u1@example.com","mailNickname":"u1","accountEnabled":true,"manager":{"id":"u2"}}"""),
            (["groups", "g1", "group.json"], SourceItemType.DirectoryGroupObject, "g1", """{"id":"g1","displayName":"Backup group","groupTypes":[]}"""),
            (["groups", "g1", "members.json"], SourceItemType.DirectoryGroupMembers, "g1", """[{"id":"u1"}]"""),
        ]);

        Assert.That(messages.Select(x => x.FormattedMessage), Is.Empty);
        Assert.That(graph.Changes, Is.Empty);
        Assert.That(graph.Users.Single()["displayName"]!.GetValue<string>(), Is.EqualTo("Current"));
    }

    private const string POLICY_IN_BACKUP =
        """{"id":"POLICY_ID","displayName":"Block outside office","state":"enabled","createdDateTime":"2024-01-01T00:00:00Z","conditions":{"users":{"includeUsers":["All"],"excludeUsers":["u-gone"],"includeGroups":null},"locations":{"includeLocations":["All"],"excludeLocations":["loc-gone"]}},"grantControls":{"operator":"OR","builtInControls":["block"],"authenticationStrength":{"id":"strength-1","displayName":"MFA","createdDateTime":"2024-01-01T00:00:00Z"}},"sessionControls":null}""";

    private static (string[] Path, SourceItemType Type, string Id, string Content) PolicyEntry(string id)
        => (["conditionalAccessPolicies", $"{id}.json"], SourceItemType.DirectoryConditionalAccessPolicy, id, POLICY_IN_BACKUP.Replace("POLICY_ID", id));

    [Test]
    [Category("Office365")]
    public async Task ConditionalAccessPolicyComesBackInReportOnlyMode()
    {
        var graph = new FakeDirectory();
        graph.Policies.Add(Json("""{"id":"p-existing","displayName":"Changed since","state":"enabled"}"""));
        graph.DeletedItems[DELETED_POLICIES].Add(($"{V1}/identity/conditionalAccess/policies", Json("""{"id":"p-deleted","displayName":"Deleted","state":"enabled"}""")));

        var messages = await RestoreDirectoryAsync(graph, NO_EXTRA_OPTIONS, [
            (["users", "u-gone", "user.json"], SourceItemType.DirectoryUserObject, "u-gone",
                """{"id":"u-gone","displayName":"Break glass","userPrincipalName":"breakglass@example.com","mailNickname":"breakglass","accountEnabled":true}"""),
            (["namedLocations", "loc-gone.json"], SourceItemType.DirectoryNamedLocation, "loc-gone",
                """{"@odata.type":"#microsoft.graph.ipNamedLocation","id":"loc-gone","displayName":"Office","isTrusted":true,"createdDateTime":"2024-01-01T00:00:00Z","ipRanges":[{"@odata.type":"#microsoft.graph.iPv4CidrRange","cidrAddress":"192.0.2.0/24"}]}"""),
            PolicyEntry("p-existing"),
            PolicyEntry("p-deleted"),
            PolicyEntry("p-gone"),
        ]);

        Assert.That(Errors(messages), Is.Empty);
        Assert.That(graph.UnexpectedRequests, Is.Empty);

        var userId = graph.Users.Single()["id"]!.GetValue<string>();
        var location = graph.NamedLocations.Single();
        var locationId = location["id"]!.GetValue<string>();
        Assert.That(location["@odata.type"]!.GetValue<string>(), Is.EqualTo("#microsoft.graph.ipNamedLocation"), "The kind of location is sent when creating it");
        Assert.That(location.ContainsKey("createdDateTime"), Is.False);

        var existing = graph.Policies.Single(x => x["id"]!.GetValue<string>() == "p-existing");
        Assert.That(existing["displayName"]!.GetValue<string>(), Is.EqualTo("Block outside office"));
        Assert.That(existing["state"]!.GetValue<string>(), Is.EqualTo("enabled"), "A policy that is in place keeps its state");

        var deleted = graph.Policies.Single(x => x["id"]!.GetValue<string>() == "p-deleted");
        Assert.That(deleted["state"]!.GetValue<string>(), Is.EqualTo("enabledForReportingButNotEnabled"));

        var created = graph.Policies.Single(x => x["id"]!.GetValue<string>().StartsWith("new-", StringComparison.Ordinal));
        Assert.That(created["state"]!.GetValue<string>(), Is.EqualTo("enabledForReportingButNotEnabled"));
        Assert.That(created["conditions"]!["users"]!["excludeUsers"]!.AsArray().Single()!.GetValue<string>(), Is.EqualTo(userId), "The excluded account is the one that was created again");
        Assert.That(created["conditions"]!["locations"]!["excludeLocations"]!.AsArray().Single()!.GetValue<string>(), Is.EqualTo(locationId));
        Assert.That(created["conditions"]!["users"]!.AsObject().ContainsKey("includeGroups"), Is.False, "An empty value is left out");
        Assert.That(created["grantControls"]!["authenticationStrength"]!.AsObject().Select(x => x.Key), Is.EqualTo(new[] { "id" }), "The strength is referred to by its ID");
        Assert.That(created.ContainsKey("sessionControls") || created.ContainsKey("createdDateTime"), Is.False);

        Assert.That(messages.Select(x => x.FormattedMessage), Has.Exactly(2).Contains("is restored in report-only mode"));
    }

    [Test]
    [Category("Office365")]
    public async Task ConditionalAccessPolicyKeepsItsStateWhenAskedTo()
    {
        var graph = new FakeDirectory();
        graph.Policies.Add(Json("""{"id":"p-existing","displayName":"Changed since","state":"disabled"}"""));

        var messages = await RestoreDirectoryAsync(graph, new() { ["office365-directory-keep-conditional-access-state"] = "true" }, [
            PolicyEntry("p-existing"),
            PolicyEntry("p-gone"),
        ]);

        Assert.That(Errors(messages), Is.Empty);
        Assert.That(graph.Policies.Select(x => x["state"]!.GetValue<string>()), Is.EqualTo(new[] { "enabled", "enabled" }));
        Assert.That(messages.Select(x => x.FormattedMessage), Has.None.Contains("report-only"));
    }

    private static readonly (string[] Path, SourceItemType Type, string Id, string Content)[] ROLE_ENTRIES =
    [
        (["roleDefinitions", "role-builtin.json"], SourceItemType.DirectoryRoleDefinition, "role-builtin", """{"id":"role-builtin","displayName":"Global Administrator","isBuiltIn":true}"""),
        (["roleDefinitions", "role-custom.json"], SourceItemType.DirectoryRoleDefinition, "role-custom", """{"id":"role-custom","displayName":"Helpdesk reader","isBuiltIn":false,"isEnabled":true,"rolePermissions":[{"allowedResourceActions":["microsoft.directory/users/standard/read"]}]}"""),
        (["roleAssignments", "ra1.json"], SourceItemType.DirectoryRoleAssignment, "ra1", """{"id":"ra1","principalId":"u1","roleDefinitionId":"role-custom","directoryScopeId":"/"}"""),
        (["roleEligibilitySchedules", "re1.json"], SourceItemType.DirectoryRoleEligibilitySchedule, "re1", """{"id":"re1","principalId":"u1","roleDefinitionId":"role-builtin","directoryScopeId":"/administrativeUnits/au1","scheduleInfo":{"startDateTime":"2024-01-01T00:00:00Z","expiration":{"type":"noExpiration","endDateTime":null}}}"""),
        (["roleEligibilitySchedules", "re2.json"], SourceItemType.DirectoryRoleEligibilitySchedule, "re2", """{"id":"re2","principalId":"u1","roleDefinitionId":"role-builtin","directoryScopeId":"/","scheduleInfo":{"expiration":{"type":"afterDateTime","endDateTime":"2024-06-01T00:00:00Z"}}}"""),
    ];

    [Test]
    [Category("Office365")]
    public async Task RoleAssignmentsAreNotRestoredUnlessAskedFor()
    {
        var graph = new FakeDirectory();
        var messages = await RestoreDirectoryAsync(graph, NO_EXTRA_OPTIONS, ROLE_ENTRIES);

        Assert.That(Errors(messages), Is.Empty);
        Assert.That(graph.UnexpectedRequests, Is.Empty);
        Assert.That(graph.RoleAssignments, Is.Empty);
        Assert.That(graph.Collections[$"{V1}/roleManagement/directory/roleEligibilityScheduleRequests"], Is.Empty);
        Assert.That(graph.Collections[$"{V1}/roleManagement/directory/roleDefinitions"].Single()["displayName"]!.GetValue<string>(), Is.EqualTo("Helpdesk reader"), "The custom role itself grants nothing and is restored");
        var skipped = messages.Select(x => x.FormattedMessage).Single(x => x.Contains("role assignments were not restored"));
        Assert.That(skipped, Does.StartWith("3 role assignments"));
        Assert.That(skipped, Does.Contain("--office365-directory-restore-role-assignments"), "The message names the option that restores them");
    }

    [Test]
    [Category("Office365")]
    public async Task RoleAssignmentsAreRestoredWhenAskedFor()
    {
        var graph = new FakeDirectory();
        var messages = await RestoreDirectoryAsync(graph, new() { ["office365-directory-restore-role-assignments"] = "true" }, ROLE_ENTRIES);

        Assert.That(Errors(messages), Is.Empty);
        Assert.That(graph.UnexpectedRequests, Is.Empty);

        var roleId = graph.Collections[$"{V1}/roleManagement/directory/roleDefinitions"].Single()["id"]!.GetValue<string>();
        var assignment = graph.RoleAssignments.Single();
        Assert.That(assignment["roleDefinitionId"]!.GetValue<string>(), Is.EqualTo(roleId), "The assignment refers to the custom role by its new ID");
        Assert.That(assignment["principalId"]!.GetValue<string>(), Is.EqualTo("u1"));
        Assert.That(assignment["directoryScopeId"]!.GetValue<string>(), Is.EqualTo("/"));

        var request = graph.Collections[$"{V1}/roleManagement/directory/roleEligibilityScheduleRequests"].Single();
        Assert.That(request["action"]!.GetValue<string>(), Is.EqualTo("adminAssign"));
        Assert.That(request["directoryScopeId"]!.GetValue<string>(), Is.EqualTo("/administrativeUnits/au1"));
        Assert.That(request["scheduleInfo"]!["expiration"]!["type"]!.GetValue<string>(), Is.EqualTo("noExpiration"), "The eligibility that expired is not restored");
    }

    [Test]
    [Category("Office365")]
    public async Task ApplicationIsCreatedWithItsServicePrincipalAndPermissions()
    {
        var graph = new FakeDirectory();
        graph.ServicePrincipals.Add(Json("""{"id":"sp-graph-here","appId":"app-graph","displayName":"Microsoft Graph"}"""));

        var messages = await RestoreDirectoryAsync(graph, NO_EXTRA_OPTIONS, [
            (["applications", "app-object", "application.json"], SourceItemType.DirectoryApplicationObject, "app-object",
                """{"id":"app-object","appId":"app-old","displayName":"Portal","signInAudience":"AzureADMyOrg","identifierUris":["api://app-old"],"info":{"logoUrl":"https://example.com/logo","termsOfServiceUrl":null},"keyCredentials":[{"keyId":"k1"}],"publisherDomain":"example.com"}"""),
            (["applications", "app-object", "owners.json"], SourceItemType.DirectoryApplicationOwners, "app-object", """[{"id":"u1"}]"""),
            (["applications", "app-object", "federatedIdentityCredentials.json"], SourceItemType.DirectoryApplicationFederatedCredentials, "app-object",
                """[{"id":"fic1","name":"github","issuer":"https://token.actions.githubusercontent.com","subject":"repo:example/portal:ref:refs/heads/main","audiences":["api://AzureADTokenExchange"]}]"""),
            (["servicePrincipals", "sp-old", "servicePrincipal.json"], SourceItemType.DirectoryServicePrincipalObject, "sp-old",
                """{"id":"sp-old","appId":"app-old","displayName":"Portal","accountEnabled":true,"servicePrincipalType":"Application","tags":["WindowsAzureActiveDirectoryIntegratedApp"]}"""),
            // The service principal of an application of Microsoft has another ID in the target
            (["servicePrincipals", "sp-graph", "servicePrincipal.json"], SourceItemType.DirectoryServicePrincipalObject, "sp-graph",
                """{"id":"sp-graph","appId":"app-graph","displayName":"Microsoft Graph","accountEnabled":true}"""),
            (["servicePrincipals", "sp-graph", "appRoleAssignedTo.json"], SourceItemType.DirectoryServicePrincipalAppRoleAssignedTo, "sp-graph",
                """[{"id":"a1","principalId":"sp-old","resourceId":"sp-graph","appRoleId":"role-user-read-all"}]"""),
            (["oauth2PermissionGrants", "grant1.json"], SourceItemType.DirectoryPermissionGrant, "grant1",
                """{"id":"grant1","clientId":"sp-old","consentType":"AllPrincipals","principalId":null,"resourceId":"sp-graph","scope":"User.Read"}"""),
        ]);

        Assert.That(Errors(messages), Is.Empty);
        Assert.That(graph.UnexpectedRequests, Is.Empty);

        var application = graph.Applications.Single();
        var applicationId = application["id"]!.GetValue<string>();
        var appId = application["appId"]!.GetValue<string>();
        Assert.That(appId, Is.Not.EqualTo("app-old"));
        Assert.That(application["identifierUris"]!.AsArray().Single()!.GetValue<string>(), Is.EqualTo($"api://{appId}"), "The identifier URI follows the new application ID");
        Assert.That(application["info"]!.AsObject().ContainsKey("logoUrl"), Is.False);
        Assert.That(application.ContainsKey("keyCredentials") || application.ContainsKey("publisherDomain"), Is.False, "Only the properties that can be written are sent");
        Assert.That(graph.References[$"{V1}/applications/{applicationId}/owners"], Is.EqualTo(new[] { "u1" }));
        Assert.That(graph.Collections[$"{V1}/applications/{applicationId}/federatedIdentityCredentials"].Single()["name"]!.GetValue<string>(), Is.EqualTo("github"));

        var principal = graph.ServicePrincipals.Single(x => x["id"]!.GetValue<string>() != "sp-graph-here");
        var principalId = principal["id"]!.GetValue<string>();
        Assert.That(principal["appId"]!.GetValue<string>(), Is.EqualTo(appId), "The service principal is created for the new application");

        var assignment = graph.Collections[$"{V1}/servicePrincipals/sp-graph-here/appRoleAssignedTo"].Single();
        Assert.That(assignment["principalId"]!.GetValue<string>(), Is.EqualTo(principalId));
        Assert.That(assignment["resourceId"]!.GetValue<string>(), Is.EqualTo("sp-graph-here"), "The permission is granted on the service principal that the target has for the application");

        var grant = graph.Collections[$"{V1}/oauth2PermissionGrants"].Single();
        Assert.That(grant["clientId"]!.GetValue<string>(), Is.EqualTo(principalId));
        Assert.That(grant["resourceId"]!.GetValue<string>(), Is.EqualTo("sp-graph-here"));
        Assert.That(grant.ContainsKey("principalId"), Is.False);

        var warnings = messages.Select(x => x.FormattedMessage).ToList();
        Assert.That(warnings, Has.Exactly(1).Contains($"new application (client) ID {appId}"));
        Assert.That(warnings, Has.Exactly(1).Contains("The service principal Name of sp-old was created again"));
        Assert.That(warnings, Has.Count.EqualTo(2));
    }

    [Test]
    [Category("Office365")]
    public async Task DirectoryObjectsAreNotRestoredToAnotherTarget()
    {
        var graph = new FakeDirectory();
        graph.Groups.Add(Json("""{"id":"g1","displayName":"Team","groupTypes":["Unified"],"mailEnabled":true,"securityEnabled":false}"""));

        var options = Options();
        options["overwrite"] = "true";

        var messages = new List<LogEntry>();
        using (Log.StartIsolatingScope(true))
        using (Log.StartScope(messages.Add, x => x.Level >= LogMessageType.Warning))
        using (Office365TestSupport.UseGraphHandler(graph))
        using (var provider = new RestoreProvider($"office365://{Uri.EscapeDataString(P(true, "groups", "g1"))}", options))
        {
            await provider.Initialize(CancellationToken.None);

            var path = P(false, "groups", "g1", "members.json");
            using (var stream = await provider.OpenWrite(path, CancellationToken.None))
                await stream.WriteAsync(Encoding.UTF8.GetBytes("""[{"id":"u1"}]"""));
            await provider.WriteMetadata(path, new() { ["o365:Type"] = "DirectoryGroupMembers", ["o365:Id"] = "g-other", ["o365:Name"] = "members.json" }, false, false, false, CancellationToken.None);

            await provider.Finalize(null, true, CancellationToken.None);
        }

        Assert.That(graph.Changes, Is.Empty, "The members of a directory group are not added to the target group");
        Assert.That(messages.Select(x => x.FormattedMessage), Has.Exactly(1).Contains("can only be restored to the directory of a tenant"));
    }
}
