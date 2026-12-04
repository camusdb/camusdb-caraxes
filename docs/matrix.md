# Matrix sweeps

[Back to the README](../README.md). Terms: [glossary](glossary.md).

A matrix file runs many variants of one scenario. Each variant is a *cell*. The cells are all the combinations of the
values in the `axes:` block.

```bash
dotnet run --project Caraxes -- matrix --matrix scenarios/matrix-resilience.yml
```

```yaml
name: resilience
cluster: { name: mx, nodes: 3 }       # the base scenario: cluster, workload, checks
workload: { rows: 20000, duration: 60s }
checks: { max_recovery_seconds: 45 }
axes:
  locking: [optimistic, pessimistic]
  nemesis:                            # named fault presets
    - name: none
    - name: kill
      seed: 7
      events:
        - { at: 20s, fault: kill, target: random, duration: 20s }
```

This file gives 2 × 2 = 4 cells.

| Axis | Sets |
|---|---|
| `locking` | `cluster.locking` |
| `isolation` | `cluster.isolation` |
| `txn_mode` | `workload.txn_mode` |
| `nodes` | `cluster.nodes` |
| `sharding` | `cluster.key_range_sharding` |
| `parallelism` | `cluster.max_query_parallelism` |
| `workers` | `workload.workers` |
| `nemesis` | The `nemesis:` block, from a list of named presets. |

How it runs:

- All cells use one image, built one time.
- The cells run one after the other, as normal scenarios. Thus, a cell gives the same result as the same scenario
  written by hand.
- The exit code is not zero if a cell failed.

Results go to `runs/matrix/<name>/`:

| Path | Contents |
|---|---|
| `matrix-report.md` | One line for each cell: the verdict, the maximum recovery time, the latency increase, and for Elle cells the committed transactions, the measured seconds, and the Elle verdict. |
| `matrix.json` | The same data as JSON. |
| `cells/` | The full results of each cell. |

Options:

- `--list-cells` prints the cell names and stops.
- `--cell <names>` runs only the named cells. A CI workflow uses it to run one cell in each job.
- `--correctness-only` does not fail a cell on the recovery rules.

The Elle matrix files are described in [Elle](elle.md#matrix-files-and-workflows).
