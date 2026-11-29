using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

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

/// <param name="DeclaredCount">The row count the game wrote, when the exact layout was readable.</param>
/// <param name="Layout">"Exact" or where the fallback scan found the rows.</param>
/// <param name="Problem">Why rows were rejected or not found; null when every declared row parsed.</param>
internal sealed record RetainerHistoryParseResult(
    IReadOnlyList<ParsedRetainerHistorySale> Sales,
    int? DeclaredCount,
    string Layout,
    string? Problem);

/// <summary>
/// Reads the retainer Sale History rows the game writes into the ItemSearch number and string
/// arrays when the server answers a sale-history request.
/// </summary>
/// <remarks>
/// Layout from the client's sale-history handler (7.55): the row count is at number index 0x3EB;
/// row i occupies numbers 0x3ED + 7i as [price, unknown, mannequin, hq, sale unix time, item id]
/// and strings 0x323 + 5i as [price text, quantity text, buyer]. If a patch moves those indices,
/// a scan anchored on a valid numeric row and its matching price text finds them again.
/// </remarks>
internal static class RetainerHistoryParser
{
    internal const int CountIndex = 0x3EB;
    internal const int NumberBase = 0x3ED;
    internal const int StringBase = 0x323;
    private const int NumberStride = 7;
    private const int StringStride = 5;
    private const int MaximumRows = 20;
    private const uint HqItemOffset = 1_000_000;
    private static readonly DateTimeOffset EarliestPlausibleSale =
        new(2013, 8, 24, 0, 0, 0, TimeSpan.Zero);

    public static RetainerHistoryParseResult Parse(
        IReadOnlyList<int> numbers,
        IReadOnlyList<string> strings,
        Func<uint, string?> itemNameResolver,
        DateTimeOffset observedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(itemNameResolver);

        string? exactProblem;
        int? declared = null;
        if (CountIndex >= numbers.Count)
        {
            exactProblem = $"the number array has {numbers.Count} entries, too few for the row count at {CountIndex}";
        }
        else
        {
            declared = numbers[CountIndex];
            if (declared == 0)
                return new([], 0, "Exact", null);

            if (declared is < 0 or > MaximumRows)
            {
                exactProblem = $"the row count at {CountIndex} reads {declared}, outside 0-{MaximumRows}";
            }
            else
            {
                var rows = new List<ParsedRetainerHistorySale>();
                exactProblem = null;
                for (var row = 0; row < declared; row++)
                {
                    if (!TryReadRow(numbers, NumberBase + row * NumberStride, strings, StringBase + row * StringStride,
                            itemNameResolver, observedAtUtc, out var sale, out var reason))
                    {
                        exactProblem = $"row {row + 1} of {declared}: {reason}";
                        break;
                    }

                    rows.Add(sale);
                }

                if (exactProblem is null)
                    return new(rows, declared, "Exact", null);
            }
        }

        var scanned = Scan(numbers, strings, itemNameResolver, observedAtUtc);
        return scanned.Count > 0
            ? new(scanned.Rows, declared, $"Scanned (numbers {scanned.NumberStart}, strings {scanned.StringStart})",
                $"exact layout unreadable ({exactProblem})")
            : new([], declared, "None", $"exact layout unreadable ({exactProblem}) and no sale rows were found by scanning");
    }

    private static (IReadOnlyList<ParsedRetainerHistorySale> Rows, int Count, int NumberStart, int StringStart) Scan(
        IReadOnlyList<int> numbers,
        IReadOnlyList<string> strings,
        Func<uint, string?> itemNameResolver,
        DateTimeOffset observedAtUtc)
    {
        IReadOnlyList<ParsedRetainerHistorySale> best = [];
        var (bestNumbers, bestStrings) = (-1, -1);
        for (var numberStart = 0; numberStart + NumberStride <= numbers.Count; numberStart++)
        {
            if (!TryReadNumbers(numbers, numberStart, itemNameResolver, observedAtUtc, out var first, out _))
                continue;

            for (var stringStart = 0; stringStart + 3 <= strings.Count; stringStart++)
            {
                if (Digits(strings[stringStart]) != first.Price.ToString(CultureInfo.InvariantCulture))
                    continue;

                var rows = new List<ParsedRetainerHistorySale>();
                for (var row = 0; row < MaximumRows; row++)
                {
                    if (!TryReadRow(numbers, numberStart + row * NumberStride, strings, stringStart + row * StringStride,
                            itemNameResolver, observedAtUtc, out var sale, out _))
                    {
                        break;
                    }

                    rows.Add(sale);
                }

                if (rows.Count > best.Count)
                    (best, bestNumbers, bestStrings) = (rows, numberStart, stringStart);
            }
        }

        return (best, best.Count, bestNumbers, bestStrings);
    }

    private static bool TryReadRow(
        IReadOnlyList<int> numbers,
        int numberIndex,
        IReadOnlyList<string> strings,
        int stringIndex,
        Func<uint, string?> itemNameResolver,
        DateTimeOffset observedAtUtc,
        out ParsedRetainerHistorySale sale,
        out string reason)
    {
        sale = null!;
        if (!TryReadNumbers(numbers, numberIndex, itemNameResolver, observedAtUtc, out var row, out reason))
            return false;

        if (stringIndex < 0 || stringIndex + 3 > strings.Count)
        {
            reason = $"its strings at {stringIndex} are past the end of the string array ({strings.Count})";
            return false;
        }

        var priceText = Digits(strings[stringIndex]);
        if (priceText.Length > 0 && priceText != row.Price.ToString(CultureInfo.InvariantCulture))
        {
            reason = $"price text '{strings[stringIndex]}' does not match price {row.Price}";
            return false;
        }

        if (!uint.TryParse(Digits(strings[stringIndex + 1]), NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) ||
            quantity == 0)
        {
            reason = $"quantity text '{strings[stringIndex + 1]}' is not a positive number";
            return false;
        }

        var buyer = strings[stringIndex + 2];
        sale = new ParsedRetainerHistorySale(
            row.ItemId,
            row.ItemName,
            quantity,
            row.IsHq,
            row.Price,
            (ulong)row.Price * quantity,
            row.SoldAtUtc,
            string.IsNullOrWhiteSpace(buyer) ? null : buyer.Trim());
        return true;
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

        row = new NumericRow(itemId, itemName.Trim(), (uint)price, isHq, soldAt);
        reason = string.Empty;
        return true;
    }

    private static string Digits(string value) => string.Concat(value.Where(char.IsAsciiDigit));

    private readonly record struct NumericRow(
        uint ItemId,
        string ItemName,
        uint Price,
        bool IsHq,
        DateTimeOffset SoldAtUtc);
}
