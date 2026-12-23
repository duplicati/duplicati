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

using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.CommandLine.BackendTester
{
    /// <summary>
    /// This class keeps the base stream seekable and records how it is read,
    /// to show if a backend reads the source more than once, such as
    /// a backend that calculates a hash of the content before sending it.
    /// </summary>
    public class ReadTrackingStream : Library.Utility.OverrideableStream
    {
        private long m_bytesRead;
        private int m_rewinds;

        public ReadTrackingStream(System.IO.Stream stream)
            : base(stream)
        { }

        /// <summary>
        /// The number of bytes read from the stream, counting bytes that are read again after a rewind
        /// </summary>
        public long BytesRead => Interlocked.Read(ref m_bytesRead);

        /// <summary>
        /// The number of times the position was moved backwards
        /// </summary>
        public int Rewinds => Volatile.Read(ref m_rewinds);

        public override long Position
        {
            get => base.Position;
            set
            {
                var previous = base.Position;
                base.Position = value;
                if (value < previous)
                    Interlocked.Increment(ref m_rewinds);
            }
        }

        public override long Seek(long offset, System.IO.SeekOrigin origin)
        {
            var previous = base.Position;
            var position = base.Seek(offset, origin);
            if (position < previous)
                Interlocked.Increment(ref m_rewinds);
            return position;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            Interlocked.Add(ref m_bytesRead, read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await base.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref m_bytesRead, read);
            return read;
        }

        /// <summary>
        /// Describes how the source was read, compared with its length
        /// </summary>
        /// <param name="length">The length of the source</param>
        /// <param name="bytesRead">The number of bytes read from the source</param>
        /// <param name="rewinds">The number of times the source was rewound</param>
        /// <returns>A message for the log</returns>
        public static string Describe(long length, long bytesRead, int rewinds)
        {
            if (bytesRead == length && rewinds == 0)
                return "read once";

            var details = $"{bytesRead} of {length} bytes read, {rewinds} rewind(s)";
            if (bytesRead < length)
                return $"not read to the end ({details})";
            if (length == 0 || bytesRead == length)
                return $"read once ({details})";

            return $"read {((double)bytesRead / length).ToString("0.0#", CultureInfo.InvariantCulture)} times ({details})";
        }
    }
}
