using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MarketMafioso.Quartermaster;

namespace MarketMafioso.MarketAcquisition;

public enum CrossRegionAcquisitionPhase
{
    Idle,
    FundingShopper,
    SwitchingToShopper,
    PreparingShopRoute,
    Shopping,
    Paused,
    ClosingMarketBoardForHaul,
    HaulingToPrimary,
    Completed,
    Failed,
    Stopped,
    /// <summary>Nothing to haul; switching back from the shopper to the primary before completing.</summary>
    ReturningToPrimary,
    /// <summary>Couriering counted stock from other characters' bags to the primary, one source at a time.</summary>
    CollectingCountedStock,
    /// <summary>Asking Quartermaster to stow what this run delivered into each item's home retainers.</summary>
    StowingDelivered,
}

public sealed record CrossRegionCharacter(
    ulong LocalContentId,
    uint HomeWorldId,
    string CharacterName,
    string HomeWorldName)
{
    public bool Matches(CrossRegionCharacter? other) =>
        other is not null && LocalContentId != 0 && other.LocalContentId == LocalContentId && other.HomeWorldId == HomeWorldId;

    public QuartermasterCourierCharacter ToCourier() => new(LocalContentId, HomeWorldId, CharacterName, HomeWorldName);

    public string Label => $"{CharacterName} · {HomeWorldName}";
}

/// <summary>SpentGil is the confirmed wallet gil (tax included) for this (item, quality); 0 on older sessions.</summary>
public sealed record CrossRegionManifestLine(uint ItemId, string ItemName, bool IsHq, uint Quantity, ulong SpentGil = 0);

/// <summary>A server-confirmed live purchase; WalletGil includes market tax.</summary>
public sealed record MarketAcquisitionConfirmedPurchase(
    uint ItemId,
    string? ItemName,
    bool IsHq,
    uint Quantity,
    ulong WalletGil,
    string WorldName,
    string ListingId);

/// <summary>
/// Stock baselines for a route run on a shopper on behalf of a primary character, keyed by plan line id.
/// </summary>
public sealed record MarketAcquisitionCrossRegionBaseline(
    IReadOnlyDictionary<string, uint> PrimaryStockBaselines,
    IReadOnlyDictionary<string, uint> ShopperStartingStock);

/// <summary>One carried stack (or summed stacks) of a live bag read: Inventory1..4 and the crystal pouch.</summary>
public readonly record struct CrossRegionBagStack(uint ItemId, bool IsHq, uint Quantity);

/// <summary>
/// The durable cross-regional acquisition session. Every courier request id is persisted before it
/// is submitted, and every confirmed purchase is persisted when recorded, so a crash or relog never
/// duplicates a gil transfer or forgets what the shopper bought.
/// </summary>
public sealed class CrossRegionAcquisitionSession
{
    /// <summary>2 adds shopping cycles; a version-1 session loads as cycle 1 (see <see cref="NormalizeLegacyCycle"/>).</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public Guid SessionId { get; set; }
    public CrossRegionAcquisitionPhase Phase { get; set; }
    public CrossRegionCharacter? Primary { get; set; }
    public CrossRegionCharacter? Shopper { get; set; }
    public string TargetRegion { get; set; } = string.Empty;
    /// <summary>Gil the funding courier moves to the shopper; 0 when the shopper's own carried gil covers the run.</summary>
    public int FundGil { get; set; }
    /// <summary>
    /// The courier carrier when it funds the shopper from gil it already carries (Quartermaster's carrier-sourced
    /// transfer); null when the primary hands the gil over. Fixed at Start so a resubmit never changes the source.
    /// </summary>
    public CrossRegionCharacter? FundCarrier { get; set; }
    /// <summary>Gil the run counted on the shopper already carrying above the travel reserve (negative: a reserve top-up).</summary>
    public long ShopperGilCredit { get; set; }
    public string? FundRequestId { get; set; }
    public Guid? FundRunId { get; set; }
    public bool FundCompleted { get; set; }
    public string? HaulRequestId { get; set; }
    public Guid? HaulRunId { get; set; }
    /// <summary>An earlier, different courier run Quartermaster said blocks this session's requests; Clear releases it.</summary>
    public Guid? BlockingCourierRunId { get; set; }
    /// <summary>The request that owns <see cref="BlockingCourierRunId"/>, when Quartermaster named it.</summary>
    public string? BlockingCourierRequestId { get; set; }
    /// <summary>What submitted the blocking run (delivered-stow, ipc or manual), when Quartermaster named it.</summary>
    public string? BlockingCourierSource { get; set; }
    public int HaulAttempt { get; set; }
    public List<CrossRegionManifestLine> HaulManifest { get; set; } = [];
    public Dictionary<string, uint> PrimaryStockBaselines { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Shopper's own carried stock per line when shopping first started; purchases are the delta above it.</summary>
    public Dictionary<string, uint>? ShopperStartingStock { get; set; }
    public List<CrossRegionManifestLine> PurchasedManifest { get; set; } = [];
    public List<string> RecordedPurchaseKeys { get; set; } = [];
    public ulong TotalSpentGil { get; set; }
    public string LastMessage { get; set; } = string.Empty;
    public string? LastErrorCode { get; set; }
    public string? CourierPhaseSummary { get; set; }
    /// <summary>The phase a Failed/Stopped session was in, so Resume knows what to continue.</summary>
    public CrossRegionAcquisitionPhase? InterruptedPhase { get; set; }
    public bool CanResumeCourier { get; set; }
    public bool ShoppingPausedByUser { get; set; }
    public int CharacterSwitchAttempts { get; set; }
    public MarketAcquisitionRequestDocument? RequestDocumentSnapshot { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    /// <summary>True once Start planned counted-stock collection; older sessions never collect.</summary>
    public bool CountedStockPlanned { get; set; }
    /// <summary>Counted stock on the shopper: rides home with the haul (bags) after an optional retrieval (retainers).</summary>
    public CrossRegionCollection? ShopperCounted { get; set; }
    /// <summary>One entry per other source character, collected in order after the haul.</summary>
    public List<CrossRegionCollection> Collections { get; set; } = [];
    /// <summary>
    /// The shopping cycle, 1-based. A cycle whose route stopped on a full inventory hauls and stows what it bought,
    /// then shops again for what is still unmet; collections and counted stock ride only on the final cycle.
    /// </summary>
    public int CycleNumber { get; set; } = 1;
    /// <summary>Confirmed purchases of the current cycle only; the haul ships this, while <see cref="PurchasedManifest"/> stays cumulative.</summary>
    public List<CrossRegionManifestLine> CyclePurchasedManifest { get; set; } = [];
    /// <summary>The current cycle's route stopped on a full inventory with purchases and unmet targets: it hauls and stows, then shops again.</summary>
    public bool CycleEndedWithInventoryFull { get; set; }
    /// <summary>One summary line per finished intermediate cycle, shown ahead of the final summary.</summary>
    public List<string> CycleSummaries { get; set; } = [];
    /// <summary>Counted stock the run never attempts (for example held by the courier carrier).</summary>
    public List<CrossRegionLineOutcome> NotCollected { get; set; } = [];
    public CrossRegionStow? Stow { get; set; }
    /// <summary>True once the return haul's courier run completed (its manifest reached the primary).</summary>
    public bool HaulDelivered { get; set; }
    /// <summary>The haul/return outcome, kept while collection and stow run so the final summary can lead with it.</summary>
    public string? DeliverySummary { get; set; }
    /// <summary>
    /// The primary's carried bags per item variant at Start, before anything was delivered to it. Delivered stow
    /// asks only for what the bags gained since. Null for older sessions or when the bags were unreadable at Start.
    /// </summary>
    public List<CrossRegionManifestLine>? PrimaryBagBaseline { get; set; }
    /// <summary>
    /// Set before the haul is submitted when every hauled unit is bound for homes on one other character: the haul
    /// goes straight there instead of to the primary. Cleared (with a new request id) when that delivery is refused.
    /// </summary>
    public CrossRegionDirectRoute? HaulDirect { get; set; }
    /// <summary>
    /// Set before the haul is submitted when a mixed haul goes out as one multi-dropoff courier transfer: the
    /// primary's share (and anything that cannot be routed) to the primary, each other roster character's share
    /// straight into its home retainers. Never set together with <see cref="HaulDirect"/>. Cleared (with a new request
    /// id) when Quartermaster refuses it for a destination; null on sessions persisted before multi-dropoff.
    /// </summary>
    public CrossRegionMultiDropoff? HaulMultiDropoff { get; set; }
    /// <summary>
    /// Set before the final cycle's haul is submitted when Quartermaster reports SupportsExtraPickups: counted stock of
    /// other roster characters the carrier picks up on the way and delivers to the primary with the haul, instead of a
    /// collection run per source afterwards. Those collections stay Pending until the haul completes. Dropped (with a
    /// new request id) when Quartermaster refuses the haul before anything moved; null on sessions persisted before.
    /// </summary>
    public List<CrossRegionHaulExtraPickup>? HaulExtraPickups { get; set; }
    /// <summary>Direct deliveries Quartermaster refused before anything moved; those units went to the primary instead.</summary>
    public List<CrossRegionLineOutcome> DirectFallbacks { get; set; } = [];
    /// <summary>Counted stock left where it is because its source is the item's home character.</summary>
    public List<CrossRegionLineOutcome> KeptAtHome { get; set; } = [];

    [JsonIgnore]
    public uint PurchasedUnits => PurchasedManifest.Aggregate(0u, (total, line) => total + line.Quantity);

    [JsonIgnore]
    public uint CyclePurchasedUnits => CyclePurchasedManifest.Aggregate(0u, (total, line) => total + line.Quantity);

    /// <summary>True while the current cycle will hand off to another shopping cycle instead of finishing the run.</summary>
    [JsonIgnore]
    public bool IsIntermediateCycle => CycleEndedWithInventoryFull;

    [JsonIgnore]
    public bool IsTerminal => Phase is CrossRegionAcquisitionPhase.Completed or CrossRegionAcquisitionPhase.Failed or CrossRegionAcquisitionPhase.Stopped;

    [JsonIgnore]
    public bool IsActive => Phase != CrossRegionAcquisitionPhase.Idle && !IsTerminal;

    public const int CurrentSchemaVersion = 2;

    /// <summary>
    /// A version-1 session predates cycles: it is cycle 1 and everything it bought belongs to that cycle, so its
    /// haul and stow ids keep their legacy spelling.
    /// </summary>
    public void NormalizeLegacyCycle()
    {
        if (SchemaVersion >= CurrentSchemaVersion)
            return;
        CycleNumber = 1;
        CyclePurchasedManifest = PurchasedManifest.ToList();
        CycleEndedWithInventoryFull = false;
        CycleSummaries ??= [];
        SchemaVersion = CurrentSchemaVersion;
    }

    public static string FundRequestIdFor(Guid sessionId) => $"mmf-xr-{sessionId:N}-fund";

    /// <summary>Cycle 1 keeps the legacy id; later cycles append -c{cycle} so no cycle replays another's courier run.</summary>
    public static string HaulRequestIdFor(Guid sessionId, int attempt, int cycle = 1) =>
        $"mmf-xr-{sessionId:N}-haul-{attempt}{CycleSuffix(cycle)}";

    public static string CollectRequestIdFor(Guid sessionId, int index, int attempt) => $"mmf-xr-{sessionId:N}-collect-{index}-{attempt}";

    /// <summary>index -1 is the shopper's own retainers.</summary>
    public static string RetrievalRequestIdFor(Guid sessionId, int index) =>
        index < 0 ? $"mmf-xr-{sessionId:N}-retrieve-shopper" : $"mmf-xr-{sessionId:N}-retrieve-{index}";

    public static string StowRequestIdFor(Guid sessionId, int cycle = 1) => $"mmf-xr-{sessionId:N}-stow{CycleSuffix(cycle)}";

    private static string CycleSuffix(int cycle) => cycle <= 1 ? string.Empty : $"-c{cycle}";
}

/// <summary>
/// One plan line's counted stock on one source, split by container. BagHqQuantity and RetainerHqQuantity say how many
/// of those units are HQ; for an any-quality line they are meaningful only when HqSplitKnown (sessions persisted
/// before the split was recorded have it false).
/// </summary>
public sealed record CrossRegionCountedLine(uint ItemId, string ItemName, string HqPolicy, uint BagQuantity, uint RetainerQuantity,
    uint BagHqQuantity = 0, uint RetainerHqQuantity = 0, bool HqSplitKnown = false)
{
    [JsonIgnore]
    public uint Total => BagQuantity + RetainerQuantity;
}

public sealed record CrossRegionLineOutcome(uint ItemId, string ItemName, string Source, uint Quantity, string Code);

/// <summary>A chosen retainer (null: the saddlebag) a restricted retrieval could not reach, with the units still missing.</summary>
public sealed record CrossRegionUnreachedSource(uint ItemId, ulong? RetainerId, string Name, int? Quantity, string Message);

public enum CrossRegionCollectionState
{
    Pending,
    Retrieving,
    Shipping,
    Completed,
    NotCollected,
}

/// <summary>
/// Counted stock on one source character. Retrieval and courier request ids are persisted before they are
/// submitted; a settled collection is never resubmitted.
/// </summary>
public sealed class CrossRegionCollection
{
    public CrossRegionCharacter Source { get; set; } = new(0, 0, string.Empty, string.Empty);
    /// <summary>
    /// The source is the courier carrier: it sends bag stock it already holds while the primary stays logged in,
    /// so there is no switch onto it, no retrieval and no local bag read.
    /// </summary>
    public bool FromCarrier { get; set; }
    public List<CrossRegionCountedLine> Lines { get; set; } = [];
    public CrossRegionCollectionState State { get; set; }
    public string? RetrievalRequestId { get; set; }
    public string? RetrievalOperationId { get; set; }
    public DateTimeOffset? RetrievalSubmittedAtUtc { get; set; }
    public List<CrossRegionRetrievalItem> RetrievalItems { get; set; } = [];
    /// <summary>Retrievals resent after Quartermaster stopped one before any item moved; each resend gets a new suffixed identity.</summary>
    public int RetrievalAttempt { get; set; }
    /// <summary>
    /// The only retainers the retrieval may draw from, when the plan counted some of the source's retainers;
    /// null retrieves from any of them.
    /// </summary>
    public List<ulong>? SourceRetainerIds { get; set; }
    /// <summary>Chosen sources Quartermaster could not reach during the retrieval, as it reported them.</summary>
    public List<CrossRegionUnreachedSource> UnreachedSources { get; set; } = [];
    public bool RetrievalSettled { get; set; }
    /// <summary>
    /// Stop withdrew the current retrieval id: if Quartermaster cancelled it before it started, a resume sends it again
    /// under a new id instead of settling it as cancelled. Cleared when a new id is issued.
    /// </summary>
    public bool RetrievalWithdrawn { get; set; }
    /// <summary>True when retrieval ran to a terminal Quartermaster status, so retainer quantities count toward the cap.</summary>
    public bool RetrievalAttempted { get; set; }
    /// <summary>Why retainer-held counted stock was not (fully) retrieved; null when retrieval succeeded or was not needed.</summary>
    public string? RetrievalOutcomeCode { get; set; }
    public string? RequestId { get; set; }
    public Guid? RunId { get; set; }
    public int Attempt { get; set; }
    public List<CrossRegionManifestLine> Manifest { get; set; } = [];
    /// <summary>Per-line shortfalls and skipped retainer stock; Code names why.</summary>
    public List<CrossRegionLineOutcome> Outcomes { get; set; } = [];
    public string? OutcomeCode { get; set; }
    public string? Detail { get; set; }
    /// <summary>True once the run asked where this source's counted stock lives; the answer is never asked again.</summary>
    public bool HomeChecked { get; set; }
    /// <summary>Set before the collection is submitted when it goes straight to homes on another character.</summary>
    public CrossRegionDirectRoute? Direct { get; set; }

    [JsonIgnore]
    public bool IsSettled => State is CrossRegionCollectionState.Completed or CrossRegionCollectionState.NotCollected;
}

/// <summary>Units of one item variant bound for one home retainer of the direct destination.</summary>
public sealed record CrossRegionDirectItem(uint ItemId, string ItemName, bool IsHq, uint Quantity, ulong RetainerId, string? RetainerName);

/// <summary>A courier delivery straight to an item's homes on another character (courierTransferToRetainer.v1).</summary>
public sealed class CrossRegionDirectRoute
{
    public CrossRegionCharacter Destination { get; set; } = new(0, 0, string.Empty, string.Empty);
    public List<CrossRegionDirectItem> Items { get; set; } = [];
}

/// <summary>
/// A mixed return haul delivered in one single-pickup, multi-dropoff courier transfer (Quartermaster
/// SupportsMultiDropoff). The primary's units stay in its bags for the delivered stow; every other character's units
/// are deposited into its planned home retainers and are reported as delivered directly, never stowed or forwarded.
/// </summary>
public sealed class CrossRegionMultiDropoff
{
    /// <summary>Units for the primary's bags: its own share plus anything not routed elsewhere. May be empty.</summary>
    public List<CrossRegionManifestLine> PrimaryItems { get; set; } = [];
    /// <summary>One route per other character, in the plan's fill order.</summary>
    public List<CrossRegionDirectRoute> Deliveries { get; set; } = [];
}

/// <summary>Units of one item variant an extra pickup takes from its source's bags, or (FromRetainers) its retainers.</summary>
public sealed record CrossRegionPickupLine(uint ItemId, string ItemName, bool IsHq, uint Quantity, bool FromRetainers);

/// <summary>
/// One collection folded into the return haul as an extra pickup. CollectionIndex is its position in
/// <see cref="CrossRegionAcquisitionSession.Collections"/>; the haul request is rebuilt from this alone, so a replay
/// sends the identical payload.
/// </summary>
public sealed class CrossRegionHaulExtraPickup
{
    public int CollectionIndex { get; set; }
    public CrossRegionCharacter Source { get; set; } = new(0, 0, string.Empty, string.Empty);
    public List<CrossRegionPickupLine> Items { get; set; } = [];
    /// <summary>The only retainers retainer-held items may come from; null allows any.</summary>
    public List<ulong>? SourceRetainerIds { get; set; }
}

public sealed record CrossRegionRetrievalItem(uint ItemId, string ItemName, int TargetQuantity, int ShortageQuantity);

/// <summary>The single delivered-stow request of a run.</summary>
public sealed class CrossRegionStow
{
    public string? RequestId { get; set; }
    /// <summary>Stows resent after one failed with every unit still in the bags; each resend gets a new suffixed identity.</summary>
    public int Attempt { get; set; }
    /// <summary>What the run delivered to the primary (completed haul and collection manifests).</summary>
    public List<CrossRegionManifestLine> Claimed { get; set; } = [];
    /// <summary>What was asked of Quartermaster: per item, the claim capped by what the bags gained since Start.</summary>
    public List<CrossRegionManifestLine> Items { get; set; } = [];
    /// <summary>Units the courier confirmed delivered straight to their homes on another character; reported, never forwarded.</summary>
    public List<CrossRegionManifestLine> SentDirect { get; set; } = [];
    /// <summary>Persisted with the request so a replay sends the same payload.</summary>
    public bool AllowForward { get; set; }
    /// <summary>The local stow settled but Quartermaster's courier forward has not; it is watched without holding the run.</summary>
    public bool ForwardOpen { get; set; }
    public string? ForwardCode { get; set; }
    /// <summary>
    /// Stop withdrew the current stow id: if its deposit was cancelled before it started, a resume sends it again under
    /// a new id. Cleared when a new id is issued.
    /// </summary>
    public bool Withdrawn { get; set; }
    /// <summary>The courier forward of the current stow id was cancelled before a resend; it is cancelled once per id.</summary>
    public bool ForwardCancelSent { get; set; }
    /// <summary>When the request was first persisted for submission; the stow deadline runs from here.</summary>
    public DateTimeOffset? SubmittedAtUtc { get; set; }
    public bool Submitted { get; set; }
    public string? OperationId { get; set; }
    public List<QuartermasterDeliveredStowLine> Lines { get; set; } = [];
    public bool Settled { get; set; }
    public string? Status { get; set; }
    /// <summary>Null when everything with a home was stowed.</summary>
    public string? OutcomeCode { get; set; }
    public string? Detail { get; set; }
}

public interface ICrossRegionAcquisitionStore
{
    CrossRegionAcquisitionSession? Load();
    void Save(CrossRegionAcquisitionSession session);
    void Clear();
}

/// <summary>
/// A delivered stow's courier forward that was still open when its run finished. Kept apart from the session so
/// neither Clear nor the next run drops it; it is followed until Quartermaster settles it or the watch gives up.
/// </summary>
public sealed class CrossRegionForwardWatch
{
    public string RequestId { get; set; } = string.Empty;
    public Guid SessionId { get; set; }
    /// <summary>The run's primary, whose bags hold what the forward has not delivered.</summary>
    public string Owner { get; set; } = string.Empty;
    public DateTimeOffset OpenedAtUtc { get; set; }
    /// <summary>Time the forward's courier run spent parked for the user in Quartermaster; it does not count toward the watch deadline.</summary>
    public TimeSpan ParkedFor { get; set; }
    /// <summary>Set while the forward's courier run is parked (stopped and resumable) in Quartermaster.</summary>
    public DateTimeOffset? ParkedSinceUtc { get; set; }
    public List<QuartermasterDeliveredStowLine> Lines { get; set; } = [];
    public int FailedReads { get; set; }
    public string? LastError { get; set; }
    public bool Settled { get; set; }
    public string? Code { get; set; }
    /// <summary>The final outcome, shown with the cross-regional run status.</summary>
    public string? Summary { get; set; }
    public DateTimeOffset? SettledAtUtc { get; set; }
}

/// <summary>
/// A character's carried gil as this client last read it while that character was logged in. Gil only changes while
/// a character is logged in, so a reading taken on this client stays true until the character plays elsewhere.
/// </summary>
public sealed class CrossRegionCarriedGilObservation
{
    public ulong LocalContentId { get; set; }
    public uint HomeWorldId { get; set; }
    public string CharacterName { get; set; } = string.Empty;
    public ulong Gil { get; set; }
    public DateTimeOffset ObservedAtUtc { get; set; }
}

/// <summary>Optional persistence for carried gil observations; a store without it credits only gil read this plugin session.</summary>
public interface ICrossRegionGilObservationStore
{
    List<CrossRegionCarriedGilObservation> LoadGilObservations();
    void SaveGilObservations(IReadOnlyList<CrossRegionCarriedGilObservation> observations);
}

/// <summary>Optional persistence for open forwards; a store without it follows forwards only for the current session.</summary>
public interface ICrossRegionForwardStore
{
    List<CrossRegionForwardWatch> LoadForwards();
    void SaveForwards(IReadOnlyList<CrossRegionForwardWatch> forwards);
}

/// <summary>Plugin-config file store; writes go to a temp file that atomically replaces the previous copy.</summary>
public sealed class FileCrossRegionAcquisitionStore : ICrossRegionAcquisitionStore, ICrossRegionForwardStore, ICrossRegionGilObservationStore
{
    public const string FileName = "cross-region-acquisition.json";
    public const string ForwardsFileName = "cross-region-forwards.json";
    public const string GilObservationsFileName = "cross-region-carried-gil.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string path;
    private readonly string forwardsPath;
    private readonly string gilObservationsPath;

    public FileCrossRegionAcquisitionStore(string pluginConfigDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginConfigDirectory);
        path = Path.Combine(pluginConfigDirectory, FileName);
        forwardsPath = Path.Combine(pluginConfigDirectory, ForwardsFileName);
        gilObservationsPath = Path.Combine(pluginConfigDirectory, GilObservationsFileName);
    }

    public string FilePath => path;

    public CrossRegionAcquisitionSession? Load()
    {
        if (!File.Exists(path))
            return null;
        var json = File.ReadAllText(path);
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<CrossRegionAcquisitionSession>(json, JsonOptions);
    }

    public void Save(CrossRegionAcquisitionSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Write(path, session);
    }

    public List<CrossRegionForwardWatch> LoadForwards()
    {
        if (!File.Exists(forwardsPath))
            return [];
        var json = File.ReadAllText(forwardsPath);
        return string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<CrossRegionForwardWatch>>(json, JsonOptions) ?? [];
    }

    public void SaveForwards(IReadOnlyList<CrossRegionForwardWatch> forwards)
    {
        ArgumentNullException.ThrowIfNull(forwards);
        Write(forwardsPath, forwards);
    }

    public List<CrossRegionCarriedGilObservation> LoadGilObservations()
    {
        if (!File.Exists(gilObservationsPath))
            return [];
        var json = File.ReadAllText(gilObservationsPath);
        return string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<CrossRegionCarriedGilObservation>>(json, JsonOptions) ?? [];
    }

    public void SaveGilObservations(IReadOnlyList<CrossRegionCarriedGilObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        Write(gilObservationsPath, observations);
    }

    private static void Write<T>(string target, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, JsonOptions);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, target, overwrite: true);
    }

    public void Clear()
    {
        if (File.Exists(path))
            File.Delete(path);
    }
}
