using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace MarketMafioso.MarketDiagnostics;

internal sealed record ParsedRetainerHistorySale(
    uint ItemId,
    string ItemName,
    uint Quantity,
    bool IsHq,
    uint UnitPrice,
    ulong TotalGil,
    DateTimeOffset SoldAtUtc,
    string? BuyerName);

/// <summary>One of the game's string arrays, by name, as candidate text for the history rows.</summary>
internal sealed record RetainerHistoryStringArray(string Name, IReadOnlyList<string> Values);

/// <param name="DeclaredCount">The row count the game wrote at <see cref="RetainerHistoryParser.CountIndex"/>, when readable.</param>
/// <param name="Layout">Where the number rows were found: "Exact", "Scanned (numbers N)" or "None".</param>
/// <param name="Sources">Where quantity and buyer came from, and whether the number-slot quantity agreed with the text.</param>
/// <param name="Problem">Why rows were rejected or not found; null when every declared row was recorded.</param>
internal sealed record RetainerHistoryParseResult(
    IReadOnlyList<ParsedRetainerHistorySale> Sales,
    int? DeclaredCount,
    string Layout,
    string Sources,
    string? Problem);

/// <summary>
/// Reads the retainer Sale History rows the game writes when the server answers a sale-history
/// request.
/// </summary>
/// <remarks>
/// <para>
/// Numbers (ItemSearch number array): the row count is at 0x3EB and row i occupies 0x3ED + 7i as
/// [price, quantity?, mannequin, hq, sale unix time, item id, ?]. Live logs (Nov 29) confirmed the
/// count and the price/hq/time/item slots: row 1 passed every numeric check.
/// </para>
/// <para>
/// Text: rows are expected at string 0x323 + 5i as [price text, quantity text, buyer], but in live
/// use the ItemSearch string array held no quantity text there and no matching price text anywhere.
/// FFXIVClientStructs labels the ItemDetail string array (27) "search results and RetainerHistory",
/// so both arrays are tried and the one whose price text agrees with the number rows wins.
/// </para>
/// <para>
/// Quantity falls back to number slot +1 when no agreeing text exists. Evidence: the server's
/// sale-history entry carries item, unit price, time, quantity, hq, mannequin and buyer; the number
/// row already accounts for price (+0), mannequin (+2), hq (+3), time (+4) and item (+5), leaving
/// +1 as the only slot for quantity. The parse reports how often that slot agreed with the text
/// whenever both are present, so the inference is checked on every capture that has text.
/// </para>
/// </remarks>
internal static class RetainerHistoryParser
{
    internal const int CountIndex = 0x3EB;
    internal const int NumberBase = 0x3ED;
    internal const int StringBase = 0x323;
    private const int NumberStride = 7;
    private const int StringStride = 5;
    private const int QuantitySlot = 1;
    private const int MaximumRows = 20;
    private const int MaximumQuantity = 9999;
    private const uint HqItemOffset = 1_000_000;
    private const int DumpLimit = 1500;
    private static readonly DateTimeOffset EarliestPlausibleSale =
        new(2013, 8, 24, 0, 0, 0, TimeSpan.Zero);

    public static RetainerHistoryParseResult Parse(
        IReadOnlyList<int> numbers,
        IReadOnlyList<RetainerHistoryStringArray> stringArrays,
        Func<uint, string?> itemNameResolver,
        DateTimeOffset observedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        ArgumentNullException.ThrowIfNull(stringArrays);
        ArgumentNullException.ThrowIfNull(itemNameResolver);

        int? declared = CountIndex < numbers.Count ? numbers[CountIndex] : null;
        if (declared == 0)
            return new([], 0, "Exact", "no rows declared", null);

        string? problem = null;
        string layout;
        int numberStart;
        List<NumericRow> rows;
        if (declared is null)
        {
            problem = $"the number array has {numbers.Count} entries, too few for the row count at 0x{CountIndex:X}";
            (rows, numberStart) = ScanNumbers(numbers, itemNameResolver, observedAtUtc);
            layout = $"Scanned (numbers {numberStart})";
        }
        else if (declared is < 0 or > MaximumRows)
        {
            problem = $"the row count at 0x{CountIndex:X} reads {declared}, outside 0-{MaximumRows}";
            (rows, numberStart) = ScanNumbers(numbers, itemNameResolver, observedAtUtc);
            layout = $"Scanned (numbers {numberStart})";
        }
        else
        {
            // At the exact layout an unreadable row is skipped, not the end: the count says where
            // the rows are, so the readable ones are still sales.
            rows = [];
            numberStart = NumberBase;
            layout = "Exact";
            for (var row = 0; row < declared; row++)
            {
                if (TryReadNumbers(numbers, NumberBase + row * NumberStride, itemNameResolver, observedAtUtc, out var read, out var reason))
                    rows.Add(read);
                else
                    problem ??= $"number row {row + 1} of {declared}: {reason}";
            }

            if (rows.Count == 0)
            {
                (rows, numberStart) = ScanNumbers(numbers, itemNameResolver, observedAtUtc);
                layout = $"Scanned (numbers {numberStart})";
            }
        }

        if (rows.Count == 0)
            return new([], declared, "None", "no number rows", $"{problem ?? "no number rows"}; no sale rows were found by scanning the numbers");

        var text = FindText(rows, numberStart, stringArrays);
        var sales = new List<ParsedRetainerHistorySale>(rows.Count);
        var (quantityFromText, quantityFromSlot, buyers, slotChecked, slotAgreed) = (0, 0, 0, 0, 0);
        string? rowProblem = null;
        foreach (var row in rows)
        {
            var slot = numbers[row.NumberIndex + QuantitySlot];
            var slotQuantity = slot is > 0 and <= MaximumQuantity ? (uint?)slot : null;
            string? quantityText = null, buyer = null;
            if (text is { } found)
            {
                var at = found.Start + (row.NumberIndex - numberStart) / NumberStride * StringStride;
                if (at + 3 <= found.Values.Count &&
                    Digits(found.Values[at]) == row.Price.ToString(CultureInfo.InvariantCulture))
                {
                    quantityText = found.Values[at + 1];
                    buyer = string.IsNullOrWhiteSpace(found.Values[at + 2]) ? null : found.Values[at + 2].Trim();
                }
            }

            uint quantity;
            if (quantityText is not null && TryPositive(quantityText, out var textQuantity))
            {
                quantity = textQuantity;
                quantityFromText++;
                slotChecked++;
                if (slotQuantity == textQuantity)
                    slotAgreed++;
            }
            else if (slotQuantity is { } fromSlot)
            {
                quantity = fromSlot;
                quantityFromSlot++;
            }
            else
            {
                rowProblem ??= $"row {(row.NumberIndex - numberStart) / NumberStride + 1}: no quantity (text '{Truncate(quantityText ?? string.Empty)}', number slot +{QuantitySlot} reads {slot})";
                continue;
            }

            if (buyer is not null)
                buyers++;
            sales.Add(new ParsedRetainerHistorySale(
                row.ItemId,
                row.ItemName,
                quantity,
                row.IsHq,
                row.Price,
                (ulong)row.Price * quantity,
                row.SoldAtUtc,
                buyer));
        }

        var sources = new StringBuilder();
        sources.Append(text is { } t ? $"text from {t.Name} at 0x{t.Start:X}" : "no agreeing text in any string array");
        sources.Append(CultureInfo.InvariantCulture, $"; quantity from text {quantityFromText}, from number slot +{QuantitySlot} {quantityFromSlot}");
        if (slotChecked > 0)
            sources.Append(CultureInfo.InvariantCulture, $" (slot agreed with text {slotAgreed}/{slotChecked})");
        sources.Append(CultureInfo.InvariantCulture, $"; buyer on {buyers}/{sales.Count}");

        if (rowProblem is not null)
            problem = problem is null ? rowProblem : $"{problem}; {rowProblem}";
        return new(sales, declared, layout, sources.ToString(), problem);
    }

    /// <summary>
    /// A raw, bounded description of what the arrays hold around the expected layout, for a
    /// Warning when a capture fails. Lets the next live run reveal a moved layout.
    /// </summary>
    public static string Describe(IReadOnlyList<int> numbers, IReadOnlyList<RetainerHistoryStringArray> stringArrays)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        ArgumentNullException.ThrowIfNull(stringArrays);

        var dump = new StringBuilder();
        dump.Append(CultureInfo.InvariantCulture,
            $"numbers[{numbers.Count}] count@0x{CountIndex:X}={(CountIndex < numbers.Count ? numbers[CountIndex].ToString(CultureInfo.InvariantCulture) : "n/a")}");
        for (var row = 0; row < 3; row++)
        {
            var start = NumberBase + row * NumberStride;
            if (start + NumberStride > numbers.Count)
                break;
            dump.Append(CultureInfo.InvariantCulture, $" row{row + 1}@0x{start:X}=[{string.Join(',', Enumerable.Range(start, NumberStride).Select(i => numbers[i]))}]");
        }

        var firstPrice = NumberBase < numbers.Count ? numbers[NumberBase] : 0;
        var firstPriceText = firstPrice > 0 ? firstPrice.ToString(CultureInfo.InvariantCulture) : null;
        var from = Math.Max(0, StringBase - 20);
        var to = StringBase + StringStride * MaximumRows + 20;
        foreach (var array in stringArrays)
        {
            dump.Append(CultureInfo.InvariantCulture, $" | {array.Name}[{array.Values.Count}] 0x{from:X}-0x{to:X}:");
            var section = new StringBuilder();
            for (var i = from; i < Math.Min(to, array.Values.Count); i++)
            {
                if (string.IsNullOrWhiteSpace(array.Values[i]))
                    continue;
                if (section.Length > 450)
                {
                    section.Append(" …");
                    break;
                }

                section.Append(CultureInfo.InvariantCulture, $" 0x{i:X}:'{Truncate(array.Values[i])}'");
            }

            dump.Append(section.Length == 0 ? " (all empty)" : section.ToString());
            if (firstPriceText is not null)
            {
                var hits = Enumerable.Range(0, array.Values.Count)
                    .Where(i => Digits(array.Values[i]) == firstPriceText)
                    .Take(4)
                    .Select(i => $"0x{i:X}")
                    .ToArray();
                dump.Append(CultureInfo.InvariantCulture, $" price {firstPriceText} text at: {(hits.Length == 0 ? "nowhere" : string.Join(',', hits))}");
            }
        }

        return dump.Length <= DumpLimit ? dump.ToString() : dump.ToString(0, DumpLimit - 1) + "…";
    }

    /// <summary>
    /// Finds the string array and start index whose price text agrees with the most number rows,
    /// requiring the first row to agree and, with several rows, at least two (so a stray matching
    /// number elsewhere cannot anchor the text). The expected start is preferred on ties.
    /// </summary>
    private static (string Name, IReadOnlyList<string> Values, int Start)? FindText(
        IReadOnlyList<NumericRow> rows,
        int numberStart,
        IReadOnlyList<RetainerHistoryStringArray> stringArrays)
    {
        var firstPrice = rows[0].Price.ToString(CultureInfo.InvariantCulture);
        var firstOffset = (rows[0].NumberIndex - numberStart) / NumberStride * StringStride;
        (string Name, IReadOnlyList<string> Values, int Start)? best = null;
        var bestScore = Math.Min(rows.Count, 2) - 1;
        foreach (var array in stringArrays)
        {
            var values = array.Values;
            foreach (var start in Enumerable.Range(0, values.Count).Prepend(StringBase))
            {
                var anchor = start + firstOffset;
                if (anchor + 3 > values.Count || Digits(values[anchor]) != firstPrice)
                    continue;

                var score = 0;
                foreach (var row in rows)
                {
                    var at = start + (row.NumberIndex - numberStart) / NumberStride * StringStride;
                    if (at + 3 <= values.Count && Digits(values[at]) == row.Price.ToString(CultureInfo.InvariantCulture))
                        score++;
                }

                if (score > bestScore)
                    (best, bestScore) = ((array.Name, values, start), score);
            }
        }

        return best;
    }

    private static List<NumericRow> ReadNumberRun(
        IReadOnlyList<int> numbers,
        int start,
        int maximum,
        Func<uint, string?> itemNameResolver,
        DateTimeOffset observedAtUtc,
        out string reason)
    {
        var rows = new List<NumericRow>();
        reason = string.Empty;
        for (var row = 0; row < maximum; row++)
        {
            if (!TryReadNumbers(numbers, start + row * NumberStride, itemNameResolver, observedAtUtc, out var read, out reason))
                break;
            rows.Add(read);
        }

        return rows;
    }

    private static (List<NumericRow> Rows, int Start) ScanNumbers(
        IReadOnlyList<int> numbers,
        Func<uint, string?> itemNameResolver,
        DateTimeOffset observedAtUtc)
    {
        List<NumericRow> best = [];
        var bestStart = -1;
        for (var start = 0; start + NumberStride <= numbers.Count; start++)
        {
            var rows = ReadNumberRun(numbers, start, MaximumRows, itemNameResolver, observedAtUtc, out _);
            if (rows.Count > best.Count)
                (best, bestStart) = (rows, start);
        }

        return (best, bestStart);
    }

    private static bool TryReadNumbers(
        IReadOnlyList<int> numbers,
        int index,
        Func<uint, string?> itemNameResolver,
        DateTimeOffset observedAtUtc,
        out NumericRow row,
        out string reason)
    {
        row = default;
        if (index < 0 || index + NumberStride > numbers.Count)
        {
            reason = $"its numbers at {index} are past the end of the number array ({numbers.Count})";
            return false;
        }

        var price = numbers[index];
        var hq = numbers[index + 3];
        var timestamp = numbers[index + 4];
        var rawItemId = numbers[index + 5];
        if (price <= 0 || hq is < 0 or > 1 || timestamp <= 0 || rawItemId <= 0)
        {
            reason = $"numbers [price {price}, hq {hq}, time {timestamp}, item {rawItemId}] are not a sale";
            return false;
        }

        var soldAt = DateTimeOffset.FromUnixTimeSeconds(timestamp);
        if (soldAt < EarliestPlausibleSale || soldAt > observedAtUtc.AddDays(1))
        {
            reason = $"sale time {soldAt:u} is implausible";
            return false;
        }

        var itemId = (uint)rawItemId;
        var isHq = hq != 0;
        if (itemId > HqItemOffset)
        {
            itemId -= HqItemOffset;
            isHq = true;
        }

        var itemName = itemNameResolver(itemId);
        if (string.IsNullOrWhiteSpace(itemName))
        {
            reason = $"item {itemId} is not a known item";
            return false;
        }

        row = new NumericRow(index, itemId, itemName.Trim(), (uint)price, isHq, soldAt);
        reason = string.Empty;
        return true;
    }

    private static bool TryPositive(string value, out uint quantity) =>
        uint.TryParse(Digits(value), NumberStyles.None, CultureInfo.InvariantCulture, out quantity) &&
        quantity is > 0 and <= MaximumQuantity;

    private static string Digits(string value) => string.Concat(value.Where(char.IsAsciiDigit));

    private static string Truncate(string value)
    {
        var clean = new string(value.Select(c => char.IsControl(c) || char.IsSurrogate(c) || c is '�' ? '?' : c).ToArray()).Trim();
        return clean.Length <= 24 ? clean : clean[..23] + "…";
    }

    private readonly record struct NumericRow(
        int NumberIndex,
        uint ItemId,
        string ItemName,
        uint Price,
        bool IsHq,
        DateTimeOffset SoldAtUtc);
}
