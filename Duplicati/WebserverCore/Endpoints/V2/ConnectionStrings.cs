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

using Duplicati.Server.Database;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto.V2;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Duplicati.Server;

namespace Duplicati.WebserverCore.Endpoints.V2
{
    public class ConnectionStrings : IEndpointV2
    {
        public static void Map(RouteGroupBuilder group)
        {
            group.MapGet("/connection-strings", GetConnectionStrings).RequireAuthorization();
            group.MapGet("/connection-string/{id}", GetConnectionString).RequireAuthorization();
            group.MapPost("/connection-strings", AddConnectionString).RequireAuthorization();
            group.MapPut("/connection-string/{id}", UpdateConnectionString).RequireAuthorization();
            group.MapDelete("/connection-string/{id}", DeleteConnectionString).RequireAuthorization();
            group.MapPost("/connection-string/{id}/update-backups", UpdateBackups).RequireAuthorization();
        }

        private static ResponseEnvelope<ConnectionStringDto[]> GetConnectionStrings([FromServices] Connection connection)
        {
            var items = connection.GetConnectionStrings();
            var dtos = items.Select(x => MapToDto(x, connection)).ToArray();
            return ResponseEnvelope.Result(dtos);
        }

        private static ResponseEnvelope<ConnectionStringDto> GetConnectionString([FromServices] Connection connection, long id)
        {
            var item = connection.GetConnectionString(id);
            if (item == null)
                throw new NotFoundException("Connection string not found");

            return ResponseEnvelope.Result(MapToDto(item, connection));
        }

        private static ResponseEnvelope<ConnectionStringDto> AddConnectionString([FromServices] Connection connection, [FromBody] CreateConnectionStringDto input)
        {
            RequireBaseUrl(input.BaseUrl);

            var item = new ConnectionString
            {
                Name = input.Name,
                // The UI leaves the description out as null, and the column does not allow it
                Description = input.Description ?? string.Empty,
                BaseUrl = UnmaskFromBackup(connection, input.BaseUrl, input.BackupId)
            };

            connection.AddConnectionString(item);
            return ResponseEnvelope.Result(MapToDto(item, connection));
        }

        /// <summary>
        /// Restores the masked values of a URL from the destinations of the backup it comes from.
        /// The UI can save the destination of an existing backup as a connection string, and has
        /// that URL only as the server sent it, with the secrets masked.
        /// </summary>
        /// <param name="connection">The database connection</param>
        /// <param name="baseUrl">The URL, which may have masked values</param>
        /// <param name="backupId">The backup the URL comes from, if any</param>
        /// <returns>The URL with the masked values restored</returns>
        private static string UnmaskFromBackup(Connection connection, string baseUrl, string? backupId)
        {
            if (!Connection.UrlContainsPasswordPlaceholder(baseUrl))
                return baseUrl;

            if (string.IsNullOrWhiteSpace(backupId))
                throw new BadRequestException("The URL has masked values, so the backup it comes from is needed to restore them");

            var backup = connection.GetBackup(backupId)
                ?? throw new NotFoundException("Backup not found");

            var previousUrls = new List<string>();
            if (!string.IsNullOrWhiteSpace(backup.TargetURL))
                previousUrls.Add(backup.TargetURL);
            foreach (var target in backup.AdditionalTargetURLs ?? [])
                if (!string.IsNullOrWhiteSpace(target?.TargetUrl))
                    previousUrls.Add(target.TargetUrl);

            string unmasked;
            try
            {
                unmasked = QuerystringMasking.Unmask(baseUrl, previousUrls);
            }
            catch (InvalidOperationException ex)
            {
                throw new BadRequestException(ex.Message);
            }

            if (Connection.UrlContainsPasswordPlaceholder(unmasked))
                throw new BadRequestException("The URL has masked values that the backup does not have");

            return unmasked;
        }

        private static ResponseEnvelope<ConnectionStringDto> UpdateConnectionString([FromServices] Connection connection, long id, [FromBody] UpdateConnectionStringDto input)
        {
            RequireBaseUrl(input.BaseUrl);

            var item = connection.GetConnectionString(id);
            if (item == null)
                throw new NotFoundException("Connection string not found");

            item.Name = input.Name;
            item.Description = input.Description ?? string.Empty;

            if (input.BaseUrl.Contains(Connection.PASSWORD_PLACEHOLDER))
            {
                item.BaseUrl = QuerystringMasking.Unmask(input.BaseUrl, item.BaseUrl);
            }
            else
            {
                item.BaseUrl = input.BaseUrl;
            }

            connection.UpdateConnectionString(item);
            return ResponseEnvelope.Result(MapToDto(item, connection));
        }

        /// <summary>
        /// Refuses a connection string without a URL, as no backup could use it
        /// </summary>
        /// <param name="baseUrl">The URL of the connection string</param>
        private static void RequireBaseUrl(string? baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new BadRequestException("A connection string needs a URL");
        }

        private static ResponseEnvelope<object> DeleteConnectionString([FromServices] Connection connection, long id)
        {
            var usedBy = connection.DeleteConnectionStringIfUnused(id);
            if (usedBy.Length > 0)
                throw new ConflictException($"Cannot delete connection string because it is used by backups: {FormatBackupNames(usedBy)}");

            return ResponseEnvelope.Result<object>(null);
        }

        /// <summary>
        /// The most backup names that an error message lists
        /// </summary>
        private const int MaxBackupNamesInMessage = 5;

        /// <summary>
        /// Formats the names of backups for an error message, which is the only place the user
        /// sees what keeps a connection string from being deleted
        /// </summary>
        /// <param name="names">The names of the backups</param>
        /// <returns>The names, with the count of the ones left out of a long list</returns>
        private static string FormatBackupNames(string[] names)
        {
            var listed = string.Join(", ", names.Take(MaxBackupNamesInMessage).Select(x => $"\"{x}\""));
            return names.Length > MaxBackupNamesInMessage
                ? $"{listed} and {names.Length - MaxBackupNamesInMessage} more"
                : listed;
        }

        private static ResponseEnvelope<BulkUpdateBackupsResponseDto> UpdateBackups([FromServices] Connection connection, long id, [FromBody] BulkUpdateBackupsRequestDto input)
        {
            var cs = connection.GetConnectionString(id);
            if (cs == null)
                throw new NotFoundException("Connection string not found");

            // The URL is empty if it could not be decrypted
            RequireBaseUrl(cs.BaseUrl);

            if (input?.BackupIDs == null)
                throw new BadRequestException("BackupIDs must not be null");

            var updates = new List<(string BackupId, Duplicati.Server.Serialization.Interface.IBackup Backup, string TargetUrl)>(input.BackupIDs.Length);

            foreach (var backupId in input.BackupIDs)
            {
                if (string.IsNullOrWhiteSpace(backupId))
                    throw new BadRequestException("Backup ID cannot be empty");

                var backup = connection.GetBackup(backupId);
                if (backup == null)
                    throw new NotFoundException($"Backup {backupId} not found");

                if (backup.IsTemporary)
                    throw new BadRequestException($"Backup {backupId} is temporary and cannot be updated");

                if (backup.ConnectionStringID != id)
                    throw new BadRequestException($"Backup {backupId} does not use connection string {id}");

                updates.Add((backupId, backup, MergeConnectionStrings(cs.BaseUrl, backup.TargetURL)));
            }

            connection.UpdateBackupTargetUrls(updates.Select(x => (x.Backup, x.TargetUrl)));

            return ResponseEnvelope.Result(new BulkUpdateBackupsResponseDto
            {
                UpdatedBackupIDs = updates.Select(x => x.BackupId).ToArray()
            });
        }

        private static string MergeConnectionStrings(string connectionStringUrl, string backupUrl)
        {
            var csUri = new Duplicati.Library.Utility.RelaxedUri(connectionStringUrl);
            var backupUri = new Duplicati.Library.Utility.RelaxedUri(backupUrl);

            // Start with backup URI to keep Scheme, Host, Port, Path
            var resultUri = backupUri;

            // Merge credentials
            if (csUri.Username != null)
                resultUri = resultUri.SetCredentials(csUri.Username, resultUri.Password);

            if (csUri.Password != null)
                resultUri = resultUri.SetCredentials(resultUri.Username, csUri.Password);

            // Merge Query Parameters
            // Preserve encoding to keep value strings unmodified
            var csQuery = csUri.GetEncodedQueryParameters();
            var backupQuery = backupUri.GetEncodedQueryParameters();

            var mergedQuery = new System.Collections.Specialized.NameValueCollection(backupQuery);

            foreach (var key in csQuery.AllKeys)
            {
                if (key != null)
                    mergedQuery[key] = csQuery[key];
            }

            resultUri = resultUri.SetQuery(Duplicati.Library.Utility.UrlEncoding.BuildUriQuery(mergedQuery, true));

            return resultUri.ToString();
        }

        private static ConnectionStringDto MapToDto(ConnectionString item, Connection connection)
        {
            var backups = connection.GetBackupsUsingConnectionString(item.ID);
            return new ConnectionStringDto
            {
                ID = item.ID,
                Name = item.Name,
                Description = item.Description,
                BaseUrl = QuerystringMasking.Mask(item.BaseUrl, Connection.PasswordFieldNames),
                CreatedAt = item.CreatedAt,
                UpdatedAt = item.UpdatedAt,
                Backups = backups.Select(x => new ConnectedBackupDto { ID = x.ID, Name = x.Name }).ToArray()
            };
        }
    }
}
