using System;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Mixtape;

/// <summary>
/// Saved playlists for an estate's orchestrion.
///
/// Playlists are made and kept here. Apply fills the game's own Playlist Editor with
/// one, while you have that editor open; saving it is left to you.
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/mixtape";
    private const string ShortCommand = "/mix";
    private const string EditorName = "OrchestrionPlayListEdit";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;

    public Configuration Config { get; }

    internal Tracks Tracks { get; } = new();
    internal Applier Applier { get; }

    private readonly WindowSystem windows = new("Mixtape");
    private readonly MainWindow main;

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        DateOlderPlaylists();

        Tracks.Load(DataManager, Log);
        Applier = new Applier(GameGui, Log, AddonLifecycle, Tracks);

        main = new MainWindow(this);
        windows.AddWindow(main);

        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi += Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += Toggle;
        Framework.Update += OnUpdate;
        AddonLifecycle.RegisterListener(AddonEvent.PostSetup, EditorName, OnEditorOpened);
        AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, EditorName, OnEditorClosed);

        Register(Command, "Open Mixtape.");
        Register(ShortCommand, "Same as /mixtape.");
    }

    public void Dispose()
    {
        Framework.Update -= OnUpdate;
        AddonLifecycle.UnregisterListener(OnEditorOpened);
        AddonLifecycle.UnregisterListener(OnEditorClosed);
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= Toggle;

        Commands.RemoveHandler(Command);
        Commands.RemoveHandler(ShortCommand);

        Applier.Dispose();
        windows.RemoveAllWindows();
    }

    /// <summary>
    /// Playlists saved before their date was kept get one now, a second apart in the
    /// order they were saved in, so sorting by date leaves them as they were.
    /// </summary>
    private void DateOlderPlaylists()
    {
        var stamp = DateTime.UtcNow.AddSeconds(-Config.Playlists.Count);
        var changed = false;

        foreach (var list in Config.Playlists)
        {
            if (list.CreatedUtc == null)
            {
                list.CreatedUtc = stamp;
                changed = true;
            }

            stamp = stamp.AddSeconds(1);
        }

        if (changed) Config.Save(PluginInterface);
    }

    private void Register(string name, string help)
    {
        if (Commands.AddHandler(name, new CommandInfo(OnCommand) { HelpMessage = help }))
            return;

        ChatGui.Print($"[Mixtape] {name} was already taken by another plugin. The other spelling still works.");
    }

    public void Toggle() => main.IsOpen = !main.IsOpen;

    /// <summary>The game's Playlist Editor has just opened: bring Mixtape up beside it.</summary>
    private void OnEditorOpened(AddonEvent type, AddonArgs args) => main.OpenBeside();

    /// <summary>The Playlist Editor is closing: Mixtape goes with it, if the editor opened it.</summary>
    private void OnEditorClosed(AddonEvent type, AddonArgs args) => main.EditorClosed();

    private void OnUpdate(IFramework _) => Applier.Tick();

    private void OnCommand(string command, string args) => Toggle();
}
