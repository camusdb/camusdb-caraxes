/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Caraxes.Core.Ddl;

/// <summary>
/// What a slot holds after a migration that writes it commits: present or absent, the id of the migration that wrote
/// it last (the tag the objects and rows carry), and a detail some slots need (the name a rename moved a table to).
/// </summary>
public sealed record DdlValue(bool Present, long? Tag = null, string? Extra = null)
{
    public override string ToString() =>
        (Present ? "present" : "absent") + (Tag is long t ? $" m{t}" : "") + (Extra is { Length: > 0 } e ? $" @{e}" : "");
}

/// <summary>One slot a migration changes, and the value it holds if the migration commits.</summary>
public sealed class DdlWrite
{
    public string Slot { get; set; } = "";

    public DdlValue Value { get; set; } = new(false);

    /// <summary><c>commit</c>: other transactions see the change from the COMMIT on. <c>statement</c>: from the statement
    /// on (a CHECK, NOT NULL or foreign key staged on a shared table), until a rollback takes it back.</summary>
    public string VisibleFrom { get; set; } = "commit";

    /// <summary>When the staging statement was sent and answered, for <c>statement</c> visibility.</summary>
    public double? StageInv { get; set; }

    public double? StageOk { get; set; }
}

/// <summary>One statement of a migration: when it was sent, when it was answered (null: never), and its code.</summary>
public sealed class DdlStatement
{
    public string Sql { get; set; } = "";

    public double Inv { get; set; }

    public double? Ok { get; set; }

    public string Code { get; set; } = "";
}

/// <summary>The type of a line in <c>ddl-history.jsonl</c>; every time is in milliseconds from the driver's start.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t")]
[JsonDerivedType(typeof(DdlHeaderRecord), "header")]
[JsonDerivedType(typeof(DdlTxnRecord), "txn")]
[JsonDerivedType(typeof(DdlObservation), "obs")]
[JsonDerivedType(typeof(DdlWriteAttempt), "write")]
[JsonDerivedType(typeof(DdlAutoRecord), "auto")]
[JsonDerivedType(typeof(DdlKillRecord), "kill")]
[JsonDerivedType(typeof(DdlFlipRecord), "flip")]
[JsonDerivedType(typeof(DdlBranchRecord), "branch")]
[JsonDerivedType(typeof(DdlNoteRecord), "note")]
[JsonDerivedType(typeof(DdlEndRecord), "end")]
public abstract class DdlRecord
{
}

public sealed class DdlHeaderRecord : DdlRecord
{
    public DateTime StartUtc { get; set; }

    public string Database { get; set; } = "";

    public List<string> Nodes { get; set; } = [];

    public Dictionary<string, int> Templates { get; set; } = [];

    public double MigratorsStart { get; set; }

    public double MigratorsStop { get; set; }
}

/// <summary>
/// One migration: one run from BEGIN of one template, with its own id. A migration refused with a retryable code is
/// run again as a new migration (<see cref="Attempt"/> counts them), because the objects and rows carry the id.
/// </summary>
public sealed class DdlTxnRecord : DdlRecord
{
    public long Id { get; set; }

    public string Template { get; set; } = "";

    public string Variant { get; set; } = "";

    public string Client { get; set; } = "";

    public string Node { get; set; } = "";

    /// <summary>The handle, <c>{pt}.{counter}</c>, which <c>SHOW TRANSACTIONS</c> ends its id with.</summary>
    public string TxnId { get; set; } = "";

    public int Attempt { get; set; } = 1;

    /// <summary><c>commit</c>, <c>rollback</c> or <c>abandon</c>: how the client meant to end the transaction.</summary>
    public string Intent { get; set; } = "commit";

    public double Begin { get; set; }

    public double? FirstDdlInv { get; set; }

    public double? FirstDdlOk { get; set; }

    /// <summary>When COMMIT (or ROLLBACK) was first sent.</summary>
    public double? EndInv { get; set; }

    /// <summary>When it was answered, or the failing statement that ended the transaction was; null when nothing
    /// answered.</summary>
    public double? EndOk { get; set; }

    /// <summary><c>committed</c> (COMMIT answered ok), <c>aborted</c> (a definite refusal, a ROLLBACK, or no COMMIT ever
    /// sent) or <c>unknown</c> (a COMMIT that nothing answered, or answered with a code that decides nothing).</summary>
    public string End { get; set; } = "aborted";

    public string Code { get; set; } = "";

    public string Detail { get; set; } = "";

    public bool CommitSent { get; set; }

    /// <summary>False for a transaction whose only schema change is a CHECK or NOT NULL staged on a shared table: it
    /// proposes no change set, so the DDL lock and the base-version check do not order it.</summary>
    public bool HasDelta { get; set; } = true;

    public List<DdlStatement> Statements { get; set; } = [];

    public List<DdlWrite> Writes { get; set; } = [];

    /// <summary>The chain the migration appended to, for the chain templates.</summary>
    public string? ChainKey { get; set; }

    /// <summary>The chain as the migration read it before appending its own id.</summary>
    public List<long>? ChainRead { get; set; }

    [JsonIgnore]
    public bool Committed => End == "committed";

    [JsonIgnore]
    public bool Aborted => End == "aborted";

    [JsonIgnore]
    public bool Unknown => End == "unknown";
}

/// <summary>What one probe saw on one node: a slot's value, a chain, a refusal, or a part of a migration.</summary>
public sealed class DdlObservation : DdlRecord
{
    public string Slot { get; set; } = "";

    public string Probe { get; set; } = "";

    public string Node { get; set; } = "";

    public string Client { get; set; } = "";

    public double Inv { get; set; }

    public double Ok { get; set; }

    /// <summary><c>present</c>, <c>absent</c>, <c>partial</c> (a part of a migration without the rest), <c>list</c> (a
    /// chain) or <c>error</c> (no observation: a timeout, a fenced table, a code the probe does not read).</summary>
    public string Kind { get; set; } = "error";

    public long? Tag { get; set; }

    public string? Extra { get; set; }

    public List<long>? List { get; set; }

    /// <summary>Rows next to a chain, when the probe counts them in the same statement.</summary>
    public long? Count { get; set; }

    /// <summary>The probe opens a table that every migration of the slot changes, so a pending change set makes it wait:
    /// a present value it reads can never go back.</summary>
    public bool OpensTable { get; set; }

    /// <summary>The probe decides absence after opening such a table (an index, a trigger), so an absent value is fenced
    /// as well.</summary>
    public bool AbsentFenced { get; set; }

    public string Code { get; set; } = "";

    public string Detail { get; set; } = "";

    /// <summary>A read of the quiescent cluster after the run.</summary>
    public bool Final { get; set; }

    /// <summary>The branch database the probe read, for a read of a branch forked during the run.</summary>
    public string? Branch { get; set; }

    /// <summary>A value the driver's own script requires (<c>present</c> or <c>absent</c>), for the setting flips.</summary>
    public string? Expect { get; set; }

    [JsonIgnore]
    public bool IsObservation => Kind is "present" or "absent" or "partial" or "list";
}

/// <summary>One write of a writer: a row that a staged constraint must refuse, or a valid row nothing may refuse.</summary>
public sealed class DdlWriteAttempt : DdlRecord
{
    public string Writer { get; set; } = "";

    public string Node { get; set; } = "";

    public double Inv { get; set; }

    public double? Ok { get; set; }

    /// <summary>The constraint the row breaks: <c>ck</c>, <c>nn</c>, <c>fk</c>, or <c>none</c> for a valid row.</summary>
    public string Breaks { get; set; } = "none";

    public bool Answered { get; set; }

    public bool Accepted { get; set; }

    public string Code { get; set; } = "";

    public string Detail { get; set; } = "";
}

/// <summary>One autocommit DDL statement of the autocommit client.</summary>
public sealed class DdlAutoRecord : DdlRecord
{
    public string Client { get; set; } = "";

    public string Node { get; set; } = "";

    public string Sql { get; set; } = "";

    /// <summary>The object it creates or drops: <c>table:ac_7</c>, <c>index:ac_big_ix</c>.</summary>
    public string Object { get; set; } = "";

    public bool Creates { get; set; }

    public double Inv { get; set; }

    public double? Ok { get; set; }

    public string Code { get; set; } = "";

    public string Detail { get; set; } = "";
}

/// <summary>One <c>kill-ddl-txn</c> fault: the holder of the DDL lock it found, and the answer to its KILL. The fields
/// describe its last KILL; the holders that ended before an earlier KILL reached them are in <see cref="Missed"/>.</summary>
public sealed class DdlKillRecord : DdlRecord
{
    public string FromNode { get; set; } = "";

    public string HolderAddress { get; set; } = "";

    /// <summary>The full <c>transaction_id</c>; it ends with the <see cref="DdlTxnRecord.TxnId"/> of the migration.</summary>
    public string TxnId { get; set; } = "";

    public double Inv { get; set; }

    public double? Ok { get; set; }

    public bool Found { get; set; }

    /// <summary>The KILL fenced the transaction: it answered ok, or <c>CADB0568</c> (fenced, rollback still pending; then
    /// <see cref="Code"/> holds it).</summary>
    public bool Killed { get; set; }

    public string Code { get; set; } = "";

    public string Detail { get; set; } = "";

    public List<DdlKillMiss> Missed { get; set; } = [];
}

/// <summary>A KILL of a <c>kill-ddl-txn</c> fault that came after its holder ended: committed or finalized
/// (<c>CADB0501</c>), or no longer open (<c>CADB0566</c>).</summary>
public sealed class DdlKillMiss
{
    public string TxnId { get; set; } = "";

    public string HolderAddress { get; set; } = "";

    public double Inv { get; set; }

    public double Ok { get; set; }

    public string Code { get; set; } = "";

    public string Detail { get; set; } = "";
}

/// <summary>One step of a setting flip, with its answer.</summary>
public sealed class DdlFlipStep
{
    public string Name { get; set; } = "";

    public string Node { get; set; } = "";

    public double Inv { get; set; }

    public double? Ok { get; set; }

    public bool Answered { get; set; }

    public bool Passed { get; set; }

    public string Code { get; set; } = "";

    public string Detail { get; set; } = "";
}

/// <summary>
/// One turn of <c>transactional_ddl_enabled</c> off and on again: a transaction that changed the schema before the
/// turn keeps the transactional rule until it ends; a transaction begun while the setting is off commits its schema
/// statements at once; one begun after it is on again rolls them back.
/// </summary>
public sealed class DdlFlipRecord : DdlRecord
{
    public int Index { get; set; }

    /// <summary>The prefix of the flip's tables (<c>fl{index}_a</c>, …).</summary>
    public string Prefix { get; set; } = "";

    public string Outcome { get; set; } = "commit";

    /// <summary>How the straddling transaction ended: <c>committed</c>, <c>aborted</c> or <c>unknown</c>.</summary>
    public string StraddleEnd { get; set; } = "unknown";

    public List<DdlFlipStep> Steps { get; set; } = [];

    public double Start { get; set; }

    public double? End { get; set; }
}

/// <summary>One branch database forked while migrations committed. Its probes are <see cref="DdlObservation"/>s with
/// <see cref="DdlObservation.Branch"/> set, timed as this fork's window.</summary>
public sealed class DdlBranchRecord : DdlRecord
{
    public string Name { get; set; } = "";

    public string Node { get; set; } = "";

    public double Inv { get; set; }

    public double? Ok { get; set; }

    public bool Created { get; set; }

    public string Code { get; set; } = "";

    public string Detail { get; set; } = "";
}

/// <summary>What the read of the quiescent cluster after the run found beyond the final observations.</summary>
public sealed class DdlEndRecord : DdlRecord
{
    public List<string> Nodes { get; set; } = [];

    /// <summary>Seconds until no transaction held the DDL lock, or null when one still did.</summary>
    public double? LockFreeAfterSeconds { get; set; }

    /// <summary>Seconds until every node showed the same final state twice, or null when they never did.</summary>
    public double? ConvergedAfterSeconds { get; set; }

    /// <summary>Seconds until every node accepted a schema change, or null when one refused to the end.</summary>
    public double? AcceptsDdlAfterSeconds { get; set; }

    public List<string> Failures { get; set; } = [];
}

public sealed class DdlNoteRecord : DdlRecord
{
    public double Time { get; set; }

    public string Text { get; set; } = "";
}

/// <summary>
/// The run's history: kept in memory for the checker and streamed to <c>ddl-history.jsonl</c> as it grows, so a run cut
/// short still leaves what it saw.
/// </summary>
public sealed class DdlHistory : IDisposable
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock gate = new();

    private readonly List<DdlRecord> records = [];

    private readonly StreamWriter? writer;

    private int unflushed;

    public DdlHistory(string? path = null)
    {
        if (path is null)
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        writer = new StreamWriter(path, append: false);
    }

    public void Add(DdlRecord record)
    {
        lock (gate)
        {
            records.Add(record);
            if (writer is null)
                return;

            writer.WriteLine(JsonSerializer.Serialize(record, JsonOptions));
            if (++unflushed >= 256)
            {
                writer.Flush();
                unflushed = 0;
            }
        }
    }

    public IReadOnlyList<DdlRecord> Snapshot()
    {
        lock (gate)
            return records.ToList();
    }

    public void Flush()
    {
        lock (gate)
            writer?.Flush();
    }

    public static List<DdlRecord> Read(string path)
    {
        List<DdlRecord> read = [];
        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            read.Add(JsonSerializer.Deserialize<DdlRecord>(line, JsonOptions)
                     ?? throw new InvalidDataException($"empty record in {path}"));
        }

        return read;
    }

    public void Dispose()
    {
        lock (gate)
            writer?.Dispose();
    }
}
