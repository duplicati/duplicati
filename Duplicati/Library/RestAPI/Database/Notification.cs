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

namespace Duplicati.Server.Database
{
    public class Notification : Server.Serialization.Interface.INotification
    {
        #region INotification implementation
        public long ID { get; set; }
        public Duplicati.Server.Serialization.NotificationType Type { get; set; }
        public string Title { get; set; } = null!; // Set by the database reader or the deserializer
        public string Message { get; set; } = null!; // Set by the database reader or the deserializer
        public string Exception { get; set; } = null!; // Set by the database reader or the deserializer
        public string? BackupID { get; set; }
        public string Action { get; set; } = null!; // Set by the database reader or the deserializer
        public DateTime Timestamp { get; set; }
        public string? LogEntryID { get; set; }
        public string? MessageID { get; set; }
        public string? MessageLogTag { get; set; }
        #endregion
    }
}

