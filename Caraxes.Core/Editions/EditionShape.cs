/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Globalization;
using System.Text.Json;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Editions;

/// <summary>
/// The names and types that one edition gives to the objects of a lane. Every column of a row except <c>id</c>,
/// <c>cnt</c> and <c>bal</c> is a function of <c>w</c>, the id of the write that made the row version, so one read of one
/// row in one edition shows a wrong fill, a wrong <c>USING</c> or <c>DOWN USING</c> value, or a column of the other
/// edition, without a second read to compare with.
/// </summary>
/// <param name="Scaled">The type of <c>amt</c>: INT64 (<c>w % 100000</c>) when true, FLOAT64 (that value / 4, which a
/// double holds exactly) when false. The two types read different numbers for one row.</param>
/// <param name="ExtraGen">The constant in the extra column: <c>w % 1000 + ExtraGen</c>.</param>
public sealed record EditionShape(string Table, bool Scaled, string Note, string Extra, int ExtraGen, string WriteIndex, string Side)
{
    /// <summary>The view over <c>id</c>, <c>w</c> and <c>amt</c>; both editions use this name, each with its own type of
    /// <c>amt</c>.</summary>
    public const string View = "ed_v";

    /// <summary>The index on <c>amt</c>. A type change copies it, and each edition reads its own copy under this name.</summary>
    public const string AmountIndex = "ed_ix_amt";

    public static readonly EditionShape Initial = new("ed_t0", false, "note0", "x0", 0, "ed_ix_w0", "ed_side0");

    public IReadOnlyList<string> Columns => ["id", "w", "amt", Note, Extra, "cnt", "bal"];

    public IReadOnlyList<string> Objects => [Table, Side, View];

    public string AmountLiteral(long w)
    {
        long scaled = w % 100_000;
        return Scaled ? scaled.ToString(CultureInfo.InvariantCulture) : (scaled / 4.0).ToString("0.00", CultureInfo.InvariantCulture);
    }

    public long ExtraValue(long w) => w % 1000 + ExtraGen;

    /// <summary>The <c>SET</c> list that makes a row the version <paramref name="w"/>.</summary>
    public string Assignments(long w) => $"w = {w}, amt = {AmountLiteral(w)}, {Note} = 'n{w}', {Extra} = {ExtraValue(w)}";

    public string InsertSql(IEnumerable<(long Id, long W)> rows, long balance) =>
        $"INSERT INTO {Table} (id, w, amt, {Note}, {Extra}, cnt, bal) VALUES " +
        string.Join(", ", rows.Select(r => $"({r.Id}, {r.W}, {AmountLiteral(r.W)}, 'n{r.W}', {ExtraValue(r.W)}, 0, {balance})"));

    /// <summary>The statements that create the objects of the first edition.</summary>
    public IEnumerable<string> CreateSql()
    {
        yield return $"CREATE TABLE {Table} (id INT64 PRIMARY KEY, w INT64 NOT NULL, amt {(Scaled ? "INT64" : "FLOAT64")} NOT NULL, " +
                     $"{Note} STRING NULL, {Extra} INT64 NOT NULL, cnt INT64 NOT NULL, bal INT64 NOT NULL, CHECK (amt >= 0))";
        yield return $"CREATE INDEX {AmountIndex} ON {Table} (amt)";
        yield return $"CREATE UNIQUE INDEX {WriteIndex} ON {Table} (w)";
        yield return $"CREATE VIEW {View} AS SELECT id, w, amt FROM {Table}";
        yield return $"CREATE TABLE {Side} (id INT64 PRIMARY KEY, v INT64)";
    }

    /// <summary>What is wrong with a row that this edition returned, or null. The columns checked are those that the
    /// answer has; <paramref name="whole"/> also requires exactly the columns of the edition (a <c>SELECT *</c>).</summary>
    public string? Mismatch(IReadOnlyList<string> columns, JsonElement[] row, bool whole)
    {
        if (whole && !columns.Order(StringComparer.Ordinal).SequenceEqual(Columns.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            return $"columns ({string.Join(", ", columns)}) are not those of the edition ({string.Join(", ", Columns)})";

        long? w = null;
        for (int i = 0; i < columns.Count; i++)
            if (columns[i] == "w")
                w = row[i].ValueKind == JsonValueKind.Number && row[i].TryGetInt64(out long v) ? v : null;
        if (w is not long write)
            return "the row has no w";

        for (int i = 0; i < columns.Count; i++)
        {
            string name = columns[i];
            JsonElement value = row[i];
            bool good = name switch
            {
                "amt" => value.ValueKind == JsonValueKind.Number && value.GetDouble() == (Scaled ? write % 100_000 : write % 100_000 / 4.0),
                "id" or "w" or "cnt" or "bal" => value.ValueKind == JsonValueKind.Number,
                _ when name == Note => value.ValueKind == JsonValueKind.String && value.GetString() == $"n{write}",
                _ when name == Extra => value.ValueKind == JsonValueKind.Number && value.GetInt64() == ExtraValue(write),
                _ => !whole,
            };
            if (!good)
                return $"{name} = {SqlRest.Canonical(value)} for w = {write} (expected {Expected(name, write)})";
        }

        return null;
    }

    private string Expected(string column, long w) =>
        column == "amt" ? AmountLiteral(w) : column == Note ? $"n{w}" : column == Extra ? ExtraValue(w).ToString(CultureInfo.InvariantCulture) : "no such column";
}

/// <summary>One statement of an edition block. <paramref name="Fills"/>: the statement computes a value for every row of the
/// table before it answers.</summary>
public sealed record EditionStatement(string Kind, string Sql, bool Fills);

/// <summary>One migration: from the shape of edition <paramref name="Previous"/> to that of edition <paramref name="Name"/>.</summary>
public sealed record EditionPlan(int Gen, string Name, string Previous, EditionShape From, EditionShape To, IReadOnlyList<EditionStatement> Statements)
{
    public string Describe() => $"{Previous} -> {Name}: {string.Join(", ", Statements.Select(s => s.Kind))}";

    /// <summary>
    /// Draws a migration. The statements that add a column come first, as an edition block requires. A type change always
    /// renames the table too: a request with no edition that a fault held back across the completion then fails on the
    /// old table name. Without the rename it would write a number of the old type into the new column, which is a mistake
    /// of the client and not of the database.
    /// </summary>
    public static EditionPlan Draw(int gen, string previous, EditionShape from, IReadOnlyDictionary<string, int> changes, Random rng)
    {
        HashSet<string> drawn;
        do
        {
            drawn = changes.Where(c => rng.Next(100) < c.Value).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        } while (drawn.Count == 0);
        if (drawn.Contains("type"))
            drawn.Add("table");

        return Build(gen, previous, from, drawn);
    }

    public static EditionPlan Build(int gen, string previous, EditionShape from, IReadOnlySet<string> changes)
    {
        EditionShape to = from;
        List<EditionStatement> statements = [];
        string table = from.Table;

        if (changes.Contains("column"))
            statements.Add(new("add", $"ALTER TABLE {table} ADD COLUMN x{gen} INT64 NOT NULL USING ((w % 1000) + {gen})", true));

        if (changes.Contains("type"))
        {
            (string type, string up, string down) = from.Scaled
                ? ("FLOAT64", "CAST(amt AS float64) / 4", "CAST(amt * 4 AS int64)")
                : ("INT64", "CAST(amt * 4 AS int64)", "CAST(amt AS float64) / 4");
            statements.Add(new("type", $"ALTER TABLE {table} ALTER COLUMN amt TYPE {type} USING ({up}) DOWN USING ({down})", true));
            to = to with { Scaled = !from.Scaled };
        }

        if (changes.Contains("column"))
        {
            statements.Add(new("drop", $"ALTER TABLE {table} DROP COLUMN {from.Extra} DOWN USING ((w % 1000) + {from.ExtraGen})", false));
            to = to with { Extra = $"x{gen}", ExtraGen = gen };
        }

        if (changes.Contains("note"))
        {
            statements.Add(new("rename-column", $"ALTER TABLE {table} RENAME COLUMN {from.Note} TO note{gen}", false));
            to = to with { Note = $"note{gen}" };
        }

        if (changes.Contains("index"))
        {
            statements.Add(new("rename-index", $"ALTER TABLE {table} RENAME INDEX {from.WriteIndex} TO ed_ix_w{gen}", false));
            to = to with { WriteIndex = $"ed_ix_w{gen}" };
        }

        if (changes.Contains("side"))
        {
            statements.Add(new("create-table", $"CREATE TABLE ed_side{gen} (id INT64 PRIMARY KEY, v INT64)", false));
            statements.Add(new("drop-table", $"DROP TABLE {from.Side}", false));
            to = to with { Side = $"ed_side{gen}" };
        }

        if (changes.Contains("table"))
        {
            statements.Add(new("rename-table", $"ALTER TABLE {table} RENAME TO ed_t{gen}", false));
            to = to with { Table = $"ed_t{gen}" };
        }

        return new EditionPlan(gen, $"e{gen}", previous, from, to, statements);
    }
}
