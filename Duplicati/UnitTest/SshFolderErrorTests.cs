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

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using NUnit.Framework;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Only an answer of the server can say that the destination folder is missing. Callers create the
/// folder, or take the destination for empty, on that error. No network: the client is a proxy.
/// </summary>
[TestFixture]
[Category("Backend")]
public class SshFolderErrorTests
{
    /// <summary>
    /// A client that starts in the root of the server, and fails or never ends when the folder is changed
    /// </summary>
    public class ClientProxy : DispatchProxy
    {
        public Func<Task> ChangeDirectory = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.Name switch
            {
                "get_" + nameof(ISftpClient.WorkingDirectory) => "/",
                nameof(ISftpClient.ChangeDirectoryAsync) => ChangeDirectory(),
                _ => throw new NotImplementedException(targetMethod.Name)
            };
    }

    private static Exception Catch(Func<Task> changeDirectory, CancellationToken cancelToken)
    {
        var client = DispatchProxy.Create<ISftpClient, ClientProxy>();
        ((ClientProxy)(object)client).ChangeDirectory = changeDirectory;
        using var backend = new Library.Backend.SSHv2("ssh://user@server.invalid/folder", new Dictionary<string, string?> { ["short-timeout"] = "1s" });

        return Assert.CatchAsync(() => backend.SetWorkingDirectory(client, cancelToken))!;
    }

    private static Exception Catch(Exception error)
        => Catch(() => Task.FromException(error), CancellationToken.None);

    [Test]
    public void AFolderThatTheServerCannotOpenIsMissing()
    {
        Assert.That(Catch(new SftpPathNotFoundException("No such file")), Is.TypeOf<FolderMissingException>());
        Assert.That(Catch(new SftpException(StatusCode.Failure, "Failure")), Is.TypeOf<FolderMissingException>());
    }

    [Test]
    public void AFolderWithoutPermissionIsNotMissing()
    {
        var ex = Catch(new SftpPermissionDeniedException("Permission denied"));

        Assert.That(ex, Is.TypeOf<FolderAccessDeniedException>());
        Assert.That(ex.Message, Does.Contain("folder").And.Contain("Permission denied"));
    }

    [Test]
    public void ALostConnectionIsNotAMissingFolder()
        => Assert.That(Catch(new SshConnectionException("The connection was closed by the server")), Is.TypeOf<SshConnectionException>());

    [Test]
    public void AServerThatDoesNotAnswerIsNotAMissingFolder()
        => Assert.That(Catch(() => new TaskCompletionSource().Task, CancellationToken.None), Is.TypeOf<TimeoutException>());

    [Test]
    public void ACancelledOperationIsNotAMissingFolder()
        => Assert.That(Catch(() => new TaskCompletionSource().Task, new CancellationToken(true)), Is.InstanceOf<OperationCanceledException>());
}
