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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Duplicati.Library.AutoUpdater;

namespace Duplicati.Library.DynamicLoader
{
    /// <summary>
    /// Loads modules that are not built in from the folder named by an environment variable,
    /// and from the subfolders directly in it.
    /// No folder is searched unless the variable is set, so whoever starts Duplicati decides
    /// which libraries are loaded.
    /// </summary>
    internal static class ModuleFolder
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(ModuleFolder));

        /// <summary>
        /// The name of the environment variable that points to the folder with modules.
        /// It is in upper case like the other variables that start with the application name,
        /// as the names are case sensitive on Linux and macOS.
        /// </summary>
        internal static readonly string MODULE_PATH_ENVNAME = $"{AutoUpdateSettings.AppName}_MODULE_PATH".ToUpperInvariant();

        /// <summary>
        /// The assemblies in the module folder, loaded on first use
        /// </summary>
        private static readonly Lazy<IReadOnlyList<Assembly>> _assemblies = new(() => LoadAssemblies(Environment.GetEnvironmentVariable(MODULE_PATH_ENVNAME)));

        /// <summary>
        /// The assemblies loaded from the module folder; empty if the environment variable is not set
        /// </summary>
        public static IReadOnlyList<Assembly> Assemblies => _assemblies.Value;

        /// <summary>
        /// Load context for the libraries in a module folder. Libraries that Duplicati has itself
        /// are taken from Duplicati, so the modules share the interface types with it, and
        /// the rest are taken from the module folder.
        /// </summary>
        private sealed class ModuleLoadContext : AssemblyLoadContext
        {
            /// <summary>
            /// The module folder and the subfolders directly in it
            /// </summary>
            private readonly IReadOnlyList<string> _folders;

            /// <summary>
            /// The resolvers for the libraries in the folder that list their dependencies in a deps.json file
            /// </summary>
            private readonly List<AssemblyDependencyResolver> _resolvers = [];

            /// <summary>
            /// Creates a load context for a module folder
            /// </summary>
            /// <param name="folders">The full paths of the module folder and the subfolders directly in it</param>
            /// <param name="libraries">The managed libraries in the folders</param>
            public ModuleLoadContext(IReadOnlyList<string> folders, IEnumerable<string> libraries)
                : base("DuplicatiModules", isCollectible: false)
            {
                _folders = folders;
                foreach (var library in libraries.Where(x => File.Exists(Path.ChangeExtension(x, ".deps.json"))))
                    try
                    {
                        _resolvers.Add(new AssemblyDependencyResolver(library));
                    }
                    catch (Exception ex)
                    {
                        // The dependencies can still be found by their file name in the folder
                        Logging.Log.WriteExplicitMessage(LOGTAG, "DependencyResolverError", ex, Strings.DynamicLoader.DynamicAssemblyLoadError(library, ex.Message));
                    }
            }

            /// <inheritdoc/>
            protected override Assembly? Load(AssemblyName name)
            {
                if (IsProvidedByHost(name))
                    return null;

                var path = _resolvers.Select(x => x.ResolveAssemblyToPath(name)).FirstOrDefault(x => x != null);
                if (path == null && !string.IsNullOrEmpty(name.Name))
                    path = _folders
                        .Select(x => Path.Combine(x, name.Name + ".dll"))
                        .FirstOrDefault(File.Exists);

                return path == null ? null : LoadFromAssemblyPath(path);
            }

            /// <inheritdoc/>
            protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
            {
                var path = _resolvers.Select(x => x.ResolveUnmanagedDllToPath(unmanagedDllName)).FirstOrDefault(x => x != null);
                if (path == null)
                    path = _folders
                        .SelectMany(x => GetNativeLibraryNames(unmanagedDllName).Select(y => Path.Combine(x, y)))
                        .FirstOrDefault(File.Exists);

                return path == null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
            }
        }

        /// <summary>
        /// Gives the file names that a native library can have on this operating system
        /// </summary>
        /// <param name="name">The name in the import declaration</param>
        /// <returns>The file names to look for</returns>
        private static IEnumerable<string> GetNativeLibraryNames(string name)
        {
            yield return name;
            if (OperatingSystem.IsWindows())
                yield return name + ".dll";
            else if (OperatingSystem.IsMacOS())
            {
                yield return name + ".dylib";
                yield return "lib" + name + ".dylib";
            }
            else
            {
                yield return name + ".so";
                yield return "lib" + name + ".so";
            }
        }

        /// <summary>
        /// Checks if Duplicati itself has the assembly
        /// </summary>
        /// <param name="name">The name of the assembly</param>
        /// <returns><c>true</c> if the assembly is loaded by Duplicati and not from the module folder</returns>
        private static bool IsProvidedByHost(AssemblyName name)
        {
            try
            {
                return AssemblyLoadContext.Default.LoadFromAssemblyName(name) != null;
            }
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
            {
                return false;
            }
        }

        /// <summary>
        /// Loads the managed libraries in a module folder into a load context of their own.
        /// The folder itself is searched, and the subfolders directly in it.
        /// </summary>
        /// <param name="folder">The module folder, or null or empty if there is none</param>
        /// <returns>The loaded assemblies</returns>
        internal static IReadOnlyList<Assembly> LoadAssemblies(string? folder)
        {
            var result = new List<Assembly>();
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return result;

            folder = Path.GetFullPath(folder);
            // One level of subfolders, so each module can have a folder with its dependencies.
            // Deeper folders are left alone, as they hold libraries for other platforms ("runtimes").
            var folders = Directory.GetDirectories(folder)
                .Order(StringComparer.Ordinal)
                .Prepend(folder)
                .ToList();

            var libraries = new List<(string Path, AssemblyName Name)>();
            foreach (var file in folders.SelectMany(x => Directory.GetFiles(x, "*.dll").Order(StringComparer.Ordinal)))
                try
                {
                    libraries.Add((file, AssemblyName.GetAssemblyName(file)));
                }
                catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
                {
                    // A native library, which is loaded when a module asks for it
                }

            var context = new ModuleLoadContext(folders, libraries.Select(x => x.Path));
            foreach (var (path, name) in libraries)
                try
                {
                    // A copy of a library that Duplicati has is not loaded, as its types would
                    // not be the ones that Duplicati uses
                    if (IsProvidedByHost(name))
                        continue;

                    // The same library can be in more than one subfolder, and is loaded once
                    var assembly = context.LoadFromAssemblyName(name);
                    if (!result.Contains(assembly))
                        result.Add(assembly);
                }
                catch (Exception ex)
                {
                    // The folder also has the dependencies of the modules, and they need not load on their own
                    Logging.Log.WriteExplicitMessage(LOGTAG, "HardError", ex, Strings.DynamicLoader.DynamicAssemblyLoadError(path, ex.Message));
                }

            return result;
        }

        /// <summary>
        /// Creates an instance of each class in the assemblies that implements the interface
        /// and has a constructor without parameters
        /// </summary>
        /// <typeparam name="T">The interface the modules implement</typeparam>
        /// <param name="assemblies">The assemblies to search</param>
        /// <returns>The module instances</returns>
        internal static IReadOnlyList<T> CreateModules<T>(IEnumerable<Assembly> assemblies) where T : class
        {
            var modules = new List<T>();
            foreach (var assembly in assemblies)
            {
                Type[] types;
                try
                {
                    types = assembly.GetExportedTypes();
                }
                catch (Exception ex)
                {
                    // A dependency of a module, with dependencies of its own that are not in the folder
                    Logging.Log.WriteExplicitMessage(LOGTAG, "HardError", ex, Strings.DynamicLoader.DynamicAssemblyLoadError(assembly.Location, ex.Message));
                    continue;
                }

                foreach (var type in types)
                    try
                    {
                        if (!typeof(T).IsAssignableFrom(type) || !type.IsClass || type.IsAbstract || type.GetConstructor(Type.EmptyTypes) == null)
                            continue;

                        if (Activator.CreateInstance(type) is T module)
                            modules.Add(module);
                    }
                    catch (Exception ex)
                    {
                        if (ex is TargetInvocationException { InnerException: { } inner })
                            ex = inner;
                        Logging.Log.WriteWarningMessage(LOGTAG, "SoftError", ex, Strings.DynamicLoader.DynamicTypeLoadError(type.FullName, assembly.Location, ex.Message));
                    }
            }

            return modules;
        }
    }
}
