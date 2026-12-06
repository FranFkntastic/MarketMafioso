using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using MarketMafioso.Automation.MarketBoard;
using MarketMafioso.Automation.Runtime;
using MarketMafioso.Automation.Travel;

namespace MarketMafioso.MarketAcquisition;

public sealed class DalamudMarketAcquisitionRouteCallbackDispatcher : IMarketAcquisitionRouteCallbackDispatcher
{
    public Task DispatchAsync(Action callback) => Plugin.Framework.RunOnTick(callback);
}

public sealed class DalamudMarketAcquisitionRouteContext : IMarketAcquisitionRouteContext
{
    private readonly IPlayerState playerState;
    private readonly LifestreamIpc lifestream;
    private readonly ICondition? condition;

    public DalamudMarketAcquisitionRouteContext(IPlayerState playerState, LifestreamIpc lifestream, ICondition? condition = null)
    {
        this.playerState = playerState;
        this.lifestream = lifestream;
        this.condition = condition;
    }

    public string? ActionBlocker => condition is null ? null : PlayerActionReadiness.Blocker(condition);

    public bool IsCurrentWorldAvailable => playerState.CurrentWorld.IsValid;

    public string GetCurrentWorldName() => IsCurrentWorldAvailable
        ? playerState.CurrentWorld.Value.Name.ToString()
        : throw new InvalidOperationException("Current world is unavailable.");

    public bool TryGetCharacterScope(out string characterName, out string homeWorld)
    {
        characterName = playerState.CharacterName ?? string.Empty;
        homeWorld = playerState.HomeWorld.IsValid ? playerState.HomeWorld.Value.Name.ToString() : string.Empty;
        return !string.IsNullOrWhiteSpace(characterName) && !string.IsNullOrWhiteSpace(homeWorld);
    }

    public bool TryIsWorldTravelBusy(out bool isBusy) => lifestream.TryIsBusy(out isBusy);
}

public sealed class DalamudMarketAcquisitionRouteUiAutomation : IMarketAcquisitionRouteUiAutomation
{
    private readonly Func<bool> closeOwnedMarketBoardForTravel;

    public DalamudMarketAcquisitionRouteUiAutomation(Func<bool> closeOwnedMarketBoardForTravel)
    {
        this.closeOwnedMarketBoardForTravel = closeOwnedMarketBoardForTravel ??
            throw new ArgumentNullException(nameof(closeOwnedMarketBoardForTravel));
    }

    public bool ProcessCommand(string command) => Plugin.CommandManager.ProcessCommand(command);

    public unsafe bool TryCloseMarketBoardWindows()
    {
        var closeRequested = closeOwnedMarketBoardForTravel() |
                             TryCloseAddon("ItemSearchResult") |
                             TryCloseAddon("ItemSearch");
        var agentModule = AgentModule.Instance();
        var itemSearchAgent = agentModule == null ? null : agentModule->GetAgentByInternalId(AgentId.ItemSearch);
        if (itemSearchAgent != null && itemSearchAgent->IsAgentActive())
        {
            itemSearchAgent->Hide();
            closeRequested = true;
        }

        return closeRequested || IsAddonOpen("ItemSearchResult") || IsAddonOpen("ItemSearch");
    }

    public AutomationTravelPreflightResult CheckTravelPreflight() =>
        AutomationTravelPreflight.Check(AutomationTravelPreflight.BlockingAddonNames.Where(IsAddonOpen).ToArray());

    public unsafe bool TryScrollMarketBoardListingsToRow(int requestedRow, out string message)
    {
        var addon = Plugin.GameGui.GetAddonByName<AddonItemSearchResult>("ItemSearchResult", 1);
        var probe = MarketBoardListingListProbe.Probe(addon, requestedRow);
        if (!probe.IsReady || probe.ComponentId == null)
        {
            message = $"Unable to request deeper market-board listings. {probe.Diagnostic}";
            return false;
        }

        var listingList = addon->AtkUnitBase.GetComponentListById(probe.ComponentId.Value);
        if (listingList == null)
        {
            message = $"Unable to request deeper market-board listings; list component {probe.ComponentId.Value} disappeared.";
            return false;
        }

        listingList->ScrollToItem((short)Math.Clamp(requestedRow, 0, short.MaxValue));
        message = $"Requested market-board listing row {requestedRow:N0}. {probe.Diagnostic}";
        return true;
    }

    private static unsafe bool TryCloseAddon(string addonName)
    {
        var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
        if (!IsAddonOpen(addon))
            return false;

        addon->Close(true);
        return true;
    }

    private static unsafe bool IsAddonOpen(string addonName) => IsAddonOpen(Plugin.GameGui.GetAddonByName<AtkUnitBase>(addonName, 1));

    private static unsafe bool IsAddonOpen(AtkUnitBase* addon) => addon != null && addon->IsReady && addon->IsVisible;
}

public sealed class DalamudMarketAcquisitionMarketBoardIo : IMarketAcquisitionMarketBoardIo
{
    private readonly MarketBoardApproachService approachService;
    private readonly MarketBoardItemSearchDriver searchDriver;
    private readonly MarketBoardListingReader listingReader;
    private readonly MarketBoardInputCaptureReader inputCaptureReader;
    private readonly IMarketBoardBrowseRuntime browseRuntime;

    public DalamudMarketAcquisitionMarketBoardIo(
        MarketBoardApproachService approachService,
        MarketBoardItemSearchDriver searchDriver,
        MarketBoardListingReader listingReader,
        MarketBoardInputCaptureReader inputCaptureReader,
        IMarketBoardBrowseRuntime browseRuntime)
    {
        this.approachService = approachService;
        this.searchDriver = searchDriver;
        this.listingReader = listingReader;
        this.inputCaptureReader = inputCaptureReader;
        this.browseRuntime = browseRuntime ?? throw new ArgumentNullException(nameof(browseRuntime));
    }

    public bool IsMarketBoardReady() => approachService.IsMarketBoardReady();
    public bool CanApproachMarketBoardLocally() => approachService.CanApproachLocally();
    public MarketBoardApproachResult OpenOrApproachMarketBoard() => approachService.OpenOrApproach();
    public VNavmeshStopResult StopMarketBoardApproach() => approachService.StopNavigation();
    public MarketBoardBrowseSnapshot BrowseSnapshot => browseRuntime.Snapshot;
    public MarketBoardItemSearchResult SearchItem(
        uint itemId,
        string? itemName,
        MarketBoardItemSearchIntent intent = MarketBoardItemSearchIntent.PresentOrBrowse,
        string? previousOperationId = null,
        string? searchScope = null) =>
        searchDriver.Search(itemId, itemName, MarketBoardBrowseOwner.MarketAcquisition, intent, previousOperationId, searchScope);
    public MarketBoardReadResult ReadCurrentListings(string currentWorld) => listingReader.ReadCurrentListings(currentWorld);
    public MarketBoardInputCapture CaptureInputState() => inputCaptureReader.Capture();
    public void AbandonBrowse(string reason)
    {
        var browse = browseRuntime.Snapshot;
        if (browse.IsActive &&
            browse.Owner == MarketBoardBrowseOwner.MarketAcquisition &&
            !string.IsNullOrWhiteSpace(browse.OperationId))
        {
            browseRuntime.TryAbandon(
                MarketBoardBrowseOwner.MarketAcquisition,
                browse.OperationId,
                reason,
                out _);
        }
    }
}

public sealed class DalamudMarketAcquisitionPurchaseIo : IMarketAcquisitionPurchaseIo
{
    private readonly MarketBoardPurchaseExecutor executor;
    private readonly DalamudMarketBoardPurchaseAdapter adapter;
    private readonly MarketPurchaseEvidenceCoordinator? evidence;
    private readonly IPlayerState? playerState;
    private long intentSequence;

    public DalamudMarketAcquisitionPurchaseIo(MarketBoardPurchaseExecutor executor, DalamudMarketBoardPurchaseAdapter adapter)
    {
        this.executor = executor;
        this.adapter = adapter;
    }

    public DalamudMarketAcquisitionPurchaseIo(
        MarketBoardPurchaseExecutor executor,
        DalamudMarketBoardPurchaseAdapter adapter,
        MarketPurchaseEvidenceCoordinator evidence,
        IPlayerState playerState)
        : this(executor, adapter)
    {
        this.evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
        this.playerState = playerState ?? throw new ArgumentNullException(nameof(playerState));
    }

    public bool HasServerPurchaseEvidence => evidence?.IsAvailable == true;
    public MarketPurchaseEvidenceState? PurchaseEvidenceState => evidence?.State;

    public MarketBoardPurchaseResult ExecuteFirstCandidate(MarketAcquisitionLiveCandidatePlan candidatePlan, MarketBoardReadResult freshRead) =>
        executor.ExecuteFirstCandidate(candidatePlan, freshRead);

    public MarketBoardPurchaseResult TryConfirmPendingPurchase(MarketBoardPurchaseCandidate candidate) =>
        adapter.TryConfirmPendingPurchase(candidate);

    public MarketBoardPurchaseResult TryConfirmPendingPurchase(
        MarketBoardPurchaseCandidate candidate,
        MarketPurchaseIntentContext context)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(context);
        return adapter.TryConfirmPendingPurchase(candidate, submittedAtUtc =>
        {
            if (evidence is null || playerState is null || !evidence.IsAvailable)
                return "Server purchase evidence is unavailable; confirmation was not submitted.";
            if (!playerState.CurrentWorld.IsValid || playerState.CurrentWorld.RowId == 0 ||
                !playerState.CurrentWorld.Value.Name.ToString().Equals(candidate.WorldName, StringComparison.OrdinalIgnoreCase))
                return "Current world no longer matches the exact purchase intent; confirmation was not submitted.";
            if (string.IsNullOrWhiteSpace(context.RouteId) || string.IsNullOrWhiteSpace(context.RouteRunId) ||
                string.IsNullOrWhiteSpace(context.AttemptId) || string.IsNullOrWhiteSpace(context.LineId) ||
                context.EvidenceTimeout <= TimeSpan.Zero)
                return "Purchase evidence context is incomplete; confirmation was not submitted.";

            // Snapshot on the framework thread immediately before submission. An unreadable wallet or bag only drops
            // the snapshot (the intent then keeps the manual reconcile halt); it never blocks the purchase.
            var before = ReadSettleState(candidate.ItemId, candidate.IsHq);
            var settleBaseline = before is { WalletGil: { } walletGil, BagQuantity: { } bagQuantity }
                ? new MarketPurchaseSettleBaseline
                {
                    WalletGil = walletGil,
                    BagQuantity = bagQuantity,
                    WalletCost = candidate.WalletCost,
                }
                : null;
            var sequence = Interlocked.Increment(ref intentSequence);
            var arm = evidence.TryArm(new MarketPurchaseIntentDraft
            {
                IntentId = $"{context.RouteRunId}:{context.LineId}:{sequence}",
                RouteId = context.RouteId,
                RouteRunId = context.RouteRunId,
                AttemptId = context.AttemptId,
                LineId = context.LineId,
                ItemId = candidate.ItemId,
                IsHighQuality = candidate.IsHq,
                Quantity = candidate.Quantity,
                ListingId = candidate.ListingId,
                RetainerId = candidate.RetainerId,
                UnitPrice = candidate.UnitPrice,
                TotalGil = candidate.TotalGil,
                WorldId = playerState.CurrentWorld.RowId,
                WorldName = candidate.WorldName,
                ArmedAtUtc = submittedAtUtc,
                DeadlineUtc = submittedAtUtc.Add(context.EvidenceTimeout),
                SettleBaseline = settleBaseline,
            });
            if (!arm.IsArmed || arm.Intent is null)
                return $"Purchase confirmation was blocked: {arm.Message}";
            var submitted = evidence.MarkConfirmationSubmitted(arm.Intent.IntentId, submittedAtUtc);
            return submitted.IsRecorded
                ? null
                : $"Purchase confirmation was blocked after intent arming: {submitted.Message}";
        }, context.ExpectedItemName);
    }

    public MarketPurchaseEvidenceAdvanceResult AdvancePurchaseEvidence(DateTimeOffset nowUtc) =>
        evidence?.AdvanceOnFrameworkThread(nowUtc) ??
        new(MarketPurchaseEvidenceAdvanceStatus.NoChange, 0, null, "Server purchase evidence is unavailable.");

    public MarketPurchaseTerminalResolutionResult ResolvePurchaseEvidence(
        string intentId,
        MarketPurchaseTerminalDisposition disposition,
        DateTimeOffset resolvedAtUtc,
        string resolution) =>
        evidence?.ResolveTerminal(intentId, disposition, resolvedAtUtc, resolution) ??
        new(MarketPurchaseTerminalResolutionStatus.NoTerminalEvidence, "Server purchase evidence is unavailable.");

    private static readonly InventoryType[] SettleBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    public unsafe MarketPurchaseSettleReading ReadSettleState(uint itemId, bool isHq)
    {
        var manager = InventoryManager.Instance();
        if (manager == null || playerState is null || playerState.ContentId == 0)
            return MarketPurchaseSettleReading.Unavailable;

        // Gil reads 0 until the currency container loads; that is unreadable, not an empty wallet.
        var currency = manager->GetInventoryContainer(InventoryType.Currency);
        ulong? gil = currency == null || !currency->IsLoaded ? null : manager->GetGil();

        // Crystals live in their own pouch and have no HQ variant.
        var crystal = itemId is >= 2 and <= 19;
        uint? bag = 0;
        foreach (var type in crystal ? new[] { InventoryType.Crystals } : SettleBags)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
            {
                bag = null;
                break;
            }
            for (var index = 0; index < container->Size; index++)
            {
                var slot = container->GetInventorySlot(index);
                if (slot == null || slot->ItemId != itemId || slot->Quantity <= 0)
                    continue;
                if (!crystal && slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) != isHq)
                    continue;
                bag = checked(bag + (uint)slot->Quantity);
            }
        }
        return new MarketPurchaseSettleReading(gil, bag);
    }
}

public sealed class MarketAcquisitionRouteRequestReporter : IMarketAcquisitionRouteReporter
{
    private readonly Configuration config;
    private readonly MarketAcquisitionRequestClient client;

    public MarketAcquisitionRouteRequestReporter(Configuration config, MarketAcquisitionRequestClient client)
    {
        this.config = config;
        this.client = client;
    }

    public bool CanReport =>
        !string.IsNullOrWhiteSpace(config.ServerUrl) &&
        !string.IsNullOrWhiteSpace(WorkshopHostApiKeyRouting.ResolveAcquisitionKey(config));

    public Task<MarketAcquisitionRequestView> GetRequestAsync(
        string requestId,
        CancellationToken cancellationToken) =>
        client.GetBatchAsync(
            config.ServerUrl,
            WorkshopHostApiKeyRouting.ResolveAcquisitionKey(config),
            requestId,
            cancellationToken);

    public Task<MarketAcquisitionRequestTimelineView> GetRequestTimelineAsync(
        string requestId,
        CancellationToken cancellationToken) =>
        client.GetRequestTimelineAsync(
            config.ServerUrl,
            WorkshopHostApiKeyRouting.ResolveAcquisitionKey(config),
            requestId,
            cancellationToken);

    public async Task<MarketAcquisitionRouteProgressReportOutcome> ReportRouteProgressAsync(MarketAcquisitionRouteProgressReport report, CancellationToken cancellationToken)
    {
        var action = MarketAcquisitionRouteProgressReporter.ResolveAction(report.RouteState);
        var apiKey = WorkshopHostApiKeyRouting.ResolveAcquisitionKey(config);
        var pluginInstanceId = string.IsNullOrWhiteSpace(report.PluginInstanceId)
            ? config.PluginInstanceId
            : report.PluginInstanceId;
        var pluginVersion = string.IsNullOrWhiteSpace(report.PluginVersion)
            ? PluginBuildInfo.DisplayVersion
            : report.PluginVersion;
        var clientTimestampUtc = report.ClientTimestampUtc == default
            ? DateTimeOffset.UtcNow
            : report.ClientTimestampUtc;
        var result = action switch
        {
            MarketAcquisitionRouteProgressReporter.FailAction => await client.FailAttemptAsync(config.ServerUrl, apiKey, report.RequestId, report.ClaimToken, pluginInstanceId, report.AttemptId, report.Sequence, report.RouteStopId, report.ActiveWorld, report.Phase, report.Message, pluginVersion, clientTimestampUtc, cancellationToken).ConfigureAwait(false),
            MarketAcquisitionRouteProgressReporter.CompleteAction => await client.CompleteAttemptAsync(config.ServerUrl, apiKey, report.RequestId, report.ClaimToken, pluginInstanceId, report.AttemptId, report.Sequence, report.RouteStopId, report.ActiveWorld, report.Phase, report.Message, pluginVersion, clientTimestampUtc, cancellationToken).ConfigureAwait(false),
            _ => await client.ReportAttemptProgressAsync(config.ServerUrl, apiKey, report.RequestId, report.ClaimToken, pluginInstanceId, report.AttemptId, report.Sequence, report.RouteStopId, report.ActiveWorld, report.Phase, report.Message, pluginVersion, clientTimestampUtc, cancellationToken).ConfigureAwait(false),
        };
        return new MarketAcquisitionRouteProgressReportOutcome(action, result.Request);
    }

    public async Task ReportPurchaseAuditAsync(MarketAcquisitionPurchaseAuditReport report, CancellationToken cancellationToken)
    {
        await client.PostPurchaseAuditAsync(config.ServerUrl, WorkshopHostApiKeyRouting.ResolveAcquisitionKey(config), report.RequestId, new MarketAcquisitionPurchaseAuditRequest
        {
            ClaimToken = report.ClaimToken,
            IdempotencyKey = $"{config.PluginInstanceId}:{report.AttemptId}:purchase:{report.Sequence}",
            AttemptId = report.AttemptId,
            Sequence = report.Sequence,
            LineId = report.LineId,
            WorldName = report.WorldName,
            ItemId = report.ItemId,
            ItemName = report.ItemName,
            ListingId = report.Candidate.ListingId,
            RetainerName = ResolveRetainerName(report.Candidate),
            RetainerId = report.Candidate.RetainerId,
            Quantity = report.Candidate.Quantity,
            UnitPrice = report.Candidate.UnitPrice,
            TotalGil = report.Candidate.TotalGil,
            IsHq = report.Candidate.IsHq,
            Result = "Purchased",
            Message = report.Message,
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static string ResolveRetainerName(MarketBoardPurchaseCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!string.IsNullOrWhiteSpace(candidate.RetainerName))
            return candidate.RetainerName;
        if (!string.IsNullOrWhiteSpace(candidate.RetainerId))
            return $"Retainer {candidate.RetainerId}";
        return "Unknown retainer";
    }

    public async Task ReportLineProgressAsync(MarketAcquisitionLineProgressReport report, CancellationToken cancellationToken)
    {
        await client.PostLineProgressAsync(config.ServerUrl, WorkshopHostApiKeyRouting.ResolveAcquisitionKey(config), report.RequestId, report.LineId, new MarketAcquisitionLineProgressRequest
        {
            ClaimToken = report.ClaimToken,
            IdempotencyKey = $"{config.PluginInstanceId}:{report.AttemptId}:line:{report.LineId}:{report.Sequence}",
            AttemptId = report.AttemptId,
            Sequence = report.Sequence,
            Status = report.Status,
            PurchasedQuantity = report.PurchasedQuantity,
            SpentGil = report.SpentGil,
            Message = report.Message,
            Reason = report.Reason,
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReportMarketObservationAsync(MarketAcquisitionMarketObservationReport report, CancellationToken cancellationToken)
    {
        var readState = report.ReadResult.ReadState switch
        {
            MarketBoardListingReadState.FreshComplete => "Complete",
            MarketBoardListingReadState.FreshPartial => "Partial",
            _ => "Unavailable",
        };
        await client.PostMarketObservationAsync(config.ServerUrl, WorkshopHostApiKeyRouting.ResolveAcquisitionKey(config), report.RequestId, new MarketAcquisitionMarketObservationRequest
        {
            SchemaVersion = 2,
            SourceInstanceId = config.PluginInstanceId,
            SourceBuild = typeof(MarketAcquisitionRouteRequestReporter).Assembly.GetName().Version?.ToString(),
            CaptureMode = MarketAcquisitionResearchModePolicy.Capture(config.MarketAcquisitionExhaustiveResearchMode),
            ClaimToken = report.ClaimToken,
            IdempotencyKey = $"{config.PluginInstanceId}:{report.AttemptId}:observation:{report.Sequence}",
            AttemptId = report.AttemptId,
            Sequence = report.Sequence,
            LineId = report.LineId,
            ItemId = report.ItemId,
            ItemName = report.ItemName,
            DataCenter = report.DataCenter,
            WorldName = report.WorldName,
            ReadState = readState,
            ReportedListingCount = Math.Max(report.ReadResult.ReportedListingCount, report.ReadResult.Listings.Count),
            ListingCapacity = report.ReadResult.ListingCapacity,
            IsTruncated = report.ReadResult.IsListingCountTruncated ||
                          (report.HasIncompleteCoverage ?? report.ReadResult.HasIncompleteCoverage),
            ObservedAtUtc = report.ObservedAtUtc,
            Listings = report.ReadResult.Listings.Select(listing => new MarketAcquisitionMarketObservationListing
            {
                ListingId = listing.ListingId,
                RetainerId = listing.RetainerId,
                RetainerName = listing.RetainerName,
                RetainerNameSource = listing.RetainerNameSource,
                SellerOwnerContentId = listing.SellerOwnerContentId,
                ArtisanContentId = listing.ArtisanContentId,
                Quantity = listing.Quantity,
                UnitPrice = listing.UnitPrice,
                IsHq = listing.IsHq,
            }).ToArray(),
        }, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class MarketAcquisitionWorldVisitEvidenceRecorder : IMarketAcquisitionRouteEvidenceRecorder
{
    private readonly MarketAcquisitionWorldVisitCatalog catalog;

    public MarketAcquisitionWorldVisitEvidenceRecorder(MarketAcquisitionWorldVisitCatalog catalog)
    {
        this.catalog = catalog;
    }

    public void RecordProbeVisit(string currentWorld, MarketAcquisitionRequestView activeLine, MarketAcquisitionWorldItemSubtask? activeSubtask, MarketAcquisitionLiveCandidatePlan candidatePlan, string? requestId, string routeRunId)
    {
        var hqPolicy = MarketAcquisitionPolicy.NormalizeHqPolicy(activeSubtask?.HqPolicy ?? activeLine.HqPolicy);
        var maxUnitPrice = activeSubtask?.MaxUnitPrice ?? activeLine.MaxUnitPrice;
        // Quantity/gil limits can reject stock without clearing the world/item price envelope.
        var legalRows = candidatePlan.Rows.Where(row =>
            row.LiveListing.Quantity > 0 && row.LiveListing.UnitPrice > 0 &&
            row.LiveListing.UnitPrice <= maxUnitPrice &&
            MarketAcquisitionPolicy.HqMatches(hqPolicy, row.LiveListing.IsHq)).ToArray();
        // Filtered-out observations cannot prove absence in this price/HQ envelope.
        var isCleared = legalRows.Length == 0 && candidatePlan.Rows.Count == candidatePlan.ReadableListingCount &&
                        candidatePlan.IsListingReadFresh &&
                        (candidatePlan.PriceRangeExhausted ||
                         (candidatePlan.ListingReadState == MarketBoardListingReadState.FreshComplete &&
                          !candidatePlan.IsVisibleListingCacheTruncated &&
                          candidatePlan.ReadableListingCount >= candidatePlan.ReportedListingCount));
        catalog.RecordProbe(new MarketAcquisitionWorldVisitRecord
        {
            WorldName = currentWorld,
            DataCenter = ResolveDataCenter(currentWorld, activeSubtask?.DataCenter),
            ItemId = activeSubtask?.ItemId ?? activeLine.ItemId,
            ItemName = activeSubtask?.ItemName ?? activeLine.ItemName,
            HqPolicy = MarketAcquisitionPolicy.NormalizeHqPolicy(activeSubtask?.HqPolicy ?? activeLine.HqPolicy),
            MaxUnitPrice = activeSubtask?.MaxUnitPrice ?? activeLine.MaxUnitPrice,
            CheckedAtUtc = DateTimeOffset.UtcNow,
            Result = legalRows.Length > 0
                ? MarketAcquisitionLiveCandidateStatuses.LegalStockObserved
                : isCleared
                    ? MarketAcquisitionLiveCandidateStatuses.PriceEnvelopeCleared
                    : MarketAcquisitionLiveCandidateStatuses.IncompleteListingCoverage,
            ObservedLegalListingCount = legalRows.Length,
            ObservedLegalQuantity = (uint)legalRows.Sum(row => row.LiveListing.Quantity),
            ObservedLegalGil = legalRows.Aggregate(0ul, (total, row) => checked(total + ((ulong)row.LiveListing.UnitPrice * row.LiveListing.Quantity))),
            Source = "LiveMarketBoardProbe",
            RequestId = requestId,
            RouteRunId = routeRunId,
            RouteStopId = $"{ResolveDataCenter(currentWorld, activeSubtask?.DataCenter)}:{currentWorld}",
        });
    }

    public void RecordPurchaseVisit(MarketBoardPurchaseCandidate candidate, MarketAcquisitionWorldItemSubtask activeSubtask, string worldName, string? requestId, string routeRunId)
    {
        var dataCenter = ResolveDataCenter(worldName, activeSubtask.DataCenter);
        catalog.RecordProbe(new MarketAcquisitionWorldVisitRecord
        {
            WorldName = worldName,
            DataCenter = dataCenter,
            ItemId = activeSubtask.ItemId,
            ItemName = activeSubtask.ItemName,
            HqPolicy = MarketAcquisitionPolicy.NormalizeHqPolicy(activeSubtask.HqPolicy),
            MaxUnitPrice = activeSubtask.MaxUnitPrice,
            CheckedAtUtc = DateTimeOffset.UtcNow,
            Result = MarketAcquisitionLiveCandidateStatuses.Purchased,
            PurchasedQuantity = candidate.Quantity,
            SpentGil = candidate.TotalGil,
            ObservedLegalListingCount = 1,
            ObservedLegalQuantity = candidate.Quantity,
            ObservedLegalGil = candidate.TotalGil,
            Source = "PurchaseAudit",
            RequestId = requestId,
            RouteRunId = routeRunId,
            RouteStopId = $"{dataCenter}:{worldName}",
        });
    }

    // RecordProbe already queues bounded, coalesced persistence in the catalog.
    public void Flush() { }

    private static string ResolveDataCenter(string worldName, string? plannedDataCenter) =>
        !string.IsNullOrWhiteSpace(plannedDataCenter) ? plannedDataCenter : MarketAcquisitionWorldCatalog.ResolveDataCenter(worldName);
}
