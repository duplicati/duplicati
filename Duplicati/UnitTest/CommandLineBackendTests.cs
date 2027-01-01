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
using System.Threading;
using System.Threading.Tasks;
using CommandLineBackend = Duplicati.Library.Backend.CommandLineBackend;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Backend")]
public class CommandLineBackendTests : BasicSetupHelper
{
    /// <summary>The folder the fake tool keeps the remote files in</summary>
    private string Remote => Path.Combine(TARGETFOLDER, "remote folder");

    /// <summary>
    /// Writes a fake command line tool that keeps the remote files in a local folder. Its first
    /// argument is the operation, and the rest are the paths. A missing folder or file ends it
    /// with exit code 3. The sleep operation writes a file after six seconds.
    /// </summary>
    private string WriteFakeTool()
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(BASEFOLDER, "fake-tool.cmd");
            File.WriteAllText(path, string.Join("\r\n",
                "@echo off",
                "setlocal",
                "if \"%~1\"==\"list\" goto list",
                "if \"%~1\"==\"get\" goto get",
                "if \"%~1\"==\"put\" goto put",
                "if \"%~1\"==\"delete\" goto delete",
                "if \"%~1\"==\"mkdir\" goto mkdir",
                "if \"%~1\"==\"fail\" goto fail",
                "if \"%~1\"==\"sleep\" goto sleep",
                "exit /b 9",
                ":list",
                "if not exist \"%~2\\\" (echo no folder %~2 1>&2 & exit /b 3)",
                "set \"sep=\"",
                "<nul set /p \"=[\"",
                "for %%f in (\"%~2\\*\") do call :entry \"%%~nxf\" %%~zf",
                "echo ]",
                "exit /b 0",
                ":entry",
                "<nul set /p \"=%sep%{\"Name\":\"%~1\",\"Size\":%2}\"",
                "set \"sep=,\"",
                "exit /b 0",
                ":get",
                "if not exist \"%~2\" (echo no file %~2 1>&2 & exit /b 3)",
                "copy /y \"%~2\" \"%~3\" >nul",
                "exit /b %errorlevel%",
                ":put",
                "copy /y \"%~2\" \"%~3\" >nul",
                "exit /b %errorlevel%",
                ":delete",
                "if not exist \"%~2\" (echo no file %~2 1>&2 & exit /b 3)",
                "del \"%~2\"",
                "exit /b %errorlevel%",
                ":mkdir",
                "mkdir \"%~2\"",
                "exit /b %errorlevel%",
                ":fail",
                "echo the storage said no 1>&2",
                "exit /b 7",
                ":sleep",
                "ping -n 7 127.0.0.1 >nul",
                "echo done> \"%~2\"",
                "exit /b 0",
                ""));
            return path;
        }
        else
        {
            var path = Path.Combine(BASEFOLDER, "fake-tool.sh");
            File.WriteAllText(path, string.Join("\n",
                "#!/bin/sh",
                "op=\"$1\"",
                "shift",
                "case \"$op\" in",
                "list)",
                "  [ -d \"$1\" ] || { echo \"no folder $1\" >&2; exit 3; }",
                "  printf '['",
                "  sep=''",
                "  for f in \"$1\"/*; do",
                "    [ -e \"$f\" ] || continue",
                "    printf '%s{\"Name\":\"%s\",\"Size\":%s}' \"$sep\" \"$(basename \"$f\")\" \"$(wc -c < \"$f\" | tr -d ' ')\"",
                "    sep=','",
                "  done",
                "  echo ']' ;;",
                "get)",
                "  [ -f \"$1\" ] || { echo \"no file $1\" >&2; exit 3; }",
                "  cp \"$1\" \"$2\" ;;",
                "put) cp \"$1\" \"$2\" ;;",
                "delete)",
                "  [ -f \"$1\" ] || { echo \"no file $1\" >&2; exit 3; }",
                "  rm \"$1\" ;;",
                "mkdir) mkdir -p \"$1\" ;;",
                "fail) echo 'the storage said no' >&2; exit 7 ;;",
                "sleep) sleep 6; echo done > \"$1\" ;;",
                "*) exit 9 ;;",
                "esac",
                ""));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
    }

    /// <summary>
    /// The options that make the fake tool keep the files in <see cref="Remote"/>. The folder is
    /// written in the commands, in quotes, as it has a space in it.
    /// </summary>
    private Dictionary<string, string?> ToolOptions(string tool, Dictionary<string, string?>? options = null)
    {
        var remote = Remote + Path.DirectorySeparatorChar;
        return new Dictionary<string, string?>(options ?? [])
        {
            [CommandLineBackend.OPTION_LIST] = $"\"{tool}\" list \"{Remote}\"",
            [CommandLineBackend.OPTION_GET] = $"\"{tool}\" get \"{remote}{{remotename}}\" {{localfile}}",
            [CommandLineBackend.OPTION_PUT] = $"\"{tool}\" put {{localfile}} \"{remote}{{remotename}}\"",
            [CommandLineBackend.OPTION_DELETE] = $"\"{tool}\" delete \"{remote}{{remotename}}\"",
            [CommandLineBackend.OPTION_CREATE_FOLDER] = $"\"{tool}\" mkdir \"{Remote}\"",
            [CommandLineBackend.OPTION_MISSING_EXIT_CODES] = "3",
        };
    }

    /// <summary>Creates the backend through the loader, as an operation does</summary>
    private static IBackend CreateBackend(string url, Dictionary<string, string?> options)
        => BackendLoader.GetBackend(url, options.ToDictionary(x => x.Key, x => (string?)x.Value))
            ?? throw new InvalidOperationException($"No backend for {url}");

    private static Dictionary<string, string?> Commands(string list = "tool list {path}", string get = "tool get {remotepath} {localfile}", string put = "tool put {localfile} {remotepath}", string delete = "tool delete {remotepath}")
        => new()
        {
            [CommandLineBackend.OPTION_LIST] = list,
            [CommandLineBackend.OPTION_GET] = get,
            [CommandLineBackend.OPTION_PUT] = put,
            [CommandLineBackend.OPTION_DELETE] = delete,
        };

    [Test]
    public async Task ABackupIsStoredWithTheToolAndCanBeRestoredAndRecreatedAsync()
    {
        var rnd = new Random(1740);
        for (var i = 0; i < 10; i++)
        {
            var data = new byte[30_000];
            rnd.NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, $"f{i}.bin"), data);
        }

        // The folder does not exist yet, so the first backup has the tool create it
        var options = ToolOptions(WriteFakeTool(), TestOptions.Expand(new { dblock_size = "40kb" }));
        Assert.That(Directory.Exists(Remote), Is.False);

        using (var c = new Library.Main.Controller("cmdline://", options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        Assert.That(Directory.GetFiles(Remote).Count(x => x.Contains(".dblock.")), Is.GreaterThan(1), "The files are stored by the tool");

        // The database is recreated from the files the tool lists and downloads
        File.Delete(DBFILE);
        using (var c = new Library.Main.Controller("cmdline://", options, null))
            TestUtils.AssertResults(await c.RepairAsync());

        using (var c = new Library.Main.Controller("cmdline://", options.Expand(new { restore_path = RESTOREFOLDER }), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        for (var i = 0; i < 10; i++)
            Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, $"f{i}.bin")), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, $"f{i}.bin"))));

        // Deleting the old version deletes its files with the tool
        Directory.Delete(DATAFOLDER, true);
        Directory.CreateDirectory(DATAFOLDER);
        File.WriteAllText(Path.Combine(DATAFOLDER, "small.txt"), "small");
        var before = Directory.GetFiles(Remote).Count(x => x.Contains(".dblock."));
        using (var c = new Library.Main.Controller("cmdline://", options.Expand(new { keep_versions = "1", allow_full_removal = "true" }), null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        Assert.That(Directory.GetFiles(Remote).Count(x => x.Contains(".dblock.")), Is.LessThan(before), "The files of the deleted version are deleted");
        using (var c = new Library.Main.Controller("cmdline://", options.Expand(new { full_remote_verification = "true" }), null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));
    }

    [Test]
    public async Task TheMissingExitCodeReportsAMissingFolderAndFileAsync()
    {
        using var backend = CreateBackend("cmdline://", ToolOptions(WriteFakeTool()));

        Assert.ThrowsAsync<FolderMissingException>(async () => await backend.ListAsync(CancellationToken.None).ToListAsync());

        await backend.CreateFolderAsync(CancellationToken.None);
        Assert.That(await backend.ListAsync(CancellationToken.None).ToListAsync(), Is.Empty);

        var target = Path.Combine(BASEFOLDER, "downloaded");
        Assert.ThrowsAsync<FileMissingException>(() => backend.GetAsync("duplicati-missing.dblock.zip", target, CancellationToken.None));
        Assert.ThrowsAsync<FileMissingException>(() => backend.DeleteAsync("duplicati-missing.dblock.zip", CancellationToken.None));
    }

    [Test]
    public async Task AFileIsPutListedGotAndDeletedAsync()
    {
        using var backend = CreateBackend("cmdline://", ToolOptions(WriteFakeTool()));
        await backend.CreateFolderAsync(CancellationToken.None);

        var source = Path.Combine(BASEFOLDER, "source file.txt");
        File.WriteAllText(source, "hello");
        await backend.PutAsync("duplicati-1.dblock.zip", source, CancellationToken.None);

        var entries = await backend.ListAsync(CancellationToken.None).ToListAsync();
        Assert.That(entries.Select(x => (x.Name, x.Size, x.IsFolder)), Is.EqualTo(new[] { ("duplicati-1.dblock.zip", 5L, false) }));

        var target = Path.Combine(BASEFOLDER, "target file.txt");
        await backend.GetAsync("duplicati-1.dblock.zip", target, CancellationToken.None);
        Assert.That(File.ReadAllText(target), Is.EqualTo("hello"));

        await backend.DeleteAsync("duplicati-1.dblock.zip", CancellationToken.None);
        Assert.That(await backend.ListAsync(CancellationToken.None).ToListAsync(), Is.Empty);
    }

    [Test]
    public void AnotherExitCodeFailsWithTheErrorOutputOfTheTool()
    {
        var tool = WriteFakeTool();
        var options = ToolOptions(tool);
        options[CommandLineBackend.OPTION_DELETE] = $"\"{tool}\" fail";
        using var backend = CreateBackend("cmdline://", options);

        var ex = Assert.ThrowsAsync<UserInformationException>(() => backend.DeleteAsync("duplicati-1.dblock.zip", CancellationToken.None));
        Assert.That(ex!.Message, Does.Contain("exit code 7").And.Contain("the storage said no"));
    }

    [Test]
    public void AnExitCodeOfSuccessCanBeSet()
    {
        var tool = WriteFakeTool();
        var options = ToolOptions(tool);
        options[CommandLineBackend.OPTION_DELETE] = $"\"{tool}\" fail";
        options[CommandLineBackend.OPTION_SUCCESS_EXIT_CODES] = "0, 7";
        using var backend = CreateBackend("cmdline://", options);

        Assert.DoesNotThrowAsync(() => backend.DeleteAsync("duplicati-1.dblock.zip", CancellationToken.None));
    }

    [Test]
    public async Task ACommandThatDoesNotEndIsStoppedAtTheTimeoutAsync()
    {
        var tool = WriteFakeTool();
        var marker = Path.Combine(BASEFOLDER, "still running");
        File.Delete(marker);
        var options = ToolOptions(tool);
        options[CommandLineBackend.OPTION_LIST] = $"\"{tool}\" sleep \"{marker}\"";
        options["list-timeout"] = "1s";
        using var backend = CreateBackend("cmdline://", options);

        Assert.ThrowsAsync<TimeoutException>(async () => await backend.ListAsync(CancellationToken.None).ToListAsync());

        // The tool and what it started are stopped, so nothing writes the file when the sleep is over
        await Task.Delay(TimeSpan.FromSeconds(10));
        Assert.That(File.Exists(marker), Is.False);
    }

    [Test]
    public void ThePlaceholdersAreFilledInAndAValueStaysOneArgument()
    {
        const string name = "duplicati-1.dblock.zip \"--delete-everything\" & echo";
        var command = CommandLineBackend.CommandTemplate.Parse(CommandLineBackend.OPTION_GET,
            "\"/opt/my tool/tool\" get --from={remotepath} \"{localfile}\" {{literal}} {path}",
            ["path", "remotename", "remotepath", "localfile"]);
        var psi = CommandLineBackend.BuildProcessStartInfo(command, new Dictionary<string, string>
        {
            ["path"] = "bucket/folder",
            ["remotename"] = name,
            ["remotepath"] = CommandLineBackend.CombineRemotePath("bucket/folder", name),
            ["localfile"] = "/tmp/a file",
        });

        Assert.That(psi.FileName, Is.EqualTo("/opt/my tool/tool"));
        Assert.That(psi.UseShellExecute, Is.False);
        Assert.That(psi.ArgumentList, Is.EqualTo(new[] { "get", "--from=bucket/folder/" + name, "/tmp/a file", "{literal}", "bucket/folder" }));
    }

    [TestCase("cmdline://bucket/folder", "bucket/folder")]
    [TestCase("cmdline://folder", "folder")]
    [TestCase("cmdline://", "")]
    public void ThePathIsTheFolderOfTheUrl(string url, string expected)
    {
        using var backend = new CommandLineBackend(url, Commands());
        Assert.That(backend.FolderPath, Is.EqualTo(expected));
    }

    [TestCase("", "file.zip")]
    [TestCase("folder", "folder/file.zip")]
    [TestCase("folder/", "folder/file.zip")]
    public void TheRemotePathJoinsTheFolderAndTheName(string folder, string expected)
        => Assert.That(CommandLineBackend.CombineRemotePath(folder, "file.zip"), Is.EqualTo(expected));

    [TestCase("../file.zip")]
    [TestCase("sub\\file.zip")]
    [TestCase("..")]
    public void ARemoteNameOutsideTheFolderIsRejected(string name)
        => Assert.Throws<ArgumentException>(() => CommandLineBackend.CombineRemotePath("folder", name));

    [TestCase("tool list {remotename}", "remotename")]
    [TestCase("tool list {localfile}", "localfile")]
    public void APlaceholderTheOperationHasNoValueForIsRejected(string command, string placeholder)
    {
        var ex = Assert.Throws<UserInformationException>(() => new CommandLineBackend("cmdline://", Commands(list: command)));
        Assert.That(ex!.Message, Does.Contain("{" + placeholder + "}").And.Contain(CommandLineBackend.OPTION_LIST));
    }

    [Test]
    public void ALocalFileInTheDeleteCommandIsRejected()
    {
        var ex = Assert.Throws<UserInformationException>(() => new CommandLineBackend("cmdline://", Commands(delete: "tool delete {localfile}")));
        Assert.That(ex!.Message, Does.Contain("{localfile}").And.Contain(CommandLineBackend.OPTION_DELETE));
    }

    [TestCase("tool get {remote} {localfile}", "is not known")]
    [TestCase("tool get {remotepath {localfile}", "not closed")]
    [TestCase("tool get remotepath} {localfile}", "not closed")]
    public void AWrongPlaceholderIsRejected(string command, string message)
    {
        var ex = Assert.Throws<UserInformationException>(() => new CommandLineBackend("cmdline://", Commands(get: command)));
        Assert.That(ex!.Message, Does.Contain(message));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void AMissingCommandIsRejected(string? command)
    {
        var options = Commands();
        options[CommandLineBackend.OPTION_PUT] = command;
        var ex = Assert.Throws<UserInformationException>(() => new CommandLineBackend("cmdline://", options));
        Assert.That(ex!.Message, Does.Contain(CommandLineBackend.OPTION_PUT));
    }

    [TestCase("\"\" list")]
    [TestCase("\"\"")]
    public void ACommandWithoutAProgramIsRejected(string command)
    {
        var ex = Assert.Throws<UserInformationException>(() => new CommandLineBackend("cmdline://", Commands(list: command)));
        Assert.That(ex!.Message, Does.Contain("does not name a program"));
    }

    [Test]
    public void TheCommandIsSplitAsACommandLine()
    {
        Assert.That(CommandLineBackend.CommandTemplate.SplitArguments("tool  \"a b\" c\\d \"e\\\"f\" \"g\"\"h\" \t i"),
            Is.EqualTo(new[] { "tool", "a b", "c\\d", "e\"f", "g\"h", "i" }));
    }

    [TestCase(null, new[] { 0 })]
    [TestCase("0, 1,-2", new[] { 0, 1, -2 })]
    public void TheExitCodesAreRead(string? value, int[] expected)
        => Assert.That(CommandLineBackend.ParseExitCodes(value, [0]), Is.EquivalentTo(expected));

    [TestCase("0;1")]
    [TestCase("zero")]
    [TestCase("0,")]
    public void WrongExitCodesAreRejected(string value)
        => Assert.Throws<UserInformationException>(() => CommandLineBackend.ParseExitCodes(value, [0]));

    [Test]
    public void TheListOutputOfRcloneIsRead()
    {
        var entries = CommandLineBackend.ParseListOutput("""
            [
            {"Path":"duplicati-1.dblock.zip","Name":"duplicati-1.dblock.zip","Size":1234,"MimeType":"application/zip","ModTime":"2017-05-31T16:15:57.034468261+01:00","IsDir":false},
            {"Path":"sub","Name":"sub","Size":-1,"ModTime":"2017-05-31T16:15:57Z","IsDir":true},
            {"Name":"plain"}
            ]
            """);

        Assert.That(entries.Select(x => (x.Name, x.Size, x.IsFolder)), Is.EqualTo(new[]
        {
            ("duplicati-1.dblock.zip", 1234L, false),
            ("sub", -1L, true),
            ("plain", -1L, false),
        }));
        Assert.That(entries[0].LastModification, Is.EqualTo(new DateTime(2017, 5, 31, 15, 15, 57, 34, DateTimeKind.Utc)).Within(TimeSpan.FromMilliseconds(1)));
        Assert.That(entries[0].LastModification.Kind, Is.EqualTo(DateTimeKind.Utc));
        Assert.That(entries[2].LastModification, Is.EqualTo(new DateTime(0, DateTimeKind.Utc)));
    }

    [TestCase("not json")]
    [TestCase("{\"Name\":\"a\"}")]
    public void AListOutputThatIsNotAnArrayIsRejectedWithTheOutput(string output)
    {
        var ex = Assert.Throws<UserInformationException>(() => CommandLineBackend.ParseListOutput(output));
        Assert.That(ex!.Message, Does.Contain(output));
    }

    [Test]
    public void TextAfterTheListIsIgnored()
        => Assert.That(CommandLineBackend.ParseListOutput("[{\"Name\":\"a\"}]\nTransferred: 0 B\n").Select(x => x.Name), Is.EqualTo(new[] { "a" }));

    [Test]
    public void AListFromAScriptIsRead()
    {
        // A simple script may quote the numbers, or leave a comma after the last file or the last value of a file
        var entries = CommandLineBackend.ParseListOutput("""
            [
            {"Name":"a","Size":"12","ModTime":null,"IsDir":null},
            {"Name":"b","Size":null},
            {"Name":"c","Size":3,},
            ]
            """);

        Assert.That(entries.Select(x => (x.Name, x.Size, x.IsFolder)), Is.EqualTo(new[] { ("a", 12L, false), ("b", -1L, false), ("c", 3L, false) }));
    }

    [TestCase("[{\"Size\":1}]")]
    [TestCase("[\"a\"]")]
    [TestCase("[{\"Name\":1}]")]
    public void AListEntryWithoutANameIsRejected(string output)
        => Assert.Throws<UserInformationException>(() => CommandLineBackend.ParseListOutput(output));

    [Test]
    public void TheDescriptionsShowThePlaceholders()
    {
        using var backend = new CommandLineBackend();
        Assert.That(backend.Description, Does.Contain(" {path} is the folder").And.Contain(" {localfile} is the local file").And.Contain("Write {{ and }} for").And.Not.Contain("{AppName}"));

        var list = backend.SupportedCommands.Single(x => x.Name == CommandLineBackend.OPTION_LIST).LongDescription;
        Assert.That(list, Does.Contain("tool list {path}."));
        var get = backend.SupportedCommands.Single(x => x.Name == CommandLineBackend.OPTION_GET).LongDescription;
        Assert.That(get, Does.Contain("tool download {remotepath} {localfile}."));
        foreach (var option in backend.SupportedCommands)
            Assert.That(option.LongDescription, Does.Not.Contain("{{").And.Not.Contain("}}"), option.Name);
    }

    [Test]
    public void TheErrorsShowThePlaceholders()
    {
        var ex = Assert.Throws<UserInformationException>(() => new CommandLineBackend("cmdline://", Commands(get: "tool get {remote} {localfile}")));
        Assert.That(ex!.Message, Does.Contain("The placeholder {remote} in --" + CommandLineBackend.OPTION_GET).And.Contain("{path}, {remotename}, {remotepath} and {localfile}").And.Contain("Write {{ and }}"));
    }

    [Test]
    public void TheBackendIsLoadedByItsScheme()
    {
        Assert.That(BackendLoader.Keys, Does.Contain("cmdline"));
        using var backend = BackendLoader.GetBackend("cmdline://folder", Commands());
        Assert.That(backend, Is.InstanceOf<CommandLineBackend>());
    }
}
