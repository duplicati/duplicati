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
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using Duplicati.Library.Interface;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.DynamicLoader
{
    /// <summary>
    /// This class gives access to the instances of a given interface: the built-in ones,
    /// and those in the module folder if one is set up
    /// </summary>
    /// <typeparam name="T">The interface that the class loads</typeparam>
    internal abstract class DynamicLoader<T> where T : class, IDynamicModule
    {
        /// <summary>
        /// A lock used to guarantee threadsafe access to the interface lookup table
        /// </summary>
        protected readonly object m_lock = new object();

        /// <summary>
        /// A cached list of interfaces
        /// </summary>
        protected Dictionary<string, T>? m_interfaces;

        /// <summary>
        /// List of supported commands
        /// </summary>
        protected Dictionary<Type, IReadOnlyList<ICommandLineArgument>> m_supportedCommands = new();

        /// <summary>
        /// Function to extract the key value from the interface
        /// </summary>
        /// <param name="item">The interface to extract the key from</param>
        /// <returns>The key for the interface</returns>
        protected abstract string GetInterfaceKey(T item);

        /// <summary>
        /// The list of statically included modules
        /// </summary>
        protected abstract IEnumerable<T> BuiltInModules { get; }

        /// <summary>
        /// Construct a new instance of the dynamic loader,
        ///  does not load anything
        /// </summary>
        protected DynamicLoader()
        {
        }

        /// <summary>
        /// Provides threadsafe doublelocking loading of the interface table
        /// </summary>
        [MemberNotNull(nameof(m_interfaces))]
        protected void LoadInterfaces()
        {
            if (m_interfaces == null)
                lock (m_lock)
                    if (m_interfaces == null)
                    {
                        // Url schemes are case insensitive (RFC 3986), and so are the
                        // module keys derived from them, so the lookup must be too.
                        var interfaces = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
                        // Inject the built-ins first, so a module from the module folder
                        // with the same key takes the place of the built-in one
                        foreach (T b in BuiltInModules)
                            interfaces[GetInterfaceKey(b)] = b;

                        foreach (T b in ModuleFolder.CreateModules<T>(ModuleFolder.Assemblies))
                            interfaces[GetInterfaceKey(b)] = b;

                        m_interfaces = interfaces;
                    }
        }

        /// <summary>
        /// Gets a list of loaded interfaces
        /// </summary>
        public T[] Interfaces
        {
            get
            {
                LoadInterfaces();
                lock (m_lock)
                    return new List<T>(m_interfaces.Values).ToArray();
            }
        }

        /// <summary>
        /// Gets a list of the keys of loaded interfaces
        /// </summary>
        public string[] Keys
        {
            get
            {
                LoadInterfaces();
                lock (m_lock)
                    return new List<string>(m_interfaces.Keys).ToArray();
            }
        }

        /// <summary>
        /// Gets the key as reported by the module, for a key that may differ in casing
        /// </summary>
        /// <param name="key">The key to look up</param>
        /// <returns>The key reported by the module, or the unmodified key if no module matches</returns>
        public string GetCanonicalKey(string key)
        {
            if (string.IsNullOrEmpty(key))
                return key;

            LoadInterfaces();
            lock (m_lock)
                return m_interfaces.TryGetValue(key, out var item) ? GetInterfaceKey(item) : key;
        }

        /// <summary>
        /// Returns the supported commands from the item, applying caching
        /// </summary>
        /// <param name="item">The item to get the supported commands for</param>
        /// <returns>The list of supported commands</returns>
        protected IEnumerable<ICommandLineArgument> GetSupportedCommandsCached(T item)
        {
            var type = item.GetType();
            lock (m_lock)
            {
                if (m_supportedCommands.TryGetValue(type, out var commands))
                    return commands;

                return m_supportedCommands[type] = item.SupportedCommands.ToList().AsReadOnly();
            }
        }

        /// <summary>
        /// Helper method to register a module
        /// </summary>
        /// <param name="module">The module to register</param>
        public void AddModule(T module)
        {
            LoadInterfaces();
            lock (m_lock)
                m_interfaces[GetInterfaceKey(module)] = module;
        }

        /// <summary>
        /// Helper method to unregister a module
        /// </summary>
        public void RemoveModule(string key)
        {
            LoadInterfaces();
            lock (m_lock)
                m_interfaces.Remove(key);
        }

        /// <summary>
        /// Helper method to unregister all modules except the ones in the provided list
        /// </summary>
        /// <param name="keysToKeep">The keys to keep, comma-separated</param>
        public void RemoveAllModulesExcept(string keysToKeep)
        {
            var keysToKeepSet = (keysToKeep ?? "")
                .Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (keysToKeepSet.Count > 0)
            {
                LoadInterfaces();
                lock (m_lock)
                {
                    var keysToRemove = m_interfaces.Keys.Where(k => !keysToKeepSet.Contains(k)).ToList();
                    foreach (var key in keysToRemove)
                        m_interfaces.Remove(key);
                }
            }
        }
    }
}
