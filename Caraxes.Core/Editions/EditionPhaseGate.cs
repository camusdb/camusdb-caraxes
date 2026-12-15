/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Cluster;

namespace Caraxes.Core.Editions;

/// <summary>A migration that reached the phase a fault waits for.</summary>
/// <param name="Runner">The node that runs the statement of the phase.</param>
public sealed class EditionMeeting
{
    public required string Phase { get; init; }

    public required string Lane { get; init; }

    public required NodePlan Runner { get; init; }

    public required string Statement { get; init; }

    /// <summary>The node that the fault hit, and when its injection started and took effect, on the driver's clock.</summary>
    public string? Victim { get; set; }

    public double? InjectInv { get; set; }

    public double? InjectOk { get; set; }

    /// <summary>When the statement was sent and when it ended, with an answer or without.</summary>
    public double? StatementInv { get; set; }

    public double? StatementEnd { get; set; }

    /// <summary>The fault took effect while the statement ran. A kill ends the statement before docker answers, so the
    /// injection and the statement must overlap, and the statement need not last until the injection answered.</summary>
    public bool Hit => InjectOk is double at && StatementInv <= at && StatementEnd >= InjectInv;
}

/// <summary>
/// Where an <c>edition-phase</c> fault and a migration meet. The COMMIT of a block takes less than 100 ms, and a completion
/// about 300 ms, so a fault at a fixed time almost never lands in one. The fault waits here for the phase; the migration
/// wakes it immediately before it sends the statement.
/// </summary>
public sealed class EditionPhaseGate
{
    public static readonly IReadOnlyList<string> Phases = ["fill", "commit", "active", "complete", "rollback"];

    private readonly Lock gate = new();

    private readonly List<(string Phase, TaskCompletionSource<EditionMeeting> Waiter)> waiting = [];

    private readonly List<EditionMeeting> meetings = [];

    public Func<double> Now { get; init; } = () => 0;

    public IReadOnlyList<EditionMeeting> Meetings
    {
        get
        {
            lock (gate)
                return meetings.ToList();
        }
    }

    /// <summary>Waits until a migration reaches <paramref name="phase"/>; null when none did in <paramref name="wait"/>.</summary>
    public async Task<EditionMeeting?> WaitAsync(string phase, TimeSpan wait, CancellationToken cancellationToken)
    {
        TaskCompletionSource<EditionMeeting> waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
            waiting.Add((phase, waiter));

        Task first = await Task.WhenAny(waiter.Task, Task.Delay(wait, cancellationToken)).ConfigureAwait(false);
        lock (gate)
            waiting.RemoveAll(w => w.Waiter == waiter);
        if (first != waiter.Task && !waiter.Task.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        return await waiter.Task.ConfigureAwait(false);
    }

    /// <summary>Wakes one fault that waits for <paramref name="phase"/>. Returns null when none waits.</summary>
    public EditionMeeting? Meet(string phase, string lane, NodePlan runner, string statement)
    {
        lock (gate)
        {
            int i = waiting.FindIndex(w => w.Phase == phase);
            if (i < 0)
                return null;
            EditionMeeting meeting = new() { Phase = phase, Lane = lane, Runner = runner, Statement = statement };
            TaskCompletionSource<EditionMeeting> waiter = waiting[i].Waiter;
            waiting.RemoveAt(i);
            meetings.Add(meeting);
            waiter.SetResult(meeting);
            return meeting;
        }
    }
}
