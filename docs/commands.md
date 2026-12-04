# Commands

[Back to the README](../README.md). Terms: [glossary](glossary.md).

Run each command from the repository root:

```bash
dotnet run --project Caraxes -- <command> [options]
```

| Command | What it does |
|---|---|
| `up --spec <file>` | Builds the node image, starts the cluster, and waits until each node is ready. |
| `status --spec <file>` | Shows the health of each node and the placement table. |
| `logs --spec <file> --node <name>` | Prints the last log lines of one node (`--tail`, default 200). |
| `down --spec <file>` | Stops the cluster. Removes its containers, network, and volumes. |
| `run --scenario <file>` | Runs one complete scenario. |
| `matrix --matrix <file>` | Runs many scenarios. See [Matrix sweeps](matrix.md). |
| `leader-balance --spec <file>` | Tests the leader balancer. See [Leader-balance test](leader-balance.md). |
| `check-ddl --scenario <file> --run <dir>` | Checks a DDL history again, with no cluster. See [Transactional DDL](ddl.md). |

Example:

```bash
dotnet run --project Caraxes -- up     --spec scenarios/cluster-3.yml
dotnet run --project Caraxes -- status --spec scenarios/cluster-3.yml
dotnet run --project Caraxes -- logs   --spec scenarios/cluster-3.yml --node camus2
dotnet run --project Caraxes -- down   --spec scenarios/cluster-3.yml
```

## Options

| Option | Commands | Meaning |
|---|---|---|
| `--run-root <dir>` | all | The directory for the results. Default: `./runs`. |
| `--skip-build` | `up`, `run`, `leader-balance` | Use the existing image. Do not build it again from the CamusDB checkout. Caraxes ignores this option when it must make a new certificate. |
| `--ready-timeout <s>` | `up` | The time to wait for all nodes to be ready. Default: 180 s. |
| `--keep-volumes` | `down` | Keep the data volumes, so that a later `up` starts with the same data. |
| `--tag <t>` | `run` | Add `-<t>` to the name of the run directory. Repeated runs of one scenario then keep their results apart. |
| `--correctness-only` | `run`, `matrix` | Do not fail the run on the recovery rules. Report them as NOT GRADED. Use it on a machine whose speed is not known. See [Checks](checks.md#fault-recovery). |
| `--cell <names>` | `matrix` | Run only these cells. |
| `--list-cells` | `matrix` | Print the cell names and stop. |
| `--all` | `check-ddl` | Print all messages, not only the first five of each class. |

## What `up` does

1. It makes a new development TLS certificate if the node count or the subnet changed.
2. It builds the node image.
3. It writes a `config.yml` for each node and a Docker Compose file under `runs/<name>/`.
4. It starts the nodes.
5. It polls `GET /v1/cluster/health` until each node reports ready.

## What `run` does

1. It starts the cluster, as `up` does.
2. It loads the dataset with `CamusDB.Workload init`.
3. It runs the measured workload with `CamusDB.Workload run`. The faults of the `nemesis:` block run at the same time.
4. It collects the results and writes the verdict.
5. It removes the cluster, unless the scenario sets `teardown: false`.

The workload runs in a container on the Docker network of the cluster. It connects to the nodes over TLS by their
container names, so the host needs no certificate changes.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | PASS. For `matrix`: all cells passed. |
| 1 | FAIL, or an error during the run. |
| 2 | The spec or scenario file is not valid. |
| 130 | Interrupted with Ctrl+C. |

## Where the results go

A scenario run writes to `runs/scenarios/<name>/`, or to `runs/scenarios/<name>-<tag>/` with `--tag`:

| Path | Contents |
|---|---|
| `scenario.json` | The verdict, with all findings. |
| `analysis.md` | The analysis of each fault: error rate, progress, recovery time. |
| `timeline.jsonl` | Each fault injection and heal. |
| `node-health.csv`, `memory-samples.csv` | Samples of node health and container memory during the run. |
| `post-run/` | Files that Caraxes collects from each node after the run. |
| `artifacts/run/` | The workload results: `summary.json`, `intervals.csv` (one line for each second), `reconciliation.json`, `run-meta.json`, the node logs (`node-log-camusN.txt`), and the files of each check. |

The node configuration and the crash dumps of a scenario cluster are under `runs/clusters/<name>/`. See
[Scenario files](scenarios.md#crash-dumps).
