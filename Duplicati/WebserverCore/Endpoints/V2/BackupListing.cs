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

using Duplicati.Library.Interface;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Duplicati.WebserverCore.Middlewares;

namespace Duplicati.WebserverCore.Endpoints.V2.Backup;

public class BackupListing : IEndpointV2
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/backup/list-filesets", async ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromBody] Dto.V2.ListFilesetsRequestDto input)
            => await ExecuteGetFilesetsAsync(queueRunnerService, GetBackup(connection, input.BackupId), input).ConfigureAwait(false))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);

        group.MapPost("/backup/list-folder", async ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromBody] Dto.V2.ListFolderContentRequestDto input)
            => await ExecuteListFolderAsync(queueRunnerService, GetBackup(connection, input.BackupId), input).ConfigureAwait(false))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);

        group.MapPost("/backup/list-versions", async ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromBody] Dto.V2.ListFileVersionsRequestDto input)
            => await ExecuteListVersionsAsync(queueRunnerService, GetBackup(connection, input.BackupId), input).ConfigureAwait(false))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);

        group.MapPost("/backup/search", async ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromBody] Dto.V2.SearchEntriesRequestDto input)
            => await ExecuteSearchAsync(queueRunnerService, GetBackup(connection, input.BackupId), input).ConfigureAwait(false))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);
    }

    private static IBackup GetBackup(Connection connection, string id)
        => connection.GetBackup(id) ?? throw new NotFoundException("Backup not found");

    private static async Task<Dto.V2.ListFolderContentResponseDto> ExecuteListFolderAsync(IQueueRunnerService queueRunnerService, IBackup bk, Dto.V2.ListFolderContentRequestDto input)
    {
        var time = string.IsNullOrWhiteSpace(input.Time)
            ? new DateTime(0)
            : Library.Utility.Timeparser.ParseTimeInterval(input.Time, DateTime.Now);

        var r = await queueRunnerService.RunImmediatelyAsync(Runner.CreateListFolderContents(bk, input.Paths, time, input.PageSize ?? 1000, input.Page ?? 0, input.ReturnExtended ?? false, input.PageRoots ?? false)).ConfigureAwait(false) as IListFolderResults;
        if (r == null)
            throw new ServerErrorException("No result from list operation");

        return Dto.V2.ListFolderContentResponseDto.Create(
            r.Entries.Items
                .Select(x => new Dto.V2.ListFolderContentItemDto()
                {
                    Path = x.Path,
                    IsDirectory = x.IsDirectory,
                    Size = x.Size,
                    LastModified = x.LastModified,
                    IsSymlink = x.IsSymlink,
                    Metadata = x.Metadata
                }),
                r.Entries.Page,
                r.Entries.PageSize,
                r.Entries.TotalCount);
    }

    private static async Task<Dto.V2.ListFilesetsResponseDto> ExecuteGetFilesetsAsync(IQueueRunnerService queueRunnerService, IBackup bk, Dto.V2.ListFilesetsRequestDto input)
    {
        var extra = new Dictionary<string, string?>();

        // Retries will hang the http request
        extra["number-of-retries"] = "0";
        var forceRemote = input.ForceRemoteListing ?? bk.IsTemporary;
        if (forceRemote)
            extra["no-local-db"] = "true";

        try
        {
            var r = await queueRunnerService.RunImmediatelyAsync(Runner.CreateListFilesetsTask(bk, extra)).ConfigureAwait(false) as IListFilesetResults;
            if (r == null)
                throw new ServerErrorException("No result from list operation");

            if (r.EncryptedFiles.HasValue && r.EncryptedFiles.Value && bk.Settings.Any(x => string.Equals("--no-encryption", x.Name, StringComparison.OrdinalIgnoreCase)))
                throw new UserInformationException("The remote storage is encrypted, but no passphrase is given", "EncryptedStorageNoPassphrase");

            return Dto.V2.ListFilesetsResponseDto.Create(
                r.Filesets
                    .Select(x => new Dto.V2.ListFilesetsResponseItem()
                    {
                        Version = x.Version,
                        Time = x.Time,
                        IsFullBackup = x.IsFullBackup,
                        FileCount = x.FileCount,
                        FileSizes = x.FileSizes,
                        Label = x.Label,
                        SkippedPaths = x.SkippedPaths,
                        IncompletePaths = x.IncompletePaths
                    })
            );
        }
        catch (FolderMissingException fex)
        {
            throw new UserInformationException("Remote folder is missing", "FolderMissing", fex);
        }
    }

    private static async Task<Dto.V2.ListFileVersionsOutputDto> ExecuteListVersionsAsync(IQueueRunnerService queueRunnerService, IBackup bk, Dto.V2.ListFileVersionsRequestDto input)
    {
        var r = await queueRunnerService.RunImmediatelyAsync(Runner.ListFileVersionsTask(bk, input.Paths, input.PageSize ?? 1000, input.Page ?? 0)).ConfigureAwait(false) as IListFileVersionsResults;
        if (r == null)
            throw new ServerErrorException("No result from list operation");

        return Dto.V2.ListFileVersionsOutputDto.Create(
            r.FileVersions.Items
                .Select(x => new Dto.V2.ListFileVersionsItemDto
                {
                    Version = x.Version,
                    Time = x.Time,
                    Path = x.Path,
                    IsDirectory = x.IsDirectory,
                    Size = x.Size,
                    LastModified = x.LastModified,
                    IsSymlink = x.IsSymlink,
                    Hash = x.Hash,
                    MetadataHash = x.MetadataHash
                }),
                r.FileVersions.Page,
                r.FileVersions.PageSize,
                r.FileVersions.TotalCount);
    }

    private static async Task<Dto.V2.SearchEntriesResponseDto> ExecuteSearchAsync(IQueueRunnerService queueRunnerService, IBackup bk, Dto.V2.SearchEntriesRequestDto input)
    {
        var time = string.IsNullOrWhiteSpace(input.Time)
            ? new DateTime(0)
            : Library.Utility.Timeparser.ParseTimeInterval(input.Time, DateTime.Now);

        var r = await queueRunnerService.RunImmediatelyAsync(Runner.CreateSearchEntriesTask(bk, input.Filters, input.CaseSensitiveSearch ?? false, input.Paths, time, input.Version, input.PageSize ?? 1000, input.Page ?? 0, input.ReturnExtended ?? false, input.SearchMetadata ?? false)).ConfigureAwait(false) as ISearchFilesResults;
        if (r == null)
            throw new ServerErrorException("No result from list operation");

        return Dto.V2.SearchEntriesResponseDto.Create(
            r.FileVersions.Items
                .Select(x => new Dto.V2.SearchEntriesItemDto
                {
                    Version = x.Version,
                    Time = x.Time,
                    Path = x.Path,
                    IsDirectory = x.IsDirectory,
                    Size = x.Size,
                    LastModified = x.LastModified,
                    IsSymlink = x.IsSymlink,
                    Metadata = x.Metadata
                }),
                r.FileVersions.Page,
                r.FileVersions.PageSize,
                r.FileVersions.TotalCount,
                r.ParentMetadata);
    }
}
