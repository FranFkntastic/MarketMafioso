using System;
using System.Collections.Generic;
using System.Globalization;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace MarketMafioso.Automation.MarketBoard;

public enum MarketBoardAgentSearchResultSource
{
    /// <summary>The agent was unavailable or held no results in either location.</summary>
    None,
    /// <summary>7.58+ text search: results stream into the agent's listing page (ids match rendered rows).</summary>
    ListingPage,
    /// <summary>Pre-7.58 ItemBuffer/ItemCount, used only while the listing page is empty and the legacy buffer is not.</summary>
    LegacyBuffer,
}

/// <summary>
/// One read of AgentItemSearch's result state. Since the 7.58 hotfix a text search no longer touches
/// ItemBuffer/ItemCount/IsPartialSearching/IsItemPushPending; results stream into the listing page instead and
/// <see cref="ListingPageLoaded"/> flips 1→0 on submit and back to 1 once every row has arrived.
/// </summary>
public sealed class MarketBoardAgentSearchResults
{
    private const int MaximumResults = 100;
    private const int PreviewCount = 8;

    private static readonly MarketBoardAgentSearchResults Unavailable = new(
        agentAvailable: false,
        MarketBoardAgentSearchResultSource.None,
        [],
        listingPageLoaded: false,
        listingPageItemCount: 0,
        listingCurrentPage: 0,
        listingPageCount: 0,
        searchParam: null,
        legacyItemCount: 0,
        legacyIsPartialSearching: false,
        legacyIsItemPushPending: false);

    private MarketBoardAgentSearchResults(
        bool agentAvailable,
        MarketBoardAgentSearchResultSource source,
        uint[] itemIds,
        bool listingPageLoaded,
        int listingPageItemCount,
        int listingCurrentPage,
        int listingPageCount,
        string? searchParam,
        int legacyItemCount,
        bool legacyIsPartialSearching,
        bool legacyIsItemPushPending)
    {
        AgentAvailable = agentAvailable;
        Source = source;
        ItemIds = itemIds;
        ListingPageLoaded = listingPageLoaded;
        ListingPageItemCount = listingPageItemCount;
        ListingCurrentPage = listingCurrentPage;
        ListingPageCount = listingPageCount;
        SearchParam = searchParam;
        LegacyItemCount = legacyItemCount;
        LegacyIsPartialSearching = legacyIsPartialSearching;
        LegacyIsItemPushPending = legacyIsItemPushPending;
    }

    public bool AgentAvailable { get; }
    public MarketBoardAgentSearchResultSource Source { get; }
    /// <summary>Result item ids in rendered row order for the chosen <see cref="Source"/>.</summary>
    public IReadOnlyList<uint> ItemIds { get; }
    public int Count => ItemIds.Count;
    public bool ListingPageLoaded { get; }
    public int ListingPageItemCount { get; }
    public int ListingCurrentPage { get; }
    public int ListingPageCount { get; }
    public string? SearchParam { get; }
    public int LegacyItemCount { get; }
    public bool LegacyIsPartialSearching { get; }
    public bool LegacyIsItemPushPending { get; }

    public bool LegacyWorking => LegacyIsPartialSearching || LegacyIsItemPushPending;

    /// <summary>
    /// True when the ids are final: the listing page finished streaming, or (legacy) the old search flags are clear.
    /// </summary>
    public bool IsLoaded => Source == MarketBoardAgentSearchResultSource.LegacyBuffer
        ? !LegacyWorking
        : ListingPageLoaded;

    public bool HasMultiplePages => ListingPageCount > 1;

    public static unsafe MarketBoardAgentSearchResults Read(AgentItemSearch* agent)
    {
        if (agent == null)
            return Unavailable;

        var listingCount = Math.Clamp((int)agent->ListingPageItemCount, 0, MaximumResults);
        var legacyCount = agent->ItemBuffer == null ? 0 : Math.Clamp((int)agent->ItemCount, 0, MaximumResults);
        MarketBoardAgentSearchResultSource source;
        uint[] ids;
        if (listingCount > 0)
        {
            source = MarketBoardAgentSearchResultSource.ListingPage;
            ids = agent->ListingPageItemIds[..listingCount].ToArray();
        }
        else if (legacyCount > 0)
        {
            source = MarketBoardAgentSearchResultSource.LegacyBuffer;
            ids = new uint[legacyCount];
            for (var index = 0; index < legacyCount; index++)
                ids[index] = agent->ItemBuffer[index];
        }
        else
        {
            source = MarketBoardAgentSearchResultSource.None;
            ids = [];
        }

        return new MarketBoardAgentSearchResults(
            agentAvailable: true,
            source,
            ids,
            agent->ListingPageLoaded,
            listingCount,
            agent->ListingCurrentPage,
            agent->ListingPageCount,
            agent->StringData == null ? null : agent->StringData->SearchParam.ToString(),
            legacyCount,
            agent->IsPartialSearching,
            agent->IsItemPushPending);
    }

    public int IndexOf(uint itemId)
    {
        if (itemId == 0)
            return -1;

        for (var index = 0; index < ItemIds.Count; index++)
        {
            if (ItemIds[index] == itemId)
                return index;
        }

        return -1;
    }

    public bool Contains(uint itemId) => IndexOf(itemId) >= 0;

    /// <summary>The listing page currently belongs to a text search for <paramref name="searchText"/>.</summary>
    public bool IsListingFor(string searchText) =>
        !string.IsNullOrWhiteSpace(SearchParam) &&
        string.Equals(SearchParam.Trim(), searchText.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>A text search for <paramref name="searchText"/> is still streaming rows into the listing page.</summary>
    public bool IsStreamingFor(string searchText) => IsListingFor(searchText) && !ListingPageLoaded;

    /// <summary>Same visible search state: param, loaded flag, and the exact id sequence.</summary>
    public bool HasSameListingAs(MarketBoardAgentSearchResults other)
    {
        if (!string.Equals(SearchParam, other.SearchParam, StringComparison.Ordinal) ||
            ListingPageLoaded != other.ListingPageLoaded ||
            Source != other.Source ||
            ItemIds.Count != other.ItemIds.Count)
        {
            return false;
        }

        for (var index = 0; index < ItemIds.Count; index++)
        {
            if (ItemIds[index] != other.ItemIds[index])
                return false;
        }

        return true;
    }

    public string FormatPreview()
    {
        var previewCount = Math.Min(ItemIds.Count, PreviewCount);
        if (previewCount == 0)
            return string.Empty;

        var values = new string[previewCount];
        for (var index = 0; index < previewCount; index++)
            values[index] = ItemIds[index].ToString(CultureInfo.InvariantCulture);

        return string.Join(",", values);
    }

    /// <summary>Writes the self-describing result state under <paramref name="prefix"/> (e.g. "agent").</summary>
    public void AddDetails(IDictionary<string, string?> details, string prefix)
    {
        details[$"{prefix}Available"] = AgentAvailable.ToString();
        if (!AgentAvailable)
            return;

        details[$"{prefix}ResultSource"] = Source.ToString();
        details[$"{prefix}ResultCount"] = Count.ToString(CultureInfo.InvariantCulture);
        details[$"{prefix}ResultsLoaded"] = IsLoaded.ToString();
        details[$"{prefix}ItemPreview"] = FormatPreview();
        details[$"{prefix}SearchParam"] = SearchParam;
        details[$"{prefix}ListingPageLoaded"] = ListingPageLoaded.ToString();
        details[$"{prefix}ListingPageItemCount"] = ListingPageItemCount.ToString(CultureInfo.InvariantCulture);
        details[$"{prefix}ListingCurrentPage"] = ListingCurrentPage.ToString(CultureInfo.InvariantCulture);
        details[$"{prefix}ListingPageCount"] = ListingPageCount.ToString(CultureInfo.InvariantCulture);
        details[$"{prefix}ItemCount"] = LegacyItemCount.ToString(CultureInfo.InvariantCulture);
        details[$"{prefix}IsPartialSearching"] = LegacyIsPartialSearching.ToString();
        details[$"{prefix}IsItemPushPending"] = LegacyIsItemPushPending.ToString();
    }
}
