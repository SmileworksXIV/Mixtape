using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;

namespace Mixtape;

public sealed class MainWindow : Window
{
    /// <summary>How many tracks the game's playlist holds.</summary>
    private const int MaxTracks = Applier.Slots;

    private static readonly Vector4 Muted = new(0.70f, 0.70f, 0.70f, 1f);
    private static readonly Vector4 Warn = new(0.99f, 0.80f, 0.35f, 1f);
    private static readonly Vector4 Good = new(0.55f, 0.90f, 0.55f, 1f);
    private static readonly Vector4 Bad = new(0.96f, 0.38f, 0.38f, 1f);

    private const string ImportPopup = "miximport";

    // The share code being pasted in, and what was wrong with the last one tried.
    private string importText = string.Empty;
    private string importError = string.Empty;
    private string importName = string.Empty;

    // Which playlist's code was just copied, and when, for the short note beside the button.
    private string copiedId = string.Empty;
    private DateTime copiedUtc = DateTime.MinValue;

    // Said once after an import, about rolls the code named that this game does not have.
    private string importNote = string.Empty;
    private string importNoteId = string.Empty;

    private const string ConfirmPopup = "mixconfirm";

    // What the confirmation shows, read when Apply is pressed.
    private List<string> replacing = new();

    private readonly Plugin plugin;

    private string selectedId = string.Empty;
    private string deleteId = string.Empty;

    // Which playlist was just renamed, and when, for the short note beside it.
    private string renamedId = string.Empty;
    private DateTime renamedUtc = DateTime.MinValue;
    private string search = string.Empty;
    private uint category;

    // The library list, rebuilt only when what it depends on changes.
    private List<Track> shown = new();
    private string shownKey = string.Empty;
    private DateTime ownedCheckedUtc = DateTime.MinValue;
    private readonly HashSet<uint> owned = new();

    // Set when the game's Playlist Editor opens: the window is to be put beside it.
    private int besideFrames;
    private bool placed;

    // True when the editor opened this window, so the editor closing may close it.
    private bool openedBeside;

    private Configuration Cfg => plugin.Config;

    public MainWindow(Plugin plugin)
        : base("Mixtape###MixtapeMain")
    {
        this.plugin = plugin;

        Size = new Vector2(860, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(700, 380),
            MaximumSize = new Vector2(1800, 1400),
        };
    }

    private Playlist? Selected => Cfg.Playlists.FirstOrDefault(p => p.Id == selectedId);

    /// <summary>Opens the window and puts it next to the game's Playlist Editor.</summary>
    public void OpenBeside()
    {
        if (!Cfg.OpenWithEditor) return;

        // A window you opened yourself is moved beside the editor but stays yours to close.
        if (!IsOpen) openedBeside = true;
        IsOpen = true;

        // The editor settles into its place over its first frames; read it after those.
        besideFrames = 3;
    }

    /// <summary>The game's Playlist Editor closed. Closes this window if the editor opened it.</summary>
    public void EditorClosed()
    {
        if (openedBeside) IsOpen = false;
        openedBeside = false;
    }

    public override void OnClose() => openedBeside = false;

    public override void PreDraw()
    {
        // The position is set for one frame only, so the window can be dragged afterwards.
        if (placed)
        {
            Position = null;
            placed = false;
        }

        if (besideFrames <= 0 || --besideFrames > 0) return;
        if (!plugin.Applier.EditorPlace(out var corner, out var width)) return;

        var gap = 8f * ImGuiHelpers.GlobalScale;
        var screen = ImGuiHelpers.MainViewport;
        var mine = 860f * ImGuiHelpers.GlobalScale;

        // To the editor's right when there is room, otherwise to its left.
        var x = corner.X + width + gap;
        if (x + mine > screen.Pos.X + screen.Size.X)
            x = MathF.Max(screen.Pos.X, corner.X - mine - gap);

        Position = new Vector2(x, corner.Y);
        PositionCondition = ImGuiCond.Always;
        placed = true;
    }

    private void Save() => Cfg.Save(Plugin.PluginInterface);

    public override void Draw()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var footer = ImGui.GetFrameHeightWithSpacing() + (6f * scale);

        if (ImGui.BeginChild("##mixlists", new Vector2(190f * scale, -footer)))
            DrawPlaylists();
        ImGui.EndChild();

        ImGui.SameLine();

        if (ImGui.BeginChild("##mixtracks", new Vector2(300f * scale, -footer)))
            DrawSelected();
        ImGui.EndChild();

        ImGui.SameLine();

        if (ImGui.BeginChild("##mixlibrary", new Vector2(0, -footer)))
            DrawLibrary();
        ImGui.EndChild();

        ImGui.Separator();
        DrawFooter();
    }

    // ---------- playlists ----------

    private void DrawPlaylists()
    {
        ImGui.TextUnformatted("Playlists");
        ImGui.Separator();

        foreach (var list in Cfg.Playlists)
        {
            var title = string.IsNullOrWhiteSpace(list.Name) ? "Unnamed playlist" : list.Name;
            if (ImGui.Selectable($"{title}###mixlist{list.Id}", list.Id == selectedId))
            {
                selectedId = list.Id;
                deleteId = string.Empty;
            }
        }

        ImGui.Spacing();

        if (ImGui.Button("New playlist"))
        {
            var made = new Playlist { Name = $"Playlist {Cfg.Playlists.Count + 1}" };
            Cfg.Playlists.Add(made);
            selectedId = made.Id;
            Save();
        }

        var editorOpen = plugin.Applier.EditorOpen();

        ImGui.BeginDisabled(!editorOpen);
        if (ImGui.Button("Copy from orchestrion"))
        {
            // Read on the press only. An empty editor makes an empty playlist.
            var slots = plugin.Applier.CurrentSlots();
            var rolls = new List<uint>();
            foreach (var (name, label) in slots)
            {
                var track = Match(name, label);
                if (track != null) rolls.Add(track.Id);
            }

            var missed = slots.Count - rolls.Count;
            var made = new Playlist { Name = $"Orchestrion playlist {Cfg.Playlists.Count + 1}", Tracks = rolls };

            Cfg.Playlists.Add(made);
            selectedId = made.Id;
            deleteId = string.Empty;
            Save();

            importNoteId = made.Id;
            importNote = missed == 0 ? string.Empty
                : missed == 1 ? "1 song in the editor could not be matched to a roll and was left out."
                : $"{missed} songs in the editor could not be matched to a roll and were left out.";
        }
        ImGui.EndDisabled();

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(editorOpen
                ? "Saves the songs in the game's Playlist Editor as a new playlist here."
                : "Open the orchestrion's Playlist Editor in game first.");

        if (ImGui.Button("Import from code"))
        {
            importText = string.Empty;
            importError = string.Empty;
            importName = string.Empty;
            ImGui.OpenPopup(ImportPopup);
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Add a playlist someone shared with you as a code.");

        DrawImport();
    }

    /// <summary>Takes a pasted share code and adds the playlist it holds.</summary>
    /// <summary>
    /// The roll one slot of the game's editor shows. The editor gives a name and a label
    /// such as "Raids I(005)" with full-width brackets; the label settles two rolls that
    /// share a name.
    /// </summary>
    private Track? Match(string name, string label)
    {
        var same = plugin.Tracks.All.Where(t => t.Name == name).ToList();
        if (same.Count <= 1) return same.FirstOrDefault();

        var bracket = label.IndexOf('\uFF08');
        var category = (bracket >= 0 ? label[..bracket] : label).Trim();

        var inCategory = same.Where(t => t.Category == category).ToList();
        if (inCategory.Count == 0) return same[0];

        return inCategory.FirstOrDefault(t => t.Number != "-" && label.Contains(t.Number)) ?? inCategory[0];
    }

    private void DrawImport()
    {
        if (!ImGui.BeginPopup(ImportPopup)) return;

        ImGui.TextUnformatted("Paste a share code");
        ImGui.SetNextItemWidth(420f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##mixcode", "MIX...", ref importText, 400);

        // Once the code reads cleanly, its own name is offered as the hint.
        var codeName = string.Empty;
        var readable = importText.Length > 0 && ShareCode.TryRead(importText, out codeName, out _, out _);
        var offered = readable && codeName.Length > 0;

        ImGui.TextUnformatted("Playlist name");
        ImGui.SetNextItemWidth(420f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##miximportname", offered ? codeName : "Name this playlist...",
                                ref importName, ShareCode.MaxName);
        if (offered && importName.Trim().Length == 0)
            ImGui.TextColored(Muted, "Leave this empty to keep the name from the code.");

        if (importError.Length > 0) ImGui.TextColored(Warn, importError);

        if (ImGui.Button("Import"))
        {
            if (ShareCode.TryRead(importText, out var name, out var rolls, out var error))
            {
                // Only rolls this game has are kept; a code can name anything.
                var known = rolls.Where(id => plugin.Tracks.Find(id) != null).Take(MaxTracks).ToList();
                var unknown = rolls.Count - known.Count;

                var made = new Playlist
                {
                    Name = importName.Trim().Length > 0 ? importName.Trim()
                         : name.Length > 0 ? name
                         : $"Shared playlist {Cfg.Playlists.Count + 1}",
                    Tracks = known,
                };

                Cfg.Playlists.Add(made);
                selectedId = made.Id;
                deleteId = string.Empty;
                Save();

                importNoteId = made.Id;
                importNote = unknown == 0 ? string.Empty
                    : unknown == 1 ? "1 song in this code is not in your version of the game and was left out."
                    : $"{unknown} songs in this code are not in your version of the game and were left out.";

                ImGui.CloseCurrentPopup();
            }
            else
            {
                importError = error;
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();

        ImGui.EndPopup();
    }

    // ---------- the selected playlist ----------

    private void DrawSelected()
    {
        var list = Selected;

        if (list == null)
        {
            ImGui.TextColored(Muted, Cfg.Playlists.Count == 0
                ? "Press \"New playlist\" to start one."
                : "Pick a playlist on the left.");
            return;
        }

        var name = list.Name;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##mixname", "Name this playlist...", ref name, 60))
            list.Name = name;

        // Written when you finish typing, not on every key.
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            Save();
            renamedId = list.Id;
            renamedUtc = DateTime.UtcNow;
        }

        ImGui.TextColored(Muted, $"{list.Tracks.Count}/{MaxTracks} tracks");

        if (renamedId == list.Id && (DateTime.UtcNow - renamedUtc).TotalSeconds < 4)
        {
            ImGui.SameLine();
            ImGui.TextColored(Good, "Rename recorded");
        }
        ImGui.Separator();

        var move = (From: -1, To: -1);
        var remove = -1;

        for (var i = 0; i < list.Tracks.Count; i++)
        {
            var track = plugin.Tracks.Find(list.Tracks[i]);

            ImGui.BeginDisabled(i == 0);
            if (ImGui.SmallButton($"Up###mixup{i}")) move = (i, i - 1);
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(i == list.Tracks.Count - 1);
            if (ImGui.SmallButton($"Down###mixdown{i}")) move = (i, i + 1);
            ImGui.EndDisabled();

            ImGui.SameLine();
            if (ImGui.SmallButton($"X###mixrm{i}")) remove = i;

            ImGui.SameLine();
            ImGui.TextUnformatted($"{i + 1}. {track?.Name ?? $"Roll {list.Tracks[i]}"}");

            if (track != null && !IsOwned(track.Id))
            {
                ImGui.SameLine();
                ImGui.TextColored(Warn, "(not owned)");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("This character does not have this roll, so the orchestrion cannot play it.");
            }
        }

        if (move.From >= 0)
        {
            (list.Tracks[move.From], list.Tracks[move.To]) = (list.Tracks[move.To], list.Tracks[move.From]);
            Save();
        }

        if (remove >= 0)
        {
            list.Tracks.RemoveAt(remove);
            Save();
        }

        if (list.Tracks.Count == 0)
            ImGui.TextColored(Muted, "Click a track on the right to add it.");

        // Rolls on the playlist that this character does not have, each said plainly.
        foreach (var id in list.Tracks)
        {
            var track = plugin.Tracks.Find(id);
            if (track == null || IsOwned(id)) continue;

            ImGui.PushStyleColor(ImGuiCol.Text, Bad);
            ImGui.TextWrapped($"{track.Name} was not included as you do not currently own that orchestrion roll.");
            ImGui.PopStyleColor();
        }

        if (importNoteId == list.Id && importNote.Length > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Bad);
            ImGui.TextWrapped(importNote);
            ImGui.PopStyleColor();
        }

        if (list.Tracks.Count > 0)
        {
            ImGui.Spacing();

            if (ImGui.Button("Copy share code"))
            {
                ImGui.SetClipboardText(ShareCode.Make(list.Name, list.Tracks));
                copiedId = list.Id;
                copiedUtc = DateTime.UtcNow;
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Copies a short code for this playlist. Anyone with Mixtape can import it.\n" +
                                 "The code holds the playlist's name and songs, and nothing about you.");

            if (copiedId == list.Id && (DateTime.UtcNow - copiedUtc).TotalSeconds < 4)
            {
                ImGui.SameLine();
                ImGui.TextColored(Good, "Code copied");
            }
        }

        ImGui.Spacing();
        ImGui.Separator();

        // Two presses: a playlist is built by hand and there is no getting it back.
        if (deleteId == list.Id)
        {
            if (ImGui.Button("Confirm delete"))
            {
                Cfg.Playlists.Remove(list);
                selectedId = string.Empty;
                deleteId = string.Empty;
                Save();
            }

            ImGui.SameLine();
            if (ImGui.Button("Keep")) deleteId = string.Empty;
        }
        else
        {
            if (ImGui.Button("Duplicate"))
            {
                var title = (string.IsNullOrWhiteSpace(list.Name) ? "Unnamed playlist" : list.Name.Trim()) + " copy";
                var copy = new Playlist
                {
                    Name = title.Length > ShareCode.MaxName ? title[..ShareCode.MaxName] : title,
                    Tracks = new List<uint>(list.Tracks),
                };

                // Straight after the one it was made from.
                Cfg.Playlists.Insert(Cfg.Playlists.IndexOf(list) + 1, copy);
                selectedId = copy.Id;
                Save();
            }

            ImGui.SameLine();
            if (ImGui.Button("Delete playlist")) deleteId = list.Id;
        }
    }

    // ---------- library ----------

    /// <summary>
    /// Which rolls the character has. Asked of the game every few seconds rather than
    /// every frame for every row.
    /// </summary>
    private bool IsOwned(uint id)
    {
        var now = DateTime.UtcNow;

        if ((now - ownedCheckedUtc).TotalSeconds > 5)
        {
            ownedCheckedUtc = now;

            var before = owned.Count;
            owned.Clear();
            foreach (var t in plugin.Tracks.All)
                if (Tracks.Owned(t.Id)) owned.Add(t.Id);

            if (owned.Count != before) shownKey = string.Empty;
        }

        return owned.Contains(id);
    }

    private void DrawLibrary()
    {
        var list = Selected;
        var categories = plugin.Tracks.Categories;

        if (categories.Count == 0)
        {
            ImGui.TextColored(Warn, "The orchestrion roll list could not be read from the game.");
            return;
        }

        if (categories.All(c => c.Id != category)) category = categories[0].Id;

        var current = categories.First(c => c.Id == category).Name;

        ImGui.SetNextItemWidth(170f * ImGuiHelpers.GlobalScale);
        if (ImGui.BeginCombo("##mixcategory", current))
        {
            foreach (var (id, name) in categories)
                if (ImGui.Selectable(name, id == category)) category = id;

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##mixsearch", "Search every category...", ref search, 80);

        var ownedOnly = Cfg.OwnedOnly;
        if (ImGui.Checkbox("Only display rolls obtained", ref ownedOnly))
        {
            Cfg.OwnedOnly = ownedOnly;
            Save();
        }

        ImGui.Separator();

        // Refresh what is owned before the list is worked out from it.
        IsOwned(0);

        var searching = !string.IsNullOrWhiteSpace(search);
        var key = $"{category}|{search}|{Cfg.OwnedOnly}|{owned.Count}";

        if (key != shownKey)
        {
            shownKey = key;
            var needle = search.Trim();

            shown = plugin.Tracks.All
                .Where(t => searching
                    ? t.Name.Contains(needle, StringComparison.CurrentCultureIgnoreCase)
                    : t.CategoryId == category)
                .Where(t => !Cfg.OwnedOnly || owned.Contains(t.Id))
                .ToList();
        }

        if (shown.Count == 0)
        {
            ImGui.TextColored(Muted, searching ? "No roll by that name." : "Nothing here.");
            return;
        }

        var full = list != null && list.Tracks.Count >= MaxTracks;

        if (!ImGui.BeginChild("##mixrolls")) { ImGui.EndChild(); return; }

        foreach (var t in shown)
        {
            var has = owned.Contains(t.Id);
            var on = list != null && list.Tracks.Contains(t.Id);
            var label = searching ? $"{t.Number}  {t.Name}  ({t.Category})" : $"{t.Number}  {t.Name}";

            if (!has) ImGui.PushStyleColor(ImGuiCol.Text, Muted);
            var clicked = ImGui.Selectable($"{label}###mixroll{t.Id}", on);
            if (!has) ImGui.PopStyleColor();

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(list == null ? "Pick or make a playlist first."
                    : on ? "On this playlist. Click to take it off."
                    : !has ? "This character does not have this roll."
                    : full ? $"The playlist is full ({MaxTracks})."
                    : "Click to add to the playlist.");
            }

            if (!clicked || list == null) continue;

            if (on) list.Tracks.Remove(t.Id);
            else if (has && !full) list.Tracks.Add(t.Id);
            else continue;

            Save();
        }

        ImGui.EndChild();
    }

    // ---------- footer ----------

    private void DrawFooter()
    {
        var applier = plugin.Applier;
        var list = Selected;
        var usable = 0;
        if (list != null)
            foreach (var id in list.Tracks)
                if (IsOwned(id)) usable++;
        var editorOpen = applier.EditorOpen();

        if (applier.Running)
        {
            if (ImGui.Button("Stop")) applier.Cancel();
        }
        else
        {
            ImGui.BeginDisabled(usable == 0 || !editorOpen);
            if (ImGui.Button("Apply to orchestrion"))
            {
                replacing = applier.CurrentSlots().Select(s => s.Name).ToList();
                ImGui.OpenPopup(ConfirmPopup);
            }
            ImGui.EndDisabled();

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                ImGui.SetTooltip(list == null ? "Pick a playlist on the left first."
                    : usable == 0 ? "This playlist has no rolls this character owns."
                    : !editorOpen ? "Open the orchestrion's Playlist Editor in game first."
                    : "Fills the game's Playlist Editor with this playlist.\n" +
                      "Nothing is saved until you press the editor's own save button.");
            }
        }

        DrawConfirm(list);

        ImGui.SameLine();

        var withEditor = Cfg.OpenWithEditor;
        if (ImGui.Checkbox("Open with the Playlist Editor", ref withEditor))
        {
            Cfg.OpenWithEditor = withEditor;
            Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Opens Mixtape beside the orchestrion's Playlist Editor,\n" +
                             "and closes it again when the editor closes.");

        if (applier.Status.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(applier.Failed ? Warn : applier.Running ? Muted : Good, applier.Status);
        }
    }

    /// <summary>Shows what is on the orchestrion now and what will take its place, and asks.</summary>
    private void DrawConfirm(Playlist? list)
    {
        if (!ImGui.BeginPopup(ConfirmPopup)) return;

        if (list == null)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextUnformatted("Replace the orchestrion's playlist?");
        ImGui.Separator();
        ImGui.TextUnformatted("On the orchestrion now:");

        if (replacing.Count == 0) ImGui.TextColored(Muted, "   (empty)");
        for (var i = 0; i < replacing.Count; i++)
            ImGui.TextColored(Muted, $"   {i + 1}. {replacing[i]}");

        ImGui.Spacing();
        ImGui.TextUnformatted($"Replace with \"{(string.IsNullOrWhiteSpace(list.Name) ? "Unnamed playlist" : list.Name)}\":");

        var n = 0;
        var skipped = 0;

        foreach (var id in list.Tracks)
        {
            var track = plugin.Tracks.Find(id);
            if (track == null || !IsOwned(id)) { skipped++; continue; }
            if (n >= MaxTracks) break;

            ImGui.TextUnformatted($"   {++n}. {track.Name}");
        }

        if (skipped > 0)
            ImGui.TextColored(Warn, $"   {skipped} left out: this character does not own them.");

        ImGui.Spacing();
        ImGui.TextColored(Muted, "This fills the editor only. Nothing changes on the estate until you\n" +
                                 "press the editor's save button and answer the game's question.");
        ImGui.Spacing();

        if (ImGui.Button("Replace"))
        {
            plugin.Applier.Start(list.Tracks
                .Select(id => plugin.Tracks.Find(id))
                .Where(t => t != null)
                .Select(t => t!));
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();

        ImGui.EndPopup();
    }
}
