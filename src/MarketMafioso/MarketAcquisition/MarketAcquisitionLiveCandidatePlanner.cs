using System;
using System.Collections.Generic;
using System.Linq;

namespace MarketMafioso.MarketAcquisition;

public static class MarketAcquisitionLiveCandidatePlanner
{
    /// <summary>A listing of at most this many units can be dust (see <see cref="DustListingMinSavingsGil"/>).</summary>
    public const uint DustListingMaxQuantity = 5;

    /// <summary>
    /// A tiny listing saving less than this under the unit ceiling costs a whole purchase for almost nothing: with the
    /// plan's SkipDustListings on, a target line passes it over while larger eligible listings still meet the target.
    /// </summary>
    public const ulong DustListingMinSavingsGil = 1_000;

    public const string DustListingSkippedReason = "DustListingSkipped";

    public static bool TryBuildConclusiveSortedPrefixPlan(
        MarketAcquisitionRequestView request,
        MarketAcquisitionPlan plan,
        MarketAcquisitionWorldItemSubtask? activeSubtask,
        string currentWorld,
        MarketBoardReadResult prefixRead,
        uint alreadyPurchasedQuantity,
        uint alreadySpentGil,
        MarketBoardBrowseSnapshot? browse,
        out MarketAcquisitionLiveCandidatePlan candidatePlan)
    {
        ArgumentNullException.ThrowIfNull(prefixRead);

        candidatePlan = new MarketAcquisitionLiveCandidatePlan();
        // A fresh prefix belongs to a browse, not necessarily to the route's next item.
        // Never turn another browse's rows into a decision for the new search.
        if (browse is not { Owner: MarketBoardBrowseOwner.MarketAcquisition } ||
            (!browse.IsActive && !browse.IsComplete) ||
            browse.ItemId != request.ItemId ||
            (activeSubtask != null && activeSubtask.ItemId != request.ItemId) ||
            prefixRead.ItemId != request.ItemId ||
            string.IsNullOrWhiteSpace(browse.OperationId) ||
            !string.Equals(prefixRead.BrowseOperationId, browse.OperationId, StringComparison.Ordinal) ||
            !string.Equals(prefixRead.WorldName, currentWorld, StringComparison.OrdinalIgnoreCase) ||
            (activeSubtask != null && !string.Equals(activeSubtask.WorldName, currentWorld, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (prefixRead.ReadState != MarketBoardListingReadState.FreshPartial ||
            !prefixRead.Status.Equals("VerifiedListingPrefix", StringComparison.Ordinal) ||
            prefixRead.Listings.Count == 0 ||
            prefixRead.Listings.Count > prefixRead.ReportedListingCount)
        {
            return false;
        }

        var previousPrice = 0u;
        foreach (var listing in prefixRead.Listings)
        {
            if (listing.UnitPrice < previousPrice)
                return false;

            previousPrice = listing.UnitPrice;
        }

        if (previousPrice <= request.MaxUnitPrice)
            return false;

        var partialPlan = activeSubtask == null
            ? BuildCandidatePlan(request, plan, currentWorld, prefixRead, alreadyPurchasedQuantity, alreadySpentGil)
            : BuildCandidatePlan(
            request,
            plan,
            activeSubtask,
            currentWorld,
            prefixRead,
            alreadyPurchasedQuantity,
            alreadySpentGil);
        candidatePlan = partialPlan with
        {
            PriceRangeExhausted = true,
            Status = ResolveStatus(NormalizeQuantityMode(request.QuantityMode), request.Quantity,
                checked(alreadyPurchasedQuantity + partialPlan.WouldBuyQuantity),
                partialPlan.WouldBuyQuantity, partialPlan.Rows, null),
            Message =
                $"The verified cheapest-first prefix crossed the {request.MaxUnitPrice:N0} gil ceiling at {previousPrice:N0} gil after {prefixRead.Listings.Count:N0}/{prefixRead.ReportedListingCount:N0} listings; remaining pages cannot contain an eligible price. {partialPlan.WouldBuyQuantity:N0} eligible units remain to purchase.",
        };
        return true;
    }

    public static MarketAcquisitionLiveCandidatePlan BuildCandidatePlan(
        MarketAcquisitionRequestView request,
        MarketAcquisitionPlan plan,
        string currentWorld,
        uint itemId,
        IEnumerable<MarketBoardLiveListing> liveListings,
        uint alreadyPurchasedQuantity = 0,
        uint alreadySpentGil = 0)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(liveListings);

        Validate(request, plan, currentWorld, itemId);
        return BuildCandidatePlanCore(
            request,
            plan.SkipDustListings,
            currentWorld,
            itemId,
            EnrichRetainerNames(liveListings, FindPlannedListings(plan, currentWorld, itemId)),
            alreadyPurchasedQuantity,
            alreadySpentGil);
    }

    public static MarketAcquisitionLiveCandidatePlan BuildCandidatePlan(
        MarketAcquisitionRequestView request,
        MarketAcquisitionPlan plan,
        string currentWorld,
        MarketBoardReadResult readResult,
        uint alreadyPurchasedQuantity = 0,
        uint alreadySpentGil = 0)
    {
        ArgumentNullException.ThrowIfNull(readResult);

        Validate(request, plan, currentWorld, readResult.ItemId);
        EnsureFresh(readResult);
        return BuildCandidatePlanCore(
            request,
            plan.SkipDustListings,
            currentWorld,
            readResult.ItemId,
            EnrichRetainerNames(readResult.Listings, FindPlannedListings(plan, currentWorld, readResult.ItemId)),
            alreadyPurchasedQuantity,
            alreadySpentGil,
            readResult);
    }

    public static MarketAcquisitionLiveCandidatePlan BuildCandidatePlan(
        MarketAcquisitionRequestView request,
        MarketAcquisitionPlan plan,
        string currentWorld,
        MarketBoardAccumulatedReadResult accumulatedRead,
        uint alreadyPurchasedQuantity = 0,
        uint alreadySpentGil = 0)
    {
        ArgumentNullException.ThrowIfNull(accumulatedRead);

        return BuildCandidatePlan(
            request,
            plan,
            currentWorld,
            accumulatedRead.ToReadResult(),
            alreadyPurchasedQuantity,
            alreadySpentGil);
    }

    public static MarketAcquisitionLiveCandidatePlan BuildCandidatePlan(
        MarketAcquisitionRequestView request,
        MarketAcquisitionPlan plan,
        MarketAcquisitionWorldItemSubtask activeSubtask,
        string currentWorld,
        uint itemId,
        IEnumerable<MarketBoardLiveListing> liveListings,
        uint alreadyPurchasedQuantity = 0,
        uint alreadySpentGil = 0)
    {
        ArgumentNullException.ThrowIfNull(activeSubtask);

        Validate(request, plan, activeSubtask, currentWorld, itemId);
        return BuildCandidatePlanCore(
            request,
            plan.SkipDustListings,
            currentWorld,
            itemId,
            EnrichRetainerNames(liveListings, activeSubtask.Listings),
            alreadyPurchasedQuantity,
            alreadySpentGil);
    }

    public static MarketAcquisitionLiveCandidatePlan BuildCandidatePlan(
        MarketAcquisitionRequestView request,
        MarketAcquisitionPlan plan,
        MarketAcquisitionWorldItemSubtask activeSubtask,
        string currentWorld,
        MarketBoardReadResult readResult,
        uint alreadyPurchasedQuantity = 0,
        uint alreadySpentGil = 0)
    {
        ArgumentNullException.ThrowIfNull(activeSubtask);
        ArgumentNullException.ThrowIfNull(readResult);

        Validate(request, plan, activeSubtask, currentWorld, readResult.ItemId);
        EnsureFresh(readResult);
        return BuildCandidatePlanCore(
            request,
            plan.SkipDustListings,
            currentWorld,
            readResult.ItemId,
            EnrichRetainerNames(readResult.Listings, activeSubtask.Listings),
            alreadyPurchasedQuantity,
            alreadySpentGil,
            readResult);
    }

    public static MarketAcquisitionLiveCandidatePlan BuildCandidatePlan(
        MarketAcquisitionRequestView request,
        MarketAcquisitionPlan plan,
        MarketAcquisitionWorldItemSubtask activeSubtask,
        string currentWorld,
        MarketBoardAccumulatedReadResult accumulatedRead,
        uint alreadyPurchasedQuantity = 0,
        uint alreadySpentGil = 0)
    {
        ArgumentNullException.ThrowIfNull(accumulatedRead);

        return BuildCandidatePlan(
            request,
            plan,
            activeSubtask,
            currentWorld,
            accumulatedRead.ToReadResult(),
            alreadyPurchasedQuantity,
            alreadySpentGil);
    }

    public static MarketAcquisitionLiveCandidatePlan BuildBudgetedCandidatePlan(
        MarketAcquisitionRequestView request, MarketAcquisitionPlan plan, MarketAcquisitionWorldItemSubtask? subtask,
        string world, MarketBoardReadResult read, uint purchased, uint spent, MarketAcquisitionLiveCandidatePlan original)
    {
        var remaining = plan.RunSpend.ConfirmedGil >= plan.RunSpendCap ? 0UL : plan.RunSpendCap - plan.RunSpend.ConfirmedGil;
        var result = BuildCandidatePlanCore(request, plan.SkipDustListings, world, read.ItemId,
            EnrichRetainerNames(read.Listings, subtask?.Listings ?? FindPlannedListings(plan, world, read.ItemId)),
            purchased, spent, read, remaining);
        plan.RunSpend.CheapestUnaffordableGil = result.Rows.Where(r => r.Reason == "RunBudgetExceeded")
            .Select(r => (ulong?)r.LiveListing.WalletCost).Min();
        return result with { PriceRangeExhausted = original.PriceRangeExhausted,
            Status = original.PriceRangeExhausted ? "Ready" : result.Status };
    }

    private static MarketAcquisitionLiveCandidatePlan BuildCandidatePlanCore(
        MarketAcquisitionRequestView request,
        bool skipDustListings,
        string currentWorld,
        uint itemId,
        IEnumerable<MarketBoardLiveListing> liveListings,
        uint alreadyPurchasedQuantity,
        uint alreadySpentGil,
        MarketBoardReadResult? readResult = null,
        ulong? remainingRunGil = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(liveListings);

        var mode = NormalizeQuantityMode(request.QuantityMode);
        var hasGilCap = request.MaxTotalGil > 0;
        var hasMaxQuantity = mode == "AllBelowThreshold" && request.Quantity > 0;
        var targetBudget = mode == "TargetQuantity"
            ? new MarketAcquisitionLinePurchaseBudget
            {
                LineId = request.Id,
                TargetBasis = MarketAcquisitionTargetBases.Normalize(request.TargetBasis),
                TargetQuantity = request.Quantity,
                MaximumOverage = request.MaximumOverage,
                InitialOnHandQuantity = alreadyPurchasedQuantity,
                ConfirmedPurchasedQuantity = 0,
            }
            : null;
        var realListings = liveListings
            .Where(MarketBoardListingIntegrity.IsRealListing)
            .Select(listing => ValidateLiveListing(listing, currentWorld, itemId))
            .OrderBy(listing => listing.UnitPrice)
            .ThenByDescending(listing => listing.Quantity)
            .ThenBy(listing => listing.RetainerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(listing => listing.ListingId, StringComparer.Ordinal)
            .ToList();

        var (rows, selectedQuantity, selectedGil) = SelectListings(
            request, mode, hasGilCap, hasMaxQuantity, targetBudget, realListings, alreadyPurchasedQuantity, alreadySpentGil,
            remainingRunGil, skipDust: false);
        // Dust is passed over only when the larger listings alone still meet the target; otherwise every eligible
        // listing stays in play, so the filter never leaves a line short.
        if (skipDustListings && mode == "TargetQuantity" &&
            realListings.Any(listing => IsEligibleNonDust(request, listing)))
        {
            var filtered = SelectListings(
                request, mode, hasGilCap, hasMaxQuantity, targetBudget, realListings, alreadyPurchasedQuantity, alreadySpentGil,
                remainingRunGil, skipDust: true);
            if (filtered.Rows.Any(row => row.Reason == DustListingSkippedReason) &&
                checked(alreadyPurchasedQuantity + filtered.SelectedQuantity) >= request.Quantity)
            {
                (rows, selectedQuantity, selectedGil) = filtered;
            }
        }

        var status = ResolveStatus(
            mode,
            request.Quantity,
            checked(alreadyPurchasedQuantity + selectedQuantity),
            selectedQuantity,
            rows,
            readResult);
        return new MarketAcquisitionLiveCandidatePlan
        {
            RemainingNeed = request.Quantity > alreadyPurchasedQuantity ? request.Quantity - alreadyPurchasedQuantity : 0,
            CheapestSeenPrice = rows.Count == 0 ? null : rows.Min(row => row.LiveListing.UnitPrice),
            SmallestStack = rows.Where(row => row.Reason == "TargetOverageExceeded").Select(row => (uint?)row.LiveListing.Quantity).Min(),
            UnitPriceLimit = request.MaxUnitPrice,
            Status = status,
            Message = ResolveMessage(status, mode, request.Quantity, alreadyPurchasedQuantity, selectedQuantity, readResult),
            ListingReadState = readResult?.ReadState ?? MarketBoardListingReadState.FreshComplete,
            RawItemIdMismatchCounts = readResult?.RawItemIdMismatchCounts ?? new Dictionary<uint, int>(),
            ReadableListingCount = readResult?.Listings.Count ?? rows.Count,
            ReportedListingCount = readResult?.ReportedListingCount ?? rows.Count,
            ListingCapacity = readResult?.ListingCapacity ?? rows.Count,
            IsVisibleListingCacheTruncated = readResult?.IsListingCountTruncated == true,
            RequestedQuantity = request.Quantity,
            WouldBuyQuantity = selectedQuantity,
            WouldSpendGil = selectedGil,
            Rows = rows,
        };
    }

    private static ulong SavingsUnderCeiling(MarketAcquisitionRequestView request, MarketBoardLiveListing listing) =>
        listing.UnitPrice >= request.MaxUnitPrice ? 0UL : (ulong)(request.MaxUnitPrice - listing.UnitPrice) * listing.Quantity;

    private static bool IsDust(MarketAcquisitionRequestView request, MarketBoardLiveListing listing) =>
        listing.Quantity <= DustListingMaxQuantity && SavingsUnderCeiling(request, listing) < DustListingMinSavingsGil;

    private static bool IsEligibleNonDust(MarketAcquisitionRequestView request, MarketBoardLiveListing listing) =>
        listing.UnitPrice <= request.MaxUnitPrice &&
        MarketAcquisitionPolicy.HqMatches(request.HqPolicy, listing.IsHq) &&
        !IsDust(request, listing);

    private static (List<MarketAcquisitionLiveCandidateRow> Rows, uint SelectedQuantity, uint SelectedGil) SelectListings(
        MarketAcquisitionRequestView request,
        string mode,
        bool hasGilCap,
        bool hasMaxQuantity,
        MarketAcquisitionLinePurchaseBudget? targetBudget,
        IReadOnlyList<MarketBoardLiveListing> realListings,
        uint alreadyPurchasedQuantity,
        uint alreadySpentGil,
        ulong? remainingRunGil,
        bool skipDust)
    {
        var selectedQuantity = 0u;
        var selectedGil = 0u;
        var rows = new List<MarketAcquisitionLiveCandidateRow>();
        foreach (var listing in realListings)
        {
            // The line's unit ceiling is the only price rule; ceilings are required, so no market-relative guard applies here.
            if (listing.UnitPrice > request.MaxUnitPrice)
            {
                rows.Add(Skipped(listing, "AboveThreshold", "Live unit price is above the configured max unit price.", selectedQuantity, selectedGil));
                continue;
            }

            if (!MarketAcquisitionPolicy.HqMatches(request.HqPolicy, listing.IsHq))
            {
                rows.Add(Skipped(listing, "HqPolicyMismatch", "Live HQ flag does not match the request HQ policy.", selectedQuantity, selectedGil));
                continue;
            }

            var runningTotalQuantity = checked(alreadyPurchasedQuantity + selectedQuantity);
            if (mode == "TargetQuantity" && runningTotalQuantity >= request.Quantity)
            {
                rows.Add(Skipped(listing, "TargetSatisfied", "Target quantity is already satisfied by cheaper confirmed live listings.", selectedQuantity, selectedGil));
                continue;
            }

            // A small remaining need is never dust-filtered: a larger listing would overshoot it.
            var remainingNeed = mode == "TargetQuantity" ? request.Quantity - runningTotalQuantity : 0u;
            if (skipDust && remainingNeed > DustListingMaxQuantity && IsDust(request, listing))
            {
                rows.Add(Skipped(listing, DustListingSkippedReason,
                    $"Dust listing: {listing.Quantity:N0} unit(s) save {SavingsUnderCeiling(request, listing):N0} gil under the {request.MaxUnitPrice:N0} gil ceiling (below {DustListingMinSavingsGil:N0}); larger listings meet the remaining {remainingNeed:N0} in fewer purchases.",
                    selectedQuantity, selectedGil));
                continue;
            }

            var nextSelectedQuantity = checked(selectedQuantity + listing.Quantity);
            var nextTotalQuantity = checked(alreadyPurchasedQuantity + nextSelectedQuantity);
            if (targetBudget != null &&
                !(targetBudget with { ConfirmedPurchasedQuantity = selectedQuantity }).CanAdmit(listing.Quantity))
            {
                rows.Add(Skipped(listing, "TargetOverageExceeded", "Buying this whole listing would exceed the configured maximum target overage.", selectedQuantity, selectedGil));
                continue;
            }
            if (hasMaxQuantity && nextTotalQuantity > request.Quantity)
            {
                rows.Add(Skipped(listing, "MaxQuantityExceeded", "Buying this whole listing would exceed the configured max quantity.", selectedQuantity, selectedGil));
                continue;
            }

            var listingGil = checked(listing.UnitPrice * listing.Quantity);
            var nextSelectedGil = checked(selectedGil + listingGil);
            var nextTotalGil = checked(alreadySpentGil + nextSelectedGil);
            if (hasGilCap && nextTotalGil > request.MaxTotalGil)
            {
                rows.Add(Skipped(listing, "GilCapExceeded", "Buying this whole listing would exceed the configured gil cap.", selectedQuantity, selectedGil));
                continue;
            }

            // Only record budget as binding after quality, target/overage and line caps pass.
            // Execution selects one listing then replans against the confirmed wallet ledger.
            if (remainingRunGil is { } remaining && listing.WalletCost > remaining)
            {
                rows.Add(Skipped(listing, "RunBudgetExceeded", $"Whole listing including tax exceeds remaining run budget of {remaining:N0} gil.", selectedQuantity, selectedGil));
                continue;
            }

            selectedQuantity = nextSelectedQuantity;
            selectedGil = nextSelectedGil;
            rows.Add(new MarketAcquisitionLiveCandidateRow
            {
                Decision = "WouldBuy",
                Reason = "SafeLiveCandidate",
                Message = "Would buy this confirmed live listing in a guarded purchase pass.",
                LiveListing = listing,
                RunningQuantityAfter = selectedQuantity,
                RunningGilAfter = selectedGil,
            });
        }

        return (rows, selectedQuantity, selectedGil);
    }

    private static IEnumerable<MarketAcquisitionPlannedListing> FindPlannedListings(
        MarketAcquisitionPlan plan,
        string currentWorld,
        uint itemId)
    {
        var batch = plan.WorldBatches.Single(
            candidate => candidate.WorldName.Equals(currentWorld, StringComparison.OrdinalIgnoreCase));
        return batch.ItemSubtasks.Count > 0
            ? batch.ItemSubtasks.Where(subtask => subtask.ItemId == itemId).SelectMany(subtask => subtask.Listings)
            : batch.Listings.Where(listing => listing.ItemId == itemId);
    }

    private static IEnumerable<MarketBoardLiveListing> EnrichRetainerNames(
        IEnumerable<MarketBoardLiveListing> liveListings,
        IEnumerable<MarketAcquisitionPlannedListing> plannedListings)
    {
        var namesByIdentity = plannedListings
            .Where(listing => !string.IsNullOrWhiteSpace(listing.RetainerName))
            .GroupBy(listing => (listing.ListingId, listing.RetainerId))
            .ToDictionary(group => group.Key, group => group.First().RetainerName);

        foreach (var listing in liveListings)
        {
            if (!string.IsNullOrWhiteSpace(listing.RetainerName) ||
                !namesByIdentity.TryGetValue((listing.ListingId, listing.RetainerId), out var retainerName))
            {
                yield return listing;
                continue;
            }

            yield return listing with
            {
                RetainerName = retainerName,
                RetainerNameSource = "PreparedListingExactIdentityMatch",
            };
        }
    }

    private static void Validate(
        MarketAcquisitionRequestView request,
        MarketAcquisitionPlan plan,
        string currentWorld,
        uint itemId)
    {
        if (string.IsNullOrWhiteSpace(currentWorld))
            throw new InvalidOperationException("Current market board world is required.");

        if (request.ItemId != itemId)
            throw new InvalidOperationException("Current market board search item does not match the acquisition request.");

        var batch = plan.WorldBatches.SingleOrDefault(batch => batch.WorldName.Equals(currentWorld, StringComparison.OrdinalIgnoreCase));
        if (batch == null)
            throw new InvalidOperationException($"Current market board world {currentWorld} is not present in the prepared plan.");

        if (batch.ItemSubtasks.Count > 0 && !batch.ItemSubtasks.Any(subtask => subtask.ItemId == itemId))
            throw new InvalidOperationException("Current market board search item is not present in the active route stop.");

        if (batch.ItemSubtasks.Count == 0 && plan.ItemId != itemId)
            throw new InvalidOperationException("Current market board search item does not match the prepared plan item.");

        _ = NormalizeQuantityMode(request.QuantityMode);

        _ = MarketAcquisitionPolicy.NormalizeHqPolicy(request.HqPolicy);
    }

    private static void Validate(
        MarketAcquisitionRequestView request,
        MarketAcquisitionPlan plan,
        MarketAcquisitionWorldItemSubtask activeSubtask,
        string currentWorld,
        uint itemId)
    {
        if (string.IsNullOrWhiteSpace(currentWorld))
            throw new InvalidOperationException("Current market board world is required.");

        if (request.ItemId != itemId)
            throw new InvalidOperationException("Current market board search item does not match the acquisition request.");

        if (activeSubtask.ItemId != itemId)
            throw new InvalidOperationException("Current market board search item does not match the active route item.");

        if (!activeSubtask.WorldName.Equals(currentWorld, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Current market board world {currentWorld} does not match the active route stop {activeSubtask.WorldName}.");

        if (!plan.WorldBatches.Any(batch => batch.WorldName.Equals(currentWorld, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Current market board world {currentWorld} is not present in the prepared plan.");

        _ = NormalizeQuantityMode(request.QuantityMode);

        _ = MarketAcquisitionPolicy.NormalizeHqPolicy(request.HqPolicy);
    }

    private static void EnsureFresh(MarketBoardReadResult readResult)
    {
        if (!readResult.IsFresh)
        {
            throw new InvalidOperationException(
                $"Market board listings are not fresh enough to plan purchases: {readResult.Status}.");
        }
    }

    private static MarketBoardLiveListing ValidateLiveListing(
        MarketBoardLiveListing listing,
        string currentWorld,
        uint itemId)
    {
        if (listing.ItemId != itemId)
            throw new InvalidOperationException("Live market board rows include a different item id than the current search item.");

        if (!listing.WorldName.Equals(currentWorld, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Live market board rows include a different world than the current market board world.");

        return listing;
    }

    private static string NormalizeQuantityMode(string quantityMode) =>
        quantityMode switch
        {
            "TargetQuantity" => "TargetQuantity",
            "AllBelowThreshold" => "AllBelowThreshold",
            _ => throw new InvalidOperationException($"Unknown quantity mode {quantityMode}."),
        };

    private static MarketAcquisitionLiveCandidateRow Skipped(
        MarketBoardLiveListing listing,
        string reason,
        string message,
        uint runningQuantity,
        uint runningGil) =>
        new()
        {
            Decision = "Skipped",
            Reason = reason,
            Message = message,
            LiveListing = listing,
            RunningQuantityAfter = runningQuantity,
            RunningGilAfter = runningGil,
        };

    private static string ResolveStatus(
        string mode,
        uint requestedQuantity,
        uint totalQuantityAfter,
        uint selectedQuantity,
        IReadOnlyList<MarketAcquisitionLiveCandidateRow> rows,
        MarketBoardReadResult? readResult)
    {
        if (selectedQuantity == 0)
        {
            if (readResult?.HasIncompleteCoverage == true)
                return MarketAcquisitionLiveCandidateStatuses.IncompleteListingCoverage;
            if (rows.Any(row => row.Reason.Equals("TargetOverageExceeded", StringComparison.Ordinal)))
                return MarketAcquisitionLiveCandidateStatuses.OverageLimit;

            if (mode == "TargetQuantity" && totalQuantityAfter >= requestedQuantity) return "TargetAlreadyMet";
            if (rows.Count == 0) return "NoListings";
            if (rows.Any(row => row.Reason == "GilCapExceeded")) return "SpendLimitReached";
            if (rows.Any(row => row.Reason == "HqPolicyMismatch")) return "QualityMismatch";
            if (rows.All(row => row.Reason is "AboveThreshold" or "OutlierPrice")) return "AbovePriceLimit";

            return MarketAcquisitionLiveCandidateStatuses.NoSafeListings;
        }

        if (mode == "TargetQuantity" && totalQuantityAfter < requestedQuantity)
            return MarketAcquisitionLiveCandidateStatuses.UnderProcured;

        return MarketAcquisitionLiveCandidateStatuses.Ready;
    }

    private static string ResolveMessage(
        string status,
        string mode,
        uint requestedQuantity,
        uint alreadyPurchasedQuantity,
        uint selectedQuantity,
        MarketBoardReadResult? readResult) =>
        status switch
        {
            MarketAcquisitionLiveCandidateStatuses.Ready when mode == "TargetQuantity" => $"Would satisfy target quantity with {alreadyPurchasedQuantity + selectedQuantity:N0}/{requestedQuantity:N0} confirmed live item(s).",
            MarketAcquisitionLiveCandidateStatuses.Ready => $"Would buy {selectedQuantity:N0} confirmed live item(s) below threshold.",
            MarketAcquisitionLiveCandidateStatuses.UnderProcured => $"Only {alreadyPurchasedQuantity + selectedQuantity:N0}/{requestedQuantity:N0} requested item(s) are safely available so far.",
            MarketAcquisitionLiveCandidateStatuses.IncompleteListingCoverage => $"No visible live listings satisfy the request constraints; the game reported {readResult?.ReportedListingCount ?? 0:N0} listing(s), but only {readResult?.Listings.Count ?? 0:N0} are currently readable from the visible listing cache.",
            MarketAcquisitionLiveCandidateStatuses.OverageLimit => "No whole visible listing fits inside the configured maximum target overage.",
            _ => "No visible live listings satisfy the request constraints.",
        };
}
