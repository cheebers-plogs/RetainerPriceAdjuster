using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using RetainerPriceAdjuster.Engine;

namespace RetainerPriceAdjuster.Windows;

/// <summary>
/// Borderless quick-button bar pinned to the top-right corner of the retainer
/// list, so runs can be started (and options opened) without typing a command.
///
/// Drawn with raw ImGui (not the Window class) because the Window system applies
/// its own saved position after Begin, which would ignore our anchor.
/// </summary>
public sealed class DockWindow
{
    private const float Width = 220;

    private readonly Plugin _plugin;

    public DockWindow(Plugin plugin)
    {
        _plugin = plugin;
    }

    private void DrawGearButton()
    {
        // The font atlas has no gear glyph, so draw a small gear with lines/circles.
        var size = new Vector2(28, 21);
        var pressed = ImGui.InvisibleButton("##rpa-options", size);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Options");

        var dl = ImGui.GetWindowDrawList();
        var c = ImGui.GetItemRectMin() + size * 0.5f;
        var col = ImGui.GetColorU32(ImGuiCol.Text);
        for (var i = 0; i < 8; i++)
        {
            var a = i * (Math.PI / 4.0);
            var d = new Vector2((float)Math.Cos(a), (float)Math.Sin(a));
            dl.AddLine(c + d * 6.0f, c + d * 9.0f, col, 3.0f);
        }

        dl.AddCircle(c, 6.0f, col, 20, 2.0f);
        dl.AddCircleFilled(c, 2.2f, col);

        if (pressed)
            _plugin.AdjustWindow.IsOpen = true;
    }

    public unsafe void Draw()
    {
        var engine = _plugin.Engine;
        if (!Plugin.Config.ShowDockButton || !Plugin.ClientState.IsLoggedIn)
            return;

        var list = Atk.Get("RetainerList");
        if (list == null || !list->IsVisible)
            return;

        // Sit just above the top-right corner of the retainer list. The dock is
        // two rows tall (~62px); a fixed estimate avoids relying on ImGui's
        // previous-frame size, which misreads before Begin.
        const float DockHeight = 62;
        var pos = new Vector2(list->X + list->GetScaledWidth(true) - Width - 4, list->Y - DockHeight - 2);
        if (pos.Y < 4)
            pos.Y = list->Y + 2;

        ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(Width, 0), ImGuiCond.Always);
        ImGui.Begin("RPA dock###RetainerPriceAdjusterDock",
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoScrollbar |
            ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse);

        if (engine.State == RunState.Running)
        {
            if (ImGui.Button("Stop", new Vector2(70, 0)))
                engine.Cancel();
            ImGui.SameLine();
            ImGui.TextDisabled("Running...");
            ImGui.SameLine();
            DrawGearButton();
        }
        else
        {
            if (ImGui.Button("Adjust all prices", new Vector2(140, 0)))
                engine.Start();
            ImGui.SameLine();
            DrawGearButton();
        }

        var autoRepeat = Plugin.Config.AutoRepeat;
        if (ImGui.Checkbox("Auto-repeat", ref autoRepeat))
        {
            Plugin.Config.AutoRepeat = autoRepeat;
            Plugin.Config.Save();
            if (autoRepeat)
                engine.ArmAutoRepeat();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(
                $"Repeat the run every {Plugin.Config.AutoRepeatHours:0.##} hour(s) while the retainer list is open.\nInterval configurable in Options -> Advanced.");

        var countdown = engine.AutoRepeatCountdownText();
        if (countdown.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(countdown);
        }

        ImGui.End();
    }
}