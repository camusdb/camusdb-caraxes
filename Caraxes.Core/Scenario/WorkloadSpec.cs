/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

namespace Caraxes.Core.Scenario;

/// <summary>
/// The SQL workload driven against a cluster, mapping onto <c>CamusDB.Workload</c>'s
/// <c>init</c>/<c>run</c> flags. Defaults are lighter than the workload's own (shorter duration,
/// fewer rows) because a chaos scenario runs many of these and cares about behavior under fault,
/// not peak throughput — override per scenario when a longer measured window is wanted.
/// </summary>
public sealed class WorkloadSpec
{
    /// <summary>Write shape: <c>accounts</c> (shard-disjoint read-modify-write, conflict-free),
    /// <c>bank</c> (contended transfers across the keyspace with a conserved <c>SUM(balance)</c>
    /// atomicity invariant checked post-run), or <c>fanout</c> (bank transfers whose two legs always
    /// land in different tables; requires <see cref="Tables"/> &gt;= 2). Bank is the stronger anomaly
    /// detector under contention and faults; fanout keeps that invariant and adds the placement
    /// pressure — every table is a separate key space, so a many-table dataset loads every partition
    /// and, under <c>key_range_sharding</c>, gives the range splitter something to split.
    /// <c>append</c> runs Elle list-append transactions on a table of its own and records every attempt
    /// to <c>history.edn</c>; the scenario's <c>elle:</c> step then checks that history for dependency
    /// cycles, which no conserved sum can see. The seeded dataset is still created and reconciled, but
    /// the append shape leaves it untouched.
    /// <c>tokens</c> is the bank transfer for deletes: a table of <see cref="Tokens"/> rows, one per
    /// slot, where each write deletes a slot's row and inserts its successor in one transaction, so the
    /// table holds exactly that many rows at every committed state. After the run each slot must hold
    /// one row at the generation its committed moves account for; a read-only lookup must always find
    /// exactly one; the in-window scan probe counts the table too. Lost deletes, lost inserts, double
    /// spends and stale index entries each fail the run. The seeded dataset is untouched.
    ///
    /// <para><c>tpch</c> is read-only and analytical: every operation is one of the 22 TPC-H queries over
    /// the eight TPC-H tables, which <c>init</c> loads from a seeded generator at <see cref="TpchScale"/>.
    /// The data never changes after the load, so each query has one right answer; it is recorded before
    /// warm-up and every execution is compared with it. A different answer fails the run and is never
    /// waived, and so does a query with no verified execution inside the measured window. It needs
    /// <c>read_percent: 100</c> and <c>mode: closed</c>, where <c>workers</c> is the number of concurrent
    /// query streams. It is derived from TPC-H, not an audited run of it.</para>
    ///
    /// <para><c>tpcc</c> is the TPC-C transaction mix: every operation is a New-Order, Payment,
    /// Order-Status, Delivery or Stock-Level transaction (45, 43, 4, 4 and 4 percent) over the nine TPC-C
    /// tables, which <c>init</c> loads from a seeded generator for <see cref="TpccWarehouses"/> warehouses.
    /// The consistency conditions of the specification are evaluated before the run and after it, and
    /// three counters are compared with the commits the client was told of; a transaction that sees a
    /// state no interleaving of whole transactions can produce fails the run. It needs
    /// <c>write_percent: 100</c>, because the mix is the workload's own. There are no think times, so the
    /// throughput is not a tpmC. It is derived from TPC-C, not an audited run of it.</para></summary>
    public string Kind { get; set; } = "accounts";

    /// <summary><c>tpch</c> only: the scale factor (<c>--tpch-scale</c>). 1 is about 8.66 million rows.
    /// 0 leaves the workload default (0.01, about 86,000 rows).</summary>
    public double TpchScale { get; set; }

    /// <summary><c>tpch</c> only: the queries to run, as numbers and ranges such as <c>1,3,6</c> or
    /// <c>1-16,18,22</c> (<c>--tpch-queries</c>). Empty runs all 22.</summary>
    public string TpchQueries { get; set; } = "";

    /// <summary><c>tpch</c> only: connections the load spreads its INSERT statements over
    /// (<c>--tpch-load-connections</c>). 0 leaves the workload default (8).</summary>
    public int TpchLoadConnections { get; set; }

    /// <summary><c>tpcc</c> only: the number of warehouses (<c>--tpcc-warehouses</c>). Worker i is bound to
    /// warehouse i mod warehouses. 0 leaves the workload default (1).</summary>
    public int TpccWarehouses { get; set; }

    /// <summary><c>tpcc</c> only: the fraction of the specified cardinalities to load
    /// (<c>--tpcc-scale</c>), between 0.01 and 1. 1 is 100,000 items and 3,000 customers and orders per
    /// district, about 500,000 rows per warehouse. 0 leaves the workload default (1).</summary>
    public double TpccScale { get; set; }

    /// <summary><c>tpcc</c> only: connections the load spreads its INSERT statements over
    /// (<c>--tpcc-load-connections</c>). 0 leaves the workload default (8).</summary>
    public int TpccLoadConnections { get; set; }

    /// <summary><c>tokens</c> only: tokens in the table (<c>--tokens</c>). Fewer tokens means more moves
    /// racing for the same row. 0 leaves the workload default (2000).</summary>
    public long Tokens { get; set; }

    /// <summary><c>append</c> only: lists active at one time (<c>--append-keys</c>). Fewer keys means
    /// more contention and more dependency edges for Elle. 0 leaves the workload default (10).</summary>
    public int AppendKeys { get; set; }

    /// <summary><c>append</c> only: appends a list takes before its slot moves to a new key
    /// (<c>--append-max-writes-per-key</c>). 0 leaves the workload default (64).</summary>
    public int AppendMaxWritesPerKey { get; set; }

    /// <summary><c>append</c> only: most steps in one transaction (<c>--append-max-txn-length</c>).
    /// 0 leaves the workload default (4).</summary>
    public int AppendMaxTxnLength { get; set; }

    /// <summary>
    /// Elle shapes (<c>append</c>, <c>rw</c>, <c>predicate</c>): how a transaction reaches the server
    /// (<c>--txn-mode</c>). <c>explicit</c> is BEGIN, one round trip per statement, COMMIT;
    /// <c>autocommit</c> runs every statement as its own transaction with no BEGIN, so every Elle
    /// transaction is one step long; <c>pipeline</c> sends the statements as pipelined frames with the
    /// BEGIN in the first and the commit in the last. Empty passes nothing, which is the workload's
    /// <c>explicit</c>. Each mode is a separate server path and a separate arm of the no-fault matrix.
    /// </summary>
    public string TxnMode { get; set; } = "";

    /// <summary>Elle shapes: how a step picks among the active keys (<c>--elle-key-distribution</c>):
    /// <c>uniform</c>, or <c>exponential</c>, where the first active slot takes about half the steps and
    /// each later slot half of the rest. The hot key is what makes a rare anomaly show in a bounded
    /// run. Empty leaves the workload's own default: uniform for append, exponential for rw and
    /// predicate.</summary>
    public string ElleKeyDistribution { get; set; } = "";

    /// <summary><c>rw</c> only: registers active at one time (<c>--rw-keys</c>). 0 leaves the workload
    /// default (10).</summary>
    public int RwKeys { get; set; }

    /// <summary><c>rw</c> only: writes a register takes before its slot moves to a new key
    /// (<c>--rw-max-writes-per-key</c>). 0 leaves the workload default (32).</summary>
    public int RwMaxWritesPerKey { get; set; }

    /// <summary><c>rw</c> only: most steps in one transaction (<c>--rw-max-txn-length</c>). 0 leaves the
    /// workload default (4).</summary>
    public int RwMaxTxnLength { get; set; }

    /// <summary><c>rw</c> only: SQL type of the key column, each on a table of its own
    /// (<c>--rw-key-type</c>): <c>int64</c>, <c>string</c> or <c>numeric</c>. Empty leaves the
    /// workload default (int64).</summary>
    public string RwKeyType { get; set; } = "";

    /// <summary><c>rw</c> only: the access path of reads and writes (<c>--rw-access</c>): <c>pk</c>,
    /// <c>secondary</c> (an unindexed copy of the key), <c>index</c> (an indexed copy) or <c>join</c>
    /// (through a reference table). Empty leaves the workload default (pk). The pipelined mode needs
    /// <c>pk</c> or <c>join</c>, because a write located by a secondary column needs the UPDATE's row
    /// count before it can INSERT.</summary>
    public string RwAccess { get; set; } = "";

    /// <summary><c>predicate</c> only: groups active at one time (<c>--predicate-groups</c>). 0 leaves
    /// the workload default (8).</summary>
    public int PredicateGroups { get; set; }

    /// <summary><c>predicate</c> only: keys in a group's universe (<c>--predicate-group-size</c>); a
    /// group read is recorded as this many register reads. 0 leaves the workload default (8).</summary>
    public int PredicateGroupSize { get; set; }

    /// <summary><c>predicate</c> only: writes a group takes before its slot moves on
    /// (<c>--predicate-max-writes-per-group</c>). 0 leaves the workload default (12).</summary>
    public int PredicateMaxWritesPerGroup { get; set; }

    /// <summary><c>predicate</c> only: most steps in one transaction (<c>--predicate-max-txn-length</c>).
    /// 0 leaves the workload default (3).</summary>
    public int PredicateMaxTxnLength { get; set; }

    /// <summary><c>predicate</c> only: the predicate a group read uses (<c>--predicate-read</c>):
    /// <c>index</c> (an indexed column), <c>scan</c> (an unindexed column, a table scan) or
    /// <c>range</c> (a primary-key range). Empty leaves the workload default (index).</summary>
    public string PredicateRead { get; set; } = "";

    /// <summary>
    /// End the measured window early once this many operations completed successfully
    /// (<c>--stop-after-completed</c>), or at <see cref="Duration"/>, whichever comes first. 0 (the
    /// default) runs the whole duration.
    ///
    /// <para>This is how an arm is defined by a count instead of by a guess at the machine's speed: a
    /// million-transaction run sets this to a million and a duration long enough on any runner, and
    /// <see cref="ChecksSpec.MinCommittedTxns"/> then fails the run as vacuous when the duration ran out
    /// first. For an Elle shape every completed operation is one committed transaction.</para>
    /// </summary>
    public long StopAfterCompleted { get; set; }

    /// <summary>True for the shapes that write an Elle history and get an Elle verdict.</summary>
    public bool IsElleKind => Kind is "append" or "rw" or "predicate";

    /// <summary>
    /// The tables the measured operations of this kind write (read, for <c>tpch</c>), as CamusDB.Workload names
    /// them. The seeded accounts tables are listed only for the kinds that use them: the Elle kinds and
    /// <c>tokens</c> work on a table of their own and never touch the seeded rows, so a split of the accounts
    /// table says nothing about them.
    /// </summary>
    public IReadOnlyList<string> OperationTables() => Kind switch
    {
        "append" => ["elle_append"],
        "rw" => [RwKeyType switch { "string" => "elle_rw_str", "numeric" => "elle_rw_num", _ => "elle_rw_i64" }],
        "predicate" => ["elle_pred"],
        "tokens" => ["workload_tokens"],
        "tpch" => ["region", "nation", "supplier", "part", "partsupp", "customer", "orders", "lineitem"],
        "tpcc" => ["item", "warehouse", "district", "stock", "customer", "history", "orders", "order_line", "new_order"],
        _ when Tables > 1 => Enumerable.Range(0, Tables).Select(i => $"workload_accounts_{i:D2}").ToList(),
        _ => ["workload_accounts"],
    };

    /// <summary>Database the workload seeds and drives; <c>init</c> creates it if absent.</summary>
    public string Database { get; set; } = "caraxes";

    public ulong Seed { get; set; } = 1847;

    public long Rows { get; set; } = 100_000;

    /// <summary>How many tables the seeded rows are spread over. 1 (the default) is the historical
    /// single-table dataset — one key space, so one partition under hash routing and one range under
    /// key-range routing. A higher count cuts the rows into that many contiguous blocks, one table
    /// each, which is what puts load on every partition and makes auto-split reachable. Must not
    /// exceed <see cref="Rows"/>; <c>fanout</c> needs at least 2.</summary>
    public int Tables { get; set; } = 1;

    public int PayloadBytes { get; set; } = 256;

    /// <summary>Rows per seeding transaction during <c>init</c>.</summary>
    public int Batch { get; set; } = 500;

    /// <summary>Load model: <c>open</c> (fixed arrival rate) or <c>closed</c> (saturation).</summary>
    public string Mode { get; set; } = "open";

    /// <summary>Open-loop submitted operations per second.</summary>
    public int TargetOps { get; set; } = 500;

    public int Workers { get; set; } = 32;

    public int ReadPercent { get; set; } = 60;

    public int WritePercent { get; set; } = 40;

    public int WritesPerTransaction { get; set; } = 1;

    public string Duration { get; set; } = "60s";

    public string Warmup { get; set; } = "15s";

    public string Drain { get; set; } = "10s";

    public int Connections { get; set; } = 8;

    public int MaxInFlight { get; set; } = 4096;

    /// <summary>Write-transaction locking: <c>optimistic</c> or <c>pessimistic</c>. Defaults to
    /// empty, which inherits the cluster's <c>locking</c> so a scenario's two halves agree unless
    /// deliberately mismatched.</summary>
    public string Locking { get; set; } = "";

    /// <summary>Write-transaction isolation: <c>read_committed</c> or <c>serializable</c>. Empty
    /// inherits the cluster's <c>isolation</c>.</summary>
    public string Isolation { get; set; } = "";

    public bool NoAutoPrepare { get; set; }

    /// <summary>
    /// Learned statement routing on the client: <c>off</c>, <c>learned</c>, or <c>auto</c>. Empty (the
    /// default) passes nothing and leaves the driver's own default in force.
    ///
    /// <para>The harness supplies the trust map itself (<see cref="Cluster.ClusterPlan.RoutingTrustMap"/>),
    /// because only it knows both halves: the Raft endpoint a server advertises as the preferred node,
    /// and the in-cluster gRPC address the workload can reach it on. A client ignores advice naming an
    /// identity outside that map, so a hand-written one that is subtly wrong does not fail — it silently
    /// disables routing and makes an <c>on</c> arm measure the <c>off</c> arm.</para>
    ///
    /// <para>Like <see cref="Gateway"/>, only the measured run honours it; seeding always uses the pool.</para>
    /// </summary>
    public string RoutingMode { get; set; } = "";

    /// <summary>Extra connection-string pairs the workload appends verbatim to every client connection on
    /// the measured run (e.g. <c>CoalescingDelay=0</c> to disable the driver's 2 ms batch coalescing).
    /// Recorded in the run manifest by the workload; arms that differ here are different clients and are
    /// not comparable to each other or to earlier runs. Seeding stays on the default client.</summary>
    public string ConnectionOptions { get; set; } = "";

    /// <summary>Send each write transaction as pipelined request frames (<c>--pipeline</c>): on the bank
    /// shape <c>[BEGIN, reads]</c> then <c>[updates, conditional COMMIT]</c>, two exchanges instead of six.
    /// Measured run only; seeding stays on the sequential client. The workload records the mode in the run
    /// manifest and refuses to compare runs that differ here, so a pipelined arm is a different client from
    /// every earlier measurement. Off (the default) passes nothing, so an image built before the flag
    /// existed still runs.</summary>
    public bool Pipeline { get; set; }

    /// <summary>Collect the driver's round-trip profile (<c>--client-round-trip-profile</c>) into
    /// <c>client-round-trip.csv</c>: per operation kind, the time in the driver's queue, in the exchange
    /// with the server and before the caller resumes. Measured run only. It needs a driver that publishes
    /// the profile; run the scenario with <c>CamusClientVersion</c> set in the environment to publish the
    /// workload against one. Off (the default) passes nothing, so an older workload still runs.</summary>
    public bool ClientRoundTripProfile { get; set; }

    /// <summary>Environment variables for the measured run's workload container (<c>env:</c>), for a
    /// runtime setting of the generator's own process that has no command-line flag, such as a
    /// <c>DOTNET_*</c> switch. The seeding container does not get them. An arm that sets one runs a
    /// different client, and the harness says so in its notes.</summary>
    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>Per-request timeout in seconds; 0 leaves the client default.</summary>
    public int RequestTimeout { get; set; }

    /// <summary>Per-request timeout in seconds for the scan probe's own connections
    /// (<c>--scan-probe-timeout</c>); 0 leaves the workload default (60 s).</summary>
    public int ScanProbeTimeout { get; set; }

    /// <summary>
    /// Which node the workload sends every request to. Empty (the default) uses the endpoint pool —
    /// every node, round-robin — which is the standard posture and what every existing measurement
    /// was taken with. A node name (<c>camus1</c>) drives the whole load through that one node.
    ///
    /// <para>It exists to separate the gateway's contribution to the ceiling from the storage side's.
    /// The pool spreads requests almost perfectly (33.3% / 33.3% / 33.4% measured), yet the durable
    /// write path still concentrates on whichever node leads the table's partition, so the two arms
    /// answer whether the request-handling hop costs anything once the write path is already
    /// bottlenecked elsewhere.</para>
    ///
    /// <para>A single gateway is a measurement configuration, not a supported deployment posture: it
    /// makes one node a single point of failure for the whole run, so a fault scenario should keep
    /// the pool unless the fault under test is the gateway's own death.</para>
    /// </summary>
    public string Gateway { get; set; } = "";

    /// <summary>Tolerate conflicts and open-loop pacing shortfalls as warnings rather than INVALID,
    /// and give reconciliation an indeterminate-commit band. Default true: a Phase 2 baseline is
    /// fault-free, but a scenario with faults needs this, and leaving it on never loosens a clean
    /// run's verdict beyond the conflict/pacing waivers a chaos run legitimately produces.</summary>
    public bool ExpectFaults { get; set; } = true;

    /// <summary>Seconds the workload's reconciliation keeps retrying its aggregate reads while the
    /// cluster is still settling, before reporting "could not verify". 0 leaves the workload default
    /// (600s).
    ///
    /// This exists because a cluster can finish the measured window while a node is still draining
    /// internal read work, and stay slow to answer an aggregate for minutes. Measured on the
    /// 2026-08-26 bank soak: reconciliation gave up 5.5 minutes after drain and the same
    /// SUM(balance) succeeded 78 seconds later in 7 seconds — a false "cluster stayed unavailable",
    /// with the conservation invariant left unverified. Reconciliation is post-measurement, so
    /// waiting longer costs wall-clock only and never touches the measured numbers. Raise it for
    /// long soaks; lower it for smoke scenarios that should fail fast.</summary>
    public int ReconcileTimeout { get; set; }

    /// <summary>
    /// How often the workload's in-window scan probe counts the rows on every gateway
    /// (<c>--scan-probe-interval</c>), e.g. <c>5s</c>; <c>off</c> disables it. Unset (the default)
    /// passes nothing and leaves the workload's own default, which is off — an image built before the
    /// probe existed rejects the flag outright, so the gate is opt-in per scenario rather than a
    /// harness default that would refuse to start every older image.
    ///
    /// <para>The probe is the only witness for a scan that drops rows while writes are in flight:
    /// the post-run reconciliation counts rows on a quiet cluster and passed every time while
    /// <c>COUNT(*)</c> under load returned 1,962-1,999 of 2,000 on every gateway (CamusDB feature
    /// e31cf9bc). The workload folds its verdict into <c>reconciliation.json</c> — a short count fails
    /// the run, and so does a read that could not be answered unless faults are expected — so a
    /// scenario with the probe on gates on scan visibility without any harness-side logic. It costs one
    /// <c>COUNT(*)</c> per gateway per interval; turn it off for a dataset large enough that the
    /// count itself would perturb the measurement.</para>
    /// </summary>
    public string ScanProbeInterval { get; set; } = "";

    /// <summary>
    /// Collect a per-node metric time series for the whole run (<c>node-metrics.csv</c>), and with it
    /// the per-node sections of <c>bottleneck-report.md</c>: work distribution, batch density, commit
    /// path, and backlog growth.
    ///
    /// <para>Default true, because a cluster run without it cannot answer the questions a cluster run
    /// exists to answer — whether one leader carried the load, and whether a queue was still growing
    /// when the window closed. It needs the cluster's <c>diagnostics</c> on; with diagnostics off the
    /// scrape has nothing to serve and the flag is skipped with a note rather than producing an empty
    /// series.</para>
    /// </summary>
    public bool NodeMetrics { get; set; } = true;

    /// <summary>Scrape interval for <see cref="NodeMetrics"/>. Minimum 1s, enforced by the workload.</summary>
    public string MetricsInterval { get; set; } = "5s";

    /// <summary>
    /// Ask every node what it is running and write <c>cluster-facts.json</c>: the assembly versions it
    /// loaded, whether it was ready, the configuration it resolved, and where the workload's tables
    /// sat. Default true — this is the evidence that lets a later comparison refuse two runs that were
    /// not on the same build or durability settings, and it costs one round of metadata calls after
    /// the measured window.
    /// </summary>
    public bool ClusterFacts { get; set; } = true;

    /// <summary>
    /// An independent copy, field for field.
    ///
    /// <para>Deliberately a memberwise clone rather than a hand-written field list. A matrix sweep
    /// copies this template once per cell, and a hand-written copy silently drops whatever field is
    /// added to this class next — which is not a compile error, it is a run that measures something
    /// other than what the file asked for and reports it as if it were. Every field here is a value
    /// type or a string, so a shallow copy is a complete one.</para>
    /// </summary>
    public WorkloadSpec Clone() => (WorkloadSpec)MemberwiseClone();

    public void Validate()
    {
        if (Kind is not ("accounts" or "bank" or "fanout" or "append" or "rw" or "predicate" or "tokens" or "tpch" or "tpcc"))
            throw new ScenarioException(
                $"'workload.kind' must be 'accounts', 'bank', 'fanout', 'append', 'rw', 'predicate', 'tokens', 'tpch' or 'tpcc', got '{Kind}'");

        if (Kind != "tpcc" && (TpccWarehouses != 0 || TpccScale != 0 || TpccLoadConnections != 0))
            throw new ScenarioException($"'workload.tpcc_*' settings apply only to 'workload.kind: tpcc', but kind is '{Kind}'");

        if (Kind == "tpcc")
        {
            if (TpccWarehouses < 0 || TpccWarehouses > 1000)
                throw new ScenarioException($"'workload.tpcc_warehouses' must be between 1 and 1000 (0 = workload default), got {TpccWarehouses}");
            if (TpccScale != 0 && !(TpccScale >= 0.01 && TpccScale <= 1))
                throw new ScenarioException($"'workload.tpcc_scale' must be between 0.01 and 1 (0 = workload default), got {TpccScale}");
            if (TpccLoadConnections < 0)
                throw new ScenarioException($"'workload.tpcc_load_connections' must be >= 0 (0 = workload default), got {TpccLoadConnections}");
            if (ReadPercent != 0 || WritePercent != 100)
                throw new ScenarioException(
                    $"'workload.kind: tpcc' draws each operation from its own transaction mix: set 'read_percent: 0' and " +
                    $"'write_percent: 100', got {ReadPercent} + {WritePercent}");
        }

        if (Kind != "tpch" && (TpchScale != 0 || !string.IsNullOrWhiteSpace(TpchQueries) || TpchLoadConnections != 0))
            throw new ScenarioException($"'workload.tpch_*' settings apply only to 'workload.kind: tpch', but kind is '{Kind}'");

        if (Kind == "tpch")
        {
            if (TpchScale != 0 && !(TpchScale >= 0.01))
                throw new ScenarioException($"'workload.tpch_scale' must be at least 0.01 (0 = workload default), got {TpchScale}");
            if (TpchLoadConnections < 0)
                throw new ScenarioException($"'workload.tpch_load_connections' must be >= 0 (0 = workload default), got {TpchLoadConnections}");
            if (ReadPercent != 100 || WritePercent != 0)
                throw new ScenarioException(
                    $"'workload.kind: tpch' is read-only: set 'read_percent: 100' and 'write_percent: 0', got {ReadPercent} + {WritePercent}");
            if (Mode != "closed")
                throw new ScenarioException(
                    $"'workload.kind: tpch' needs 'mode: closed' ('workers' is the number of concurrent query streams), got '{Mode}'");
        }

        if (TxnMode is not ("" or "explicit" or "autocommit" or "pipeline"))
            throw new ScenarioException($"'workload.txn_mode' must be 'explicit', 'autocommit' or 'pipeline', got '{TxnMode}'");

        if (!string.IsNullOrEmpty(TxnMode) && !IsElleKind)
            throw new ScenarioException($"'workload.txn_mode' applies only to the append, rw and predicate kinds, but kind is '{Kind}'");

        if (ElleKeyDistribution is not ("" or "uniform" or "exponential"))
            throw new ScenarioException($"'workload.elle_key_distribution' must be 'uniform' or 'exponential', got '{ElleKeyDistribution}'");

        if (!string.IsNullOrEmpty(ElleKeyDistribution) && !IsElleKind)
            throw new ScenarioException(
                $"'workload.elle_key_distribution' applies only to the append, rw and predicate kinds, but kind is '{Kind}'");

        if (RwKeys < 0 || RwMaxWritesPerKey < 0 || RwMaxTxnLength < 0)
            throw new ScenarioException(
                "'workload.rw_keys', 'workload.rw_max_writes_per_key' and 'workload.rw_max_txn_length' " +
                $"must be >= 0 (0 = workload default), got {RwKeys}, {RwMaxWritesPerKey}, {RwMaxTxnLength}");

        if (RwKeyType is not ("" or "int64" or "string" or "numeric"))
            throw new ScenarioException($"'workload.rw_key_type' must be 'int64', 'string' or 'numeric', got '{RwKeyType}'");

        if (RwAccess is not ("" or "pk" or "secondary" or "index" or "join"))
            throw new ScenarioException($"'workload.rw_access' must be 'pk', 'secondary', 'index' or 'join', got '{RwAccess}'");

        bool rwSettings = RwKeys > 0 || RwMaxWritesPerKey > 0 || RwMaxTxnLength > 0
            || !string.IsNullOrEmpty(RwKeyType) || !string.IsNullOrEmpty(RwAccess);
        if (Kind != "rw" && rwSettings)
            throw new ScenarioException($"'workload.rw_*' settings apply only to 'workload.kind: rw', but kind is '{Kind}'");

        if (Kind == "rw" && TxnMode == "pipeline" && RwAccess is "secondary" or "index")
            throw new ScenarioException(
                "'workload.txn_mode: pipeline' sends every statement before any answer returns, so a write located by a " +
                $"secondary column cannot be pipelined; use 'workload.rw_access' pk or join, got '{RwAccess}'");

        if (PredicateGroups < 0 || PredicateGroupSize < 0 || PredicateMaxWritesPerGroup < 0 || PredicateMaxTxnLength < 0)
            throw new ScenarioException(
                "'workload.predicate_groups', 'workload.predicate_group_size', 'workload.predicate_max_writes_per_group' and " +
                $"'workload.predicate_max_txn_length' must be >= 0 (0 = workload default), got {PredicateGroups}, {PredicateGroupSize}, " +
                $"{PredicateMaxWritesPerGroup}, {PredicateMaxTxnLength}");

        if (PredicateGroupSize == 1)
            throw new ScenarioException("'workload.predicate_group_size' must be >= 2 (a predicate needs keys to select among), got 1");

        if (PredicateRead is not ("" or "index" or "scan" or "range"))
            throw new ScenarioException($"'workload.predicate_read' must be 'index', 'scan' or 'range', got '{PredicateRead}'");

        bool predicateSettings = PredicateGroups > 0 || PredicateGroupSize > 0 || PredicateMaxWritesPerGroup > 0
            || PredicateMaxTxnLength > 0 || !string.IsNullOrEmpty(PredicateRead);
        if (Kind != "predicate" && predicateSettings)
            throw new ScenarioException($"'workload.predicate_*' settings apply only to 'workload.kind: predicate', but kind is '{Kind}'");

        if (StopAfterCompleted < 0)
            throw new ScenarioException($"'workload.stop_after_completed' must be >= 0 (0 = run the whole duration), got {StopAfterCompleted}");

        if (Tokens < 0)
            throw new ScenarioException($"'workload.tokens' must be >= 0 (0 = workload default), got {Tokens}");

        if (Kind != "tokens" && Tokens > 0)
            throw new ScenarioException($"'workload.tokens' applies only to 'workload.kind: tokens', but kind is '{Kind}'");

        if (AppendKeys < 0 || AppendMaxWritesPerKey < 0 || AppendMaxTxnLength < 0)
            throw new ScenarioException(
                "'workload.append_keys', 'workload.append_max_writes_per_key' and 'workload.append_max_txn_length' " +
                $"must be >= 0 (0 = workload default), got {AppendKeys}, {AppendMaxWritesPerKey}, {AppendMaxTxnLength}");

        // Said at read time: an append knob on another shape is ignored, so a scenario that sets one is
        // a scenario that believes it tests something it does not.
        if (Kind != "append" && (AppendKeys > 0 || AppendMaxWritesPerKey > 0 || AppendMaxTxnLength > 0))
            throw new ScenarioException(
                $"'workload.append_*' settings apply only to 'workload.kind: append', but kind is '{Kind}'");

        if (string.IsNullOrWhiteSpace(Database) || Database is "default" or "system")
            throw new ScenarioException($"'workload.database' must be a non-empty, non-reserved name, got '{Database}'");

        if (Rows < 1)
            throw new ScenarioException($"'workload.rows' must be >= 1, got {Rows}");

        if (Tables < 1)
            throw new ScenarioException($"'workload.tables' must be >= 1, got {Tables}");

        // An empty table is created, never read, and never splits, so the run would test a smaller
        // placement than the scenario claims — and say nothing about it.
        if (Tables > Rows)
            throw new ScenarioException(
                $"'workload.tables' ({Tables}) must not exceed 'workload.rows' ({Rows}); every table needs at least one row");

        if (Kind == "fanout" && Tables < 2)
            throw new ScenarioException(
                $"'workload.kind: fanout' moves each transfer between two different tables, so 'workload.tables' must be >= 2, got {Tables}");

        if (Mode is not ("open" or "closed"))
            throw new ScenarioException($"'workload.mode' must be 'open' or 'closed', got '{Mode}'");

        if (ReadPercent + WritePercent != 100)
            throw new ScenarioException(
                $"'workload.read_percent' + 'workload.write_percent' must equal 100, got {ReadPercent} + {WritePercent}");

        if (Locking is not ("" or "optimistic" or "pessimistic"))
            throw new ScenarioException($"'workload.locking' must be 'optimistic' or 'pessimistic', got '{Locking}'");

        if (!string.IsNullOrWhiteSpace(RoutingMode)
            && !RoutingMode.Equals("off", StringComparison.OrdinalIgnoreCase)
            && !RoutingMode.Equals("learned", StringComparison.OrdinalIgnoreCase)
            && !RoutingMode.Equals("auto", StringComparison.OrdinalIgnoreCase))
            throw new ScenarioException(
                $"'workload.routing_mode' must be 'off', 'learned' or 'auto', got '{RoutingMode}'");

        if (Isolation is not ("" or "read_committed" or "serializable"))
            throw new ScenarioException($"'workload.isolation' must be 'read_committed' or 'serializable', got '{Isolation}'");

        if (Workers < 1)
            throw new ScenarioException($"'workload.workers' must be >= 1, got {Workers}");

        if (NodeMetrics && string.IsNullOrWhiteSpace(MetricsInterval))
            throw new ScenarioException("'workload.metrics_interval' must be a duration such as 5s when node metrics are collected");
    }
}
