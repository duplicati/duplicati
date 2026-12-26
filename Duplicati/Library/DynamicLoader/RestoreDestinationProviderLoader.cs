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

using System;
using System.Collections.Generic;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility.Options;
using System.Linq;
using System.Runtime.ExceptionServices;
using Duplicati.Library.SourceProviders;
using Duplicati.Library.SourceProvider;
using System.Threading.Tasks;
using System.Threading;

namespace Duplicati.Library.DynamicLoader
{
    /// <summary>
    /// Loads all SourceProviders dynamically and exposes a list of those
    /// </summary>
    public class RestoreDestinationProviderLoader
    {
        /// <summary>
        /// Implementation overrides specific to SourceProviders
        /// </summary>
        private class RestoreDestinationProviderLoaderSub : DynamicLoader<IRestoreDestinationProviderModule>
        {
            /// <summary>
            /// Returns the protocol key
            /// </summary>
            /// <param name="item">The item to load the key for</param>
            /// <returns>The protocol key</returns>
            protected override string GetInterfaceKey(IRestoreDestinationProviderModule item)
            {
                return item.Key;
            }

            /// <summary>
            /// Returns the subfolders searched for SourceProviders
            /// </summary>
            protected override string[] Subfolders => ["SourceProviders"];

            /// <summary>
            /// The built-in modules
            /// </summary>
            protected override IEnumerable<IRestoreDestinationProviderModule> BuiltInModules => RestoreDestinationProviderModules.BuiltInRestoreDestinationProviderModules;

            /// <summary>
            /// Instanciates a specific SourceProvider, given the url and options
            /// </summary>
            /// <param name="url">The url to create the instance for</param>
            /// <param name="options">The options to pass to the instance constructor</param>
            /// <returns>The instanciated SourceProvider or null if the url is not supported</returns>
            public IRestoreDestinationProvider? GetRestoreDestinationProvider(string url, Dictionary<string, string?> options)
            {
                var uri = new Utility.RelaxedUri(url);

                LoadInterfaces();

                var newOpts = new Dictionary<string, string?>(options);
                foreach (var key in uri.QueryParameters.AllKeys)
                    newOpts[key!] = uri.QueryParameters[key];

                lock (m_lock)
                {
                    try
                    {
                        if (m_interfaces.ContainsKey(uri.Scheme))
                            return (IRestoreDestinationProvider?)Activator.CreateInstance(m_interfaces[uri.Scheme].GetType(), url, newOpts);
                    }
                    catch (System.Reflection.TargetInvocationException tex)
                    {
                        if (tex.InnerException != null)
                        {
                            // Unwrap exceptions for nicer display. The ExceptionDispatchInfo class allows us to
                            // rethrow an exception without changing the stack trace.
                            ExceptionDispatchInfo.Capture(tex.InnerException).Throw();
                        }

                        throw;
                    }

                    return null;
                }
            }

            /// <summary>
            /// Gets the supported commands for a certain url
            /// </summary>
            /// <param name="url">The url to find commands for</param>
            /// <returns>The supported commands or null if the url scheme was not supported</returns>
            public IReadOnlyList<ICommandLineArgument>? GetSupportedCommands(string url)
            {
                var uri = new Utility.RelaxedUri(url);

                LoadInterfaces();

                // TODO: The loading logic is replicated in the "GetSourceProvider" method, should be refactored
                lock (m_lock)
                {
                    IRestoreDestinationProviderModule? b;
                    if (m_interfaces.TryGetValue(uri.Scheme, out b) && b != null)
                        return GetSupportedCommandsCached(b).ToList();
                    else if (uri.Scheme.EndsWith("s", StringComparison.OrdinalIgnoreCase))
                    {
                        var tmpscheme = uri.Scheme.Substring(0, uri.Scheme.Length - 1);
                        if (m_interfaces.TryGetValue(tmpscheme, out b) && b != null)
                            return GetSupportedCommandsCached(b).ToList();
                    }

                    return null;
                }
            }
        }

        /// <summary>
        /// The static instance used to access SourceProvider information
        /// </summary>
        private static readonly RestoreDestinationProviderLoaderSub _RestoreDestinationProvider = new RestoreDestinationProviderLoaderSub();

        /// <summary>
        /// The options of a restore that are not about the server that holds the backup, so they
        /// are used for a storage destination as well
        /// </summary>
        private static readonly IReadOnlySet<string> SharedBackendOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "number-of-retries",
            "retry-delay",
            "retry-with-exponential-backoff",
            TimeoutOptionsHelper.ShortTimeoutOption,
            TimeoutOptionsHelper.ListTimeoutOption,
            TimeoutOptionsHelper.ReadWriteTimeoutOption,
            TimeoutOptionsHelper.UploadCompletionTimeoutOption
        };

        #region Public static API

        /// <summary>
        /// Gets a list of loaded SourceProviders, the instances can be used to extract interface information, not used to interact with the SourceProvider.
        /// </summary>
        public static IRestoreDestinationProviderModule[] Modules { get { return _RestoreDestinationProvider.Interfaces; } }

        /// <summary>
        /// Gets a list of keys supported
        /// </summary>
        public static string[] Keys { get { return _RestoreDestinationProvider.Keys; } }

        /// <summary>
        /// Gets the supported commands for a given SourceProvider
        /// </summary>
        /// <param name="url">The url to find the commands for</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The supported commands or null if the url is not supported</returns>
        public static async Task<IReadOnlyList<ICommandLineArgument>?> GetSupportedCommandsAsync(string url, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(url))
                throw new ArgumentNullException(nameof(url));

            var commands = _RestoreDestinationProvider.GetSupportedCommands(url);
            if (commands != null)
                return commands;

            using var backend = BackendLoader.GetBackend(url, []);
            if (await backend.GetCapabilityAsync<IFolderEnabledBackend>(cancellationToken).ConfigureAwait(false) is { } folderBackend)
                commands = folderBackend.SupportedCommands.AsReadOnly();

            return commands;
        }

        /// <summary>
        /// Instanciates a specific RestoreDestinationProvider, given the url and options
        /// </summary>
        /// <param name="url">The url to create the instance for</param>
        /// <param name="options">The options to pass to the instance constructor</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The instanciated RestoreDestinationProvider or null if the url is not supported</returns>
        public static Task<IRestoreDestinationProvider?> GetRestoreDestinationProvider(string url, Dictionary<string, string?> options, CancellationToken cancellationToken)
            => GetRestoreDestinationProvider(url, options, false, cancellationToken);

        /// <summary>
        /// Instanciates a specific RestoreDestinationProvider for testing purposes, given the url and options
        /// </summary>
        /// <param name="url">The url to create the instance for</param>
        /// <param name="options">The options to pass to the instance constructor</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The instanciated RestoreDestinationProvider or null if the url is not supported</returns>
        public static Task<IRestoreDestinationProvider?> GetRestoreDestinationProviderForTesting(string url, Dictionary<string, string?> options, CancellationToken cancellationToken)
            => GetRestoreDestinationProvider(url, options, true, cancellationToken);

        /// <summary>
        /// Instanciates a specific RestoreDestinationProvider, given the url and options
        /// </summary>
        /// <param name="url">The url to create the instance for</param>
        /// <param name="options">The options to pass to the instance constructor</param>
        /// <param name="getForTesting">If true, the RestoreDestinationProvider is instanciated for testing purposes, and may not be used for actual backups</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The instanciated RestoreDestinationProvider or null if the url is not supported</returns>
        private static async Task<IRestoreDestinationProvider?> GetRestoreDestinationProvider(string url, Dictionary<string, string?> options, bool getForTesting, CancellationToken cancellationToken)
        {
            // Source providers are preferred over backends
            var provider = _RestoreDestinationProvider.GetRestoreDestinationProvider(url, options);

            if (provider == null)
            {
                // The options are for the backend that holds the backup, and can have its login.
                // The restore destination is another server, so its settings are only taken from
                // its url, which the loader adds.
                var backendOptions = options
                    .Where(x => SharedBackendOptions.Contains(x.Key))
                    .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
                // The user is waiting for the result of a test
                if (getForTesting)
                    backendOptions["number-of-retries"] = "0";

                // See if there is a backend that can also be a destination provider
                var backend = BackendLoader.GetBackend(url, backendOptions);
                try
                {
                    if (await backend.GetCapabilityAsync<IFolderEnabledBackend>(cancellationToken).ConfigureAwait(false) is { } folderBackend)
                        provider = new BackendRestoreDestinationProvider(folderBackend, url, backendOptions, x => BackendLoader.GetBackend(x, backendOptions), Backends.BackendErrors.IsConnectionRefusal);
                }
                finally
                {
                    if (provider == null)
                        backend?.Dispose();
                }
            }

            if (provider == null)
                return null;

            try
            {
                if (!getForTesting)
                    await provider.Initialize(cancellationToken).ConfigureAwait(false);
                return provider;
            }
            catch
            {
                provider.Dispose();
                throw;
            }

        }
        #endregion

        /// <summary>
        /// Adds a SourceProvider to the loader
        /// </summary>
        /// <param name="SourceProvider">The SourceProvider to add</param>
        public static void AddSourceProvider(IRestoreDestinationProviderModule SourceProvider)
        {
            _RestoreDestinationProvider.AddModule(SourceProvider);
        }
    }
}
