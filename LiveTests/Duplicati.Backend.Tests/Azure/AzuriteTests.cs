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

namespace Duplicati.Backend.Tests.Azure;

/// <summary>
/// Azure Blob tests against the Azurite emulator started in a container, so they need no Azure account
/// </summary>
[TestClass]
public sealed class AzuriteTests : BaseTest
{
    private const string AzuriteImage = "mcr.microsoft.com/azure-storage/azurite:3.38.0";
    private const string AccountName = "duplicatitest";
    private const int BlobPort = 10000;

    /// <summary>
    /// The key of the test account, which only exists inside the container
    /// </summary>
    private static readonly string AccountKey = Convert.ToBase64String(Encoding.UTF8.GetBytes("duplicati-azurite-test-account-key"));

    /// <summary>
    /// Starts Azurite and runs the backend tester against it
    /// </summary>
    [TestMethod]
    public async Task TestAzurite()
    {
        var outputConsumer = new OutputConsumer();
        var container = new ContainerBuilder()
            .WithImage(AzuriteImage)
            .WithEnvironment("AZURITE_ACCOUNTS", $"{AccountName}:{AccountKey}")
            // A newer client library asks for an API version that this Azurite does not know yet
            .WithCommand("azurite-blob", "--blobHost", "0.0.0.0", "--skipApiVersionCheck")
            .WithPortBinding(BlobPort, true)
            .WithOutputConsumer(outputConsumer)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Azurite Blob service successfully listens"))
            .Build();

        Console.WriteLine("Starting container");
        await container.StartAsync();

        try
        {
            // Azurite has the account name in the path, and not in the host name.
            // As the mapped port is not the default port of Azurite, the client library only accepts that for an IP address.
            var address = (await System.Net.Dns.GetHostAddressesAsync(container.Hostname))
                .First(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            var endpoint = $"http://{address}:{container.GetMappedPublicPort(BlobPort)}/{AccountName}";
            var exitCode = CommandLine.BackendTester.Program.Main(
                new[]
                {
                    $"azure://duplicati-test/?azure-blob-endpoint={Uri.EscapeDataString(endpoint)}&auth-username={AccountName}&auth-password={Uri.EscapeDataString(AccountKey)}"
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
