/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

namespace Caraxes.Core.Editions;

/// <summary>One state that the editions of a lane can be in.</summary>
public enum EditionPhaseKind
{
    /// <summary>One edition: no migration, or a completion or a rollback that reached its first step.</summary>
    Stable,

    /// <summary>Two editions take requests.</summary>
    Active,

    /// <summary>The deadline closed the previous edition: only requests that name the new edition run.</summary>
    Closed,
}

/// <summary>
/// A state and the time during which the lane can have been in it. It opens when the statement that leads to it is sent,
/// and it closes when a statement that ended it has answered. Between the two, this state and the next one are both
/// possible, and a request gets the benefit of the doubt.
/// </summary>
public sealed class EditionSpan
{
    public required EditionPhaseKind Kind { get; init; }

    /// <summary>The only edition (<see cref="EditionPhaseKind.Stable"/>), or the previous edition.</summary>
    public required string Edition { get; init; }

    public required EditionShape Shape { get; init; }

    /// <summary>The new edition of a migration; null when the span is stable.</summary>
    public string? NewEdition { get; init; }

    public EditionShape? NewShape { get; init; }

    public required double From { get; init; }

    public double To { get; set; } = double.PositiveInfinity;

    public bool Open => double.IsPositiveInfinity(To);

    public override string ToString() => Kind == EditionPhaseKind.Stable ? $"Stable({Edition})" : $"{Kind}({Edition}, {NewEdition})";
}

/// <summary>What a request named: an edition (or none), a relation, and the columns and indexes it used.</summary>
public sealed record EditionRequest(string? Edition, string Object, IReadOnlyList<string> Names);

/// <summary>
/// The states of one lane over the run, and the judge of every answer: a request that ran from <c>inv</c> to <c>ok</c> may
/// have met any state whose span overlaps that time. An answer that no such state explains is a finding: a retired
/// edition that still takes a request on one node, a new edition that is refused after its COMMIT answered, or a name that
/// resolves in the wrong edition.
/// </summary>
public sealed class EditionTimeline
{
    public const string NotSelectable = "CADB0853";

    public const string DeadlinePassed = "CADB0858";

    public const string UnknownTable = "CADB0011";

    public const string UnknownColumn = "CADB0404";

    public const string UnknownIndex = "CADB0405";

    private readonly Lock gate = new();

    private readonly List<EditionSpan> spans = [];

    public EditionSpan Open(EditionSpan span)
    {
        lock (gate)
            spans.Add(span);
        return span;
    }

    public void Close(EditionSpan span, double at)
    {
        lock (gate)
            if (span.Open)
                span.To = at;
    }

    /// <summary>Closes every open span except <paramref name="keep"/>: its statement answered, so no other state is left.</summary>
    public void CloseOthers(EditionSpan keep, double at)
    {
        lock (gate)
            foreach (EditionSpan span in spans)
                if (span != keep && span.Open)
                    span.To = at;
    }

    public IReadOnlyList<EditionSpan> OpenSpans()
    {
        lock (gate)
            return spans.Where(s => s.Open).ToList();
    }

    public IReadOnlyList<EditionSpan> Possible(double inv, double ok)
    {
        lock (gate)
            return spans.Where(s => s.From <= ok && s.To >= inv).ToList();
    }

    /// <summary>The shapes in which <paramref name="span"/> looks up the names of a request of
    /// <paramref name="edition"/>, in order, or the code that refuses the request.</summary>
    public static (IReadOnlyList<EditionShape> Shapes, string? Refusal) Resolve(EditionSpan span, string? edition)
    {
        bool none = edition is null;
        bool previous = string.Equals(edition, span.Edition, StringComparison.OrdinalIgnoreCase);
        bool isNew = !none && span.NewEdition is not null && string.Equals(edition, span.NewEdition, StringComparison.OrdinalIgnoreCase);

        return span.Kind switch
        {
            EditionPhaseKind.Stable => none || previous ? ([span.Shape], null) : ([], NotSelectable),
            EditionPhaseKind.Active => none ? ([span.Shape, span.NewShape!], null)
                : previous ? ([span.Shape], null)
                : isNew ? ([span.NewShape!], null) : ([], NotSelectable),
            _ => none || previous ? ([], DeadlinePassed) : isNew ? ([span.NewShape!], null) : ([], NotSelectable),
        };
    }

    /// <summary>The shape in which the request finds its relation in <paramref name="span"/>, and the refusal when it finds
    /// none, or when that shape lacks a name that the request used.</summary>
    public static (EditionShape? Shape, string? Refusal) Bind(EditionSpan span, EditionRequest request)
    {
        (IReadOnlyList<EditionShape> shapes, string? refusal) = Resolve(span, request.Edition);
        if (refusal is not null)
            return (null, refusal);

        EditionShape? shape = shapes.FirstOrDefault(s => s.Objects.Contains(request.Object));
        if (shape is null)
            return (null, UnknownTable);

        foreach (string name in request.Names)
        {
            if (name.StartsWith("ed_ix_", StringComparison.Ordinal))
            {
                if (name != EditionShape.AmountIndex && name != shape.WriteIndex)
                    return (null, UnknownIndex);
            }
            else if (!shape.Columns.Contains(name))
            {
                return (null, UnknownColumn);
            }
        }

        return (shape, null);
    }

    /// <summary>The shapes that a successful answer may have; empty when every possible state refuses the request.</summary>
    public IReadOnlyList<EditionShape> ShapesOf(EditionRequest request, double inv, double ok) =>
        Possible(inv, ok).Select(s => Bind(s, request).Shape).Where(s => s is not null).Select(s => s!).Distinct().ToList();

    /// <summary>Whether a possible state refuses the request with <paramref name="code"/>.</summary>
    public bool Explains(string code, EditionRequest request, double inv, double ok) =>
        Possible(inv, ok).Any(s => Bind(s, request).Refusal == code);

    /// <summary>
    /// Whether the edition that a transaction got at its first statement explains the refusal of a later one. The first
    /// statement binds the transaction, also when it named no edition, and the transaction keeps that edition when a
    /// completion retires it or a deadline closes it.
    /// </summary>
    /// <param name="firstOk">When the first statement of the transaction answered.</param>
    public bool ExplainsBound(string code, EditionRequest request, double firstInv, double firstOk, double ok) =>
        Possible(firstInv, firstOk)
            .Where(s => Bind(s, request).Shape is not null)
            .Select(s => request.Edition ?? s.Edition)
            .Any(bound => Possible(firstInv, ok).Any(s => Resolve(s, bound).Refusal == code));

    /// <summary>Whether the request ran while the COMMIT of an edition block took effect: the state with one edition and the
    /// migration from it were both possible, and the request is right in both.</summary>
    public bool CrossesCommit(EditionRequest request, double inv, double ok)
    {
        IReadOnlyList<EditionSpan> possible = Possible(inv, ok);
        return possible.Any(before => before.Kind == EditionPhaseKind.Stable && Bind(before, request).Shape is not null
            && possible.Any(after => after.Kind == EditionPhaseKind.Active && after.Edition == before.Edition && Bind(after, request).Shape is not null));
    }

    /// <summary>Whether a possible state refuses a write of the request because its values belong to another edition. A
    /// request with no edition that uses the new name of a renamed table writes as the previous edition does, so the
    /// database computes the <c>USING</c> columns and refuses a value for them.</summary>
    public bool ExplainsValueRefusal(EditionRequest request, double inv, double ok) =>
        request.Edition is null && Possible(inv, ok).Any(s => s.Kind == EditionPhaseKind.Active && Bind(s, request).Shape is { } shape && shape == s.NewShape && shape != s.Shape);

    /// <summary>Whether <paramref name="code"/> is one that only the editions of the lane explain.</summary>
    public static bool IsEditionCode(string code) => code is NotSelectable or DeadlinePassed or UnknownTable or UnknownColumn or UnknownIndex;

    public string Describe(double inv, double ok) => string.Join(" | ", Possible(inv, ok).Select(s => s.ToString()));
}
