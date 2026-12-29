using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace RetainerPriceAdjuster.Engine;

/// <summary>
/// Thin helpers for poking at the game's Atk (aery) UI addons from the framework thread.
/// </summary>
public static unsafe class Atk
{
    /// <summary>Returns the raw addon pointer, or null if the addon does not exist.</summary>
    public static AtkUnitBase* Get(string name)
    {
        var ptr = Plugin.GameGui.GetAddonByName(name);
        if (ptr.IsNull)
            return null;

        // AtkUnitBasePtr is a safe wrapper; Address holds the raw pointer.
        return (AtkUnitBase*)ptr.Address;
    }

    /// <summary>Returns true if the addon exists and is currently open and finished loading.</summary>
    public static bool IsOpenReady(string name, out AtkUnitBase* addon)
    {
        addon = Get(name);
        return addon != null && addon->IsReady && addon->IsVisible;
    }

    /// <summary>
    /// Fires an addon callback (the same thing a click on the corresponding UI element does).
    /// The third argument must be true: it tells the game to run its normal post-callback
    /// state update (the part that closes menus etc.). Leaving it false left lingering
    /// SelectString menus and confused addon state between retainers.
    /// </summary>
    public static void Fire(AtkUnitBase* addon, params AtkValue[] values)
    {
        if (addon == null)
            return;

        fixed (AtkValue* ptr = values)
            addon->FireCallback((uint)values.Length, ptr, true);
    }

    public static void FireInt(AtkUnitBase* addon, int value) =>
        Fire(addon, new AtkValue { Type = AtkValueType.Int, Int = value });

    /// <summary>Collects all text-node strings from an addon, used to read context menu entries.</summary>
    public static List<string> GetTexts(AtkUnitBase* addon)
    {
        var texts = new List<string>();
        if (addon == null)
            return texts;

        var uld = &addon->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
            CollectTexts(uld->NodeList[i], texts, 3);

        return texts;
    }

    /// <summary>
    /// Walks a node subtree collecting text-node labels. Component nodes (node type 10xx) keep
    /// their inner nodes — including context menu entry labels — in the component's own UldManager,
    /// which is not part of the addon's flat node list.
    /// </summary>
    private static void CollectTexts(AtkResNode* node, List<string> texts, int depth)
    {
        if (node == null || depth < 0)
            return;

        if (node->Type == NodeType.Text)
        {
            var text = ((AtkTextNode*)node)->NodeText.ToString();
            if (!string.IsNullOrWhiteSpace(text))
                texts.Add(text.Trim());
            return;
        }

        var type = (int)node->Type;
        if (type >= 1001 && type <= 1027)
        {
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null)
                return;

            var uld = &component->UldManager;
            for (var i = 0; i < uld->NodeListCount; i++)
                CollectTexts(uld->NodeList[i], texts, depth - 1);
        }
    }

    /// <summary>
    /// Diagnostic dump of an addon's node list (and component inner ULDs): index, raw node type
    /// and (for text nodes) the text. Used to figure out why menu labels are not being read.
    /// </summary>
    public static List<string> DumpNodes(AtkUnitBase* addon, int max = 24)
    {
        var lines = new List<string>();
        if (addon == null)
        {
            lines.Add("addon=null");
            return lines;
        }

        var uld = &addon->UldManager;
        lines.Add($"nodes={uld->NodeListCount}");
        for (var i = 0; i < uld->NodeListCount && i < max; i++)
            DumpNode(uld->NodeList[i], lines, i, 2);

        return lines;
    }

    private static void DumpNode(AtkResNode* node, List<string> lines, int index, int depth)
    {
        if (node == null || depth < 0)
            return;

        var line = $"{index}:{(int)node->Type}";
        if (node->Type == NodeType.Text)
            line += $"='{((AtkTextNode*)node)->NodeText.ToString()}'";

        lines.Add(line);

        var type = (int)node->Type;
        if (type < 1001 || type > 1027)
            return;

        var component = ((AtkComponentNode*)node)->Component;
        if (component == null)
            return;

        var uld = &component->UldManager;
        lines.Add($"  comp#{index} ctype={component->GetComponentType()} nodes={uld->NodeListCount}");
        for (var i = 0; i < uld->NodeListCount && i < 16; i++)
            DumpNode(uld->NodeList[i], lines, i, depth - 1);
    }

    /// <summary>Short visibility report for a set of addon names, for transition diagnostics.</summary>
    public static string Visibility(params string[] names)
    {
        var parts = new List<string>();
        foreach (var name in names)
        {
            var addon = Get(name);
            parts.Add($"{name}={(addon == null ? "absent" : (addon->IsVisible ? "open" : "hidden"))}");
        }

        return string.Join(", ", parts);
    }
}