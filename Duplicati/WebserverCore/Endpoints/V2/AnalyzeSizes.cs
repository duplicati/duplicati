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
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using Duplicati.Server;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto.V2;

namespace Duplicati.WebserverCore.Endpoints.V2;

/// <summary>
/// Finds how much the backup of the given sources would take, by file extension,
/// so large files that should be excluded can be found before the first backup
/// </summary>
public class AnalyzeSizes : IEndpointV2
{
    private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType<AnalyzeSizes>();

    /// <summary>
    /// The options that decide which files the backup takes. Only these are passed on,
    /// so options such as scripts or report modules cannot run from this request.
    /// </summary>
    internal static readonly IReadOnlySet<string> ScanOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "disable-backup-exclusion-xattr",
        "exclude-empty-folders",
        "exclude-files-attributes",
        "exclude-non-local-files",
        "exclusion-file-name",
        "hardlink-policy",
        "ignore-filenames",
        "skip-files-larger-than",
        "skip-files-modified-after",
        "skip-files-modified-before",
        "skip-files-smaller-than",
        "symlink-policy",
    };

    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/filesystem/analyze-sizes", (AnalyzeSizesRequestDto request, CancellationToken cancelToken) => ExecuteAsync(request, cancelToken))
            .RequireAuthorization();
    }

    internal static async Task<AnalyzeSizesResponseDto> ExecuteAsync(AnalyzeSizesRequestDto request, CancellationToken cancelToken)
    {
        try
        {
            var sources = ExpandSources(request.Sources);
            if (sources.Length == 0)
                return AnalyzeSizesResponseDto.CreateError("No source paths given", "NoSources");

            var options = SelectScanOptions(request.Options);

            var filter = FilterExpression.Deserialize(ExpandFilters(request.Filters));
            var results = await RunAsync(sources, filter, options, cancelToken).ConfigureAwait(false);
            cancelToken.ThrowIfCancellationRequested();

            return AnalyzeSizesResponseDto.Create(new AnalyzeSizesResponseItem
            {
                FileCount = results.FileCount,
                FileSize = results.FileSize,
                Extensions = results.FileExtensions
                    .Select(x => new AnalyzeSizesExtensionItem { Extension = x.Extension, FileCount = x.FileCount, FileSize = x.FileSize })
                    .ToArray()
            });
        }
        catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
        {
            return AnalyzeSizesResponseDto.CreateError("The analysis was cancelled", "Cancelled");
        }
        catch (Exception ex)
        {
            Library.Logging.Log.WriteErrorMessage(LOGTAG, "AnalyzeSizes", ex, "An error occurred while analyzing sizes");
            return ex is UserInformationException uex
                ? AnalyzeSizesResponseDto.CreateError(uex.Message, uex.HelpID)
                : AnalyzeSizesResponseDto.CreateError(ex.Message, "InternalError");
        }
    }

    /// <summary>
    /// Expands the special folders and environment variables in the sources, as the backup does.
    /// The UI stores sources such as %MY_DOCUMENTS%/Pictures/ unexpanded.
    /// </summary>
    internal static string[] ExpandSources(string[]? sources)
        => (sources ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(SpecialFolders.ExpandEnvironmentVariables)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToArray();

    /// <summary>
    /// Expands the special folders and environment variables in the filters, as the backup does.
    /// Each filter keeps its leading + or -.
    /// </summary>
    internal static string[] ExpandFilters(string[]? filters)
        => (filters ?? [])
            .Where(x => !string.IsNullOrEmpty(x))
            .Select(x =>
            {
                if (x[0] != '+' && x[0] != '-')
                    return x;

                var expression = x.Substring(1);
                var expanded = expression.StartsWith("[", StringComparison.Ordinal) && expression.EndsWith("]", StringComparison.Ordinal)
                    ? SpecialFolders.ExpandEnvironmentVariablesRegexp(expression)
                    : SpecialFolders.ExpandEnvironmentVariables(expression);
                return x[0] + expanded;
            })
            .ToArray();

    /// <summary>
    /// Keeps the options that decide which files the backup takes, and drops the rest
    /// </summary>
    internal static Dictionary<string, string?> SelectScanOptions(Dictionary<string, string>? options)
        => (options ?? [])
            .Select(x => (Key: x.Key.TrimStart('-'), x.Value))
            .Where(x => ScanOptions.Contains(x.Key))
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => (string?)x.Last().Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs test-filters, which walks the sources like a backup without reading the files.
    /// A cancelled request stops the walk.
    /// </summary>
    internal static async Task<ITestFilterResults> RunAsync(string[] sources, IFilter? filter, Dictionary<string, string?> options, CancellationToken cancelToken)
    {
        using var controller = new Controller("dummy://", options, new MultiMessageSink());
        using var stop = cancelToken.Register(() => _ = controller.StopAsync());
        return await controller.TestFilterAsync(sources, filter).ConfigureAwait(false);
    }
}
