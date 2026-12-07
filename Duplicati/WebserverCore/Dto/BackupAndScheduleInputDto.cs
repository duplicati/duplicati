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
/// The backup and schedule DTO
/// </summary>
public sealed record BackupAndScheduleInputDto
{
    /// <summary>
    /// The backup DTO
    /// </summary>
    public required BackupInputDto Backup { get; init; }
    private readonly ScheduleInputDto? _schedule;

    /// <summary>
    /// The schedule DTO. Null removes the schedule. When omitted, an updated backup keeps its
    /// current schedule, so a client that saves only some fields does not remove it.
    /// </summary>
    public ScheduleInputDto? Schedule
    {
        get => _schedule;
        init
        {
            _schedule = value;
            HasSchedule = true;
        }
    }

    /// <summary>
    /// Whether the request had the Schedule field, also when it was null. The JSON reader sets
    /// <see cref="Schedule"/> only for a field that is present.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasSchedule { get; private init; }

    /// <summary>
    /// The backup DTO
    /// </summary>
    public sealed record BackupInputDto
    {
        /// <summary>
        /// The backup name. When omitted, an updated backup keeps its current name.
        /// </summary>
        public string? Name { get; init; }
        /// <summary>
        /// The backup description. When omitted, an updated backup keeps its current description.
        /// </summary>
        public string? Description { get; init; }
        /// <summary>
        /// The path to the local database
        /// </summary>
        public string? DBPath { get; init; } = null;
        /// <summary>
        /// The backup tags. When omitted, an updated backup keeps its current tags.
        /// </summary>
        public string[]? Tags { get; init; }
        /// <summary>
        /// The backup target url. When omitted, an updated backup keeps its current target.
        /// </summary>
        public string? TargetURL { get; init; }
        private readonly long? _connectionStringID;
        /// <summary>
        /// The connection string ID, or -1 if not used. Null clears the reference. When omitted,
        /// an updated backup keeps its current value, so clients that do not know about this
        /// field do not clear the reference when saving the backup.
        /// </summary>
        public long? ConnectionStringID
        {
            get => _connectionStringID;
            init
            {
                _connectionStringID = value;
                HasConnectionStringID = true;
            }
        }
        /// <summary>
        /// Whether the request had the ConnectionStringID field, also when it was null. The JSON reader
        /// sets <see cref="ConnectionStringID"/> only for a field that is present.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasConnectionStringID { get; private init; }
        /// <summary>
        /// The operation this backup performs when it runs. When omitted, a new backup is a
        /// backup and an updated backup keeps its current operation, so a client that saves only
        /// some fields does not turn a sync job into a backup job.
        /// </summary>
        public Duplicati.Server.Serialization.OperationType? OperationType { get; init; }
        /// <summary>
        /// Whether the scheduler runs this backup. When omitted, a new backup is enabled
        /// and an updated backup keeps its current value, so clients that do not know
        /// about this field do not re-enable a disabled backup when saving it.
        /// </summary>
        public bool? Enabled { get; init; }
        private readonly string? _runAfterBackupID;
        /// <summary>
        /// The ID of the backup this backup runs after. Null removes the reference. When omitted,
        /// an updated backup keeps its current value, so clients that do not know about this
        /// field do not remove the reference when saving the backup.
        /// </summary>
        public string? RunAfterBackupID
        {
            get => _runAfterBackupID;
            init
            {
                _runAfterBackupID = value;
                HasRunAfterBackupID = true;
            }
        }
        /// <summary>
        /// Whether the request had the RunAfterBackupID field, also when it was null. The JSON reader
        /// sets <see cref="RunAfterBackupID"/> only for a field that is present.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasRunAfterBackupID { get; private init; }
        /// <summary>
        /// The outcome the run of the other backup must have for this backup to run after it.
        /// When omitted, a new backup runs after a successful run and an updated backup keeps its current value.
        /// </summary>
        public Duplicati.Server.Serialization.RunAfterCondition? RunAfterCondition { get; init; }
        /// <summary>
        /// The backup source folders and files. When omitted, an updated backup keeps its current sources.
        /// </summary>
        public string[]? Sources { get; init; }

        /// <summary>
        /// The backup settings. When omitted, an updated backup keeps its current settings.
        /// </summary>
        public IEnumerable<SettingInputDto>? Settings { get; init; }

        /// <summary>
        /// The filters applied to the source files. When omitted, an updated backup keeps its current filters.
        /// </summary>
        public IEnumerable<FilterInputDto>? Filters { get; init; }

        /// <summary>
        /// The backup metadata
        /// </summary>
        public IDictionary<string, string>? Metadata { get; init; }

        /// <summary>
        /// Additional target URLs for remote synchronization
        /// These are used by RemoteSynchronizationModule and are separate from the primary TargetURL.
        /// When omitted, an updated backup keeps its current additional target urls.
        /// </summary>
        public IEnumerable<TargetUrlInputDto>? AdditionalTargetURLs { get; init; }
    }

    /// <summary>
    /// The schedule DTO
    /// </summary>
    public sealed record ScheduleInputDto
    {
        /// <summary>
        /// The Schedule ID
        /// </summary>
        public long ID { get; init; }
        /// <summary>
        /// The tags that this schedule affects
        /// </summary>
        public string[]? Tags { get; init; }
        /// <summary>
        /// The time this schedule is based on. When omitted, an updated schedule keeps its current time.
        /// </summary>
        public DateTime? Time { get; init; }
        /// <summary>
        /// How often the backup is repeated. When omitted, an updated schedule keeps its current repetition.
        /// </summary>
        public string? Repeat { get; init; }
        /// <summary>
        /// The time this schedule was last executed
        /// </summary>
        public DateTime? LastRun { get; init; }
        /// <summary>
        /// The rule that is parsed to figure out when to run this backup next time
        /// </summary>
        public string? Rule { get; init; }
        /// <summary>
        /// The days that the backup is allowed to run. When omitted, an updated schedule keeps its current days.
        /// </summary>
        public DayOfWeek[]? AllowedDays { get; init; }
    }

    /// <summary>
    /// The setting DTO
    /// </summary>
    public sealed record SettingInputDto
    {
        /// <summary>
        /// The filter expression
        /// </summary>
        public string? Filter { get; init; }
        /// <summary>
        /// The setting option
        /// </summary>
        public required string Name { get; init; }
        /// <summary>
        /// The setting value
        /// </summary>
        public string? Value { get; init; }
    }

    /// <summary>
    /// The filter DTO
    /// </summary>
    public sealed record FilterInputDto
    {
        /// <summary>
        /// The sort order
        /// </summary>
        public long Order { get; init; } = 0;

        /// <summary>
        /// True if the filter includes the items, false if it excludes
        /// </summary>
        public bool Include { get; init; }

        /// <summary>
        /// The filter expression.
        /// If the filter is a regular expression, it starts and ends with hard brackets [ ]
        /// </summary>
        public string? Expression { get; init; }
    }
}
