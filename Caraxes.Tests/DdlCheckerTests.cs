/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Ddl;

namespace Caraxes.Tests;

/// <summary>
/// The DDL checker against made-up histories: one history per anomaly it must find, and the clean histories next to
/// them that it must pass. Times are milliseconds on the driver's clock.
/// </summary>
[TestFixture]
public sealed class DdlCheckerTests
{
    private static DdlSpec Spec(params string[] templates)
    {
        DdlSpec spec = new() { Templates = templates.ToDictionary(t => t, _ => 1) };
        spec.Require.CommitsPerTemplate = 0;
        spec.Require.InWindowObservations = 0;
        return spec;
    }

    private static DdlWrite W(string slot, bool present, long? tag = null, string? extra = null) =>
        new() { Slot = slot, Value = new DdlValue(present, tag, extra) };

    private static DdlTxnRecord Committed(long id, double sent, double answered, params DdlWrite[] writes) => new()
    {
        Id = id, Template = "swap", TxnId = $"{id}.1", Begin = sent - 50, FirstDdlInv = sent - 40, FirstDdlOk = sent - 30,
        EndInv = sent, EndOk = answered, End = "committed", CommitSent = true, Writes = [.. writes],
    };

    private static DdlTxnRecord RolledBack(long id, double sent, double answered, params DdlWrite[] writes) => new()
    {
        Id = id, Template = "swap", TxnId = $"{id}.1", Begin = sent - 50, FirstDdlInv = sent - 40, FirstDdlOk = sent - 30,
        EndInv = sent, EndOk = answered, End = "aborted", Intent = "rollback", Writes = [.. writes],
    };

    private static DdlObservation Obs(string slot, string kind, double inv, double ok, long? tag = null, string node = "camus1",
        bool final = false, bool opens = true, string? extra = null) => new()
    {
        Slot = slot, Probe = "p", Kind = kind, Inv = inv, Ok = ok, Tag = tag, Node = node, Final = final, OpensTable = opens, Extra = extra,
    };

    private static DdlObservation[] Finals(string slot, string kind, long? tag, string? extra = null) =>
        new[] { "camus1", "camus2", "camus3" }.Select(n => Obs(slot, kind, 9000, 9001, tag, n, final: true, extra: extra)).ToArray();

    private static DdlCheckResult Check(DdlSpec spec, params DdlRecord[] records) =>
        DdlChecker.Check([.. records, new DdlEndRecord()], spec);

    private static List<DdlRecord> With(IEnumerable<DdlRecord> records, params DdlRecord[] more) => [.. records, .. more];

    private static IEnumerable<string> Classes(DdlCheckResult result) => result.Violations.Select(v => v.Class).Distinct();

    /// <summary>A swap committed at [100, 150]: reads before, inside and after its COMMIT window, and the end state.</summary>
    private static List<DdlRecord> CleanSwap() =>
    [
        Committed(1, 100, 150, W("sw:0", true, 1)),
        Obs("sw:0", "present", 50, 60, 0),
        Obs("sw:0", "present", 110, 120, 0),
        Obs("sw:0", "present", 120, 130, 1, "camus2"),
        Obs("sw:0", "present", 200, 210, 1, "camus3"),
        .. Finals("sw:0", "present", 1),
    ];

    [Test]
    public void ACleanSwapHistoryPasses()
    {
        DdlCheckResult result = Check(Spec("swap"), [.. CleanSwap()]);

        Assert.That(result.Violations, Is.Empty, string.Join("\n", result.Violations.Select(v => v.Message)));
        Assert.That(result.Passed(Spec("swap")), Is.True);
        Assert.That(result.InWindowObservations, Is.EqualTo(2));
    }

    [Test]
    public void AVersionOfARolledBackMigrationIsADirtyRead()
    {
        DdlCheckResult result = Check(Spec("swap"), [.. With(CleanSwap(), RolledBack(2, 300, 310, W("sw:0", true, 2)), Obs("sw:0", "present", 290, 300, 2))]);

        Assert.That(Classes(result), Is.EquivalentTo(new[] { "dirty-read" }));
    }

    [Test]
    public void AVersionSeenBeforeItsCommitWasSentIsAnEarlyRead()
    {
        DdlCheckResult result = Check(Spec("swap"), [.. With(CleanSwap(), Obs("sw:0", "present", 80, 90, 1))]);

        Assert.That(Classes(result), Is.EquivalentTo(new[] { "early-read" }));
    }

    [Test]
    public void AnOldVersionAfterTheCommitAnsweredIsAStaleRead()
    {
        DdlCheckResult result = Check(Spec("swap"), [.. With(CleanSwap(), Obs("sw:0", "present", 160, 170, 0, "camus2"))]);

        Assert.That(Classes(result), Is.EquivalentTo(new[] { "stale-read" }));
        Assert.That(result.Violations[0].Message, Does.Contain("m1"));
    }

    [Test]
    public void AMissingSwapTargetIsARead_NoVersionExplains()
    {
        DdlCheckResult result = Check(Spec("swap"), [.. With(CleanSwap(), Obs("sw:0", "absent", 120, 125))]);

        Assert.That(Classes(result), Is.EquivalentTo(new[] { "impossible-read" }));
    }

    [Test]
    public void APartOfAMigrationIsAFracturedRead()
    {
        DdlObservation partial = Obs("sw:0", "partial", 120, 130, 1);
        partial.Detail = "generation m1 with 2 of 4 rows";
        DdlCheckResult result = Check(Spec("swap"), [.. With(CleanSwap(), partial)]);

        Assert.That(Classes(result), Is.EquivalentTo(new[] { "fractured-read" }));
    }

    [Test]
    public void GoingBackBehindAnEarlierReadThroughAFencedTableIsAViolation()
    {
        // The COMMIT is in flight from 100 to 300: each read alone could be either version, but not new and then old.
        List<DdlRecord> records =
        [
            Committed(1, 100, 300, W("sw:0", true, 1)),
            Obs("sw:0", "present", 120, 130, 1),
            Obs("sw:0", "present", 140, 150, 0, "camus2"),
            .. Finals("sw:0", "present", 1),
        ];

        DdlCheckResult result = Check(Spec("swap"), [.. records]);

        Assert.That(Classes(result), Is.EquivalentTo(new[] { "non-monotonic" }));
    }

    [Test]
    public void GoingBackOnANewNameIsAFindingOnly()
    {
        // A table created by m5: seen on camus1 once published there, then missing on camus2 that has not applied it.
        DdlTxnRecord create = Committed(5, 100, 300, W("cf:5", true, 5));
        create.Template = "create_fill";
        List<DdlRecord> records =
        [
            create,
            Obs("cf:5", "present", 120, 130, 5),
            Obs("cf:5", "absent", 140, 150, null, "camus2"),
            .. Finals("cf:5", "present", 5),
        ];

        DdlCheckResult result = Check(Spec("create_fill"), [.. records]);

        Assert.That(result.Violations, Is.Empty, string.Join("\n", result.Violations.Select(v => v.Message)));
        Assert.That(result.Findings.Select(f => f.Class), Is.EquivalentTo(new[] { "non-monotonic-unfenced" }));
        Assert.That(result.Passed(Spec("create_fill")), Is.True);

        DdlSpec graded = Spec("create_fill");
        graded.FailOn = ["non-monotonic-unfenced"];
        Assert.That(result.Passed(graded), Is.False);
    }

    [Test]
    public void AnUnansweredCommitThatShowsUpIsAcceptedAsCommitted()
    {
        DdlTxnRecord unknown = Committed(1, 100, 150, W("sw:0", true, 1));
        unknown.End = "unknown";
        unknown.EndOk = null;
        List<DdlRecord> records = [unknown, Obs("sw:0", "present", 50, 60, 0), Obs("sw:0", "present", 200, 210, 1), .. Finals("sw:0", "present", 1)];

        Assert.That(Check(Spec("swap"), [.. records]).Violations, Is.Empty);
    }

    [Test]
    public void TheEndStateMustBeTheLastCommittedVersionOnEveryNode()
    {
        List<DdlRecord> stale = [Committed(1, 100, 150, W("sw:0", true, 1)), .. Finals("sw:0", "present", 0)];
        Assert.That(Classes(Check(Spec("swap"), [.. stale])), Is.EquivalentTo(new[] { "end-state" }));

        List<DdlRecord> split =
        [
            Committed(1, 100, 150, W("sw:0", true, 1)),
            Obs("sw:0", "present", 9000, 9001, 1, "camus1", final: true),
            Obs("sw:0", "present", 9000, 9001, 0, "camus2", final: true),
        ];
        Assert.That(Check(Spec("swap"), [.. split]).Violations.Select(v => v.Message), Has.Some.Contains("disagree"));
    }

    [Test]
    public void ARunWhoseEndStateWasNotReadFails()
    {
        DdlCheckResult result = DdlChecker.Check([Committed(1, 100, 150, W("sw:0", true, 1))], Spec("swap"));

        Assert.That(result.EndStateRead, Is.False);
        Assert.That(Classes(result), Does.Contain("end-state"));
    }

    [Test]
    public void ARenameIsJudgedByWhereTheTableIs()
    {
        DdlTxnRecord move = Committed(1, 100, 150, W("rn:0", true, 1, "1"));
        move.Template = "rename";
        List<DdlRecord> clean =
        [
            move,
            Obs("rn:0", "absent", 200, 210, null, extra: "0"),
            Obs("rn:0", "present", 200, 210, 1, extra: "1"),
            Obs("rn:0", "absent", 200, 210, null, extra: "mid"),
            .. Finals("rn:0", "present", 1, "1"),
        ];
        Assert.That(Check(Spec("rename"), [.. clean]).Violations, Is.Empty);

        // After the COMMIT answered, the old name holding the table is stale; its new name missing is stale too.
        Assert.That(Classes(Check(Spec("rename"), [.. With(clean, Obs("rn:0", "present", 200, 210, 0, extra: "0"))])), Is.EquivalentTo(new[] { "stale-read" }));
        Assert.That(Classes(Check(Spec("rename"), [.. With(clean, Obs("rn:0", "absent", 200, 210, null, extra: "1"))])), Is.EquivalentTo(new[] { "stale-read" }));
    }

    private static DdlTxnRecord Append(string chain, long id, double sent, double answered, params long[] read)
    {
        DdlTxnRecord txn = Committed(id, sent, answered);
        txn.Template = "chain_view";
        txn.ChainKey = chain;
        txn.ChainRead = [.. read];
        return txn;
    }

    private static DdlObservation List(string chain, double inv, double ok, long? count, params long[] ids)
    {
        DdlObservation obs = Obs(chain, "list", inv, ok);
        obs.List = [.. ids];
        obs.Count = count;
        return obs;
    }

    private static DdlObservation[] FinalList(string chain, params long[] ids) =>
        new[] { "camus1", "camus2" }.Select(n =>
        {
            DdlObservation obs = List(chain, 9000, 9001, ids.Length, ids);
            obs.Node = n;
            obs.Final = true;
            return obs;
        }).ToArray();

    [Test]
    public void ASerialChainPasses()
    {
        List<DdlRecord> records =
        [
            Append("cv:0:0", 1, 100, 150),
            Append("cv:0:0", 2, 200, 250, 1),
            List("cv:0:0", 160, 170, 1, 1),
            List("cv:0:0", 210, 220, 1, 1),
            List("cv:0:0", 300, 310, 2, 1, 2),
            .. FinalList("cv:0:0", 1, 2),
        ];

        DdlCheckResult result = Check(Spec("chain_view"), [.. records]);
        Assert.That(result.Violations, Is.Empty, string.Join("\n", result.Violations.Select(v => v.Message)));
    }

    [Test]
    public void TwoCommitsThatReadTheSameChainAreALostSchemaUpdate()
    {
        List<DdlRecord> records = [Append("cv:0:0", 1, 100, 150), Append("cv:0:0", 2, 200, 250), .. FinalList("cv:0:0", 2)];

        DdlCheckResult result = Check(Spec("chain_view"), [.. records]);
        Assert.That(Classes(result), Is.EquivalentTo(new[] { "lost-schema-update" }));
        Assert.That(result.Violations[0].Message, Does.Contain("m1 "));
    }

    [Test]
    public void AStaleReadWhoseEntryStillLandsIsNotSerial()
    {
        // chain_cols: m3 read [1] before m2 committed, and its column still lands after m2's.
        List<DdlRecord> records = [Append("cc:0:0", 1, 100, 150), Append("cc:0:0", 2, 200, 250, 1), Append("cc:0:0", 3, 300, 350, 1), .. FinalList("cc:0:0", 1, 2, 3)];

        DdlCheckResult result = Check(Spec("chain_cols"), [.. records]);
        Assert.That(Classes(result), Is.EquivalentTo(new[] { "non-serial-schema" }));
        Assert.That(result.Violations[0].Message, Does.Contain("did not see m2"));
    }

    [Test]
    public void OnTheUnlockedVariantTheSameLossIsAViewPinFinding()
    {
        DdlTxnRecord a = Append("cu:0:0", 1, 100, 150), b = Append("cu:0:0", 2, 200, 250);
        a.Template = b.Template = "chain_view_unlocked";
        DdlCheckResult result = Check(Spec("chain_view_unlocked"), [a, b, .. FinalList("cu:0:0", 2)]);

        Assert.That(result.Violations, Is.Empty, string.Join("\n", result.Violations.Select(v => v.Message)));
        Assert.That(result.Findings.Select(f => f.Class).Distinct(), Is.EquivalentTo(new[] { "view-pin" }));
    }

    [Test]
    public void AChainNextToTheWrongNumberOfRowsIsAFracturedRead()
    {
        List<DdlRecord> records = [Append("cv:0:0", 1, 100, 150), List("cv:0:0", 120, 130, 1), .. FinalList("cv:0:0", 1)];

        Assert.That(Classes(Check(Spec("chain_view"), [.. records])), Is.EquivalentTo(new[] { "fractured-read" }));
    }

    [Test]
    public void AChainOrderAgainstRealTimeIsNotSerial()
    {
        // m2 began after m1's COMMIT answered, yet m2 comes first.
        List<DdlRecord> records = [Append("cv:0:0", 1, 100, 150, 2), Append("cv:0:0", 2, 250, 300), .. FinalList("cv:0:0", 2, 1)];
        records.OfType<DdlTxnRecord>().First(t => t.Id == 2).Begin = 200;

        Assert.That(Classes(Check(Spec("chain_view"), [.. records])), Does.Contain("non-serial-schema"));
    }

    [Test]
    public void AShorterChainAfterALongerOneIsNotMonotonic()
    {
        List<DdlRecord> records =
        [
            Append("cv:0:0", 1, 100, 150),
            Append("cv:0:0", 2, 200, 400, 1),
            List("cv:0:0", 210, 220, 2, 1, 2),
            List("cv:0:0", 230, 240, 1, 1),
            .. FinalList("cv:0:0", 1, 2),
        ];

        Assert.That(Classes(Check(Spec("chain_view"), [.. records])), Is.EquivalentTo(new[] { "non-monotonic" }));
    }

    [Test]
    public void AViewListGoingBackNextToTheSameRowCountIsAFindingOnly()
    {
        // The second read saw m2's row (count 2) through the fenced rows table, and the view's body before m2.
        List<DdlRecord> records =
        [
            Append("cv:0:0", 1, 100, 150),
            Append("cv:0:0", 2, 200, 400, 1),
            List("cv:0:0", 210, 220, 2, 1, 2),
            List("cv:0:0", 230, 240, 2, 1),
            .. FinalList("cv:0:0", 1, 2),
        ];

        DdlCheckResult result = Check(Spec("chain_view"), [.. records]);
        Assert.That(Classes(result), Is.EquivalentTo(new[] { "fractured-read" }));
        Assert.That(result.Findings.Select(f => f.Class), Is.EquivalentTo(new[] { "non-monotonic-unfenced" }));
    }

    [Test]
    public void TwoCommittedTransactionsThatHeldTheDdlLockAtOnceAreAViolation()
    {
        DdlTxnRecord a = Committed(1, 100, 150, W("sw:0", true, 1)), b = Committed(2, 200, 250, W("sw:1", true, 2));
        a.FirstDdlInv = 10;
        a.FirstDdlOk = 20;
        b.FirstDdlInv = 30;
        b.FirstDdlOk = 40;
        DdlCheckResult overlap = Check(Spec("swap"), [a, b, .. Finals("sw:0", "present", 1), .. Finals("sw:1", "present", 2)]);
        Assert.That(Classes(overlap), Is.EquivalentTo(new[] { "ddl-lock-overlap" }));

        b.HasDelta = false;
        DdlCheckResult noDelta = Check(Spec("swap"), [a, b, .. Finals("sw:0", "present", 1), .. Finals("sw:1", "present", 2)]);
        Assert.That(noDelta.Violations, Is.Empty);
    }

    private static DdlTxnRecord Stage(long id, string kind, double stageInv, double stageOk, double endInv, double endOk, string end)
    {
        DdlTxnRecord txn = new()
        {
            Id = id, Template = "shared_constraint", TxnId = $"{id}.1", Begin = stageInv - 5, End = end, EndInv = endInv, EndOk = endOk,
            CommitSent = end == "committed", HasDelta = false,
            Writes = [new DdlWrite { Slot = $"cw:{kind}", Value = new DdlValue(true, id), VisibleFrom = "statement", StageInv = stageInv, StageOk = stageOk }],
        };
        return txn;
    }

    private static DdlWriteAttempt Write(string breaks, double inv, double ok, bool accepted, string code = "") =>
        new() { Writer = "w1", Node = "camus1", Breaks = breaks, Inv = inv, Ok = ok, Answered = true, Accepted = accepted, Code = code };

    [Test]
    public void AStagedConstraintRefusesFromItsStatementOn()
    {
        DdlTxnRecord add = Stage(1, "ck", 100, 110, 200, 250, "committed");

        Assert.That(Check(Spec("shared_constraint"), add, Write("ck", 150, 160, false, "CADB0303"), Write("ck", 50, 60, true)).Violations, Is.Empty);
        Assert.That(Classes(Check(Spec("shared_constraint"), add, Write("ck", 150, 160, true))), Is.EquivalentTo(new[] { "constraint-window" }));
        Assert.That(Classes(Check(Spec("shared_constraint"), add, Write("ck", 50, 60, false, "CADB0303"))), Is.EquivalentTo(new[] { "constraint-window" }));
        Assert.That(Classes(Check(Spec("shared_constraint"), add, Write("none", 150, 160, false, "CADB0303"))), Is.EquivalentTo(new[] { "constraint-window" }));
    }

    [Test]
    public void ARolledBackConstraintRefusesNothingAfterTheRollback()
    {
        DdlTxnRecord add = Stage(1, "nn", 100, 110, 200, 210, "aborted");

        Assert.That(Check(Spec("shared_constraint"), add, Write("nn", 300, 310, true), Write("nn", 150, 160, false, "CADB0301")).Violations, Is.Empty);
        Assert.That(Classes(Check(Spec("shared_constraint"), add, Write("nn", 300, 310, false, "CADB0301"))), Is.EquivalentTo(new[] { "constraint-window" }));
    }

    [Test]
    public void AConstraintOfATransactionThatLostTheLockIsCertainOnlyUntilTheNextHolderAsks()
    {
        // m1 stages NOT NULL at 110 and its node freezes; the lease lapses and m2's first schema statement, sent at 140,
        // takes the lock at 150 and removes m1's element. m1's COMMIT, sent after the thaw at 200, is refused.
        DdlTxnRecord lost = Stage(1, "nn", 100, 110, 200, 210, "aborted");
        lost.Code = "CADB0502";
        DdlTxnRecord next = Committed(2, 160, 170, W("cv:0", true, 2));
        next.Template = "chain_view";
        next.FirstDdlInv = 140;
        next.FirstDdlOk = 150;

        Assert.That(Check(Spec("shared_constraint"), lost, next, Write("nn", 155, 158, true), Write("nn", 120, 125, false, "CADB0301")).Violations, Is.Empty);
        Assert.That(Classes(Check(Spec("shared_constraint"), lost, next, Write("nn", 120, 130, true))), Is.EquivalentTo(new[] { "constraint-window" }));

        // Without another holder, the constraint stays certain until the transaction's end.
        Assert.That(Classes(Check(Spec("shared_constraint"), lost, Write("nn", 155, 158, true))), Is.EquivalentTo(new[] { "constraint-window" }));
    }

    [Test]
    public void AKilledTransactionThatCommitsIsAViolation()
    {
        DdlTxnRecord txn = Committed(5, 100, 150, W("sw:0", true, 5));
        DdlKillRecord kill = new() { TxnId = "41730ab892-t5.1", FromNode = "camus2", Found = true, Killed = true, Inv = 90, Ok = 95 };

        DdlCheckResult result = Check(Spec("swap"), [txn, kill, .. Finals("sw:0", "present", 5)]);

        Assert.That(Classes(result), Is.EquivalentTo(new[] { "kill" }));
        Assert.That(result.Kills, Is.EqualTo(1));
    }

    [Test]
    public void AKillCountsOnceWhateverItMissedFirst()
    {
        DdlTxnRecord txn = Committed(5, 100, 150, W("sw:0", true, 5));
        DdlKillRecord kill = new()
        {
            TxnId = "41730ab892-t6.1", FromNode = "camus2", Found = true, Killed = true, Inv = 160, Ok = 165,
            Missed = [new DdlKillMiss { TxnId = "41730ab892-t5.1", Code = "CADB0501", Inv = 140, Ok = 152 }],
        };

        DdlCheckResult result = Check(Spec("swap"), [txn, kill, .. Finals("sw:0", "present", 5)]);

        // The committed transaction is the missed holder, not the killed one: no violation.
        Assert.That(result.Violations, Is.Empty);
        Assert.That((result.KillAttempts, result.Kills, result.KillMisses), Is.EqualTo((1, 1, 1)));
    }

    [Test]
    public void ARunBelowItsCoverageIsVacuous()
    {
        DdlSpec spec = Spec("swap");
        spec.Require.CommitsPerTemplate = 1;
        spec.Require.Kills = 1;

        DdlCheckResult result = Check(spec);

        Assert.That(result.Vacuous, Has.Count.EqualTo(2));
        Assert.That(result.Passed(spec), Is.False);
    }

    [Test]
    public void TheLastAnsweredAutocommitStatementDecides()
    {
        DdlAutoRecord Op(bool creates, double? ok, string code = "") => new() { Object = "table:ac_0_1", Creates = creates, Inv = 1, Ok = ok, Code = code };

        Assert.That(DdlChecker.ExpectedAutocommit([Op(true, 2)]), Is.EqualTo("present"));
        Assert.That(DdlChecker.ExpectedAutocommit([Op(true, 2), Op(false, 3)]), Is.EqualTo("absent"));
        Assert.That(DdlChecker.ExpectedAutocommit([Op(true, 2), Op(false, null)]), Is.Null);
        Assert.That(DdlChecker.ExpectedAutocommit([Op(true, 2), Op(false, 3, "CADB0504")]), Is.EqualTo("present"));
    }

    [Test]
    public void TheHistoryReadsBackAsItWasWritten()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ddl-history-{Guid.NewGuid():N}.jsonl");
        try
        {
            using (DdlHistory history = new(path))
            {
                history.Add(new DdlHeaderRecord { Database = "caraxes", Nodes = ["camus1"] });
                history.Add(Append("cv:0:0", 1, 100, 150, 7, 8));
                history.Add(List("cv:0:0", 1, 2, 2, 7, 8));
                history.Add(new DdlKillRecord { TxnId = "x-t1.2", Killed = true, Missed = [new DdlKillMiss { TxnId = "x-t1.1", Code = "CADB0501" }] });
                history.Add(new DdlEndRecord { Failures = ["f"] });
            }

            List<DdlRecord> read = DdlHistory.Read(path);
            Assert.That(read.Select(r => r.GetType().Name),
                Is.EqualTo(new[] { nameof(DdlHeaderRecord), nameof(DdlTxnRecord), nameof(DdlObservation), nameof(DdlKillRecord), nameof(DdlEndRecord) }));
            Assert.That(((DdlTxnRecord)read[1]).ChainRead, Is.EqualTo(new long[] { 7, 8 }));
            Assert.That(((DdlObservation)read[2]).List, Is.EqualTo(new long[] { 7, 8 }));
            Assert.That(((DdlKillRecord)read[3]).Missed.Select(m => (m.TxnId, m.Code)), Is.EqualTo(new[] { ("x-t1.1", "CADB0501") }));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
