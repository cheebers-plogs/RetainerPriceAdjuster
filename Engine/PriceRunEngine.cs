using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Game.Network.Structures;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace RetainerPriceAdjuster.Engine;

public enum RunState
{
    Idle,
    Running,
}

public enum ApprovalResult
{
    None,
    Approve,
    Skip,
}

/// <summary>
/// State machine that drives the whole run on the framework thread.
///
/// Flow per retainer:
///   RetainerList --fire(2, index)--> SelectString --fire(sellMenuIndex)--> RetainerSellList
///   per item: RetainerSellList --fire(0, itemIndex, 1)--> ContextMenu
///             (if "Adjust Price" entry present) --fire(0,0,0,0,0)--> RetainerSell
///             read old price + HQ state, fire(4) = "Compare prices" -> collect listings
///             compute target price, then either fire(0) = confirm, or fire(1) = cancel
/// </summary>
public sealed unsafe class PriceRunEngine : IDisposable
{
    private const char HqIconChar = '\uE03C';               // glyph prepended to HQ item names
    private const string AdjustPriceLabel = "Adjust Price"; // context menu entry that opens the price dialog

    private enum Step
    {
        None,
        OpenRetainer,            // fire (2, index) on RetainerList
        WaitSelectString,        // wait for SelectString to appear
        SelectSellListings,      // fire (sellMenuEntryIndex) on SelectString
        WaitSellList,            // wait for RetainerSellList to appear
        ReadItemCount,           // read item count from RetainerSellList
        OpenItemMenu,            // fire (0, itemIndex, 1) on RetainerSellList
        WaitContextMenu,         // wait for ContextMenu to appear
        CheckContextMenu,        // look for "Adjust Price" entry; open RetainerSell or skip
        WaitRetainerSell,        // wait for RetainerSell to appear
        ReadItemAndCompare,      // read old price/HQ, fire (4) = compare prices, start collecting
        WaitListings,            // wait for listing batches, then decide
        AwaitApproval,           // large drop: wait for user approve/skip or timeout
        WaitConfirmClose,        // after confirming, wait for RetainerSell to close
        NextItem,                // advance item index or close the sell list
        CloseSellList,           // Close(true) on RetainerSellList (same as clicking the X)
        WaitSellListClosed,      // wait for RetainerSellList to close
        ReturnToRetainerList,    // close lingering SelectString menus until RetainerList returns
        NextRetainer,            // advance retainer index or finish
        Finished,
    }

    private readonly ListingCollector _listings;

    private RunState _state = RunState.Idle;
    private Step _step = Step.None;
    private long _deadline;
    private long _settleAt;      // earliest time we may close a settling window again
    private long _nextActionAt;
    private long _approvalDeadline;
    private ApprovalResult _approval = ApprovalResult.None;
    private int _pendingTarget;
    private int _pendingLowest;

    private bool _cancelRequested;
    private int _marketRetries;
    private long _nextAutoRunAt; // unix ms; persisted via config so it survives reloads

    private int _retainerIndex;
    private int _retainerCount;
    private int _itemIndex;
    private int _itemCount;
    private bool _itemIsHq;

    // Short-lived cache of the lowest market price per item (name + HQ state), so
    // repeated runs don't re-query the market board for items checked moments ago.
    private readonly Dictionary<string, (long At, int Lowest, bool LowestIsOwn)> _priceCache = new();
    private bool _yieldHoldLogged;

    private string CacheKey() => _itemName + "|" + (_itemIsHq ? "HQ" : "NQ");
    private int _currentPrice;
    private string _itemName = "?";
    private readonly HashSet<ulong> _ownRetainerIds = new();

    public int ChangedCount { get; private set; }
    public int SkippedCount { get; private set; }
    public string StatusText { get; private set; } = "";
    public List<string> RecentLog { get; } = new();

    public RunState State => _state;

    // --- Approval dialog (see ConfirmWindow) ---

    public bool PendingApproval => _step == Step.AwaitApproval;
    public string PendingItemName => _itemName;
    public int PendingCurrentPrice => _currentPrice;
    public int PendingTargetPrice => _pendingTarget;
    public int PendingLowestPrice => _pendingLowest;
    public double ApprovalSecondsLeft => Math.Max(0, (_approvalDeadline - Environment.TickCount64) / 1000.0);

    public void ApprovePending() => _approval = ApprovalResult.Approve;
    public void SkipPending() => _approval = ApprovalResult.Skip;

    /// <summary>
    /// Wall-clock unix milliseconds. The persisted repeat deadline must use this,
    /// not Environment.TickCount64 (machine uptime), which resets on every reboot
    /// and would otherwise turn into a nonsense multi-hour countdown after one.
    /// </summary>
    private static long UtcNowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Starts the auto-repeat clock (call when the user enables the option).</summary>
    public void ArmAutoRepeat()
    {
        _nextAutoRunAt = UtcNowMs + (long)(Plugin.Config.AutoRepeatHours * 3_600_000.0);
        PersistNextRunAt();
    }

    /// <summary>
    /// Restores a previously persisted schedule after a reload; arms a fresh one
    /// when nothing was stored yet.
    /// </summary>
    public void RestoreAutoRepeat(long nextRunAtUnixMs)
    {
        if (nextRunAtUnixMs > 0)
            _nextAutoRunAt = nextRunAtUnixMs;
        else
            ArmAutoRepeat();
    }

    private void PersistNextRunAt()
    {
        Plugin.Config.AutoRepeatNextRunAt = _nextAutoRunAt;
        Plugin.Config.Save();
    }

    /// <summary>
    /// Countdown text until the next automatic run; empty when auto-repeat is off
    /// or not armed yet.
    /// </summary>
    public string AutoRepeatCountdownText()
    {
        if (!Plugin.Config.AutoRepeat || _nextAutoRunAt <= 0)
            return string.Empty;

        var remaining = _nextAutoRunAt - UtcNowMs;
        if (remaining <= 0)
            return "due";

        var ts = TimeSpan.FromMilliseconds(remaining);
        return ts.TotalHours >= 1
            ? $"next in {(int)ts.TotalHours}h {ts.Minutes}m"
            : $"next in {ts.Minutes}m {ts.Seconds}s";
    }

    /// <summary>
    /// Auto-repeat: once enabled, starts a new run when the configured interval has
    /// passed - but only while the retainer list is open, since a run needs an arranger.
    /// </summary>
    public void TickAuto(IFramework framework)
    {
        if (_state != RunState.Idle || !Plugin.Config.AutoRepeat || _nextAutoRunAt <= 0)
            return;

        if (UtcNowMs < _nextAutoRunAt)
            return;

        if (!Atk.IsOpenReady("RetainerList", out _))
            return; // wait until the player is back at an arranger

        // If a sell dialog or sell list is already open, another process (e.g.
        // AutoRetainer) is mid-flow; wait for a clear moment instead of fighting it.
        if (Atk.Get("RetainerSell") != null || Atk.Get("RetainerSellList") != null)
            return;

        // Give AutoRetainer space around venture completions when it is active.
        if (Plugin.AutoRetainer.InYieldWindow(out var arUntil))
        {
            if (!_yieldHoldLogged)
            {
                _yieldHoldLogged = true;
                Log($"AutoRetainer is active near a venture end; holding the automatic run until {arUntil.ToLocalTime():HH:mm}.");
            }
            return;
        }
        _yieldHoldLogged = false;

        if (Start())
        {
            _nextAutoRunAt = UtcNowMs + (long)(Plugin.Config.AutoRepeatHours * 3_600_000.0);
            PersistNextRunAt();
        }
    }

    public PriceRunEngine(ListingCollector listings)
    {
        _listings = listings;
    }

    /// <summary>Starts a run. Returns false (and explains why) if the preconditions are not met.</summary>
    public bool Start()
    {
        if (_state == RunState.Running)
            return false;

        if (!Plugin.ClientState.IsLoggedIn)
        {
            Notify("You need to be logged in to a character first.");
            return false;
        }

        if (!Atk.IsOpenReady("RetainerList", out _))
        {
            Notify("Open your retainer list first (talk to an arranger), then press the button again.");
            return false;
        }

        unsafe
        {
            var manager = RetainerManager.Instance();
            if (manager == null || !manager->IsReady)
            {
                Notify("Retainer data is not ready yet; try again in a few seconds.");
                return false;
            }

            _retainerCount = manager->GetRetainerCount();
            _ownRetainerIds.Clear();
            for (var i = 0; i < _retainerCount; i++)
            {
                var retainer = manager->GetRetainerBySortedIndex((uint)i);
                if (retainer != null)
                    _ownRetainerIds.Add(retainer->RetainerId);
            }
        }

        if (_retainerCount == 0)
        {
            Notify("You have no retainers.");
            return false;
        }

        ChangedCount = 0;
        SkippedCount = 0;
        RecentLog.Clear();
        _retainerIndex = 0;
        _itemIndex = 0;
        _cancelRequested = false;
        _nextActionAt = 0;
        _deadline = 0;

        _state = RunState.Running;
        _step = Step.OpenRetainer; // the retainer list is already open
        Log("Starting price adjustment run.");
        return true;
    }

    /// <summary>Requests a graceful stop. The engine cleans up open windows and returns to Idle.</summary>
    public void Cancel()
    {
        if (_state == RunState.Running)
            _cancelRequested = true;
    }

    public void Tick(IFramework framework)
    {
        if (_state != RunState.Running)
            return;

        try
        {
            TickCore();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Price run crashed");
            CloseTransientAddons();
            Finish("Run aborted due to an unexpected error. Check /xllog for details.");
        }
    }

    private unsafe void TickCore()
    {
        var now = Environment.TickCount64;

        if (_cancelRequested)
        {
            CloseTransientAddons();
            Finish("Run cancelled.");
            return;
        }

        if (!Plugin.ClientState.IsLoggedIn)
        {
            CloseTransientAddons();
            Finish("You logged out; the run was stopped.");
            return;
        }

        // Pacing: don't fire UI actions faster than the configured delay.
        if (now < _nextActionAt)
            return;

        switch (_step)
        {
            case Step.OpenRetainer:
            {
                if (!Atk.IsOpenReady("RetainerList", out var retainerList))
                {
                    // The game may still be transitioning back to the retainer list after
                    // the previous sell list closed; give it a moment before giving up.
                    if (_deadline == 0)
                    {
                        _deadline = now + Plugin.Config.StepTimeoutMs;
                        Log($"RetainerList not open yet; windows: {Atk.Visibility("RetainerList", "SelectString", "RetainerSellList", "ContextMenu")}");
                        break;
                    }

                    if (now >= _deadline)
                    {
                        Finish("The retainer list window is no longer open, so the remaining retainers could not be reached. Talk to an arranger (or use a summoning bell) again and press the button to continue.");
                        return;
                    }

                    break;
                }

                _deadline = 0;

                var manager = RetainerManager.Instance();
                var retainer = manager != null ? manager->GetRetainerBySortedIndex((uint)_retainerIndex) : null;

                // MarketItemCount is the same field the retainer list's "selling"
                // indicator reads; a retainer with nothing on the market board has
                // nothing to adjust, so skip it without opening its menus.
                if (retainer != null && retainer->MarketItemCount == 0)
                {
                    Log($"Retainer {ReadRetainerName(retainer)} ({_retainerIndex + 1}/{_retainerCount}): nothing on the market board; skipping.");
                    _step = Step.NextRetainer;
                    _deadline = 0;
                    break;
                }

                Log($"Retainer {ReadRetainerName(retainer)} ({_retainerIndex + 1}/{_retainerCount})");

                Atk.Fire(retainerList,
                    new AtkValue { Type = AtkValueType.Int, Int = 2 },          // "open retainer menu"
                    new AtkValue { Type = AtkValueType.Int, Int = _retainerIndex });

                ScheduleNextAction();
                _step = Step.WaitSelectString;
                _deadline = now + Plugin.Config.StepTimeoutMs;
                StatusText = $"Opening retainer {_retainerIndex + 1}/{_retainerCount}...";
                break;
            }

            case Step.WaitSelectString:
            {
                if (Atk.IsOpenReady("SelectString", out var selectString))
                {
                    Atk.FireInt(selectString, Plugin.Config.SellMenuEntryIndex);
                    ScheduleNextAction();
                    _step = Step.WaitSellList;
                    _deadline = now + Plugin.Config.StepTimeoutMs;
                    break;
                }

                if (now >= _deadline)
                    Finish("Timed out waiting for the retainer menu to open. Check the \"Sell menu entry index\" setting if this keeps happening.");
                break;
            }

            case Step.WaitSellList:
            {
                if (Atk.IsOpenReady("RetainerSellList", out _))
                {
                    _step = Step.ReadItemCount;
                    break;
                }

                if (now >= _deadline)
                    Finish("Timed out waiting for the retainer's item list to open.");
                break;
            }

            case Step.ReadItemCount:
            {
                var sellList = Atk.Get("RetainerSellList");
                if (sellList == null)
                {
                    Finish("The item list window disappeared unexpectedly.");
                    return;
                }

                if (sellList->UldManager.NodeListCount <= 10)
                {
                    Finish("The item list window is not fully loaded; the run was stopped.");
                    return;
                }

                var listNode = (AtkComponentNode*)sellList->UldManager.NodeList[10];
                if (listNode == null || listNode->Component == null)
                {
                    Finish("The item list window is not fully loaded; the run was stopped.");
                    return;
                }

                var list = (AtkComponentList*)listNode->Component;
                _itemCount = list->ListLength;

                if (_itemCount <= 0)
                {
                    Log("Retainer has no items for sale; moving on.");
                    _step = Step.CloseSellList;
                    break;
                }

                _itemIndex = 0;
                StatusText = $"{_itemCount} items on this retainer.";
                _step = Step.OpenItemMenu;
                break;
            }

            case Step.OpenItemMenu:
            {
                if (!Atk.IsOpenReady("RetainerSellList", out var sellList))
                {
                    Finish("The item list window was closed unexpectedly; the run was stopped.");
                    return;
                }

                Atk.Fire(sellList,
                    new AtkValue { Type = AtkValueType.Int, Int = 0 },
                    new AtkValue { Type = AtkValueType.Int, Int = _itemIndex },
                    new AtkValue { Type = AtkValueType.Int, Int = 1 });

                ScheduleNextAction();
                _step = Step.WaitContextMenu;
                _deadline = now + Plugin.Config.StepTimeoutMs;
                break;
            }

            case Step.WaitContextMenu:
            {
                if (Atk.IsOpenReady("ContextMenu", out _))
                {
                    _step = Step.CheckContextMenu;
                    break;
                }

                if (now >= _deadline)
                    Finish($"Timed out opening the menu for item {_itemIndex + 1}/{_itemCount}.");
                break;
            }

            case Step.CheckContextMenu:
            {
                var ctx = Atk.Get("ContextMenu");
                var texts = Atk.GetTexts(ctx);
                var hasAdjust = texts.Any(t => t.Contains(AdjustPriceLabel, StringComparison.OrdinalIgnoreCase));

                if (hasAdjust)
                {
                    Atk.Fire(ctx,
                        new AtkValue { Type = AtkValueType.Int, Int = 0 },
                        new AtkValue { Type = AtkValueType.Int, Int = 0 },
                        new AtkValue { Type = AtkValueType.Int, Int = 0 },
                        new AtkValue { Type = AtkValueType.Int, Int = 0 },
                        new AtkValue { Type = AtkValueType.Int, Int = 0 });

                    ScheduleNextAction();
                    _step = Step.WaitRetainerSell;
                    _deadline = now + Plugin.Config.StepTimeoutMs;
                    break;
                }

                // The menu may not have populated its text nodes yet; give it a moment.
                if (texts.Count == 0 && now < _deadline)
                    break;

                // Mannequin items (and anything else without an "Adjust Price" entry).
                if (ctx != null)
                    ctx->Close(true);

                if (texts.Count > 0)
                    Log($"Item menu entries seen: {string.Join(" | ", texts.Take(8))}");
                else
                    Log($"ContextMenu node dump: {string.Join(", ", Atk.DumpNodes(ctx))}");

                SkippedCount++;
                Log($"Skipped item {_itemIndex + 1}/{_itemCount}: no \"{AdjustPriceLabel}\" entry.");
                ScheduleNextAction();
                _step = Step.NextItem;

                break;
            }

            case Step.WaitRetainerSell:
            {
                if (Atk.IsOpenReady("RetainerSell", out _))
                {
                    _step = Step.ReadItemAndCompare;
                    break;
                }

                if (now >= _deadline)
                    Finish($"Timed out opening the price dialog for item {_itemIndex + 1}/{_itemCount}.");
                break;
            }

            case Step.ReadItemAndCompare:
            {
                var sell = (AddonRetainerSell*)Atk.Get("RetainerSell");
                if (sell == null)
                {
                    Finish("The price dialog disappeared unexpectedly.");
                    return;
                }

                _currentPrice = sell->AskingPrice->Value;
                var rawName = sell->ItemName->NodeText.ToString();
                _itemIsHq = rawName.Contains(HqIconChar);
                _itemName = CleanItemName(rawName);

                // One-off debug: dump codepoints when the raw name is not plain
                // printable ASCII, so odd encodings can be identified from the log.
                if (rawName.Any(c => c < 0x20 || c > 0x7E))
                    Log("Raw item name codepoints head: " +
                        string.Join(" ", rawName.Take(16).Select(c => ((int)c).ToString("X4"))) +
                        " tail: " +
                        string.Join(" ", rawName.Skip(Math.Max(0, rawName.Length - 16)).Select(c => ((int)c).ToString("X4"))));

                // Reuse a recent market query for this item instead of asking again.
                if (Plugin.Config.PriceCacheMinutes > 0 &&
                    _priceCache.TryGetValue(CacheKey(), out var cached) &&
                    Environment.TickCount64 - cached.At < Plugin.Config.PriceCacheMinutes * 60_000L)
                {
                    var ageS = (Environment.TickCount64 - cached.At) / 1000;
                    Log($"Reusing cached market price for {_itemName}: lowest {cached.Lowest:n0} ({ageS}s old).");
                    StatusText = $"Using cached market price for {_itemName}...";
                    EvaluateListings(cached.Lowest, cached.LowestIsOwn);
                    break;
                }

                _listings.Begin(Plugin.Config.ListingTimeoutMs, _itemIsHq);
                _marketRetries = 0;
                Atk.FireInt(&sell->AtkUnitBase, 4); // "Compare prices"
                _step = Step.WaitListings;
                StatusText = $"Checking market for {_itemName}...";
                break;
            }

            case Step.WaitListings:
            {
                // Finish when all batches arrived, or earlier when the first (sorted)
                // batch already contains the lowest matching listing.
                if (!_listings.Poll() && !_listings.EarlyReady)
                    break;

                // An empty result usually means the market board rate-limited us and
                // answered with its "please wait" message. Back off briefly and ask
                // again before giving up on the item.
                if (_listings.Results.Count == 0 && _marketRetries < 2)
                {
                    _marketRetries++;
                    var retrySell = (AddonRetainerSell*)Atk.Get("RetainerSell");
                    if (retrySell != null)
                        Atk.FireInt(&retrySell->AtkUnitBase, 4); // compare prices again
                    _listings.Retire(); // drop any trailing batch of the rate-limited query
                    _listings.Begin(Plugin.Config.ListingTimeoutMs, _itemIsHq);
                    _nextActionAt = Environment.TickCount64 + 1500;
                    StatusText = $"Market board has no data for {_itemName} yet, retry {_marketRetries}/2...";
                    Log($"No listing data for {_itemName}; retrying ({_marketRetries}/2).");
                    break;
                }

                var cfg = Plugin.Config;
                var candidates = _listings.Results
                    .Where(l => l.IsHq == _itemIsHq)
                    .ToList();

                var lowest = -1;
                var lowestIsOwn = false;
                IMarketBoardItemListing? lowestListing = null;
                foreach (var listing in candidates)
                {
                    if (listing.PricePerUnit <= 0)
                        continue;

                    var isOwn = _ownRetainerIds.Contains(listing.RetainerId);
                    if (cfg.IgnoreOwnListings && isOwn)
                        continue;

                    var price = (int)listing.PricePerUnit;
                    if (lowest == -1 || price < lowest)
                    {
                        lowest = price;
                        lowestIsOwn = isOwn;
                        lowestListing = listing;
                    }
                }

                // Diagnostics: show both HQ/NQ pools so wrong-pool picks are visible.
                long PoolLow(Func<IMarketBoardItemListing, bool> pred) =>
                    _listings.Results.Where(pred).Select(l => (long)l.PricePerUnit).DefaultIfEmpty(0).Min();
                Log($"Market data for {_itemName}: {_listings.Results.Count} listings; " +
                    $"NQ pool {PoolLow(l => !l.IsHq && l.PricePerUnit > 0)} (lowest of {_listings.Results.Count(l => !l.IsHq && l.PricePerUnit > 0)}), " +
                    $"HQ pool {PoolLow(l => l.IsHq && l.PricePerUnit > 0)} (lowest of {_listings.Results.Count(l => l.IsHq && l.PricePerUnit > 0)}); " +
                    $"item read as {( _itemIsHq ? "HQ" : "NQ" )}.");
                if (lowestListing != null)
                    Log($"Chosen lowest for {_itemName}: {lowest} gil IsHq={lowestListing.IsHq} " +
                        $"qty={lowestListing.ItemQuantity} seller='{lowestListing.RetainerName}' " +
                        $"city={lowestListing.RetainerCityId} retainerId={lowestListing.RetainerId}.");

                if (lowest >= 0 && cfg.PriceCacheMinutes > 0)
                    _priceCache[CacheKey()] = (Environment.TickCount64, lowest, lowestIsOwn);

                // Stop listening for any remaining batches of this item, and make sure
                // their trailing packets can't be mistaken for the next item's data.
                _listings.Retire();
                _listings.Cancel();

                EvaluateListings(lowest, lowestIsOwn);
                break;
            }

            case Step.AwaitApproval:
            {
                if (_approval != ApprovalResult.None)
                {
                    var result = _approval;
                    _approval = ApprovalResult.None;

                    if (result == ApprovalResult.Approve)
                        ApplyCurrentItem(_pendingTarget, _pendingLowest);
                    else
                        SkipCurrentItem("you declined the large price drop.");
                    break;
                }

                if (now >= _approvalDeadline)
                {
                    SkipCurrentItem($"no approval within {Plugin.Config.ApprovalTimeoutSeconds}s ({_itemName} {_currentPrice:n0} -> {_pendingTarget:n0}).");
                    break;
                }
                break;
            }

            case Step.WaitConfirmClose:
            {
                CloseItemSearchResult();

                if (!Atk.IsOpenReady("RetainerSell", out _))
                {
                    _step = Step.NextItem;
                    break;
                }

                if (now >= _deadline)
                    Finish("Timed out waiting for the price change to confirm. Please check the retainer's listings manually.");
                break;
            }

            case Step.NextItem:
            {
                _itemIndex++;
                if (_itemIndex < _itemCount)
                {
                    StatusText = $"Item {_itemIndex + 1}/{_itemCount}...";
                    _step = Step.OpenItemMenu;
                }
                else
                {
                    _step = Step.CloseSellList;
                }

                break;
            }

            case Step.CloseSellList:
            {
                // Close(true) is what clicking the window's X does; firing an arbitrary
                // callback here tore down the whole window chain (including RetainerList).
                var sellList = Atk.Get("RetainerSellList");
                if (sellList != null && sellList->IsReady)
                {
                    sellList->Close(true);
                    ScheduleNextAction();
                    _step = Step.WaitSellListClosed;
                    _deadline = now + Plugin.Config.StepTimeoutMs;
                }
                else
                {
                    _step = Step.WaitSellListClosed;
                    _deadline = now + Plugin.Config.StepTimeoutMs;
                }

                break;
            }

            case Step.WaitSellListClosed:
            {
                if (!Atk.IsOpenReady("RetainerSellList", out _))
                {
                    _step = Step.ReturnToRetainerList;
                    _deadline = now + 8000;
                    _settleAt = now + 400;
                    break;
                }

                if (now >= _deadline)
                    Finish("Could not close the item list. Please close it manually and press the button again if you want to continue.");
                break;
            }

            case Step.ReturnToRetainerList:
            {
                // Closing the sell list pops the game back to the retainer action menu
                // (SelectString) and briefly removes RetainerList. Close the menu once it
                // has settled so the list reappears, retrying if the game reopens it.
                if (Atk.IsOpenReady("RetainerList", out _))
                {
                    _step = Step.NextRetainer;
                    break;
                }

                if (now >= _deadline)
                {
                    Finish("The retainer list window did not reappear after the sell list closed. Talk to an arranger (or use a summoning bell) again and press the button to continue.");
                    break;
                }

                var menu = Atk.Get("SelectString");
                if (menu != null && menu->IsReady && menu->IsVisible && now >= _settleAt)
                {
                    Log($"Sell list closed; windows: {Atk.Visibility("RetainerList", "SelectString", "RetainerSellList", "ContextMenu")}; closing SelectString");
                    menu->Close(true);
                    _settleAt = now + 600;
                }

                break;
            }

            case Step.NextRetainer:
            {
                _retainerIndex++;
                if (_retainerIndex < _retainerCount)
                {
                    ScheduleNextAction();
                    _deadline = 0;
                    _step = Step.OpenRetainer;
                }
                else
                {
                    _step = Step.Finished;
                }

                break;
            }

            case Step.Finished:
            {
                Finish($"Done! Changed {ChangedCount} price(s), skipped {SkippedCount}.");
                break;
            }
        }
    }

    private void CloseTransientAddons()
    {
        unsafe
        {
            if (Atk.IsOpenReady("RetainerSell", out var sell))
                Atk.FireInt(sell, 1); // cancel any open price dialog

            CloseItemSearchResult();
        }
    }

    private static unsafe void CloseItemSearchResult()
    {
        var search = Atk.Get("ItemSearchResult");
        if (search != null && search->IsReady)
            search->Close(true);
    }

    private void ScheduleNextAction()
    {
        _nextActionAt = Environment.TickCount64 + Math.Max(0, Plugin.Config.ActionDelayMs);
    }

    private void Finish(string message)
    {
        _state = RunState.Idle;
        _step = Step.None;
        _listings.Retire();
        _listings.Cancel();
        StatusText = "";
        Notify(message);
    }

    private void Log(string message)
    {
        Plugin.Log.Information(message);
        RecentLog.Add(message);
        if (RecentLog.Count > 60)
            RecentLog.RemoveAt(0);
    }

    private void Notify(string message)
    {
        Plugin.ChatGui.PrintError($"[Retainer Price Adjuster] {message}");
        Log(message);
    }

    /// <summary>
    /// Reads a retainer's display name straight from memory (FixedSizeArray32 at offset 0x08),
    /// because the struct's name field is not exposed cross-assembly.
    /// </summary>
    private static unsafe string ReadRetainerName(RetainerManager.Retainer* retainer)
    {
        if (retainer == null)
            return "?";

        try
        {
            var bytes = new byte[32];
            Marshal.Copy((nint)retainer + 0x08, bytes, 0, 32);

            var end = Array.IndexOf(bytes, (byte)0);
            if (end >= 0)
                Array.Resize(ref bytes, end);

            var name = Encoding.UTF8.GetString(bytes);
            return string.IsNullOrWhiteSpace(name) ? "?" : name;
        }
        catch
        {
            return "?";
        }
    }

    /// <summary>
    /// Strips control characters and icon-font glyphs (private use area, e.g. the HQ marker)
    /// from an item name so it reads cleanly in logs and the UI.
    /// </summary>
    private static string CleanItemName(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "?";

        // Some item names carry a binary icon/marker prefix (control chars, invalid
        // bytes) around the real name. Split on every non-printable-ASCII char and
        // keep the longest clean run - that is the actual item name.
        var segments = new List<string>();
        var cur = new StringBuilder();
        foreach (var c in raw)
        {
            if (c >= 0x20 && c <= 0x7E)
                cur.Append(c);
            else if (cur.Length > 0)
            {
                segments.Add(cur.ToString());
                cur.Clear();
            }
        }
        if (cur.Length > 0)
            segments.Add(cur.ToString());

        var best = segments.OrderByDescending(s => s.Trim().Length).FirstOrDefault()?.Trim();
        return string.IsNullOrWhiteSpace(best) ? "?" : best;
    }

    /// <summary>Cancels the open price dialog and moves to the next item.</summary>
    private void SkipCurrentItem(string reason)
    {
        SkippedCount++;
        Log($"Skipped {_itemName}: {reason}.");

        var sell = (AddonRetainerSell*)Atk.Get("RetainerSell");
        if (sell != null)
            Atk.FireInt(&sell->AtkUnitBase, 1); // cancel

        CloseItemSearchResult();
        ScheduleNextAction();
        _step = Step.NextItem;
    }

    /// <summary>Applies the target price (or logs it in dry run), then waits for the dialog to close.</summary>
    /// <summary>
    /// Applies the pricing rules to the chosen lowest price and advances the run:
    /// change the price, ask approval for a large drop, or skip. Shared by the live
    /// market-data path and the cached-price path.
    /// </summary>
    private void EvaluateListings(int lowest, bool lowestIsOwn)
    {
        var cfg = Plugin.Config;
        var now = Environment.TickCount64;
        var decision = PriceRule.Decide(_currentPrice, lowest, lowestIsOwn, cfg);

        if (!decision.Change)
        {
            if (decision.NewPrice.HasValue && cfg.AskOnLargeDrop)
            {
                _pendingTarget = decision.NewPrice.Value;
                _pendingLowest = lowest;
                _approval = ApprovalResult.None;
                _approvalDeadline = now + cfg.ApprovalTimeoutSeconds * 1000L;
                StatusText = $"Waiting for approval: {_itemName}...";
                Log($"Large drop on {_itemName}: {_currentPrice:n0} -> {_pendingTarget:n0} gil (lowest {lowest:n0}) exceeds {cfg.MaxDropPercent}%; asking approval.");
                _step = Step.AwaitApproval;
                return;
            }

            SkipCurrentItem(decision.SkipReason ?? "no change");
            return;
        }

        ApplyCurrentItem(decision.NewPrice!.Value, lowest);
    }

    private void ApplyCurrentItem(int target, int lowest)
    {
        var cfg = Plugin.Config;
        var sell = (AddonRetainerSell*)Atk.Get("RetainerSell");
        if (sell == null)
        {
            Finish("The price dialog disappeared unexpectedly.");
            return;
        }

        if (cfg.DryRun)
        {
            SkippedCount++;
            Log($"DRY RUN: would change {_itemName} {_currentPrice:n0} -> {target:n0} gil (lowest {lowest:n0}). No change made.");
            Atk.FireInt(&sell->AtkUnitBase, 1); // cancel
            CloseItemSearchResult();
            ScheduleNextAction();
            _step = Step.NextItem;
            return;
        }

        // Re-validate the window still shows the item we priced: another plugin or
        // the player may have navigated it while we were querying the market, and
        // writing the target price into a different item's dialog is the worst case.
        var nowName = CleanItemName(sell->ItemName->NodeText.ToString());
        if (!string.Equals(nowName, _itemName, StringComparison.Ordinal))
        {
            Log($"The price dialog is showing '{nowName}' instead of '{_itemName}'; aborting to avoid touching the wrong item.");
            Finish("The retainer price dialog changed item mid-run (another process active?); run stopped.");
            return;
        }

        sell->AskingPrice->SetValue(target);
        Atk.FireInt(&sell->AtkUnitBase, 0); // confirm

        ChangedCount++;
        Log($"Changed {_itemName}: {_currentPrice:n0} -> {target:n0} gil (lowest {lowest:n0}).");
        ScheduleNextAction();
        _step = Step.WaitConfirmClose;
        _deadline = Environment.TickCount64 + cfg.StepTimeoutMs;
    }

    public void Dispose()
    {
        // Nothing subscribed by the engine itself; the collector handles its own cleanup.
    }
}