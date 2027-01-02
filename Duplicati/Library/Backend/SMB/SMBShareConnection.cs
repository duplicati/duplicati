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

using Duplicati.Library.Backend.SMB.Model;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Localization.Short;
using Duplicati.Library.Utility;
using Duplicati.Library.Utility.Options;
using SMBLibrary;
using SMBLibrary.Client;
using FileAttributes = SMBLibrary.FileAttributes;

namespace Duplicati.Library.Backend.SMB;

/// <summary>
/// Class the wraps the SMB connection and file store objects, handling the connection,
/// logon and logoff operations as well as safely disposing resources.
/// </summary>
public class SMBShareConnection : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// The help id of the error for a login that the server refuses
    /// </summary>
    public const string LOGIN_FAILED_HELP_ID = "SMBLoginFailed";

    /// <summary>
    /// SMBConnection client
    /// </summary>
    private readonly SMB2Client _smb2Client;

    /// <summary>
    /// Shared fileStore object.
    /// </summary>
    private readonly ISMBFileStore _smbFileStore;

    /// <summary>
    /// Connection parameters
    /// </summary>
    private readonly SMBConnectionParameters _connectionParameters;

    /// <summary>
    /// The timeouts to use for operations.
    /// </summary>
    private readonly TimeoutOptionsHelper.Timeouts _timeouts;

    /// <summary>
    /// The semaphore to ensure that only one operation is performed at a time.
    /// </summary>
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>
    /// Flag to indicate if the object has been disposed.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Set when an operation timed out or was cancelled and the client was disconnected to end it
    /// </summary>
    private volatile bool _broken;

    /// <summary>
    /// True when the connection was closed after an operation on it timed out, and must be replaced
    /// </summary>
    public bool IsBroken => _broken;

    /// <summary>
    /// This constructor will connect to the server and share as specified in the connection parameters.
    /// 
    /// It throws specific exceptions for connection and authentication failures.
    /// </summary>
    /// <param name="connectionParameters">Connection Parameters</param>
    /// <param name="timeouts">Timeouts to use for operations</param>
    internal SMBShareConnection(SMB2Client client, ISMBFileStore fileStore, SMBConnectionParameters connectionParameters, TimeoutOptionsHelper.Timeouts timeouts)
    {
        _connectionParameters = connectionParameters;
        _timeouts = timeouts;
        _smbFileStore = fileStore;
        _smb2Client = client;
    }

    /// <summary>
    /// Converts the configured read-write timeout to the response timeout used by the SMB client.
    /// The SMB client waits this long for the server to answer each request, including each WRITE and READ chunk.
    /// A zero or infinite timeout disables the wait limit.
    /// </summary>
    /// <param name="readWriteTimeout">The configured read-write timeout</param>
    /// <returns>The response timeout in milliseconds</returns>
    private static int GetResponseTimeoutInMilliseconds(TimeSpan readWriteTimeout)
    {
        if (readWriteTimeout.Ticks <= 0 || readWriteTimeout == Timeout.InfiniteTimeSpan)
            return int.MaxValue;

        return (int)Math.Min(readWriteTimeout.TotalMilliseconds, int.MaxValue);
    }

    /// <summary>
    /// Runs a call with a timeout, and disconnects the client if the call is given up on.
    /// The call may still be waiting for the server on another thread, and the client allows only
    /// one request at a time; closing the socket makes that call return and the client unusable.
    /// </summary>
    /// <param name="client">The client the call uses</param>
    /// <param name="timeout">The timeout to observe</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <param name="func">The call</param>
    /// <returns>The result of the call</returns>
    private static async Task<T> WithTimeoutAsync<T>(SMB2Client client, TimeSpan timeout, CancellationToken cancellationToken, Func<CancellationToken, T> func)
    {
        try
        {
            return await Utility.Utility.WithTimeout(timeout, cancellationToken, func).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            try { client.Disconnect(); }
            catch { }
            throw;
        }
    }

    /// <summary>
    /// Runs a call on this connection with a timeout, and marks the connection as broken if the call is given up on
    /// </summary>
    /// <param name="timeout">The timeout to observe</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <param name="func">The call</param>
    /// <returns>The result of the call</returns>
    private async Task<T> RunAsync<T>(TimeSpan timeout, CancellationToken cancellationToken, Func<CancellationToken, T> func)
    {
        if (_broken)
            throw new UserInformationException(LC.L("The connection to the server was closed after an operation timed out"), "ConnectionClosed");

        try
        {
            return await WithTimeoutAsync(_smb2Client, timeout, cancellationToken, func).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _broken = true;
            throw;
        }
    }

    /// <summary>
    /// Runs a call on this connection with a timeout, and marks the connection as broken if the call is given up on
    /// </summary>
    /// <param name="timeout">The timeout to observe</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <param name="func">The call</param>
    private Task RunAsync(TimeSpan timeout, CancellationToken cancellationToken, Action<CancellationToken> func)
        => RunAsync(timeout, cancellationToken, ct => { func(ct); return true; });

    /// <summary>
    /// Creates a new SMBShareConnection object asynchronously.
    /// </summary>
    /// <param name="connectionParameters">The connection parameters</param>
    /// <param name="timeouts">The timeouts to use for operations</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The SMBShareConnection object</returns>
    /// <exception cref="UserInformationException">Exception to be displayed to user</exception>
    public static async Task<SMBShareConnection> CreateAsync(SMBConnectionParameters connectionParameters, TimeoutOptionsHelper.Timeouts timeouts, CancellationToken cancellationToken)
    {
        var client = new SMB2Client(GetResponseTimeoutInMilliseconds(timeouts.ReadWriteTimeout), connectionParameters.EnableSMB311Support);
        var connected = await WithTimeoutAsync(client, timeouts.ShortTimeout, cancellationToken, _ =>
            client.Connect(connectionParameters.ServerName, connectionParameters.TransportType)
        ).ConfigureAwait(false);

        if (!connected)
            throw new UserInformationException($"{LC.L("Failed to connect to server")} {connectionParameters.ServerName}", "ConnectionError");

        var status = await WithTimeoutAsync(client, timeouts.ShortTimeout, cancellationToken, _ =>
            client.Login(connectionParameters.AuthDomain ?? "", connectionParameters.AuthUser ?? "", connectionParameters.AuthPassword ?? "")
        ).ConfigureAwait(false);

        if (status != NTStatus.STATUS_SUCCESS)
            throw new UserInformationException($"{LC.L("Failed to authenticate to server")} {connectionParameters.ServerName} with status {status}", LOGIN_FAILED_HELP_ID);

        (var res, status) = await WithTimeoutAsync(client, timeouts.ShortTimeout, cancellationToken, _ =>
            {
                var res = client.TreeConnect(connectionParameters.ShareName, out status);
                return (res, status);
            }
        ).ConfigureAwait(false);

        if (status != NTStatus.STATUS_SUCCESS || res == null)
            throw new UserInformationException($"{LC.L("Failed to connect to share")} {connectionParameters.ShareName} with status {status}", "ConnectionError");

        return new SMBShareConnection(client, res, connectionParameters, timeouts);
    }

    /// <summary>
    /// Deletes the file specified in the path specified in the connection parameters.
    /// </summary>
    /// <param name="fileName">Filename to be deleted</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <exception cref="UserInformationException">Exception to be displayed to user</exception>
    public async Task DeleteAsync(string fileName, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            await RunAsync(_timeouts.ShortTimeout, cancellationToken, _ =>
            {
                var status = _smbFileStore.CreateFile(out var fileHandle, out var fileStatus, NormalizeSlashes(Path.Combine(_connectionParameters.Path, fileName)),
                    AccessMask.GENERIC_WRITE | AccessMask.DELETE | AccessMask.SYNCHRONIZE,
                    FileAttributes.Normal,
                    ShareAccess.None,
                    CreateDisposition.FILE_OPEN,
                    CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                    null);

                if (status == NTStatus.STATUS_OBJECT_NAME_NOT_FOUND)
                    throw new FileMissingException();

                if (status == NTStatus.STATUS_SUCCESS)
                {
                    var fileDispositionInformation = new FileDispositionInformation
                    {
                        DeletePending = true
                    };
                    try
                    {
                        status = _smbFileStore.SetFileInformation(fileHandle, fileDispositionInformation);
                        if (status != NTStatus.STATUS_SUCCESS)
                            throw new UserInformationException($"{LC.L("Failed to delete file on DeleteAsync")} with status {status}", "DeleteFileError");
                    }
                    catch
                    {
                        // Release the handle so the file is not left open on the server
                        try { _smbFileStore.CloseFile(fileHandle); }
                        catch { }
                        throw;
                    }
                    status = _smbFileStore.CloseFile(fileHandle);
                    if (status != NTStatus.STATUS_SUCCESS)
                        throw new UserInformationException($"{LC.L("Failed to close file on DeleteAsync")} with status {status}", "CloseFileError");
                }
                else
                {
                    // The file could not be opened, so it was not deleted
                    throw new UserInformationException($"{LC.L("Failed to open file on DeleteAsync")} {fileName} with status {status}", "DeleteFileError");
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Deletes an empty folder below the path specified in the connection parameters.
    /// </summary>
    /// <param name="folderName">The folder to delete, relative to the connection path</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <exception cref="UserInformationException">Exception to be displayed to user</exception>
    public async Task DeleteDirectoryAsync(string folderName, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            await RunAsync(_timeouts.ShortTimeout, cancellationToken, _ =>
            {
                var status = _smbFileStore.CreateFile(out var fileHandle, out var fileStatus, NormalizeSlashes(Path.Combine(_connectionParameters.Path, folderName)),
                    AccessMask.DELETE | AccessMask.SYNCHRONIZE,
                    FileAttributes.Directory,
                    ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete,
                    CreateDisposition.FILE_OPEN,
                    CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                    null);

                // Already gone, which is the outcome the caller asked for
                if (status is NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND)
                    return;

                if (status != NTStatus.STATUS_SUCCESS)
                    throw new UserInformationException($"{LC.L("Failed to open folder on DeleteDirectoryAsync")} {folderName} with status {status}", "DeleteFolderError");

                try
                {
                    status = _smbFileStore.SetFileInformation(fileHandle, new FileDispositionInformation { DeletePending = true });
                    if (status != NTStatus.STATUS_SUCCESS)
                        throw new UserInformationException($"{LC.L("Failed to delete folder on DeleteDirectoryAsync")} with status {status}", "DeleteFolderError");
                }
                catch
                {
                    // Release the handle so the folder is not left open on the server
                    try { _smbFileStore.CloseFile(fileHandle); }
                    catch { }
                    throw;
                }
                status = _smbFileStore.CloseFile(fileHandle);
                if (status != NTStatus.STATUS_SUCCESS)
                    throw new UserInformationException($"{LC.L("Failed to close folder on DeleteDirectoryAsync")} with status {status}", "CloseFileError");
            }).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Create the folder structure specified in the path.
    /// </summary>
    /// <param name="path">Path to create</param>
    /// <param name="cancellationToken">Cancellation Token</param>
    /// <exception cref="UserInformationException">Exception to be displayed to user</exception>
    public async Task CreateFolderAsync(string path, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            // Normalize path separators to forward slashes and trim any trailing separators
            var linuxNormalizedPath = path.Replace('/', '\\').TrimEnd('\\');
            var currentPath = "";

            foreach (var part in linuxNormalizedPath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(part) || part == ".")
                    continue;

                currentPath = currentPath.Length == 0 ? part : $"{currentPath}\\{part}";
                object? fileHandle = null;
                try
                {
                    await RunAsync(_timeouts.ShortTimeout, cancellationToken, _ =>
                    {
                        var status = _smbFileStore.CreateFile(
                            out fileHandle,
                            out var fileStatus,
                            currentPath,
                            AccessMask.GENERIC_WRITE | AccessMask.SYNCHRONIZE,
                            FileAttributes.Normal,
                            ShareAccess.None,
                            CreateDisposition.FILE_CREATE,
                            CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                            null
                        );
                        if (status != NTStatus.STATUS_SUCCESS &&
                            status != NTStatus.STATUS_OBJECT_NAME_COLLISION) // Ignore if directory already exists
                            throw new UserInformationException($"{LC.L("Failed to create directory")} {currentPath} with status{status}", "CreateDirectoryError");
                    }).ConfigureAwait(false);
                }
                finally
                {
                    if (fileHandle != null)
                    {
                        var status = _smbFileStore.CloseFile(fileHandle);
                        if (status != NTStatus.STATUS_SUCCESS)
                            throw new UserInformationException($"{LC.L("Failed to close file handle on CreateFolderAsync")} with status {status.ToString()}", "HandleCloseError");
                    }
                }
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Lists the folder contents of the share and path specified in the connection parameters.
    /// </summary>
    /// <param name="path">Path to list</param>
    /// <param name="cancellationToken">Cancellation Token</param>
    /// <exception cref="UserInformationException">Exception to be displayed to user</exception>
    public async Task<List<IFileEntry>> ListAsync(string path, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);

        object? directoryHandle = null;
        FileStatus fileStatus;
        try
        {
            try
            {
                var fileList = await RunAsync(_timeouts.ListTimeout, cancellationToken, _ =>
                {
                    var status = _smbFileStore.CreateFile(
                        out directoryHandle,
                        out fileStatus,
                        NormalizeSlashes(path),
                        AccessMask.GENERIC_READ,
                        FileAttributes.Directory,
                        ShareAccess.Read | ShareAccess.Write,
                        CreateDisposition.FILE_OPEN,
                        CreateOptions.FILE_DIRECTORY_FILE,
                        null);

                    if (status != NTStatus.STATUS_SUCCESS && fileStatus != FileStatus.FILE_OPENED)
                        if (status == NTStatus.STATUS_OBJECT_PATH_NOT_FOUND || status == NTStatus.STATUS_OBJECT_NAME_NOT_FOUND)
                            throw new FolderMissingException();
                        else
                            throw new UserInformationException($"{LC.L("Failed to open directory")} {NormalizeSlashes(path)} with status {status}", "DirectoryOpenError");

                    List<QueryDirectoryFileInformation> fileList;
                    status = _smbFileStore.QueryDirectory(
                        out fileList,
                        directoryHandle,
                        "*",
                        FileInformationClass.FileDirectoryInformation);

                    if (status != NTStatus.STATUS_NO_MORE_FILES)
                        throw new UserInformationException($"{LC.L("Failed to query directory contents")} with status {status}", "DirectoryQueryError");

                    return fileList;
                }).ConfigureAwait(false);

                var handle = directoryHandle;
                directoryHandle = null;
                if (handle != null)
                {
                    var closeStatus = _smbFileStore.CloseFile(handle);
                    if (closeStatus != NTStatus.STATUS_SUCCESS)
                        throw new UserInformationException($"{LC.L("Failed to close directory handle on ListAsync")} with status {closeStatus.ToString()}", "HandleCloseError");
                }

                return
                [
                    ..fileList
                        .OfType<FileDirectoryInformation>()
                        .Select(info => new FileEntry(
                            info.FileName,
                            info.EndOfFile,
                            info.LastAccessTime,
                            info.LastWriteTime)
                        {
                            IsFolder = info.FileAttributes.HasFlag(FileAttributes.Directory),
                            Created = info.CreationTime
                        })
                        .ToList()
                ];
            }
            catch
            {
                // Closing can fail for the same reason the listing did, and must not hide that reason.
                // A broken connection has already been closed, and the handle with it
                if (directoryHandle != null && !_broken)
                    try { _smbFileStore.CloseFile(directoryHandle); }
                    catch { }
                throw;
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<IFileEntry?> GetEntryAsync(string path, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);

        object? fileHandle = null;
        FileStatus fileStatus;
        try
        {
            return await RunAsync(_timeouts.ShortTimeout, cancellationToken, _ =>
            {
                var status = _smbFileStore.CreateFile(
                    out fileHandle,
                    out fileStatus,
                    NormalizeSlashes(path),
                    AccessMask.GENERIC_READ,
                    0,
                    ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete,
                    CreateDisposition.FILE_OPEN,
                    0,
                    null);

                if (status is NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND or NTStatus.STATUS_OBJECT_NAME_INVALID or NTStatus.STATUS_NO_SUCH_FILE)
                    return null;

                // Any other status does not tell that the entry is missing
                if (status != NTStatus.STATUS_SUCCESS)
                    throw new UserInformationException($"{LC.L("Failed to get information about")} {path} with status {status}", "GetEntryError");

                try
                {
                    FileInformation basicInfo;
                    status = _smbFileStore.GetFileInformation(out basicInfo, fileHandle, FileInformationClass.FileBasicInformation);
                    if (status != NTStatus.STATUS_SUCCESS)
                        throw new UserInformationException($"{LC.L("Failed to get information about")} {path} with status {status}", "GetEntryError");

                    FileInformation standardInfo;
                    status = _smbFileStore.GetFileInformation(out standardInfo, fileHandle, FileInformationClass.FileStandardInformation);
                    if (status != NTStatus.STATUS_SUCCESS)
                        throw new UserInformationException($"{LC.L("Failed to get information about")} {path} with status {status}", "GetEntryError");

                    var basic = (FileBasicInformation)basicInfo;
                    var standard = (FileStandardInformation)standardInfo;

                    var name = path.TrimEnd('/').Split('/').Last();
                    if (string.IsNullOrEmpty(name)) name = "";

                    var isFolder = basic.FileAttributes.HasFlag(FileAttributes.Directory);
                    if (isFolder && !name.EndsWith("/")) name += "/";

                    return (IFileEntry)new FileEntry(
                        name,
                        standard.EndOfFile,
                        (DateTime?)basic.LastAccessTime ?? default,
                        (DateTime?)basic.LastWriteTime ?? default)
                    {
                        IsFolder = isFolder,
                        Created = (DateTime?)basic.CreationTime ?? default
                    };
                }
                finally
                {
                    if (fileHandle != null)
                        _smbFileStore.CloseFile(fileHandle);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Read a file from source and write it to the destination stream.
    /// </summary>
    /// <param name="filename">Filename to be read</param>
    /// <param name="destinationStream">Destination stream to write contents read from source</param>
    /// <param name="cancellationToken">Cancellation Token</param>
    public async Task GetAsync(string filename, Stream destinationStream, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);

        try
        {
            (var status, var fileStatus, var fileHandle) = await RunAsync(_timeouts.ShortTimeout, cancellationToken, _ =>
            {
                var status = _smbFileStore.CreateFile(out var fileHandle, out var fileStatus,
                NormalizeSlashes(Path.Combine(_connectionParameters.Path, filename)),
                AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, FileAttributes.Normal, ShareAccess.Read,
                CreateDisposition.FILE_OPEN,
                CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT, null);
                return (status, fileStatus, fileHandle);
            }
            ).ConfigureAwait(false);

            // Only a successful open returns a usable handle; any other status falls through to the error branches
            if (status == NTStatus.STATUS_SUCCESS)
            {
                try
                {
                    long bytesRead = 0;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // Use the provided read buffer size if set, otherwise use the protocol negotiated maximum. Never exceed the negotiated maximum.
                        int readBufferSize = Math.Min(_connectionParameters.ReadBufferSize ?? (int)_smb2Client.MaxReadSize, (int)_smb2Client.MaxReadSize);
                        var readOffset = bytesRead;

                        // Each read is a single request to the server, so the timeout is applied to that request only.
                        // Writing to the destination is not timed: the destination is allowed to block for as long as
                        // it needs while the rest of the pipeline catches up, as that says nothing about the share.
                        (status, var data) = await RunAsync(_timeouts.ReadWriteTimeout, cancellationToken, _ =>
                        {
                            var readStatus = _smbFileStore.ReadFile(out var readData, fileHandle, readOffset, readBufferSize);
                            return (readStatus, readData);
                        }).ConfigureAwait(false);

                        if (status != NTStatus.STATUS_SUCCESS && status != NTStatus.STATUS_END_OF_FILE)
                            throw new UserInformationException($"{LC.L("Failed to read file on GetAsync")} {filename} with status {status.ToString()}", "FileReadError");

                        if (status == NTStatus.STATUS_END_OF_FILE || data == null || data.Length == 0)
                            break;

                        bytesRead += data.Length;
                        await destinationStream.WriteAsync(data, 0, data.Length, cancellationToken).ConfigureAwait(false);
                    }

                    await destinationStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Release the handle so the file is not left open on the server.
                    // A broken connection has already been closed, and the handle with it
                    if (fileHandle != null && !_broken)
                        try { _smbFileStore.CloseFile(fileHandle); }
                        catch { }
                    throw;
                }

                if (fileHandle != null)
                {
                    status = _smbFileStore.CloseFile(fileHandle);
                    if (status != NTStatus.STATUS_SUCCESS)
                        throw new UserInformationException($"{LC.L("Failed to close file handle on GetAsync")} {filename} with status {status.ToString()}", "HandleCloseError");
                }
            }
            else if (status == NTStatus.STATUS_OBJECT_NAME_NOT_FOUND)
                throw new FileMissingException($"{LC.L("The requested file does not exist")} {filename}");
            else if (status == NTStatus.STATUS_OBJECT_PATH_NOT_FOUND)
                throw new FolderMissingException();
            else
                throw new UserInformationException(
                    $"{LC.L("Failed to open file with error")} {filename} with status {status}",
                    "FileOpenError");
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Writes file in the remote share and path specified in the connection parameters reading
    /// from the sourceStream provided.
    /// </summary>
    /// <param name="filename"></param>
    /// <param name="sourceStream"></param>
    /// <param name="cancellationToken"></param>
    /// <exception cref="Exception"></exception>
    public async Task PutAsync(string filename, Stream sourceStream, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            (var status, var fileStatus, var fileHandle) = await RunAsync(_timeouts.ShortTimeout, cancellationToken, _ =>
            {
                var status = _smbFileStore.CreateFile(out var fileHandle, out var fileStatus,
                    NormalizeSlashes(Path.Combine(_connectionParameters.Path, filename)),
                    AccessMask.GENERIC_WRITE | AccessMask.SYNCHRONIZE,
                    FileAttributes.Normal, ShareAccess.None,
                    CreateDisposition.FILE_SUPERSEDE,
                    CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                    null);
                return (status, fileStatus, fileHandle);
            }).ConfigureAwait(false);

            if (status == NTStatus.STATUS_SUCCESS)
            {
                // Use the provided write buffer size if set, otherwise use the protocol negotiated maximum. Never exceed the negotiated maximum.
                var buffer = new byte[Math.Min(_connectionParameters.WriteBufferSize ?? (int)_smb2Client.MaxWriteSize, _smb2Client.MaxWriteSize)];
                int bytesRead;
                int numberOfBytesWritten;
                long offset = 0;
                try
                {
                    while (!cancellationToken.IsCancellationRequested && sourceStream.Position < sourceStream.Length)
                    {
                        // Reading the source is not timed: it is allowed to block for as long as it needs
                        // while the data is produced, as that says nothing about the share
                        bytesRead = await sourceStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                        if (bytesRead == 0)
                            break;

                        var chunk = buffer[..bytesRead];
                        var writeOffset = offset;

                        // Each write is a single request to the server, so the timeout is applied to that request only
                        (status, numberOfBytesWritten) = await RunAsync(_timeouts.ReadWriteTimeout, cancellationToken, _ =>
                        {
                            var writeStatus = _smbFileStore.WriteFile(out var written, fileHandle, writeOffset, chunk);
                            return (writeStatus, written);
                        }).ConfigureAwait(false);
                        // The status must be checked first, as the number of bytes written is zero on failure
                        if (status != NTStatus.STATUS_SUCCESS)
                            throw new UserInformationException($"{LC.L("Failed to write file on Putasync")} {filename} with status {status}", "HandleWriteError");
                        if (numberOfBytesWritten != bytesRead)
                            throw new UserInformationException($"{LC.L("Failed to write to file, difference between bytes read and bytes written")} {filename}: {numberOfBytesWritten} of {bytesRead} at offset {offset}", "HandleWriteError");
                        offset += numberOfBytesWritten;
                    }

                    // Do not report a partial upload as completed
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch
                {
                    // Release the handle so a retry is not blocked by the exclusive share access.
                    // A broken connection has already been closed, and the handle with it
                    if (fileHandle != null && !_broken)
                        try { _smbFileStore.CloseFile(fileHandle); }
                        catch { }
                    throw;
                }
                if (fileHandle != null)
                {
                    status = _smbFileStore.CloseFile(fileHandle);
                    if (status != NTStatus.STATUS_SUCCESS)
                        throw new UserInformationException($"{LC.L("Failed to close file handle on PutAsync")} {filename} with status {status.ToString()}", "HandleCloseError");
                }
            }
            else if (status == NTStatus.STATUS_OBJECT_PATH_NOT_FOUND)
                throw new FolderMissingException();
            else
            {
                throw new UserInformationException($"{LC.L("Failed to create file for writing")} {filename} with status {status.ToString()}", "FileCreateError");
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Normalizes paths to use backslashes (for Windows shares compatibility) and removes trailing slashes.
    ///
    /// Samba deals with \ and / in paths, but Windows shares require backslashes.
    /// </summary>
    /// <param name="path">Path to be normalized</param>
    /// <returns></returns>
    private string NormalizeSlashes(string path)
    {
        return path.Replace('/', '\\').TrimEnd('\\');
    }

    /// <summary>
    /// Renames a file.
    /// </summary>
    /// <param name="oldname">The old filename</param>
    /// <param name="newname">The new filename</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public async Task RenameAsync(string oldname, string newname, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            await RunAsync(_timeouts.ShortTimeout, cancellationToken, _ =>
            {
                var status = _smbFileStore.CreateFile(out var fileHandle, out var fileStatus, NormalizeSlashes(Path.Combine(_connectionParameters.Path, oldname)),
                    AccessMask.GENERIC_WRITE | AccessMask.DELETE | AccessMask.SYNCHRONIZE,
                    FileAttributes.Normal,
                    ShareAccess.None,
                    CreateDisposition.FILE_OPEN,
                    CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                    null);

                if (status == NTStatus.STATUS_OBJECT_NAME_NOT_FOUND)
                    throw new FileMissingException();

                if (status == NTStatus.STATUS_SUCCESS)
                {
                    var fileRenameInformation = new FileRenameInformationType2
                    {
                        ReplaceIfExists = true,
                        FileName = NormalizeSlashes(Path.Combine(_connectionParameters.Path, newname))
                    };
                    try
                    {
                        status = _smbFileStore.SetFileInformation(fileHandle, fileRenameInformation);
                        if (status != NTStatus.STATUS_SUCCESS)
                            throw new UserInformationException($"{LC.L("Failed to rename file on RenameAsync")} with status {status}", "RenameFileError");
                    }
                    catch
                    {
                        // Release the handle so the file is not left open on the server
                        try { _smbFileStore.CloseFile(fileHandle); }
                        catch { }
                        throw;
                    }
                    status = _smbFileStore.CloseFile(fileHandle);
                    if (status != NTStatus.STATUS_SUCCESS)
                        throw new UserInformationException($"{LC.L("Failed to close file on RenameAsync")} with status {status}", "CloseFileError");
                }
                else
                {
                    // The file could not be opened, so it was not renamed
                    throw new UserInformationException($"{LC.L("Failed to open file on RenameAsync")} {oldname} with status {status}", "RenameFileError");
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Creates a hard link: a second name for the content of an existing file, using
    /// the SMB2 FileLinkInformation set-info request.
    /// </summary>
    /// <param name="existingName">The existing file, relative to the connection path</param>
    /// <param name="targetName">The link to create, relative to the connection path</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <exception cref="HardLinkNotSupportedException">The server or the share's filesystem cannot create hard links</exception>
    public async Task CreateHardLinkAsync(string existingName, string targetName, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            await RunAsync(_timeouts.ShortTimeout, cancellationToken, _ =>
            {
                var status = _smbFileStore.CreateFile(out var fileHandle, out var fileStatus, NormalizeSlashes(Path.Combine(_connectionParameters.Path, existingName)),
                    AccessMask.GENERIC_WRITE | AccessMask.SYNCHRONIZE,
                    FileAttributes.Normal,
                    ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete,
                    CreateDisposition.FILE_OPEN,
                    CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                    null);

                if (status == NTStatus.STATUS_OBJECT_NAME_NOT_FOUND)
                    throw new FileMissingException();

                if (status != NTStatus.STATUS_SUCCESS)
                    throw new UserInformationException($"{LC.L("Failed to open file on CreateHardLinkAsync")} {existingName} with status {status}", "HardLinkFileError");

                var linkInformation = new FileLinkInformationType2
                {
                    ReplaceIfExists = false,
                    FileName = NormalizeSlashes(Path.Combine(_connectionParameters.Path, targetName))
                };
                try
                {
                    status = _smbFileStore.SetFileInformation(fileHandle, linkInformation);
                    // A server or filesystem without hard links answers with one of these
                    if (status is NTStatus.STATUS_NOT_SUPPORTED or NTStatus.STATUS_INVALID_DEVICE_REQUEST or NTStatus.STATUS_INVALID_INFO_CLASS)
                        throw new HardLinkNotSupportedException($"{LC.L("The SMB share cannot create hard links")} ({status})");
                    if (status != NTStatus.STATUS_SUCCESS)
                        throw new UserInformationException($"{LC.L("Failed to create hard link on CreateHardLinkAsync")} with status {status}", "HardLinkFileError");
                }
                catch
                {
                    // Release the handle so the file is not left open on the server
                    try { _smbFileStore.CloseFile(fileHandle); }
                    catch { }
                    throw;
                }
                status = _smbFileStore.CloseFile(fileHandle);
                if (status != NTStatus.STATUS_SUCCESS)
                    throw new UserInformationException($"{LC.L("Failed to close file on CreateHardLinkAsync")} with status {status}", "CloseFileError");
            }).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Synchronously dispose the resources.
    /// </summary>
    public void Dispose()
    {
        DisposeResourcesAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Async dispose implementation
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await DisposeResourcesAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Inner dispose implementation
    /// </summary>
    private async ValueTask DisposeResourcesAsync()
    {
        if (_disposed) return;

        await _semaphore.WaitAsync(); // Ensure no operations are in progress
        try
        {
            // A broken connection is already disconnected, and a server that stopped answering
            // would only make a graceful logoff wait for the full response timeout
            if (_smbFileStore != null && !_broken)
            {
                try
                {
                    await Task.Run(() => _smbFileStore.Disconnect());
                }
                catch { /* Can be safely ignored */ }
            }

            if (_smb2Client != null)
            {
                try
                {
                    if (!_broken)
                        await Task.Run(() => _smb2Client.Logoff());
                    await Task.Run(() => _smb2Client.Disconnect());
                }
                catch { /* Can be safely ignored */ }
            }

            _semaphore.Dispose();
        }
        finally
        {
            _disposed = true;
        }
    }
}
