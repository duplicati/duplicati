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
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.GoogleWorkspace;
using Duplicati.Proprietary.GoogleWorkspace.SourceItems;
using Google.Apis.Tasks.v1.Data;
using NUnit.Framework;
using Task = System.Threading.Tasks.Task;

namespace Duplicati.UnitTest.GoogleWorkspace;

/// <summary>
/// Backs up and restores tasks that were completed in the Google apps, which are hidden
/// </summary>
[NonParallelizable]
public class GoogleCompletedTaskTests
{
    /// <summary>
    /// A task list with an open task, a completed task and a task that was completed in a Google app
    /// </summary>
    private sealed class FakeTasks : GoogleRestoreFake
    {
        /// <summary>
        /// The bodies of the created tasks
        /// </summary>
        public readonly List<string> Created = [];

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            switch (request.Method, request.Path)
            {
                case ("GET", "/tasks/v1/users/@me/lists"):
                    return Json(new { items = new[] { new { id = "restored", title = "Work" } } });

                case ("GET", "/tasks/v1/lists/restored/tasks"):
                    // All tasks were hidden after they were restored
                    return Json(new { items = Created.Where(_ => request.Query.GetValueOrDefault("showHidden") == "true").Select(x => JsonNode.Parse(x)) });

                case ("POST", "/tasks/v1/lists/restored/tasks"):
                    Created.Add(System.Text.Encoding.UTF8.GetString(request.Body));
                    return Json(new { id = $"new{Created.Count}" });

                case ("GET", "/tasks/v1/lists/source/tasks"):
                    var tasks = new[]
                    {
                        new { id = "open", title = "Open", status = "needsAction", hidden = false },
                        new { id = "completed", title = "Completed", status = "completed", hidden = false },
                        new { id = "hidden", title = "Hidden", status = "completed", hidden = true }
                    };
                    var showHidden = request.Query.GetValueOrDefault("showHidden") == "true";
                    return Json(new { items = tasks.Where(x => showHidden || !x.hidden) });

                default:
                    return null;
            }
        }
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task HiddenTasksAreBackedUpAndRestoredAsVisibleTasks()
    {
        var fake = new FakeTasks();
        var options = OptionsHelper.ParseOptions(new Dictionary<string, string?> { ["machine-id"] = "test-machine" });
        var service = GoogleWorkspaceTestSupport.CreateApiHelper(fake, options, false).GetTasksService(GoogleRestoreFake.USER);
        var list = new TaskListSourceEntry("Tasks", GoogleRestoreFake.USER, new TaskList { Id = "source" }, service);

        var items = new List<GoogleRestoreTestSupport.Item> { new("Tasks/source/", "TaskList", null, new Dictionary<string, string?> { ["gsuite:Name"] = "Work" }) };
        await foreach (var entry in list.Enumerate(CancellationToken.None))
        {
            using var content = new MemoryStream();
            using (var stream = await entry.OpenRead(CancellationToken.None))
                await stream.CopyToAsync(content);
            items.Add(new($"Tasks/source/{Path.GetFileName(entry.Path)}", "Task", content.ToArray(), new Dictionary<string, string?>()));
        }

        Assert.That(items.Skip(1).Select(x => x.Path), Is.EqualTo(new[] { "Tasks/source/open.json", "Tasks/source/completed.json", "Tasks/source/hidden.json" }));

        var messages = await GoogleRestoreTestSupport.RestoreAsync(fake, false, items);
        Assert.That(messages.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.FormattedMessage), Is.Empty);
        Assert.That(fake.UnexpectedRequests, Is.Empty);
        Assert.That(fake.Created, Has.Count.EqualTo(3));
        Assert.That(fake.Created, Has.None.Contains("\"hidden\":true"), "The hidden state is set by Google and cannot be written");

        await GoogleRestoreTestSupport.RestoreAsync(fake, false, items);
        Assert.That(fake.Created, Has.Count.EqualTo(3), "Hidden tasks in the list are not restored again");
    }
}
