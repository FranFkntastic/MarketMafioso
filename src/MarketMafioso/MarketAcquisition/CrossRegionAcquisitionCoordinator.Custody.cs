using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using MarketMafioso.Quartermaster;

namespace MarketMafioso.MarketAcquisition;

/// <summary>One plan line's end-of-run result where it differs from the plan.</summary>
public sealed record CrossRegionLineResult(
    uint ItemId,
    string ItemName,
    uint Bought,
    uint CountedElsewhere,
    uint Collected,
    uint StowPlanned,
    uint Stowed,
    IReadOnlyList<string> Codes,
    IReadOnlyList<string>? Notes = null);

/// <summary>
/// Counted-stock collection and delivered stow. Sequencing: counted stock on the shopper rides home with the
/// haul; every other source is collected after the haul, one courier transfer per source, and the stow runs
/// once at the end. Each other source costs one switch onto it and the courier ends back on the primary, which
/// is the minimum wherever the collection is placed; collecting after the haul settles the gil-funded haul first
/// and lets one stow open each home retainer once for everything delivered.
/// </summary>
public sealed partial class CrossRegionAcquisitionCoordinator
{
    public const string CodeCountedStockOnCarrier = "CountedStockOnCarrier";
    public const string CodeCollectRejected = "CollectRejected";
    public const string CodeCollectSourceSwitchFailed = "CollectSourceSwitchFailed";
    public const string CodeCollectReturnSwitchFailed = "CollectReturnSwitchFailed";
    public const string CodeCollectBagsUnavailable = "CollectBagsUnavailable";
    public const string CodeCollectRunFailed = "CollectRunFailed";
    // Quartermaster's own refusals of a transfer whose source is the carrier; kept verbatim as the collection's code.
    public const string CodeCarrierGilShort = "CarrierGilShort";
    public const string CodeCarrierStockShort = "CarrierStockShort";
    public const string CodeCarrierSourceUnsupported = "CarrierSourceUnsupported";
    public const string CodeCountedStockNotFound = "CountedStockNotFound";
    public const string CodeCountedShort = "CountedShort";
    public const string CodeCountedRetrievalUnavailable = "CountedRetrievalUnavailable";
    public const string CodeCountedRetrievalRejected = "CountedRetrievalRejected";
    public const string CodeCountedRetrievalSubmitFailed = "CountedRetrievalSubmitFailed";
    public const string CodeCountedRetrievalIncomplete = "CountedRetrievalIncomplete";
    public const string CodeCountedRetrievalTimedOut = "CountedRetrievalTimedOut";
    public const string CodeCountedRetrievalCancelled = "CountedRetrievalCancelled";
    /// <summary>The deadline cancel found the retrieval running and it had not ended <see cref="RetrievalStopGrace"/> later; the bags decide.</summary>
    public const string CodeCountedRetrievalStopUnconfirmed = "CountedRetrievalStopUnconfirmed";
    public const string CodeCountedRetrievalScopeNarrowed = "CountedRetrievalScopeNarrowed";
    /// <summary>A retrieval limited to the chosen retainers ran, and they held fewer units than were counted.</summary>
    public const string CodeCountedRetrievalSourceShort = "CountedRetrievalSourceShort";
    /// <summary>Quartermaster refused the chosen retainers (unknown, unassigned, or an invalid restriction); nothing was retrieved.</summary>
    public const string CodeCountedRetrievalSourceRefused = "CountedRetrievalSourceRefused";
    /// <summary>A chosen retainer could not be reached, so its units were not retrieved; the outcome names it.</summary>
    public const string CodeCountedRetrievalSourceUnreached = "CountedRetrievalSourceUnreached";
    /// <summary>Quartermaster's operation code when every allowed source was reached and together held too few.</summary>
    private const string QuartermasterSourceRestrictionShort = "SourceRestrictionShort";
    /// <summary>Quartermaster's warning receipt for an allowed source it could not reach.</summary>
    private const string QuartermasterSourceRetainerUnreached = "SourceRetainerUnreached";
    public const string CodeStowUnavailable = "StowUnavailable";
    public const string CodeStowPrimarySwitchFailed = "StowPrimarySwitchFailed";
    public const string CodeStowRejected = "StowRejected";
    public const string CodeStowSubmitFailed = "StowSubmitFailed";
    public const string CodeStowNoRoom = "StowNoRoom";
    public const string CodeStowPartial = "StowPartial";
    public const string CodeStowFailed = "StowFailed";
    public const string CodeStowIndeterminate = "StowIndeterminate";
    public const string CodeStowNotObserved = "StowNotObserved";
    public const string CodeStowTimedOut = "StowTimedOut";
    public const string CodeStowCancelled = "StowCancelled";
    public const string CodeStowBaselineUnavailable = "StowBaselineUnavailable";
    public const string CodeStowBagsUnavailable = "StowBagsUnavailable";
    public const string CodeStowNotCarried = "StowNotCarried";
    /// <summary>Stow line code: delivered units the bags no longer hold, so they were not asked for.</summary>
    public const string LineCodeNotCarried = "NotCarried";

    /// <summary>A counted-stock retrieval not settled this long after its persisted submission is cancelled.</summary>
    public static readonly TimeSpan RetrievalDeadline = TimeSpan.FromMinutes(10);
    /// <summary>How long a retrieval Quartermaster is stopping after the deadline cancel is followed before the bags decide.</summary>
    public static readonly TimeSpan RetrievalStopGrace = TimeSpan.FromMinutes(2);
    /// <summary>A delivered stow not settled this long after its persisted submission is cancelled.</summary>
    public static readonly TimeSpan StowDeadline = TimeSpan.FromMinutes(15);
    /// <summary>An intermediate cycle with an open courier forward waits up to this long before giving up so Primary is not logged out mid-forward.</summary>
    public static readonly TimeSpan IntermediateForwardDeadline = TimeSpan.FromMinutes(45);

    private const string RetainersContainer = "retainers";
    private const string BagsContainer = "bags";
    private static readonly TimeSpan CustodyPollInterval = TimeSpan.FromSeconds(2);

    private DateTimeOffset? collectBagWaitStartedUtc;
    private DateTimeOffset? stowBagWaitStartedUtc;
    private DateTimeOffset nextCustodyPollUtc;
    // A retrieval or stow submit that did not reach Quartermaster: when it first failed, and why the step last waited.
    private DateTimeOffset? custodySubmitFailingSinceUtc;
    // Some attempt in the current submit window may have reached Quartermaster, so giving up must withdraw it there.
    private bool custodySubmitMayHaveLanded;
    private string? custodyWaitReason;

    private void ResetCustodySubmitWindow()
    {
        custodySubmitFailingSinceUtc = null;
        custodySubmitMayHaveLanded = false;
    }
    /// <summary>Quartermaster's code for an execution that stopped before any item moved.</summary>
    private const string QuartermasterExecutionFailedBeforeMovement = "ExecutionFailed";

    private enum CourierLeg
    {
        Fund,
        Haul,
        Collect,
    }

    // ---- Courier legs -----------------------------------------------------------------------

    private static CourierLeg? LegOf(CrossRegionAcquisitionPhase phase) => phase switch
    {
        CrossRegionAcquisitionPhase.FundingShopper => CourierLeg.Fund,
        CrossRegionAcquisitionPhase.HaulingToPrimary => CourierLeg.Haul,
        CrossRegionAcquisitionPhase.CollectingCountedStock => CourierLeg.Collect,
        _ => null,
    };

    /// <summary>The courier leg an interrupted session holds custody in, or null when it holds none.</summary>
    private CourierLeg? InterruptedCourierLeg() => session.InterruptedPhase switch
    {
        CrossRegionAcquisitionPhase.CollectingCountedStock =>
            CurrentCollection()?.State == CrossRegionCollectionState.Shipping ? CourierLeg.Collect : null,
        { } phase => LegOf(phase),
        null => null,
    };

    private Guid? RunIdOf(CourierLeg leg) => leg switch
    {
        CourierLeg.Fund => session.FundRunId,
        CourierLeg.Haul => session.HaulRunId,
        _ => CurrentCollection()?.RunId,
    };

    private void SetRunId(CourierLeg leg, Guid id)
    {
        switch (leg)
        {
            case CourierLeg.Fund:
                session.FundRunId = id;
                break;
            case CourierLeg.Haul:
                session.HaulRunId = id;
                break;
            default:
                if (CurrentCollection() is { } collection)
                    collection.RunId = id;
                break;
        }
    }

    private string? RequestIdOf(CourierLeg leg) => leg switch
    {
        CourierLeg.Fund => session.FundRequestId,
        CourierLeg.Haul => session.HaulRequestId,
        _ => CurrentCollection()?.RequestId,
    };

    private static string LegNoun(CourierLeg leg) => leg switch
    {
        CourierLeg.Fund => "funding",
        CourierLeg.Haul => "the return haul",
        _ => "the collection",
    };

    private static ImmutableArray<QuartermasterCourierItem> ToCourierItems(IEnumerable<CrossRegionManifestLine> lines) =>
        lines.Select(line => new QuartermasterCourierItem(line.ItemId, line.ItemName, line.IsHq, (int)Math.Min(line.Quantity, int.MaxValue)))
            .ToImmutableArray();

    // ---- Planning ---------------------------------------------------------------------------

    /// <summary>
    /// Splits the plan's counted stock by source. The primary's own stock is ignored; the shopper's rides home with
    /// the haul. Bag stock on the courier carrier is sent by the carrier itself when its Quartermaster can and the
    /// HQ split is known; otherwise (and for its retainers) it is reported, not attempted.
    /// </summary>
    private void PlanCountedStock(QuartermasterCourierCarrier? carrier)
    {
        bool IsCarrier(CrossRegionCharacter source) =>
            carrier is { Configured: true } && carrier.LocalContentId == source.LocalContentId && carrier.HomeWorldId == source.HomeWorldId;
        if (session.RequestDocumentSnapshot is not { } document)
            return;
        session.CountedStockPlanned = true;
        // Retainers outside a narrowed scope are only safe from the retrieval when it can be limited to the counted ones.
        var restrictable = custody is { HasShortageSourceRetainers: true };
        var bySource = new List<(CrossRegionCharacter Source, Dictionary<(uint ItemId, string HqPolicy), CrossRegionCountedLine> Lines)>();
        var seen = new HashSet<(ulong LocalContentId, uint HomeWorldId, bool InRetainers, uint ItemId, string Policy)>();
        foreach (var line in document.Lines)
        {
            var policy = MarketAcquisitionPolicy.NormalizeHqPolicy(line.HqPolicy);
            foreach (var counted in line.CountedStock ?? [])
            {
                if (counted.LocalContentId == 0 || counted.HomeWorldId == 0 || counted.Quantity == 0)
                    continue;
                var source = new CrossRegionCharacter(counted.LocalContentId, counted.HomeWorldId, counted.CharacterName, counted.HomeWorldName);
                if (source.Matches(session.Primary))
                    continue;
                var inRetainers = string.Equals(counted.Container, RetainersContainer, StringComparison.OrdinalIgnoreCase);
                if (!inRetainers && !string.Equals(counted.Container, BagsContainer, StringComparison.OrdinalIgnoreCase))
                {
                    log($"Counted stock for {line.ItemName} on {source.Label} names unknown container '{counted.Container}'; it is not collected.", null);
                    continue;
                }
                // Plan lines for the same item and quality policy count the same containers: each is counted once.
                if (!seen.Add((source.LocalContentId, source.HomeWorldId, inRetainers, line.ItemId, policy)))
                    continue;
                var hq = CountedHq(line.HqPolicy, counted);
                if (IsCarrier(source))
                {
                    var why = carrier!.CanSendOwnStock != true ? "the courier carrier cannot also be a transfer source"
                        : inRetainers ? "the carrier's retainers are not retrieved"
                        : hq is null ? "its HQ/NQ split was not observed"
                        : null;
                    if (why is not null)
                    {
                        session.NotCollected.Add(new(line.ItemId, line.ItemName, source.Label, counted.Quantity, CodeCountedStockOnCarrier));
                        log($"{CodeCountedStockOnCarrier}: {counted.Quantity} {line.ItemName} counted on {source.Label} ({counted.Container}) stays put; {why}.", null);
                        continue;
                    }
                }
                if (inRetainers && IsCountedRetainerScopeNarrowed(document, source) && CountedRetainerIds(document, source, restrictable) is null)
                {
                    session.NotCollected.Add(new(line.ItemId, line.ItemName, source.Label, counted.Quantity, CodeCountedRetrievalScopeNarrowed));
                    log($"{CodeCountedRetrievalScopeNarrowed}: {counted.Quantity} {line.ItemName} counted on {source.Label}'s chosen retainers stays put.", null);
                    continue;
                }
                var entry = bySource.FindIndex(candidate => candidate.Source.Matches(source));
                if (entry < 0)
                {
                    bySource.Add((source, new()));
                    entry = bySource.Count - 1;
                }
                var lines = bySource[entry].Lines;
                var key = (line.ItemId, policy);
                var current = lines.GetValueOrDefault(key) ?? new CrossRegionCountedLine(line.ItemId, line.ItemName, line.HqPolicy, 0, 0, HqSplitKnown: true);
                lines[key] = inRetainers
                    ? current with
                    {
                        RetainerQuantity = checked(current.RetainerQuantity + counted.Quantity),
                        RetainerHqQuantity = checked(current.RetainerHqQuantity + (hq ?? 0)),
                        HqSplitKnown = current.HqSplitKnown && hq is not null,
                    }
                    : current with
                    {
                        BagQuantity = checked(current.BagQuantity + counted.Quantity),
                        BagHqQuantity = checked(current.BagHqQuantity + (hq ?? 0)),
                        HqSplitKnown = current.HqSplitKnown && hq is not null,
                    };
            }
        }
        foreach (var (source, lines) in bySource)
        {
            var collection = new CrossRegionCollection
            {
                Source = source,
                FromCarrier = IsCarrier(source),
                Lines = lines.Values.ToList(),
                SourceRetainerIds = lines.Values.Any(line => line.RetainerQuantity > 0) && IsCountedRetainerScopeNarrowed(document, source)
                    ? CountedRetainerIds(document, source, restrictable)
                    : null,
            };
            if (source.Matches(session.Shopper))
                session.ShopperCounted = collection;
            else
                session.Collections.Add(collection);
        }
    }

    /// <summary>
    /// Whether the plan counted only some of this character's retainers. An unrestricted retrieval takes from
    /// whichever retainers hold the item, so those units are collected only when Quartermaster can limit the
    /// retrieval to the counted retainers (<see cref="CountedRetainerIds"/>); otherwise they are reported.
    /// </summary>
    private static bool IsCountedRetainerScopeNarrowed(MarketAcquisitionRequestDocument document, CrossRegionCharacter source) =>
        !MarketAcquisitionStockScope.CountedRetainers(document, source.LocalContentId, source.HomeWorldId).All;

    /// <summary>
    /// The retainers a narrowed scope counted, when the retrieval can be limited to them
    /// (shortageSourceRetainers.v1); null when it cannot or nothing is ticked.
    /// </summary>
    private static List<ulong>? CountedRetainerIds(MarketAcquisitionRequestDocument document, CrossRegionCharacter source, bool restrictable) =>
        restrictable &&
        MarketAcquisitionStockScope.CountedRetainers(document, source.LocalContentId, source.HomeWorldId) is { All: false, IsNone: false } scope
            ? scope.Ids.Order().ToList()
            : null;

    /// <summary>How many of a counted source's units are HQ: implied by an HQ-only/NQ-only line, else as observed.</summary>
    private static uint? CountedHq(string hqPolicy, MarketAcquisitionCountedStockSource counted) =>
        MarketAcquisitionPolicy.NormalizeHqPolicy(hqPolicy) switch
        {
            "HqOnly" => counted.Quantity,
            "NqOnly" => 0,
            _ => counted.HqQuantity is { } hq && hq <= counted.Quantity ? hq : null,
        };

    private bool HasShopperCountedStock => session.ShopperCounted is { Lines.Count: > 0 };

    private CrossRegionCollection? CurrentCollection() => session.Collections.FirstOrDefault(collection => !collection.IsSettled);

    private string CollectingMessage() => CurrentCollection() is { } collection
        ? $"Collecting counted stock from {collection.Source.Label}."
        : $"Returning to {session.Primary?.Label}.";

    // ---- After delivery ---------------------------------------------------------------------

    /// <summary>The haul (or the no-haul return) is done and the primary is logged in: collect, then stow, then finish.</summary>
    private void AfterDelivery(string summary)
    {
        if (session.Phase == CrossRegionAcquisitionPhase.HaulingToPrimary)
        {
            session.HaulDelivered = true;
            if (session.ShopperCounted is { State: CrossRegionCollectionState.Shipping } shopperCounted)
                shopperCounted.State = CrossRegionCollectionState.Completed;
            // Folded pickups reached the primary with the haul; CurrentCollection skips them from here on.
            SettleFoldedPickups();
        }
        session.DeliverySummary ??= summary;
        // Collections are final-cycle work; an intermediate cycle goes straight to its stow.
        if (!session.IsIntermediateCycle && CurrentCollection() is not null)
        {
            ResetCustodyTransients();
            SetPhase(CrossRegionAcquisitionPhase.CollectingCountedStock, CollectingMessage());
            return;
        }
        AfterCollections();
    }

    private void AfterCollections()
    {
        if (session.RequestDocumentSnapshot?.StowAfterDelivery == true && session.Stow is not { Settled: true })
        {
            ResetCustodyTransients();
            SetPhase(CrossRegionAcquisitionPhase.StowingDelivered, "Stowing delivered items.");
            return;
        }
        Complete(FinalSummary());
    }

    private void ResetCustodyTransients()
    {
        session.CharacterSwitchAttempts = 0;
        lastSwitchRequestUtc = null;
        switchWaitStartedUtc = null;
        collectBagWaitStartedUtc = null;
        stowBagWaitStartedUtc = null;
        awaitingRunAppearanceSinceUtc = null;
        submitFailingSinceUtc = null;
        historyIndexingRetries = 0;
        nextSubmitRetryUtc = DateTimeOffset.MinValue;
        ResetCustodySubmitWindow();
        custodyWaitReason = null;
        nextSwitchPollUtc = DateTimeOffset.MinValue;
        lastSwitchRefusal = null;
        nextCustodyPollUtc = DateTimeOffset.MinValue;
    }

    // ---- Collection -------------------------------------------------------------------------

    private void TickCollecting(DateTimeOffset now)
    {
        var collection = CurrentCollection();
        if (collection is null)
        {
            // Every source settled; the run ends on the primary.
            var primary = session.Primary!;
            if (!primary.Matches(game.LoggedInCharacter))
            {
                DriveCharacterSwitch(primary, CrossRegionAcquisitionPhase.CollectingCountedStock, CodeCollectReturnSwitchFailed, now);
                return;
            }
            ResetCustodyTransients();
            AfterCollections();
            return;
        }
        if (collection.State == CrossRegionCollectionState.Shipping)
        {
            TickCourier(CourierLeg.Collect, now);
            return;
        }
        if (!collection.HomeChecked)
        {
            // Before any switch onto the source: stock already on its home character is not collected.
            KeepCountedStockAtHome(collection);
            if (collection.IsSettled)
                return;
        }
        // The carrier sends its own stock while the primary (the destination and paired owner) stays logged in.
        var loginAs = collection.FromCarrier ? session.Primary! : collection.Source;
        if (!loginAs.Matches(game.LoggedInCharacter))
        {
            // A source that cannot be reached is not collected; the run moves on to the rest and the stow.
            DriveCharacterSwitch(loginAs, CrossRegionAcquisitionPhase.CollectingCountedStock, CodeCollectSourceSwitchFailed, now,
                onExhausted: detail =>
                {
                    SettleNotCollected(collection, CodeCollectSourceSwitchFailed, detail);
                    ResetCustodyTransients();
                });
            return;
        }
        if (session.CharacterSwitchAttempts > 0 || lastSwitchRequestUtc is not null || switchWaitStartedUtc is not null)
        {
            session.CharacterSwitchAttempts = 0;
            lastSwitchRequestUtc = null;
            switchWaitStartedUtc = null;
        }
        var index = session.Collections.IndexOf(collection);
        if (!collection.RetrievalSettled)
        {
            if (collection.State == CrossRegionCollectionState.Pending)
            {
                collection.State = CrossRegionCollectionState.Retrieving;
                Save();
            }
            TickRetrieval(collection, index, now);
            return;
        }
        List<CrossRegionManifestLine> manifest;
        if (collection.FromCarrier)
            manifest = CarrierManifest(collection);
        else
        {
            if (ReadSourceBags(collection, now) is not { } bags)
                return;
            (manifest, var outcomes) = Allocate(collection, CarriedByVariant(bags));
            collection.Outcomes = outcomes;
        }
        if (manifest.Count == 0)
        {
            SettleNotCollected(collection, CodeCountedStockNotFound,
                $"None of the counted stock is in {collection.Source.CharacterName}'s bags.");
            return;
        }
        // I1: the collect request id and manifest are durable before the courier sees them.
        collection.Attempt++;
        collection.RequestId = CrossRegionAcquisitionSession.CollectRequestIdFor(session.SessionId, index, collection.Attempt);
        collection.RunId = null;
        collection.Manifest = manifest;
        collection.Direct = DirectRouteFor(manifest, DeliveredItems(), collection.Source, $"The collection from {collection.Source.Label}");
        collection.State = CrossRegionCollectionState.Shipping;
        submitFailingSinceUtc = null;
        awaitingRunAppearanceSinceUtc = null;
        SetPhase(CrossRegionAcquisitionPhase.CollectingCountedStock,
            $"Collecting {manifest.Sum(line => (long)line.Quantity):N0} item(s) from {collection.Source.Label}" +
            (collection.Direct is { } direct ? $" straight to {direct.Destination.Label}." : "."));
        SubmitCourier(CourierLeg.Collect);
    }

    private IReadOnlyList<CrossRegionBagStack>? ReadSourceBags(CrossRegionCollection collection, DateTimeOffset now)
    {
        var bags = game.ReadCarriedBags();
        if (bags is not null)
        {
            collectBagWaitStartedUtc = null;
            return bags;
        }
        collectBagWaitStartedUtc ??= now;
        if (now - collectBagWaitStartedUtc.Value >= BagReadTimeout)
        {
            collectBagWaitStartedUtc = null;
            if (collection == session.ShopperCounted)
                Fail(CrossRegionAcquisitionPhase.ClosingMarketBoardForHaul, "BagsUnavailable",
                    $"Could not read {collection.Source.CharacterName}'s bags within {BagReadTimeout.TotalSeconds:N0}s.", canResumeCourier: false);
            else
                SettleNotCollected(collection, CodeCollectBagsUnavailable,
                    $"Could not read {collection.Source.CharacterName}'s bags within {BagReadTimeout.TotalSeconds:N0}s.");
        }
        else
            session.LastMessage = $"Waiting for {collection.Source.CharacterName}'s bags to load.";
        return null;
    }

    private void SettleNotCollected(CrossRegionCollection collection, string code, string detail)
    {
        // A retrieval still open for this source has nobody to collect for it any more: withdraw it.
        if (collection.RetrievalRequestId is { } retrieval && !collection.RetrievalSettled)
            CancelCustodyRequest(retrieval, $"MarketMafioso is not collecting from {collection.Source.Label} ({code}).");
        collection.State = CrossRegionCollectionState.NotCollected;
        collection.OutcomeCode = code;
        collection.Detail = detail;
        log($"{code}: counted stock on {collection.Source.Label} is not collected. {detail}", null);
        session.LastMessage = $"{collection.Source.Label}: not collected. {detail}";
        collectBagWaitStartedUtc = null;
        Save();
    }

    private void OnCollectShipped()
    {
        if (CurrentCollection() is not { } collection)
            return;
        collection.State = CrossRegionCollectionState.Completed;
        session.CourierPhaseSummary = null;
        ResetCustodyTransients();
        session.LastMessage = $"Collected {collection.Manifest.Sum(line => (long)line.Quantity):N0} item(s) from {collection.Source.Label}" +
                              (collection.Direct is { } direct ? $" straight to {direct.Destination.Label}." : ".");
        Save();
    }

    /// <summary>
    /// A collect courier run failed with nothing in custody: no item or gil of this source is unaccounted for, so
    /// the source is not collected and the run moves on. Units it may have delivered are not claimed for the stow.
    /// </summary>
    private void OnCollectFailedWithoutCustody(QuartermasterCourierRun run)
    {
        if (CurrentCollection() is not { } collection)
            return;
        session.CourierPhaseSummary = null;
        SettleNotCollected(collection, IsCarrierRefusal(run.Code) ? run.Code! : CodeCollectRunFailed,
            $"Courier collection {run.State.ToLowerInvariant()} with nothing in custody ({run.Code ?? run.State}): {run.Detail ?? "no detail"}" +
            DirectFailureNote(CourierLeg.Collect));
        ResetCustodyTransients();
    }

    private void OnCollectRejected(string code, string message)
    {
        if (CurrentCollection() is not { } collection)
            return;
        SettleNotCollected(collection, IsCarrierRefusal(code) ? code : CodeCollectRejected, $"Quartermaster rejected the transfer ({code}): {message}");
        ResetCustodyTransients();
    }

    private static bool IsCarrierRefusal(string? code) => code is CodeCarrierGilShort or CodeCarrierStockShort or CodeCarrierSourceUnsupported;

    /// <summary>
    /// Caps each counted line by what is observed in the source's bags now: the counted bag quantity, plus the
    /// counted retainer quantity once a retrieval ran. Either takes NQ first, then HQ. A shortfall is reported, not retried.
    /// </summary>
    private (List<CrossRegionManifestLine> Manifest, List<CrossRegionLineOutcome> Outcomes) Allocate(
        CrossRegionCollection collection,
        Dictionary<(uint ItemId, bool IsHq), ulong> available)
    {
        var taken = new Dictionary<(uint ItemId, bool IsHq), (string Name, ulong Quantity)>();
        var outcomes = new List<CrossRegionLineOutcome>();
        foreach (var line in collection.Lines)
        {
            ulong cap = line.BagQuantity + (collection.RetrievalAttempted ? line.RetainerQuantity : 0u);
            if (cap == 0)
                continue;
            bool[] qualities = MarketAcquisitionPolicy.NormalizeHqPolicy(line.HqPolicy) switch
            {
                "HqOnly" => [true],
                "NqOnly" => [false],
                _ => [false, true],
            };
            var remaining = cap;
            foreach (var hq in qualities)
            {
                var key = (line.ItemId, hq);
                var take = Math.Min(remaining, available.GetValueOrDefault(key));
                if (take == 0)
                    continue;
                available[key] -= take;
                remaining -= take;
                var previous = taken.GetValueOrDefault(key);
                taken[key] = (line.ItemName, previous.Quantity + take);
            }
            if (remaining > 0)
            {
                var unreached = collection.UnreachedSources.Where(source => source.ItemId == line.ItemId).ToList();
                var code = line.RetainerQuantity > 0 && collection.RetrievalAttempted && unreached.Count > 0
                    ? CodeCountedRetrievalSourceUnreached
                    : collection.RetrievalOutcomeCode is not null && line.RetainerQuantity > 0 && collection.RetrievalAttempted
                        ? collection.RetrievalOutcomeCode
                        : CodeCountedShort;
                var sourceLabel = code == CodeCountedRetrievalSourceUnreached
                    ? $"{collection.Source.Label} · {string.Join(", ", unreached.Select(source => source.Name).Distinct())}"
                    : collection.Source.Label;
                outcomes.Add(new(line.ItemId, line.ItemName, sourceLabel, (uint)Math.Min(remaining, uint.MaxValue), code));
                log($"{code}: {collection.Source.Label} holds {cap - remaining} of {cap} counted {line.ItemName} ({line.HqPolicy}) in bags; " +
                    $"{remaining} not collected.", null);
            }
        }
        var manifest = taken
            .Where(entry => entry.Value.Quantity > 0)
            .Select(entry => new CrossRegionManifestLine(entry.Key.ItemId, entry.Value.Name, entry.Key.IsHq, (uint)Math.Min(entry.Value.Quantity, uint.MaxValue)))
            .OrderBy(line => line.ItemId)
            .ThenBy(line => line.IsHq)
            .ToList();
        return (manifest, outcomes);
    }

    /// <summary>
    /// The carrier's counted bag stock by variant. Quartermaster checks the carrier's live bags and refuses a short
    /// transfer before anything moves. Lines for the same item count the same bags, so each variant takes the
    /// largest line's count rather than their sum.
    /// </summary>
    private static List<CrossRegionManifestLine> CarrierManifest(CrossRegionCollection collection) =>
        collection.Lines
            .SelectMany(line =>
            {
                var hq = Math.Min(line.BagHqQuantity, line.BagQuantity);
                return new[] { (line.ItemId, line.ItemName, IsHq: false, Quantity: line.BagQuantity - hq), (line.ItemId, line.ItemName, IsHq: true, Quantity: hq) };
            })
            .Where(entry => entry.Quantity > 0)
            .GroupBy(entry => (entry.ItemId, entry.IsHq))
            .Select(group => new CrossRegionManifestLine(group.Key.ItemId, group.First().ItemName, group.Key.IsHq, group.Max(entry => entry.Quantity)))
            .OrderBy(line => line.ItemId)
            .ThenBy(line => line.IsHq)
            .ToList();

    private static Dictionary<(uint ItemId, bool IsHq), ulong> CarriedByVariant(IEnumerable<CrossRegionBagStack> bags) =>
        bags.GroupBy(stack => (stack.ItemId, stack.IsHq))
            .ToDictionary(group => group.Key, group => group.Aggregate(0UL, (total, stack) => total + stack.Quantity));

    /// <summary>
    /// Adds the shopper's counted stock to the reconciled purchases. Counted units come only from what remains
    /// in the bags after the purchases, so nothing is counted twice.
    /// </summary>
    private IReadOnlyList<CrossRegionManifestLine> AddShopperCountedStock(
        IReadOnlyList<CrossRegionManifestLine> purchased,
        IReadOnlyList<CrossRegionBagStack> bags)
    {
        if (session.ShopperCounted is not { Lines.Count: > 0 } shopperCounted)
            return purchased;
        var available = CarriedByVariant(bags);
        foreach (var line in purchased)
        {
            var key = (line.ItemId, line.IsHq);
            available[key] = available.GetValueOrDefault(key) - Math.Min(available.GetValueOrDefault(key), line.Quantity);
        }
        var (counted, outcomes) = Allocate(shopperCounted, available);
        shopperCounted.Outcomes = outcomes;
        shopperCounted.Manifest = counted;
        shopperCounted.State = counted.Count > 0 ? CrossRegionCollectionState.Shipping : CrossRegionCollectionState.NotCollected;
        shopperCounted.OutcomeCode = counted.Count > 0 ? null : CodeCountedStockNotFound;
        return purchased.Concat(counted)
            .GroupBy(line => (line.ItemId, line.IsHq))
            .Select(group => new CrossRegionManifestLine(group.Key.ItemId, group.First().ItemName, group.Key.IsHq,
                (uint)Math.Min(group.Aggregate(0UL, (total, line) => total + line.Quantity), uint.MaxValue),
                group.Aggregate(0UL, (total, line) => total + line.SpentGil)))
            .OrderBy(line => line.ItemId)
            .ThenBy(line => line.IsHq)
            .ToArray();
    }

    // ---- Retainer retrieval on the source ----------------------------------------------------

    /// <summary>
    /// Chains Quartermaster's batched retrieval on the logged-in source for counted retainer stock. The request
    /// id, operation id, submission time and items are persisted before submission so a replay is idempotent;
    /// a settled retrieval is never resubmitted.
    /// </summary>
    private void TickRetrieval(CrossRegionCollection collection, int index, DateTimeOffset now)
    {
        var retainerLines = collection.Lines.Where(line => line.RetainerQuantity > 0).ToList();
        if (retainerLines.Count == 0)
        {
            SettleRetrieval(collection, attempted: false, code: null, detail: null);
            return;
        }
        if (collection.RetrievalRequestId is null)
        {
            if (custody is null || !custody.HasAutomaticRetrieval)
            {
                SettleRetrieval(collection, attempted: false, CodeCountedRetrievalUnavailable,
                    "Quartermaster does not advertise automatic retrieval.");
                return;
            }
            if (collection.SourceRetainerIds is { Count: > 0 } && !custody.HasShortageSourceRetainers)
            {
                SettleRetrieval(collection, attempted: false, CodeCountedRetrievalScopeNarrowed,
                    $"Quartermaster no longer advertises {QuartermasterIpcClient.ShortageSourceRetainersCapability}, so the retrieval cannot be limited to the chosen retainers.");
                return;
            }
            if (ReadSourceBags(collection, now) is not { } bags)
                return;
            var carried = bags.GroupBy(stack => stack.ItemId).ToDictionary(group => group.Key, group => group.Aggregate(0L, (total, stack) => total + stack.Quantity));
            collection.RetrievalItems = retainerLines
                .GroupBy(line => line.ItemId)
                .Select(group =>
                {
                    var shortage = (int)Math.Min(group.Aggregate(0L, (total, line) => total + line.RetainerQuantity), int.MaxValue);
                    var target = (int)Math.Min(carried.GetValueOrDefault(group.Key) + shortage, int.MaxValue);
                    return new CrossRegionRetrievalItem(group.Key, group.First().ItemName, target, shortage);
                })
                .ToList();
            collection.RetrievalRequestId = CrossRegionAcquisitionSession.RetrievalRequestIdFor(session.SessionId, index);
            collection.RetrievalOperationId = collection.RetrievalRequestId + "-op";
            collection.RetrievalSubmittedAtUtc = now;
            ResetCustodySubmitWindow();
            custodyWaitReason = null;
            session.LastMessage = $"Retrieving counted stock from {collection.Source.CharacterName}'s retainers.";
            Save();
        }
        if (collection.RetrievalSubmittedAtUtc is null)
        {
            // Sessions persisted before submit times existed: the deadline starts now.
            collection.RetrievalSubmittedAtUtc = now;
            Save();
        }
        if (now < nextCustodyPollUtc)
            return;
        nextCustodyPollUtc = now + CustodyPollInterval;
        var overdue = now - collection.RetrievalSubmittedAtUtc.Value >= RetrievalDeadline;
        if (custody is null)
        {
            if (overdue)
                TimeOutRetrieval(collection, "Quartermaster is unavailable");
            else
                session.LastMessage = "Waiting for Quartermaster to report the retainer retrieval.";
            return;
        }
        // The deadline's own stop is followed by TimeOutRetrieval below, not held here.
        switch (retrievalStoppingRequestId == collection.RetrievalRequestId
                    ? WithdrawnRequestGate.Proceed
                    : GateWithdrawnRequest(collection.RetrievalRequestId!, "retrieval"))
        {
            case WithdrawnRequestGate.Wait:
                if (overdue)
                    TimeOutRetrieval(collection, "its earlier cancel was not confirmed by Quartermaster");
                return;
            case WithdrawnRequestGate.Retire:
                RetireRetrieval(collection, index, now);
                return;
        }
        var owner = new QuartermasterOwnerScope(collection.Source.LocalContentId, collection.Source.HomeWorldId,
            collection.Source.CharacterName, collection.Source.HomeWorldName);
        if (custody.TryGetOperation(collection.RetrievalOperationId!, owner, out var operation, out var error) &&
            operation is not null && !string.Equals(operation.Status, "not_found", StringComparison.OrdinalIgnoreCase))
        {
            if (!operation.IsTerminal)
            {
                if (overdue)
                    TimeOutRetrieval(collection, $"last status {operation.Status}");
                else
                    session.LastMessage = $"Retrieving counted stock from {collection.Source.CharacterName}'s retainers: {operation.Status}.";
                return;
            }
            // Withdrawn by Stop and cancelled before it started (also after a reload, when the outbox no longer knows
            // how its cancel settled): nothing moved, so it is sent again under a new id instead of settling as cancelled.
            if (collection.RetrievalWithdrawn && retrievalStoppingRequestId != collection.RetrievalRequestId &&
                IsCancelledBeforeStart(operation.Status, operation.Code))
            {
                RetireRetrieval(collection, index, now);
                return;
            }
            if (!overdue && TryRetryRetrievalBeforeMovement(collection, index, operation, now))
                return;
            RecordUnreachedSources(collection, operation);
            var stoppedLate = retrievalStoppingRequestId == collection.RetrievalRequestId
                ? $" It was stopped after the {RetrievalDeadline.TotalMinutes:N0}-minute retrieval deadline; the bags decide what arrived."
                : string.Empty;
            if (operation.Status.Equals("succeeded", StringComparison.OrdinalIgnoreCase) || operation.Status.Equals("completed", StringComparison.OrdinalIgnoreCase))
                SettleRetrieval(collection, attempted: true, code: null, detail: null);
            else if (string.Equals(operation.Code, QuartermasterSourceRestrictionShort, StringComparison.Ordinal))
                SettleRetrieval(collection, attempted: true, CodeCountedRetrievalSourceShort, $"{operation.Status}: {operation.Message ?? operation.Code}{stoppedLate}");
            else if (operation.Status.Equals("rejected", StringComparison.OrdinalIgnoreCase))
                SettleRetrieval(collection, attempted: false, CodeCountedRetrievalRejected, operation.Message ?? operation.Code ?? operation.Status);
            else if (operation.Status.Equals("cancelled", StringComparison.OrdinalIgnoreCase))
                SettleRetrieval(collection, attempted: true, CodeCountedRetrievalCancelled, $"{operation.Code ?? operation.Status}: {operation.Message}{stoppedLate}");
            else
                SettleRetrieval(collection, attempted: true, CodeCountedRetrievalIncomplete, $"{operation.Status}: {operation.Message ?? operation.Code}{stoppedLate}");
            return;
        }
        if (overdue)
        {
            TimeOutRetrieval(collection, custodyWaitReason ?? $"Quartermaster does not report it ({error})");
            return;
        }
        // Retainer work sent while the source is still loading in, zoning or busy with Lifestream fails before any
        // item moves; nothing is submitted until the character can act.
        if (game.ActionBlocker is { } blocker)
        {
            custodyWaitReason = $"the retrieval was not submitted because {blocker}";
            session.LastMessage = $"Waiting to retrieve counted stock from {collection.Source.CharacterName}'s retainers: {blocker}.";
            return;
        }
        // Not known to Quartermaster yet: (re)submit under the persisted identity. A replay returns the existing operation.
        var request = new QuartermasterShortageRequest(
            collection.RetrievalRequestId!,
            collection.RetrievalOperationId!,
            collection.RetrievalSubmittedAtUtc ?? now,
            new QuartermasterOwner(collection.Source.LocalContentId, collection.Source.HomeWorldId, collection.Source.CharacterName, collection.Source.HomeWorldName),
            ExecuteImmediately: true,
            collection.RetrievalItems.Select(item => new QuartermasterShortageTarget(item.ItemId, item.ItemName, item.TargetQuantity, item.ShortageQuantity,
                collection.SourceRetainerIds is { Count: > 0 } ids ? ids : null)).ToImmutableArray());
        if (!custody.TrySubmitShortages(request, out var ack, out error))
        {
            // The same persisted identity is replayed; Quartermaster returns the existing operation if it took the first.
            var unknown = QuartermasterIpcClient.IsAcceptanceUnknown(error);
            custodySubmitMayHaveLanded |= unknown;
            custodySubmitFailingSinceUtc ??= now;
            custodyWaitReason = $"last submit error: {error}";
            if (now - custodySubmitFailingSinceUtc.Value >= SubmitWindow)
            {
                var mayHaveLanded = custodySubmitMayHaveLanded;
                ResetCustodySubmitWindow();
                if (mayHaveLanded)
                {
                    // It may have been taken: withdraw it, then continue with whatever reached the bags.
                    CancelCustodyRequest(collection.RetrievalRequestId!, $"MarketMafioso could not confirm the retrieval within {SubmitWindow.TotalMinutes:N0} minutes.");
                    SettleRetrieval(collection, attempted: true, CodeCountedRetrievalSubmitFailed,
                        $"Retrieval {collection.RetrievalRequestId} was not confirmed by Quartermaster within {SubmitWindow.TotalMinutes:N0} minutes; " +
                        $"cancelled there and continuing with what is in the bags. Last error: {error}");
                }
                else
                    SettleRetrieval(collection, attempted: false, CodeCountedRetrievalSubmitFailed,
                        $"Retrieval {collection.RetrievalRequestId} could not be submitted within {SubmitWindow.TotalMinutes:N0} minutes; nothing was retrieved. Last error: {error}");
                return;
            }
            nextCustodyPollUtc = now + SubmitRetryInterval;
            session.LastMessage = unknown
                ? $"Retrieval acceptance is unknown; checking Quartermaster and resending the same request: {error}"
                : $"Retrieval submission pending; nothing was submitted yet: {error}";
            return;
        }
        ResetCustodySubmitWindow();
        custodyWaitReason = null;
        if (!ack!.Accepted)
        {
            // A refused source restriction is final: the same retainers would be refused again.
            var code = ack.ErrorCode switch
            {
                "unknown_source_retainer" or "invalid_source_restriction" or "source_restriction_requires_immediate" => CodeCountedRetrievalSourceRefused,
                "source_restriction_unavailable" => CodeCountedRetrievalScopeNarrowed,
                _ => CodeCountedRetrievalRejected,
            };
            SettleRetrieval(collection, attempted: false, code,
                (ack.ErrorCode is null ? string.Empty : $"{ack.ErrorCode}: ") + (ack.Message ?? ack.Status) +
                (ack.RetainerId is { } retainerId ? $" (retainer {retainerId})" : string.Empty));
            return;
        }
        session.LastMessage = $"Retrieving counted stock from {collection.Source.CharacterName}'s retainers.";
    }

    /// <summary>
    /// Keeps the chosen sources Quartermaster reported it could not reach, named as the plan counted them, so a
    /// shortfall they cause reads as unreached rather than as the chosen retainers running out.
    /// </summary>
    private void RecordUnreachedSources(CrossRegionCollection collection, QuartermasterOperationStatus operation)
    {
        var receipts = operation.Receipts.IsDefaultOrEmpty
            ? []
            : operation.Receipts.Where(receipt => string.Equals(receipt.Code, QuartermasterSourceRetainerUnreached, StringComparison.Ordinal) &&
                                                  receipt.ItemId is > 0).ToList();
        if (receipts.Count == 0)
            return;
        // Names as the plan knew them: the shopper's own retainer selection and other characters' sources, by content id
        // (a character's world can change).
        var document = session.RequestDocumentSnapshot;
        var known = document is null
            ? []
            : document.OwnRetainerSelection.Concat(document.AdditionalStockSources)
                .Where(key => key.LocalContentId == collection.Source.LocalContentId && key.RetainerId != 0 &&
                              !string.IsNullOrWhiteSpace(key.RetainerName))
                .ToList();
        collection.UnreachedSources = receipts
            .Select(receipt => new CrossRegionUnreachedSource(
                receipt.ItemId!.Value,
                receipt.RetainerId,
                receipt.RetainerId is not { } retainerId ? "saddlebag"
                    : known.FirstOrDefault(key => key.RetainerId == retainerId)?.RetainerName is { Length: > 0 } name ? name
                    : $"retainer {retainerId}",
                receipt.Quantity,
                receipt.Message))
            .ToList();
        foreach (var source in collection.UnreachedSources)
            log($"{CodeCountedRetrievalSourceUnreached}: {collection.Source.Label} · {source.Name} was not reached for item {source.ItemId}" +
                (source.Quantity is { } left ? $" ({left:N0} unit(s) missing)" : string.Empty) + $": {source.Message}", null);
    }

    /// <summary>
    /// The retrieval missed its deadline: withdraw it from Quartermaster and settle as attempted, so the source
    /// (or the shopper's haul) proceeds with whatever reached the bags, capped by the counted quantity.
    /// </summary>
    private void TimeOutRetrieval(CrossRegionCollection collection, string why)
    {
        var now = utcNow();
        var requestId = collection.RetrievalRequestId!;
        if (retrievalStoppingRequestId == requestId)
        {
            // Quartermaster answered stopping: keep following the operation until it ends, for a bounded grace.
            if (now - retrievalStoppingSinceUtc < RetrievalStopGrace)
            {
                session.LastMessage = $"Quartermaster is stopping retrieval {requestId} after the current retainer ({why}); " +
                                      $"waiting up to {RetrievalStopGrace.TotalMinutes:N0} minutes for it to end.";
                return;
            }
            SettleRetrieval(collection, attempted: true, CodeCountedRetrievalStopUnconfirmed,
                $"Retrieval {requestId} was still stopping in Quartermaster {RetrievalStopGrace.TotalMinutes:N0} minutes after the " +
                $"{RetrievalDeadline.TotalMinutes:N0}-minute retrieval deadline ({why}); continuing with what is in the bags. The cancel stays queued.");
            return;
        }
        var outcome = CancelCustodyRequest(requestId, $"MarketMafioso retrieval deadline of {RetrievalDeadline.TotalMinutes:N0} minutes passed.");
        if (outcome is { Status: "stopping" })
        {
            retrievalStoppingRequestId = requestId;
            retrievalStoppingSinceUtc = now;
            log($"{CodeCountedRetrievalTimedOut}: retrieval {requestId} passed the {RetrievalDeadline.TotalMinutes:N0}-minute deadline while running ({why}); " +
                $"Quartermaster stops it after the current retainer. Following it for up to {RetrievalStopGrace.TotalMinutes:N0} more minutes.", null);
            session.LastMessage = $"Quartermaster is stopping retrieval {requestId} after the current retainer.";
            return;
        }
        SettleRetrieval(collection, attempted: true, CodeCountedRetrievalTimedOut,
            $"Retrieval {collection.RetrievalRequestId} did not finish within the {RetrievalDeadline.TotalMinutes:N0}-minute retrieval deadline " +
            $"({why}); cancelled in Quartermaster and continuing with what is in the bags.");
    }

    /// <summary>
    /// A retrieval Quartermaster stopped before any item moved (typically a retainer list that did not open right
    /// after a login) is sent once more under a new attempt-suffixed identity, but only when the bags confirm nothing
    /// arrived. The first identity is terminal in Quartermaster, so the retry cannot double a move.
    /// </summary>
    private bool TryRetryRetrievalBeforeMovement(CrossRegionCollection collection, int index, QuartermasterOperationStatus operation, DateTimeOffset now)
    {
        if (collection.RetrievalAttempt > 0 ||
            !operation.Status.Equals("failed", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(operation.Code, QuartermasterExecutionFailedBeforeMovement, StringComparison.Ordinal) ||
            game.ReadCarriedBags() is not { } bags)
            return false;
        var carried = bags.GroupBy(stack => stack.ItemId).ToDictionary(group => group.Key, group => group.Aggregate(0L, (total, stack) => total + stack.Quantity));
        // TargetQuantity is what the bags held when the retrieval was persisted plus the shortage.
        if (collection.RetrievalItems.Any(item => carried.GetValueOrDefault(item.ItemId) > item.TargetQuantity - item.ShortageQuantity))
            return false;
        var previous = collection.RetrievalRequestId;
        collection.RetrievalAttempt++;
        collection.RetrievalWithdrawn = false;
        collection.RetrievalRequestId = $"{CrossRegionAcquisitionSession.RetrievalRequestIdFor(session.SessionId, index)}-{collection.RetrievalAttempt + 1}";
        collection.RetrievalOperationId = collection.RetrievalRequestId + "-op";
        ResetCustodySubmitWindow();
        custodyWaitReason = null;
        nextCustodyPollUtc = now + CustodyPollInterval;
        log($"Retrieval {previous} on {collection.Source.Label} stopped before any item moved ({operation.Code}: {operation.Message}); " +
            $"the bags gained nothing, so it is sent once more as {collection.RetrievalRequestId}.", null);
        session.LastMessage = $"Retrying the retainer retrieval on {collection.Source.CharacterName}: {operation.Message ?? operation.Code}";
        Save();
        return true;
    }

    private void SettleRetrieval(CrossRegionCollection collection, bool attempted, string? code, string? detail)
    {
        if (retrievalStoppingRequestId == collection.RetrievalRequestId)
            retrievalStoppingRequestId = null;
        collection.RetrievalSettled = true;
        collection.RetrievalAttempted = attempted;
        collection.RetrievalOutcomeCode = code;
        if (code is not null)
        {
            var units = collection.Lines.Sum(line => (long)line.RetainerQuantity);
            log($"{code}: {units} counted retainer unit(s) on {collection.Source.Label}" +
                (attempted ? " were only partly retrieved" : " are not collected") + $". {detail}", null);
        }
        nextCustodyPollUtc = DateTimeOffset.MinValue;
        collectBagWaitStartedUtc = null;
        Save();
    }

    // ---- Delivered stow ---------------------------------------------------------------------

    private void TickStowing(DateTimeOffset now)
    {
        var stow = session.Stow ??= new CrossRegionStow();
        if (stow.Settled)
        {
            AfterStowSettled();
            return;
        }
        var primary = session.Primary!;
        if (stow.RequestId is null)
        {
            var claimed = DeliveredItems();
            var sentDirect = SentDirectItems();
            if (claimed.Count == 0 && sentDirect.Count == 0)
            {
                stow.Settled = true;
                AfterStowSettled();
                return;
            }
            stow.Claimed = claimed;
            stow.SentDirect = sentDirect;
            if (custody is null || !custody.HasDeliveredStow)
            {
                stow.Items = claimed;
                SettleStow(stow, CodeStowUnavailable, $"Quartermaster does not advertise {QuartermasterIpcClient.DeliveredStowCapability}; delivered items stay in the bags.");
                return;
            }
            if (claimed.Count > 0 && session.PrimaryBagBaseline is null)
            {
                SettleStow(stow, CodeStowBaselineUnavailable,
                    "The primary's bags were not recorded before delivery, so delivered units cannot be told from earlier stock; nothing is stowed.");
                return;
            }
            if (!primary.Matches(game.LoggedInCharacter))
            {
                DriveCharacterSwitch(primary, CrossRegionAcquisitionPhase.StowingDelivered, CodeStowPrimarySwitchFailed, now);
                return;
            }
            var items = new List<CrossRegionManifestLine>();
            if (claimed.Count > 0)
            {
                if (ReadPrimaryBags(stow, now) is not { } bags)
                    return;
                items = CapToDelivered(claimed, session.PrimaryBagBaseline!, bags);
            }
            if (items.Count == 0 && sentDirect.Count == 0)
            {
                SettleStow(stow, CodeStowNotCarried, "None of the delivered units are still in the primary's bags beyond what they held at Start.");
                return;
            }
            // Identity, items, forwarding and submit time are durable before Quartermaster sees the request.
            stow.Items = items;
            stow.AllowForward = StowNeedsForward(items);
            stow.RequestId = CrossRegionAcquisitionSession.StowRequestIdFor(session.SessionId, session.CycleNumber);
            stow.SubmittedAtUtc = now;
            ResetCustodySubmitWindow();
            custodyWaitReason = null;
            Save();
        }
        if (stow.SubmittedAtUtc is null)
        {
            // Sessions persisted before submit times existed: the deadline starts now.
            stow.SubmittedAtUtc = now;
            Save();
        }
        if (!primary.Matches(game.LoggedInCharacter))
        {
            DriveCharacterSwitch(primary, CrossRegionAcquisitionPhase.StowingDelivered, CodeStowPrimarySwitchFailed, now);
            return;
        }
        if (now < nextCustodyPollUtc)
            return;
        nextCustodyPollUtc = now + CustodyPollInterval;
        var overdue = now - stow.SubmittedAtUtc.Value >= StowDeadline;
        if (custody is null)
        {
            if (overdue)
                TimeOutStow(stow, "Quartermaster is unavailable");
            else
                session.LastMessage = "Waiting for Quartermaster to report the stow.";
            return;
        }
        switch (GateWithdrawnRequest(stow.RequestId!, "stow"))
        {
            case WithdrawnRequestGate.Wait:
                if (overdue)
                    TimeOutStow(stow, "its earlier cancel was not confirmed by Quartermaster");
                return;
            case WithdrawnRequestGate.Retire:
                if (GateStowForward(stow) == WithdrawnRequestGate.Retire)
                    RetireStow(stow, now);
                else if (overdue)
                    TimeOutStow(stow, "its courier forward was not confirmed withdrawn by Quartermaster");
                return;
        }
        if (!stow.Submitted)
        {
            if (overdue)
            {
                TimeOutStow(stow, custodyWaitReason ?? "the request was never acknowledged");
                return;
            }
            // Retainer work sent while the primary is still loading in, zoning or busy with Lifestream fails before
            // anything moves; nothing is submitted until the character can act.
            if (game.ActionBlocker is { } blocker)
            {
                custodyWaitReason = $"the stow was not submitted because {blocker}";
                session.LastMessage = $"Waiting to stow delivered items: {blocker}.";
                return;
            }
            // A first submit whose acknowledgement was lost may already be held by Quartermaster: adopt it rather
            // than resubmitting or settling it as never submitted.
            if (custody.TryGetDeliveredStow(stow.RequestId!, out var known, out _) && known is { IsNotFound: false })
            {
                ResetCustodySubmitWindow();
                custodyWaitReason = null;
                stow.Submitted = true;
                stow.OperationId = known.OperationId;
                stow.Status = known.Status;
                stow.Lines = known.Lines.ToList();
                nextCustodyPollUtc = now;
                session.LastMessage = $"Quartermaster already holds stow {stow.RequestId}; following it.";
                Save();
                return;
            }
            var request = new QuartermasterDeliveredStowRequest(
                stow.RequestId!,
                new QuartermasterOwner(primary.LocalContentId, primary.HomeWorldId, primary.CharacterName, primary.HomeWorldName),
                StowRequestItems(stow),
                stow.AllowForward);
            if (!custody.TrySubmitDeliveredStow(request, out var ack, out var error))
            {
                // The same request id is replayed; Quartermaster answers a replay with the request it already holds.
                var unknown = QuartermasterIpcClient.IsAcceptanceUnknown(error);
                custodySubmitMayHaveLanded |= unknown;
                custodySubmitFailingSinceUtc ??= now;
                custodyWaitReason = $"last submit error: {error}";
                if (now - custodySubmitFailingSinceUtc.Value >= SubmitWindow)
                {
                    var mayHaveLanded = custodySubmitMayHaveLanded;
                    ResetCustodySubmitWindow();
                    if (mayHaveLanded)
                        CancelCustodyRequest(stow.RequestId!, $"MarketMafioso could not confirm the stow within {SubmitWindow.TotalMinutes:N0} minutes.");
                    SettleStow(stow, CodeStowSubmitFailed,
                        $"Stow {stow.RequestId} did not reach Quartermaster within {SubmitWindow.TotalMinutes:N0} minutes" +
                        (mayHaveLanded ? "; acceptance is unknown, so it was cancelled there" : "; nothing was submitted") +
                        $". What was not stowed stays in the bags. Last error: {error}");
                    return;
                }
                nextCustodyPollUtc = now + SubmitRetryInterval;
                session.LastMessage = unknown
                    ? $"Stow acceptance is unknown; checking Quartermaster and resending the same request: {error}"
                    : $"Stow submission pending; nothing was submitted yet: {error}";
                return;
            }
            ResetCustodySubmitWindow();
            custodyWaitReason = null;
            stow.Status = ack!.Status;
            stow.Lines = ack.Lines.ToList();
            if (ack.IsRejected)
            {
                SettleStow(stow, CodeStowRejected, $"{ack.ErrorCode ?? ack.Status}: {ack.Message}");
                return;
            }
            if (ack.IsNothingToStow)
            {
                stow.Lines = stow.Lines.Select(ClassifyStowLine).ToList();
                SettleStow(stow, StowShortfallCode(stow), ack.Message);
                return;
            }
            stow.Submitted = true;
            stow.OperationId = ack.OperationId;
            session.LastMessage = stow.Lines.Sum(line => (long)line.Planned) is var planned and > 0
                ? $"Stowing {planned:N0} item(s) into home retainers."
                : "Waiting for Quartermaster to settle the stow.";
            Save();
            return;
        }
        if (!custody.TryGetDeliveredStow(stow.RequestId!, out var status, out var statusError))
        {
            if (overdue)
                TimeOutStow(stow, $"status unavailable: {statusError}");
            else
                session.LastMessage = $"Waiting for Quartermaster stow status: {statusError}";
            return;
        }
        if (status!.IsNotFound)
        {
            SettleStow(stow, CodeStowNotObserved, $"Quartermaster no longer reports stow {stow.RequestId}.");
            return;
        }
        MergeStowLines(stow, status);
        // A forward to another character may wait a long time for the courier; on a final cycle the owner's own stow
        // settles the run, while an intermediate cycle waits for the forward to finish before switching back to the shopper.
        if (!status.IsLocalSettled)
        {
            if (overdue)
                TimeOutStow(stow, $"last status {status.Status}");
            else
                session.LastMessage = $"Stowing delivered items: {status.Status}.";
            return;
        }
        if (session.IsIntermediateCycle && status.Forward is { IsSettled: false } pendingForward)
        {
            var forwardOverdue = now - stow.SubmittedAtUtc.Value >= IntermediateForwardDeadline;
            if (forwardOverdue)
                TimeOutStow(stow, $"courier forward did not settle ({pendingForward.State})");
            else
                session.LastMessage = $"Forwarding delivered items to alt homes before the next cycle ({pendingForward.State}).";
            return;
        }
        if (stow.Withdrawn && StowCancelledBeforeStart(stow, status))
        {
            // Withdrawn by Stop and cancelled before it started (also after a reload): sent again under a new id.
            if (GateStowForward(stow) == WithdrawnRequestGate.Retire)
                RetireStow(stow, now);
            else if (overdue)
                TimeOutStow(stow, "its courier forward was not confirmed withdrawn by Quartermaster");
            return;
        }
        if (!overdue && TryRetryStowBeforeMovement(stow, status, now))
            return;
        stow.Status = status.LocalStatus;
        stow.ForwardOpen = status.Forward is { IsSettled: false };
        stow.ForwardCode = status.Forward?.Code;
        stow.Lines = stow.Lines.Select(ClassifyStowLine).ToList();
        if (status.Forward is { IsSettled: true })
            LogForwardOutcomes(stow.Lines, primary.Label);
        else if (stow.ForwardOpen)
            TrackForward(stow, now);
        var code = stow.Status.ToLowerInvariant() switch
        {
            "succeeded" or "partially_succeeded" or QuartermasterIpcClient.DeliveredStowNothingToStow => StowShortfallCode(stow),
            "cancelled" => CodeStowCancelled,
            "indeterminate" => CodeStowIndeterminate,
            "rejected" => CodeStowRejected,
            _ => CodeStowFailed,
        };
        // With a forward, Quartermaster's message describes the courier forward; a shortfall names the owner's own stow.
        SettleStow(stow, code, code is null ? status.Message : LocalStowDetail(stow, status));
    }

    /// <summary>The owner's own stow outcome: its status and code, each line's Stowed/Planned and code, then Quartermaster's message.</summary>
    private static string LocalStowDetail(CrossRegionStow stow, QuartermasterDeliveredStowStatus status)
    {
        var lines = string.Join(", ", stow.Lines.Select(line =>
            $"{(string.IsNullOrWhiteSpace(line.ItemName) ? line.ItemId.ToString() : line.ItemName)}{(line.IsHq ? " HQ" : string.Empty)} " +
            $"{line.Stowed}/{line.Planned} {line.Code}"));
        return $"Local stow {status.LocalStatus}" +
               (status.ErrorCode is { Length: > 0 } errorCode ? $" ({errorCode})" : string.Empty) +
               (lines.Length > 0 ? $"; stowed/planned: {lines}" : string.Empty) +
               (string.IsNullOrWhiteSpace(status.Message) ? "." : $". Quartermaster: {status.Message}");
    }

    /// <summary>
    /// A stow that failed with every requested unit still in the primary's bags moved nothing (typically retainer work
    /// sent before the character could act). It is sent once more under a new attempt-suffixed id, re-capped from the
    /// bags now; the first id is terminal in Quartermaster, so the retry cannot double a deposit.
    /// </summary>
    private bool TryRetryStowBeforeMovement(CrossRegionStow stow, QuartermasterDeliveredStowStatus status, DateTimeOffset now)
    {
        if (stow.Attempt > 0 || status.Forward is not null || stow.Items.Count == 0 ||
            !string.Equals(status.LocalStatus, "failed", StringComparison.OrdinalIgnoreCase) ||
            stow.Lines.Any(line => line.Stowed > 0) ||
            session.PrimaryBagBaseline is not { } baseline ||
            game.ReadCarriedBags() is not { } bags)
            return false;
        var items = CapToDelivered(stow.Claimed, baseline, bags);
        var held = items.GroupBy(line => (line.ItemId, line.IsHq))
            .ToDictionary(group => group.Key, group => group.Aggregate(0UL, (total, line) => total + line.Quantity));
        if (stow.Items.Any(line => held.GetValueOrDefault((line.ItemId, line.IsHq)) < line.Quantity))
            return false;
        var previous = stow.RequestId;
        var failed = LocalStowDetail(stow, status);
        stow.Attempt++;
        stow.Withdrawn = false;
        stow.ForwardCancelSent = false;
        stow.RequestId = $"{CrossRegionAcquisitionSession.StowRequestIdFor(session.SessionId, session.CycleNumber)}-{stow.Attempt + 1}";
        stow.Items = items;
        stow.AllowForward = StowNeedsForward(items);
        stow.Submitted = false;
        stow.OperationId = null;
        stow.Lines = [];
        stow.Status = null;
        ResetCustodySubmitWindow();
        custodyWaitReason = null;
        nextCustodyPollUtc = now + CustodyPollInterval;
        log($"Stow {previous} failed with every unit still in the bags ({failed}); " +
            $"it is sent once more as {stow.RequestId}.", null);
        session.LastMessage = "Retrying the delivered stow: the first attempt moved nothing.";
        Save();
        return true;
    }

    /// <summary>Keeps the acknowledged request, plan and carried counts; takes stowed counts and destinations from the status.</summary>
    private static void MergeStowLines(CrossRegionStow stow, QuartermasterDeliveredStowStatus status)
    {
        var observed = status.Lines
            .GroupBy(line => (line.ItemId, line.IsHq))
            .ToDictionary(group => group.Key, group => group.First());
        stow.Lines = stow.Lines
            .Select(line =>
            {
                if (!observed.TryGetValue((line.ItemId, line.IsHq), out var current))
                    return line;
                var merged = line with
                {
                    Stowed = current.Stowed,
                    Code = current.Code,
                    Destinations = current.Destinations.Count > 0 ? current.Destinations : line.Destinations,
                };
                return current.HasForward ? merged.WithForwards(current.AllForwards) : merged;
            })
            .ToList();
    }

    /// <summary>
    /// A settled line's reason from its counts, so a partly routed line is never reported as plain Stowed: NoHome
    /// stays; otherwise everything stowed = Stowed, short of the plan = PartlyStowed/NotStowed, plan short of what
    /// was carried = NoRoom, and carried short of the request = NotCarried. Units Quartermaster forwards to another
    /// character are not the owner's to stow; a line left with none keeps Quartermaster's code.
    /// </summary>
    private static QuartermasterDeliveredStowLine ClassifyStowLine(QuartermasterDeliveredStowLine line)
    {
        if (line.Code == "NoHome")
            return line;
        var requested = LocalRequested(line);
        if (requested == 0)
            return line;
        var forwarded = line.Requested - requested;
        var carried = Math.Max(0, Math.Min(line.Carried ?? line.Requested, line.Requested) - forwarded);
        var code = line.Stowed >= requested ? "Stowed"
            : line.Stowed < line.Planned ? line.Stowed > 0 ? "PartlyStowed" : "NotStowed"
            : line.Planned < carried ? "NoRoom"
            : carried < requested ? LineCodeNotCarried
            : line.Code;
        return line with { Code = code };
    }

    /// <summary>StowNoRoom when every shortfall is lack of room, StowPartial for any other shortfall, null when none.</summary>
    private static string? StowShortfallCode(CrossRegionStow stow)
    {
        var shortfalls = stow.Lines.Where(line => line.Code != "NoHome" && line.Stowed < LocalRequested(line)).ToList();
        return shortfalls.Count == 0 ? null : shortfalls.All(line => line.Code == "NoRoom") ? CodeStowNoRoom : CodeStowPartial;
    }

    private void TimeOutStow(CrossRegionStow stow, string why)
    {
        CancelCustodyRequest(stow.RequestId!, $"MarketMafioso stow deadline of {StowDeadline.TotalMinutes:N0} minutes passed.");
        SettleStow(stow, CodeStowTimedOut,
            $"Stow {stow.RequestId} did not finish within the {StowDeadline.TotalMinutes:N0}-minute stow deadline ({why}); " +
            "cancelled in Quartermaster. What was not stowed stays in the bags.");
    }

    private IReadOnlyList<CrossRegionBagStack>? ReadPrimaryBags(CrossRegionStow stow, DateTimeOffset now)
    {
        var bags = game.ReadCarriedBags();
        if (bags is not null)
        {
            stowBagWaitStartedUtc = null;
            return bags;
        }
        stowBagWaitStartedUtc ??= now;
        if (now - stowBagWaitStartedUtc.Value >= BagReadTimeout)
        {
            stowBagWaitStartedUtc = null;
            SettleStow(stow, CodeStowBagsUnavailable,
                $"Could not read {session.Primary?.CharacterName}'s bags within the {BagReadTimeout.TotalSeconds:N0}s bag-read limit; nothing is stowed.");
        }
        else
            session.LastMessage = "Waiting for bags to load before stowing.";
        return null;
    }

    /// <summary>
    /// Per item variant: min(delivered by this run, carried now − carried at Start). Units the primary held before
    /// the run are never stowed; a delivered unit no longer in the bags is reported as not carried.
    /// </summary>
    private List<CrossRegionManifestLine> CapToDelivered(
        IReadOnlyList<CrossRegionManifestLine> claimed,
        IReadOnlyList<CrossRegionManifestLine> baseline,
        IReadOnlyList<CrossRegionBagStack> bags)
    {
        var before = baseline.GroupBy(line => (line.ItemId, line.IsHq))
            .ToDictionary(group => group.Key, group => group.Aggregate(0UL, (total, line) => total + line.Quantity));
        var carried = CarriedByVariant(bags);
        var items = new List<CrossRegionManifestLine>();
        foreach (var line in claimed)
        {
            var key = (line.ItemId, line.IsHq);
            var now = carried.GetValueOrDefault(key);
            var gained = now - Math.Min(now, before.GetValueOrDefault(key));
            var quantity = Math.Min(line.Quantity, gained);
            if (quantity < line.Quantity)
                log($"{LineCodeNotCarried}: {line.Quantity - quantity} of {line.Quantity} delivered {line.ItemName}{(line.IsHq ? " HQ" : string.Empty)} " +
                    $"are not stowed; the bags hold {now} against {before.GetValueOrDefault(key)} at Start.", null);
            if (quantity > 0)
                items.Add(line with { Quantity = (uint)quantity });
        }
        return items;
    }

    /// <summary>The primary's carried bags per item variant, for the document's items only.</summary>
    private static List<CrossRegionManifestLine>? PrimaryBagSnapshot(IReadOnlyList<CrossRegionBagStack>? bags, MarketAcquisitionRequestDocument document)
    {
        if (bags is null)
            return null;
        var wanted = document.Lines.Select(line => line.ItemId).ToHashSet();
        return bags.Where(stack => wanted.Contains(stack.ItemId))
            .GroupBy(stack => (stack.ItemId, stack.IsHq))
            .Select(group => new CrossRegionManifestLine(group.Key.ItemId, string.Empty, group.Key.IsHq,
                (uint)Math.Min(group.Aggregate(0UL, (total, stack) => total + stack.Quantity), uint.MaxValue)))
            .OrderBy(line => line.ItemId)
            .ThenBy(line => line.IsHq)
            .ToList();
    }

    private void SettleStow(CrossRegionStow stow, string? code, string? detail)
    {
        stow.Settled = true;
        stow.OutcomeCode = code;
        stow.Detail = detail;
        stowBagWaitStartedUtc = null;
        if (code is not null)
            log($"{code}: delivered stow {stow.RequestId ?? "(not submitted)"} for {stow.Items.Sum(line => (long)line.Quantity)} unit(s). {detail}", null);
        AfterStowSettled();
    }

    // ---- Shopping cycles --------------------------------------------------------------------

    public const string CodeCycleNoProgress = "CycleNoProgress";

    /// <summary>
    /// The stow settled. A final cycle completes; an intermediate cycle that made room (I3) shops again for what is
    /// still unmet, without funding again (D4). One that made no room ends rather than buying into full bags.
    /// </summary>
    private void AfterStowSettled()
    {
        if (!session.IsIntermediateCycle)
        {
            Complete(FinalSummary());
            return;
        }
        var progress = StowProgress(session.Stow);
        if (progress > 0)
        {
            AdvanceCycle(progress);
            return;
        }
        // Final after all. Counted stock on the shopper never rode an intermediate haul, so it is not collected now.
        var cycle = session.CycleNumber;
        session.CycleEndedWithInventoryFull = false;
        log($"{CodeCycleNoProgress}: cycle {cycle} of session {session.SessionId:N} stowed and forwarded nothing; shopping stops.", null);
        if (session.ShopperCounted is { IsSettled: false } shopperCounted)
        {
            shopperCounted.State = CrossRegionCollectionState.NotCollected;
            shopperCounted.OutcomeCode = CodeCycleNoProgress;
            shopperCounted.Detail = "Shopping stopped after a cycle whose stow made no room.";
        }
        session.DeliverySummary = $"{session.DeliverySummary} Stopped after cycle {cycle}: its stow made no room (nothing stowed or forwarded), " +
                                  "so another cycle would only buy into full bags.";
        if (CurrentCollection() is not null)
        {
            ResetCustodyTransients();
            SetPhase(CrossRegionAcquisitionPhase.CollectingCountedStock, CollectingMessage());
            return;
        }
        Complete(FinalSummary());
    }

    /// <summary>Units the stow actually moved out of the primary's bags: stowed, sent direct, or delivered via forward.</summary>
    private static long StowProgress(CrossRegionStow? stow)
    {
        if (stow is null)
            return 0;
        var forwards = stow.Lines.SelectMany(line => line.AllForwards).Where(forward => !forward.IsNeutral && forward.Code != "NoRoom");
        return stow.Lines.Sum(line => (long)line.Stowed) +
               stow.SentDirect.Sum(line => (long)line.Quantity) +
               forwards.Sum(forward => forward.Delivered is { } delivered ? (long)delivered : 0L);
    }

    private void AdvanceCycle(long progress)
    {
        var finished = session.CycleNumber;
        session.CycleSummaries.Add($"{session.DeliverySummary ?? $"Cycle {finished}."} Stowed or forwarded {progress:N0}.");
        session.CycleNumber = finished + 1;
        session.CyclePurchasedManifest = [];
        session.CycleEndedWithInventoryFull = false;
        session.HaulAttempt = 0;
        session.HaulRequestId = null;
        session.HaulRunId = null;
        session.HaulManifest = [];
        session.HaulDirect = null;
        session.HaulMultiDropoff = null;
        session.HaulExtraPickups = null;
        session.HaulDelivered = false;
        session.DeliverySummary = null;
        session.Stow = null;
        session.ShopperStartingStock = null;
        session.ShoppingPausedByUser = false;
        // What the primary's bags hold now (this cycle's leftovers included) is not the next cycle's delivery.
        if (session.Primary?.Matches(game.LoggedInCharacter) == true && session.RequestDocumentSnapshot is { } document &&
            PrimaryBagSnapshot(game.ReadCarriedBags(), document) is { } baseline)
            session.PrimaryBagBaseline = baseline;
        else
            log($"CycleBaselineStale: the primary's bags could not be re-read after cycle {finished}; the next stow compares against the earlier baseline.", null);
        ResetTransientState();
        ResetCustodyTransients();
        var shopper = session.Shopper!;
        var next = $"Cycle {session.CycleNumber}: shopping {session.TargetRegion} again for what is still unmet";
        if (shopper.Matches(game.LoggedInCharacter))
            SetPhase(CrossRegionAcquisitionPhase.PreparingShopRoute, $"{next}.");
        else
            SetPhase(CrossRegionAcquisitionPhase.SwitchingToShopper, $"{next}; switching to {shopper.Label}.");
    }

    // ---- Cancelling open Quartermaster work ------------------------------------------------------

    /// <summary>
    /// Withdraws every retrieval and stow this run submitted that has not settled: a not-started operation is
    /// cancelled, a running one stops after its current retainer. Quartermaster also expires a requested
    /// operation that never starts, so an unreachable Quartermaster here cannot leave one to run much later.
    /// </summary>
    private void CancelOpenCustodyOperations(string reason)
    {
        var collections = (session.ShopperCounted is { } shopper ? new[] { shopper } : Array.Empty<CrossRegionCollection>())
            .Concat(session.Collections)
            .Where(collection => collection.RetrievalRequestId is not null && !collection.RetrievalSettled)
            .ToList();
        var stow = session.Stow is { RequestId: not null, Settled: false } open ? open : null;
        // Recorded before the cancel is sent, so a resume after a reload still knows these ids were withdrawn.
        foreach (var collection in collections)
            collection.RetrievalWithdrawn = true;
        if (stow is not null)
            stow.Withdrawn = true;
        if (collections.Count > 0 || stow is not null)
            Save();
        foreach (var collection in collections)
            CancelCustodyRequest(collection.RetrievalRequestId!, reason);
        if (stow is not null)
            CancelCustodyRequest(stow.RequestId!, reason);
    }

    /// <summary>Quartermaster's code for an operation its requester cancelled before it started (never an operation that ran).</summary>
    private const string QuartermasterCancelledByRequester = "CancelledByRequester";

    private static bool IsCancelledBeforeStart(string? status, string? code) =>
        string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(code, QuartermasterCancelledByRequester, StringComparison.Ordinal);

    /// <summary>
    /// The stow's own deposit was cancelled before it started (Quartermaster's operation code says so) and nothing of
    /// it was stowed. Delivered-stow status carries no operation code, so the operation is read for it.
    /// </summary>
    private bool StowCancelledBeforeStart(CrossRegionStow stow, QuartermasterDeliveredStowStatus status)
    {
        if (!string.Equals(status.LocalStatus, "cancelled", StringComparison.OrdinalIgnoreCase) ||
            status.Lines.Any(line => line.Stowed > 0) ||
            (status.OperationId ?? stow.OperationId) is not { Length: > 0 } operationId ||
            session.Primary is not { } primary || custody is null)
            return false;
        var owner = new QuartermasterOwnerScope(primary.LocalContentId, primary.HomeWorldId, primary.CharacterName, primary.HomeWorldName);
        return custody.TryGetOperation(operationId, owner, out var operation, out _) && operation is not null &&
               IsCancelledBeforeStart(operation.Status, operation.Code);
    }

    private string CancelOwner => $"cross-regional session {session.SessionId:N}";

    /// <summary>What a cancel this session sent for a request id (Stop) allows a resumed run to do with that id.</summary>
    private enum WithdrawnRequestGate
    {
        /// <summary>No cancel of it is pending: follow, adopt or replay it as usual.</summary>
        Proceed,
        /// <summary>The cancel may still land, or Quartermaster may still run it: nothing is sent or adopted under it.</summary>
        Wait,
        /// <summary>Nothing of it ran or can run: the request continues under a new attempt-suffixed id.</summary>
        Retire,
    }

    /// <summary>
    /// A resumed run never reuses a request id while a cancel of it is pending: replaying or adopting it would hand
    /// the resumed work to a cancel that later lands on it. It waits, with a status naming the request, until the
    /// cancel settles. A request Quartermaster cancelled before it started, or never held (cancel_queued confirmed
    /// twice), is then sent under a new id; one that ran is settled from its own status, as before. So one shortage
    /// never has two live requests. Clear abandons it at any time.
    /// </summary>
    private WithdrawnRequestGate GateWithdrawnRequest(string requestId, string what)
    {
        if (cancels is null)
            return WithdrawnRequestGate.Proceed;
        const QuartermasterCancelKind kind = QuartermasterCancelKind.RequestedOperation;
        if (!cancels.IsPending(kind, requestId))
            return cancels.SettledStatus(kind, requestId) is "cancelled" or "not_found" or QuartermasterCancelOutbox.StatusNotHeld
                ? WithdrawnRequestGate.Retire
                : WithdrawnRequestGate.Proceed;
        if (cancels.IsWithdrawn(kind, requestId))
            return WithdrawnRequestGate.Retire;
        cancels.Expedite(kind, requestId);
        var entry = cancels.Find(kind, requestId);
        session.LastMessage = $"Waiting for Quartermaster to confirm withdrawing {what} {requestId} before it is sent again" +
                              (entry?.LastStatus is { } last ? $" (last answer: {last}{(entry.LastError is { } error ? $": {error}" : string.Empty)})" : string.Empty) +
                              ". Clear abandons it.";
        return WithdrawnRequestGate.Wait;
    }

    /// <summary>
    /// A withdrawn stow is sent again only once its courier forward cannot run either. A stow that needs no local
    /// deposit is journaled in Quartermaster as a forward alone, so the requested-operation cancel never confirms it,
    /// and a forward whose run started is not withdrawn by that cancel at all. The forward is cancelled once per stow id
    /// (capability-gated; a stopping run is stopped there and then cleared through the outbox unless someone resumes
    /// it), then followed read-only until it is settled or unknown to Quartermaster. Clear abandons the wait.
    /// </summary>
    private WithdrawnRequestGate GateStowForward(CrossRegionStow stow)
    {
        if (custody is null || stow.RequestId is not { } requestId)
            return WithdrawnRequestGate.Retire;
        if (!stow.ForwardCancelSent)
        {
            CancelForward(requestId, "Stopped from MarketMafioso: the stow is sent again under a new request.", CancelOwner);
            stow.ForwardCancelSent = true;
            Save();
        }
        string? lastAnswer = null;
        if (cancels?.Find(QuartermasterCancelKind.DeliveredStowForward, requestId) is { } pending)
        {
            cancels.Expedite(QuartermasterCancelKind.DeliveredStowForward, requestId);
            lastAnswer = pending.LastStatus is { } last ? $" (last answer: {last}{(pending.LastError is { } error ? $": {error}" : string.Empty)})" : null;
        }
        // Read-only from here: asking for the cancel again would stop a run someone resumed.
        if (!custody.TryGetDeliveredStow(requestId, out var status, out var statusError))
        {
            session.LastMessage = $"Waiting for Quartermaster to report the courier forward of stow {requestId} before it is sent again: {statusError}. Clear abandons it.";
            return WithdrawnRequestGate.Wait;
        }
        if (status!.IsNotFound || status.Forward is null || status.Forward.IsSettled)
            return WithdrawnRequestGate.Retire;
        session.LastMessage = $"Waiting for the courier forward of stow {requestId} to end before it is sent again: forward {status.Forward.State}" +
                              (status.Forward.RunId is { Length: > 0 } run ? $", courier run {run}" : string.Empty) +
                              (lastAnswer ?? string.Empty) + ". Clear abandons it.";
        return WithdrawnRequestGate.Wait;
    }

    /// <summary>The withdrawn retrieval never ran: it is sent again under a new attempt-suffixed identity with a fresh deadline.</summary>
    private void RetireRetrieval(CrossRegionCollection collection, int index, DateTimeOffset now)
    {
        var previous = collection.RetrievalRequestId;
        collection.RetrievalAttempt++;
        collection.RetrievalWithdrawn = false;
        collection.RetrievalRequestId = $"{CrossRegionAcquisitionSession.RetrievalRequestIdFor(session.SessionId, index)}-{collection.RetrievalAttempt + 1}";
        collection.RetrievalOperationId = collection.RetrievalRequestId + "-op";
        collection.RetrievalSubmittedAtUtc = now;
        ResetCustodySubmitWindow();
        custodyWaitReason = null;
        nextCustodyPollUtc = now;
        log($"Retrieval {previous} on {collection.Source.Label} was withdrawn in Quartermaster before it ran; " +
            $"the resumed run sends it as {collection.RetrievalRequestId}.", null);
        session.LastMessage = $"Retrieving counted stock from {collection.Source.CharacterName}'s retainers under a new request.";
        Save();
    }

    /// <summary>
    /// The withdrawn stow never ran: it is sent again under a new attempt-suffixed id, re-capped from the bags now,
    /// with a fresh deadline.
    /// </summary>
    private void RetireStow(CrossRegionStow stow, DateTimeOffset now)
    {
        var previous = stow.RequestId;
        if (session.PrimaryBagBaseline is { } baseline && stow.Claimed.Count > 0)
        {
            if (game.ReadCarriedBags() is not { } bags)
            {
                session.LastMessage = "Waiting for bags to load before stowing again.";
                return;
            }
            stow.Items = CapToDelivered(stow.Claimed, baseline, bags);
            stow.AllowForward = StowNeedsForward(stow.Items);
        }
        stow.Attempt++;
        stow.Withdrawn = false;
        stow.ForwardCancelSent = false;
        stow.RequestId = $"{CrossRegionAcquisitionSession.StowRequestIdFor(session.SessionId, session.CycleNumber)}-{stow.Attempt + 1}";
        stow.Submitted = false;
        stow.OperationId = null;
        stow.Lines = [];
        stow.Status = null;
        stow.SubmittedAtUtc = now;
        ResetCustodySubmitWindow();
        custodyWaitReason = null;
        nextCustodyPollUtc = now;
        log($"Stow {previous} was withdrawn in Quartermaster before it ran; the resumed run sends it as {stow.RequestId}.", null);
        if (stow.Items.Count == 0 && stow.SentDirect.Count == 0)
        {
            SettleStow(stow, CodeStowNotCarried, "None of the delivered units are still in the primary's bags beyond what they held at Start.");
            return;
        }
        session.LastMessage = "Stowing delivered items under a new request.";
        Save();
    }

    /// <summary>
    /// Withdraws a retrieval or stow in Quartermaster. With the cancel outbox, what Quartermaster does not confirm
    /// (unreachable, or stopping a running operation) is retried after this session is cleared or deleted.
    /// </summary>
    private QuartermasterCancelOutcome? CancelCustodyRequest(string requestId, string reason)
    {
        if (cancels is not null)
        {
            var outcome = cancels.Cancel(QuartermasterCancelKind.RequestedOperation, requestId, reason, CancelOwner);
            log($"Quartermaster request {requestId}: {outcome.Status}. {outcome.Message}" +
                (outcome.Queued ? " The cancel is kept and retried until Quartermaster settles it." : string.Empty), null);
            return outcome;
        }
        if (custody is null)
        {
            log($"Quartermaster request {requestId} could not be cancelled: Quartermaster is unavailable. It expires there if it never starts.", null);
            return null;
        }
        if (custody.TryCancelRequestedOperation(requestId, reason, out var ack, out var error))
        {
            log($"Quartermaster request {requestId}: {ack!.Status}. {ack.Message}", null);
            return new(ack.Status, ack.Message ?? ack.Status, Settled: ack.IsSettled, Queued: false);
        }
        log($"Quartermaster request {requestId} could not be cancelled: {error} It expires there if it never starts.", null);
        return null;
    }

    /// <summary>
    /// Cancels a delivered stow's courier forward in Quartermaster (gated on deliveredStowForwardCancel.v1; an older
    /// Quartermaster keeps today's behaviour and is named once). A forward whose run is under way is stopped there
    /// and its run cleared through the outbox.
    /// </summary>
    private QuartermasterCancelOutcome? CancelForward(string requestId, string reason, string owner)
    {
        if (cancels is not null)
        {
            var outcome = cancels.Cancel(QuartermasterCancelKind.DeliveredStowForward, requestId, reason, owner);
            log($"Forward of stow {requestId}: {outcome.Status}. {outcome.Message}" +
                (outcome.Queued ? " The cancel is kept and retried until Quartermaster settles it." : string.Empty), null);
            return outcome;
        }
        if (custody is null)
            return null;
        if (custody.TryCancelDeliveredStowForward(requestId, reason, out var ack, out var error))
        {
            log($"Forward of stow {requestId}: {ack!.Status}. {ack.Message}", null);
            return new(ack.Status, ack.Message ?? ack.Status, Settled: ack.IsSettled, Queued: false, ack.ParsedRunId);
        }
        log($"Forward of stow {requestId} could not be cancelled: {error}", null);
        return null;
    }

    /// <summary>
    /// What this run put into the primary's bags: the delivered haul plus every completed collection, except legs
    /// delivered straight to another character. Of a multi-dropoff haul only the primary's share counts.
    /// </summary>
    private List<CrossRegionManifestLine> DeliveredItems() => MergeByVariant(
        (session.HaulDelivered && session.HaulDirect is null ? session.HaulMultiDropoff?.PrimaryItems ?? session.HaulManifest : [])
            .Concat(session.Collections
                .Where(collection => collection.State == CrossRegionCollectionState.Completed && collection.Direct is null)
                .SelectMany(collection => collection.Manifest)));

    // ---- Results ----------------------------------------------------------------------------

    private string FinalSummary()
    {
        var parts = session.CycleSummaries.ToList();
        parts.Add(session.DeliverySummary ?? "Done.");
        var collected = CollectedUnits();
        if (collected > 0)
        {
            var sources = session.Collections.Count(collection => collection.State == CrossRegionCollectionState.Completed && collection.Manifest.Count > 0) +
                          (session.ShopperCounted is { State: CrossRegionCollectionState.Completed, Manifest.Count: > 0 } ? 1 : 0);
            parts.Add($"Collected {collected:N0} counted item(s) from {sources:N0} character(s).");
        }
        if (session.KeptAtHome.Sum(outcome => (long)outcome.Quantity) is var kept and > 0)
            parts.Add($"Left {kept:N0} counted item(s) on their home character.");
        foreach (var group in DirectDeliveries().GroupBy(entry => entry.Destination.Label))
            parts.Add($"Delivered {group.Sum(entry => (long)entry.Line.Quantity):N0} straight to {group.Key}.");
        if (session.Stow is { Settled: true } stow)
        {
            var stowed = stow.Lines.Sum(line => (long)line.Stowed);
            if (stowed > 0)
                parts.Add($"Stowed {stowed:N0} into home retainers.");
            var forwards = stow.Lines.SelectMany(line => line.AllForwards)
                .Where(forward => !forward.IsNeutral && forward.Code != "NoRoom").ToList();
            var names = string.Join(", ", forwards.Select(forward => forward.Character?.CharacterName).Distinct());
            if (stow.ForwardOpen && forwards.Count > 0)
                parts.Add($"Forwarding {forwards.Sum(forward => (long)forward.Wanted):N0} to {names}" +
                          (forwardWatches.Any(watch => watch.RequestId == stow.RequestId && !watch.Settled && watch.ParkedSinceUtc is not null)
                              ? "; parked in Quartermaster awaiting resume." : "."));
            else if (forwards.Sum(forward => (long)(forward.Delivered ?? 0)) is var forwarded and > 0)
                parts.Add($"Forwarded {forwarded:N0} to {names}.");
            if (stow.OutcomeCode == CodeStowUnavailable)
                parts.Add("Not stowed: Quartermaster has no delivered stow.");
            else if (stow.OutcomeCode is CodeStowRejected or CodeStowSubmitFailed or CodeStowFailed or CodeStowIndeterminate or CodeStowNotObserved or
                     CodeStowTimedOut or CodeStowCancelled or CodeStowBaselineUnavailable or CodeStowBagsUnavailable or CodeStowNotCarried)
                parts.Add($"Stow {stow.OutcomeCode}.");
        }
        return string.Join(" ", parts);
    }

    private static long Sum(IEnumerable<CrossRegionManifestLine> lines, uint itemId) =>
        lines.Where(line => line.ItemId == itemId).Sum(line => (long)line.Quantity);

    private long CollectedUnits() =>
        session.Collections.Where(collection => collection.State == CrossRegionCollectionState.Completed)
            .Concat(session.ShopperCounted is { State: CrossRegionCollectionState.Completed } shopper ? new[] { shopper } : Array.Empty<CrossRegionCollection>())
            .Sum(collection => collection.Manifest.Sum(line => (long)line.Quantity));

    /// <summary>
    /// Per plan line: bought, counted stock held elsewhere, collected and stowed, listed only where collection or
    /// stow fell short. Items without a home are not a shortfall.
    /// </summary>
    public IReadOnlyList<CrossRegionLineResult> LineResults()
    {
        if (!session.CountedStockPlanned && session.Stow is null)
            return [];
        var all = session.Collections
            .Concat(session.ShopperCounted is { } shopper ? new[] { shopper } : Array.Empty<CrossRegionCollection>())
            .ToList();
        var itemIds = session.PurchasedManifest.Select(line => line.ItemId)
            .Concat(all.SelectMany(collection => collection.Lines).Select(line => line.ItemId))
            .Concat(session.NotCollected.Select(outcome => outcome.ItemId))
            .Concat(session.Stow?.Lines.Select(line => line.ItemId) ?? [])
            .Distinct()
            .ToList();
        var results = new List<CrossRegionLineResult>();
        foreach (var itemId in itemIds)
        {
            var name = session.RequestDocumentSnapshot?.Lines.FirstOrDefault(line => line.ItemId == itemId)?.ItemName
                       ?? session.PurchasedManifest.FirstOrDefault(line => line.ItemId == itemId)?.ItemName
                       ?? itemId.ToString();
            var bought = (uint)session.PurchasedManifest.Where(line => line.ItemId == itemId).Sum(line => (long)line.Quantity);
            var counted = (uint)(all.SelectMany(collection => collection.Lines).Where(line => line.ItemId == itemId).Sum(line => (long)line.Total) +
                                 session.NotCollected.Where(outcome => outcome.ItemId == itemId).Sum(outcome => (long)outcome.Quantity));
            var collected = (uint)all.Where(collection => collection.State == CrossRegionCollectionState.Completed)
                .SelectMany(collection => collection.Manifest).Where(line => line.ItemId == itemId).Sum(line => (long)line.Quantity);
            var allStowLines = session.Stow?.Lines.Where(line => line.ItemId == itemId).ToList() ?? [];
            var noHome = allStowLines.Count > 0 && allStowLines.All(line => line.Code == "NoHome");
            var stowLines = allStowLines.Where(line => line.Code != "NoHome").ToList();
            // Delivered units the bags no longer held were never asked for; they still count against the stow.
            var notCarried = noHome || session.Stow is not { } stow ? 0L
                : Math.Max(0L, Sum(stow.Claimed, itemId) - Sum(stow.Items, itemId));
            var direct = DirectDeliveries().Where(entry => entry.Line.ItemId == itemId).ToList();
            var sentDirect = direct.Sum(entry => (long)entry.Line.Quantity);
            // A forward still on its way is shown as such, not as a shortfall.
            var forwardOpen = session.Stow?.ForwardOpen == true;
            var forwards = stowLines.SelectMany(line => line.AllForwards)
                .Where(forward => !forward.IsNeutral && forward.Code != "NoRoom")
                .ToList();
            var settledForwards = forwardOpen ? forwards.Where(forward => forward.Code == "Delivered").ToList() : forwards;
            var stowPlanned = (uint)(stowLines.Sum(line => (long)LocalRequested(line)) + notCarried + sentDirect +
                                     settledForwards.Sum(forward => (long)forward.Wanted));
            var stowed = (uint)(stowLines.Sum(line => (long)line.Stowed) + sentDirect +
                                settledForwards.Sum(forward => (long)(forward.Delivered ?? 0)));
            var notes = direct.GroupBy(entry => entry.Destination.CharacterName)
                .Select(group => $"{group.Sum(entry => (long)entry.Line.Quantity):N0} sent to {group.Key}")
                .Concat(forwards.Select(forward => ForwardNote(forward, forwardOpen)))
                .Concat(session.DirectFallbacks.Where(outcome => outcome.ItemId == itemId)
                    .Select(outcome => $"direct to {outcome.Source} refused ({outcome.Code})"))
                .Concat(session.KeptAtHome.Where(outcome => outcome.ItemId == itemId)
                    .Select(outcome => $"{outcome.Quantity:N0} left on {outcome.Source}"))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var codes = session.NotCollected.Where(outcome => outcome.ItemId == itemId).Select(outcome => outcome.Code)
                .Concat(all.SelectMany(collection => collection.Outcomes).Where(outcome => outcome.ItemId == itemId).Select(outcome => outcome.Code))
                .Concat(all.Where(collection => collection.Lines.Any(line => line.ItemId == itemId))
                    .SelectMany(collection => new[]
                    {
                        collection.State == CrossRegionCollectionState.NotCollected ? collection.OutcomeCode : null,
                        !collection.RetrievalAttempted && collection.Lines.Any(line => line.ItemId == itemId && line.RetainerQuantity > 0)
                            ? collection.RetrievalOutcomeCode : null,
                    }))
                // Every unstowed unit carries a reason: the line's own, else the stow's outcome.
                .Concat(stowLines.Where(line => line.Stowed < LocalRequested(line))
                    .Select(line => line.Code is "NoRoom" or "PartlyStowed" or "NotStowed" or LineCodeNotCarried
                        ? line.Code
                        : session.Stow?.OutcomeCode ?? "NotStowed"))
                .Concat(notCarried > 0 ? [LineCodeNotCarried] : [])
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (collected < counted || stowed < stowPlanned || codes.Count > 0 || notes.Count > 0)
                results.Add(new(itemId, name, bought, counted, collected, stowPlanned, stowed, codes, notes));
        }
        return results;
    }

    /// <summary>One forwarded line: delivered, partly delivered, not delivered (with its code), or still on its way.</summary>
    private static string ForwardNote(QuartermasterStowForwardLine forward, bool open)
    {
        var who = forward.Character?.CharacterName ?? "another character";
        var delivered = forward.Delivered ?? 0;
        return forward.Code == "Delivered" ? $"{delivered:N0} forwarded to {who}"
            : forward.Code == CodeForwardNotObserved ? $"{forward.Wanted:N0} for {who}, outcome not observed"
            : open ? forward.IsOpen ? $"{forward.Wanted:N0} on the way to {who}" : $"{forward.Wanted:N0} held for {who} ({forward.Code})"
            : delivered > 0 ? $"{delivered:N0} of {forward.Wanted:N0} forwarded to {who} ({forward.Code})"
            : $"not forwarded to {who} ({forward.Code})";
    }
}
