using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using MarketMafioso.Contracts;

namespace MarketMafioso.MarketDiagnostics;

/// <summary>
/// Captures a retainer's Sale History (its last 20 sales) whenever the game's RetainerHistory
/// window shows it, whoever opened it: the player, or Quartermaster during a market run.
/// </summary>
/// <remarks>
/// The window opens before the server's answer arrives, so at first the arrays still hold the
/// previously viewed retainer's rows. Rows are only taken once the raw number rows differ from what
/// was showing when the window opened. Only a declared row count of zero closes silently ("no
/// sales") or an exact repeat of this retainer's last capture ("unchanged"); every other window
/// that closes without a capture is reported at Warning with the reason and a raw dump of the
/// arrays around the expected layout.
/// </remarks>
internal sealed class RetainerHistoryObserver : IDisposable
{
    private const string AddonName = "RetainerHistory";
    private static readonly TimeSpan CaptureInterval = TimeSpan.FromMilliseconds(100);

    // Numbers can land a moment before the text; wait this long for buyer/quantity text before
    // capturing from the numbers alone. Closing the window captures immediately regardless.
    private static readonly TimeSpan TextGrace = TimeSpan.FromMilliseconds(300);
    private readonly Configuration configuration;
    private readonly IAddonLifecycle addonLifecycle;
    private readonly IGameGui gameGui;
    private readonly IPlayerState playerState;
    private readonly IDataManager dataManager;
    private readonly IPluginLog log;
    private readonly Action<RetainerSaleEvidenceCreateRequest> enqueue;
    private readonly HashSet<string> sentEvidenceIds = new(StringComparer.Ordinal);
    private Visit? visit;
    private (ulong RetainerId, string Fingerprint)? lastCaptured;
    private DateTimeOffset nextCaptureAtUtc = DateTimeOffset.MinValue;
    private bool disposed;

    public RetainerHistoryObserver(
        Configuration configuration,
        IAddonLifecycle addonLifecycle,
        IGameGui gameGui,
        IPlayerState playerState,
        IDataManager dataManager,
        IPluginLog log,
        Action<RetainerSaleEvidenceCreateRequest> enqueue)
    {
        this.configuration = configuration;
        this.addonLifecycle = addonLifecycle;
        this.gameGui = gameGui;
        this.playerState = playerState;
        this.dataManager = dataManager;
        this.log = log;
        this.enqueue = enqueue;
        addonLifecycle.RegisterListener(AddonEvent.PostSetup, AddonName, OnOpened);
        addonLifecycle.RegisterListener(AddonEvent.PostRefresh, AddonName, OnUpdated);
        addonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, AddonName, OnUpdated);
        addonLifecycle.RegisterListener(AddonEvent.PostShow, AddonName, OnUpdated);
        addonLifecycle.RegisterListener(AddonEvent.PreHide, AddonName, OnClosing);
        addonLifecycle.RegisterListener(AddonEvent.PreFinalize, AddonName, OnClosing);
    }

    private bool Enabled => !disposed && configuration.EnableMarketDiagnostics;

    public void Tick()
    {
        var now = DateTimeOffset.UtcNow;
        if (!Enabled || visit is not { Captured: false } || now < nextCaptureAtUtc)
            return;

        nextCaptureAtUtc = now + CaptureInterval;
        TryCapture(now);
    }

    private void OnOpened(AddonEvent type, AddonArgs args)
    {
        if (!Enabled)
            return;

        try
        {
            // Whatever the arrays hold now predates this window's request.
            var now = DateTimeOffset.UtcNow;
            var stale = Read(now);
            var (retainerId, retainerName) = ReadActiveRetainer();
            visit = new Visit(now, stale?.Fingerprint ?? string.Empty, retainerId, retainerName) { Last = stale };
            nextCaptureAtUtc = now;
        }
        catch (Exception exception)
        {
            visit = null;
            log.Warning(exception, "[MarketMafioso] RetainerHistoryCaptureFailed: the Sale History window opened but its starting state could not be read.");
        }
    }

    private void OnUpdated(AddonEvent type, AddonArgs args)
    {
        if (Enabled && visit is { Captured: false })
            TryCapture(DateTimeOffset.UtcNow);
    }

    private void OnClosing(AddonEvent type, AddonArgs args)
    {
        if (visit is not { } closing)
            return;

        // PreHide and PreFinalize both fire on close; report once.
        visit = null;
        if (!Enabled)
            return;

        if (!closing.Captured)
            TryCapture(DateTimeOffset.UtcNow, closing);
        if (closing.Captured)
            return;

        var who = closing.RetainerId is { } id
            ? $"retainer {closing.RetainerName ?? "(unnamed)"} ({id})"
            : "an unidentified retainer";
        var last = closing.Last;
        if (last?.Parsed.DeclaredCount == 0)
        {
            // The game declared zero rows: a retainer with no sales, nothing to capture.
            log.Debug("[MarketMafioso] Retainer Sale History for {Retainer} showed no sales.", who);
            return;
        }

        if (last is not null &&
            last.Fingerprint == closing.StaleFingerprint &&
            closing.RetainerId is { } same &&
            lastCaptured is { } previous &&
            previous.RetainerId == same &&
            previous.Fingerprint == last.Fingerprint)
        {
            log.Debug("[MarketMafioso] Retainer Sale History for {Retainer} was unchanged since its last capture.", who);
            return;
        }

        var reason = closing.Problem ??
            (last is not null && last.Fingerprint == closing.StaleFingerprint
                ? "the number rows never changed from what was showing when it opened (the server's answer had not arrived, or it repeated another retainer's rows)"
                : "no readable sale rows");
        log.Warning(
            "[MarketMafioso] RetainerHistoryCaptureFailed: {Retainer} Sale History closed after {Seconds:0.0}s without capturing it: {Reason}. Arrays: {Dump}",
            who,
            (DateTimeOffset.UtcNow - closing.OpenedAtUtc).TotalSeconds,
            reason,
            last?.Describe() ?? "(never read)");
    }

    private void TryCapture(DateTimeOffset now, Visit? closing = null)
    {
        var current = closing ?? visit;
        if (current is null || current.Captured)
            return;

        try
        {
            // On close the window is going away, but its rows are still in the arrays.
            if (closing is null && !IsAddonReady())
                return;

            var snapshot = Read(now);
            if (snapshot is null)
            {
                current.Problem = "the UI stage or the ItemSearch number array is unavailable";
                return;
            }

            current.Last = snapshot;
            if (snapshot.Fingerprint == current.StaleFingerprint)
            {
                current.Problem = null;
                return;
            }

            var parsed = snapshot.Parsed;
            if (parsed.DeclaredCount == 0)
            {
                current.Problem = null;
                return;
            }

            if (parsed.Sales.Count == 0)
            {
                current.Problem = $"{parsed.Problem ?? "no sale rows"} (layout {parsed.Layout}, declared rows {Declared(parsed)})";
                return;
            }

            current.FreshSinceUtc ??= now;
            if (closing is null &&
                parsed.Sales.All(sale => sale.BuyerName is null) &&
                now - current.FreshSinceUtc < TextGrace)
            {
                return;
            }

            var (retainerId, retainerName) = ReadActiveRetainer();
            retainerId ??= current.RetainerId;
            retainerName ??= current.RetainerName;
            if (retainerId is null)
            {
                current.Problem = "no retainer was active, so the sales could not be attributed";
                return;
            }

            // Each visit shows the same last 20 sales again; send only rows this session has not sent.
            var fresh = 0;
            foreach (var sale in parsed.Sales)
            {
                var evidence = CreateEvidence(sale, retainerId.Value, retainerName);
                if (!sentEvidenceIds.Add(evidence.EvidenceId))
                    continue;
                if (sentEvidenceIds.Count > 10_000)
                    sentEvidenceIds.Clear();
                enqueue(evidence);
                fresh++;
            }
            current.Captured = true;
            lastCaptured = (retainerId.Value, snapshot.Fingerprint);
            if (parsed.Problem is null)
            {
                log.Information(
                    "[MarketMafioso] Captured {Count} Sale History rows ({Fresh} new) for retainer {Retainer} ({RetainerId}); layout {Layout}, {Sources}.",
                    parsed.Sales.Count,
                    fresh,
                    retainerName ?? "(unnamed)",
                    retainerId.Value,
                    parsed.Layout,
                    parsed.Sources);
            }
            else
            {
                log.Warning(
                    "[MarketMafioso] RetainerHistoryCapturePartial: captured {Count} of {Declared} Sale History rows ({Fresh} new) for retainer {Retainer} ({RetainerId}): {Problem}. Layout {Layout}, {Sources}. Arrays: {Dump}",
                    parsed.Sales.Count,
                    Declared(parsed),
                    fresh,
                    retainerName ?? "(unnamed)",
                    retainerId.Value,
                    parsed.Problem,
                    parsed.Layout,
                    parsed.Sources,
                    snapshot.Describe());
            }
        }
        catch (Exception exception)
        {
            current.Problem = $"reading the window failed ({exception.GetType().Name}: {exception.Message})";
            log.Debug(exception, "[MarketMafioso] Sale History read failed; retrying until the window closes.");
        }
    }

    private static string Declared(RetainerHistoryParseResult parsed) =>
        parsed.DeclaredCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    private unsafe bool IsAddonReady()
    {
        var addon = gameGui.GetAddonByName<AtkUnitBase>(AddonName, 1);
        return addon != null && addon->IsReady && addon->IsVisible;
    }

    private unsafe Snapshot? Read(DateTimeOffset observedAtUtc)
    {
        var stage = AtkStage.Instance();
        if (stage == null)
            return null;
        var numberArray = stage->GetNumberArrayData(NumberArrayType.ItemSearch);
        if (numberArray == null)
            return null;

        var numbers = numberArray->Span.ToArray();
        var strings = new List<RetainerHistoryStringArray>(2);
        foreach (var (name, type) in new[] { ("ItemSearch", StringArrayType.ItemSearch), ("ItemDetail", StringArrayType.ItemDetail) })
        {
            var array = stage->GetStringArrayData(type);
            if (array == null)
                continue;
            strings.Add(new RetainerHistoryStringArray(
                name,
                array->Span.ToArray().Select(value => value.ToString()).ToArray()));
        }

        var items = dataManager.GetExcelSheet<Item>();
        var parsed = RetainerHistoryParser.Parse(
            numbers,
            strings,
            itemId => items.GetRowOrDefault(itemId)?.Name.ToString(),
            observedAtUtc);
        return new Snapshot(numbers, strings, parsed, Fingerprint(numbers, parsed));
    }

    private static unsafe (ulong? Id, string? Name) ReadActiveRetainer()
    {
        var manager = RetainerManager.Instance();
        var active = manager == null ? null : manager->GetActiveRetainer();
        return active == null || active->RetainerId == 0
            ? (null, null)
            : (active->RetainerId, active->NameString);
    }

    /// <summary>
    /// Identifies what the window is showing from the raw number rows (count plus every row slot
    /// at the expected layout) and the numeric part of whatever rows parsed, so rows that changed
    /// are never mistaken for stale ones even when they do not parse. Text is left out: it can
    /// arrive after the numbers, and the same rows must fingerprint the same either way.
    /// </summary>
    private static string Fingerprint(int[] numbers, RetainerHistoryParseResult parsed)
    {
        var builder = new StringBuilder();
        var end = Math.Min(numbers.Length, RetainerHistoryParser.NumberBase + 7 * 20);
        for (var i = RetainerHistoryParser.CountIndex; i < end; i++)
            builder.Append(numbers[i]).Append(',');
        builder.Append('|');
        foreach (var sale in parsed.Sales)
            builder.Append(CultureInfo.InvariantCulture, $"{sale.SoldAtUtc.ToUnixTimeSeconds()}:{sale.ItemId}:{sale.IsHq}:{sale.UnitPrice};");
        return builder.ToString();
    }

    private RetainerSaleEvidenceCreateRequest CreateEvidence(
        ParsedRetainerHistorySale sale,
        ulong retainerId,
        string? retainerName)
    {
        // Buyer and quantity are left out of the identity: they come from text that may or may not
        // have arrived on a given visit, and one sale must keep one id across visits.
        var identity = string.Create(
            CultureInfo.InvariantCulture,
            $"{retainerId}|{sale.SoldAtUtc:O}|{sale.ItemId}|{sale.IsHq}|{sale.UnitPrice}");
        return new RetainerSaleEvidenceCreateRequest
        {
            Source = "RetainerHistory",
            EvidenceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))),
            RetainerId = retainerId,
            RetainerName = retainerName,
            ItemId = sale.ItemId,
            ItemName = sale.ItemName,
            IsHq = sale.IsHq,
            Quantity = sale.Quantity,
            UnitPrice = sale.UnitPrice,
            TotalGil = sale.TotalGil,
            EventAtUtc = sale.SoldAtUtc,
            BuyerName = sale.BuyerName,
            CharacterName = playerState.CharacterName,
            HomeWorld = playerState.HomeWorld.IsValid
                ? playerState.HomeWorld.Value.Name.ToString()
                : null,
            RawMessage = string.Create(
                CultureInfo.InvariantCulture,
                $"Retainer History: {sale.Quantity} x {sale.ItemName} at {sale.UnitPrice:N0} gil " +
                $"to {sale.BuyerName ?? "unknown buyer"} on {sale.SoldAtUtc:u}."),
        };
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        addonLifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonName, OnClosing);
        addonLifecycle.UnregisterListener(AddonEvent.PreHide, AddonName, OnClosing);
        addonLifecycle.UnregisterListener(AddonEvent.PostShow, AddonName, OnUpdated);
        addonLifecycle.UnregisterListener(AddonEvent.PostRequestedUpdate, AddonName, OnUpdated);
        addonLifecycle.UnregisterListener(AddonEvent.PostRefresh, AddonName, OnUpdated);
        addonLifecycle.UnregisterListener(AddonEvent.PostSetup, AddonName, OnOpened);
    }

    private sealed record Snapshot(
        int[] Numbers,
        IReadOnlyList<RetainerHistoryStringArray> Strings,
        RetainerHistoryParseResult Parsed,
        string Fingerprint)
    {
        public string Describe() => RetainerHistoryParser.Describe(Numbers, Strings);
    }

    private sealed class Visit(DateTimeOffset openedAtUtc, string staleFingerprint, ulong? retainerId, string? retainerName)
    {
        public DateTimeOffset OpenedAtUtc { get; } = openedAtUtc;
        public string StaleFingerprint { get; } = staleFingerprint;
        public ulong? RetainerId { get; } = retainerId;
        public string? RetainerName { get; } = retainerName;
        public bool Captured { get; set; }
        public string? Problem { get; set; }
        public DateTimeOffset? FreshSinceUtc { get; set; }
        public Snapshot? Last { get; set; }
    }
}
