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
using System.Runtime.ExceptionServices;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Backend;

/// <summary>
/// The parts the RAID backends share: reading the numbered destination options and
/// working on every destination
/// </summary>
internal static class RaidDestinations
{
    /// <summary>
    /// The number of destinations that can be given
    /// </summary>
    public const int MAX_DESTINATIONS = 10;

    /// <summary>
    /// The option that appends a suffix to the remote names. The backend loader applies it
    /// around the RAID backend, so the destinations must not apply it again.
    /// </summary>
    private const string REMOTE_FILENAME_SUFFIX_OPTION = "remote-filename-suffix";

    /// <summary>
    /// Reads the destination urls from the options, numbered from one without gaps
    /// </summary>
    /// <param name="options">The options</param>
    /// <param name="prefix">The prefix of the options, followed by the number</param>
    /// <param name="helpIdPrefix">The start of the help ids of the errors</param>
    /// <returns>The urls, in the order of their numbers</returns>
    public static List<string> GetUrls(IReadOnlyDictionary<string, string?> options, string prefix, string helpIdPrefix)
    {
        var urls = new List<string>();
        string? missing = null;
        for (var i = 1; i <= MAX_DESTINATIONS; i++)
        {
            var name = prefix + i;
            options.TryGetValue(name, out var value);
            if (string.IsNullOrWhiteSpace(value))
            {
                missing ??= name;
                continue;
            }

            if (missing != null)
                throw new UserInformationException(Strings.RaidDestinations.DestinationGap(missing, name), helpIdPrefix + "DestinationGap");
            urls.Add(value);
        }

        return urls;
    }

    /// <summary>
    /// Adds a folder to the path of a destination url
    /// </summary>
    /// <param name="url">The url of the destination</param>
    /// <param name="folder">The folder inside the destination, or nothing for the destination itself</param>
    /// <returns>The url of the folder</returns>
    public static string AppendPath(string url, string? folder)
    {
        var sub = folder?.Trim('/', '\\');
        if (string.IsNullOrEmpty(sub))
            return url;

        var uri = new RelaxedUri(url);
        var path = uri.Path?.TrimEnd('/', '\\');
        return uri.SetPath(string.IsNullOrEmpty(path) ? sub : path + "/" + sub).ToString();
    }

    /// <summary>
    /// Creates the destinations. They get the other options, as a single destination would.
    /// </summary>
    /// <param name="urls">The urls of the destinations</param>
    /// <param name="options">The options of the RAID backend</param>
    /// <param name="ownOptionPrefix">The prefix of the options that are for the RAID backend only</param>
    /// <param name="helpIdPrefix">The start of the help ids of the errors</param>
    /// <param name="allowUnavailable">Whether a destination that cannot be created is replaced with one that fails each call with the error</param>
    /// <returns>The destinations; the caller disposes them</returns>
    public static IBackend[] Create(IReadOnlyList<string> urls, Dictionary<string, string?> options, string ownOptionPrefix, string helpIdPrefix, bool allowUnavailable = false)
    {
        var shared = new Dictionary<string, string?>(options);
        foreach (var key in shared.Keys.Where(x => x.StartsWith(ownOptionPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            shared.Remove(key);
        shared.Remove(REMOTE_FILENAME_SUFFIX_OPTION);

        var destinations = new List<IBackend>();
        try
        {
            for (var i = 0; i < urls.Count; i++)
            {
                IBackend? destination;
                try
                {
                    destination = BackendFactory.Create(urls[i], new Dictionary<string, string?>(shared));
                }
                catch (Exception ex) when (allowUnavailable)
                {
                    destination = new UnavailableDestination(ex);
                }

                if (destination == null)
                    throw new UserInformationException(Strings.RaidDestinations.UnsupportedDestination(i + 1), helpIdPrefix + "UnsupportedDestination");
                destinations.Add(destination);
                if (IsRaid(destination) || destination is IWrappingBackend wrapping && IsRaid(wrapping.WrappedBackend))
                    throw new UserInformationException(Strings.RaidDestinations.NestedDestination(i + 1), helpIdPrefix + "NestedDestination");
            }
        }
        catch
        {
            foreach (var destination in destinations)
                destination.Dispose();
            throw;
        }

        return destinations.ToArray();
    }

    /// <summary>
    /// Checks if a backend is one of the RAID backends
    /// </summary>
    /// <param name="backend">The backend</param>
    /// <returns><c>true</c> if it is</returns>
    private static bool IsRaid(IBackend backend)
        => backend is Raid0Backend or Raid5Backend;

    /// <summary>
    /// Gets the options that hold the destination urls. The urls hold the credentials of the
    /// destinations, so they are password options: the server encrypts them and leaves them
    /// out of an export without passwords.
    /// </summary>
    /// <param name="prefix">The prefix of the options</param>
    /// <returns>The options</returns>
    public static IEnumerable<ICommandLineArgument> GetOptions(string prefix)
        => Enumerable.Range(1, MAX_DESTINATIONS)
            .Select(i => new CommandLineArgument(prefix + i, CommandLineArgument.ArgumentType.Password, Strings.RaidDestinations.DestinationShort(i), Strings.RaidDestinations.DestinationLong(i)));

    /// <summary>
    /// Gets the DNS names of every destination
    /// </summary>
    /// <param name="destinations">The destinations</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The names, each once</returns>
    public static async Task<string[]> GetDNSNamesAsync(IEnumerable<IBackend> destinations, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        foreach (var destination in destinations)
            names.AddRange(await destination.GetDNSNamesAsync(cancellationToken).ConfigureAwait(false) ?? []);
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// Creates the folder on each destination that does not have it
    /// </summary>
    /// <param name="destinations">The destinations</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public static async Task CreateFoldersAsync(IEnumerable<IBackend> destinations, CancellationToken cancellationToken)
    {
        foreach (var destination in destinations)
        {
            try
            {
                await using var entries = destination.ListAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
                await entries.MoveNextAsync().ConfigureAwait(false);
            }
            catch (FolderMissingException)
            {
                await destination.CreateFolderAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Stands in for a destination that could not be created, such as a folder without its
    /// marker file. Each call fails with the error, as for a destination that is away.
    /// </summary>
    /// <param name="error">Why the destination could not be created</param>
    private sealed class UnavailableDestination(Exception error) : IStreamingBackend
    {
        private readonly ExceptionDispatchInfo m_error = ExceptionDispatchInfo.Capture(error);

        private Task Fail()
        {
            m_error.Throw();
            return Task.CompletedTask;
        }

        public string DisplayName => "";
        public string ProtocolKey => "";
        public string Description => "";
        public IList<ICommandLineArgument> SupportedCommands => [];
        // The other destinations decide whether streams are used
        public bool SupportsStreaming => true;

        public IAsyncEnumerable<IFileEntry> ListAsync(CancellationToken cancellationToken)
        {
            m_error.Throw();
            return null!;
        }

        public Task PutAsync(string remotename, string filename, CancellationToken cancellationToken) => Fail();
        public Task PutAsync(string remotename, Stream stream, CancellationToken cancelToken) => Fail();
        public Task GetAsync(string remotename, string filename, CancellationToken cancellationToken) => Fail();
        public Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken) => Fail();
        public Task DeleteAsync(string remotename, CancellationToken cancellationToken) => Fail();
        public Task TestAsync(bool alsoWrite, CancellationToken cancellationToken) => Fail();
        public Task CreateFolderAsync(CancellationToken cancellationToken) => Fail();
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => Task.FromResult<string[]>([]);
        public void Dispose() { }
    }
}
