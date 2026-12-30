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

namespace Duplicati.Backend.Tests.GCS;

/// <summary>
/// Google Cloud Storage tests against the fake-gcs-server emulator started in a container, so they need no Google account
/// </summary>
[TestClass]
public sealed class GCSEmulatorTests : BaseTest
{
    private const string EmulatorImage = "fsouza/fake-gcs-server:1.56.1";
    private const string Bucket = "duplicati-test";
    private const int Port = 4443;

    /// <summary>
    /// Starts the emulator and runs the backend tester against it
    /// </summary>
    [TestMethod]
    public async Task TestGCSEmulator()
    {
        var outputConsumer = new OutputConsumer();
        var container = new ContainerBuilder()
            .WithImage(EmulatorImage)
            .WithCommand("-scheme", "http", "-port", Port.ToString(), "-backend", "memory")
            .WithPortBinding(Port, true)
            .WithOutputConsumer(outputConsumer)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(Port).ForPath("/storage/v1/b")))
            .Build();

        Console.WriteLine("Starting container");
        await container.StartAsync();

        try
        {
            var endpoint = $"http://{container.Hostname}:{container.GetMappedPublicPort(Port)}";
            using (var client = new HttpClient())
            {
                // An upload is sent to the address the emulator answers with, so it has to know the mapped port
                (await client.PutAsJsonAsync($"{endpoint}/_internal/config", new { externalUrl = endpoint })).EnsureSuccessStatusCode();
                (await client.PostAsJsonAsync($"{endpoint}/storage/v1/b?project=duplicati-test", new { name = Bucket })).EnsureSuccessStatusCode();
            }

            // The emulator does not check the token, but the backend needs one of the ways to sign in
            var exitCode = CommandLine.BackendTester.Program.Main(
                new[]
                {
                    $"gcs://{Bucket}/folder/?gcs-endpoint={Uri.EscapeDataString(endpoint)}&gcs-access-token=not-checked-by-the-emulator"
                }.Concat(Parameters.GlobalTestParameters).ToArray());

            if (exitCode != 0)
            {
                Console.WriteLine(await outputConsumer.GetStreamsOutput());
                Assert.Fail("BackendTester is returning non-zero exit code, check logs for details");
            }
        }
        finally
        {
            await container.StopAsync();
        }
    }
}
