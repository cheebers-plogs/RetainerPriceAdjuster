using System;
using Dalamud.Configuration;

namespace RetainerPriceAdjuster;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // --- Pricing rules (the failsafes) ---

    /// <summary>How many gil below the lowest listing to set the price (minimum 1).</summary>
    public int UndercutGil { get; set; } = 1;

    /// <summary>Skip an item if the new price would be more than this percent below its old price.</summary>
    public int MaxDropPercent { get; set; } = 25;

    /// <summary>Never set a price below this many gil.</summary>
    public int MinPrice { get; set; } = 100;

    /// <summary>Ask for approval instead of skipping when the drop would exceed MaxDropPercent.</summary>
    public bool AskOnLargeDrop { get; set; } = true;

    /// <summary>How long (seconds) to wait for approval before skipping the item.</summary>
    public int ApprovalTimeoutSeconds { get; set; } = 20;

    /// <summary>Exclude your own retainers' listings when finding the lowest price.</summary>
    public bool IgnoreOwnListings { get; set; } = true;

    /// <summary>Show quick buttons pinned next to the retainer list window.</summary>
    public bool ShowDockButton { get; set; } = true;

    /// <summary>Log what would change without actually changing anything.</summary>
    public bool DryRun { get; set; } = false;

    /// <summary>Repeat the run automatically while the retainer list is open.</summary>
    public bool AutoRepeat { get; set; } = false;

    /// <summary>How often (in hours) the auto-repeat kicks in.</summary>
    public double AutoRepeatHours { get; set; } = 1;

    /// <summary>
    /// Unix timestamp (ms) of the next scheduled automatic run, persisted so the
    /// schedule survives leaving the retainers / restarting the game. 0 = unset.
    /// </summary>
    public long AutoRepeatNextRunAt { get; set; }

    /// <summary>
    /// Reuse the lowest market price found for an item if it was checked within this
    /// many minutes, instead of re-querying the market board on every run. 0 disables.
    /// </summary>
    public int PriceCacheMinutes { get; set; } = 10;

    /// <summary>
    /// When AutoRetainer is loaded and not suppressed, hold automatic runs from
    /// (1 min before) until this many minutes after a retainer venture ends, so it
    /// gets space to do its thing. 0 disables the yield.
    /// </summary>
    public int AutoRetainerYieldMinutes { get; set; } = 5;

    // --- Behaviour ---

    /// <summary>Pause between UI actions, in milliseconds.</summary>
    public int ActionDelayMs { get; set; } = 150;

    /// <summary>How long to wait for the game to open a UI window before aborting, in milliseconds.</summary>
    public int StepTimeoutMs { get; set; } = 6000;

    /// <summary>How long to wait for market listing data before skipping an item, in milliseconds.</summary>
    public int ListingTimeoutMs { get; set; } = 10000;

    /// <summary>
    /// Index of the "Sell listings" entry in the retainer menu. Usually 2,
    /// but this can change between game versions; adjust here if the run stops right after selecting a retainer.
    /// </summary>
    public int SellMenuEntryIndex { get; set; } = 2;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}