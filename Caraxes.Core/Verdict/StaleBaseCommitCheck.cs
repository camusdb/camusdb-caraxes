/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.RegularExpressions;

namespace Caraxes.Core.Verdict;

/// <summary>One alarm of the staged-base fence: the transaction, the key (and for a rejected bundle the partition)
/// it names, and the nodes whose logs hold it.</summary>
public sealed record StaleBaseAlarm(string Transaction, string Key, int? Partition, IReadOnlyList<string> Nodes);

/// <summary>
/// What the node logs say about commits that used a stale base. <see cref="LogsFound"/> is false when no node log was
/// captured, in which case nothing was checked. <see cref="AcknowledgedStaleCommits"/> and
/// <see cref="DivergentBundleRejections"/> fail a run; <see cref="LoneLateVetoes"/> and
/// <see cref="SharedBundleRejections"/> are reported and not graded.
/// </summary>
public sealed record StaleBaseCommitResult(
    bool LogsFound,
    IReadOnlyList<StaleBaseAlarm> AcknowledgedStaleCommits,
    IReadOnlyList<StaleBaseAlarm> LoneLateVetoes,
    IReadOnlyList<StaleBaseAlarm> DivergentBundleRejections,
    IReadOnlyList<StaleBaseAlarm> SharedBundleRejections)
{
    /// <summary>The alarms that mean an acknowledged write was lost or a node left the state of its peers.</summary>
    public int Graded => AcknowledgedStaleCommits.Count + DivergentBundleRejections.Count;
}

/// <summary>
/// Finds, in the captured node logs, the two lines with which Kahuna reports a commit that used a stale base, and
/// separates the ones that nodes agree on from the ones a single node reports.
///
/// <para><c>Stale-base veto arrived late for transaction … so key … carries a committed write validated against
/// revision N while this node's committed head was M — an acknowledged stale-base commit</c>: a replica found that a
/// commit was validated against a revision below its own committed head, after the commit was recorded. When two or
/// more nodes report the same transaction and key, their memories agree and the commit's coordinator read a stale row:
/// the write between the two revisions is lost. A node that replays its backlog after a restart reports the line on its
/// own, for commits its peers took in order; that is a wrong verdict of one node's memory, and no write is lost.</para>
///
/// <para><c>Bundled commit of transaction … rejected at apply on partition P: bundled prepare for key … is not held by
/// transaction …</c>: a node refused a one-phase commit at its apply. The verdict reads replicated state only, so every
/// replica of the partition reaches it together. A rejection that exactly one node reports is that node disagreeing
/// with its peers: it did not apply a commit they applied, and it stays one revision behind on the key.</para>
///
/// <para>Where both came from. In the nightly <c>bank-split-kill-window</c> run of 2026-11-22 the restarted node caught
/// up the source and the destination log of a moved range at the same time, rejected 17 bundles its peers had
/// committed, was elected leader of the destination partition, and validated three later transfers against its stale
/// rows. The two other nodes each logged the three late vetoes; the reconciliation found three rows one write short.
/// The passing <c>append-split</c> run of 2026-11-23 holds 115 late vetoes, all on its restarted node and all for
/// commits made while it was down; Elle found the history serializable and no write lost.</para>
/// </summary>
public static class StaleBaseCommitCheck
{
    /// <summary>The fixed part of the late-veto line. Matched as a substring so a log-format prefix does not matter.</summary>
    public const string LateVetoMarker = "Stale-base veto arrived late for transaction";

    /// <summary>The fixed part of the rejected-bundle line.</summary>
    public const string BundleNotHeldMarker = "is not held by transaction";

    private static readonly Regex LateVetoPattern = new(
        @"Stale-base veto arrived late for transaction (HLC\([^)]*\)).*?so key (\S+) carries", RegexOptions.Compiled);

    private static readonly Regex BundleNotHeldPattern = new(
        @"Bundled commit of transaction (HLC\([^)]*\)) rejected at apply on partition (\d+): bundled prepare for key (\S+) is not held by transaction",
        RegexOptions.Compiled);

    private static readonly Regex NodeFromFile = new(@"^node-log-(.+)\.txt$", RegexOptions.Compiled);

    /// <summary>Scans every <c>node-log-{node}.txt</c> in <paramref name="outputDir"/>.</summary>
    public static StaleBaseCommitResult Scan(string outputDir)
    {
        string[] logs = Directory.Exists(outputDir)
            ? Directory.GetFiles(outputDir, "node-log-*.txt")
            : [];

        if (logs.Length == 0)
            return new StaleBaseCommitResult(false, [], [], [], []);

        Array.Sort(logs, StringComparer.Ordinal);

        // One alarm per (transaction, key) or (transaction, partition), with the nodes that logged it. A node logs
        // a late veto once per replica apply and a bundle once per rejected key, so lines repeat inside one node.
        SortedDictionary<(string Transaction, string Key), SortedSet<string>> lateVetoes = new();
        SortedDictionary<(string Transaction, int Partition), (string Key, SortedSet<string> Nodes)> bundles = new();

        foreach (string log in logs)
        {
            string node = NodeOf(log);

            foreach (string line in File.ReadLines(log))
            {
                if (line.Contains(LateVetoMarker, StringComparison.Ordinal))
                {
                    Match veto = LateVetoPattern.Match(line);
                    if (!veto.Success)
                        continue;

                    (string, string) id = (veto.Groups[1].Value, veto.Groups[2].Value);
                    if (!lateVetoes.TryGetValue(id, out SortedSet<string>? nodes))
                        lateVetoes[id] = nodes = new SortedSet<string>(StringComparer.Ordinal);

                    nodes.Add(node);
                }
                else if (line.Contains(BundleNotHeldMarker, StringComparison.Ordinal))
                {
                    Match bundle = BundleNotHeldPattern.Match(line);
                    if (!bundle.Success)
                        continue;

                    (string, int) id = (bundle.Groups[1].Value, int.Parse(bundle.Groups[2].Value));
                    if (!bundles.TryGetValue(id, out (string Key, SortedSet<string> Nodes) entry))
                        bundles[id] = entry = (bundle.Groups[3].Value, new SortedSet<string>(StringComparer.Ordinal));

                    entry.Nodes.Add(node);
                }
            }
        }

        List<StaleBaseAlarm> acknowledged = [];
        List<StaleBaseAlarm> lone = [];

        foreach (KeyValuePair<(string Transaction, string Key), SortedSet<string>> veto in lateVetoes)
        {
            StaleBaseAlarm alarm = new(veto.Key.Transaction, veto.Key.Key, null, [.. veto.Value]);
            (veto.Value.Count >= 2 ? acknowledged : lone).Add(alarm);
        }

        List<StaleBaseAlarm> divergent = [];
        List<StaleBaseAlarm> shared = [];

        foreach (KeyValuePair<(string Transaction, int Partition), (string Key, SortedSet<string> Nodes)> bundle in bundles)
        {
            StaleBaseAlarm alarm = new(bundle.Key.Transaction, bundle.Value.Key, bundle.Key.Partition, [.. bundle.Value.Nodes]);

            // One log is one node: there is no peer to disagree with, so nothing can be said.
            (bundle.Value.Nodes.Count == 1 && logs.Length > 1 ? divergent : shared).Add(alarm);
        }

        return new StaleBaseCommitResult(true, acknowledged, lone, divergent, shared);
    }

    /// <summary>Writes every matched line, prefixed with its node, to <paramref name="path"/>.</summary>
    public static void WriteMatches(string outputDir, string path)
    {
        using StreamWriter writer = new(path);
        foreach (string log in Directory.GetFiles(outputDir, "node-log-*.txt").OrderBy(f => f, StringComparer.Ordinal))
        {
            string node = NodeOf(log);
            foreach (string line in File.ReadLines(log))
            {
                if (line.Contains(LateVetoMarker, StringComparison.Ordinal) || line.Contains(BundleNotHeldMarker, StringComparison.Ordinal))
                    writer.WriteLine($"{node}: {line.Trim()}");
            }
        }
    }

    private static string NodeOf(string log)
    {
        Match fileMatch = NodeFromFile.Match(Path.GetFileName(log));
        return fileMatch.Success ? fileMatch.Groups[1].Value : Path.GetFileName(log);
    }
}
