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
namespace Duplicati.WebserverCore.Dto;

/// <summary>
/// A schedule that runs every backup with one of its tags
/// </summary>
public sealed record GroupScheduleDto
{
    /// <summary>
    /// The schedule ID
    /// </summary>
    public required long ID { get; init; }
    /// <summary>
    /// The backup tags the schedule runs
    /// </summary>
    public required string[] Tags { get; init; }
    /// <summary>
    /// The time the schedule is based on
    /// </summary>
    public required DateTime Time { get; init; }
    /// <summary>
    /// How often the schedule repeats
    /// </summary>
    public required string? Repeat { get; init; }
    /// <summary>
    /// The time the schedule last ran
    /// </summary>
    public required DateTime LastRun { get; init; }
    /// <summary>
    /// The days the schedule is allowed to run, or null when no days are chosen
    /// </summary>
    public required DayOfWeek[]? AllowedDays { get; init; }
    /// <summary>
    /// The IDs of the backups that have one of the tags, in the order the schedule queues them
    /// </summary>
    public required string[] BackupIDs { get; init; }
}

/// <summary>
/// The input for creating or updating a schedule that runs every backup with one of its tags
/// </summary>
public sealed record GroupScheduleInputDto
{
    /// <summary>
    /// The backup tags the schedule runs. When omitted, an updated schedule keeps its current tags.
    /// </summary>
    public string[]? Tags { get; init; }
    /// <summary>
    /// The time the schedule is based on. Required for a new schedule; when omitted, an updated schedule keeps its current time.
    /// </summary>
    public DateTime? Time { get; init; }
    /// <summary>
    /// How often the schedule repeats, such as "1D". When omitted, an updated schedule keeps its current repetition.
    /// </summary>
    public string? Repeat { get; init; }
    /// <summary>
    /// The days the schedule is allowed to run. When omitted, an updated schedule keeps its current days.
    /// </summary>
    public DayOfWeek[]? AllowedDays { get; init; }
}
