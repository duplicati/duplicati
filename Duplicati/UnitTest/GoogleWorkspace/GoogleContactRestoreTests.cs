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
        /// The given names in the directory profiles of the users of the domain, by email address
        /// </summary>
        public readonly Dictionary<string, string> Profiles = [];

        /// <summary>
        /// The number of contacts that are listed before the listing is rejected, or <c>null</c> if it is not
        /// </summary>
        public int? RejectListingAfter;

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            switch (request.Method, request.Path)
            {
                case ("GET", "/v1/people:searchContacts") when !request.Query.ContainsKey("readMask"):
                case ("GET", "/v1/people/me/connections") when !request.Query.ContainsKey("personFields")
                    || int.Parse(request.Query.GetValueOrDefault("pageToken") ?? "0") >= RejectListingAfter:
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
                    if (created["names"] is JsonArray { Count: > 0 } names)
                    {
                        names[0]!["displayName"] = $"Shown {names[0]!["givenName"]}";
                        names[0]!["metadata"] = new JsonObject { ["source"] = new JsonObject { ["type"] = "CONTACT" } };

                        // Google puts the name of a user of the domain before the name of the contact
                        if (Profiles.TryGetValue(created["emailAddresses"]?[0]?["value"]?.GetValue<string>() ?? "", out var profileName))
                            names.Insert(0, new JsonObject
                            {
                                ["givenName"] = profileName,
                                ["metadata"] = new JsonObject { ["primary"] = true, ["source"] = new JsonObject { ["type"] = "DOMAIN_PROFILE" } }
                            });
                    }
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
    private static readonly Person[] PEOPLE =
        [Named("Ann", null, "info@example.com"), Named("Ben", null, "info@example.com"), Named("Ben", null, "ben@example.com")];

    /// <summary>
    /// Builds a contact with a name
    /// </summary>
    /// <param name="given">The given name</param>
    /// <param name="middle">The middle name, if any</param>
    /// <param name="email">The email address</param>
    /// <returns>The contact</returns>
    private static Person Named(string given, string? middle, string email)
        => new()
        {
            Names = [new Name { DisplayName = given, GivenName = given, MiddleName = middle }],
            EmailAddresses = [new EmailAddress { Value = email }]
        };

    /// <summary>
    /// Builds a contact that only has an organization
    /// </summary>
    /// <param name="organization">The name of the organization</param>
    /// <param name="email">The email address</param>
    /// <returns>The contact</returns>
    private static Person Unnamed(string organization, string email)
        => new()
        {
            Organizations = [new Organization { Name = organization }],
            EmailAddresses = [new EmailAddress { Value = email }]
        };

    /// <summary>
    /// Restores contacts
    /// </summary>
    /// <param name="contacts">The simulated contacts of the user</param>
    /// <param name="ignoreExisting">Whether the option to ignore existing items is set</param>
    /// <param name="people">The contacts in the backup</param>
    /// <returns>The ids of the warnings and errors written during the restore</returns>
    private static async Task<IEnumerable<string>> RestoreAsync(FakeContacts contacts, bool ignoreExisting, IReadOnlyList<Person> people)
    {
        var items = people.SelectMany((x, i) => new GoogleRestoreTestSupport.Item[]
        {
            new($"Contacts/person{i}/", "Contact", null, new Dictionary<string, string?>()),
            new($"Contacts/person{i}/content.json", "ContactDetails", JsonSerializer.SerializeToUtf8Bytes(x), new Dictionary<string, string?>()),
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
        Assert.That(await RestoreAsync(contacts, false, PEOPLE), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(PEOPLE.Length), "People who share an email address or a name are different contacts");
        Assert.That(contacts.UploadedPhotos, Is.EquivalentTo(contacts.Contacts.Select(x => x["resourceName"]!.GetValue<string>())));

        Assert.That(await RestoreAsync(contacts, false, PEOPLE), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(PEOPLE.Length));
        Assert.That(contacts.UploadedPhotos, Has.Count.EqualTo(PEOPLE.Length), "A contact that is not restored again keeps its photo");

        Assert.That(await RestoreAsync(contacts, true, PEOPLE), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(PEOPLE.Length * 2), "Existing contacts are not looked for when they are ignored");
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task ContactsAreRestoredWhenTheExistingOnesCannotBeRead()
    {
        var contacts = new FakeContacts { RejectListingAfter = 0 };
        Assert.That(await RestoreAsync(contacts, false, PEOPLE), Is.EqualTo(new[] { "ExistingContactsNotRead" }));
        Assert.That(contacts.Contacts, Has.Count.EqualTo(PEOPLE.Length));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task AllContactsAreRestoredWhenOnlySomeExistingOnesCanBeRead()
    {
        var contacts = new FakeContacts();
        Assert.That(await RestoreAsync(contacts, false, PEOPLE), Is.Empty);

        // The first page is listed and the second is not
        contacts.RejectListingAfter = 2;
        Assert.That(await RestoreAsync(contacts, false, PEOPLE), Is.EqualTo(new[] { "ExistingContactsNotRead" }));
        Assert.That(contacts.Contacts, Has.Count.EqualTo(PEOPLE.Length * 2), "The warning says that existing contacts are restored again, so none is skipped");
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task PeopleWhoDifferByMiddleNameAreDifferentContacts()
    {
        var contacts = new FakeContacts();
        Person[] people = [Named("Ben", "Adam", "info@example.com"), Named("Ben", "Carl", "info@example.com")];

        Assert.That(await RestoreAsync(contacts, false, people[..1]), Is.Empty);
        Assert.That(await RestoreAsync(contacts, false, people), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(2));

        Assert.That(await RestoreAsync(contacts, false, people), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(2));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task ContactsWithoutNameAreToldApartByOrganization()
    {
        var contacts = new FakeContacts();
        Person[] people = [Unnamed("Sales", "info@example.com"), Unnamed("Support", "info@example.com")];

        Assert.That(await RestoreAsync(contacts, false, people[..1]), Is.Empty);
        Assert.That(await RestoreAsync(contacts, false, people), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(2));

        Assert.That(await RestoreAsync(contacts, false, people), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(2));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task IdenticalContactsAreAllRestored()
    {
        var contacts = new FakeContacts();
        Person[] people = [Named("Ann", null, "info@example.com"), Named("Ann", null, "info@example.com")];

        Assert.That(await RestoreAsync(contacts, false, people[..1]), Is.Empty);
        Assert.That(await RestoreAsync(contacts, false, people), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(2), "One existing contact stands for one contact in the backup");

        Assert.That(await RestoreAsync(contacts, false, people), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(2));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task ContactOfAUserOfTheDomainIsNotRestoredAgain()
    {
        var contacts = new FakeContacts();
        contacts.Profiles["ann@example.com"] = "Annabel";
        Person[] people = [Named("Ann", null, "ann@example.com")];

        Assert.That(await RestoreAsync(contacts, false, people), Is.Empty);
        Assert.That(await RestoreAsync(contacts, false, people), Is.Empty);
        Assert.That(contacts.Contacts, Has.Count.EqualTo(1), "The contact is found by its own name, not by the name in the directory profile");
    }
}
