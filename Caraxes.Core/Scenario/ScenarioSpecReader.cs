/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Collections;
using Caraxes.Core.Cluster;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Caraxes.Core.Scenario;

/// <summary>
/// Reads and validates a <see cref="ScenarioSpec"/> from YAML, rejecting unknown keys at every
/// level (root, <c>cluster:</c>, <c>workload:</c>). A misspelled key in a test scenario silently
/// falls back to a default, which invalidates the very run it was meant to shape — so it is an
/// error, not a warning.
/// </summary>
public static class ScenarioSpecReader
{
    private static readonly HashSet<string> AllowedRootKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "cluster", "workload", "nemesis", "checks", "teardown", "settle_seconds",
        "capture_node_logs", "node_log_tail", "drain_observation_seconds", "drain_observation_interval_seconds",
        "precondition_device_gb", "elle", "backup_verify", "schema_verify", "ddl", "editions",
    };

    private static readonly HashSet<string> AllowedDdlKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "database", "start_after", "run_for", "migrators", "observers_per_node", "observer_pause_ms", "writers", "writer_pause_ms",
        "autocommit", "autocommit_pause_ms", "autocommit_big_rows", "rollback_percent", "abandon_percent",
        "statement_timeout_seconds", "probe_timeout_seconds", "retries", "templates", "chain_lanes", "chain_length",
        "swap_slots", "rename_slots", "keep_slots", "keep_rows", "fill_rows", "fill_cap", "shared_index_slots",
        "shared_table", "shared_column", "object_slots", "object_kinds", "constraint_kinds", "stage_hold_ms", "setting_flips", "branch_every",
        "converge_timeout_seconds", "stable_seconds", "require", "fail_on", "max_stall_seconds",
    };

    private static readonly HashSet<string> AllowedEditionsKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "lanes", "share_workload_database", "rows", "writers", "readers", "writer_pause_ms", "reader_pause_ms", "start_after", "run_for",
        "statement_timeout_seconds", "ddl_timeout_seconds", "stable_ms", "active_min_ms", "active_max_ms", "changes", "endings",
        "deadline_seconds", "deadline_grace_seconds", "quiet_ms", "stuck_seconds", "max_stall_seconds", "converge_timeout_seconds",
        "tolerate", "require",
    };

    private static readonly HashSet<string> AllowedSchemaVerifyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "converge_timeout_seconds", "stable_seconds", "probe_rows", "query_timeout_seconds", "require_resume", "max_workload_errors",
        "indexes", "columns", "foreign_keys", "assertions",
    };

    private static readonly HashSet<string> AllowedBackupVerifyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "final_incremental", "restore", "boot", "require_unbroken_chain", "restore_timeout_seconds",
    };

    private static readonly HashSet<string> AllowedElleKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "enabled", "jar", "image", "plots", "consistency_models", "anomalies", "cycle_search_timeout_ms", "heap_mb", "gated",
    };

    private static readonly HashSet<string> AllowedChecksKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "max_recovery_seconds", "require_recovery", "require_progress_under_fault", "require_node_health",
        "require_no_divergent_apply", "require_no_stale_base_commit", "grade_recovery",
        "min_recovered_throughput_fraction", "min_throughput_under_fault_fraction",
        "require_client_headroom", "require_cluster_facts", "require_quiet_host", "require_spread_leadership",
        "require_split", "split_tables", "require_replica_move", "min_committed_txns",
    };

    private static readonly HashSet<string> AllowedNemesisKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "seed", "events", "random",
    };

    private static readonly HashSet<string> AllowedWorkloadKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "kind", "database", "seed", "rows", "tables", "payload_bytes", "batch", "mode", "target_ops", "workers",
        "read_percent", "write_percent", "writes_per_transaction", "duration", "warmup", "drain",
        "connections", "max_in_flight", "locking", "isolation", "no_auto_prepare", "request_timeout",
        "expect_faults", "reconcile_timeout", "scan_probe_interval", "node_metrics", "metrics_interval", "cluster_facts", "gateway",
        "routing_mode",
        "connection_options", "pipeline", "client_round_trip_profile", "env",
        "scan_probe_timeout",
        "append_keys", "append_max_writes_per_key", "append_max_txn_length",
        "txn_mode", "elle_key_distribution", "stop_after_completed",
        "rw_keys", "rw_max_writes_per_key", "rw_max_txn_length", "rw_key_type", "rw_access",
        "predicate_groups", "predicate_group_size", "predicate_max_writes_per_group", "predicate_max_txn_length", "predicate_read",
        "tokens",
        "tpch_scale", "tpch_queries", "tpch_load_connections",
        "tpcc_warehouses", "tpcc_scale", "tpcc_load_connections",
    };

    public static ScenarioSpec ReadFile(string path)
    {
        if (!File.Exists(path))
            throw new ScenarioException($"scenario not found: {path}");

        return Read(File.ReadAllText(path));
    }

    public static ScenarioSpec Read(string yml)
    {
        RejectUnknownKeys(yml);

        IDeserializer deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build();

        ScenarioSpec spec;
        try
        {
            spec = deserializer.Deserialize<ScenarioSpec>(yml) ?? new ScenarioSpec();
        }
        catch (Exception e)
        {
            throw new ScenarioException($"scenario is not valid YAML: {e.Message}");
        }

        spec.Validate();
        return spec;
    }

    private static void RejectUnknownKeys(string yml)
    {
        if (string.IsNullOrWhiteSpace(yml))
            throw new ScenarioException("scenario is empty");

        IDeserializer raw = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build();

        Dictionary<string, object>? root;
        try
        {
            root = raw.Deserialize<Dictionary<string, object>>(yml);
        }
        catch (Exception e)
        {
            throw new ScenarioException($"scenario is not valid YAML: {e.Message}");
        }

        if (root is null)
            throw new ScenarioException("scenario is empty");

        RejectSection(root, null, AllowedRootKeys, "scenario");
        RejectNested(root, "cluster", ClusterSpecReader.AllowedRootKeys);
        RejectNested(root, "workload", AllowedWorkloadKeys);
        RejectNested(root, "nemesis", AllowedNemesisKeys);
        RejectNested(root, "checks", AllowedChecksKeys);
        RejectNested(root, "elle", AllowedElleKeys);
        RejectNested(root, "backup_verify", AllowedBackupVerifyKeys);
        RejectNested(root, "schema_verify", AllowedSchemaVerifyKeys);
        RejectNested(root, "ddl", AllowedDdlKeys);
        RejectNested(root, "editions", AllowedEditionsKeys);
    }

    private static void RejectNested(Dictionary<string, object> root, string section, HashSet<string> allowed)
    {
        if (!root.TryGetValue(section, out object? raw) || raw is null)
            return;

        if (raw is not IDictionary dict)
            throw new ScenarioException($"'{section}' must be a mapping of option names to values");

        RejectSection(dict, section, allowed, section);
    }

    private static void RejectSection(IDictionary dict, string? section, HashSet<string> allowed, string label)
    {
        foreach (object key in dict.Keys)
        {
            string name = key.ToString() ?? "";
            if (!allowed.Contains(name))
            {
                string prefix = section is null ? "" : $"{section}.";
                throw new ScenarioException(
                    $"unknown {label} option '{prefix}{name}'; allowed keys: " +
                    string.Join(", ", allowed.OrderBy(k => k)));
            }
        }
    }
}
