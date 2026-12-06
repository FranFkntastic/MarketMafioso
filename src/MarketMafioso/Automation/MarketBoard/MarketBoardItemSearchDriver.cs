using System;
using System.Collections.Generic;
using System.Globalization;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using ECommons.Automation.UIInput;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using MarketMafioso.Automation.Runtime;

namespace MarketMafioso.Automation.MarketBoard;

public sealed class MarketBoardItemSearchDriver
{
    private const string ItemSearchAddon = "ItemSearch";
    private const string ItemSearchResultAddon = "ItemSearchResult";

    // An InputRejected submit has already written the text and fired TextChanged + Enter into the live window, so
    // every retry is a real input dispatch. Space them out and stop after a fixed number for the same item search.
    internal const int MaximumRejectedSearchSubmits = 3;
    internal static readonly TimeSpan RejectedSearchSubmitSpacing = TimeSpan.FromSeconds(2);
    // A caller that comes back for the same item well after the cap tripped is a deliberate new attempt, not a loop.
    internal static readonly TimeSpan RejectedSearchSubmitEpisodeExpiry = TimeSpan.FromSeconds(30);
    internal const string SearchSubmitFailedStatus = "SearchSubmitFailed";
    internal const string SearchSubmitRetryPendingStatus = "SearchSubmitRetryPending";
    // Since 7.58 the Enter callback's effect shows up a frame or more later (the listing page clears, then streams).
    // A dispatched submit gets this long to show search activity before it counts as ignored.
    internal static readonly TimeSpan SearchSubmitConfirmationWindow = TimeSpan.FromSeconds(2);
    internal const string ExactItemNotFoundStatus = "ExactItemNotFound";
    internal const string ExactItemNotOnCurrentPageStatus = "ExactItemNotOnCurrentPage";
    // Since 7.58 the text search is a server request under the market-board cooldown. A throttled search ("Please wait
    // and try your search again.") loads the listing page for the submitted text with zero rows, or never finishes
    // streaming. Both are transient: wait out a growing backoff and resubmit, up to a fixed number of retries.
    internal const int MaximumThrottledSearchRetries = 3;
    internal static readonly TimeSpan ThrottledSearchRetryBackoff = TimeSpan.FromMilliseconds(2500);
    internal static readonly TimeSpan ThrottledSearchRetryBackoffStep = TimeSpan.FromSeconds(1);
    // A confirmed search whose listing page stays unloaded without a new row for this long never finishes on its own.
    internal static readonly TimeSpan ListingStreamStallWindow = TimeSpan.FromSeconds(5);
    // A confirmed submission that has neither armed a browse nor ended in a verdict by now is a stale latch.
    internal static readonly TimeSpan SubmittedSearchExpiry = TimeSpan.FromSeconds(15);
    internal const string SearchServerThrottledStatus = "SearchServerThrottled";
    internal const string SearchThrottleRetryPendingStatus = "SearchThrottleRetryPending";
    internal const string ThrottleReasonEmptyResponse = "EmptyResponse";
    internal const string ThrottleReasonStreamingStalled = "StreamingStalled";
    internal const string ThrottleReasonSubmissionExpired = "SubmissionExpired";

    private readonly IGameGui gameGui;
    private readonly IMarketBoardBrowseRuntime browseRuntime;
    private readonly Action<string>? warn;
    private readonly Func<long> monotonicMilliseconds;
    private string? lastReturnedTerminalOperationId;
    private SubmittedSearch? submittedSearch;
    private RejectedSubmitEpisode? rejectedSubmits;
    private ThrottledSearchEpisode? throttledSearches;
    // Submissions and retry budgets belong to one caller operation (a route's item-search operation id); a different
    // scope, such as a recovered or new route, never inherits them.
    private string? activeSearchScope;
    private long? submitPacingSinceMs;

    public MarketBoardItemSearchDriver(
        IGameGui gameGui,
        IMarketBoardBrowseRuntime browseRuntime,
        Action<string>? warn = null,
        Func<long>? monotonicMilliseconds = null)
    {
        this.gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        this.browseRuntime = browseRuntime ?? throw new ArgumentNullException(nameof(browseRuntime));
        this.warn = warn;
        this.monotonicMilliseconds = monotonicMilliseconds ?? (() => Environment.TickCount64);
    }

    public unsafe MarketBoardItemSearchResult Search(
        uint itemId,
        string? itemName,
        MarketBoardBrowseOwner owner = MarketBoardBrowseOwner.MarketAcquisition,
        MarketBoardItemSearchIntent intent = MarketBoardItemSearchIntent.PresentOrBrowse,
        string? previousOperationId = null,
        string? searchScope = null)
    {
        if (itemId == 0)
            throw new InvalidOperationException("Item id is required before searching the market board.");

        if (string.IsNullOrWhiteSpace(itemName))
            throw new InvalidOperationException($"Item name is required before searching the market board for item {itemId}.");

        if (!string.Equals(activeSearchScope, searchScope, StringComparison.Ordinal))
        {
            ClearSubmittedSearch();
            rejectedSubmits = null;
            throttledSearches = null;
            submitPacingSinceMs = null;
            activeSearchScope = searchScope;
        }

        if (!browseRuntime.IsAvailable)
        {
            return new MarketBoardItemSearchResult
            {
                Status = NativeCapability.FailureCode,
                Message = browseRuntime.AvailabilityMessage,
            };
        }

        var itemSearchResult = gameGui.GetAddonByName<AddonItemSearchResult>(ItemSearchResultAddon, 1);
        var itemSearchResultVisible =
            itemSearchResult != null &&
            IsAddonReady(&itemSearchResult->AtkUnitBase);
        var infoProxy = itemSearchResultVisible ? InfoProxyItemSearch.Instance() : null;
        var openResultItemId = infoProxy == null ? 0 : infoProxy->SearchItemId;

        var observedBrowse = browseRuntime.Snapshot;
        if (IsOwnedBrowse(observedBrowse, owner, itemId))
        {
            var isPreviousTerminal =
                intent == MarketBoardItemSearchIntent.RequireFreshBrowse &&
                observedBrowse.IsTerminal &&
                string.Equals(observedBrowse.OperationId, previousOperationId, StringComparison.Ordinal);
            if (!observedBrowse.IsTerminal ||
                (!isPreviousTerminal &&
                 !string.Equals(lastReturnedTerminalOperationId, observedBrowse.OperationId, StringComparison.Ordinal)))
            {
                if (observedBrowse.IsTerminal)
                    lastReturnedTerminalOperationId = observedBrowse.OperationId;
                return BuildBrowseResult(itemName.Trim(), observedBrowse);
            }

            if (ShouldReuseOwnedTerminalResult(
                    observedBrowse,
                    owner,
                    itemId,
                    itemSearchResultVisible,
                    openResultItemId,
                    intent,
                    previousOperationId))
            {
                return BuildBrowseResult(itemName.Trim(), observedBrowse);
            }

            ClearSubmittedSearch();
        }
        else if (observedBrowse.IsActive)
        {
            return new MarketBoardItemSearchResult
            {
                Status = "BrowseBusy",
                Message =
                    $"Market-board browse {observedBrowse.OperationId} is already owned by {observedBrowse.Owner} for item {observedBrowse.ItemId}.",
                BrowseEvidence = observedBrowse,
            };
        }
        else if (submittedSearch is { } latched && (latched.Owner != owner || latched.ItemId != itemId))
        {
            ClearSubmittedSearch();
        }

        if (itemSearchResultVisible)
        {
            itemSearchResult->AtkUnitBase.Close(true);
            ClearSubmittedSearch();
            return new MarketBoardItemSearchResult
            {
                Status = "StaleListingsClosed",
                Message =
                    $"Closed unverified market-board listings for item {openResultItemId}; preparing one correlated browse for {itemName.Trim()} ({itemId}).",
                Details = new Dictionary<string, string?>
                {
                    ["itemSearchResultVisible"] = true.ToString(),
                    ["openResultItemId"] = openResultItemId.ToString(CultureInfo.InvariantCulture),
                    ["requestedItemId"] = itemId.ToString(CultureInfo.InvariantCulture),
                },
            };
        }

        var addon = gameGui.GetAddonByName<AddonItemSearch>(ItemSearchAddon, 1);
        if (addon == null || !addon->AtkUnitBase.IsReady || !addon->AtkUnitBase.IsVisible)
        {
            // The board closed, so its search session ended; a reopened board gets a fresh rejection budget.
            rejectedSubmits = null;
            return new MarketBoardItemSearchResult
            {
                Status = "MarketBoardNotOpen",
                Message = "Waiting for the market board item search window to open.",
            };
        }

        var searchText = itemName.Trim();
        var mode = (uint)addon->Mode;
        var partialSearchWasEnabled = addon->PartialMatch;
        var agent = AgentItemSearch.Instance();
        var details = new Dictionary<string, string?>
        {
            ["mode"] = FormatMode(mode),
            ["modeRaw"] = mode.ToString(),
            ["partialSearchBefore"] = partialSearchWasEnabled.ToString(),
            ["itemSearchResultVisible"] = false.ToString(),
        };

        if (ChooseAction(mode) == MarketBoardItemSearchAction.ResetMode)
        {
            addon->SetModeFilter(AddonItemSearch.SearchMode.Normal, 0);
            return new MarketBoardItemSearchResult
            {
                Status = "ModeReset",
                Message = $"Resetting market board item search mode from {FormatMode(mode)} before searching for {searchText} ({itemId}).",
                Details = details,
            };
        }

        if (ShouldDisablePartialSearch(partialSearchWasEnabled))
        {
            addon->PartialMatch = false;
            if (addon->PartialSearchCheckBox != null)
                addon->PartialSearchCheckBox->AtkComponentButton.SetChecked(false);
        }

        var boardSession = (nint)addon;
        var nowMs = monotonicMilliseconds();
        if (submittedSearch is { } priorSubmission &&
            (priorSubmission.Owner != owner ||
             priorSubmission.ItemId != itemId ||
             priorSubmission.BoardSession != boardSession ||
             !string.Equals(priorSubmission.SearchText, searchText, StringComparison.OrdinalIgnoreCase)))
        {
            // A reopened board or a different item search: the earlier dispatch says nothing about this one.
            ClearSubmittedSearch();
        }

        var results = MarketBoardAgentSearchResults.Read(agent);
        AddAgentDetails(details, agent, results);
        if (submittedSearch is { Confirmed: false } unconfirmed &&
            ShowsSubmittedSearch(results, searchText, unconfirmed.Before))
        {
            submittedSearch = unconfirmed with
            {
                Confirmed = true,
                ProgressAtMs = nowMs,
                ProgressCount = results.ListingPageItemCount,
            };
            rejectedSubmits = null;
        }
        else if (submittedSearch is { Confirmed: true } streaming &&
                 streaming.ProgressCount != results.ListingPageItemCount)
        {
            submittedSearch = streaming with { ProgressAtMs = nowMs, ProgressCount = results.ListingPageItemCount };
        }

        AddSubmissionDetails(details, submittedSearch, nowMs);

        if (throttledSearches is { } staleThrottle &&
            (staleThrottle.Owner != owner ||
             staleThrottle.ItemId != itemId ||
             nowMs - staleThrottle.LastThrottledAtMs >= (long)RejectedSearchSubmitEpisodeExpiry.TotalMilliseconds))
        {
            throttledSearches = null;
        }

        if (ClassifyThrottledSubmission(submittedSearch, results, searchText, nowMs) is { } throttleReason)
        {
            // The server answered (or failed to finish) this search without usable rows; it is not a verdict on the item.
            ClearSubmittedSearch();
            var throttled = RecordThrottledSearch(owner, itemId, throttleReason, nowMs);
            details["searchThrottleReason"] = throttleReason;
            details["itemSearchVisibleText"] = ReadVisibleAddonText(&addon->AtkUnitBase, searchText);
            AddThrottleDetails(details, throttled, nowMs);
            if (throttled.Count > MaximumThrottledSearchRetries)
                return BuildThrottleCapResult(throttled, searchText, itemId, details);
        }

        // Streaming only counts once we dispatched this search ourselves: a listing page left unloaded for the same
        // text by an earlier session must not hold the driver in a wait it never started.
        var listingStreamingForSubmit = submittedSearch != null && results.IsStreamingFor(searchText);
        if (results.LegacyWorking || listingStreamingForSubmit)
        {
            details["searchAgentStillWorking"] = true.ToString();
            details["searchAgentWorkSource"] = results.LegacyWorking ? "LegacyFlags" : "ListingPageStreaming";
            details["searchAgentExactItemVisible"] = results.Contains(itemId).ToString();
            details["searchSource"] = "AgentPredicate";
            details["partialSearchAfter"] = addon->PartialMatch.ToString();

            return new MarketBoardItemSearchResult
            {
                Status = "SearchSent",
                Message = results.LegacyWorking
                    ? $"Waiting for market board item search results for {searchText} ({itemId})."
                    : $"Waiting for the market board to finish loading {searchText} results ({results.Count} so far) before selecting item {itemId}.",
                Details = details,
            };
        }

        if (TryOpenExactItemResult(addon, agent, results, itemId, owner, details, out var blockedBrowse))
        {
            ClearSubmittedSearch();
            rejectedSubmits = null;
            throttledSearches = null;
            var browse = browseRuntime.Snapshot;
            return BuildBrowseResult(searchText, browse, details);
        }
        if (blockedBrowse != null)
            return BuildBrowseResult(searchText, blockedBrowse, details);

        if (details.TryGetValue("itemResultSelectStatus", out var selectionStatus) &&
            selectionStatus is "ResultRendererNotReady" or "ResultInteractionDisabled")
        {
            return new MarketBoardItemSearchResult
            {
                Status = "SearchSent",
                Message = $"Waiting for the exact {searchText} ({itemId}) result renderer to become interactable.",
                Details = details,
            };
        }

        if (selectionStatus == "RequestPacing")
        {
            details.TryGetValue("requestSpacingRemainingMs", out var remainingMs);
            return new MarketBoardItemSearchResult
            {
                Status = "SearchSent",
                Message = $"Spacing the {searchText} ({itemId}) market-board request {remainingMs}ms after the previous one to stay under the server cooldown.",
                Details = details,
            };
        }

        if (submittedSearch is { } submission)
        {
            if (submission.Confirmed)
            {
                if (TryBuildExactItemMissingResult(results, searchText, itemId, details, out var missing))
                    return missing;

                details["searchSubmissionLatched"] = true.ToString();
                return new MarketBoardItemSearchResult
                {
                    Status = "SearchSent",
                    Message = $"Waiting for the exact market-board item result for {searchText} ({itemId}); the text search will not be resent.",
                    Details = details,
                };
            }

            var awaitingMs = nowMs - submission.DispatchedAtMs;
            if (awaitingMs < (long)SearchSubmitConfirmationWindow.TotalMilliseconds)
            {
                return new MarketBoardItemSearchResult
                {
                    Status = "SearchSent",
                    Message =
                        $"Waiting for the market board to start the {searchText} ({itemId}) search; no listing-page or search-agent " +
                        $"activity yet {awaitingMs}ms after Enter.",
                    Details = details,
                };
            }

            // The text and both callbacks reached the window, but the confirmation window passed without the listing
            // page or the legacy agent flags showing this search. Count it as ignored; resubmits stay spaced and capped.
            ClearSubmittedSearch();
            var recorded = RecordRejectedSubmit(owner, itemId, boardSession, submission.DispatchedAtMs);
            AddRejectedSubmitDetails(details, recorded, nowMs);
            details["searchSubmitStatus"] = "InputRejected";
            if (recorded.Count >= MaximumRejectedSearchSubmits)
                return BuildRejectedSubmitCapResult(recorded, searchText, itemId, details);
        }

        if (rejectedSubmits is { } episode &&
            (episode.Owner != owner ||
             episode.ItemId != itemId ||
             episode.BoardSession != boardSession ||
             nowMs - episode.LastRejectedAtMs >= (long)RejectedSearchSubmitEpisodeExpiry.TotalMilliseconds))
        {
            rejectedSubmits = null;
        }

        if (rejectedSubmits is { } rejected)
        {
            AddRejectedSubmitDetails(details, rejected, nowMs);
            if (rejected.Count >= MaximumRejectedSearchSubmits)
                return BuildRejectedSubmitCapResult(rejected, searchText, itemId, details);

            // Spacing runs from the ignored dispatch, so a submit that just timed out its confirmation window resends now.
            var spacingRemainingMs = rejected.LastRejectedAtMs + (long)RejectedSearchSubmitSpacing.TotalMilliseconds - nowMs;
            if (spacingRemainingMs > 0)
            {
                details["rejectedSubmitSpacingRemainingMs"] = spacingRemainingMs.ToString(CultureInfo.InvariantCulture);
                return new MarketBoardItemSearchResult
                {
                    Status = SearchSubmitRetryPendingStatus,
                    Message =
                        $"The market board ignored search submission {rejected.Count}/{MaximumRejectedSearchSubmits} for {searchText} ({itemId}); " +
                        $"resubmitting in {spacingRemainingMs / 1000d:N1}s.",
                    Details = details,
                };
            }
        }

        if (throttledSearches is { } throttle)
        {
            AddThrottleDetails(details, throttle, nowMs);
            if (throttle.Count > MaximumThrottledSearchRetries)
                return BuildThrottleCapResult(throttle, searchText, itemId, details);

            var backoffRemainingMs = throttle.LastThrottledAtMs + (long)GetThrottleBackoff(throttle.Count).TotalMilliseconds - nowMs;
            if (backoffRemainingMs > 0)
            {
                details["searchThrottleBackoffRemainingMs"] = backoffRemainingMs.ToString(CultureInfo.InvariantCulture);
                return new MarketBoardItemSearchResult
                {
                    Status = SearchThrottleRetryPendingStatus,
                    Message =
                        $"The market board returned no usable results for {searchText} ({itemId}) ({throttle.LastReason}, " +
                        $"likely its \"Please wait and try your search again\" throttle); retry {throttle.Count}/" +
                        $"{MaximumThrottledSearchRetries} in {backoffRemainingMs / 1000d:N1}s.",
                    Details = details,
                };
            }
        }

        // The 7.58 text search is a server request: keep it out of the cooldown window of the previous request.
        var submitSpacingRemaining = browseRuntime.RequestSpacingRemaining;
        if (submitSpacingRemaining > TimeSpan.Zero)
        {
            submitPacingSinceMs ??= nowMs;
            var remainingMs = Math.Ceiling(submitSpacingRemaining.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
            details["searchSubmitStatus"] = "RequestPacing";
            details["requestSpacingRemainingMs"] = remainingMs;
            details["searchSubmitPacingWaitMs"] = (nowMs - submitPacingSinceMs.Value).ToString(CultureInfo.InvariantCulture);
            return new MarketBoardItemSearchResult
            {
                Status = "SearchSent",
                Message =
                    $"Spacing the {searchText} ({itemId}) item search {remainingMs}ms after the previous market-board request " +
                    "to stay under the server cooldown.",
                Details = details,
            };
        }

        if (!TrySubmitSearchWithTextInputEnter(addon, agent, itemId, searchText, details, out var beforeSubmit, out var confirmedAtDispatch))
        {
            // Only pre-dispatch refusals land here (TextInputUnavailable, TextInputCallbackUnavailable): no text or
            // callback reached the window, so polling again inside the caller's item-search deadline sends nothing.
            // A dispatched Enter never returns false; whether the game ran it is judged by the confirmation window above.
            details.TryGetValue("searchSubmitStatus", out var submitStatus);
            return new MarketBoardItemSearchResult
            {
                Status = "SearchInputNotReady",
                Message = $"Waiting for the market board search input before searching {searchText} ({itemId}): {submitStatus ?? "not ready"}.",
                Details = details,
            };
        }

        browseRuntime.RecordServerRequest();
        if (submitPacingSinceMs is { } pacedSince)
            details["searchSubmitPacingWaitMs"] = (nowMs - pacedSince).ToString(CultureInfo.InvariantCulture);
        submitPacingSinceMs = null;
        submittedSearch = new SubmittedSearch(owner, itemId, boardSession, searchText, nowMs, beforeSubmit, confirmedAtDispatch)
        {
            ProgressAtMs = nowMs,
            ProgressCount = beforeSubmit.ListingPageItemCount,
        };
        if (confirmedAtDispatch)
            rejectedSubmits = null;
        details["partialSearchAfter"] = addon->PartialMatch.ToString();
        AddAgentDetails(details, agent, MarketBoardAgentSearchResults.Read(agent));
        AddSubmissionDetails(details, submittedSearch, nowMs);
        details["searchAgentStillWorking"] = false.ToString();

        return new MarketBoardItemSearchResult
        {
            Status = "SearchSent",
            Message = $"Searching market board item list for {searchText} ({itemId}).",
            Details = details,
        };
    }

    public unsafe MarketBoardItemSearchResult Observe(
        uint itemId,
        string? itemName,
        MarketBoardBrowseOwner owner = MarketBoardBrowseOwner.MarketAcquisition)
    {
        if (itemId == 0)
            throw new InvalidOperationException("Item id is required before observing the market board search state.");

        if (string.IsNullOrWhiteSpace(itemName))
            throw new InvalidOperationException($"Item name is required before observing the market board search state for item {itemId}.");

        var searchText = itemName.Trim();
        var browse = browseRuntime.Snapshot;
        if (IsOwnedBrowse(browse, owner, itemId))
            return BuildBrowseResult(searchText, browse);

        var addon = gameGui.GetAddonByName<AddonItemSearch>(ItemSearchAddon, 1);
        if (addon == null || !addon->AtkUnitBase.IsReady || !addon->AtkUnitBase.IsVisible)
        {
            return new MarketBoardItemSearchResult
            {
                Status = "MarketBoardNotOpen",
                Message = "Waiting for the market board item search window to open.",
            };
        }

        var mode = (uint)addon->Mode;
        var agent = AgentItemSearch.Instance();
        var resultListItemCount = addon->ResultsList == null ? 0 : addon->ResultsList->GetItemCount();
        var details = new Dictionary<string, string?>
        {
            ["mode"] = FormatMode(mode),
            ["modeRaw"] = mode.ToString(),
            ["partialSearch"] = addon->PartialMatch.ToString(),
            ["searchButtonAvailable"] = (addon->SearchButton != null).ToString(),
            ["searchTextInputAvailable"] = (addon->SearchTextInput != null).ToString(),
            ["resultsListAvailable"] = (addon->ResultsList != null).ToString(),
            ["resultListItemCount"] = resultListItemCount.ToString(),
            ["itemSearchResultVisible"] = false.ToString(),
        };
        var results = MarketBoardAgentSearchResults.Read(agent);
        AddAgentDetails(details, agent, results);

        var exactItemVisible = results.Contains(itemId);
        details["exactItemVisibleInAgent"] = exactItemVisible.ToString();
        if (resultListItemCount > 0 || exactItemVisible)
        {
            return new MarketBoardItemSearchResult
            {
                Status = "ItemResultsReady",
                Message = $"Market board item search results are visible for {searchText} ({itemId}); select the exact item result.",
                Details = details,
            };
        }

        return new MarketBoardItemSearchResult
        {
            Status = "AwaitingManualSearch",
            Message = $"Waiting for manual market board search for {searchText} ({itemId}).",
            Details = details,
        };
    }

    internal static bool ShouldResetToNormalSearch(uint mode)
    {
        return mode != (uint)AddonItemSearch.SearchMode.Normal;
    }

    internal static MarketBoardItemSearchAction ChooseAction(uint mode)
    {
        return ShouldResetToNormalSearch(mode)
            ? MarketBoardItemSearchAction.ResetMode
            : MarketBoardItemSearchAction.SubmitSearch;
    }

    internal static bool ShouldDisablePartialSearch(bool partialSearchEnabled)
    {
        return false;
    }

    internal static bool IsOpenListingResultForRequestedItem(uint requestedItemId, uint openResultItemId)
    {
        return requestedItemId != 0 && openResultItemId == requestedItemId;
    }

    internal static bool ShouldReuseOwnedTerminalResult(
        MarketBoardBrowseSnapshot browse,
        MarketBoardBrowseOwner owner,
        uint requestedItemId,
        bool resultVisible,
        uint openResultItemId,
        MarketBoardItemSearchIntent intent = MarketBoardItemSearchIntent.PresentOrBrowse,
        string? previousOperationId = null) =>
        browse.IsTerminal &&
        IsOwnedBrowse(browse, owner, requestedItemId) &&
        resultVisible &&
        IsOpenListingResultForRequestedItem(requestedItemId, openResultItemId) &&
        (intent != MarketBoardItemSearchIntent.RequireFreshBrowse ||
         !string.Equals(browse.OperationId, previousOperationId, StringComparison.Ordinal));

    internal static IReadOnlyList<MarketBoardItemSearchSubmitCallback> GetSearchSubmitCallbackSequence()
    {
        return
        [
            MarketBoardItemSearchSubmitCallback.TextChanged,
            MarketBoardItemSearchSubmitCallback.Enter,
        ];
    }

    internal static MarketBoardItemSearchSubmitStrategy ChooseSearchSubmitStrategy(
        bool textInputWasActive,
        bool searchButtonWasEnabled,
        bool exactItemVisible,
        bool agentIsPartialSearching,
        bool agentIsItemPushPending)
    {
        if (textInputWasActive
            && !searchButtonWasEnabled
            && !exactItemVisible
            && !agentIsPartialSearching
            && !agentIsItemPushPending)
        {
            return MarketBoardItemSearchSubmitStrategy.AutofocusedTextInputRewrite;
        }

        return MarketBoardItemSearchSubmitStrategy.TextInputEnterCallback;
    }

    internal static IReadOnlyList<MarketBoardItemSearchSubmitStep> GetAutofocusedSubmitStepSequence()
    {
        return
        [
            MarketBoardItemSearchSubmitStep.ClearSearchText,
            MarketBoardItemSearchSubmitStep.TextChanged,
            MarketBoardItemSearchSubmitStep.SetSearchText,
            MarketBoardItemSearchSubmitStep.TextChanged,
            MarketBoardItemSearchSubmitStep.Enter,
        ];
    }

    internal static bool ShouldMirrorSubmitTextToAddonSearchStrings(MarketBoardItemSearchSubmitStrategy strategy)
    {
        return strategy switch
        {
            MarketBoardItemSearchSubmitStrategy.TextInputEnterCallback => false,
            MarketBoardItemSearchSubmitStrategy.AutofocusedTextInputRewrite => false,
            _ => throw new ArgumentOutOfRangeException(nameof(strategy), strategy, null),
        };
    }

    internal static bool IsSearchSubmitAccepted(
        bool exactItemVisible,
        bool agentIsPartialSearching,
        bool agentIsItemPushPending,
        bool searchButtonClickSent,
        bool itemSearchResultVisible)
    {
        return AtkTextInputAutomation.IsSubmitAccepted(new UiTextInputSubmitEvidence(
            TargetVisible: exactItemVisible,
            ResultVisible: itemSearchResultVisible,
            WorkInProgress: agentIsPartialSearching || agentIsItemPushPending,
            ActivationSent: searchButtonClickSent));
    }

    internal static IReadOnlyList<MarketBoardItemSearchResultActivationEvent> GetResultActivationEventSequence()
    {
        return
        [
            MarketBoardItemSearchResultActivationEvent.ListItemClick,
        ];
    }

    internal static bool IsResultListInteractionReady(
        bool isItemInteractionEnabled,
        bool isItemClickEnabled) =>
        isItemInteractionEnabled || isItemClickEnabled;

    internal static MarketBoardItemSearchFocusTarget ChooseTextInputFocusTarget(bool hasCollisionNode, bool hasOwnerNode)
    {
        if (hasCollisionNode)
            return MarketBoardItemSearchFocusTarget.CollisionNode;

        return hasOwnerNode
            ? MarketBoardItemSearchFocusTarget.OwnerNode
            : MarketBoardItemSearchFocusTarget.None;
    }

    private static unsafe bool IsAddonReady(AtkUnitBase* addon)
    {
        return addon != null && addon->IsReady && addon->IsVisible;
    }

    private unsafe bool TrySubmitSearchWithTextInputEnter(
        AddonItemSearch* addon,
        AgentItemSearch* agent,
        uint itemId,
        string searchText,
        IDictionary<string, string?> details,
        out MarketBoardAgentSearchResults before,
        out bool confirmedAtDispatch)
    {
        before = MarketBoardAgentSearchResults.Read(agent);
        confirmedAtDispatch = false;
        var input = addon->SearchTextInput;
        details["searchTextInputAvailable"] = (input != null).ToString();
        if (input == null)
        {
            details["searchSubmitStatus"] = "TextInputUnavailable";
            return false;
        }

        var inputBase = &input->AtkComponentInputBase;
        var ownerNode = inputBase->AtkComponentBase.OwnerNode;
        var collisionNode = inputBase->CollisionNode;
        var focusTargetKind = ChooseTextInputFocusTarget(collisionNode != null, ownerNode != null);
        var focusNode = focusTargetKind switch
        {
            MarketBoardItemSearchFocusTarget.CollisionNode => &collisionNode->AtkResNode,
            MarketBoardItemSearchFocusTarget.OwnerNode => &ownerNode->AtkResNode,
            _ => null,
        };
        var textInputWasActive = inputBase->IsActive;
        var searchButtonWasEnabled = addon->SearchButton != null && addon->SearchButton->IsEnabled;
        var exactItemVisible = before.Contains(itemId);
        var agentIsPartialSearching = before.LegacyIsPartialSearching;
        var agentIsItemPushPending = before.LegacyIsItemPushPending;
        var submitStrategy = ChooseSearchSubmitStrategy(
            textInputWasActive,
            searchButtonWasEnabled,
            exactItemVisible,
            agentIsPartialSearching,
            agentIsItemPushPending);
        details["searchSource"] = submitStrategy.ToString();
        details["submitExactItemVisibleBefore"] = exactItemVisible.ToString();
        details["submitAgentIsPartialSearchingBefore"] = agentIsPartialSearching.ToString();
        details["submitAgentIsItemPushPendingBefore"] = agentIsItemPushPending.ToString();
        AddSubmitSnapshotDetails(details, "Before", before);
        details["textInputCallbackAvailable"] = (inputBase->Callback != null).ToString();
        details["textInputCallbackEventKind"] = inputBase->CallbackEventKind.ToString();
        details["textInputWasActive"] = textInputWasActive.ToString();
        details["searchButtonWasEnabled"] = searchButtonWasEnabled.ToString();
        details["textInputFocusTarget"] = focusTargetKind.ToString();
        details["textInputFocusTargetNode"] = FormatNode(focusNode);
        if (inputBase->Callback == null)
        {
            details["searchSubmitStatus"] = "TextInputCallbackUnavailable";
            return false;
        }

        var focusResult = AtkTextInputAutomation.FocusTextInput(&addon->AtkUnitBase, inputBase, focusNode);
        inputBase->SelectionStart = searchText.Length;
        inputBase->SelectionEnd = searchText.Length;
        inputBase->CursorPos = searchText.Length;
        details["textInputFocusSet"] = focusResult.FocusSet.ToString();
        details["textInputIsActiveAfterFocus"] = focusResult.IsActive.ToString();

        var callbackResults = new List<string>();
        var searchButtonEnabledBeforeEnter = addon->SearchButton != null && addon->SearchButton->IsEnabled;
        if (submitStrategy == MarketBoardItemSearchSubmitStrategy.AutofocusedTextInputRewrite)
        {
            var submitSteps = GetAutofocusedSubmitStepSequence();
            foreach (var step in submitSteps)
            {
                switch (step)
                {
                    case MarketBoardItemSearchSubmitStep.ClearSearchText:
                        SetSearchInputText(
                            addon,
                            input,
                            inputBase,
                            string.Empty,
                            updateAddonSearchStrings: true);
                        callbackResults.Add(step.ToString());
                        break;
                    case MarketBoardItemSearchSubmitStep.SetSearchText:
                        SetSearchInputText(
                            addon,
                            input,
                            inputBase,
                            searchText,
                            updateAddonSearchStrings: ShouldMirrorSubmitTextToAddonSearchStrings(submitStrategy));
                        callbackResults.Add(step.ToString());
                        break;
                    case MarketBoardItemSearchSubmitStep.TextChanged:
                        callbackResults.Add(InvokeInputCallback(addon, inputBase, MarketBoardItemSearchSubmitCallback.TextChanged));
                        searchButtonEnabledBeforeEnter = addon->SearchButton != null && addon->SearchButton->IsEnabled;
                        break;
                    case MarketBoardItemSearchSubmitStep.Enter:
                        callbackResults.Add(InvokeInputCallback(addon, inputBase, MarketBoardItemSearchSubmitCallback.Enter));
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(step), step, null);
                }
            }

            details["textInputCallbackSequence"] = string.Join(",", submitSteps);
        }
        else
        {
            SetSearchInputText(
                addon,
                input,
                inputBase,
                searchText,
                updateAddonSearchStrings: ShouldMirrorSubmitTextToAddonSearchStrings(submitStrategy));
            foreach (var callback in GetSearchSubmitCallbackSequence())
                callbackResults.Add(InvokeInputCallback(addon, inputBase, callback));

            details["textInputCallbackSequence"] = string.Join(",", GetSearchSubmitCallbackSequence());
        }

        details["textInputCallbackResults"] = string.Join(",", callbackResults);
        var searchButtonEnabledAfterCallbacks = addon->SearchButton != null && addon->SearchButton->IsEnabled;
        var searchButtonClickSent = false;
        if (searchButtonEnabledAfterCallbacks)
            searchButtonClickSent = TryClickSearchButton(addon, details);

        var itemSearchResultVisible = IsAddonReady(gameGui.GetAddonByName<AtkUnitBase>(ItemSearchResultAddon, 1));
        var after = MarketBoardAgentSearchResults.Read(agent);
        // Only the legacy buffer can vouch for a target on its own; a listing-page hit has to belong to this search.
        exactItemVisible = after.Source == MarketBoardAgentSearchResultSource.LegacyBuffer && after.Contains(itemId);
        agentIsPartialSearching = after.LegacyIsPartialSearching;
        agentIsItemPushPending = after.LegacyIsItemPushPending;
        details["searchButtonEnabledBeforeEnter"] = searchButtonEnabledBeforeEnter.ToString();
        details["searchButtonEnabledAfterCallbacks"] = searchButtonEnabledAfterCallbacks.ToString();
        details["searchButtonClickSent"] = searchButtonClickSent.ToString();
        details["submitExactItemVisibleAfter"] = exactItemVisible.ToString();
        details["submitAgentIsPartialSearchingAfter"] = agentIsPartialSearching.ToString();
        details["submitAgentIsItemPushPendingAfter"] = agentIsItemPushPending.ToString();
        details["submitItemSearchResultVisibleAfter"] = itemSearchResultVisible.ToString();
        AddSubmitSnapshotDetails(details, "After", after);
        var legacyAccepted = IsSearchSubmitAccepted(
            exactItemVisible,
            agentIsPartialSearching,
            agentIsItemPushPending,
            searchButtonClickSent,
            itemSearchResultVisible);
        var listingAccepted = ShowsSubmittedSearch(after, searchText, before);
        confirmedAtDispatch = legacyAccepted || listingAccepted;
        details["searchSubmitAccepted"] = confirmedAtDispatch.ToString();
        details["searchSubmitEvidence"] = legacyAccepted
            ? "LegacyAgent"
            : listingAccepted ? "ListingPage" : "None";
        // Without same-frame evidence the submit is still dispatched; the caller waits out the confirmation window.
        details["searchSubmitStatus"] = confirmedAtDispatch ? "Submitted" : "AwaitingSearchEvidence";
        return true;
    }

    /// <summary>
    /// The agent shows a search for <paramref name="searchText"/> that differs from the pre-submit snapshot, so a
    /// stale list (another text, or this text left exactly as it was) never counts as the game running the submit.
    /// </summary>
    private static bool ShowsSubmittedSearch(
        MarketBoardAgentSearchResults current,
        string searchText,
        MarketBoardAgentSearchResults before) =>
        current.LegacyWorking ||
        (current.IsListingFor(searchText) && !current.HasSameListingAs(before));

    private static void AddSubmitSnapshotDetails(
        IDictionary<string, string?> details,
        string suffix,
        MarketBoardAgentSearchResults snapshot)
    {
        details[$"submitSearchParam{suffix}"] = snapshot.SearchParam;
        details[$"submitListingPageLoaded{suffix}"] = snapshot.ListingPageLoaded.ToString();
        details[$"submitListingPageItemCount{suffix}"] = snapshot.ListingPageItemCount.ToString(CultureInfo.InvariantCulture);
        details[$"submitResultSource{suffix}"] = snapshot.Source.ToString();
    }

    private static unsafe void SetSearchInputText(
        AddonItemSearch* addon,
        AtkComponentTextInput* input,
        AtkComponentInputBase* inputBase,
        string text,
        bool updateAddonSearchStrings)
    {
        if (updateAddonSearchStrings)
        {
            addon->SearchText.SetString(text);
            addon->SearchText2.SetString(text);
        }

        AtkTextInputAutomation.SetEditableText(input, inputBase, text);
    }

    private static unsafe bool TryClickSearchButton(
        AddonItemSearch* addon,
        IDictionary<string, string?> details)
    {
        if (addon->SearchButton == null)
        {
            details["searchButtonClickStatus"] = "Unavailable";
            return false;
        }

        if (!addon->SearchButton->IsEnabled)
        {
            details["searchButtonClickStatus"] = "Disabled";
            return false;
        }

        try
        {
            (*addon->SearchButton).ClickAddonButton(&addon->AtkUnitBase);
            details["searchButtonClickStatus"] = "Clicked";
            return true;
        }
        catch (Exception ex)
        {
            details["searchButtonClickStatus"] = "Failed";
            details["searchButtonClickException"] = ex.GetType().Name;
            details["searchButtonClickMessage"] = ex.Message;
            return false;
        }
    }

    private static unsafe string InvokeInputCallback(
        AddonItemSearch* addon,
        AtkComponentInputBase* inputBase,
        MarketBoardItemSearchSubmitCallback callback)
    {
        return callback switch
        {
            MarketBoardItemSearchSubmitCallback.TextChanged =>
                AtkTextInputAutomation.InvokeCallback(&addon->AtkUnitBase, inputBase, UiTextInputCallbackKind.TextChanged),
            MarketBoardItemSearchSubmitCallback.Enter =>
                AtkTextInputAutomation.InvokeCallback(&addon->AtkUnitBase, inputBase, UiTextInputCallbackKind.Enter),
            _ => throw new ArgumentOutOfRangeException(nameof(callback), callback, null),
        };
    }

    private unsafe bool TryOpenExactItemResult(
        AddonItemSearch* addon,
        AgentItemSearch* agent,
        MarketBoardAgentSearchResults results,
        uint itemId,
        MarketBoardBrowseOwner owner,
        IDictionary<string, string?> details,
        out MarketBoardBrowseSnapshot? blockedBrowse)
    {
        blockedBrowse = null;
        if (agent == null)
        {
            details["itemResultSelectStatus"] = "AgentUnavailable";
            return false;
        }

        if (results.Count <= 0)
        {
            details["itemResultSelectStatus"] = "NoAgentItems";
            return false;
        }

        // Rows still streaming in can shift under a click; only select from a finished list.
        if (!results.IsLoaded)
        {
            details["itemResultSelectStatus"] = "ResultsNotLoaded";
            details["itemResultVisibleWhileLoading"] = results.Contains(itemId).ToString();
            return false;
        }

        var index = results.IndexOf(itemId);
        if (index < 0)
        {
            details["itemResultSelectStatus"] = results.HasMultiplePages
                ? ExactItemNotOnCurrentPageStatus
                : ExactItemNotFoundStatus;
            details["agentItemPreview"] = results.FormatPreview();
            return false;
        }

        details["itemResultSelectStatus"] = "ExactMatch";
        details["itemResultIndex"] = index.ToString(CultureInfo.InvariantCulture);
        details["itemResultId"] = itemId.ToString(CultureInfo.InvariantCulture);
        details["resultListItemCount"] = addon->ResultsList == null
            ? null
            : addon->ResultsList->GetItemCount().ToString();

        if (addon->ResultsList == null)
        {
            details["itemResultSelectStatus"] = "ResultsListUnavailable";
            return false;
        }

        details["listIsItemInteractionEnabled"] = addon->ResultsList->IsItemInteractionEnabled.ToString();
        details["listIsItemClickEnabled"] = addon->ResultsList->IsItemClickEnabled.ToString();
        var renderedItemCount = addon->ResultsList->GetItemCount();
        if (renderedItemCount <= index)
        {
            details["itemResultSelectStatus"] = "ResultRendererNotReady";
            return false;
        }

        if (!IsResultListInteractionReady(
                addon->ResultsList->IsItemInteractionEnabled,
                addon->ResultsList->IsItemClickEnabled))
        {
            details["itemResultSelectStatus"] = "ResultInteractionDisabled";
            return false;
        }

        // Nothing is armed yet, so waiting out the server cooldown here sends nothing and keeps correlation intact.
        var spacingRemaining = browseRuntime.RequestSpacingRemaining;
        if (spacingRemaining > TimeSpan.Zero)
        {
            details["itemResultSelectStatus"] = "RequestPacing";
            details["requestSpacingRemainingMs"] =
                Math.Ceiling(spacingRemaining.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
            return false;
        }

        if (!browseRuntime.TryBegin(owner, itemId, out var armed))
        {
            blockedBrowse = armed;
            details["itemResultSelectStatus"] = "BrowseOwnershipUnavailable";
            details["browseOperationId"] = armed.OperationId;
            details["browseOwner"] = armed.Owner?.ToString();
            details["browsePhase"] = armed.Phase.ToString();
            return false;
        }

        if (!browseRuntime.TryClaimActivation(owner, itemId, out var claimed))
        {
            details["itemResultSelectStatus"] = "ActivationAlreadyClaimed";
            details["browseOperationId"] = claimed.OperationId;
            details["browsePhase"] = claimed.Phase.ToString();
            return false;
        }

        details["browseOperationId"] = claimed.OperationId;
        details["browseOwner"] = owner.ToString();
        details["listSelectedItemIndexBefore"] = addon->ResultsList->SelectedItemIndex.ToString(CultureInfo.InvariantCulture);
        details["agentResultSelectedIndexBefore"] = agent->ResultSelectedIndex.ToString(CultureInfo.InvariantCulture);

        try
        {
            addon->ResultsList->SelectItem(index, true);
            foreach (var activationEvent in GetResultActivationEventSequence())
                addon->ResultsList->DispatchItemEvent(index, ToAtkEventType(activationEvent));
        }
        catch (Exception exception)
        {
            browseRuntime.TryAbandon(
                owner,
                claimed.OperationId,
                $"Exact-item activation failed before RequestData acceptance: {exception.Message}",
                out var abandoned);
            details["itemResultSelectStatus"] = "ActivationFailed";
            details["activationException"] = exception.GetType().Name;
            details["browsePhase"] = abandoned.Phase.ToString();
            return true;
        }

        details["itemOpenSource"] = "ResultListActivationSequence";
        details["itemOpenEventSequence"] = string.Join(",", GetResultActivationEventSequence());
        details["listSelectedItemIndexAfter"] = addon->ResultsList->SelectedItemIndex.ToString(CultureInfo.InvariantCulture);
        details["agentResultSelectedIndexAfter"] = agent->ResultSelectedIndex.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>
    /// A confirmed text search finished loading on the listing page without the exact item: terminal, never a resubmit
    /// (the same text returns the same rows). Legacy-buffer results keep the old latched wait.
    /// </summary>
    private static bool TryBuildExactItemMissingResult(
        MarketBoardAgentSearchResults results,
        string searchText,
        uint itemId,
        IDictionary<string, string?> details,
        out MarketBoardItemSearchResult missing)
    {
        missing = null!;
        // Zero rows is the server throttle's answer, handled as a transient retry before this point.
        if (results.Source == MarketBoardAgentSearchResultSource.LegacyBuffer ||
            !results.ListingPageLoaded ||
            results.ListingPageItemCount == 0 ||
            !results.IsListingFor(searchText) ||
            results.Contains(itemId))
        {
            return false;
        }

        var preview = results.FormatPreview();
        var previewText = preview.Length == 0 ? string.Empty : $" First ids: {preview}.";
        if (results.HasMultiplePages)
        {
            details["itemResultSelectStatus"] = ExactItemNotOnCurrentPageStatus;
            missing = new MarketBoardItemSearchResult
            {
                Status = ExactItemNotOnCurrentPageStatus,
                Message =
                    $"The market board search for \"{searchText}\" loaded {results.Count} result(s) on page " +
                    $"{results.ListingCurrentPage} of {results.ListingPageCount} pages and item {itemId} is not on it; " +
                    $"MarketMafioso does not flip item-search result pages.{previewText}",
                Details = new Dictionary<string, string?>(details),
            };
            return true;
        }

        details["itemResultSelectStatus"] = ExactItemNotFoundStatus;
        missing = new MarketBoardItemSearchResult
        {
            Status = ExactItemNotFoundStatus,
            Message =
                $"The market board search for \"{searchText}\" finished with {results.Count} result(s) and none is item {itemId}; " +
                $"the name may not match the client's item name, or the item cannot be sold on the market board.{previewText}",
            Details = new Dictionary<string, string?>(details),
        };
        return true;
    }

    private static bool IsOwnedBrowse(
        MarketBoardBrowseSnapshot snapshot,
        MarketBoardBrowseOwner owner,
        uint itemId) =>
        !string.IsNullOrWhiteSpace(snapshot.OperationId) &&
        snapshot.Owner == owner &&
        snapshot.ItemId == itemId;

    private void ClearSubmittedSearch()
    {
        submittedSearch = null;
    }

    private static void AddRejectedSubmitDetails(
        IDictionary<string, string?> details,
        RejectedSubmitEpisode episode,
        long nowMs)
    {
        details["rejectedSubmitCount"] = episode.Count.ToString(CultureInfo.InvariantCulture);
        details["rejectedSubmitLimit"] = MaximumRejectedSearchSubmits.ToString(CultureInfo.InvariantCulture);
        details["rejectedSubmitSpacingMs"] =
            ((long)RejectedSearchSubmitSpacing.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        details["rejectedSubmitElapsedMs"] =
            Math.Max(0, nowMs - episode.FirstRejectedAtMs).ToString(CultureInfo.InvariantCulture);
    }

    private RejectedSubmitEpisode RecordRejectedSubmit(
        MarketBoardBrowseOwner owner,
        uint itemId,
        nint boardSession,
        long dispatchedAtMs)
    {
        var recorded = rejectedSubmits is { } prior &&
                       prior.Owner == owner &&
                       prior.ItemId == itemId &&
                       prior.BoardSession == boardSession
            ? prior with { Count = prior.Count + 1, LastRejectedAtMs = dispatchedAtMs }
            : new RejectedSubmitEpisode(owner, itemId, boardSession, 1, dispatchedAtMs, dispatchedAtMs);
        rejectedSubmits = recorded;
        return recorded;
    }

    private static void AddSubmissionDetails(
        IDictionary<string, string?> details,
        SubmittedSearch? submission,
        long nowMs)
    {
        details["searchSubmissionState"] = submission is null
            ? "None"
            : submission.Confirmed ? "Confirmed" : "AwaitingSearchEvidence";
        if (submission is null)
            return;

        details["searchSubmissionAgeMs"] =
            Math.Max(0, nowMs - submission.DispatchedAtMs).ToString(CultureInfo.InvariantCulture);
        details["searchSubmissionConfirmationWindowMs"] =
            ((long)SearchSubmitConfirmationWindow.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
    }

    private MarketBoardItemSearchResult BuildRejectedSubmitCapResult(
        RejectedSubmitEpisode episode,
        string searchText,
        uint itemId,
        IDictionary<string, string?> details)
    {
        var elapsedSeconds = Math.Max(0, episode.LastRejectedAtMs - episode.FirstRejectedAtMs) / 1000d;
        details["rejectedSubmitCapReached"] = true.ToString();
        details.TryGetValue("agentSearchParam", out var searchParam);
        details.TryGetValue("agentListingPageLoaded", out var listingPageLoaded);
        details.TryGetValue("agentListingPageItemCount", out var listingPageItemCount);
        var message =
            $"The market board ignored {episode.Count} search submissions for {searchText} ({itemId}) over {elapsedSeconds:N1}s " +
            $"(limit {MaximumRejectedSearchSubmits}, spaced {RejectedSearchSubmitSpacing.TotalSeconds:N0}s apart); within " +
            $"{SearchSubmitConfirmationWindow.TotalSeconds:N0}s of each Enter neither the listing page (last searchParam " +
            $"\"{searchParam}\", loaded {listingPageLoaded}, {listingPageItemCount} row(s)) nor the legacy search agent showed a " +
            "search for that text, and no result window opened. Stopped resubmitting. The game may have changed the search UI.";
        if (!episode.Reported)
        {
            rejectedSubmits = episode with { Reported = true };
            warn?.Invoke($"[MarketMafioso] {message} Owner {episode.Owner}.");
        }

        return new MarketBoardItemSearchResult
        {
            Status = SearchSubmitFailedStatus,
            Message = message,
            Details = new Dictionary<string, string?>(details),
        };
    }

    private sealed record SubmittedSearch(
        MarketBoardBrowseOwner Owner,
        uint ItemId,
        nint BoardSession,
        string SearchText,
        long DispatchedAtMs,
        MarketBoardAgentSearchResults Before,
        bool Confirmed)
    {
        // Last time the listing page gained a row (or the submit was confirmed), for the streaming-stall window.
        public long ProgressAtMs { get; init; }
        public int ProgressCount { get; init; }
    }

    private sealed record ThrottledSearchEpisode(
        MarketBoardBrowseOwner Owner,
        uint ItemId,
        int Count,
        long FirstThrottledAtMs,
        long LastThrottledAtMs,
        string LastReason,
        bool Reported = false);

    private static bool IsEmptyListingFor(MarketBoardAgentSearchResults results, string searchText) =>
        results.IsListingFor(searchText) && results.ListingPageLoaded && results.ListingPageItemCount == 0;

    /// <summary>
    /// Why the dispatched search has to be resent: it loaded with zero rows (the throttle answer, also when the
    /// 1->0->1 loaded flip fell between polls), its listing stopped streaming, or the latch outlived every window.
    /// </summary>
    private static string? ClassifyThrottledSubmission(
        SubmittedSearch? submission,
        MarketBoardAgentSearchResults results,
        string searchText,
        long nowMs)
    {
        if (submission is null)
            return null;

        if (!submission.Confirmed)
        {
            return nowMs - submission.DispatchedAtMs >= (long)SearchSubmitConfirmationWindow.TotalMilliseconds &&
                   IsEmptyListingFor(results, searchText)
                ? ThrottleReasonEmptyResponse
                : null;
        }

        if (IsEmptyListingFor(results, searchText))
            return ThrottleReasonEmptyResponse;

        if (results.IsStreamingFor(searchText) &&
            nowMs - submission.ProgressAtMs >= (long)ListingStreamStallWindow.TotalMilliseconds)
        {
            return ThrottleReasonStreamingStalled;
        }

        return nowMs - submission.DispatchedAtMs >= (long)SubmittedSearchExpiry.TotalMilliseconds
            ? ThrottleReasonSubmissionExpired
            : null;
    }

    private static TimeSpan GetThrottleBackoff(int throttledCount) =>
        ThrottledSearchRetryBackoff + ThrottledSearchRetryBackoffStep * Math.Max(0, throttledCount - 1);

    private ThrottledSearchEpisode RecordThrottledSearch(
        MarketBoardBrowseOwner owner,
        uint itemId,
        string reason,
        long nowMs)
    {
        var recorded = throttledSearches is { } prior && prior.Owner == owner && prior.ItemId == itemId
            ? prior with { Count = prior.Count + 1, LastThrottledAtMs = nowMs, LastReason = reason }
            : new ThrottledSearchEpisode(owner, itemId, 1, nowMs, nowMs, reason);
        throttledSearches = recorded;
        return recorded;
    }

    private static void AddThrottleDetails(
        IDictionary<string, string?> details,
        ThrottledSearchEpisode episode,
        long nowMs)
    {
        details["searchThrottleCount"] = episode.Count.ToString(CultureInfo.InvariantCulture);
        details["searchThrottleRetryLimit"] = MaximumThrottledSearchRetries.ToString(CultureInfo.InvariantCulture);
        details["searchThrottleLastReason"] = episode.LastReason;
        details["searchThrottleBackoffMs"] =
            ((long)GetThrottleBackoff(episode.Count).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        details["searchThrottleElapsedMs"] =
            Math.Max(0, nowMs - episode.FirstThrottledAtMs).ToString(CultureInfo.InvariantCulture);
    }

    private MarketBoardItemSearchResult BuildThrottleCapResult(
        ThrottledSearchEpisode episode,
        string searchText,
        uint itemId,
        IDictionary<string, string?> details)
    {
        var elapsedSeconds = Math.Max(0, episode.LastThrottledAtMs - episode.FirstThrottledAtMs) / 1000d;
        details["searchThrottleCapReached"] = true.ToString();
        details.TryGetValue("itemSearchVisibleText", out var visibleText);
        var shownText = string.IsNullOrWhiteSpace(visibleText) ? string.Empty : $" Window text: \"{visibleText}\".";
        var message =
            $"The market board kept answering the {searchText} ({itemId}) item search without usable results: " +
            $"{episode.Count} search(es) over {elapsedSeconds:N1}s ended {episode.LastReason} (zero rows or a listing that " +
            $"stopped loading), the server's \"Please wait and try your search again\" throttle. Gave up after " +
            $"{MaximumThrottledSearchRetries} spaced retries; requests are paced " +
            $"{MarketBoardBrowseTimeoutPolicy.MinimumRequestSpacing.TotalMilliseconds:N0}ms apart.{shownText}";
        if (!episode.Reported)
        {
            throttledSearches = episode with { Reported = true };
            warn?.Invoke($"[MarketMafioso] {message} Owner {episode.Owner}.");
        }

        return new MarketBoardItemSearchResult
        {
            Status = SearchServerThrottledStatus,
            Message = message,
            Details = new Dictionary<string, string?>(details),
        };
    }

    /// <summary>
    /// Visible top-level text of the item-search window (the throttle notice shows there), for diagnostics only; no
    /// logic depends on its wording.
    /// </summary>
    private static unsafe string? ReadVisibleAddonText(AtkUnitBase* addon, string searchText)
    {
        if (addon == null || addon->UldManager.NodeList == null)
            return null;

        var texts = new List<string>();
        for (var index = 0; index < addon->UldManager.NodeListCount && texts.Count < 12; index++)
        {
            var node = addon->UldManager.NodeList[index];
            if (node == null || node->Type != NodeType.Text || !node->IsVisible())
                continue;

            var text = ((AtkTextNode*)node)->NodeText.ExtractText().Trim();
            if (text.Length == 0 ||
                string.Equals(text, searchText, StringComparison.OrdinalIgnoreCase) ||
                texts.Contains(text))
            {
                continue;
            }

            texts.Add(text);
        }

        var joined = string.Join(" | ", texts);
        return joined.Length <= 400 ? joined : joined[..400];
    }

    private sealed record RejectedSubmitEpisode(
        MarketBoardBrowseOwner Owner,
        uint ItemId,
        nint BoardSession,
        int Count,
        long FirstRejectedAtMs,
        long LastRejectedAtMs,
        bool Reported = false);

    private static MarketBoardItemSearchResult BuildBrowseResult(
        string itemName,
        MarketBoardBrowseSnapshot browse,
        IReadOnlyDictionary<string, string?>? existingDetails = null)
    {
        var details = existingDetails is null
            ? new Dictionary<string, string?>()
            : new Dictionary<string, string?>(existingDetails);
        details["browseOperationId"] = browse.OperationId;
        details["browseOwner"] = browse.Owner?.ToString();
        details["browsePhase"] = browse.Phase.ToString();
        details["requestObserved"] = browse.RequestObserved.ToString();
        details["requestAccepted"] = browse.RequestAccepted.ToString();
        details["headerObserved"] = browse.HeaderObserved.ToString();
        details["headerStatus"] = $"0x{browse.HeaderStatus:X8}";
        details["expectedListings"] = browse.ExpectedListingCount.ToString(CultureInfo.InvariantCulture);
        details["expectedPages"] = browse.ExpectedPageCount.ToString(CultureInfo.InvariantCulture);
        details["observedPages"] = browse.PageCount.ToString(CultureInfo.InvariantCulture);
        details["requestId"] = browse.RequestId?.ToString(CultureInfo.InvariantCulture);
        details["terminalPageObserved"] = browse.TerminalPageObserved.ToString();
        details["historyObserved"] = browse.HistoryObserved.ToString();
        details["historyItemId"] = browse.HistoryItemId?.ToString(CultureInfo.InvariantCulture);
        details["browseLastProgressAtUtc"] = browse.LastProgressAtUtc?.ToString("O", CultureInfo.InvariantCulture);
        details["browseProgressDeadlineUtc"] = browse.DeadlineUtc?.ToString("O", CultureInfo.InvariantCulture);
        details["failureCode"] = browse.FailureCode;
        details["sessionRateLimitCount"] = browse.SessionRateLimitCount.ToString(CultureInfo.InvariantCulture);
        details["sessionRelogRequired"] = browse.SessionRelogRequired.ToString();
        details["sessionExpiredAtUtc"] = browse.SessionExpiredAtUtc?.ToString("O", CultureInfo.InvariantCulture);

        var status = browse.Phase switch
        {
            MarketBoardBrowsePhase.Completed => "ListingsReady",
            MarketBoardBrowsePhase.Failed => browse.FailureCode ?? "BrowseFailed",
            MarketBoardBrowsePhase.Armed => "BrowseArmed",
            MarketBoardBrowsePhase.ActivationDispatched => "ActivationDispatched",
            MarketBoardBrowsePhase.AwaitingHeader => "RequestAccepted",
            MarketBoardBrowsePhase.AwaitingPagesAndHistory => "AwaitingBrowseEvidence",
            MarketBoardBrowsePhase.AwaitingHistory => "AwaitingHistory",
            _ => "BrowseUnavailable",
        };

        return new MarketBoardItemSearchResult
        {
            Status = status,
            Message = $"{itemName} ({browse.ItemId}): {browse.Message}",
            Details = details,
            BrowseEvidence = browse,
        };
    }

    private static AtkEventType ToAtkEventType(MarketBoardItemSearchResultActivationEvent activationEvent)
    {
        return activationEvent switch
        {
            MarketBoardItemSearchResultActivationEvent.ListItemClick => AtkEventType.ListItemClick,
            _ => throw new ArgumentOutOfRangeException(nameof(activationEvent), activationEvent, null),
        };
    }

    private static unsafe void AddAgentDetails(
        IDictionary<string, string?> details,
        AgentItemSearch* agent,
        MarketBoardAgentSearchResults results)
    {
        results.AddDetails(details, "agent");
        if (agent == null)
            return;

        details["agentResultItemId"] = agent->ResultItemId.ToString(CultureInfo.InvariantCulture);
        details["agentResultSelectedIndex"] = agent->ResultSelectedIndex.ToString(CultureInfo.InvariantCulture);
    }

    private static unsafe string FormatNode(AtkResNode* node)
    {
        return node == null
            ? "null"
            : $"0x{FormatPointerValue(node)}#{node->NodeId.ToString(CultureInfo.InvariantCulture)}";
    }

    private static unsafe string FormatPointer(void* pointer)
    {
        return pointer == null ? "null" : $"0x{FormatPointerValue(pointer)}";
    }

    private static unsafe string FormatPointerValue(void* pointer)
    {
        return ((nuint)pointer).ToString("X", CultureInfo.InvariantCulture);
    }

    private static string FormatMode(uint mode)
    {
        return Enum.IsDefined(typeof(AddonItemSearch.SearchMode), mode)
            ? ((AddonItemSearch.SearchMode)mode).ToString()
            : mode.ToString();
    }
}

public enum MarketBoardItemSearchAction
{
    ResetMode,
    SubmitSearch,
}

public enum MarketBoardItemSearchIntent
{
    PresentOrBrowse,
    RequireFreshBrowse,
}

public enum MarketBoardItemSearchSubmitCallback
{
    TextChanged,
    Enter,
}

public enum MarketBoardItemSearchSubmitStrategy
{
    TextInputEnterCallback,
    AutofocusedTextInputRewrite,
}

public enum MarketBoardItemSearchSubmitStep
{
    ClearSearchText,
    SetSearchText,
    TextChanged,
    Enter,
}

public enum MarketBoardItemSearchResultActivationEvent
{
    ListItemClick,
}

public enum MarketBoardItemSearchFocusTarget
{
    None,
    OwnerNode,
    CollisionNode,
}

public sealed record MarketBoardItemSearchResult
{
    public string Status { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, string?> Details { get; init; } = new Dictionary<string, string?>();
    public MarketBoardBrowseSnapshot? BrowseEvidence { get; init; }
    public bool SearchSent =>
        BrowseEvidence?.RequestAccepted == true ||
        string.Equals(Status, "SearchSent", StringComparison.OrdinalIgnoreCase);
    public bool ReadyForListings =>
        BrowseEvidence?.IsComplete == true ||
        string.Equals(Status, "ListingsReady", StringComparison.OrdinalIgnoreCase);
    public bool IsInProgress =>
        BrowseEvidence?.IsActive == true ||
        Status is "MarketBoardNotOpen" or "ModeReset" or "StaleListingsClosed" or "SearchSent" or "SearchInputNotReady" or
            MarketBoardItemSearchDriver.SearchSubmitRetryPendingStatus or
            MarketBoardItemSearchDriver.SearchThrottleRetryPendingStatus;
    /// <summary>
    /// The driver stopped dispatching search input for this item because the game kept ignoring it; terminal until
    /// the item, owner or board session changes.
    /// </summary>
    public bool SearchSubmitRejected =>
        string.Equals(Status, MarketBoardItemSearchDriver.SearchSubmitFailedStatus, StringComparison.Ordinal);
    /// <summary>
    /// The confirmed text search finished loading without the exact item (or only on another result page); resubmitting
    /// the same text returns the same rows.
    /// </summary>
    public bool ExactItemMissing =>
        Status is MarketBoardItemSearchDriver.ExactItemNotFoundStatus or
            MarketBoardItemSearchDriver.ExactItemNotOnCurrentPageStatus;
    /// <summary>
    /// The market board kept answering this item search with no usable rows (its request throttle) through every
    /// spaced retry.
    /// </summary>
    public bool SearchServerThrottled =>
        string.Equals(Status, MarketBoardItemSearchDriver.SearchServerThrottledStatus, StringComparison.Ordinal);
    /// <summary>The driver ended this item search on its own, before any browse; the message says why.</summary>
    public bool IsTerminalSearchFailure => SearchSubmitRejected || ExactItemMissing || SearchServerThrottled;
}

