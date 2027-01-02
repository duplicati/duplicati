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
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using NUnit.Framework;
using GoogleTask = Google.Apis.Tasks.v1.Data.Task;

namespace Duplicati.UnitTest.GoogleWorkspace;

/// <summary>
/// Restores tasks to a user of a simulated tenant
/// </summary>
[NonParallelizable]
public class GoogleTaskRestoreTests
{
    /// <summary>
    /// A user with one task list, which lists its tasks in small pages
    /// </summary>
    private sealed class FakeTasks : GoogleRestoreFake
    {
        private const int PAGE_SIZE = 2;
        private const string LIST = "work-list";

        /// <summary>
        /// The tasks in the list
        /// </summary>
        public readonly List<JsonObject> Tasks = [];

        /// <summary>
        /// The notes of the tasks in the list
        /// </summary>
        public IEnumerable<string?> Notes => Tasks.Select(x => x["notes"]?.GetValue<string>());

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            switch (request.Method, request.Path)
            {
                case ("GET", "/tasks/v1/users/@me/lists"):
                    return Json(new { items = new[] { new { id = LIST, title = "Work" } } });

                case ("POST", "/tasks/v1/users/@me/lists"):
                    return Json(new { id = LIST, title = "Work" });

                case ("GET", $"/tasks/v1/lists/{LIST}/tasks"):
                    var offset = int.Parse(request.Query.GetValueOrDefault("pageToken") ?? "0");
                    var showHidden = request.Query.GetValueOrDefault("showHidden") == "true";
                    var visible = Tasks.Where(x => showHidden || x["hidden"]?.GetValue<bool>() != true).ToList();
                    return Json(new
                    {
                        items = visible.Skip(offset).Take(PAGE_SIZE),
                        nextPageToken = offset + PAGE_SIZE < visible.Count ? (offset + PAGE_SIZE).ToString() : null
                    });

                case ("POST", $"/tasks/v1/lists/{LIST}/tasks"):
                    var created = JsonNode.Parse(request.Body)!.AsObject();
                    created["id"] = $"new{Tasks.Count}";
                    Tasks.Add(created);
                    return Json(created);

                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// Restores a task list and checks that the restore has no problems
    /// </summary>
    private static async Task RestoreAsync(FakeTasks fake, bool ignoreExisting, params (string Title, string Notes)[] tasks)
    {
        var items = new List<GoogleRestoreTestSupport.Item>
        {
            new("Tasks/source/", "TaskList", null, new Dictionary<string, string?> { ["gsuite:Name"] = "Work" })
        };
        for (var i = 0; i < tasks.Length; i++)
            items.Add(new($"Tasks/source/task{i}.json", "Task",
                JsonSerializer.SerializeToUtf8Bytes(new GoogleTask { Id = $"task{i}", Title = tasks[i].Title, Notes = tasks[i].Notes, Status = "needsAction" }),
                new Dictionary<string, string?>()));

        var messages = await GoogleRestoreTestSupport.RestoreAsync(fake, ignoreExisting, items);
        Assert.That(fake.UnexpectedRequests, Is.Empty);
        Assert.That(messages.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.FormattedMessage), Is.Empty);
    }

    private static readonly (string, string)[] TASKS = [("Call Bob", "about the invoice"), ("Call Bob", "about the contract"), ("Call Alice", "about lunch")];

    [Test]
    [Category("GoogleWorkspace")]
    public async Task TasksWithTheSameTitleAreAllRestored()
    {
        var fake = new FakeTasks();
        await RestoreAsync(fake, false, TASKS);
        Assert.That(fake.Notes, Is.EquivalentTo(TASKS.Select(x => x.Item2)));

        await RestoreAsync(fake, false, TASKS);
        Assert.That(fake.Tasks, Has.Count.EqualTo(TASKS.Length), "Tasks from an earlier restore are not restored again");

        await RestoreAsync(fake, true, TASKS);
        Assert.That(fake.Tasks, Has.Count.EqualTo(TASKS.Length * 2), "Existing tasks are not looked for when they are ignored");
    }

    [Test]
    [Category("GoogleWorkspace")]
    [TestCase(0, false)]
    [TestCase(3, false)]
    [TestCase(0, true)]
    public async Task TaskThatIsAlreadyInTheListIsSkipped(int tasksBefore, bool hidden)
    {
        var fake = new FakeTasks();
        for (var i = 0; i < tasksBefore; i++)
            fake.Tasks.Add(new JsonObject { ["id"] = $"other{i}", ["title"] = $"Other {i}" });
        fake.Tasks.Add(new JsonObject { ["id"] = "existing", ["title"] = "call alice", ["hidden"] = hidden });

        await RestoreAsync(fake, false, TASKS);
        Assert.That(fake.Notes.Where(x => x != null), Is.EquivalentTo(new[] { "about the invoice", "about the contract" }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task OpenTaskIsRestoredWhenACompletedTaskHasTheSameTitle()
    {
        var fake = new FakeTasks();
        // An earlier task with the same title, completed in a Google app
        fake.Tasks.Add(new JsonObject { ["id"] = "earlier", ["title"] = "Call Alice", ["status"] = "completed", ["hidden"] = true });

        await RestoreAsync(fake, false, TASKS);
        Assert.That(fake.Notes.Where(x => x != null), Is.EquivalentTo(TASKS.Select(x => x.Item2)));

        await RestoreAsync(fake, false, TASKS);
        Assert.That(fake.Tasks, Has.Count.EqualTo(TASKS.Length + 1), "The open tasks from the first restore are not restored again");
    }
}
