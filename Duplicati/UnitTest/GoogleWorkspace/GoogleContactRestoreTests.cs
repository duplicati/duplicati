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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Google.Apis.PeopleService.v1.Data;
using NUnit.Framework;

namespace Duplicati.UnitTest.GoogleWorkspace;

/// <summary>
/// Restores contacts to a user of a simulated tenant
/// </summary>
[NonParallelizable]
public class GoogleContactRestoreTests
{
    /// <summary>
    /// The contacts of a user, listed in small pages
    /// </summary>
    private sealed class FakeContacts : GoogleRestoreFake
    {
        private const int PAGE_SIZE = 2;

        /// <summary>
        /// The contacts
        /// </summary>
        public readonly List<JsonObject> Contacts = [];

        /// <summary>
        /// The resource names of the contacts a photo was uploaded to
        /// </summary>
        public readonly List<string> UploadedPhotos = [];

        /// <summary>
        /// Whether the contacts cannot be listed
        /// </summary>
        public bool RejectListing;

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            switch (request.Method, request.Path)
            {
                case ("GET", "/v1/people:searchContacts") when !request.Query.ContainsKey("readMask"):
                case ("GET", "/v1/people/me/connections") when RejectListing || !request.Query.ContainsKey("personFields"):
                    return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.BadRequest, "badRequest", "Rejected");

                case ("GET", "/v1/people/me/connections"):
                    var offset = int.Parse(request.Query.GetValueOrDefault("pageToken") ?? "0");
                    return Json(new
                    {
                        connections = Contacts.Skip(offset).Take(PAGE_SIZE),
                        nextPageToken = offset + PAGE_SIZE < Contacts.Count ? (offset + PAGE_SIZE).ToString() : null
                    });

                case ("PATCH", _) when request.Path.EndsWith(":updateContactPhoto", StringComparison.Ordinal):
                    UploadedPhotos.Add(request.Path["/v1/".Length..^":updateContactPhoto".Length]);
                    return Json(new { });

                case ("POST", "/v1/people:createContact"):
                    var created = JsonNode.Parse(request.Body)!.AsObject();
                    // Google shows the name as the locale of the reader has it
                    created["names"]![0]!["displayName"] = $"Shown {created["names"]![0]!["givenName"]}";
                    created["resourceName"] = $"people/new{Contacts.Count}";
                    Contacts.Add(created);
                    return Json(created);

                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// Three people, of whom two share an email address and two share a name
    /// </summary>
    private static readonly (string Name, string Email)[] PEOPLE =
        [("Ann", "info@example.com"), ("Ben", "info@example.com"), ("Ben", "ben@example.com")];

    /// <summary>
    /// Restores the people
    /// </summary>
    /// <returns>The ids of the warnings and errors written during the restore</returns>
    private static async Task<IEnumerable<string>> RestoreAsync(FakeContacts contacts, bool ignoreExisting)
    {
        var items = PEOPLE.SelectMany((x, i) => new GoogleRestoreTestSupport.Item[]
        {
            new($"Contacts/person{i}/", "Contact", null, new Dictionary<string, string?>()),
            new($"Contacts/person{i}/content.json", "ContactDetails", JsonSerializer.SerializeToUtf8Bytes(new Person
            {
                ResourceName = $"people/person{i}",
                Names = [new Name { DisplayName = x.Name, GivenName = x.Name }],
                EmailAddresses = [new EmailAddress { Value = x.Email }]
            }), new Dictionary<string, string?>()),
            new($"Contacts/person{i}/photo-0.jpg", "ContactPhoto", [1, 2, 3], new Dictionary<string, string?>())
        });

        var messages = await GoogleRestoreTestSupport.RestoreAsync(contacts, ignoreExisting, items);
        Assert.That(contacts.UnexpectedRequests, Is.Empty);
        return messages.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.Id);
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task ExistingContactsAreNotRestoredAgain()
    {
        var contacts = new FakeContacts();
        Assert.That(await RestoreAsync(contacts, false), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(PEOPLE.Length), "People who share an email address or a name are different contacts");
        Assert.That(contacts.UploadedPhotos, Is.EquivalentTo(contacts.Contacts.Select(x => x["resourceName"]!.GetValue<string>())));

        Assert.That(await RestoreAsync(contacts, false), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(PEOPLE.Length));
        Assert.That(contacts.UploadedPhotos, Has.Count.EqualTo(PEOPLE.Length), "A contact that is not restored again keeps its photo");

        Assert.That(await RestoreAsync(contacts, true), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(PEOPLE.Length * 2), "Existing contacts are not looked for when they are ignored");
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task ContactsAreRestoredWhenTheExistingOnesCannotBeRead()
    {
        var contacts = new FakeContacts { RejectListing = true };
        Assert.That(await RestoreAsync(contacts, false), Is.EqualTo(new[] { "ExistingContactsNotRead" }));
        Assert.That(contacts.Contacts, Has.Count.EqualTo(PEOPLE.Length));
    }
}
