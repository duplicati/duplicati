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

namespace Duplicati.Backend.Tests.OpenStack;

/// <summary>
/// OpenStack tests against Swift with Keystone started in a container, so they need no account at a provider
/// </summary>
[TestClass]
public sealed class OpenStackSwiftTests : BaseTest
{
    private const string SwiftImage = "ghcr.io/cscfi/docker-keystone-swift:2026.9.0";
    private const int KeystonePort = 5000;
    private const int SwiftPort = 8080;

    /// <summary>The region the image registers its services in</summary>
    private const string Region = "RegionOne";
    /// <summary>The user, the project and the domain the image is made with</summary>
    private const string Username = "swift";
    private const string Project = "swift-project";
    private const string Domain = "Default";
    /// <summary>
    /// The password of the user, which the image is made with and only exists inside the container
    /// </summary>
    private const string Password = "veryfast";

    /// <summary>
    /// Starts Keystone and Swift and runs the backend tester against them, signing in with Keystone v3
    /// </summary>
    [TestMethod]
    public async Task TestOpenStackSwiftWithKeystoneV3()
    {
        var outputConsumer = new OutputConsumer();
        var container = new ContainerBuilder()
            .WithImage(SwiftImage)
            .WithPortBinding(KeystonePort, true)
            .WithPortBinding(SwiftPort, true)
            .WithOutputConsumer(outputConsumer)
            // Keystone answers before Swift is registered, so this waits until the service list has it
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilCommandIsCompleted("sh", "-c", "openstack endpoint list --service object-store --interface public -f value -c ID | grep -q .")
                .UntilHttpRequestIsSucceeded(r => r.ForPort(SwiftPort).ForPath("/healthcheck")))
            .Build();

        Console.WriteLine("Starting container");
        await container.StartAsync();

        try
        {
            // Keystone tells the client where Swift is, and the image has a fixed address for it.
            // The client has to get the port that is mapped for this container.
            var swiftUrl = $"http://{container.Hostname}:{container.GetMappedPublicPort(SwiftPort)}/v1/AUTH_%(project_id)s";
            var result = await container.ExecAsync(["sh", "-c", $"openstack endpoint set --url '{swiftUrl}' \"$(openstack endpoint list --service object-store --interface public -f value -c ID)\""]);
            Assert.AreEqual(0, result.ExitCode, result.Stdout + result.Stderr);

            var authUri = $"http://{container.Hostname}:{container.GetMappedPublicPort(KeystonePort)}/v3";
            var exitCode = CommandLine.BackendTester.Program.Main(
                new[]
                {
                    $"openstack://duplicati-test/folder/?openstack-authuri={Uri.EscapeDataString(authUri)}&openstack-version=v3&openstack-domain-name={Domain}&openstack-tenant-name={Project}&openstack-region={Region}&auth-username={Username}&auth-password={Password}"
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
