# Leader-balance test

[Back to the README](../README.md). Terms: [glossary](glossary.md).

The leader balancer of CamusDB moves partition leadership so that each node leads a fair share. The `leader-balance`
command tests it directly:

```bash
dotnet run --project Caraxes -- leader-balance --spec scenarios/leader-balance.yml
```

The test does these steps:

1. It starts the cluster and measures how the leadership is spread. Each node reports the partitions that it leads
   with the `LeaderLocal` flag of `GET /v1/cluster/placement`.
2. It kills the node that leads the most partitions. The other nodes take its partitions.
3. It restarts the node.
4. It watches whether the balancer moves leadership back to the restarted node.

The test passes when the restarted node gets back at least half of its fair share, and the spread is almost even again.
With the balancer off, the restarted node leads no partitions. Thus, the test checks the balancer, not only the
election.

Results: `leader-balance.md`, and `leaders.jsonl` with one line for each poll.
