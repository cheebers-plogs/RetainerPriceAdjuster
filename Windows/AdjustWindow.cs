using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using RetainerPriceAdjuster.Engine;

namespace RetainerPriceAdjuster.Windows;

public sealed class AdjustWindow : Window, IDisposable
{
    private readonly Plugin _plugin;

    public AdjustWindow(Plugin plugin)
        : base("Retainer Price Adjuster###RetainerPriceAdjuster")
    {
        _plugin = plugin;
        Size = new Vector2(420, 540);
        SizeCondition = ImGuiCond.FirstUseEver;
        RespectCloseHotkey = false;
    }

    public override void Draw()
    {
        var engine = _plugin.Engine;
        var config = Plugin.Config;

        if (!Plugin.ClientState.IsLoggedIn)
        {
            ImGui.TextWrapped("Log in to a character first, then open your retainer list (talk to an arranger) and come back here.");
            return;
        }

        ImGui.TextWrapped("Open your retainer list, then press the button below. The plugin walks every retainer and item, checks current market listings in-game, and lowers each price just below the lowest competitor - within your safety limits.");

        ImGui.Spacing();

        if (engine.State == RunState.Running)
        {
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.2f, 1f), engine.StatusText);
            if (ImGui.Button("Stop"))
                engine.Cancel();

            ImGui.TextDisabled("Please don't use the market board or retainer UI while a run is in progress.");
        }
        else
        {
            if (ImGui.Button("Adjust all prices"))
                engine.Start();

            if (engine.ChangedCount + engine.SkippedCount > 0)
                ImGui.TextDisabled($"Last run: changed {engine.ChangedCount}, skipped {engine.SkippedCount}.");
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (ImGui.CollapsingHeader("Pricing rules", ImGuiTreeNodeFlags.DefaultOpen))
            DrawPricingRules(config);

        if (ImGui.CollapsingHeader("Advanced"))
            DrawAdvanced(config);

        if (ImGui.CollapsingHeader("Recent activity"))
        {
            ImGui.BeginChild("rpa-log", new Vector2(0, 180), true);
            foreach (var line in engine.RecentLog)
                ImGui.TextWrapped(line);
            ImGui.EndChild();
        }
    }

    private void DrawPricingRules(Configuration config)
    {
        var undercut = config.UndercutGil;
        if (ImGui.InputInt("Undercut below lowest listing (gil)", ref undercut))
        {
            config.UndercutGil = Math.Max(1, undercut);
            config.Save();
        }

        var maxDrop = config.MaxDropPercent;
        if (ImGui.SliderInt("Max price drop per run (%)", ref maxDrop, 1, 100))
        {
            config.MaxDropPercent = maxDrop;
            config.Save();
        }

        var minPrice = config.MinPrice;
        if (ImGui.InputInt("Minimum price (gil)", ref minPrice))
        {
            config.MinPrice = Math.Max(1, minPrice);
            config.Save();
        }

        var askLarge = config.AskOnLargeDrop;
        if (ImGui.Checkbox("Ask me before drops larger than the max (%)", ref askLarge))
        {
            config.AskOnLargeDrop = askLarge;
            config.Save();
        }

        if (config.AskOnLargeDrop)
        {
            var timeout = config.ApprovalTimeoutSeconds;
            if (ImGui.InputInt("Approval timeout (seconds)", ref timeout))
            {
                config.ApprovalTimeoutSeconds = Math.Max(5, timeout);
                config.Save();
            }
        }

        var ignoreOwn = config.IgnoreOwnListings;
        if (ImGui.Checkbox("Ignore my own retainer listings", ref ignoreOwn))
        {
            config.IgnoreOwnListings = ignoreOwn;
            config.Save();
        }

        var dryRun = config.DryRun;
        if (ImGui.Checkbox("Dry run (log what would change, don't change anything)", ref dryRun))
        {
            config.DryRun = dryRun;
            config.Save();
        }

        ImGui.TextDisabled("An item is skipped when the new price would fall below the minimum");
        ImGui.TextDisabled("or when you're already cheapest. Larger drops either ask for approval");
        ImGui.TextDisabled("(if enabled) or are skipped after the approval timeout.");
    }

    private void DrawAdvanced(Configuration config)
    {
        var delay = config.ActionDelayMs;
        if (ImGui.SliderInt("Delay between actions (ms)", ref delay, 50, 2000))
        {
            config.ActionDelayMs = delay;
            config.Save();
        }

        var stepTimeout = config.StepTimeoutMs;
        if (ImGui.SliderInt("Step timeout (ms)", ref stepTimeout, 1000, 30000))
        {
            config.StepTimeoutMs = stepTimeout;
            config.Save();
        }

        var listingTimeout = config.ListingTimeoutMs;
        if (ImGui.SliderInt("Listing data timeout (ms)", ref listingTimeout, 2000, 60000))
        {
            config.ListingTimeoutMs = listingTimeout;
            config.Save();
        }

        var dock = config.ShowDockButton;
        if (ImGui.Checkbox("Show quick buttons next to the retainer list", ref dock))
        {
            config.ShowDockButton = dock;
            config.Save();
        }

        var autoRepeat = config.AutoRepeat;
        if (ImGui.Checkbox("Auto-repeat the run while the retainer list is open", ref autoRepeat))
        {
            config.AutoRepeat = autoRepeat;
            config.Save();
            if (autoRepeat)
                _plugin.Engine.ArmAutoRepeat();
        }

        var countdown = _plugin.Engine.AutoRepeatCountdownText();
        if (countdown.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(countdown);
        }

        if (config.AutoRepeat)
        {
            var hours = config.AutoRepeatHours;
            if (ImGui.InputDouble("Auto-repeat interval (hours)", ref hours, 0.25))
            {
                config.AutoRepeatHours = Math.Max(0.25, hours);
                config.Save();
            }
        }

        var yieldMin = config.AutoRetainerYieldMinutes;
        if (ImGui.InputInt("Yield around AutoRetainer venture ends (minutes, 0 = off)", ref yieldMin))
        {
            config.AutoRetainerYieldMinutes = Math.Max(0, yieldMin);
            config.Save();
        }
        ImGui.TextWrapped(Plugin.AutoRetainer.StatusLine());

        var cacheMin = config.PriceCacheMinutes;
        if (ImGui.InputInt("Reuse cached market price for (minutes, 0 = off)", ref cacheMin))
        {
            config.PriceCacheMinutes = Math.Max(0, cacheMin);
            config.Save();
        }

        var menuIndex = config.SellMenuEntryIndex;
        if (ImGui.InputInt("\"Sell listings\" menu entry index", ref menuIndex))
        {
            config.SellMenuEntryIndex = Math.Max(0, menuIndex);
            config.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.TextDisabled("If runs stop right after selecting a retainer, this index is wrong.\nIt's usually 2 (0 = top entry).");
    }

    public void Dispose()
    {
        // Nothing to clean up here.
    }
}