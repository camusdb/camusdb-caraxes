/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Nemesis;

namespace Caraxes.Core.Editions;

/// <summary>
/// The <c>editions:</c> block of a scenario: schema edition migrations that run one after another in each lane (a database
/// of its own), while clients of the previous edition, of no edition and of the new edition read and write the same rows.
/// </summary>
public sealed class EditionsSpec
{
    /// <summary>The changes that a migration can make, each with its chance in percent.</summary>
    public static readonly IReadOnlyList<string> ChangeNames = ["type", "column", "note", "index", "side", "table"];

    /// <summary>
    /// How a migration ends:
    /// <list type="bullet">
    /// <item><c>complete</c>: <c>COMPLETE EDITION … FORCE</c> while every group of clients runs.</item>
    /// <item><c>complete_clean</c>: the clients move to the new edition first, then <c>COMPLETE EDITION</c> without FORCE,
    /// which is the deploy sequence of the CamusDB documentation.</item>
    /// <item><c>rollback</c>: <c>ROLLBACK EDITION</c>.</item>
    /// <item><c>deadline</c>: a short deadline closes the previous edition, then a completion, a rollback, or a new
    /// deadline that opens it again and then one of them.</item>
    /// <item><c>block_rollback</c>: the block fills its columns and its transaction rolls back.</item>
    /// </list>
    /// </summary>
    public static readonly IReadOnlyList<string> EndingNames = ["complete", "complete_clean", "rollback", "deadline", "block_rollback"];

    /// <summary>Violation classes that a scenario can report without failing (<see cref="Tolerate"/>).</summary>
    public static readonly IReadOnlyList<string> ViolationClasses =
    [
        "garbage", "dirty-read", "stale-read", "missing-row", "duplicate-row", "count-mismatch", "sum-mismatch", "index-mismatch",
        "lost-update", "lost-write", "lost-increment", "missed-row", "wrong-edition", "expression-failure",
        "other-edition-view", "commit-crossing", "refused-but-committed", "stuck", "end-state", "stall",
    ];

    public int Lanes { get; set; } = 2;

    /// <summary>Whether the first lane uses the workload's database, beside the workload's own tables. The workload is then
    /// a client with no edition, so <c>COMPLETE EDITION</c> without FORCE is never possible there.</summary>
    public bool ShareWorkloadDatabase { get; set; } = true;

    public int Rows { get; set; } = 4000;

    /// <summary>Writing clients of each lane.</summary>
    public int Writers { get; set; } = 6;

    /// <summary>Reading clients of each lane, bound to the nodes in turn.</summary>
    public int Readers { get; set; } = 3;

    public int WriterPauseMs { get; set; } = 10;

    public int ReaderPauseMs { get; set; } = 60;

    public string StartAfter { get; set; } = "";

    public string RunFor { get; set; } = "";

    /// <summary>Bound on one statement of a client. Short, so that a frozen node does not hold every client.</summary>
    public int StatementTimeoutSeconds { get; set; } = 10;

    /// <summary>Bound on one statement of a migration: the fill of a column answers when every row has its value.</summary>
    public int DdlTimeoutSeconds { get; set; } = 120;

    /// <summary>How long one edition is stable before the next migration: a random time up to this.</summary>
    public int StableMs { get; set; } = 2000;

    /// <summary>The least and the greatest time that the two editions are live before the ending.</summary>
    public int ActiveMinMs { get; set; } = 1500;

    public int ActiveMaxMs { get; set; } = 6000;

    public Dictionary<string, int> Changes { get; set; } = new()
    {
        ["type"] = 60, ["column"] = 70, ["note"] = 50, ["index"] = 50, ["side"] = 40, ["table"] = 50,
    };

    public Dictionary<string, int> Endings { get; set; } = new()
    {
        ["complete"] = 35, ["complete_clean"] = 15, ["rollback"] = 25, ["deadline"] = 15, ["block_rollback"] = 10,
    };

    /// <summary>The deadline of the <c>deadline</c> ending. The nodes must allow it: <c>edition_min_deadline_ms</c>.</summary>
    public int DeadlineSeconds { get; set; } = 3;

    /// <summary>How long after the deadline each node must refuse the previous edition, with no fault active.</summary>
    public int DeadlineGraceSeconds { get; set; } = 30;

    /// <summary>The wait before <c>COMPLETE EDITION</c> without FORCE. Above <c>edition_recent_use_ms</c> of the nodes.</summary>
    public int QuietMs { get; set; } = 4000;

    /// <summary>The longest time that a block or an ending may need from its first statement, over all its attempts.</summary>
    public int StuckSeconds { get; set; } = 180;

    /// <summary>Fails the run when a lane has no acknowledged write for longer; 0 reports it only.</summary>
    public int MaxStallSeconds { get; set; }

    public int ConvergeTimeoutSeconds { get; set; } = 180;

    /// <summary>Violation classes that are reported and do not fail the run.</summary>
    public List<string> Tolerate { get; set; } = [];

    public EditionsRequireSpec Require { get; set; } = new();

    public TimeSpan EffectiveStartAfter(string warmup) => DurationParser.Parse(StartAfter.Length > 0 ? StartAfter : warmup);

    public TimeSpan EffectiveRunFor(string duration) => DurationParser.Parse(RunFor.Length > 0 ? RunFor : duration);

    public void Validate()
    {
        foreach ((string key, int value, int min) in new[]
                 {
                     ("lanes", Lanes, 1), ("rows", Rows, 10), ("writers", Writers, 1), ("readers", Readers, 0), ("writer_pause_ms", WriterPauseMs, 0),
                     ("reader_pause_ms", ReaderPauseMs, 0), ("statement_timeout_seconds", StatementTimeoutSeconds, 1),
                     ("ddl_timeout_seconds", DdlTimeoutSeconds, 1), ("stable_ms", StableMs, 0), ("active_min_ms", ActiveMinMs, 0),
                     ("active_max_ms", ActiveMaxMs, ActiveMinMs), ("deadline_seconds", DeadlineSeconds, 1), ("deadline_grace_seconds", DeadlineGraceSeconds, 1),
                     ("quiet_ms", QuietMs, 0), ("stuck_seconds", StuckSeconds, 1), ("max_stall_seconds", MaxStallSeconds, 0),
                     ("converge_timeout_seconds", ConvergeTimeoutSeconds, 1),
                 })
            if (value < min)
                throw new EditionsSpecException($"'editions.{key}' must be >= {min}, got {value}");

        Weights(Changes, ChangeNames, "changes", 100);
        Weights(Endings, EndingNames, "endings", int.MaxValue);

        foreach (string cls in Tolerate)
            if (!ViolationClasses.Contains(cls))
                throw new EditionsSpecException($"unknown violation class '{cls}' in 'editions.tolerate'; known classes: {string.Join(", ", ViolationClasses)}");

        foreach (string value in new[] { StartAfter, RunFor }.Where(v => v.Length > 0))
        {
            try
            {
                DurationParser.Parse(value);
            }
            catch (FormatException e)
            {
                throw new EditionsSpecException($"'editions': {e.Message}");
            }
        }
    }

    private static void Weights(Dictionary<string, int> weights, IReadOnlyList<string> known, string key, int max)
    {
        foreach ((string name, int weight) in weights)
        {
            if (!known.Contains(name))
                throw new EditionsSpecException($"unknown name '{name}' in 'editions.{key}'; known names: {string.Join(", ", known)}");
            if (weight < 0 || weight > max)
                throw new EditionsSpecException($"'editions.{key}.{name}' must be 0 to {max}, got {weight}");
        }

        if (weights.Values.Sum() == 0)
            throw new EditionsSpecException($"'editions.{key}' gives every entry 0");
    }
}

/// <summary>What a run must have done for its verdict to mean anything; a run below a bound fails as VACUOUS.</summary>
public sealed class EditionsRequireSpec
{
    public int Completed { get; set; } = 1;

    public int RolledBack { get; set; }

    /// <summary><c>edition-phase</c> faults that took effect while the statement of their phase ran.</summary>
    public int PhaseHits { get; set; }

    /// <summary>Completions and rollbacks that needed more than one statement, because a fault stopped the first.</summary>
    public int Resumed { get; set; }

    /// <summary>COMMITs of an edition block with no answer.</summary>
    public int UnknownCommits { get; set; }

    /// <summary>Reads that returned rows through each group: previous edition, no edition, new edition.</summary>
    public int ReadsPerGroup { get; set; } = 50;
}

public sealed class EditionsSpecException : Exception
{
    public EditionsSpecException(string message) : base(message)
    {
    }
}
