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
using System.Net.WebSockets;

namespace Duplicati.WebserverCore.Abstractions.Notifications;

/// <summary>
/// The services that can be subscribed to via the websocket connection.
/// </summary>
public enum SubscriptionService
{
    /// <summary>
    /// The legacy status of the server, including active tasks.
    /// </summary>
    LegacyStatus,
    /// <summary>
    /// Data has been updated or changed, such as backup configurations
    /// </summary>
    BackupList,
    /// <summary>
    /// Server settings updates
    /// </summary>
    ServerSettings,
    /// <summary>
    /// Progress updates for ongoing tasks, such as backups or restores.
    /// </summary>
    Progress,
    /// <summary>
    /// The task queue updates, when tasks are added, removed, or changed in the queue.
    /// </summary>
    TaskQueue,
    /// <summary>
    /// Completed tasks updates, such as when a task finishes or fails.
    /// </summary>
    TaskCompleted,
    /// <summary>
    /// Notification messages
    /// </summary>
    Notifications,
    /// <summary>
    /// Scheduler updates, such as when scheduled tasks are added, removed, or changed.
    /// </summary>
    Scheduler,
    /// <summary>
    /// Remote control status updates, such as when enabled, disabled, or connected state changes.
    /// </summary>
    RemoteControl,
    /// <summary>
    /// Periodic system status snapshots with resource usage, the task queue and progress.
    /// Snapshots are only generated while there are subscribers.
    /// </summary>
    SystemStatus
}


/// <summary>
/// Interface for managing WebSocket connections and handling messages.
/// </summary>
public interface IWebsocketAccessor
{
    /// <summary>
    /// Adds a new WebSocket connection to the list of active connections.
    /// </summary>
    /// <param name="newConnection">The new WebSocket connection to add.</param>
    /// <param name="subscribeToLegacyStatus">If true, the connection will subscribe to legacy status updates.</param>
    /// <param name="tokenFamily">The token family of the login the connection was authenticated with, or <c>null</c> if it is not tied to a token family.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task AddConnectionAsync(WebSocket newConnection, bool subscribeToLegacyStatus, IJWTTokenProvider.TokenFamilyReference? tokenFamily);

    /// <summary>
    /// Closes the connections that were authenticated with a token family that has been revoked.
    /// </summary>
    /// <param name="userId">The user ID the token family belongs to.</param>
    /// <param name="tokenFamilyId">The revoked token family.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task CloseConnectionsForTokenFamilyAsync(string userId, string tokenFamilyId);

    /// <summary>
    /// Closes the connections that were authenticated with any token family of a user, after all of them have been revoked.
    /// </summary>
    /// <param name="userId">The user ID the token families belong to.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task CloseConnectionsForUserAsync(string userId);

    /// <summary>
    /// Closes the connections that were authenticated with any token family, after all of them have been revoked.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task CloseConnectionsForAllTokenFamiliesAsync();
}