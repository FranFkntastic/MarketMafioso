using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using MarketMafioso.Quartermaster;

namespace MarketMafioso.MarketAcquisition;

/// <summary>
/// Extra pickups: when Quartermaster reports SupportsExtraPickups, the final cycle's return haul also picks up other
/// roster characters' counted stock on the way and delivers it to the primary, instead of a collection run (a switch
/// onto the source and a carrier trip) per source afterwards.
///
/// Folding: only on the final cycle (never on an intermediate bag-full haul), and only when the haul's own destination
/// is the primary: a plain haul, or a multi-dropoff haul with a primary share. A haul going straight to another
/// character (HaulDirect, or a multi-dropoff with nothing for the primary) folds nothing; its collections run
/// afterwards as before. A collection is folded only when it has not started, is not the carrier's own stock, its source
/// is a non-carrier roster character other than the shopper and the primary (with a meeting bell when it holds retainer
/// stock), and every line it still collects has a known HQ/NQ split. Kept-at-home is decided first, counting the haul
/// (and earlier folded pickups) as already delivered, exactly as the collection would see it after the haul.
///
/// Journaling: the pickups are persisted on the session with the haul's request id before the courier sees them, and
/// the request is rebuilt from them alone, so a replay sends the identical payload. The folded collections stay Pending
/// until the haul completes, then settle Completed with the haul's run and request ids and their carried manifest, so
/// the stow, the summary and the line results count them like any collected source.
///
/// Fallback: a haul refused before anything moved for a pickup reason (or for its primary destination, which the pickups
/// may have filled) drops the pickups and is resent once, whole, under a new request id; the collections then run after
/// the haul as before. A refusal after custody moved, or any other failure, keeps the haul's usual handling.
/// </summary>
public sealed partial class CrossRegionAcquisitionCoordinator
{
    public const string CodeHaulExtraPickups = "HaulExtraPickups";
    public const string CodeHaulExtraPickupSkipped = "HaulExtraPickupSkipped";

    /// <summary>Quartermaster's planner refusals that concern an extra pickup's source; answered before anything moves.</summary>
    private static readonly HashSet<string> PickupRefusals = new(StringComparer.Ordinal)
    {
        "SourceRetainerUnreachableAtPlaza", "SourceBagsUnobserved", "SourceBagsFull", "SourceRetainerShort", "SourceShort",
        "SourceUnknown", "MeetingBellMissing", "RegionUnreachable",
    };

    private static bool IsPickupRefusal(string? code) => code is not null && PickupRefusals.Contains(code);

    private bool HasHaulExtraPickups => session.HaulExtraPickups is { Count: > 0 };

    /// <summary>
    /// The haul's pickups to fold, or null. Called once per haul request, after its route (direct or multi-dropoff) is
    /// planned; settles any collection that turns out to be entirely kept at home, as the collection phase would have.
    /// </summary>
    private List<CrossRegionHaulExtraPickup>? PlanHaulExtraPickups()
    {
        if (session.IsIntermediateCycle || session.Primary is not { } primary || session.Shopper is not { } shopper ||
            !session.Collections.Any(IsUnstartedCollection))
            return null;
        if (!courier.TryGetCourierStatus(out var status, out _) || status is not { SupportsExtraPickups: true })
            return null;
        if (session.HaulDirect is not null || session.HaulMultiDropoff is { PrimaryItems.Count: 0 })
        {
            // The pickups would ride to the request's own destination, which is not the primary.
            log($"{CodeHaulExtraPickupSkipped}: the return haul goes to {DestinationOf(CourierLeg.Haul).Label} with nothing for " +
                $"{primary.Label}, so counted stock on other characters is collected after it.", null);
            return null;
        }
        var carrier = status.Carrier;
        var arriving = session.HaulManifest.ToList();
        var pickups = new List<CrossRegionHaulExtraPickup>();
        for (var index = 0; index < session.Collections.Count; index++)
        {
            var collection = session.Collections[index];
            if (!IsUnstartedCollection(collection))
                continue;
            var source = collection.Source;
            if (source.Matches(primary) || source.Matches(shopper) ||
                carrier is { Configured: true } && carrier.LocalContentId == source.LocalContentId && carrier.HomeWorldId == source.HomeWorldId)
                continue;
            var row = status.Roster.FirstOrDefault(entry => entry.LocalContentId == source.LocalContentId && entry.HomeWorldId == source.HomeWorldId);
            if (row is not { IsCarrier: false })
            {
                log($"{CodeHaulExtraPickupSkipped}: {source.Label} is not a courier source in Quartermaster's roster; its counted stock is collected after the haul.", null);
                continue;
            }
            // Kept-at-home sees the haul (and earlier pickups) as delivered, as it would after the haul.
            KeepCountedStockAtHome(collection, arriving);
            if (collection.IsSettled)
                continue;
            var lines = collection.Lines.Where(line => line.Total > 0).ToList();
            if (lines.Any(line => !HqSplitKnown(line)))
            {
                log($"{CodeHaulExtraPickupSkipped}: the HQ/NQ split of counted stock on {source.Label} was not observed; it is collected after the haul.", null);
                continue;
            }
            if (lines.Any(line => line.RetainerQuantity > 0) && !row.HasMeetingBell)
            {
                log($"{CodeHaulExtraPickupSkipped}: {source.Label} has no meeting bell for retrieving its retainer stock on the way; it is collected after the haul.", null);
                continue;
            }
            var items = PickupLines(lines);
            if (items.Count == 0)
                continue;
            pickups.Add(new CrossRegionHaulExtraPickup
            {
                CollectionIndex = index,
                Source = source,
                Items = items,
                SourceRetainerIds = items.Any(item => item.FromRetainers) && collection.SourceRetainerIds is { Count: > 0 } ids ? ids.ToList() : null,
            });
            arriving.AddRange(PickupManifest(items));
        }
        if (pickups.Count == 0)
            return null;
        log($"{CodeHaulExtraPickups}: the return haul to {primary.Label} picks up counted stock on the way: " +
            string.Join("; ", pickups.Select(pickup => $"{pickup.Source.Label} <- " + string.Join(", ", pickup.Items.Select(item =>
                $"{item.Quantity} {item.ItemName}{(item.IsHq ? " HQ" : string.Empty)} ({(item.FromRetainers ? "retainers" : "bags")})")) +
                (pickup.SourceRetainerIds is { } retainers ? $" [retainers {string.Join(", ", retainers)}]" : string.Empty))) + ".", null);
        return pickups;
    }

    /// <summary>Nothing of this source has been started: no retrieval, no courier request, not the carrier's own stock.</summary>
    private static bool IsUnstartedCollection(CrossRegionCollection collection) =>
        collection is { State: CrossRegionCollectionState.Pending, FromCarrier: false, RetrievalRequestId: null, RequestId: null };

    /// <summary>
    /// Per variant and container, the counted units. Lines for the same item count the same containers, so each variant
    /// takes the largest line's count rather than their sum.
    /// </summary>
    private static List<CrossRegionPickupLine> PickupLines(IEnumerable<CrossRegionCountedLine> lines) =>
        lines.SelectMany(line => VariantsOf(line).SelectMany(unit => new[]
            {
                (line.ItemId, line.ItemName, unit.IsHq, Quantity: unit.Bag, FromRetainers: false),
                (line.ItemId, line.ItemName, unit.IsHq, Quantity: unit.Retainer, FromRetainers: true),
            }))
            .Where(entry => entry.Quantity > 0)
            .GroupBy(entry => (entry.ItemId, entry.IsHq, entry.FromRetainers))
            .Select(group => new CrossRegionPickupLine(group.Key.ItemId, group.First().ItemName, group.Key.IsHq, group.Max(entry => entry.Quantity), group.Key.FromRetainers))
            .OrderBy(line => line.ItemId)
            .ThenBy(line => line.IsHq)
            .ThenBy(line => line.FromRetainers)
            .ToList();

    /// <summary>What a pickup delivers to the primary, merged across containers.</summary>
    private static List<CrossRegionManifestLine> PickupManifest(IEnumerable<CrossRegionPickupLine> items) =>
        MergeByVariant(items.Select(item => new CrossRegionManifestLine(item.ItemId, item.ItemName, item.IsHq, item.Quantity)));

    /// <summary>The haul request's extra pickups, rebuilt from the persisted pickups alone; null when there are none.</summary>
    private IReadOnlyList<QuartermasterCourierTransferPickup>? HaulPickupRequests() =>
        session.HaulExtraPickups is { Count: > 0 } pickups
            ? pickups.Select(pickup => new QuartermasterCourierTransferPickup(
                    pickup.Source.ToCourier(),
                    pickup.Items.Select(item => new QuartermasterCourierItem(item.ItemId, item.ItemName, item.IsHq,
                        (int)Math.Min(item.Quantity, int.MaxValue), FromRetainers: item.FromRetainers)).ToImmutableArray(),
                    pickup.SourceRetainerIds is { Count: > 0 } ids ? ids.ToList() : null))
                .ToList()
            : null;

    /// <summary>Adds the persisted pickups to a haul request whose own destination is the primary; any other request is unchanged.</summary>
    private QuartermasterCourierTransferRequest WithHaulPickups(QuartermasterCourierTransferRequest request) =>
        HaulPickupRequests() is { } pickups && session.Primary is { } primary &&
        request.Destination.LocalContentId == primary.LocalContentId && request.Destination.HomeWorldId == primary.HomeWorldId
            ? request with { ExtraPickups = pickups }
            : request;

    /// <summary>"N counted item(s) from A and B", for status lines and the haul summary.</summary>
    private string ExtraPickupsText() => session.HaulExtraPickups is { Count: > 0 } pickups
        ? $"{pickups.Sum(pickup => (long)Units(PickupManifest(pickup.Items))):N0} counted item(s) from {JoinAnd(pickups.Select(pickup => pickup.Source.Label))}"
        : string.Empty;

    /// <summary>
    /// The haul completed: every folded collection reached the primary with it. Each settles Completed with the haul's
    /// identity and what it carried, so it is never collected again and is stowed and reported with the rest.
    /// </summary>
    private void SettleFoldedPickups()
    {
        if (session.HaulExtraPickups is not { Count: > 0 } pickups)
            return;
        foreach (var pickup in pickups)
        {
            var collection = pickup.CollectionIndex >= 0 && pickup.CollectionIndex < session.Collections.Count &&
                             session.Collections[pickup.CollectionIndex].Source.Matches(pickup.Source)
                ? session.Collections[pickup.CollectionIndex]
                : session.Collections.FirstOrDefault(candidate => candidate.Source.Matches(pickup.Source) && !candidate.IsSettled);
            if (collection is null || collection.IsSettled)
                continue;
            collection.State = CrossRegionCollectionState.Completed;
            collection.RunId = session.HaulRunId;
            collection.RequestId = session.HaulRequestId;
            collection.RetrievalSettled = true;
            collection.RetrievalAttempted = pickup.Items.Any(item => item.FromRetainers);
            collection.Manifest = PickupManifest(pickup.Items);
            collection.Direct = null;
            log($"{CodeHaulExtraPickups}: {Units(collection.Manifest):N0} counted item(s) from {pickup.Source.Label} reached {session.Primary?.Label} with the return haul.", null);
        }
    }

    /// <summary>
    /// Quartermaster refused the haul with its extra pickups before anything moved: drop the pickups (keeping the haul's
    /// own route) and send the haul once more under a new request id. Those collections run after the haul instead.
    /// </summary>
    private void DropHaulExtraPickups(string code, string detail)
    {
        var sources = JoinAnd(session.HaulExtraPickups?.Select(pickup => pickup.Source.Label) ?? []);
        log($"{code}: Quartermaster refused the return haul with pickups from {sources}: {detail} Nothing moved; " +
            "the haul is sent again without them and that counted stock is collected after it.", null);
        session.HaulExtraPickups = null;
        session.HaulAttempt++;
        session.HaulRequestId = CrossRegionAcquisitionSession.HaulRequestIdFor(session.SessionId, session.HaulAttempt, session.CycleNumber);
        session.HaulRunId = null;
        submitFailingSinceUtc = null;
        historyIndexingRetries = 0;
        awaitingRunAppearanceSinceUtc = null;
        nextSubmitRetryUtc = DateTimeOffset.MinValue;
        session.CourierPhaseSummary = null;
        session.LastMessage = $"Hauling without the pickups from {sources} ({code}); they are collected afterwards.";
        Save();
    }

    /// <summary>A haul refusal that only the pickups could have caused (or that the pickups may have caused at the primary).</summary>
    private bool ShouldDropHaulExtraPickups(CourierLeg leg, string? code) =>
        leg == CourierLeg.Haul && HasHaulExtraPickups &&
        (IsPickupRefusal(code) || IsDestinationRefusal(code) && !HasDirectPlan(leg));
}
