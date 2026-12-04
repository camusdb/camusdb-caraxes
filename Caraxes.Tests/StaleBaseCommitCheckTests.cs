/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using NUnit.Framework;
using Caraxes.Core.Scenario;
using Caraxes.Core.Verdict;

namespace Caraxes.Tests;

/// <summary>
/// The stale-base commit check turns two Kahuna lines into a failed scenario only when the nodes disagree, so which
/// lines it grades and which it only reports are the contract. The lines are the ones of the nightly
/// <c>bank-split-kill-window</c> run of 2026-11-22 (three lost writes) and of the passing <c>append-split</c> run of
/// 2026-11-23 (115 late vetoes on its restarted node, no lost write).
/// </summary>
[TestFixture]
public sealed class StaleBaseCommitCheckTests
{
    private const string Key = "1:1|r/6b02ebe0781fc500011d7781";

    private static string LateVeto(string transaction, string key, int baseRevision, int head) =>
        $"2026-11-22 13:21:22 fail: Kahuna.IKahuna[0] Stale-base veto arrived late for transaction {transaction}: the commit is already recorded, " +
        $"so key {key} carries a committed write validated against revision {baseRevision} while this node's committed head was {head} — an acknowledged stale-base commit";

    private static string NotHeld(string transaction, int partition, string key) =>
        $"2026-11-22 13:21:11 warn: Kahuna.IKahuna[0] Bundled commit of transaction {transaction} rejected at apply on partition {partition}: " +
        $"bundled prepare for key {key} is not held by transaction {transaction}";

    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "caraxes-stale-base-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public void ALateVetoThatTwoNodesReport_IsAnAcknowledgedStaleCommit()
    {
        string dir = TempDir();
        try
        {
            string veto = LateVeto("HLC(1:1795353682020:0)", Key, 21, 22);
            File.WriteAllLines(Path.Combine(dir, "node-log-camus1.txt"), ["startup"]);
            File.WriteAllLines(Path.Combine(dir, "node-log-camus2.txt"), [veto, "other warning"]);
            File.WriteAllLines(Path.Combine(dir, "node-log-camus3.txt"), [veto]);

            StaleBaseCommitResult result = StaleBaseCommitCheck.Scan(dir);

            Assert.That(result.LogsFound, Is.True);
            Assert.That(result.Graded, Is.EqualTo(1));
            StaleBaseAlarm alarm = result.AcknowledgedStaleCommits.Single();
            Assert.That(alarm.Transaction, Is.EqualTo("HLC(1:1795353682020:0)"));
            Assert.That(alarm.Key, Is.EqualTo(Key));
            Assert.That(alarm.Nodes, Is.EqualTo(new[] { "camus2", "camus3" }));
            Assert.That(result.LoneLateVetoes, Is.Empty);

            string matches = Path.Combine(dir, "stale-base-commits.txt");
            StaleBaseCommitCheck.WriteMatches(dir, matches);
            Assert.That(File.ReadAllLines(matches), Has.Length.EqualTo(2));
            Assert.That(File.ReadAllLines(matches)[0], Does.StartWith("camus2: "));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void LateVetoesOfOneNodeAlone_AreReportedAndNotGraded()
    {
        string dir = TempDir();
        try
        {
            // A restarted node replays the prepares of commits made while it was down: an insert's base is -1 and
            // its own commit already made the head 0. Its peers report nothing.
            File.WriteAllLines(Path.Combine(dir, "node-log-camus1.txt"), ["startup"]);
            File.WriteAllLines(Path.Combine(dir, "node-log-camus2.txt"),
            [
                LateVeto("HLC(3:1795461244380:3)", "1:2|i:6b0490342417250001281128/1JE", -1, 0),
                LateVeto("HLC(3:1795461244410:7)", "1:2|i:6b0490342417250001281128/1JF", -1, 0),
                // The same alarm twice in one log is one alarm.
                LateVeto("HLC(3:1795461244410:7)", "1:2|i:6b0490342417250001281128/1JF", -1, 0),
            ]);
            File.WriteAllLines(Path.Combine(dir, "node-log-camus3.txt"), ["nothing to see"]);

            StaleBaseCommitResult result = StaleBaseCommitCheck.Scan(dir);

            Assert.That(result.Graded, Is.Zero);
            Assert.That(result.LoneLateVetoes, Has.Count.EqualTo(2));
            Assert.That(result.LoneLateVetoes.All(a => a.Nodes.SequenceEqual(["camus2"])), Is.True);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void ABundleThatOneNodeAloneRejected_IsADivergence_AndASharedRejectionIsNot()
    {
        string dir = TempDir();
        try
        {
            string alone = NotHeld("HLC(3:1795353671277:3)", 8, Key);
            string shared = NotHeld("HLC(2:1795353600000:1)", 4, "1:1|r/6b02ebe0781fc500011d7000");

            File.WriteAllLines(Path.Combine(dir, "node-log-camus1.txt"), [alone, shared]);
            File.WriteAllLines(Path.Combine(dir, "node-log-camus2.txt"), [shared]);
            File.WriteAllLines(Path.Combine(dir, "node-log-camus3.txt"), [shared]);

            StaleBaseCommitResult result = StaleBaseCommitCheck.Scan(dir);

            Assert.That(result.Graded, Is.EqualTo(1));
            StaleBaseAlarm divergent = result.DivergentBundleRejections.Single();
            Assert.That(divergent.Transaction, Is.EqualTo("HLC(3:1795353671277:3)"));
            Assert.That(divergent.Partition, Is.EqualTo(8));
            Assert.That(divergent.Key, Is.EqualTo(Key));
            Assert.That(divergent.Nodes, Is.EqualTo(new[] { "camus1" }));

            StaleBaseAlarm agreed = result.SharedBundleRejections.Single();
            Assert.That(agreed.Nodes, Has.Count.EqualTo(3), "every replica reached the verdict, so no node left its peers");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void OneNodeHasNoPeerToDisagreeWith()
    {
        string dir = TempDir();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "node-log-camus1.txt"),
                [NotHeld("HLC(1:1795353671277:3)", 2, Key), LateVeto("HLC(1:1795353682020:0)", Key, 21, 22)]);

            StaleBaseCommitResult result = StaleBaseCommitCheck.Scan(dir);

            Assert.That(result.Graded, Is.Zero);
            Assert.That(result.SharedBundleRejections, Has.Count.EqualTo(1));
            Assert.That(result.LoneLateVetoes, Has.Count.EqualTo(1));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void OtherFenceLinesAreNotAlarms_AndNoLogsMeansNotChecked()
    {
        string dir = TempDir();
        try
        {
            Assert.That(StaleBaseCommitCheck.Scan(dir).LogsFound, Is.False, "without logs the check must say it did not run, not report a pass");

            File.WriteAllLines(Path.Combine(dir, "node-log-camus1.txt"),
            [
                "2026-11-22 13:21:16 warn: Kahuna.IKahuna[0] Stale-base veto upheld for transaction HLC(1:1795353676460:5): the abort won at the anchor; a lost update on key " + Key + " was prevented (base revision 7, committed head 8)",
                "2026-11-22 13:21:19 warn: Kahuna.IKahuna[0] Bundled commit of transaction HLC(1:1795353679493:2) rejected at apply on partition 8: committed base for key " + Key + " changed after validation: validated revision 7, committed head is now revision 8",
            ]);
            File.WriteAllLines(Path.Combine(dir, "node-log-camus2.txt"), ["startup"]);

            StaleBaseCommitResult result = StaleBaseCommitCheck.Scan(dir);

            Assert.That(result.LogsFound, Is.True);
            Assert.That(result.Graded, Is.Zero);
            Assert.That(result.LoneLateVetoes, Is.Empty);
            Assert.That(result.SharedBundleRejections, Is.Empty);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void RequiredByDefaultAndSwitchableByScenario()
    {
        Assert.That(new ChecksSpec().RequireNoStaleBaseCommit, Is.True);

        ScenarioSpec scenario = ScenarioSpecReader.Read("""
            name: stale-base-off
            cluster:
              name: t
              nodes: 3
            checks:
              require_no_stale_base_commit: false
            """);

        Assert.That(scenario.Checks.RequireNoStaleBaseCommit, Is.False);
    }
}
