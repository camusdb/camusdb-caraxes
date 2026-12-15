/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

namespace Caraxes.Core.Editions;

public enum EditionWriteOutcome
{
    Pending,
    Committed,

    /// <summary>The answer says the write did not happen.</summary>
    Refused,

    /// <summary>No answer, or an answer that does not tell. The write can still happen later: a frozen node runs it when
    /// it thaws.</summary>
    Unknown,
}

/// <summary>A write that makes version <see cref="W"/> of row <see cref="Key"/> out of version <see cref="Old"/> (0: the row
/// did not exist). The statement requires the old version in its WHERE, so a write that runs late changes nothing once
/// another one replaced that version.</summary>
public sealed class EditionWrite
{
    public required long W { get; init; }

    public required long Key { get; init; }

    public required long Old { get; init; }

    public bool Delete { get; init; }

    public required double Inv { get; init; }

    public double? Ok { get; set; }

    public EditionWriteOutcome Outcome { get; set; }

    /// <summary>A read returned this version.</summary>
    public bool Seen { get; set; }

    public string Via { get; init; } = "";
}

/// <summary>
/// The versions of every row of a lane. Each row is one chain of versions, because a write names the version it replaces.
/// The ledger checks each row that a read returns as the answer arrives, and at the end it requires every acknowledged
/// write in the chain that leads to the final version.
/// </summary>
public sealed class EditionLedger
{
    private sealed class KeyState
    {
        public bool Seeded;
        public double InsertInv;
        public double? InsertOk;
        public double? FirstDeleteInv;
        public long BumpsAcked;
        public long BumpsUnknown;
        public readonly List<EditionWrite> Writes = [];
    }

    private readonly Lock gate = new();

    private readonly Dictionary<long, EditionWrite> writes = [];

    private readonly Dictionary<long, KeyState> keys = [];

    /// <summary>For each version that an acknowledged write replaced, that write.</summary>
    private readonly Dictionary<long, EditionWrite> successor = [];

    private readonly Action<string, string> violation;

    private long lastW;

    private long lastKey;

    /// <param name="violation">Takes the class and the text of each violation.</param>
    public EditionLedger(int rows, Action<string, string> violation)
    {
        this.violation = violation;
        Rows = rows;
        lastKey = rows;
        lastW = rows;
        for (long id = 1; id <= rows; id++)
        {
            EditionWrite seed = new() { W = id, Key = id, Old = 0, Inv = 0, Ok = 0, Outcome = EditionWriteOutcome.Committed, Via = "seed" };
            writes[id] = seed;
            KeyState key = new() { Seeded = true, InsertOk = 0 };
            key.Writes.Add(seed);
            keys[id] = key;
        }
    }

    /// <summary>The number of rows that exist from the start and that nothing deletes: ids 1 to this.</summary>
    public int Rows { get; }

    public long Committed { get; private set; }

    public long Unknown { get; private set; }

    public long NewKey() => Interlocked.Increment(ref lastKey);

    /// <summary>Records a write before its statement is sent.</summary>
    public EditionWrite Start(long key, long old, double inv, string via, bool delete = false)
    {
        lock (gate)
        {
            EditionWrite write = new() { W = ++lastW, Key = key, Old = old, Delete = delete, Inv = inv, Via = via };
            writes[write.W] = write;
            if (!keys.TryGetValue(key, out KeyState? state))
                keys[key] = state = new KeyState { InsertInv = inv };
            state.Writes.Add(write);
            if (delete)
                state.FirstDeleteInv ??= inv;
            return write;
        }
    }

    public void End(EditionWrite write, EditionWriteOutcome outcome, double ok)
    {
        lock (gate)
        {
            write.Outcome = outcome;
            write.Ok = ok;
            switch (outcome)
            {
                case EditionWriteOutcome.Committed:
                    Committed++;
                    if (write.Old == 0)
                    {
                        keys[write.Key].InsertOk ??= ok;
                    }
                    else if (successor.TryGetValue(write.Old, out EditionWrite? other))
                    {
                        violation("lost-update", $"row {write.Key}: two acknowledged writes replaced version {write.Old}: {Name(other)} and {Name(write)}");
                    }
                    else
                    {
                        successor[write.Old] = write;
                        if (writes[write.Old].Outcome == EditionWriteOutcome.Refused)
                            violation("dirty-read", $"row {write.Key}: {Name(write)} replaced version {write.Old}, which {Name(writes[write.Old])} was refused to write");
                    }

                    break;

                case EditionWriteOutcome.Unknown:
                    Unknown++;
                    break;

                // The row stays, so a later read must find it again, and another delete can pick it.
                case EditionWriteOutcome.Refused when write.Delete:
                    KeyState state = keys[write.Key];
                    if (state.Writes.All(w => !w.Delete || w.Outcome == EditionWriteOutcome.Refused))
                        state.FirstDeleteInv = null;
                    break;

                case EditionWriteOutcome.Refused when write.Seen:
                    violation("dirty-read", $"row {write.Key}: a read returned version {write.W}, and {Name(write)} was then refused");
                    break;
            }
        }
    }

    public void Bump(long key, bool acked)
    {
        lock (gate)
        {
            if (acked)
                keys[key].BumpsAcked++;
            else
                keys[key].BumpsUnknown++;
        }
    }

    private static string Name(EditionWrite write) => $"{(write.Delete ? "delete" : write.Old == 0 ? "insert" : "write")} {write.W} ({write.Via})";

    /// <summary>Checks the version that a read from <paramref name="inv"/> to <paramref name="ok"/> returned for a row.</summary>
    public void Read(long key, long w, double inv, double ok, string via)
    {
        lock (gate)
            ReadLocked(key, w, inv, ok, via);
    }

    private void ReadLocked(long key, long w, double inv, double ok, string via)
    {
        if (!writes.TryGetValue(w, out EditionWrite? write) || write.Delete)
        {
            violation("garbage", $"row {key} has version {w}, which no write made ({via})");
            return;
        }

        if (write.Key != key)
            violation("garbage", $"row {key} has version {w}, which {Name(write)} made for row {write.Key} ({via})");
        write.Seen = true;
        if (write.Outcome == EditionWriteOutcome.Refused)
            violation("dirty-read", $"row {key}: {via} returned version {w}, which {Name(write)} was refused to write");
        if (write.Inv > ok)
            violation("garbage", $"row {key}: {via} returned version {w} before it was written");
        if (successor.TryGetValue(w, out EditionWrite? next) && next.Ok < inv)
            violation("stale-read", $"row {key}: {via} returned version {w} {(inv - next.Ok!.Value) / 1000:0.000} s after {Name(next)} replaced it and answered");
    }

    /// <summary>Whether a read in this time may find no row <paramref name="key"/>.</summary>
    public bool MayBeAbsent(long key, double inv, double ok)
    {
        lock (gate)
            return MayBeAbsentLocked(keys[key], inv, ok);
    }

    private static bool MayBeAbsentLocked(KeyState state, double inv, double ok) =>
        !state.Seeded && (state.InsertOk is not double inserted || inserted > inv || state.FirstDeleteInv <= ok);

    /// <summary>Checks a read of the whole table: each version, each row one time, and every row that must be there.</summary>
    public void ReadAll(IReadOnlyList<(long Key, long W)> rows, double inv, double ok, string via)
    {
        lock (gate)
        {
            HashSet<long> seen = new(rows.Count);
            foreach ((long key, long w) in rows)
            {
                if (!seen.Add(key))
                    violation("duplicate-row", $"row {key} appears two times in {via}");
                ReadLocked(key, w, inv, ok, via);
            }

            int missing = 0;
            string first = "";
            foreach ((long key, KeyState state) in keys)
            {
                if (seen.Contains(key) || MayBeAbsentLocked(state, inv, ok))
                    continue;
                if (missing++ < 5)
                    first += $" {key}";
            }

            if (missing > 0)
                violation("missing-row", $"{missing} row(s) missing from {via}:{first}");
        }
    }

    /// <summary>The least and the greatest number of rows that a read in this time may count.</summary>
    public (long Min, long Max) CountBounds(double inv, double ok)
    {
        lock (gate)
        {
            long min = 0, max = 0;
            foreach (KeyState state in keys.Values)
            {
                if (!MayBeAbsentLocked(state, inv, ok))
                    min++;
                if (state.Seeded || (state.InsertInv <= ok && state.Writes[0].Outcome != EditionWriteOutcome.Refused
                                     && !state.Writes.Any(w => w is { Delete: true, Outcome: EditionWriteOutcome.Committed } && w.Ok < inv)))
                    max++;
            }

            return (min, max);
        }
    }

    /// <summary>A row that an insert added and that no delete was sent for, or null.</summary>
    public long? PickInserted(Random rng)
    {
        lock (gate)
        {
            for (int i = 0; i < 20 && lastKey > Rows; i++)
            {
                long key = rng.NextInt64(Rows + 1, lastKey + 1);
                if (keys.TryGetValue(key, out KeyState? state) && state.InsertOk is not null && state.FirstDeleteInv is null)
                    return key;
            }

            return null;
        }
    }

    /// <summary>
    /// Checks the final table, with no write left in flight: the version of each row ends a chain that holds every
    /// acknowledged write of the row and no refused one, and <c>cnt</c> counts every acknowledged increment.
    /// </summary>
    public void Final(IReadOnlyDictionary<long, (long W, long Cnt)> rows, string via)
    {
        lock (gate)
        {
            foreach ((long key, KeyState state) in keys)
            {
                HashSet<long> chain = [];
                bool present = rows.TryGetValue(key, out (long W, long Cnt) final);
                IEnumerable<EditionWrite> ends = present
                    ? writes.TryGetValue(final.W, out EditionWrite? last) && last.Key == key ? [last] : []
                    : state.Writes.Where(w => w.Delete && w.Outcome != EditionWriteOutcome.Refused);
                foreach (EditionWrite end in ends)
                    for (EditionWrite? at = end; at is not null && chain.Add(at.W); at = at.Old != 0 && writes.TryGetValue(at.Old, out EditionWrite? before) ? before : null)
                        if (at.Outcome == EditionWriteOutcome.Refused)
                            violation("dirty-read", $"row {key}: the chain of its final version holds {Name(at)}, which was refused ({via})");

                List<EditionWrite> lost = state.Writes.Where(w => w.Outcome == EditionWriteOutcome.Committed && !chain.Contains(w.W)).ToList();
                if (lost.Count > 0)
                    violation("lost-write", $"row {key} {(present ? $"ends at version {final.W}" : "is absent")}, and {lost.Count} acknowledged write(s) are not in its history: " +
                                            $"{string.Join(", ", lost.Take(3).Select(Name))} ({via})");

                if (present && (final.Cnt < state.BumpsAcked || final.Cnt > state.BumpsAcked + state.BumpsUnknown))
                    violation("lost-increment", $"row {key} has cnt = {final.Cnt}, with {state.BumpsAcked} acknowledged and {state.BumpsUnknown} undecided increment(s) ({via})");
            }
        }
    }
}
