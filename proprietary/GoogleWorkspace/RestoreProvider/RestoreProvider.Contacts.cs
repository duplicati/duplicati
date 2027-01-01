// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Text.Json;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.GoogleWorkspace.SourceItems;
using Google.Apis.PeopleService.v1.Data;

namespace Duplicati.Proprietary.GoogleWorkspace;

partial class RestoreProvider
{
    private ContactRestoreHelper? _contactRestoreHelper = null;
    internal ContactRestoreHelper ContactRestore => _contactRestoreHelper ??= new ContactRestoreHelper(this);

    internal class ContactRestoreHelper(RestoreProvider Provider)
    {
        private string? _targetUserId = null;
        private bool _hasLoadedTargetInfo = false;

        /// <summary>
        /// The contacts that were there before the restore, by each of their email addresses,
        /// or <c>null</c> if they are not read yet
        /// </summary>
        private Dictionary<string, List<Person>>? _existingContacts = null;

        /// <summary>
        /// The existing contacts that a contact from the backup was found to be. Each one stands for a
        /// single contact from the backup, so that of two identical contacts only one is skipped
        /// when only one is there.
        /// </summary>
        private readonly HashSet<Person> _matchedContacts = new(ReferenceEqualityComparer.Instance);

        public async Task<string?> GetUserIdAndContactsTarget(CancellationToken cancel)
        {
            if (_hasLoadedTargetInfo)
                return _targetUserId;

            var target = Provider.RestoreTarget;
            if (target == null)
                throw new InvalidOperationException("Restore target is not set");

            if (target.Type == SourceItemType.User)
            {
                _targetUserId = target.Metadata.GetValueOrDefault("gsuite:Id");
            }
            else if (target.Type == SourceItemType.UserContacts)
            {
                _targetUserId = target.Metadata.GetValueOrDefault("gsuite:UserId");
            }
            else
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreContactsInvalidTargetType", null, $"Restore target type {target.Type} is not valid for restoring contacts.");
            }

            _hasLoadedTargetInfo = true;

            if (string.IsNullOrWhiteSpace(_targetUserId))
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreContactsMissingUserId", null, $"Missing target userId for restoring contacts.");
                return null;
            }

            return _targetUserId;
        }

        /// <summary>
        /// Cleans contact metadata and removes read-only fields that cannot be sent during creation.
        /// </summary>
        private static void CleanContactMetadata(Person contact)
        {
            // Remove top-level read-only properties
            contact.ResourceName = null;
            contact.ETag = null;
            contact.Metadata = null;
            contact.Photos = null; // Photos are read-only and must be uploaded separately

            // Remove source IDs from fields as they are not allowed during creation
            if (contact.Names != null)
            {
                foreach (var name in contact.Names)
                {
                    name.Metadata = null;
                }
            }
            if (contact.EmailAddresses != null)
            {
                foreach (var email in contact.EmailAddresses)
                {
                    email.Metadata = null;
                }
            }
            if (contact.PhoneNumbers != null)
            {
                foreach (var phone in contact.PhoneNumbers)
                {
                    phone.Metadata = null;
                }
            }
            if (contact.Addresses != null)
            {
                foreach (var address in contact.Addresses)
                {
                    address.Metadata = null;
                }
            }
            if (contact.Organizations != null)
            {
                foreach (var org in contact.Organizations)
                {
                    org.Metadata = null;
                }
            }
            if (contact.ImClients != null)
            {
                foreach (var im in contact.ImClients)
                {
                    im.Metadata = null;
                }
            }
            if (contact.Birthdays != null)
            {
                foreach (var birthday in contact.Birthdays)
                {
                    birthday.Metadata = null;
                }
            }
            if (contact.Biographies != null)
            {
                foreach (var bio in contact.Biographies)
                {
                    bio.Metadata = null;
                }
            }
            if (contact.Nicknames != null)
            {
                foreach (var nickname in contact.Nicknames)
                {
                    nickname.Metadata = null;
                }
            }
            if (contact.Occupations != null)
            {
                foreach (var occupation in contact.Occupations)
                {
                    occupation.Metadata = null;
                }
            }
            if (contact.Relations != null)
            {
                foreach (var relation in contact.Relations)
                {
                    relation.Metadata = null;
                }
            }
            if (contact.Locations != null)
            {
                foreach (var location in contact.Locations)
                {
                    location.Metadata = null;
                }
            }
            if (contact.Events != null)
            {
                foreach (var evt in contact.Events)
                {
                    evt.Metadata = null;
                }
            }
        }

        /// <summary>
        /// Gets the contacts that were there before the restore, by each of their email addresses.
        /// They are only read the first time, so contacts created by the restore are not included.
        /// </summary>
        /// <param name="userId">The user the contacts belong to</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>The contacts, which are none if they cannot be read</returns>
        private async Task<Dictionary<string, List<Person>>> GetExistingContacts(string userId, CancellationToken cancel)
        {
            if (_existingContacts != null)
                return _existingContacts;

            var contacts = new Dictionary<string, List<Person>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var request = Provider._apiHelper.GetPeopleService(userId).People.Connections.List("people/me");
                request.PersonFields = "names,emailAddresses,organizations";
                request.PageSize = 1000;
                do
                {
                    var page = await request.ExecuteAsync(cancel);
                    foreach (var person in page.Connections ?? [])
                        foreach (var email in person.EmailAddresses ?? [])
                        {
                            if (string.IsNullOrWhiteSpace(email.Value))
                                continue;

                            if (!contacts.TryGetValue(email.Value, out var sharing))
                                contacts[email.Value] = sharing = [];
                            sharing.Add(person);
                        }

                    request.PageToken = page.NextPageToken;
                } while (!string.IsNullOrEmpty(request.PageToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Duplicates are better than contacts that are not restored. The contacts that were
                // read are dropped, so the restore does what the warning says for all of them
                contacts.Clear();
                Log.WriteWarningMessage(LOGTAG, "ExistingContactsNotRead", ex, Strings.ExistingContactsNotRead(userId, ex.Message));
            }

            return _existingContacts = contacts;
        }

        /// <summary>
        /// Gets the name of a contact to compare it with another one. The display name depends on
        /// the locale of the reader, so it is only used if the name has no parts. A contact without
        /// a name is told apart by its organization.
        /// </summary>
        /// <remarks>
        /// Google lists the name from the directory profile before the name of the contact itself,
        /// when the email address of the contact belongs to a user of the domain. The profile name
        /// is not restored and differs between accounts, so the name of the contact is preferred.
        /// </remarks>
        /// <param name="contact">The contact</param>
        /// <returns>The name, which is not meant to be shown</returns>
        private static string GetComparableName(Person contact)
        {
            var name = contact.Names?.FirstOrDefault(x => x.Metadata?.Source?.Type == "CONTACT")
                ?? contact.Names?.FirstOrDefault();
            string?[] parts = [name?.HonorificPrefix, name?.GivenName, name?.MiddleName, name?.FamilyName, name?.HonorificSuffix];
            if (parts.Any(x => !string.IsNullOrWhiteSpace(x)))
                return string.Join('\n', parts.Select(x => x?.Trim() ?? ""));

            if (!string.IsNullOrWhiteSpace(name?.DisplayName))
                return name.DisplayName.Trim();

            // The line break keeps an organization from being taken for a display name
            return $"\n{contact.Organizations?.FirstOrDefault()?.Name?.Trim()}";
        }

        /// <summary>
        /// Creates a contact, unless it already exists
        /// </summary>
        /// <param name="userId">The user the contact belongs to</param>
        /// <param name="contact">The contact from the backup</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>The resource name of the created contact, or <c>null</c> if it already exists</returns>
        public async Task<string?> CreateContact(string userId, Person contact, CancellationToken cancel)
        {
            var peopleService = Provider._apiHelper.GetPeopleService(userId);

            // Check for duplicates by email and name if available. People can share an email address
            if (!Provider._ignoreExisting && contact.EmailAddresses?.Count > 0)
            {
                var searchEmail = contact.EmailAddresses[0].Value;
                if (!string.IsNullOrWhiteSpace(searchEmail))
                {
                    var name = GetComparableName(contact);
                    var existingContacts = await GetExistingContacts(userId, cancel);
                    var duplicate = existingContacts.GetValueOrDefault(searchEmail)?.FirstOrDefault(p =>
                        !_matchedContacts.Contains(p)
                        && string.Equals(GetComparableName(p), name, StringComparison.OrdinalIgnoreCase));

                    if (duplicate != null)
                    {
                        _matchedContacts.Add(duplicate);
                        Log.WriteInformationMessage(LOGTAG, "CreateContactSkipDuplicate", $"Contact with email {searchEmail} already exists, skipping.");
                        return null;
                    }
                }
            }

            // Clean up properties that shouldn't be sent on creation
            CleanContactMetadata(contact);

            var createdContact = await peopleService.People.CreateContact(contact).ExecuteAsync(cancel);
            return createdContact.ResourceName;
        }

        public async Task UploadContactPhoto(string userId, string contactResourceName, Stream photoStream, CancellationToken cancel)
        {
            var peopleService = Provider._apiHelper.GetPeopleService(userId);

            // Read the photo data into a byte array
            using var memoryStream = new MemoryStream();
            await photoStream.CopyToAsync(memoryStream, cancel);
            var photoBytes = memoryStream.ToArray();

            // Upload the photo using the updateContactPhoto endpoint
            var updateRequest = new Google.Apis.PeopleService.v1.Data.UpdateContactPhotoRequest
            {
                PhotoBytes = Convert.ToBase64String(photoBytes)
            };

            await peopleService.People.UpdateContactPhoto(updateRequest, contactResourceName).ExecuteAsync(cancel);
        }

        public async Task<string?> CreateContactGroup(string userId, ContactGroup group, CancellationToken cancel)
        {
            var peopleService = Provider._apiHelper.GetPeopleService(userId);

            // Check for duplicates by name
            if (!Provider._ignoreExisting)
            {
                var existingGroups = await peopleService.ContactGroups.List().ExecuteAsync(cancel);
                var duplicate = existingGroups.ContactGroups?.FirstOrDefault(g =>
                    g.Name?.Equals(group.Name, StringComparison.OrdinalIgnoreCase) == true);

                if (duplicate != null)
                {
                    Log.WriteInformationMessage(LOGTAG, "CreateContactGroupSkipDuplicate", $"Contact group {group.Name} already exists, skipping.");
                    return duplicate.ResourceName;
                }
            }

            // Clean up properties
            group.ResourceName = null;
            group.ETag = null;
            group.MemberCount = null;
            group.MemberResourceNames = null;

            var createdGroup = await peopleService.ContactGroups.Create(new CreateContactGroupRequest { ContactGroup = group }).ExecuteAsync(cancel);
            return createdGroup.ResourceName;
        }

        public async Task AddContactToGroup(string userId, string groupResourceName, string contactResourceName, CancellationToken cancel)
        {
            var peopleService = Provider._apiHelper.GetPeopleService(userId);

            var modifyRequest = new ModifyContactGroupMembersRequest
            {
                ResourceNamesToAdd = new List<string> { contactResourceName }
            };

            await peopleService.ContactGroups.Members.Modify(modifyRequest, groupResourceName).ExecuteAsync(cancel);
        }
    }

    private async Task RestoreContacts(CancellationToken cancel)
    {
        if (RestoreTarget == null)
            throw new InvalidOperationException("Restore target entry is not set");

        var contacts = GetMetadataByType(SourceItemType.Contact);
        if (contacts.Count == 0)
            return;

        var userId = await ContactRestore.GetUserIdAndContactsTarget(cancel);
        if (string.IsNullOrWhiteSpace(userId))
            return;

        foreach (var contact in contacts)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var originalPath = contact.Key;
                // Look for content.json in the contact folder
                var contentJsonPath = SystemIO.IO_OS.PathCombine(originalPath, "content.json");
                var contentEntry = _temporaryFiles.GetValueOrDefault(contentJsonPath);

                if (contentEntry == null)
                {
                    Log.WriteWarningMessage(LOGTAG, "RestoreContactsMissingContent", null, $"Missing content.json for contact {originalPath}, skipping.");
                    continue;
                }

                Person? contactData;
                using (var contentStream = SystemIO.IO_OS.FileOpenRead(contentEntry))
                {
                    contactData = await JsonSerializer.DeserializeAsync<Person>(contentStream, GoogleApiJsonDeserializer.Options, cancellationToken: cancel);
                }

                if (contactData == null)
                {
                    Log.WriteWarningMessage(LOGTAG, "RestoreContactsInvalidContent", null, $"Invalid content for contact {originalPath}, skipping.");
                    continue;
                }

                var createdResourceName = await ContactRestore.CreateContact(userId, contactData, cancel);

                await RestoreContactPhotos(userId, originalPath, createdResourceName, cancel);

                // Clean up metadata and temporary files
                _metadata.TryRemove(originalPath, out _);
                _metadata.TryRemove(contentJsonPath, out _);
                _temporaryFiles.TryRemove(contentJsonPath, out var contentFile);
                contentFile?.Dispose();

                // Discard the contact.vcf file if it exists
                var vcfPath = SystemIO.IO_OS.PathCombine(originalPath, "contact.vcf");
                if (_temporaryFiles.TryRemove(vcfPath, out var vcfFile))
                {
                    vcfFile?.Dispose();
                    _metadata.TryRemove(vcfPath, out _);
                }
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreContactsFailed", ex, $"Failed to restore contact {contact.Key}");
            }
        }
    }

    /// <summary>
    /// Restores the photos of a contact, or discards them if the contact was not created
    /// </summary>
    /// <param name="userId">The user the contact belongs to</param>
    /// <param name="contactPath">The path of the contact in the backup</param>
    /// <param name="contactResourceName">The resource name of the created contact, or <c>null</c> if it already existed and keeps its photo</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>A task that completes when the photos are handled</returns>
    private async Task RestoreContactPhotos(string userId, string contactPath, string? contactResourceName, CancellationToken cancel)
    {
        // Look for photo files in the contact folder (photo-0.jpg, photo-1.jpg, etc.)
        var photoIndex = 0;
        while (true)
        {
            var photoPath = SystemIO.IO_OS.PathCombine(contactPath, $"photo-{photoIndex}.jpg");
            if (!_temporaryFiles.TryGetValue(photoPath, out var photoEntry))
            {
                // No more photos found
                break;
            }

            try
            {
                if (!string.IsNullOrEmpty(contactResourceName))
                {
                    using (var photoStream = SystemIO.IO_OS.FileOpenRead(photoEntry))
                    {
                        await ContactRestore.UploadContactPhoto(userId, contactResourceName, photoStream, cancel);
                    }

                    Log.WriteInformationMessage(LOGTAG, "RestoreContactPhotoSuccess", $"Successfully restored photo {photoIndex} for contact {contactResourceName}");
                }
            }
            catch (Exception ex)
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreContactPhotoFailed", ex, $"Failed to restore photo {photoIndex} for contact {contactResourceName}");
            }
            finally
            {
                // Clean up the photo file
                if (_temporaryFiles.TryRemove(photoPath, out var photoFile))
                {
                    photoFile?.Dispose();
                }
                _metadata.TryRemove(photoPath, out _);
            }

            photoIndex++;
        }
    }

    private async Task RestoreContactGroups(CancellationToken cancel)
    {
        if (RestoreTarget == null)
            throw new InvalidOperationException("Restore target entry is not set");

        var groups = GetMetadataByType(SourceItemType.ContactGroup);
        if (groups.Count == 0)
            return;

        var userId = await ContactRestore.GetUserIdAndContactsTarget(cancel);
        if (string.IsNullOrWhiteSpace(userId))
            return;

        foreach (var group in groups)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var originalPath = group.Key;
                var contentEntry = _temporaryFiles.GetValueOrDefault(originalPath);

                if (contentEntry == null)
                {
                    Log.WriteWarningMessage(LOGTAG, "RestoreContactGroupsMissingContent", null, $"Missing content for group {originalPath}, skipping.");
                    continue;
                }

                ContactGroup? groupData;
                using (var contentStream = SystemIO.IO_OS.FileOpenRead(contentEntry))
                {
                    groupData = await JsonSerializer.DeserializeAsync<ContactGroup>(contentStream, GoogleApiJsonDeserializer.Options, cancellationToken: cancel);
                }

                if (groupData == null)
                {
                    Log.WriteWarningMessage(LOGTAG, "RestoreContactGroupsInvalidContent", null, $"Invalid content for group {originalPath}, skipping.");
                    continue;
                }

                var newGroupResourceName = await ContactRestore.CreateContactGroup(userId, groupData, cancel);

                // Restore group members if available
                var membersPath = SystemIO.IO_OS.PathCombine(originalPath, "members.json");
                if (_temporaryFiles.TryRemove(membersPath, out var membersEntry))
                {
                    try
                    {
                        using var membersStream = SystemIO.IO_OS.FileOpenRead(membersEntry);
                        var members = await JsonSerializer.DeserializeAsync<List<string>>(membersStream, GoogleApiJsonDeserializer.Options, cancellationToken: cancel);

                        if (members != null && newGroupResourceName != null)
                        {
                            foreach (var memberResourceName in members)
                            {
                                try
                                {
                                    await ContactRestore.AddContactToGroup(userId, newGroupResourceName, memberResourceName, cancel);
                                }
                                catch (Exception ex)
                                {
                                    Log.WriteWarningMessage(LOGTAG, "RestoreContactGroupMemberFailed", ex, $"Failed to add member {memberResourceName} to group {newGroupResourceName}");
                                }
                            }
                        }

                        _metadata.TryRemove(membersPath, out _);
                        membersEntry?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log.WriteWarningMessage(LOGTAG, "RestoreContactGroupMembersFailed", ex, $"Failed to restore members for group {originalPath}");
                    }
                }

                _metadata.TryRemove(originalPath, out _);
                _temporaryFiles.TryRemove(originalPath, out var contentFile);
                contentFile?.Dispose();
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreContactGroupsFailed", ex, $"Failed to restore contact group {group.Key}");
            }
        }
    }
}
