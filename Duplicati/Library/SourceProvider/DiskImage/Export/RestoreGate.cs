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

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace Duplicati.Library.SourceProvider.DiskImage.Export;

/// <summary>
/// Lets one restore run at a time, and lets the restores a client is waiting
/// for go before the restores of the background pass. A restore of the
/// background pass that a client starts waiting for is moved forward.
/// </summary>
internal sealed class RestoreGate
{
    /// <summary>
    /// A place in the queue of the gate
    /// </summary>
    public sealed class Ticket
    {
        /// <summary>The gate the ticket belongs to</summary>
        private readonly RestoreGate m_gate;
        /// <summary>Completed when the ticket may run</summary>
        internal readonly TaskCompletionSource Admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>The node in the queue, or <c>null</c> once admitted</summary>
        internal LinkedListNode<Ticket>? Node;
        /// <summary><c>true</c> if a client waits for the restore</summary>
        internal bool Urgent;

        /// <summary>
        /// Creates a ticket
        /// </summary>
        /// <param name="gate">The gate the ticket belongs to</param>
        /// <param name="urgent"><c>true</c> if a client waits for the restore</param>
        internal Ticket(RestoreGate gate, bool urgent)
        {
            m_gate = gate;
            Urgent = urgent;
        }

        /// <summary>
        /// Completes when the restore may run
        /// </summary>
        public Task WaitAsync() => Admitted.Task;

        /// <summary>
        /// Moves the ticket to the queue of the restores a client waits for
        /// </summary>
        public void Promote() => m_gate.Promote(this);

        /// <summary>
        /// Lets the next restore run
        /// </summary>
        public void Release() => m_gate.Release();
    }

    /// <summary>Guards the queues</summary>
    private readonly Lock m_lock = new();
    /// <summary>The restores a client waits for</summary>
    private readonly LinkedList<Ticket> m_urgent = new();
    /// <summary>The restores of the background pass</summary>
    private readonly LinkedList<Ticket> m_background = new();
    /// <summary><c>true</c> while a restore runs</summary>
    private bool m_busy;

    /// <summary>
    /// The number of restores waiting to run
    /// </summary>
    public int Waiting
    {
        get
        {
            lock (m_lock)
                return m_urgent.Count + m_background.Count;
        }
    }

    /// <summary>
    /// Queues a restore
    /// </summary>
    /// <param name="urgent"><c>true</c> if a client waits for the restore</param>
    /// <returns>The ticket, which is admitted when the restore may run and must be released after it</returns>
    public Ticket Enter(bool urgent)
    {
        var ticket = new Ticket(this, urgent);
        lock (m_lock)
        {
            if (!m_busy)
            {
                m_busy = true;
                ticket.Admitted.SetResult();
            }
            else
            {
                ticket.Node = (urgent ? m_urgent : m_background).AddLast(ticket);
            }
        }
        return ticket;
    }

    /// <summary>
    /// Moves a waiting ticket to the queue of the restores a client waits for
    /// </summary>
    /// <param name="ticket">The ticket</param>
    private void Promote(Ticket ticket)
    {
        lock (m_lock)
        {
            if (ticket.Urgent || ticket.Node == null)
                return;
            m_background.Remove(ticket.Node);
            ticket.Urgent = true;
            ticket.Node = m_urgent.AddLast(ticket);
        }
    }

    /// <summary>
    /// Admits the next restore, preferring the ones a client waits for
    /// </summary>
    private void Release()
    {
        Ticket? next;
        lock (m_lock)
        {
            var queue = m_urgent.Count > 0 ? m_urgent : m_background;
            next = queue.First?.Value;
            if (next == null)
            {
                m_busy = false;
                return;
            }
            queue.RemoveFirst();
            next.Node = null;
        }
        next.Admitted.SetResult();
    }
}
