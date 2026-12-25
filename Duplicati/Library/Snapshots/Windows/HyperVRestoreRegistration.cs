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
using System.Management;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using System.Threading;

namespace Duplicati.Library.Snapshots.Windows
{
    /// <summary>
    /// Registers restored Hyper-V virtual machines with Hyper-V, using the
    /// planned virtual machine methods of the WMI v2 namespace
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class HyperVRestoreRegistration
    {
        /// <summary>
        /// The log tag for this class
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<HyperVRestoreRegistration>();

        /// <summary>
        /// The WMI namespace with the planned virtual machine methods
        /// </summary>
        private const string WMI_NAMESPACE = @"root\virtualization\v2";

        /// <summary>
        /// The return value of a method that continues as a job
        /// </summary>
        private const uint METHOD_JOB_STARTED = 4096;

        /// <summary>
        /// The job state of a job that has completed successfully
        /// </summary>
        private const ushort JOB_STATE_COMPLETED = 7;

        /// <summary>
        /// The job states of a job that has stopped without completing
        /// </summary>
        private static readonly ushort[] JOB_STATES_FAILED = [8, 9, 10];

        /// <summary>
        /// The resource type of a virtual hard disk in a storage allocation setting
        /// </summary>
        private const ushort RESOURCE_TYPE_LOGICAL_DISK = 31;

        /// <summary>
        /// Checks whether a virtual machine with the given ID is registered with Hyper-V
        /// </summary>
        /// <param name="vmId">The virtual machine ID</param>
        /// <returns>True if the virtual machine is registered</returns>
        public bool IsRegistered(Guid vmId)
            => WmiHelper.Query(WMI_NAMESPACE, $"SELECT * FROM Msvm_ComputerSystem WHERE Name = '{vmId}'").Any();

        /// <summary>
        /// Gets the parent of a differencing virtual hard disk
        /// </summary>
        /// <param name="path">The path to the virtual hard disk</param>
        /// <returns>The path to the parent disk, or <c>null</c> if the disk is not a differencing disk</returns>
        public string? GetParentDisk(string path)
        {
            using var result = InvokeMethod(GetImageManagementService(), "GetVirtualHardDiskSettingData", new()
            {
                ["Path"] = path
            }, $"read the settings of {path}");

            if (result["SettingData"] is not string settingData)
                return null;

            var doc = new System.Xml.XmlDocument();
            doc.LoadXml(settingData);
            var parent = doc.SelectSingleNode("//PROPERTY[@NAME = 'ParentPath']/VALUE/child::text()")?.Value;
            return string.IsNullOrWhiteSpace(parent) ? null : parent;
        }

        /// <summary>
        /// Sets the parent of a differencing virtual hard disk
        /// </summary>
        /// <param name="childPath">The path to the differencing disk</param>
        /// <param name="parentPath">The path to the new parent disk</param>
        public void SetParentDisk(string childPath, string parentPath)
        {
            using var _ = InvokeMethod(GetImageManagementService(), "SetParentVirtualHardDisk", new()
            {
                ["ChildPath"] = childPath,
                ["ParentPath"] = parentPath,
                ["LeafPath"] = null,
                ["IgnoreIDMismatch"] = false,
            }, $"set the parent of {childPath} to {parentPath}");
        }

        /// <summary>
        /// Imports a virtual machine from its configuration file and registers it with Hyper-V
        /// </summary>
        /// <param name="configurationFile">The virtual machine configuration file (<c>.vmcx</c> or <c>.xml</c>)</param>
        /// <param name="snapshotFolder">The folder with the checkpoint configurations</param>
        /// <param name="generateNewId">True to import the machine as a copy with a new ID</param>
        /// <param name="diskPathMap">The virtual hard disk paths to replace in the configuration, keyed by the path in the configuration</param>
        /// <param name="nameSuffix">The text to add to the name of the machine, or <c>null</c> to keep its name</param>
        /// <returns>The ID and the name of the registered virtual machine</returns>
        public (string Id, string Name) Import(string configurationFile, string snapshotFolder, bool generateNewId, IReadOnlyDictionary<string, string> diskPathMap, string? nameSuffix)
        {
            using var managementService = WmiHelper.Query(WMI_NAMESPACE, "SELECT * FROM Msvm_VirtualSystemManagementService").First();

            string plannedPath;
            using (var imported = InvokeMethod(managementService, "ImportSystemDefinition", new()
            {
                ["SystemDefinitionFile"] = configurationFile,
                ["SnapshotFolder"] = snapshotFolder,
                ["GenerateNewSystemIdentifier"] = generateNewId,
            }, $"import {configurationFile}"))
            {
                plannedPath = imported["ImportedSystem"] as string
                    ?? throw new InvalidOperationException($"Hyper-V did not return the imported machine for {configurationFile}");
            }

            using var planned = new ManagementObject(plannedPath);

            try
            {
                var settings = planned.GetAssociated("Msvm_VirtualSystemSettingData", "Msvm_SettingsDefineState").First();
                var originalName = settings["ElementName"] as string ?? string.Empty;
                var name = originalName + (nameSuffix ?? string.Empty);

                // The machine keeps the ID of the planned machine when it is registered. The resulting
                // system is not returned when that continues as a job.
                var id = planned["Name"] as string ?? string.Empty;

                // The checkpoints have settings of their own, which refer to other disks than the machine does
                var allSettings = planned.GetAssociated("Msvm_VirtualSystemSettingData")
                    .DistinctBy(x => x["InstanceID"] as string, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Point the disks at the restored files, and disconnect the network
                // adapters from switches that do not exist on this host
                var changed = new List<ManagementObject>();
                var restoredDisks = diskPathMap.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var sharedDisks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var disk in allSettings.SelectMany(x => x.GetAssociated("Msvm_StorageAllocationSettingData")))
                {
                    if (Convert.ToUInt16(disk["ResourceType"]) != RESOURCE_TYPE_LOGICAL_DISK)
                        continue;

                    var hostResource = disk["HostResource"] as string[];
                    if (hostResource == null || hostResource.Length == 0)
                        continue;

                    if (!diskPathMap.TryGetValue(hostResource[0], out var mapped))
                    {
                        // A copy that keeps a disk of the original machine shares that file with it,
                        // and removing the copy from Hyper-V can delete the file
                        if (generateNewId && !restoredDisks.Contains(hostResource[0]) && sharedDisks.Add(hostResource[0]))
                            Logging.Log.WriteWarningMessage(LOGTAG, "HyperVDiskNotRestored", null, "The disk {0} of \"{1}\" was not restored, so the registered copy uses the disk of the original machine. Removing the copy from Hyper-V can delete that disk", hostResource[0], name);

                        continue;
                    }

                    disk["HostResource"] = new[] { mapped };
                    changed.Add(disk);
                }

                var switches = WmiHelper.Query(WMI_NAMESPACE, "SELECT * FROM Msvm_VirtualEthernetSwitch")
                    .Select(x => x["Name"] as string)
                    .Where(x => x != null)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var missingSwitches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var port in allSettings.SelectMany(x => x.GetAssociated("Msvm_EthernetPortAllocationSettingData")))
                {
                    var hostResource = port["HostResource"] as string[];
                    if (hostResource == null || hostResource.Length == 0)
                        continue;

                    var switchName = Regex.Match(hostResource[0], "Name=\"(?<name>[^\"]+)\"").Groups["name"].Value;
                    if (switches.Contains(switchName))
                        continue;

                    // The checkpoints have the same adapters as the machine, so only warn once for each switch
                    if (missingSwitches.Add(switchName))
                        Logging.Log.WriteWarningMessage(LOGTAG, "HyperVSwitchMissing", null, "The virtual switch of a network adapter of \"{0}\" does not exist on this host, so the adapter is disconnected", name);

                    port["HostResource"] = Array.Empty<string>();
                    changed.Add(port);
                }

                if (changed.Count > 0)
                {
                    using var _ = InvokeMethod(managementService, "ModifyResourceSettings", new()
                    {
                        ["ResourceSettings"] = changed.Select(Embed).ToArray()
                    }, $"update the disks and network adapters of \"{name}\"");
                }

                if (!string.IsNullOrEmpty(nameSuffix))
                {
                    settings["ElementName"] = name;
                    using var _ = InvokeMethod(managementService, "ModifySystemSettings", new()
                    {
                        ["SystemSettings"] = Embed(settings)
                    }, $"rename \"{originalName}\" to \"{name}\"");
                }

                using var realized = InvokeMethod(managementService, "RealizePlannedSystem", new()
                {
                    ["PlannedSystem"] = plannedPath
                }, $"register \"{name}\"");

                return (id, name);
            }
            catch
            {
                // Do not leave a half-imported machine behind
                try
                {
                    using var _ = InvokeMethod(managementService, "DestroySystem", new()
                    {
                        ["AffectedSystem"] = plannedPath
                    }, "remove the planned machine");
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteVerboseMessage(LOGTAG, "HyperVPlannedSystemCleanupFailed", ex, "Failed to remove the planned machine after a failed import");
                }

                throw;
            }
        }

        /// <summary>
        /// Gets the image management service
        /// </summary>
        private static ManagementObject GetImageManagementService()
            => WmiHelper.Query(WMI_NAMESPACE, "SELECT * FROM Msvm_ImageManagementService").First();

        /// <summary>
        /// Serializes an instance to the embedded instance format the WMI methods take
        /// </summary>
        private static string Embed(ManagementObject instance)
            => instance.GetText(TextFormat.CimDtd20);

        /// <summary>
        /// Invokes a WMI method and waits for the job it starts to complete
        /// </summary>
        /// <param name="target">The object to invoke the method on</param>
        /// <param name="method">The method name</param>
        /// <param name="parameters">The method parameters, where a reference is the path of the object</param>
        /// <param name="description">A description of the operation, for error messages</param>
        /// <returns>The output parameters</returns>
        private static ManagementBaseObject InvokeMethod(ManagementObject target, string method, Dictionary<string, object?> parameters, string description)
        {
            using var inParameters = target.GetMethodParameters(method);
            foreach (var (name, value) in parameters)
                inParameters[name] = value;

            var result = target.InvokeMethod(method, inParameters, null);
            var returnValue = Convert.ToUInt32(result["ReturnValue"]);
            if (returnValue == METHOD_JOB_STARTED)
            {
                var job = result["Job"] as string
                    ?? throw new InvalidOperationException($"Failed to {description}: Hyper-V started a job but did not return it");
                WaitForJob(job, description);
            }
            else if (returnValue != 0)
            {
                result.Dispose();
                throw new InvalidOperationException($"Failed to {description}: Hyper-V returned {returnValue}");
            }

            return result;
        }

        /// <summary>
        /// Waits for a WMI job to complete
        /// </summary>
        /// <param name="jobPath">The path of the job</param>
        /// <param name="description">A description of the operation, for error messages</param>
        private static void WaitForJob(string jobPath, string description)
        {
            using var current = new ManagementObject(jobPath);
            while (true)
            {
                current.Get();
                var state = Convert.ToUInt16(current["JobState"]);
                if (state == JOB_STATE_COMPLETED)
                    return;

                if (JOB_STATES_FAILED.Contains(state))
                    throw new InvalidOperationException($"Failed to {description}: {current["ErrorDescription"]}");

                Thread.Sleep(500);
            }
        }
    }
}
