/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Cluster;
using Caraxes.Core.Editions;

namespace Caraxes.Core.Nemesis;

/// <summary>
/// Kills, freezes or cuts off a node while an edition migration is in one phase: the fill of a column, the COMMIT of the
/// block, the time when both editions are live, the completion, or the rollback. The fault waits for a migration of the
/// <c>editions:</c> block to reach the phase (<see cref="EditionPhaseGate"/>, up to <c>kill_wait_seconds</c>), then it hits
/// the node that runs the statement (<c>victim: runner</c>) or another one (<c>victim: other</c>), which can be the schema
/// leader. The event's target names no node. When no migration reaches the phase, the fault hits nothing and its injection
/// fails.
/// </summary>
public sealed class EditionPhaseFault : IFault, ITargetChoosingFault
{
    public static readonly IReadOnlyList<string> Actions = ["kill", "pause", "partition"];

    public static readonly IReadOnlyList<string> Victims = ["runner", "other"];

    private readonly NemesisContext context;

    private readonly string phase;

    private readonly string victim;

    private readonly TimeSpan wait;

    private readonly IFault action;

    private readonly Random rng;

    private string? lastOutcome;

    public EditionPhaseFault(NemesisContext context, string phase, string action, string victim, TimeSpan wait, int seed)
    {
        this.context = context;
        this.phase = phase;
        this.victim = victim;
        this.wait = wait;
        rng = new Random(seed);
        this.action = action switch
        {
            "pause" => new PauseFault(),
            "partition" => new PartitionFault(),
            _ => new KillFault(),
        };
    }

    public string Kind => "edition-phase";

    public NodePlan? Chosen { get; private set; }

    public bool Healable => true;

    public string Describe(NodePlan target) => lastOutcome ?? $"{action.Kind} the {victim} of an edition migration in its {phase} phase";

    /// <summary>The time from the meeting to the injection. A statement that runs for seconds is hit at a random point. A
    /// short one is hit at once, because the docker command itself takes longer than the statement.</summary>
    private int DelayMs() => phase switch
    {
        "fill" => rng.Next(50, 900),
        "active" => rng.Next(0, 1000),
        "commit" => 0,
        _ => rng.Next(0, 120),
    };

    public async Task InjectAsync(NodePlan target, ClusterPlan plan, CancellationToken cancellationToken)
    {
        Chosen = null;
        if (context.EditionGate is not EditionPhaseGate gate)
            throw new NemesisException("edition-phase hit nothing: the scenario runs no editions block");

        EditionMeeting? meeting = await gate.WaitAsync(phase, wait, cancellationToken).ConfigureAwait(false)
            ?? throw new NemesisException($"edition-phase hit nothing: no migration reached its {phase} phase in {wait.TotalSeconds:0} s");

        NodePlan[] others = plan.Nodes.Where(n => n.Index != meeting.Runner.Index).ToArray();
        NodePlan node = victim == "runner" || others.Length == 0 ? meeting.Runner : others[rng.Next(others.Length)];
        int delay = DelayMs();
        if (delay > 0)
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

        Chosen = node;
        meeting.Victim = node.Name;
        meeting.InjectInv = gate.Now();
        await action.InjectAsync(node, plan, cancellationToken).ConfigureAwait(false);
        meeting.InjectOk = gate.Now();
        lastOutcome = $"{action.Kind} {node.Name} ({victim}) in the {phase} phase of {meeting.Lane}, which {meeting.Runner.Name} runs: {meeting.Statement}";
    }

    public async Task HealAsync(NodePlan target, ClusterPlan plan, CancellationToken cancellationToken)
    {
        if (Chosen is not NodePlan node)
            return;
        await action.HealAsync(node, plan, cancellationToken).ConfigureAwait(false);
    }
}
