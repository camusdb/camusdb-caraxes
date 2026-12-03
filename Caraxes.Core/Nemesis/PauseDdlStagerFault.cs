/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Diagnostics;
using Caraxes.Core.Cluster;
using Caraxes.Core.Ddl;

namespace Caraxes.Core.Nemesis;

/// <summary>
/// Freezes (SIGSTOP, as <see cref="PauseFault"/>) the node of a DDL migration that has staged a constraint on a shared
/// table and not sent COMMIT yet, so the transaction holds the DDL lock with its constraint in force when its node
/// stops renewing the lock's lease. The event's target names no node: the fault asks the DDL driver for such a
/// migration until it finds one (<see cref="NemesisContext.DdlStager"/>, up to <c>kill_wait_seconds</c>) and freezes
/// that migration's node, which the timeline records as the event's node (<see cref="ITargetChoosingFault"/>). When
/// none shows up it freezes nothing and the injection fails, so no fault window opens. The heal thaws the node it froze.
/// Each freeze and thaw goes to the DDL history as a note. The case it makes: the lease lapses, another node's migration
/// takes the lock while the frozen transaction's staged constraint is still in the shared schema, and the frozen
/// transaction's COMMIT is refused after the thaw (vorpal 1ea127ee).
/// </summary>
public sealed class PauseDdlStagerFault : IFault, ITargetChoosingFault
{
    private readonly NemesisContext context;

    private readonly TimeSpan wait;

    private NodePlan? frozen;

    private string? lastOutcome;

    public PauseDdlStagerFault(NemesisContext context, TimeSpan wait)
    {
        this.context = context;
        this.wait = wait;
    }

    public string Kind => "pause-ddl-stager";

    public NodePlan? Chosen { get; private set; }

    public bool Healable => true;

    public string Describe(NodePlan target) => lastOutcome ?? "SIGSTOP the node of a DDL migration with a staged constraint";

    public async Task InjectAsync(NodePlan target, ClusterPlan plan, CancellationToken cancellationToken)
    {
        frozen = null;
        Chosen = null;
        Stopwatch timer = Stopwatch.StartNew();
        if (context.DdlStager is null)
            throw new NemesisException("pause-ddl-stager froze nothing: the scenario runs no ddl block");

        while (true)
        {
            if (context.DdlStager() is (string nodeName, long id, string sql)
                && plan.Nodes.FirstOrDefault(n => n.Name == nodeName) is NodePlan node)
            {
                await ProcessRunner.RunCheckedAsync("docker", ["pause", node.ContainerName], cancellationToken: cancellationToken).ConfigureAwait(false);
                frozen = node;
                Chosen = node;
                lastOutcome = $"SIGSTOP {node.ContainerName}: m{id} holds staged '{sql}' there";
                Note($"pause-ddl-stager froze {node.Name}: m{id} had staged '{sql}' and not sent COMMIT");
                return;
            }

            if (timer.Elapsed > wait)
            {
                string nothing = $"pause-ddl-stager froze nothing: no migration held a staged constraint for {wait.TotalSeconds:0} s";
                Note(nothing);
                throw new NemesisException(nothing);
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task HealAsync(NodePlan target, ClusterPlan plan, CancellationToken cancellationToken)
    {
        if (frozen is not NodePlan node)
            return;

        await ProcessRunner.RunCheckedAsync("docker", ["unpause", node.ContainerName], cancellationToken: cancellationToken).ConfigureAwait(false);
        Note($"pause-ddl-stager thawed {node.Name}");
        frozen = null;
    }

    private void Note(string text)
    {
        if (context.DdlHistory is DdlHistory history)
            history.Add(new DdlNoteRecord { Time = context.DdlNow?.Invoke() ?? 0, Text = text });
    }
}
