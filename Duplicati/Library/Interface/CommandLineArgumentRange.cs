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

using System.Text.Json.Serialization;

namespace Duplicati.Library.Interface;

/// <summary>
/// The values a numeric option accepts, with both bounds included.
/// </summary>
/// <remarks>
/// The bounds are written the way a value of the option is written, with the invariant culture,
/// so they are in the unit of the option itself. The range only describes a value that is set:
/// an empty value is not checked against it, and makes the option use its default.
/// It describes the check the option already makes when it is read, and adds no check of its own:
/// depending on the option, a value outside the range is either rejected or read as the nearest bound.
/// </remarks>
/// <param name="Minimum">The smallest value accepted, or null if there is no lower bound</param>
/// <param name="Maximum">The largest value accepted, or null if there is no upper bound</param>
public sealed record CommandLineArgumentRange(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Minimum,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Maximum);
