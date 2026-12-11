/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Globalization;

namespace Caraxes.Core.Ddl;

/// <summary>One thing the checker found: its class, the slot, and what happened.</summary>
public sealed record DdlFinding(string Class, string Slot, string Message);

public sealed class DdlTemplateStats
{
    public int Migrations { get; set; }

    public int Committed { get; set; }

    public int Aborted { get; set; }

    public int Unknown { get; set; }

    public int Retries { get; set; }

    public double CommitP50Ms { get; set; }

    public double CommitMaxMs { get; set; }

    public SortedDictionary<string, int> Codes { get; } = new(StringComparer.Ordinal);
}

/// <summary>What <see cref="DdlChecker"/> found. Violations fail the run; findings fail it only when
/// <see cref="DdlSpec.FailOn"/> names their class; a coverage shortfall fails it as VACUOUS.</summary>
public sealed class DdlCheckResult
{
    /// <summary>The messages kept per class; the counts cover all of them.</summary>
    public const int KeptPerClass = 100;

    public List<DdlFinding> Violations { get; } = [];

    public List<DdlFinding> Findings { get; } = [];

    public SortedDictionary<string, int> ViolationCounts { get; } = new(StringComparer.Ordinal);

    public SortedDictionary<string, int> FindingCounts { get; } = new(StringComparer.Ordinal);

    public List<string> Vacuous { get; } = [];

    public SortedDictionary<string, DdlTemplateStats> Templates { get; } = new(StringComparer.Ordinal);

    public int Observations { get; set; }

    public int FencedObservations { get; set; }

    public int ErrorObservations { get; set; }

    public int InWindowObservations { get; set; }

    public int FinalObservations { get; set; }

    public int BranchObservations { get; set; }

    public int BaseMoved { get; set; }

    public int UnknownCommits { get; set; }

    public int KillAttempts { get; set; }

    /// <summary>From each kill to the next DDL commit: every way a transaction ends frees the DDL lock.</summary>
    public double? KillToCommitMedianSeconds { get; set; }

    public double? KillToCommitMaxSeconds { get; set; }

    public int Kills { get; set; }

    /// <summary>KILLs that came after their holder ended (committed, finalized or gone); the fault then went on to the
    /// next holder.</summary>
    public int KillMisses { get; set; }

    public int Writes { get; set; }

    public int WritesRefusedByConstraint { get; set; }

    public int Autocommit { get; set; }

    public int Branches { get; set; }

    public int BranchesCreated { get; set; }

    public int Flips { get; set; }

    public int ResolverLines { get; set; }

    public double? LongestStallSeconds { get; set; }

    /// <summary>The longest wait of a first schema statement, which takes the DDL lock (an online build also runs in it).</summary>
    public double? LongestLockWaitSeconds { get; set; }

    /// <summary>First schema statements that waited while another DDL transaction took the lock and committed: the lock
    /// went to a later arrival.</summary>
    public int OvertakenLockWaits { get; set; }

    public double? LongestStallStartSeconds { get; set; }

    public bool EndStateRead { get; set; }

    public bool Passed(DdlSpec spec) =>
        Violations.Count == 0 && Vacuous.Count == 0 && !Findings.Any(f => spec.FailsOn(f.Class));

    public void Violation(string cls, string slot, string message) => Add(Violations, ViolationCounts, cls, slot, message);

    public void Finding(string cls, string slot, string message) => Add(Findings, FindingCounts, cls, slot, message);

    private static void Add(List<DdlFinding> list, SortedDictionary<string, int> counts, string cls, string slot, string message)
    {
        counts[cls] = counts.GetValueOrDefault(cls) + 1;
        if (counts[cls] <= KeptPerClass)
            list.Add(new DdlFinding(cls, slot, message));
    }
}

/// <summary>
/// Holds a DDL history to the transactional DDL contract. Each slot is a register whose versions are the migrations that
/// write it, in the order of their COMMITs (one DDL transaction commits at a time in a database, so their windows do
/// not overlap); each chain is a list register held in the schema alone. For every observation:
/// <list type="bullet">
/// <item>it shows a version that could be current while it ran: committed or not yet decided, its COMMIT sent before the
/// read ended, and not replaced by a COMMIT answered before the read began. A version of a rolled-back migration is a
/// dirty read; one whose COMMIT was not sent yet is an early read; one that a COMMIT answered before the read replaced
/// is a stale read (the contract: when COMMIT returns, every live node has the change);</item>
/// <item>it shows no part of a migration without the rest (a fractured read);</item>
/// <item>it does not go back behind what a read that ended before it began showed. That holds for a read that opens a
/// table the migrations change (it waits for a pending change set); for a new name, a view, a sequence or a function it
/// is a finding, because nothing fences them;</item>
/// <item>at the end, every node shows the last committed version.</item>
/// </list>
/// Beyond the registers: committed chains form one serial history; two committed DDL transactions never held the DDL
/// lock at once; a staged constraint refuses exactly the rows it must; a killed transaction never commits.
/// </summary>
public static class DdlChecker
{
    private static readonly HashSet<string> ExpectedCodes = new(StringComparer.Ordinal)
    {
        "", "CADB0502", "CADB0504", "CADB0565", "CADB0400", "CADB0011", "CADB0013", "CADB0016", "CADB0405", "CADB0523",
        "CADB0524", "CADB0542", "CADB0543", "CADB0814", "CADB0815", "CADB0842", "begin", "no-answer", "abandoned",
    };

    private static readonly HashSet<string> ConstraintAddCodes = new(StringComparer.Ordinal) { "CADB0303", "CADB0301", "CADB0304" };

    /// <summary>What a lost update of a view's body leads to: once the view lost an entry, its list is short of the rows
    /// table for good, so every later read of the chain is fractured too.</summary>
    private static readonly HashSet<string> PinClasses = new(StringComparer.Ordinal)
    {
        "lost-schema-update", "non-serial-schema", "non-monotonic", "stale-read", "chain-divergence", "fractured-read",
    };

    public static DdlCheckResult Check(IReadOnlyList<DdlRecord> records, DdlSpec spec, int resolverLines = 0)
    {
        DdlCheckResult result = new() { ResolverLines = resolverLines };

        List<DdlTxnRecord> txns = records.OfType<DdlTxnRecord>().ToList();
        List<DdlObservation> observations = records.OfType<DdlObservation>().ToList();
        List<DdlKillRecord> kills = records.OfType<DdlKillRecord>().ToList();
        List<DdlFlipRecord> flips = records.OfType<DdlFlipRecord>().ToList();
        DdlHeaderRecord? header = records.OfType<DdlHeaderRecord>().LastOrDefault();
        DdlEndRecord? end = records.OfType<DdlEndRecord>().LastOrDefault();
        Dictionary<long, DdlTxnRecord> byId = txns.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());

        Stats(txns, result);
        CountObservations(observations, result);

        HashSet<string> slots = new(StringComparer.Ordinal);
        foreach (DdlTxnRecord txn in txns)
            foreach (DdlWrite write in txn.Writes.Where(w => w.VisibleFrom == "commit" && !IsScriptSlot(w.Slot)))
                slots.Add(write.Slot);
        foreach (DdlObservation obs in observations.Where(o => o.Expect is null && !IsScriptSlot(o.Slot)))
            slots.Add(obs.Slot);

        ILookup<string, DdlObservation> bySlot = observations.ToLookup(o => o.Slot);
        foreach (string slot in slots.Where(s => !DdlTemplate.IsChainSlot(s)).OrderBy(s => s, StringComparer.Ordinal))
            CheckRegister(slot, txns, bySlot[slot].Where(o => o.Expect is null).ToList(), byId, end is not null, result);

        HashSet<string> chains = new(StringComparer.Ordinal);
        foreach (DdlTxnRecord txn in txns.Where(t => t.ChainKey is not null))
            chains.Add(txn.ChainKey!);
        foreach (DdlObservation obs in observations.Where(o => DdlTemplate.IsChainSlot(o.Slot)))
            chains.Add(obs.Slot);
        foreach (string chain in chains.OrderBy(s => s, StringComparer.Ordinal))
            CheckChain(chain, txns.Where(t => t.ChainKey == chain).ToList(), bySlot[chain].ToList(), byId, end is not null, spec, result);

        CheckLockOverlap(txns, result);
        CheckConstraints(txns, records.OfType<DdlWriteAttempt>().ToList(), kills, result);
        CheckKills(txns, kills, result);
        CheckFlips(flips, observations, result);
        CheckAutocommit(records.OfType<DdlAutoRecord>().ToList(), observations, end is not null, result);
        CheckBranches(records.OfType<DdlBranchRecord>().ToList(), result);
        CheckRefusals(txns, result);
        CheckStall(txns, flips, header, spec, result);

        result.EndStateRead = end is not null;
        if (end is null)
            result.Violation("end-state", "", "the end state was not read: the run ended before the cluster could be read back");
        else
            foreach (string failure in end.Failures)
                result.Violation("end-state", "", failure);

        Coverage(spec, result);
        return result;
    }

    /// <summary>Slots that are not registers: the flips' and the autocommit client's (checked against their scripts), and
    /// the staged constraints' (checked through the writers' rows).</summary>
    private static bool IsScriptSlot(string slot) => slot.StartsWith("fl:", StringComparison.Ordinal)
                                                     || slot.StartsWith("ac:", StringComparison.Ordinal)
                                                     || slot.StartsWith("cw:", StringComparison.Ordinal);

    internal static string T(double ms) => $"t={ms / 1000.0:0.000}s";

    internal static string T(double? ms) => ms is double v ? T(v) : "t=?";

    private static string Describe(DdlTxnRecord txn) =>
        $"m{txn.Id} ({txn.Template}{(txn.Variant.Length > 0 ? $", {txn.Variant}" : "")}, on {txn.Node}, {txn.End}" +
        (txn.Code.Length > 0 ? $" {txn.Code}" : "") +
        (txn.EndInv is double inv ? $", COMMIT sent {T(inv)}" : "") +
        (txn.Committed && txn.EndOk is double ok ? $" answered {T(ok)}" : "") + ")";

    private static string Describe(DdlObservation obs) =>
        $"{obs.Probe} on {obs.Node}{(obs.Branch is not null ? $" in branch {obs.Branch}" : "")} [{T(obs.Inv)}, {T(obs.Ok)}]";

    private static void Stats(List<DdlTxnRecord> txns, DdlCheckResult result)
    {
        foreach (IGrouping<string, DdlTxnRecord> group in txns.GroupBy(t => t.Template))
        {
            DdlTemplateStats stats = new()
            {
                Migrations = group.Count(),
                Committed = group.Count(t => t.Committed),
                Aborted = group.Count(t => t.Aborted),
                Unknown = group.Count(t => t.Unknown),
                Retries = group.Count(t => t.Attempt > 1),
            };

            List<double> commits = group.Where(t => t.Committed && t.EndOk is not null && t.EndInv is not null)
                .Select(t => t.EndOk!.Value - t.EndInv!.Value).OrderBy(v => v).ToList();
            if (commits.Count > 0)
            {
                stats.CommitP50Ms = Math.Round(commits[commits.Count / 2], 1);
                stats.CommitMaxMs = Math.Round(commits[^1], 1);
            }

            foreach (DdlTxnRecord txn in group.Where(t => t.Code.Length > 0))
                stats.Codes[txn.Code] = stats.Codes.GetValueOrDefault(txn.Code) + 1;

            result.Templates[group.Key] = stats;
        }

        result.BaseMoved = txns.Count(t => t.Code == "CADB0502" || t.Statements.Any(s => s.Code == "CADB0502"));
        result.UnknownCommits = txns.Count(t => t.Unknown);

        List<DdlTxnRecord> waited = txns.Where(t => t.FirstDdlInv is not null && t.FirstDdlOk is not null && t.Template != "shared_index").ToList();
        if (waited.Count > 0)
            result.LongestLockWaitSeconds = Math.Round(waited.Max(t => t.FirstDdlOk!.Value - t.FirstDdlInv!.Value) / 1000.0, 1);

        List<DdlTxnRecord> holders = txns.Where(t => t.Committed && t.HasDelta && t.FirstDdlInv is not null).ToList();
        result.OvertakenLockWaits = waited.Count(w => holders.Any(c => c.Id != w.Id && c.FirstDdlInv > w.FirstDdlInv && c.EndOk < w.FirstDdlOk));
    }

    private static void CountObservations(List<DdlObservation> observations, DdlCheckResult result)
    {
        foreach (DdlObservation obs in observations)
        {
            if (obs.Final)
                result.FinalObservations++;
            else if (obs.Branch is not null)
                result.BranchObservations++;
            else if (obs.IsObservation)
            {
                result.Observations++;
                if ((obs.Kind == "absent" && obs.AbsentFenced) || (obs.Kind != "absent" && obs.OpensTable))
                    result.FencedObservations++;
            }
            else
                result.ErrorObservations++;
        }
    }

    /// <summary>A version of a register slot: the setup's, or a migration's that was not rolled back.</summary>
    private sealed class Version
    {
        public int Index { get; init; }

        public DdlTxnRecord? Txn { get; init; }

        public DdlValue Value { get; init; } = new(false);

        public double CommitInv { get; init; }

        /// <summary>When the COMMIT was answered ok; +∞ for a migration whose COMMIT nobody answered.</summary>
        public double CommitOk { get; init; }

        public bool Committed { get; init; }

        /// <summary>The earliest COMMIT answer of a later committed version: from then on this version is not current.</summary>
        public double SupersededAt { get; set; } = double.PositiveInfinity;

        public string Label => Txn is null ? "the setup's version" : Describe(Txn);
    }

    private static bool Matches(DdlValue value, DdlObservation obs) => obs.Kind switch
    {
        "present" => value.Present && (obs.Tag is null || value.Tag == obs.Tag) && (obs.Extra is null || value.Extra == obs.Extra),
        "absent" => obs.Extra is null ? !value.Present : !value.Present || value.Extra != obs.Extra,
        _ => false,
    };

    private static bool Candidate(Version v, DdlObservation obs) =>
        (v.Txn is null || v.CommitInv < obs.Ok) && !(v.SupersededAt < obs.Inv);

    private static string Saw(DdlObservation obs) =>
        obs.Kind == "absent"
            ? $"nothing{(obs.Extra is not null ? $" at {obs.Extra}" : "")}{(obs.Code.Length > 0 ? $" ({obs.Code})" : "")}"
            : $"{(obs.Tag is long t ? $"m{t}" : "it")}{(obs.Extra is not null ? $" at {obs.Extra}" : "")}";

    private static void CheckRegister(
        string slot, List<DdlTxnRecord> txns, List<DdlObservation> observations, Dictionary<long, DdlTxnRecord> byId, bool endRead,
        DdlCheckResult result)
    {
        List<DdlTxnRecord> writers = txns.Where(t => t.Writes.Any(w => w.Slot == slot && w.VisibleFrom == "commit")).ToList();

        List<Version> versions = [new() { Index = 0, Value = DdlTemplate.InitialValue(slot), CommitInv = double.NegativeInfinity, CommitOk = double.NegativeInfinity, Committed = true }];
        foreach (DdlTxnRecord txn in writers.Where(t => !t.Aborted && t.EndInv is not null).OrderBy(t => t.EndInv))
            versions.Add(new Version
            {
                Index = versions.Count,
                Txn = txn,
                Value = txn.Writes.Last(w => w.Slot == slot).Value,
                CommitInv = txn.EndInv!.Value,
                CommitOk = txn.Committed && txn.EndOk is double ok ? ok : double.PositiveInfinity,
                Committed = txn.Committed,
            });

        double supersededAt = double.PositiveInfinity;
        for (int i = versions.Count - 1; i >= 0; i--)
        {
            versions[i].SupersededAt = supersededAt;
            if (versions[i].Committed && versions[i].Txn is not null)
                supersededAt = Math.Min(supersededAt, versions[i].CommitOk);
        }

        List<(DdlObservation Obs, int Min, int Max)> live = [];

        foreach (DdlObservation obs in observations.Where(o => !o.Final))
        {
            string cls(string c) => obs.Branch is not null ? "branch" : c;
            string prefix = obs.Branch is not null ? "branch: " : "";

            if (obs.Kind == "partial")
            {
                result.Violation(cls("fractured-read"), slot, $"{prefix}{slot}: {Describe(obs)} saw part of a migration: {obs.Detail}");
                continue;
            }

            if (obs.Kind is not ("present" or "absent"))
                continue;

            if (obs.Branch is null)
                CountInWindow(versions, obs, result);

            int min = int.MaxValue, max = -1;
            foreach (Version v in versions)
            {
                if (!Candidate(v, obs) || !Matches(v.Value, obs))
                    continue;
                min = Math.Min(min, v.Index);
                max = Math.Max(max, v.Index);
            }

            if (max < 0)
            {
                (string c, string why) = Classify(slot, obs, versions, writers, byId);
                result.Violation(cls(c), slot, $"{prefix}{slot}: {Describe(obs)} saw {Saw(obs)}: {why}");
                continue;
            }

            if (obs.Branch is null)
                live.Add((obs, min, max));
        }

        CheckMonotonic(slot, live, versions, result);

        List<DdlObservation> finals = observations.Where(o => o.Final).ToList();
        if (finals.Count == 0)
        {
            if (endRead && writers.Count > 0)
                result.Violation("end-state", slot, $"{slot}: no node could be read at the end");
            return;
        }

        int lastCommitted = versions.Where(v => v.Committed).Max(v => v.Index);
        foreach (DdlObservation obs in finals)
        {
            if (obs.Kind == "partial")
            {
                result.Violation("end-state", slot, $"{slot}: at the end {obs.Node} shows part of a migration: {obs.Detail}");
                continue;
            }

            if (obs.Kind is not ("present" or "absent"))
            {
                result.Violation("end-state", slot, $"{slot}: at the end {obs.Node} could not be read: {obs.Code} {obs.Detail}".TrimEnd());
                continue;
            }

            if (!versions.Any(v => v.Index >= lastCommitted && Matches(v.Value, obs)))
                result.Violation("end-state", slot,
                    $"{slot}: at the end {obs.Node} shows {Saw(obs)}, but the last committed version is {versions[lastCommitted].Label}, holding {versions[lastCommitted].Value}");
        }

        foreach (IGrouping<string, DdlObservation> byProbe in finals.Where(o => o.Kind is "present" or "absent").GroupBy(o => o.Probe))
            if (byProbe.Select(o => $"{o.Kind}|{o.Tag}|{o.Extra}").Distinct().Count() > 1)
                result.Violation("end-state", slot,
                    $"{slot}: the nodes disagree at the end ({byProbe.Key}): {string.Join("; ", byProbe.Select(o => $"{o.Node}: {Saw(o)}"))}");
    }

    private static void CountInWindow(List<Version> versions, DdlObservation obs, DdlCheckResult result)
    {
        foreach (Version v in versions)
        {
            if (v.Txn is null || !v.Committed)
                continue;
            if (v.CommitInv < obs.Ok && v.CommitOk > obs.Inv)
            {
                result.InWindowObservations++;
                return;
            }
        }
    }

    private static (string Class, string Why) Classify(
        string slot, DdlObservation obs, List<Version> versions, List<DdlTxnRecord> writers, Dictionary<long, DdlTxnRecord> byId)
    {
        if (obs.Kind == "present" && obs.Tag is long tag && tag != 0)
        {
            if (byId.TryGetValue(tag, out DdlTxnRecord? txn) && txn.Aborted && writers.Contains(txn))
                return ("dirty-read", $"{Describe(txn)} never committed");

            Version? v = versions.FirstOrDefault(x => x.Txn?.Id == tag);
            if (v is not null)
            {
                if (v.CommitInv >= obs.Ok)
                    return ("early-read", $"the read ended before {v.Label} sent its COMMIT");
                Version? next = versions.FirstOrDefault(x => x.Index > v.Index && x.Committed && x.CommitOk <= v.SupersededAt);
                return ("stale-read", $"{v.Label} had been replaced by {next?.Label ?? "a later commit"} before the read began");
            }

            return ("impossible-read", "no migration of this slot wrote it");
        }

        List<Version> matching = versions.Where(v => Matches(v.Value, obs)).ToList();
        if (matching.Count > 0 && matching.All(v => v.SupersededAt >= obs.Inv && v.CommitInv >= obs.Ok))
            return ("early-read", $"only {matching[0].Label} holds it, and its COMMIT was not sent before the read ended");
        if (matching.Count > 0)
        {
            Version newest = versions.Where(v => v.Committed && v.CommitOk < obs.Inv).OrderBy(v => v.Index).Last();
            return ("stale-read", $"{newest.Label} committed {newest.Value} before the read began");
        }

        DdlTxnRecord? dirty = writers.FirstOrDefault(t => t.Aborted && Matches(t.Writes.Last(w => w.Slot == slot).Value, obs));
        if (dirty is not null)
            return ("dirty-read", $"only {Describe(dirty)}, which never committed, held it");

        return ("impossible-read", "no version of this slot ever held it");
    }

    /// <summary>A read must not show a version older than one a read that ended before it began showed.</summary>
    private static void CheckMonotonic(string slot, List<(DdlObservation Obs, int Min, int Max)> live, List<Version> versions, DdlCheckResult result)
    {
        if (live.Count < 2)
            return;

        List<(DdlObservation Obs, int Min, int Max)> byEnd = live.OrderBy(e => e.Obs.Ok).ToList();
        double[] ends = byEnd.Select(e => e.Obs.Ok).ToArray();
        int[] best = new int[byEnd.Count];
        for (int i = 0; i < byEnd.Count; i++)
            best[i] = i == 0 || byEnd[i].Min > byEnd[best[i - 1]].Min ? i : best[i - 1];

        foreach ((DdlObservation obs, int _, int max) in live)
        {
            int before = UpperBound(ends, obs.Inv) - 1;
            if (before < 0)
                continue;

            (DdlObservation earlier, int floor, int _) = byEnd[best[before]];
            if (max >= floor)
                continue;

            bool fenced = obs.Kind == "absent" ? obs.AbsentFenced : obs.OpensTable;
            string message = $"{slot}: {Describe(obs)} saw {Saw(obs)}, older than what {Describe(earlier)} saw before it began " +
                             $"({Saw(earlier)}, {versions[floor].Label})";
            if (fenced)
                result.Violation("non-monotonic", slot, message);
            else
                result.Finding("non-monotonic-unfenced", slot, message + "; the probe reads no table the migration changed, so nothing fenced it");
        }
    }

    /// <summary>The index of the first element greater than or equal to <paramref name="value"/>.</summary>
    private static int UpperBound(double[] sorted, double value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (sorted[mid] < value)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }

    private static void CheckChain(
        string chain, List<DdlTxnRecord> writers, List<DdlObservation> observations, Dictionary<long, DdlTxnRecord> byId, bool endRead,
        DdlSpec spec, DdlCheckResult result)
    {
        bool pinless = chain.StartsWith("cu:", StringComparison.Ordinal);
        void Report(string cls, string message)
        {
            if (pinless && PinClasses.Contains(cls))
                result.Finding("view-pin", chain, $"{cls}: {message}");
            else
                result.Violation(cls, chain, message);
        }

        List<DdlObservation> finals = observations.Where(o => o.Final && o.Kind is "list" or "absent").ToList();
        List<long>? final = null;
        if (observations.Any(o => o.Final && o.Kind is not ("list" or "absent")))
            Report("end-state", $"{chain}: at the end a node could not be read: " +
                                string.Join("; ", observations.Where(o => o.Final && o.Kind is not ("list" or "absent")).Select(o => $"{o.Node}: {o.Code} {o.Detail}")));

        if (finals.Count > 0)
        {
            if (finals.Select(o => o.Kind == "list" ? string.Join(",", o.List!) : "absent").Distinct().Count() > 1)
                Report("end-state", $"{chain}: the nodes disagree at the end: {string.Join("; ", finals.Select(o => $"{o.Node}: {(o.Kind == "list" ? $"[{string.Join(",", o.List!)}]" : "absent")}"))}");

            DdlObservation first = finals[0];
            if (first.Kind == "list")
                final = first.List!;
            else if (DdlTemplate.ChainExistsInitially(chain))
                Report("end-state", $"{chain}: the chain is missing at the end");

            foreach (DdlObservation obs in finals.Where(o => o.Kind == "list" && o.Count is long n && n != o.List!.Count))
                Report("fractured-read", $"{chain}: at the end {obs.Node} shows {obs.List!.Count} entries over {obs.Count} rows");
        }
        else if (endRead && writers.Count > 0)
        {
            Report("end-state", $"{chain}: no node could be read at the end");
        }

        Dictionary<long, int> position = [];
        if (final is not null)
        {
            for (int i = 0; i < final.Count; i++)
            {
                long id = final[i];
                if (!position.TryAdd(id, i))
                {
                    Report("non-serial-schema", $"{chain}: m{id} appears twice in the final chain [{string.Join(",", final)}]");
                    continue;
                }

                if (!byId.TryGetValue(id, out DdlTxnRecord? txn) || txn.ChainKey != chain)
                {
                    Report("impossible-read", $"{chain}: the final chain holds m{id}, which no migration of this chain wrote");
                    continue;
                }

                if (txn.Aborted)
                {
                    Report("dirty-read", $"{chain}: the final chain holds {Describe(txn)}, which never committed");
                    continue;
                }

                // The read must be the chain as the commits before it left it. A stale read whose entry still lands
                // (a column is added, nothing is replaced) loses nothing, but no serial order explains it.
                List<long> prefix = final.Take(i).ToList();
                if (txn.ChainRead is not null && !txn.ChainRead.SequenceEqual(prefix))
                {
                    List<long> missed = prefix.Except(txn.ChainRead).ToList();
                    Report("non-serial-schema",
                        $"{chain}: {Describe(txn)} read [{string.Join(",", txn.ChainRead)}] but follows [{string.Join(",", prefix)}] in the final chain: " +
                        $"it did not see {string.Join(", ", missed.Select(m => byId.TryGetValue(m, out DdlTxnRecord? t) ? Describe(t) : $"m{m}"))}, " +
                        "which committed before it");
                }
            }

            foreach (DdlTxnRecord txn in writers.Where(t => t.Committed && !position.ContainsKey(t.Id)))
                Report("lost-schema-update", $"{chain}: {Describe(txn)} committed, read [{string.Join(",", txn.ChainRead ?? [])}], and is missing from the final chain [{string.Join(",", final)}]");

            List<DdlTxnRecord> ordered = writers.Where(t => position.ContainsKey(t.Id)).ToList();
            foreach (DdlTxnRecord a in ordered.Where(t => t.Committed && t.EndOk is not null))
                foreach (DdlTxnRecord b in ordered.Where(t => t.Begin > a.EndOk && position[t.Id] < position[a.Id]))
                    Report("non-serial-schema", $"{chain}: {Describe(b)} began after {Describe(a)} committed, yet comes before it in the final chain");
        }

        List<(double Ok, double EndOk, int Pos)> required = writers
            .Where(t => t.Committed && t.EndOk is not null && position.ContainsKey(t.Id))
            .Select(t => (t.EndOk!.Value, t.EndOk!.Value, position[t.Id])).OrderBy(x => x.Item1).ToList();
        DdlTxnRecord? creator = final is { Count: > 0 } && !DdlTemplate.ChainExistsInitially(chain) && byId.TryGetValue(final[0], out DdlTxnRecord? c) ? c : null;

        List<DdlObservation> lists = [];
        foreach (DdlObservation obs in observations.Where(o => !o.Final && o.Kind is "list" or "absent"))
        {
            string cls(string k) => obs.Branch is not null ? "branch" : k;
            string prefix = obs.Branch is not null ? "branch: " : "";

            if (obs.Kind == "absent")
            {
                if (DdlTemplate.ChainExistsInitially(chain))
                    Report(cls("impossible-read"), $"{prefix}{chain}: {Describe(obs)} found no chain ({obs.Code}); this chain exists from the setup on");
                else if (creator is { Committed: true, EndOk: double created } && obs.Inv > created)
                    Report(cls("stale-read"), $"{prefix}{chain}: {Describe(obs)} found no chain ({obs.Code}), but {Describe(creator)} created it before the read began");
                continue;
            }

            List<long> list = obs.List!;
            if (obs.Count is long n && n != list.Count)
                Report(cls("fractured-read"), $"{prefix}{chain}: {Describe(obs)} saw {list.Count} entries [{string.Join(",", list)}] next to {n} rows");

            foreach (long id in list)
            {
                if (!byId.TryGetValue(id, out DdlTxnRecord? txn) || txn.ChainKey != chain)
                    Report(cls("impossible-read"), $"{prefix}{chain}: {Describe(obs)} saw m{id}, which no migration of this chain wrote");
                else if (txn.Aborted)
                    Report(cls("dirty-read"), $"{prefix}{chain}: {Describe(obs)} saw {Describe(txn)}, which never committed");
                else if (txn.EndInv is double sent && obs.Ok < sent)
                    Report(cls("early-read"), $"{prefix}{chain}: {Describe(obs)} saw {Describe(txn)} before its COMMIT was sent");
            }

            if (final is not null && !(list.Count <= final.Count && list.SequenceEqual(final.Take(list.Count))))
                Report(cls("chain-divergence"), $"{prefix}{chain}: {Describe(obs)} saw [{string.Join(",", list)}], which is not a prefix of the final chain [{string.Join(",", final)}]");

            int need = 0;
            foreach ((double ok, double _, int pos) in required)
                if (ok < obs.Inv)
                    need = Math.Max(need, pos + 1);
            if (list.Count < need && final is not null)
                Report(cls("stale-read"), $"{prefix}{chain}: {Describe(obs)} saw {list.Count} entries, but {Describe(byId[final[need - 1]])} had committed entry {need} before the read began");

            if (obs.Branch is null)
            {
                lists.Add(obs);
                if (writers.Any(t => t.Committed && t.EndInv < obs.Ok && t.EndOk > obs.Inv))
                    result.InWindowObservations++;
            }
        }

        if (lists.Count < 2)
            return;

        // A chain held in a table's columns is read through that table, which every append changes: going back is a
        // violation. A chain held in a view is read through the view, which no change set fences, next to a count of
        // the rows table, which every append changes: the count going back is a violation, the list a finding.
        MonotonicLength(chain, lists, o => o.List!.Count, "entries", fenced: lists.All(o => o.Count is null), Report, result);
        MonotonicLength(chain, lists.Where(o => o.Count is not null).ToList(), o => o.Count!.Value, "rows", fenced: true, Report, result);
    }

    private static void MonotonicLength(
        string chain, List<DdlObservation> lists, Func<DdlObservation, long> length, string unit, bool fenced, Action<string, string> report,
        DdlCheckResult result)
    {
        if (lists.Count < 2)
            return;

        List<DdlObservation> byEnd = lists.OrderBy(o => o.Ok).ToList();
        double[] ends = byEnd.Select(o => o.Ok).ToArray();
        int[] best = new int[byEnd.Count];
        for (int i = 0; i < byEnd.Count; i++)
            best[i] = i == 0 || length(byEnd[i]) > length(byEnd[best[i - 1]]) ? i : best[i - 1];

        foreach (DdlObservation obs in lists)
        {
            int before = UpperBound(ends, obs.Inv) - 1;
            if (before < 0)
                continue;
            DdlObservation earlier = byEnd[best[before]];
            if (length(obs) >= length(earlier))
                continue;

            string message = $"{chain}: {Describe(obs)} saw {length(obs)} {unit} after {Describe(earlier)} had seen {length(earlier)}";
            if (fenced)
                report("non-monotonic", message);
            else
                result.Finding("non-monotonic-unfenced", chain, message + "; the list comes from a view, which no change set fences");
        }
    }

    /// <summary>Two committed DDL transactions of one database must not have held the DDL lock at once: the second's first
    /// schema statement would have waited, or its COMMIT would have been refused because the schema moved under it.</summary>
    private static void CheckLockOverlap(List<DdlTxnRecord> txns, DdlCheckResult result)
    {
        List<DdlTxnRecord> held = txns
            .Where(t => t.Committed && t.HasDelta && t.FirstDdlInv is not null && t.FirstDdlOk is not null && t.EndInv is not null)
            .OrderBy(t => t.FirstDdlOk).ToList();

        foreach (DdlTxnRecord b in held)
        {
            foreach (DdlTxnRecord a in held)
            {
                if (a.FirstDdlOk >= b.FirstDdlInv)
                    break;
                if (a.Id != b.Id && a.EndInv > b.FirstDdlOk)
                    result.Violation("ddl-lock-overlap", $"{a.Template}/{b.Template}",
                        $"{Describe(b)} took the DDL lock [{T(b.FirstDdlInv)}, {T(b.FirstDdlOk)}] while {Describe(a)} held it " +
                        $"[{T(a.FirstDdlOk)}, {T(a.EndInv)}], and both committed");
            }
        }
    }

    /// <summary>One staged constraint: when it may have been in force, and when it certainly was.</summary>
    private sealed record Staged(DdlTxnRecord Txn, double PossibleFrom, double PossibleUntil, double CertainFrom, double CertainUntil);

    private static void CheckConstraints(List<DdlTxnRecord> txns, List<DdlWriteAttempt> writes, List<DdlKillRecord> kills, DdlCheckResult result)
    {
        result.Writes = writes.Count;
        result.WritesRefusedByConstraint = writes.Count(w => w.Answered && !w.Accepted && ConstraintAddCodes.Contains(w.Code));

        foreach (string kind in SharedConstraintTemplate.Kinds)
        {
            string slot = $"cw:{kind}";
            string code = SharedConstraintTemplate.RefusalCode(kind);
            List<DdlTxnRecord> adds = txns.Where(t => t.Writes.Any(w => w.Slot == slot && w.VisibleFrom == "statement")).OrderBy(t => t.Begin).ToList();
            List<DdlTxnRecord> drops = txns.Where(t => !t.Aborted && t.Writes.Any(w => w.Slot == slot && w.VisibleFrom == "commit")).OrderBy(t => t.EndInv).ToList();

            List<Staged> staged = [];
            foreach (DdlTxnRecord add in adds)
            {
                DdlWrite write = add.Writes.First(w => w.Slot == slot);
                if (write.StageInv is not double stageInv)
                    continue;

                double possibleUntil, certainUntil;
                if (add.Aborted)
                {
                    // A killed or abandoned transaction ended at a moment its client did not see.
                    bool killed = add.Code is "CADB0565" or "abandoned";
                    possibleUntil = add.EndOk is double endOk && !killed ? endOk : double.PositiveInfinity;
                    double? killedAt = kills.Where(k => k.Killed && k.TxnId.EndsWith("-t" + add.TxnId, StringComparison.Ordinal)).Select(k => (double?)k.Inv).FirstOrDefault();
                    certainUntil = killed
                        ? killedAt ?? double.NegativeInfinity
                        : add.EndInv ?? add.Statements.LastOrDefault(s => s.Code.Length > 0)?.Inv ?? add.EndOk ?? double.NegativeInfinity;

                    // A transaction whose lock lapsed (its node stopped longer than the lease) is open while another holds
                    // the lock, and the next holder removes its staged elements right after it takes the lock (the spec's
                    // "A transaction that lost the DDL lock"). Another transaction's first schema statement answered while
                    // this one was open is that holder; the constraint is certain only until that statement was sent.
                    double stagedAt = write.StageOk ?? stageInv;
                    double lost = txns
                        .Where(t => t.Id != add.Id && t.FirstDdlOk is double took && took > stagedAt && took < certainUntil)
                        .Select(t => Math.Max(t.FirstDdlInv ?? t.FirstDdlOk!.Value, stagedAt))
                        .DefaultIfEmpty(double.PositiveInfinity)
                        .Min();
                    certainUntil = Math.Min(certainUntil, lost);
                }
                else
                {
                    DdlTxnRecord? drop = drops.FirstOrDefault(d => d.EndInv > (add.EndInv ?? stageInv));
                    possibleUntil = drop is { Committed: true, EndOk: double dropped } ? dropped : double.PositiveInfinity;
                    certainUntil = add.Unknown ? add.EndInv ?? stageInv : drop?.EndInv ?? double.PositiveInfinity;
                }

                staged.Add(new Staged(add, stageInv, possibleUntil, write.StageOk ?? double.PositiveInfinity, certainUntil));
            }

            foreach (DdlWriteAttempt w in writes.Where(w => w.Breaks == kind && w.Answered && w.Ok is not null))
            {
                double end = w.Ok!.Value;
                if (w.Accepted)
                {
                    Staged? certain = staged.FirstOrDefault(s => s.CertainFrom < w.Inv && s.CertainUntil > end);
                    if (certain is not null)
                        result.Violation("constraint-window", slot,
                            $"{slot}: {w.Writer} on {w.Node} [{T(w.Inv)}, {T(end)}] wrote a row that breaks it, and it was accepted while " +
                            $"{Describe(certain.Txn)} held the constraint in force [{T(certain.CertainFrom)}, {T(certain.CertainUntil)}]");
                }
                else if (w.Code == code && !staged.Any(s => s.PossibleFrom < end && s.PossibleUntil > w.Inv))
                {
                    Staged? last = staged.Where(s => s.PossibleUntil <= w.Inv).OrderBy(s => s.PossibleUntil).LastOrDefault();
                    result.Violation("constraint-window", slot,
                        $"{slot}: {w.Writer} on {w.Node} [{T(w.Inv)}, {T(end)}] was refused {w.Code} ({w.Detail}) while no transaction had the constraint staged or committed" +
                        (last is not null ? $"; the last to stage it was {Describe(last.Txn)}, which ended {(w.Inv - last.PossibleUntil) / 1000.0:0.00} s before the write" : ""));
                }
            }
        }

        foreach (DdlWriteAttempt w in writes.Where(w => w.Breaks == "none" && w.Answered && !w.Accepted && ConstraintAddCodes.Contains(w.Code)))
            result.Violation("constraint-window", "cw", $"cw: {w.Writer} on {w.Node} [{T(w.Inv)}, {T(w.Ok)}] wrote a valid row and was refused {w.Code}: {w.Detail}");
    }

    private static void CheckKills(List<DdlTxnRecord> txns, List<DdlKillRecord> kills, DdlCheckResult result)
    {
        result.KillAttempts = kills.Count;
        result.Kills = kills.Count(k => k.Killed);
        result.KillMisses = kills.Sum(k => k.Missed.Count);

        List<double> commits = txns.Where(t => t.Committed && t.EndOk is not null).Select(t => t.EndOk!.Value).OrderBy(v => v).ToList();
        List<double> gaps = kills.Where(k => k.Killed && k.Ok is not null)
            .Select(k => commits.FirstOrDefault(c => c > k.Ok!.Value, double.NaN) - k.Ok!.Value)
            .Where(g => !double.IsNaN(g)).OrderBy(g => g).ToList();
        if (gaps.Count > 0)
        {
            result.KillToCommitMedianSeconds = Math.Round(gaps[gaps.Count / 2] / 1000.0, 2);
            result.KillToCommitMaxSeconds = Math.Round(gaps[^1] / 1000.0, 2);
        }

        foreach (DdlKillRecord kill in kills.Where(k => k.Killed))
        {
            DdlTxnRecord? txn = txns.FirstOrDefault(t => t.TxnId.Length > 0 && kill.TxnId.EndsWith("-t" + t.TxnId, StringComparison.Ordinal));
            if (txn is { Committed: true })
                result.Violation("kill", txn.Template,
                    $"KILL TRANSACTION '{kill.TxnId}' from {kill.FromNode} answered ok at {T(kill.Ok)}, yet {Describe(txn)} committed");
        }
    }

    private static void CheckFlips(List<DdlFlipRecord> flips, List<DdlObservation> observations, DdlCheckResult result)
    {
        result.Flips = flips.Count;
        foreach (DdlObservation obs in observations.Where(o => o.Expect is "present" or "absent"))
        {
            if (!obs.IsObservation)
            {
                result.Finding("unexpected-refusal", obs.Slot, $"{obs.Slot}: {Describe(obs)} could not read it: {obs.Code} {obs.Detail}".TrimEnd());
                continue;
            }

            if (obs.Kind != obs.Expect)
                result.Violation("flip", obs.Slot, $"{obs.Slot}: {Describe(obs)} saw it {obs.Kind}{(obs.Detail.Length > 0 ? $" ({obs.Detail})" : "")}; {obs.Probe} must be {obs.Expect}");
        }

        foreach (DdlFlipRecord flip in flips)
        {
            foreach (DdlFlipStep step in flip.Steps.Where(s => !s.Passed))
                result.Finding("unexpected-refusal", $"fl:{flip.Index}",
                    $"setting flip {flip.Index}: step '{step.Name}' on {step.Node} at {T(step.Inv)}: {(step.Answered ? $"{step.Code} {step.Detail}" : $"no answer: {step.Detail}")}");

            // Without an answer to the straddling COMMIT, both of its tables must at least agree on each node.
            if (flip.StraddleEnd != "unknown")
                continue;
            foreach (IGrouping<string, DdlObservation> node in observations.Where(o => o.Final && o.Slot.StartsWith($"fl:{flip.Index}:", StringComparison.Ordinal)
                                                                                         && (o.Slot.EndsWith(":a", StringComparison.Ordinal) || o.Slot.EndsWith(":b", StringComparison.Ordinal)))
                         .GroupBy(o => o.Node))
                if (node.Select(o => o.Kind).Distinct().Count() > 1)
                    result.Violation("flip", $"fl:{flip.Index}", $"setting flip {flip.Index}: on {node.Key} one table of the straddling transaction is there and the other is not");
        }
    }

    private static void CheckAutocommit(List<DdlAutoRecord> autos, List<DdlObservation> observations, bool endRead, DdlCheckResult result)
    {
        result.Autocommit = autos.Count;
        foreach (DdlAutoRecord auto in autos.Where(a => a.Ok is not null && a.Code.Length > 0
                                                        && a.Code is not ("CADB0502" or "CADB0504" or "CADB0400" or "CADB0011" or "CADB0013" or "CADB0405")))
            result.Finding("autocommit", auto.Object, $"autocommit {auto.Object} on {auto.Node} at {T(auto.Inv)} refused {auto.Code}: {auto.Detail} — {auto.Sql}");

        if (!endRead)
            return;

        ILookup<string, DdlObservation> finals = observations.Where(o => o.Final && o.Slot.StartsWith("ac:", StringComparison.Ordinal)).ToLookup(o => o.Slot);
        foreach (IGrouping<string, DdlAutoRecord> ops in autos.GroupBy(a => a.Object))
        {
            string? expect = ExpectedAutocommit(ops.OrderBy(a => a.Inv).ToList());
            if (expect is null)
                continue;
            foreach (DdlObservation obs in finals[$"ac:{ops.Key}"])
            {
                if (!obs.IsObservation)
                    result.Violation("end-state", ops.Key, $"autocommit {ops.Key}: {obs.Node} could not be read at the end: {obs.Code} {obs.Detail}".TrimEnd());
                else if (obs.Kind != expect)
                    result.Violation("end-state", ops.Key,
                        $"autocommit {ops.Key}: {obs.Node} shows it {obs.Kind}{(obs.Detail.Length > 0 ? $" ({obs.Detail})" : "")} at the end; its last answered statement left it {expect}");
            }
        }
    }

    /// <summary>What the autocommit statements on one object left: the last one answered ok decides, unless a later one
    /// was not answered; null when nothing decides.</summary>
    public static string? ExpectedAutocommit(IReadOnlyList<DdlAutoRecord> ops)
    {
        int last = -1;
        for (int i = 0; i < ops.Count; i++)
            if (ops[i].Ok is not null && ops[i].Code.Length == 0)
                last = i;

        if (ops.Skip(last + 1).Any(o => o.Ok is null))
            return null;
        if (last < 0)
            return "absent";
        return ops[last].Creates ? "present" : "absent";
    }

    private static void CheckBranches(List<DdlBranchRecord> branches, DdlCheckResult result)
    {
        result.Branches = branches.Count;
        result.BranchesCreated = branches.Count(b => b.Created);
        // A branch waits for a committing transaction (CADB0504), and is refused while a staged index is WriteOnly
        // (CADB0400, "wait for the schema change to reach Public"): both are documented answers.
        foreach (DdlBranchRecord branch in branches.Where(b => !b.Created && b.Ok is not null && b.Code is not ("CADB0504" or "CADB0502" or "CADB0400")))
            result.Finding("unexpected-refusal", branch.Name, $"CREATE DATABASE {branch.Name} BRANCH FROM on {branch.Node} at {T(branch.Inv)} refused {branch.Code}: {branch.Detail}");
    }

    private static void CheckRefusals(List<DdlTxnRecord> txns, DdlCheckResult result)
    {
        foreach (IGrouping<(string Template, string Code), DdlTxnRecord> group in txns
                     .Where(t => !ExpectedCodes.Contains(t.Code) && !(t.Template == "shared_constraint" && ConstraintAddCodes.Contains(t.Code)))
                     .GroupBy(t => (t.Template, t.Code)))
        {
            DdlTxnRecord first = group.First();
            result.Finding("unexpected-refusal", group.Key.Template,
                $"{group.Key.Template}: {group.Count()} migration(s) ended {group.Key.Code}; first {Describe(first)}: {first.Detail}");
        }
    }

    /// <summary>The longest time no DDL transaction committed while the migrators ran (a setting flip pauses them).</summary>
    private static void CheckStall(List<DdlTxnRecord> txns, List<DdlFlipRecord> flips, DdlHeaderRecord? header, DdlSpec spec, DdlCheckResult result)
    {
        if (header is null || header.MigratorsStop <= header.MigratorsStart)
            return;

        List<double> marks = [header.MigratorsStart, header.MigratorsStop];
        marks.AddRange(txns.Where(t => t.Committed && t.EndOk is double ok && ok >= header.MigratorsStart && ok <= header.MigratorsStop).Select(t => t.EndOk!.Value));
        foreach (DdlFlipRecord flip in flips)
        {
            marks.Add(flip.Start);
            if (flip.End is double flipEnd)
                marks.Add(flipEnd);
        }

        marks.Sort();
        double longest = 0, start = header.MigratorsStart;
        for (int i = 1; i < marks.Count; i++)
        {
            bool paused = flips.Any(f => f.Start <= marks[i - 1] && (f.End ?? double.PositiveInfinity) >= marks[i]);
            if (!paused && marks[i] - marks[i - 1] > longest)
            {
                longest = marks[i] - marks[i - 1];
                start = marks[i - 1];
            }
        }

        result.LongestStallSeconds = Math.Round(longest / 1000.0, 1);
        result.LongestStallStartSeconds = Math.Round(start / 1000.0, 1);
        if (spec.MaxStallSeconds > 0 && longest / 1000.0 > spec.MaxStallSeconds)
            result.Violation("stall", "", $"no DDL transaction committed for {longest / 1000.0:0.0} s from {T(start)} (max_stall_seconds {spec.MaxStallSeconds})");
    }

    private static void Coverage(DdlSpec spec, DdlCheckResult result)
    {
        foreach ((string template, int weight) in spec.Templates.Where(t => t.Value > 0))
        {
            int committed = result.Templates.TryGetValue(template, out DdlTemplateStats? stats) ? stats.Committed : 0;
            if (committed < spec.Require.CommitsPerTemplate)
                result.Vacuous.Add($"{template}: {committed} committed migration(s), {spec.Require.CommitsPerTemplate} required");
        }

        void Need(string what, int have, int need)
        {
            if (have < need)
                result.Vacuous.Add($"{what}: {have.ToString(CultureInfo.InvariantCulture)}, {need} required");
        }

        Need("migrations refused because the schema moved under them (CADB0502)", result.BaseMoved, spec.Require.BaseMoved);
        Need("observations inside a COMMIT window", result.InWindowObservations, spec.Require.InWindowObservations);
        Need("COMMITs without an answer", result.UnknownCommits, spec.Require.UnknownCommits);
        Need("resolver lines in the node logs", result.ResolverLines, spec.Require.ResolverLines);
        Need("transactions killed while they held the DDL lock", result.Kills, spec.Require.Kills);
    }
}
