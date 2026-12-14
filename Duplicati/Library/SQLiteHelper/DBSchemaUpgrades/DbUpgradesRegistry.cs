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
using Duplicati.Library.SQLiteHelper.DBUpdates;

namespace Duplicati.Library.SQLiteHelper.DBSchemaUpgrades
{
    class DbUpgradesRegistry
    {
        /// <summary>
        /// Registry of custom code to be executed along a SQL schema upgrade. The key of the map
        /// represents a 1-based version the upgrade code applies to (after performing the update 
        /// the database will be at that version), the value is an instance of upgrader that 
        /// implements the hooks code.
        /// </summary>
        public static readonly IDictionary<int, IDbSchemaUpgrade> CodeChanges = 
            new Dictionary<int, IDbSchemaUpgrade>()
            {
                { 24, new RawFileNamesUpgrade() }
            };
    }
}
