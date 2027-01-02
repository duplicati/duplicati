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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Modules that are not built in are loaded only from the folder that an environment variable
/// names, so no folder that another user can create is searched (GHSA-3pmx-6ch6-3mm8).
/// A module in the folder can use other libraries in the folder.
/// </summary>
[TestFixture]
[Category("DynamicLoader")]
public class ModuleFolderTests
{
    private const string ModuleKey = "generated-module";
    private const string ModuleAssemblyName = "Duplicati.UnitTest.GeneratedModule";
    private const string DependencyAssemblyName = "Duplicati.UnitTest.GeneratedModuleDependency";

    private string m_folder = null!;

    [SetUp]
    public void SetUp()
    {
        m_folder = Path.Combine(Path.GetTempPath(), "module-folder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(m_folder);
    }

    [TearDown]
    public void TearDown()
    {
        // A loaded library stays in use on Windows until the process ends
        try { Directory.Delete(m_folder, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Writes a library with a generic module, and a second library that the module gets its key from
    /// </summary>
    /// <param name="folder">The folder to write the libraries to</param>
    private static void WriteModuleWithDependency(string folder)
    {
        var dependency = new PersistedAssemblyBuilder(new AssemblyName(DependencyAssemblyName), typeof(object).Assembly);
        var helper = dependency.DefineDynamicModule(DependencyAssemblyName)
            .DefineType("GeneratedModuleDependency.Helper", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var getKey = helper.DefineMethod("GetKey", MethodAttributes.Public | MethodAttributes.Static, typeof(string), Type.EmptyTypes);
        var il = getKey.GetILGenerator();
        il.Emit(OpCodes.Ldstr, ModuleKey);
        il.Emit(OpCodes.Ret);
        helper.CreateType();
        dependency.Save(Path.Combine(folder, DependencyAssemblyName + ".dll"));

        var module = new PersistedAssemblyBuilder(new AssemblyName(ModuleAssemblyName), typeof(object).Assembly);
        var type = module.DefineDynamicModule(ModuleAssemblyName)
            .DefineType("GeneratedModule.Module", TypeAttributes.Public | TypeAttributes.Class);
        type.AddInterfaceImplementation(typeof(IGenericModule));
        type.DefineDefaultConstructor(MethodAttributes.Public);

        const MethodAttributes Implementation = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot;
        ILGenerator Define(string name, Type returnType, Type[] parameters)
            => type.DefineMethod(name, Implementation, returnType, parameters).GetILGenerator();

        // The key comes from the other library, so the module only works if that is found
        il = Define("get_Key", typeof(string), Type.EmptyTypes);
        il.Emit(OpCodes.Call, getKey);
        il.Emit(OpCodes.Ret);

        foreach (var name in new[] { "get_DisplayName", "get_Description" })
        {
            il = Define(name, typeof(string), Type.EmptyTypes);
            il.Emit(OpCodes.Ldstr, ModuleKey);
            il.Emit(OpCodes.Ret);
        }

        il = Define("get_SupportedCommands", typeof(IList<ICommandLineArgument>), Type.EmptyTypes);
        il.Emit(OpCodes.Newobj, typeof(List<ICommandLineArgument>).GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Ret);

        il = Define("get_LoadAsDefault", typeof(bool), Type.EmptyTypes);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        il = Define("Configure", typeof(void), [typeof(IDictionary<string, string>)]);
        il.Emit(OpCodes.Ret);

        type.CreateType();
        module.Save(Path.Combine(folder, ModuleAssemblyName + ".dll"));
    }

    [Test]
    public void AModuleIsLoadedWithItsDependencyFromTheFolder()
    {
        WriteModuleWithDependency(m_folder);

        var assemblies = ModuleFolder.LoadAssemblies(m_folder);
        var modules = ModuleFolder.CreateModules<IGenericModule>(assemblies);

        Assert.That(modules.Select(x => x.Key), Is.EqualTo(new[] { ModuleKey }));
        Assert.That(assemblies.Select(x => x.Location), Has.All.StartsWith(m_folder));
        Assert.That(ModuleFolder.CreateModules<IBackend>(assemblies), Is.Empty);
    }

    [Test]
    public void ACopyOfALibraryThatDuplicatiHasIsNotLoadedFromTheFolder()
    {
        // With a second copy of the interfaces, the module would not implement the interface that Duplicati uses
        WriteModuleWithDependency(m_folder);
        var interfaces = typeof(IGenericModule).Assembly.Location;
        File.Copy(interfaces, Path.Combine(m_folder, Path.GetFileName(interfaces)));

        var assemblies = ModuleFolder.LoadAssemblies(m_folder);

        Assert.That(assemblies.Select(x => x.GetName().Name), Is.EquivalentTo(new[] { ModuleAssemblyName, DependencyAssemblyName }));
        Assert.That(ModuleFolder.CreateModules<IGenericModule>(assemblies).Select(x => x.Key), Is.EqualTo(new[] { ModuleKey }));
    }

    [Test]
    public void NothingIsLoadedWithoutAFolder()
    {
        Assert.That(ModuleFolder.LoadAssemblies(null), Is.Empty);
        Assert.That(ModuleFolder.LoadAssemblies(""), Is.Empty);
        Assert.That(ModuleFolder.LoadAssemblies(Path.Combine(m_folder, "missing")), Is.Empty);
    }

    [Test]
    public void AModuleInASubfolderIsLoaded()
    {
        var subfolder = Path.Combine(m_folder, "my-module");
        Directory.CreateDirectory(subfolder);
        WriteModuleWithDependency(subfolder);

        var assemblies = ModuleFolder.LoadAssemblies(m_folder);

        Assert.That(ModuleFolder.CreateModules<IGenericModule>(assemblies).Select(x => x.Key), Is.EqualTo(new[] { ModuleKey }));
        Assert.That(assemblies.Select(x => x.Location), Has.All.StartsWith(subfolder));
    }

    [Test]
    public void ALibraryInTheFolderAndASubfolderIsLoadedOnce()
    {
        var subfolder = Path.Combine(m_folder, "modules");
        Directory.CreateDirectory(subfolder);
        WriteModuleWithDependency(m_folder);
        WriteModuleWithDependency(subfolder);

        var assemblies = ModuleFolder.LoadAssemblies(m_folder);

        Assert.That(assemblies, Has.Count.EqualTo(2));
        Assert.That(ModuleFolder.CreateModules<IGenericModule>(assemblies).Select(x => x.Key), Is.EqualTo(new[] { ModuleKey }));
    }

    [Test]
    public void FoldersBelowTheSubfoldersAreNotSearched()
    {
        // Such as the "runtimes" folder with the libraries for other platforms
        var subfolder = Path.Combine(m_folder, "runtimes", "linux-x64");
        Directory.CreateDirectory(subfolder);
        WriteModuleWithDependency(subfolder);

        Assert.That(ModuleFolder.LoadAssemblies(m_folder), Is.Empty);
    }

    [Test]
    public void AFileThatIsNotALibraryIsSkipped()
    {
        WriteModuleWithDependency(m_folder);
        File.WriteAllText(Path.Combine(m_folder, "broken.dll"), "not a library");

        Assert.That(ModuleFolder.CreateModules<IGenericModule>(ModuleFolder.LoadAssemblies(m_folder)).Select(x => x.Key), Is.EqualTo(new[] { ModuleKey }));
    }

    [Test]
    public void NoFolderIsSearchedUnlessTheEnvironmentVariableIsSet()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ModuleFolder.MODULE_PATH_ENVNAME)))
            Assert.Ignore($"{ModuleFolder.MODULE_PATH_ENVNAME} is set");

        Assert.That(ModuleFolder.Assemblies, Is.Empty);
    }

    [Test]
    public void TheEnvironmentVariableHasTheDocumentedName()
    {
        // The name is case sensitive on Linux and macOS, so it must be written as it is documented
        Assert.That(ModuleFolder.MODULE_PATH_ENVNAME, Is.EqualTo("DUPLICATI_MODULE_PATH"));
    }
}
