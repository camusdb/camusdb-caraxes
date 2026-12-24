/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.Json;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Cluster;

/// <summary>
/// The ranges of one table at one instant: whether the table existed, and the lower bound of every range
/// of its row space and of its indexes, each with the relation it belongs to (<c>t</c> or <c>t@index</c>).
/// The first range of a key space has no lower bound, so a key space that never split adds nothing.
/// </summary>
public sealed record TableRanges(bool Exists, IReadOnlyDictionary<string, string> RelationByBoundary)
{
    public static readonly TableRanges Missing = new(false, new Dictionary<string, string>());
}

/// <summary>
/// One observation of the watched tables. A table with no entry was not observed: no node gave a full
/// answer for it. That is not the same as a table that a node said does not exist.
/// </summary>
public sealed record RangeSample(DateTime Utc, IReadOnlyDictionary<string, TableRanges> Tables);

/// <summary>
/// Reads the splits of chosen tables out of a series of range samples.
///
/// <para>Why the partitions of the placement samples are not enough. A split allocates a partition, but a new
/// partition does not name the table that split, and an attempt that fails can leave one for a moment. The
/// nightly <c>append-split</c> arm passed on 2026-12-11, 2026-12-16 and 2026-12-21 with no split of the append
/// table: the seeded accounts table, which that workload never touches, split after the workload started.</para>
/// </summary>
public static class RangeWatch
{
    /// <summary>
    /// The splits the samples prove. A split is a range boundary that the first observation of the table did
    /// not have. A boundary that was there from the start proves nothing, because the seeding can split before
    /// the poller starts. A table that did not exist at its first observation starts with no boundary, because
    /// the workload created it. A boundary that a later merge removed still counts.
    /// </summary>
    public static SplitEvidence Evidence(IReadOnlyList<RangeSample> samples, IReadOnlyList<string> tables)
    {
        List<TableSplits> perTable = [];

        foreach (string table in tables)
        {
            List<TableRanges> seen = [];
            foreach (RangeSample sample in samples)
                if (sample.Tables.TryGetValue(table, out TableRanges? ranges))
                    seen.Add(ranges);

            SortedDictionary<string, string> appeared = new(StringComparer.Ordinal);
            if (seen.Count > 1)
            {
                foreach (TableRanges later in seen.Skip(1))
                    foreach ((string boundary, string relation) in later.RelationByBoundary)
                        if (!seen[0].RelationByBoundary.ContainsKey(boundary))
                            appeared[boundary] = relation;
            }

            perTable.Add(new TableSplits(table, seen.Count, seen.Any(s => s.Exists), appeared.Values.ToList()));
        }

        return new SplitEvidence(samples.Count, perTable);
    }
}

/// <summary>The splits of one table: one entry in <see cref="Relations"/> for each new range boundary, which
/// names the relation (the table or one of its indexes) that the boundary divides.</summary>
public sealed record TableSplits(string Table, int Observations, bool Existed, IReadOnlyList<string> Relations)
{
    public string Format()
    {
        if (Observations < 2)
            return $"{Table} not watched ({Observations} observation(s); two are needed to see a change)";
        if (!Existed)
            return $"{Table} does not exist";
        if (Relations.Count == 0)
            return $"{Table} did not split";

        IEnumerable<string> byRelation = Relations
            .GroupBy(r => r, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.Count()}");
        return $"{Table} split {Relations.Count} time(s) ({string.Join(", ", byRelation)})";
    }
}

/// <summary>What one run's range samples say about the tables whose splits the scenario claims.</summary>
public sealed record SplitEvidence(int Samples, IReadOnlyList<TableSplits> Tables)
{
    /// <summary>Whether a range of at least one watched table split while the workload ran.</summary>
    public bool Found => Tables.Any(t => t.Relations.Count > 0);

    public string Format() => $"split evidence over {Samples} range sample(s): {string.Join("; ", Tables.Select(t => t.Format()))}";
}

/// <summary>
/// Samples the ranges of the watched tables on an interval, with <c>SHOW RANGES</c> over the SQL REST port.
///
/// <para>The answer is the node's own applied view, so every node is asked and the boundaries are joined. A
/// node that lags then hides nothing from the first sample, and a boundary counts as old when any node had
/// it. A node's answer for a table is used only when it is whole, the rows and every index: an index that
/// was unreadable in the first sample would otherwise look like a split in the next one.</para>
///
/// <para>It takes one more sample when it is stopped, so a split in the last interval of the workload is not
/// missed. It never throws for a node that does not answer.</para>
/// </summary>
public sealed class RangePoller
{
    private static readonly TimeSpan StatementTimeout = TimeSpan.FromSeconds(5);

    /// <summary>CamusDB's code for a table that the node's catalog does not have.</summary>
    private const string TableDoesNotExist = "CADB0011";

    private readonly ClusterPlan plan;

    private readonly IReadOnlyList<string> tables;

    private readonly TimeSpan interval;

    private readonly Func<NodePlan, string, CancellationToken, Task<SqlAnswer>> ask;

    private readonly List<RangeSample> samples = [];

    /// <param name="ask">The call that runs one statement on one node, replaced in tests. Null is the SQL REST port.</param>
    public RangePoller(
        ClusterPlan plan, string database, IReadOnlyList<string> tables, TimeSpan? interval = null,
        Func<NodePlan, string, CancellationToken, Task<SqlAnswer>>? ask = null)
    {
        this.plan = plan;
        this.tables = tables;
        this.interval = interval ?? TimeSpan.FromSeconds(10);
        this.ask = ask ?? ((node, sql, token) => SqlRest.ExecuteAsync(node, database, sql, StatementTimeout, token));
    }

    /// <summary>Every sample taken so far, oldest first.</summary>
    public IReadOnlyList<RangeSample> Samples => samples;

    public async Task RunAsync(CancellationToken stopToken)
    {
        try
        {
            while (true)
            {
                samples.Add(await SampleAsync(stopToken).ConfigureAwait(false));
                await Task.Delay(interval, stopToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // The workload ended; the last sample below covers the time since the previous one.
        }

        samples.Add(await SampleAsync(CancellationToken.None).ConfigureAwait(false));
    }

    private async Task<RangeSample> SampleAsync(CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, TableRanges>[] answers = await Task
            .WhenAll(plan.Nodes.Select(node => ReadNodeAsync(node, cancellationToken))).ConfigureAwait(false);

        Dictionary<string, TableRanges> merged = new(StringComparer.Ordinal);
        foreach (string table in tables)
        {
            List<TableRanges> views = [];
            foreach (IReadOnlyDictionary<string, TableRanges> answer in answers)
                if (answer.TryGetValue(table, out TableRanges? view))
                    views.Add(view);

            if (views.Count == 0)
                continue;

            Dictionary<string, string> boundaries = new(StringComparer.Ordinal);
            foreach (TableRanges view in views)
                foreach ((string boundary, string relation) in view.RelationByBoundary)
                    boundaries[boundary] = relation;

            // A node that has not applied the CREATE TABLE yet does not outvote one that has.
            merged[table] = new TableRanges(views.Any(v => v.Exists), boundaries);
        }

        return new RangeSample(DateTime.UtcNow, merged);
    }

    /// <summary>One node's view of every watched table it answered for in full.</summary>
    private async Task<IReadOnlyDictionary<string, TableRanges>> ReadNodeAsync(NodePlan node, CancellationToken cancellationToken)
    {
        Dictionary<string, TableRanges> views = new(StringComparer.Ordinal);
        try
        {
            foreach (string table in tables)
                if (await ReadTableAsync(node, table, cancellationToken).ConfigureAwait(false) is { } view)
                    views[table] = view;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The node is down, cut off or answers something that is not a row set. The tables it already
            // answered for stay; asking it for the others would only wait for more timeouts.
        }

        return views;
    }

    private async Task<TableRanges?> ReadTableAsync(NodePlan node, string table, CancellationToken cancellationToken)
    {
        SqlAnswer indexes = await ask(node, $"SHOW INDEXES FROM {table}", cancellationToken).ConfigureAwait(false);
        if (!indexes.Ok)
            return indexes.Code == TableDoesNotExist ? TableRanges.Missing : null;

        List<string> statements = [$"SHOW RANGES FROM TABLE {table}"];
        foreach (string index in Column(indexes, "Key_name").OfType<string>().Distinct(StringComparer.Ordinal))
            statements.Add($"SHOW RANGES FROM INDEX {table}@{index}");

        Dictionary<string, string> boundaries = new(StringComparer.Ordinal);
        foreach (string statement in statements)
        {
            SqlAnswer ranges = await ask(node, statement, cancellationToken).ConfigureAwait(false);
            if (!ranges.Ok)
                return null;

            foreach ((string? relation, string? boundary) in Column(ranges, "relation").Zip(Column(ranges, "raw_start_key")))
                if (!string.IsNullOrEmpty(boundary))
                    boundaries[boundary] = relation ?? table;
        }

        return new TableRanges(true, boundaries);
    }

    /// <summary>The values of one named column, null for a SQL NULL. An answer without the column is not the
    /// statement's row set, so it fails the read rather than reading as "no ranges".</summary>
    private static List<string?> Column(SqlAnswer answer, string name)
    {
        int ordinal = answer.Columns.ToList().FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        if (ordinal < 0)
            throw new InvalidDataException($"the answer has no column '{name}' (columns: {string.Join(", ", answer.Columns)})");

        return answer.Rows
            .Select(row => row[ordinal].ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : SqlRest.Canonical(row[ordinal]))
            .ToList();
    }
}
