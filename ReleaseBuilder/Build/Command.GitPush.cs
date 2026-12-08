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
using System.Net.Http.Json;

namespace ReleaseBuilder.Build;

public static partial class Command
{
    /// <summary>
    /// Implementation of the git push command
    /// </summary>
    private static class GitPush
    {
        /// <summary>
        /// Finds the release tags that already use the version number, on any release channel.
        /// Both the local tags and the tags on the remote are checked.
        /// </summary>
        /// <param name="baseDir">The base git dir</param>
        /// <param name="version">The version to look for</param>
        /// <param name="requireRemote">If <c>true</c>, a failure to read the remote tags is an error; otherwise only a warning is written</param>
        /// <returns>The names of the tags that use the version</returns>
        public static async Task<IReadOnlyList<string>> FindTagsForVersion(string baseDir, Version version, bool requireRemote)
        {
            // The push uses "v{version}-{releasename}" and the Github release uses "v{releasename}",
            // where the release name starts with "{version}_"
            string[] patterns = [$"v{version}-*", $"v{version}_*"];

            var localTags = (await ProcessHelper.ExecuteWithOutput(["git", "tag", "--list", .. patterns], workingDirectory: baseDir))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var remoteTags = Array.Empty<string>();
            try
            {
                // Each line is "{hash}\trefs/tags/{name}", with a "^{}" suffix for peeled annotated tags
                remoteTags = (await ProcessHelper.ExecuteWithOutput(["git", "ls-remote", "--tags", "origin", .. patterns], workingDirectory: baseDir))
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(x => x.Split('\t', 2).Last())
                    .Where(x => x.StartsWith("refs/tags/", StringComparison.Ordinal))
                    .Select(x => x.Substring("refs/tags/".Length))
                    .Select(x => x.EndsWith("^{}", StringComparison.Ordinal) ? x.Substring(0, x.Length - "^{}".Length) : x)
                    .ToArray();
            }
            catch (Exception ex)
            {
                if (requireRemote)
                    throw new Exception($"Failed to read the tags from the remote, cannot check if v{version} is already published: {ex.Message}", ex);

                Console.WriteLine($"Warning: Failed to read the tags from the remote, only local tags are checked: {ex.Message}");
            }

            return localTags.Concat(remoteTags).Distinct().Order().ToList();
        }

        /// <summary>
        /// Tags the release and pushes it to the repository
        /// </summary>
        /// <param name="baseDir">The base git dir</param>
        /// <param name="releaseInfo">The release info</param>
        /// <param name="rtcfg">The runtime configuration</param>
        /// <returns>A task that completes when the push is done</returns>
        public static async Task TagAndPush(string baseDir, ReleaseInfo releaseInfo, RuntimeConfig rtcfg)
        {
            // Write the published version to a file
            File.WriteAllText(Path.Combine(baseDir, "ReleaseBuilder", "build_version.txt"), releaseInfo.Version.ToString());

            // Add modified files
            await ProcessHelper.Execute([
                    "git", "add",
                    "ReleaseBuilder/build_version.txt",
                    "changelog.txt"
                ], workingDirectory: baseDir);

            var packageUrl = ReplaceVersionPlaceholders(rtcfg.Configuration.ExtraSettings.PackageUrls.First(), releaseInfo);

            // Make a commit
            await ProcessHelper.Execute([
                    "git", "commit",
                    "-m", $"Version bump to v{releaseInfo.Version}-{releaseInfo.ReleaseName}",
                    "-m", "You can download this build from: ",
                    "-m", $"Binaries: {packageUrl.Replace("${FILENAME}", "")}?version={releaseInfo.Version}",
                    "-m", $"Signature file: {packageUrl.Replace("${FILENAME}", System.Web.HttpUtility.UrlEncode($"duplicati-{releaseInfo.ReleaseName}.signatures.zip"))}"
                ], workingDirectory: baseDir);

            // And tag the release
            await ProcessHelper.Execute([
                    "git", "tag", $"v{releaseInfo.Version}-{releaseInfo.ReleaseName}",
                ], workingDirectory: baseDir);

            // Then push the release
            await ProcessHelper.Execute(["git", "push", "-u", "origin", "head"], workingDirectory: baseDir);
            await ProcessHelper.Execute(["git", "push", "--tags"], workingDirectory: baseDir);
        }

        /// <summary>
        /// The owner of the Github repository
        /// </summary>
        private const string GithubOwner = "duplicati";

        /// <summary>
        /// The name of the Github repository
        /// </summary>
        private const string GithubRepo = "duplicati";

        /// <summary>
        /// The branch that release branches are merged back into
        /// </summary>
        private const string BaseBranch = "master";

        /// <summary>
        /// The Github structure for creating a pull request
        /// </summary>
        /// <param name="title">The pull request title</param>
        /// <param name="head">The branch to merge from</param>
        /// <param name="base">The branch to merge into</param>
        /// <param name="body">The pull request description</param>
        private record GhCreatePullRequest(string title, string head, string @base, string body);

        /// <summary>
        /// The Github structure for a pull request response
        /// </summary>
        /// <param name="number">The pull request number</param>
        /// <param name="html_url">The browser url for the pull request</param>
        private record GhPullRequest(int number, string html_url);

        /// <summary>
        /// The Github structure for merging a pull request
        /// </summary>
        /// <param name="merge_method">The merge method to use</param>
        private record GhMergePullRequest(string merge_method);

        /// <summary>
        /// Creates a Github API request
        /// </summary>
        /// <param name="method">The HTTP method</param>
        /// <param name="path">The path below the repository url</param>
        /// <param name="ghtoken">The Github token</param>
        /// <returns>The request</returns>
        private static HttpRequestMessage CreateGithubRequest(HttpMethod method, string path, string ghtoken)
        {
            var request = new HttpRequestMessage(method, $"https://api.github.com/repos/{GithubOwner}/{GithubRepo}/{path}");
            request.Headers.Add("Accept", "application/vnd.github+json");
            request.Headers.Add("Authorization", $"Bearer {ghtoken}");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            request.Headers.Add("User-Agent", "Duplicati Release Builder v1");
            return request;
        }

        /// <summary>
        /// Throws an exception with the response body if the request failed
        /// </summary>
        /// <param name="response">The response to check</param>
        /// <param name="operation">A description of the operation, used in the error message</param>
        /// <returns>An awaitable task</returns>
        private static async Task EnsureGithubSuccess(HttpResponseMessage response, string operation)
        {
            if (response.IsSuccessStatusCode)
                return;

            var body = await response.Content.ReadAsStringAsync();
            throw new Exception($"Failed to {operation}: {(int)response.StatusCode} {response.ReasonPhrase}: {body}");
        }

        /// <summary>
        /// Creates a pull request for the current branch and merges it into the base branch.
        /// If an open pull request already exists for the branch, that pull request is merged.
        /// </summary>
        /// <param name="baseDir">The base git dir</param>
        /// <param name="releaseInfo">The release info</param>
        /// <param name="rtcfg">The runtime configuration</param>
        /// <returns>A task that completes when the pull request is merged</returns>
        public static async Task CreateAndMergePullRequest(string baseDir, ReleaseInfo releaseInfo, RuntimeConfig rtcfg)
        {
            var branch = (await ProcessHelper.ExecuteWithOutput(["git", "rev-parse", "--abbrev-ref", "HEAD"], workingDirectory: baseDir)).Trim();
            if (string.IsNullOrWhiteSpace(branch) || branch == "HEAD")
            {
                Console.WriteLine("Not on a branch, skipping pull request merge");
                return;
            }

            if (branch == BaseBranch)
            {
                Console.WriteLine($"Already on {BaseBranch}, skipping pull request merge");
                return;
            }

            var ghtoken = File.ReadAllText(rtcfg.Configuration.ConfigFiles.GithubTokenFile).Trim();
            using var httpClient = new HttpClient();

            // Re-use an open pull request, in case one was made manually or by a previous run
            GhPullRequest? pullRequest;
            using (var request = CreateGithubRequest(HttpMethod.Get, $"pulls?state=open&base={Uri.EscapeDataString(BaseBranch)}&head={Uri.EscapeDataString($"{GithubOwner}:{branch}")}", ghtoken))
            using (var response = await httpClient.SendAsync(request))
            {
                await EnsureGithubSuccess(response, "list pull requests");
                pullRequest = (await response.Content.ReadFromJsonAsync<GhPullRequest[]>())?.FirstOrDefault();
            }

            if (pullRequest == null)
            {
                using var request = CreateGithubRequest(HttpMethod.Post, "pulls", ghtoken);
                request.Content = JsonContent.Create(new GhCreatePullRequest(
                    title: $"Release v{releaseInfo.ReleaseName}",
                    head: branch,
                    @base: BaseBranch,
                    body: $"Merges the version bump and changelog for v{releaseInfo.ReleaseName} back into {BaseBranch}."
                ));

                using var response = await httpClient.SendAsync(request);
                await EnsureGithubSuccess(response, "create pull request");
                pullRequest = await response.Content.ReadFromJsonAsync<GhPullRequest>()
                    ?? throw new Exception("Failed to read pull request data");

                Console.WriteLine($"Created pull request: {pullRequest.html_url}");
            }
            else
            {
                Console.WriteLine($"Using existing pull request: {pullRequest.html_url}");
            }

            // Github computes the mergeable state in the background,
            // so a merge right after creation can be rejected
            await Duplicati.Library.Utility.RetryHelper.Retry(async () =>
            {
                // A merge commit keeps the tagged release commit reachable from the base branch
                using var request = CreateGithubRequest(HttpMethod.Put, $"pulls/{pullRequest.number}/merge", ghtoken);
                request.Content = JsonContent.Create(new GhMergePullRequest(merge_method: "merge"));

                using var response = await httpClient.SendAsync(request);
                await EnsureGithubSuccess(response, $"merge pull request {pullRequest.html_url}");
            }, 3, TimeSpan.FromSeconds(5), CancellationToken.None);

            Console.WriteLine($"Merged {branch} into {BaseBranch}");
        }
    }
}
