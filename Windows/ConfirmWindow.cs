using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace RetainerPriceAdjuster.Windows;

/// <summary>
/// Small dialog shown while the engine waits for the user to approve a price
/// change that exceeds the max-drop limit.
///
/// Drawn with raw ImGui (not the Window class) so it can be centered on screen;
/// the Window system applies its own saved position and ignores centering.
/// </summary>
public sealed class ConfirmWindow
{
    private readonly Plugin _plugin;

    public ConfirmWindow(Plugin plugin)
    {
        _plugin = plugin;
    }

    public void Draw()
    {
        var engine = _plugin.Engine;
        if (!engine.PendingApproval)
            return;

        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(380, 0), ImGuiCond.FirstUseEver);
        ImGui.Begin("Approve price change###RetainerPriceAdjusterConfirm",
            ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize);

        ImGui.TextWrapped(
            $"{engine.PendingItemName}: {engine.PendingCurrentPrice:n0} -> {engine.PendingTargetPrice:n0} gil (lowest {engine.PendingLowestPrice:n0}).");
        ImGui.TextDisabled("This drop is larger than your max-drop limit. Approving applies it anyway.");
        ImGui.TextDisabled($"Auto-skips in {engine.ApprovalSecondsLeft:0}s if you don't respond.");
        ImGui.Spacing();

        if (ImGui.Button("Approve change", new Vector2(160, 0)))
            engine.ApprovePending();
        ImGui.SameLine();
        if (ImGui.Button("Skip item", new Vector2(120, 0)))
            engine.SkipPending();

        ImGui.End();
    }
}