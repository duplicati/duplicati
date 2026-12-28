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
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using ServerUtilProgram = Duplicati.CommandLine.ServerUtil.Program;

namespace Duplicati.UnitTest;

/// <summary>
/// Runs commands of ServerUtil from the command line against a stand-in for the server
/// </summary>
[TestFixture]
[Category("ServerUtil")]
[NonParallelizable] // Redirects Console.Out and uses the shared OutputInterceptorBinder
public class ServerUtilCommandTests
{
    /// <summary>
    /// Stands in for the server: accepts any login and answers the other requests with a function
    /// </summary>
    private sealed class StubServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<string, string, string, (int Status, string Body)> _respond;
        private int _logins;

        /// <summary>
        /// The address of the server
        /// </summary>
        public string Url { get; }

        /// <summary>
        /// Starts the server
        /// </summary>
        /// <param name="respond">Gets the status code and JSON for a request path, a request body and the number of the login that is used</param>
        public StubServer(Func<string, string, string, (int Status, string Body)> respond)
        {
            _respond = respond;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            }

            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    using var reader = new StreamReader(context.Request.InputStream);
                    var body = await reader.ReadToEndAsync();
                    var path = context.Request.Url!.AbsolutePath["/api/v1/".Length..];
                    var (status, json) = path == "auth/login"
                        ? (200, $$"""{"AccessToken":"{{++_logins}}"}""")
                        : _respond(path, body, context.Request.Headers["Authorization"]!["Bearer ".Length..]);

                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
                    context.Response.Close();
                }
            }
            catch (Exception) when (!_listener.IsListening)
            {
            }
        }

        public void Dispose() => _listener.Close();
    }

    /// <summary>
    /// Runs a command, and fails if it does not end
    /// </summary>
    /// <param name="server">The server to use</param>
    /// <param name="args">The command and its arguments</param>
    /// <returns>The exit code and the output</returns>
    private static async Task<(int ExitCode, string Output)> RunAsync(StubServer server, params string[] args)
    {
        using var settingsFile = new Library.Utility.TempFile();
        File.WriteAllText(settingsFile, "[]");

        var originalOut = Console.Out;
        var output = new StringWriter();
        try
        {
            Console.SetOut(TextWriter.Synchronized(output));
            var command = Task.Run(() => ServerUtilProgram.MainAsync([.. args, "--hosturl", server.Url, "--password", "test", "--settings-file", settingsFile]));
            if (await Task.WhenAny(command, Task.Delay(TimeSpan.FromSeconds(20))) != command)
            {
                // Without a server, the command cannot connect again and ends
                server.Dispose();
                await Task.WhenAny(command, Task.Delay(TimeSpan.FromSeconds(20)));
                Assert.Fail("The command did not end");
            }

            return (await command, output.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    /// <summary>
    /// The list of backups with a single backup
    /// </summary>
    /// <param name="name">The name of the backup</param>
    private static string BackupList(string name)
        => JsonSerializer.Serialize(new[] { new { Backup = new { ID = "1", Name = name } } });

    [Test]
    public async Task ExportReplacesCharactersThatAFilenameCannotHaveAsync()
    {
        using var folder = new Library.Utility.TempFolder();
        using var server = new StubServer((path, _, _) => path switch
        {
            "backups" => (200, BackupList("Photos/2026")),
            "backup/1/export" => (200, """{"exported":true}"""),
            _ => (404, "{}")
        });

        var (exitCode, output) = await RunAsync(server, "export", "1", "--unencrypted", "--destination", folder);

        Assert.That(exitCode, Is.EqualTo(0), output);
        Assert.That(Directory.GetFiles(folder).Select(Path.GetFileName), Is.EqualTo(new[] { "1-Photos_2026.json" }));
    }

    [Test]
    [TestCase(true)]
    [TestCase(false)]
    public async Task ImportInJsonModeNeedsAPassphraseOnlyWhenNoneIsGivenAsync(bool givePassphrase)
    {
        using var file = new Library.Utility.TempFile();
        File.WriteAllText(file, "AES-encrypted configuration");
        string? sentPassphrase = null;
        using var server = new StubServer((path, body, _) =>
        {
            if (path == "backups/import")
            {
                sentPassphrase = JsonDocument.Parse(body).RootElement.GetProperty("passphrase").GetString();
                return (200, """{"Id":"1"}""");
            }

            return path == "backup/1" ? (200, """{"Backup":{"ID":"1","Name":"Imported"}}""") : (404, "{}");
        });

        var (exitCode, output) = await RunAsync(server, givePassphrase ? ["import", file, "secret", "--json"] : ["import", file, "--json"]);

        Assert.That(exitCode, Is.EqualTo(givePassphrase ? 0 : 2), output);
        Assert.That(sentPassphrase, Is.EqualTo(givePassphrase ? "secret" : null));
    }

    /// <summary>
    /// The state of the server
    /// </summary>
    /// <param name="running">The IDs of the backups that are running</param>
    private static string State(params string[] running)
    {
        var tasks = running.Select(x => new object[] { 10 + int.Parse(x), x })
            .Select(x => new { Item1 = x[0], Item2 = x[1] })
            .ToArray();
        return JsonSerializer.Serialize(new { ActiveTask = tasks.FirstOrDefault(), ActiveTasks = tasks, ProgramState = "Running", SchedulerQueueIds = Array.Empty<object>() });
    }

    /// <summary>
    /// The log of a backup that finished with an error, which gives the exit code 3
    /// </summary>
    private static readonly string FinishedLog = JsonSerializer.Serialize(new[] { new { Message = """{"ParsedResult":"Error"}""" } });

    /// <summary>
    /// Runs the backup with the ID 1 and waits for it
    /// </summary>
    /// <param name="states">The states the server reports, where the last one is repeated, and null refuses the first login from then on</param>
    /// <returns>The exit code, the output and the number of states that were left when the log was read</returns>
    private static async Task<(int ExitCode, string Output, int StatesLeft)> RunAndWaitAsync(params string?[] states)
    {
        var remaining = new Queue<string?>(states);
        var firstLoginRefused = false;
        var left = -1;
        using var server = new StubServer((path, _, login) =>
        {
            if (path == "serverstate" && remaining.Peek() == null)
            {
                remaining.Dequeue();
                firstLoginRefused = true;
            }

            if (firstLoginRefused && login == "1")
                return (401, "{}");

            switch (path)
            {
                case "backups":
                    return (200, BackupList("Documents"));
                case "backup/1/run":
                    return (200, """{"Status":"OK","ID":11}""");
                case "serverstate":
                    return (200, remaining.Count > 1 ? remaining.Dequeue()! : remaining.Peek()!);
                case "backup/1/log":
                    left = remaining.Count - 1;
                    return (200, FinishedLog);
                default:
                    return (404, "{}");
            }
        });

        var (exitCode, output) = await RunAsync(server, "run", "1", "--wait", "--poll-interval", "1");
        return (exitCode, output, left);
    }

    [Test]
    public async Task RunWithWaitEndsWhenTheBackupIsAlreadyFinishedAsync()
    {
        var (exitCode, output, _) = await RunAndWaitAsync(State());
        Assert.That(exitCode, Is.EqualTo(3), output);
    }

    [Test]
    public async Task RunWithWaitReadsTheResultWithTheNewLoginAsync()
    {
        var (exitCode, output, _) = await RunAndWaitAsync(State("1"), null, State("1"), State());
        Assert.That(exitCode, Is.EqualTo(3), output);
    }

    [Test]
    public async Task RunWithWaitEndsWhenTheBackupFinishedBeforeTheNewLoginAsync()
    {
        var (exitCode, output, _) = await RunAndWaitAsync(State("1"), null, State());
        Assert.That(exitCode, Is.EqualTo(3), output);
    }

    [Test]
    public async Task RunWithWaitFollowsABackupThatRunsBesideAnotherAsync()
    {
        var (exitCode, output, left) = await RunAndWaitAsync(State("2", "1"), State("2", "1"), State("2"));
        Assert.That(exitCode, Is.EqualTo(3), output);
        Assert.That(left, Is.EqualTo(0), "The log was read while the backup was running");
    }

    [Test]
    public async Task RunWithWaitWorksWithAServerThatReportsOneTaskAsync()
    {
        var running = """{"ActiveTask":{"Item1":11,"Item2":"1"},"ProgramState":"Running","SchedulerQueueIds":[]}""";
        var idle = """{"ActiveTask":null,"ProgramState":"Running","SchedulerQueueIds":[]}""";
        var (exitCode, output, left) = await RunAndWaitAsync(running, running, idle);
        Assert.That(exitCode, Is.EqualTo(3), output);
        Assert.That(left, Is.EqualTo(0), "The log was read while the backup was running");
    }

    [Test]
    public async Task RunWithWaitFollowsABackupThatStartsWhileTheStateIsCollectedAsync()
    {
        var (exitCode, output, left) = await RunAndWaitAsync(State(), State("1"), State());
        Assert.That(exitCode, Is.EqualTo(3), output);
        Assert.That(left, Is.EqualTo(0), "The log was read while the backup was running");
    }

    /// <summary>
    /// Runs the backup with the ID 1, which is finished at the first check, and waits for it
    /// </summary>
    /// <param name="task">The state of the task of this run, or <c>null</c> if the server does not know the task</param>
    /// <param name="log">The log of the backup</param>
    /// <returns>The exit code and the output</returns>
    private static async Task<(int ExitCode, string Output)> RunFinishedAsync(object? task, string log)
    {
        using var server = new StubServer((path, _, _) => path switch
        {
            "backups" => (200, BackupList("Documents")),
            "backup/1/run" => (200, """{"Status":"OK","ID":11}"""),
            "serverstate" => (200, State()),
            "task/11" when task != null => (200, JsonSerializer.Serialize(task)),
            "backup/1/log" => (200, log),
            _ => (404, "{}")
        });
        return await RunAsync(server, "run", "1", "--wait", "--poll-interval", "1");
    }

    /// <summary>
    /// The log of a backup with a result
    /// </summary>
    private static string LogWith(string result)
        => JsonSerializer.Serialize(new[] { new { Message = JsonSerializer.Serialize(new { ParsedResult = result }) } });

    [Test]
    public async Task RunWithWaitReportsARunThatFailedWithoutALogAsync()
    {
        // A backup that fails before its local database is made has no place to write a log to
        var (exitCode, output) = await RunFinishedAsync(
            new { Status = "Failed", ID = 11, ErrorMessage = "The source folder is missing" },
            "[]");

        Assert.That(exitCode, Is.EqualTo(4), output);
        Assert.That(output, Does.Contain("The source folder is missing"));
    }

    [TestCase("[]")]
    [TestCase("""[{"Message":"not json"}]""")]
    public async Task RunWithWaitFailsWhenTheResultIsUnknownAsync(string log)
    {
        var (exitCode, output) = await RunFinishedAsync(null, log);
        Assert.That(exitCode, Is.EqualTo(1), output);
    }

    [Test]
    public async Task RunWithWaitSucceedsWhenTheServerSaysSoWithoutALogAsync()
    {
        var (exitCode, output) = await RunFinishedAsync(new { Status = "Completed", ID = 11 }, "[]");
        Assert.That(exitCode, Is.EqualTo(0), output);
    }

    [TestCase("Success", 0)]
    [TestCase("Warning", 2)]
    [TestCase("Error", 3)]
    [TestCase("Fatal", 4)]
    public async Task RunWithWaitUsesTheLogOfACompletedRunAsync(string result, int expected)
    {
        var (exitCode, output) = await RunFinishedAsync(new { Status = "Completed", ID = 11 }, LogWith(result));
        Assert.That(exitCode, Is.EqualTo(expected), output);
    }
}
