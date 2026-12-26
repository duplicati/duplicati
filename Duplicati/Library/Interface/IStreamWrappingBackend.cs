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

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.Interface
{
    /// <summary>
    /// An interface a backend may implement if it transfers a file with streams of its own,
    /// such as one for each part it stores, so it cannot use the stream of the caller as an
    /// <see cref="IStreamingBackend"/> does. It passes each stream through a function of the
    /// caller, which applies the speed limits and the progress to what is really transferred.
    /// </summary>
    public interface IStreamWrappingBackend : IBackend
    {
        /// <summary>
        /// Uploads a file
        /// </summary>
        /// <param name="remotename">The remote filename, relative to the URL</param>
        /// <param name="filename">The local filename</param>
        /// <param name="wrapStream">Wraps a stream that is read for an upload. It can be called more than once, also at the same time. The backend disposes the stream it returns.</param>
        /// <param name="cancelToken">Token to cancel the operation.</param>
        Task PutAsync(string remotename, string filename, Func<Stream, Stream> wrapStream, CancellationToken cancelToken);

        /// <summary>
        /// Downloads a file
        /// </summary>
        /// <param name="remotename">The remote filename, relative to the URL</param>
        /// <param name="filename">The local filename</param>
        /// <param name="wrapStream">Wraps a stream that a download is written to. It can be called more than once, also at the same time. The backend disposes the stream it returns.</param>
        /// <param name="cancelToken">Token to cancel the operation.</param>
        Task GetAsync(string remotename, string filename, Func<Stream, Stream> wrapStream, CancellationToken cancelToken);

        /// <summary>
        /// Indicates whether the backend can transfer with wrapped streams.
        /// </summary>
        bool SupportsStreamWrapping { get; }
    }
}
