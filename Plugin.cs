using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using RetainerPriceAdjuster.Engine;
using RetainerPriceAdjuster.Windows;

namespace RetainerPriceAdjuster;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IMarketBoard MarketBoard { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/rpa";

    public static Configuration Config { get; private set; } = null!;
    public static AutoRetainerYield AutoRetainer { get; private set; } = null!;
    public WindowSystem WindowSystem { get; }
    public AdjustWindow AdjustWindow { get; }
    public ConfirmWindow ConfirmWindow { get; }
    public DockWindow DockWindow { get; }
    public ListingCollector Listings { get; }
    public PriceRunEngine Engine { get; }

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        AutoRetainer = new AutoRetainerYield();

        Listings = new ListingCollector();
        Engine = new PriceRunEngine(Listings);
        if (Config.AutoRepeat)
            Engine.RestoreAutoRepeat(Config.AutoRepeatNextRunAt); // keep the schedule alive across reloads
        WindowSystem = new WindowSystem("RetainerPriceAdjuster");
        AdjustWindow = new AdjustWindow(this);
        ConfirmWindow = new ConfirmWindow(this);
        DockWindow = new DockWindow(this);
        WindowSystem.AddWindow(AdjustWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the Retainer Price Adjuster window.",
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.Draw += DrawDock;
        PluginInterface.UiBuilder.Draw += DrawConfirm;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleUi;

        Framework.Update += Engine.Tick;
        Framework.Update += Engine.TickAuto;

        Log.Information("Loaded. Open your retainer list, then use /rpa and press \"Adjust all prices\".");
    }

    /// <summary>Draws the dock bar after the window system so it sits on top.</summary>
    private void DrawDock() => DockWindow.Draw();

    /// <summary>Draws the centered approval dialog last so it sits above everything.</summary>
    private void DrawConfirm() => ConfirmWindow.Draw();

    private void OnCommand(string command, string args) => ToggleUi();

    private void ToggleUi() => AdjustWindow.IsOpen = !AdjustWindow.IsOpen;

    public void Dispose()
    {
        Framework.Update -= Engine.Tick;
        Framework.Update -= Engine.TickAuto;
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.Draw -= DrawDock;
        PluginInterface.UiBuilder.Draw -= DrawConfirm;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleUi;
        CommandManager.RemoveHandler(CommandName);
        WindowSystem.RemoveAllWindows();
        Engine.Dispose();
        Listings.Dispose();
        AdjustWindow.Dispose();
    }
}