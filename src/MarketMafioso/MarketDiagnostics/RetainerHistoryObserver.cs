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
/// previously viewed retainer's rows. Rows are only taken once they differ from what was showing
/// when the window opened. A window that closes without fresh, readable rows is reported at
/// Warning with the reason.
/// </remarks>
internal sealed class RetainerHistoryObserver : IDisposable
{
    private const string AddonName = "RetainerHistory";
    private static readonly TimeSpan CaptureInterval = TimeSpan.FromMilliseconds(100);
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
            visit = new Visit(now, Fingerprint(stale), retainerId, retainerName);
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
        var openFor = (DateTimeOffset.UtcNow - closing.OpenedAtUtc).TotalSeconds;
        if (closing.Problem is null && closing.StaleFingerprint.Length == 0)
        {
            // The window opened empty and stayed empty: a retainer with no sales.
            log.Debug("[MarketMafioso] Retainer Sale History for {Retainer} showed no sales.", who);
            return;
        }

        if (closing.RetainerId is { } same &&
            lastCaptured is { } previous &&
            previous.RetainerId == same &&
            previous.Fingerprint == closing.StaleFingerprint)
        {
            log.Debug("[MarketMafioso] Retainer Sale History for {Retainer} was unchanged since its last capture.", who);
            return;
        }

        log.Warning(
            "[MarketMafioso] RetainerHistoryCaptureFailed: {Retainer} Sale History closed after {Seconds:0.0}s without capturing it: {Reason}.",
            who,
            openFor,
            closing.Problem ?? "the window never showed fresh rows (it still held what was showing when it opened, so the server's answer had not arrived)");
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

            var parsed = Read(now);
            var fingerprint = Fingerprint(parsed);
            if (fingerprint == current.StaleFingerprint)
            {
                current.Problem = null;
                return;
            }

            if (parsed.Problem is not null)
            {
                current.Problem = $"{parsed.Problem} (layout {parsed.Layout}, declared rows {parsed.DeclaredCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown"})";
                // A partial scan still yields rows worth keeping; an empty one waits for the next update.
                if (parsed.Sales.Count == 0)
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
            lastCaptured = (retainerId.Value, fingerprint);
            if (parsed.Problem is null)
            {
                log.Information(
                    "[MarketMafioso] Captured {Count} Sale History rows ({Fresh} new) for retainer {Retainer} ({RetainerId}).",
                    parsed.Sales.Count,
                    fresh,
                    retainerName ?? "(unnamed)",
                    retainerId.Value);
            }
            else
            {
                log.Warning(
                    "[MarketMafioso] Captured {Count} Sale History rows for retainer {Retainer} ({RetainerId}) by scanning: {Problem}.",
                    parsed.Sales.Count,
                    retainerName ?? "(unnamed)",
                    retainerId.Value,
                    current.Problem ?? parsed.Problem ?? string.Empty);
            }
        }
        catch (Exception exception)
        {
            current.Problem = $"reading the window failed ({exception.GetType().Name}: {exception.Message})";
            log.Debug(exception, "[MarketMafioso] Sale History read failed; retrying until the window closes.");
        }
    }

    private unsafe bool IsAddonReady()
    {
        var addon = gameGui.GetAddonByName<AtkUnitBase>(AddonName, 1);
        return addon != null && addon->IsReady && addon->IsVisible;
    }

    private unsafe RetainerHistoryParseResult Read(DateTimeOffset observedAtUtc)
    {
        var stage = AtkStage.Instance();
        if (stage == null)
            return new([], null, "None", "the UI stage is unavailable");
        var numberArray = stage->GetNumberArrayData(NumberArrayType.ItemSearch);
        var stringArray = stage->GetStringArrayData(StringArrayType.ItemSearch);
        if (numberArray == null || stringArray == null)
            return new([], null, "None", "the ItemSearch arrays are unavailable");

        var numbers = numberArray->Span.ToArray();
        var strings = stringArray->Span
            .ToArray()
            .Select(value => value.ToString())
            .ToArray();
        var items = dataManager.GetExcelSheet<Item>();
        return RetainerHistoryParser.Parse(
            numbers,
            strings,
            itemId => items.GetRowOrDefault(itemId)?.Name.ToString(),
            observedAtUtc);
    }

    private static unsafe (ulong? Id, string? Name) ReadActiveRetainer()
    {
        var manager = RetainerManager.Instance();
        var active = manager == null ? null : manager->GetActiveRetainer();
        return active == null || active->RetainerId == 0
            ? (null, null)
            : (active->RetainerId, active->NameString);
    }

    private static string Fingerprint(RetainerHistoryParseResult parsed) =>
        string.Join(
            ';',
            parsed.Sales.Select(sale => string.Create(
                CultureInfo.InvariantCulture,
                $"{sale.SoldAtUtc.ToUnixTimeSeconds()}|{sale.ItemId}|{sale.IsHq}|{sale.Quantity}|{sale.UnitPrice}|{sale.BuyerName}")));

    private RetainerSaleEvidenceCreateRequest CreateEvidence(
        ParsedRetainerHistorySale sale,
        ulong retainerId,
        string? retainerName)
    {
        var identity = string.Create(
            CultureInfo.InvariantCulture,
            $"{retainerId}|{sale.SoldAtUtc:O}|{sale.ItemId}|{sale.IsHq}|{sale.Quantity}|" +
            $"{sale.UnitPrice}|{sale.BuyerName}");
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

    private sealed class Visit(DateTimeOffset openedAtUtc, string staleFingerprint, ulong? retainerId, string? retainerName)
    {
        public DateTimeOffset OpenedAtUtc { get; } = openedAtUtc;
        public string StaleFingerprint { get; } = staleFingerprint;
        public ulong? RetainerId { get; } = retainerId;
        public string? RetainerName { get; } = retainerName;
        public bool Captured { get; set; }
        public string? Problem { get; set; }
    }
}
