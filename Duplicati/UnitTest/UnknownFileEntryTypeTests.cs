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

using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// An entry in a dlist file with a type that this version does not know, from a newer version or a
/// damaged file, is skipped with a warning, and the other entries can still be used.
/// </summary>
[TestFixture]
public class UnknownFileEntryTypeTests : BasicSetupHelper
{
    private string KnownFile => Path.Combine(DATAFOLDER, "a.txt");
    private string UnknownFile => Path.Combine(DATAFOLDER, "unknown.txt");

    /// <summary>
    /// Makes two backups, and adds an entry of an unknown type to the start of both dlist files
    /// </summary>
    private async Task<Dictionary<string, string?>> BackupWithUnknownEntriesAsync(bool withPath = true)
    {
        var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
        File.WriteAllText(KnownFile, "first");
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        await Task.Delay(1100);
        File.WriteAllText(Path.Combine(DATAFOLDER, "b.txt"), "second");
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // The path in the nested object is not the path of the entry
        var path = withPath ? $"\"path\":{JsonConvert.ToString(UnknownFile)}," : "";
        var entry = $"{{\"type\":\"Socket\",{path}\"size\":10,\"nested\":{{\"path\":\"inner\"}},\"list\":[\"x\"]}},";
        var dlists = Directory.GetFiles(TARGETFOLDER, "*.dlist.zip");
        Assert.That(dlists, Has.Length.EqualTo(2));
        foreach (var dlist in dlists)
        {
            using var zip = ZipFile.Open(dlist, ZipArchiveMode.Update);
            var file = zip.GetEntry("filelist.json")!;
            string json;
            using (var rd = new StreamReader(file.Open()))
                json = rd.ReadToEnd();
            file.Delete();
            using var wr = new StreamWriter(zip.CreateEntry("filelist.json").Open(), new UTF8Encoding(false));
            wr.Write(json.Insert(json.IndexOf('[') + 1, entry));
        }

        return options;
    }

    /// <summary>
    /// Checks that the only warnings are about the skipped entries
    /// </summary>
    private void AssertSkipped(IBasicResults results, string? path)
    {
        Assert.That(results.Errors, Is.Empty);
        Assert.That(results.Warnings, Is.Not.Empty);
        foreach (var warning in results.Warnings)
            Assert.That(warning, Does.Contain("SkippingUnknownFileEntry").And.Contain($"unknown type Socket: {path}").And.Not.Contain("inner"));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheOtherFilesAreListedWithoutADatabaseAsync([Values] bool allVersions, [Values] bool withPath)
    {
        var options = await BackupWithUnknownEntriesAsync(withPath);
        options["no-local-db"] = "true";
        options["all-versions"] = allVersions.ToString();

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.ListAsync("*.txt");
        AssertSkipped(results, withPath ? UnknownFile : null);
        Assert.That(results.Files.Select(x => Path.GetFileName(x.Path)), Is.EquivalentTo(new[] { "a.txt", "b.txt" }));
    }

    [TestCase(null)]
    [TestCase("*.txt")]
    [Category("Targeted")]
    public async Task TheVersionsAreComparedWithoutADatabaseAsync(string? filter)
    {
        var options = await BackupWithUnknownEntriesAsync();
        options["no-local-db"] = "true";
        options["full-result"] = "true";

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.ListChangesAsync(null!, null!, filter == null ? null : [filter]);
        AssertSkipped(results, UnknownFile);
        Assert.That(results.AddedFiles, Is.EqualTo(1));
        Assert.That(results.DeletedFiles, Is.Zero);
    }

    [TestCase(null)]
    [TestCase("*.txt")]
    [Category("Targeted")]
    public async Task TheOtherFilesAreRestoredWithoutADatabaseAsync(string? filter)
    {
        var options = await BackupWithUnknownEntriesAsync();
        options["no-local-db"] = "true";
        options["restore-path"] = RESTOREFOLDER;

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.RestoreAsync(filter == null ? null : [filter]);
        AssertSkipped(results, UnknownFile);
        Assert.That(Directory.GetFiles(RESTOREFOLDER, "*", SearchOption.AllDirectories).Select(Path.GetFileName), Is.EquivalentTo(new[] { "a.txt", "b.txt" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheDatabaseIsRecreatedAndTheDlistFilesVerifyAsync()
    {
        var options = await BackupWithUnknownEntriesAsync();
        File.Delete(DBFILE);

        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            AssertSkipped(await c.RepairAsync(), UnknownFile);

        options["full-remote-verification"] = "true";
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
        {
            var results = await c.TestAsync(long.MaxValue);
            AssertSkipped(results, UnknownFile);
            Assert.That(results.Verifications.SelectMany(x => x.Value), Is.Empty);
        }

        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            Assert.That((await c.BackupAsync([DATAFOLDER])).Errors, Is.Empty);
    }
}
