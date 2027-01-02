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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.Main.Database;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Every database command is timed, and the timer logs the command text with its values.
    /// Building that text costs more than running a small query, so it is only built when a
    /// destination captures the timer messages.
    /// </summary>
    [Category("Targeted")]
    public class QueryTimerLoggingTests
    {
        private sealed class LogSink : ILogDestination
        {
            public List<LogEntry> Entries { get; } = [];

            public void WriteMessage(LogEntry entry) => Entries.Add(entry);
        }

        /// <summary>
        /// A parameter value that cannot be turned into text; SQLite cannot bind it either.
        /// </summary>
        private sealed class Unprintable
        {
            public override string ToString() => throw new NotSupportedException("The command text was built");
        }

        private static async Task<SqliteCommand> CreateCommandAsync(SqliteConnection connection, object value)
        {
            await connection.OpenAsync();
            await using (var create = connection.CreateCommand())
            {
                create.CommandText = @"CREATE TABLE ""T"" (""V"" TEXT)";
                await create.ExecuteNonQueryAsync();
            }

            var cmd = connection.CreateCommand();
            cmd.CommandText = @"INSERT INTO ""T"" (""V"") VALUES (@Value)";
            cmd.Parameters.AddWithValue("@Value", value);
            return cmd;
        }

        [Test]
        public async Task TheCommandIsLoggedWhenProfiling()
        {
            var sink = new LogSink();
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await using var cmd = await CreateCommandAsync(connection, "abc");

            using (Log.StartIsolatingScope(true))
            using (Log.StartScope(sink, LogMessageType.Profiling))
                await cmd.ExecuteNonQueryAsync(true, CancellationToken.None);

            var texts = sink.Entries.Select(x => x.FormattedMessage).ToList();
            Assert.IsTrue(texts.Any(x => x.StartsWith("Starting - ExecuteNonQueryAsync: ") && x.Contains("\"abc\"")), string.Join(Environment.NewLine, texts));
            Assert.IsTrue(texts.Any(x => x.StartsWith("ExecuteNonQueryAsync: ") && x.Contains("\"abc\"") && x.Contains(" took ")), string.Join(Environment.NewLine, texts));
        }

        [Test]
        public async Task TheCommandTextIsNotBuiltWithoutProfiling()
        {
            var sink = new LogSink();
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await using var cmd = await CreateCommandAsync(connection, new Unprintable());

            // Building the text would throw NotSupportedException; SQLite rejects the value with its own error
            using (Log.StartIsolatingScope(true))
            using (Log.StartScope(sink, LogMessageType.Information))
            {
                var ex = Assert.CatchAsync(() => cmd.ExecuteNonQueryAsync(true, CancellationToken.None));
                Assert.IsNotInstanceOf<NotSupportedException>(ex, ex?.ToString() ?? string.Empty);
            }

            Assert.AreEqual(0, sink.Entries.Count);
        }

        [Test]
        public void ATimerIsLoggedIfItsStartOrEndIs()
        {
            const string TAG = "Test.Tag";
            const string ID = "TestId";

            using (Log.StartIsolatingScope(true))
            {
                Assert.IsFalse(Library.Logging.Timer.IsLogged(TAG, ID));

                using (Log.StartScope(new LogSink(), LogMessageType.Information))
                    Assert.IsFalse(Library.Logging.Timer.IsLogged(TAG, ID));

                using (Log.StartScope(new LogSink().WriteMessage, x => x.FilterTag.Contains("Timer.Finished-" + TAG)))
                    Assert.IsTrue(Library.Logging.Timer.IsLogged(TAG, ID));

                using (Log.StartScope(new LogSink(), LogMessageType.Profiling))
                    Assert.IsTrue(Library.Logging.Timer.IsLogged(TAG, ID));
            }
        }
    }
}
