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
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Duplicati.Library.Backend;

/// <summary>
/// The name of one part of a file. It holds what a listing needs to show the whole file,
/// so the parts do not have to be downloaded for that.
/// </summary>
/// <param name="Name">The remote name of the whole file</param>
/// <param name="Index">The number of the part, from zero; the last one holds the parity</param>
/// <param name="Count">The number of parts of the file</param>
/// <param name="Size">The size of the whole file</param>
/// <param name="Generation">Tells the parts of two uploads of the same name apart; the higher one is newer</param>
internal readonly partial record struct Raid5PartName(string Name, int Index, int Count, long Size, long Generation)
{
    /// <summary>
    /// Matches the name of a part
    /// </summary>
    [GeneratedRegex(@"^(?<name>.+)\.raid5-(?<index>[0-9]{1,2})-(?<count>[0-9]{1,2})-(?<size>[0-9a-f]{1,15})-(?<generation>[0-9a-f]{16})$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Pattern();

    /// <inheritdoc/>
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Name}.raid5-{Index}-{Count}-{Size:x}-{Generation:x16}");

    /// <summary>
    /// Reads the name of a part
    /// </summary>
    /// <param name="value">The name on the destination</param>
    /// <returns>The part, or <c>null</c> if it is not the name of a part</returns>
    public static Raid5PartName? Parse(string value)
    {
        var match = Pattern().Match(value);
        if (!match.Success)
            return null;

        var part = new Raid5PartName(
            match.Groups["name"].Value,
            int.Parse(match.Groups["index"].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups["count"].Value, CultureInfo.InvariantCulture),
            long.Parse(match.Groups["size"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            long.Parse(match.Groups["generation"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        return part.Count >= Raid5Backend.MIN_DESTINATIONS && part.Index < part.Count ? part : null;
    }
}

/// <summary>
/// Splits a file into parts with parity, and puts it back together.
/// A file with <c>n</c> parts is cut into <c>n - 1</c> pieces of the same length, the last
/// ones filled up with zeros, and the last part is the XOR of the others. Any one part can
/// be calculated from the rest. Each part ends with the SHA-256 of its content, so a damaged
/// part is noticed and treated as a missing one.
/// </summary>
internal static class Raid5Parts
{
    /// <summary>
    /// The length of the hash at the end of each part
    /// </summary>
    public const int HASH_LENGTH = SHA256.HashSizeInBytes;

    /// <summary>
    /// The number of bytes of each part that is worked on at a time
    /// </summary>
    private const int CHUNK_LENGTH = 64 * 1024;

    /// <summary>
    /// Gets the length of the content of each part
    /// </summary>
    /// <param name="size">The size of the whole file</param>
    /// <param name="count">The number of parts</param>
    /// <returns>The length, without the hash</returns>
    public static long GetContentLength(long size, int count)
        => size / (count - 1) + (size % (count - 1) == 0 ? 0 : 1);

    /// <summary>
    /// Opens a file for reading
    /// </summary>
    private static FileStream OpenRead(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);

    /// <summary>
    /// Opens a new file for writing
    /// </summary>
    private static FileStream OpenWrite(string path)
        => new(path, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);

    /// <summary>
    /// Adds the bytes to the target with XOR
    /// </summary>
    private static void Xor(Span<byte> target, ReadOnlySpan<byte> source)
    {
        var width = System.Numerics.Vector<byte>.Count;
        var i = 0;
        for (; i <= source.Length - width; i += width)
            (new System.Numerics.Vector<byte>(target[i..]) ^ new System.Numerics.Vector<byte>(source[i..])).CopyTo(target[i..]);
        for (; i < source.Length; i++)
            target[i] ^= source[i];
    }

    /// <summary>
    /// Writes the parts of a file
    /// </summary>
    /// <param name="source">The path of the file</param>
    /// <param name="parts">The paths to write the parts to</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The size of the file</returns>
    public static async Task<long> SplitAsync(string source, IReadOnlyList<string> parts, CancellationToken cancellationToken)
    {
        await using var input = OpenRead(source);
        var size = input.Length;
        var length = GetContentLength(size, parts.Count);
        var outputs = new List<HashedPartWriter>();
        try
        {
            foreach (var path in parts)
                outputs.Add(new HashedPartWriter(OpenWrite(path)));

            var data = new byte[CHUNK_LENGTH];
            var parity = new byte[CHUNK_LENGTH];
            for (var offset = 0L; offset < length; offset += CHUNK_LENGTH)
            {
                var chunk = (int)Math.Min(CHUNK_LENGTH, length - offset);
                Array.Clear(parity);
                for (var i = 0; i < parts.Count - 1; i++)
                {
                    input.Position = Math.Min(size, i * length + offset);
                    var read = await input.ReadAtLeastAsync(data.AsMemory(0, chunk), chunk, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                    data.AsSpan(read, chunk - read).Clear();
                    Xor(parity.AsSpan(0, chunk), data.AsSpan(0, chunk));
                    await outputs[i].WriteAsync(data.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
                }

                await outputs[^1].WriteAsync(parity.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
            }

            foreach (var output in outputs)
                await output.FinishAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var output in outputs)
                await output.DisposeAsync().ConfigureAwait(false);
        }

        return size;
    }

    /// <summary>
    /// Checks that a downloaded part has the length and the hash it was written with
    /// </summary>
    /// <param name="path">The path of the part</param>
    /// <param name="length">The length of the content</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns><c>true</c> if the part is good</returns>
    public static async Task<bool> IsGoodAsync(string path, long length, CancellationToken cancellationToken)
    {
        await using var input = OpenRead(path);
        if (input.Length != length + HASH_LENGTH)
            return false;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[CHUNK_LENGTH];
        for (var left = length; left > 0;)
        {
            var chunk = (int)Math.Min(buffer.Length, left);
            await input.ReadExactlyAsync(buffer.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
            hash.AppendData(buffer, 0, chunk);
            left -= chunk;
        }

        await input.ReadExactlyAsync(buffer.AsMemory(0, HASH_LENGTH), cancellationToken).ConfigureAwait(false);
        return hash.GetHashAndReset().AsSpan().SequenceEqual(buffer.AsSpan(0, HASH_LENGTH));
    }

    /// <summary>
    /// Calculates the one part that is not given
    /// </summary>
    /// <param name="parts">The paths of the other parts</param>
    /// <param name="length">The length of the content of each part</param>
    /// <param name="target">The path to write the missing part to</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public static async Task RebuildAsync(IReadOnlyCollection<string> parts, long length, string target, CancellationToken cancellationToken)
    {
        var inputs = new List<FileStream>();
        try
        {
            foreach (var path in parts)
                inputs.Add(OpenRead(path));

            await using var output = new HashedPartWriter(OpenWrite(target));
            var data = new byte[CHUNK_LENGTH];
            var result = new byte[CHUNK_LENGTH];
            for (var left = length; left > 0;)
            {
                var chunk = (int)Math.Min(CHUNK_LENGTH, left);
                Array.Clear(result);
                foreach (var input in inputs)
                {
                    await input.ReadExactlyAsync(data.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
                    Xor(result.AsSpan(0, chunk), data.AsSpan(0, chunk));
                }

                await output.WriteAsync(result.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
                left -= chunk;
            }

            await output.FinishAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var input in inputs)
                await input.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes the whole file from its data parts
    /// </summary>
    /// <param name="parts">The paths of the data parts, in order</param>
    /// <param name="size">The size of the whole file</param>
    /// <param name="target">The path to write the file to</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public static async Task JoinAsync(IEnumerable<string> parts, long size, string target, CancellationToken cancellationToken)
    {
        await using var output = OpenWrite(target);
        var buffer = new byte[CHUNK_LENGTH];
        var left = size;
        foreach (var path in parts)
        {
            await using var input = OpenRead(path);
            for (var inPart = Math.Min(left, input.Length - HASH_LENGTH); inPart > 0;)
            {
                var chunk = (int)Math.Min(buffer.Length, inPart);
                await input.ReadExactlyAsync(buffer.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
                await output.WriteAsync(buffer.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
                inPart -= chunk;
                left -= chunk;
            }
        }
    }

    /// <summary>
    /// Writes the content of a part and then its hash
    /// </summary>
    private sealed class HashedPartWriter(FileStream stream) : IAsyncDisposable
    {
        /// <summary>
        /// The hash of what was written
        /// </summary>
        private readonly IncrementalHash m_hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        /// <summary>
        /// Writes content
        /// </summary>
        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            m_hash.AppendData(data.Span);
            return stream.WriteAsync(data, cancellationToken);
        }

        /// <summary>
        /// Writes the hash
        /// </summary>
        public ValueTask FinishAsync(CancellationToken cancellationToken)
            => stream.WriteAsync(m_hash.GetHashAndReset(), cancellationToken);

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            m_hash.Dispose();
            return stream.DisposeAsync();
        }
    }
}
