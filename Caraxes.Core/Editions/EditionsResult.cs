/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.Json;
using Caraxes.Core.Ddl;

namespace Caraxes.Core.Editions;

/// <summary>One migration of a lane and how it went. Times are milliseconds on the driver's clock.</summary>
public sealed class EditionMigrationRecord
{
    public string Lane { get; set; } = "";

    public string Name { get; set; } = "";

    public string Previous { get; set; } = "";

    public List<string> Changes { get; set; } = [];

    public string Node { get; set; } = "";

    public double Begin { get; set; }

    /// <summary>Milliseconds of each statement of the block that answered, by kind.</summary>
    public Dictionary<string, double> StatementMs { get; set; } = [];

    public double? CommitInv { get; set; }

    public double? CommitOk { get; set; }

    /// <summary><c>refused</c>, <c>rolled-back</c>, <c>unknown</c>, <c>committed</c>.</summary>
    public string Block { get; set; } = "";

    public string Code { get; set; } = "";

    public string Detail { get; set; } = "";

    /// <summary><c>complete</c>, <c>complete_clean</c>, <c>rollback</c>, or empty when the block did not commit.</summary>
    public string Ending { get; set; } = "";

    public bool Deadline { get; set; }

    public double? EndInv { get; set; }

    public double? EndOk { get; set; }

    /// <summary>The statements that the completion or the rollback needed.</summary>
    public int EndAttempts { get; set; }

    public List<string> EndCodes { get; set; } = [];
}

public sealed class EditionFinding
{
    public string Lane { get; set; } = "";

    public string Class { get; set; } = "";

    public double At { get; set; }

    public string Phase { get; set; } = "";

    public string Message { get; set; } = "";
}

/// <summary>Latency of the requests of one kind that started in one phase of the migrations.</summary>
public sealed record EditionLatency(string Phase, string Operation, int Count, double P50Ms, double P95Ms, double P99Ms, double MaxMs);

/// <summary>The verdict of the <c>editions:</c> block, written to <c>editions-verify.json</c>.</summary>
public sealed class EditionsResult
{
    public int Lanes { get; set; }

    public int Migrations { get; set; }

    public int Committed { get; set; }

    public int Completed { get; set; }

    public int RolledBack { get; set; }

    public int BlocksRolledBack { get; set; }

    public int BlocksRefused { get; set; }

    public int Deadlines { get; set; }

    public int UnknownCommits { get; set; }

    public int Resumed { get; set; }

    public int PhaseFaults { get; set; }

    public int PhaseHits { get; set; }

    public Dictionary<string, int> PhaseHitsByPhase { get; set; } = [];

    public Dictionary<string, int> BlockCodes { get; set; } = [];

    public Dictionary<string, int> EndingCodes { get; set; } = [];

    public long WritesCommitted { get; set; }

    public long WritesUnknown { get; set; }

    public long RowsChecked { get; set; }

    public Dictionary<string, long> ReadsByGroup { get; set; } = [];

    /// <summary>Refusals that the state of the editions explains, by code.</summary>
    public Dictionary<string, long> ExplainedRefusals { get; set; } = [];

    /// <summary>Retryable and undecided answers, by code.</summary>
    public Dictionary<string, long> TransientAnswers { get; set; } = [];

    public double LongestWriteStallSeconds { get; set; }

    public string LongestWriteStallAt { get; set; } = "";

    public double LongestEndingSeconds { get; set; }

    public double? CommitP50Ms { get; set; }

    public double? CommitMaxMs { get; set; }

    public double? EndingP50Ms { get; set; }

    public double? FillP50Ms { get; set; }

    public double? FillMaxMs { get; set; }

    public double? DeadlineLatenessMaxSeconds { get; set; }

    public List<EditionLatency> Latencies { get; set; } = [];

    public Dictionary<string, int> ViolationCounts { get; set; } = [];

    public List<EditionFinding> Violations { get; set; } = [];

    public Dictionary<string, int> FindingCounts { get; set; } = [];

    public List<EditionFinding> Findings { get; set; } = [];

    public List<string> Vacuous { get; set; } = [];

    public List<string> EndState { get; set; } = [];

    public List<EditionMigrationRecord> MigrationList { get; set; } = [];

    public bool Passed(EditionsSpec spec) => Vacuous.Count == 0 && ViolationCounts.Keys.All(spec.Tolerate.Contains);
}

/// <summary>The run's events, one JSON object a line, streamed to <c>editions-history.jsonl</c>: each write, each state of
/// the editions, each migration, and each violation with the states that were possible at its time.</summary>
public sealed class EditionsHistory : IDisposable
{
    private readonly Lock gate = new();

    private readonly StreamWriter? writer;

    private int unflushed;

    public EditionsHistory(string? path)
    {
        if (path is null)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        writer = new StreamWriter(path, append: false);
    }

    public void Add(object record)
    {
        if (writer is null)
            return;
        string line = JsonSerializer.Serialize(record, DdlHistory.JsonOptions);
        lock (gate)
        {
            writer.WriteLine(line);
            if (++unflushed < 256)
                return;
            writer.Flush();
            unflushed = 0;
        }
    }

    public void Flush()
    {
        lock (gate)
            writer?.Flush();
    }

    public void Dispose()
    {
        lock (gate)
            writer?.Dispose();
    }
}
