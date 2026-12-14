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
    private static readonly Vector4 Hint = new(0.45f, 0.78f, 1.00f, 1f);
    private static readonly Vector4 Gold = new(1.00f, 0.82f, 0.30f, 1f);
    private static readonly Vector4 Dim = new(0.45f, 0.45f, 0.45f, 1f);

    /// <summary>Stands in the category list for "the rolls marked as favorites".</summary>
    private const uint FavoritesId = uint.MaxValue;

    /// <summary>Stands in the category list for "every roll, whatever its category".</summary>
    private const uint AllId = uint.MaxValue - 1;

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

    // The release picked in "By expansion released": -1 for all of them.
    private int expansion = -1;

    // Counts changes to the favorites, so the song list knows to rebuild.
    private int favoritesRev;

    // The library list and the text of each row, rebuilt only when what they depend on changes.
    private List<Track> shown = new();
    private readonly List<string> shownLabels = new();
    private (uint Category, int Expansion, string Search, bool OwnedOnly, int Owned, int Favorites) shownKey;
    private bool shownBuilt;

    // The playlists in the order shown, re-sorted only after something is saved.
    private List<Playlist> view = new();
    private int viewRev = -1;
    private PlaylistSort viewSort;
    private int saveRev;

    private static readonly PlaylistSort[] SortOptions =
        { PlaylistSort.Alphabetical, PlaylistSort.DateCreated, PlaylistSort.Custom };

    // A five-pointed star one unit across its points, going round from the top:
    // point, notch, point, notch...
    private static readonly Vector2[] StarShape = BuildStar();
    private DateTime ownedCheckedUtc = DateTime.MinValue;
    private readonly HashSet<uint> owned = new();

    // Set when the game's Playlist Editor opens: the window is to be put beside it.
    private int besideFrames;
    private bool placed;

    // True when the editor opened this window, so the editor closing may close it.
    private bool openedBeside;

    // A drag changes the order many times over; it is written once, when the mouse lets go.
    private bool reorderDirty;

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

    private Playlist? Selected
    {
        get
        {
            foreach (var p in Cfg.Playlists)
                if (p.Id == selectedId) return p;

            return null;
        }
    }

    private static Vector2[] BuildStar()
    {
        var shape = new Vector2[10];
        for (var k = 0; k < 10; k++)
        {
            var angle = (-MathF.PI / 2f) + (k * MathF.PI / 5f);
            var reach = k % 2 == 0 ? 1f : 0.42f;
            shape[k] = new Vector2(MathF.Cos(angle) * reach, MathF.Sin(angle) * reach);
        }

        return shape;
    }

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

    public override void OnClose()
    {
        openedBeside = false;
        FlushOrder();
    }

    private void FlushOrder()
    {
        if (!reorderDirty) return;
        reorderDirty = false;
        Save();
    }

    /// <summary>
    /// For the row just drawn: -1 or +1 while it is held and the mouse has left it past
    /// its top or bottom edge, otherwise 0. The row then swaps with its neighbour.
    /// </summary>
    private static int DragStep()
    {
        if (!ImGui.IsItemActive() || ImGui.IsItemHovered()) return 0;

        var y = ImGui.GetMousePos().Y;
        if (y < ImGui.GetItemRectMin().Y) return -1;
        if (y > ImGui.GetItemRectMax().Y) return 1;
        return 0;
    }

    /// <summary>
    /// A star the height of a line of text, drawn by hand so it does not depend on the
    /// font having one. Filled gold when on; an outline when off, gold under the mouse.
    /// </summary>
    private static bool StarButton(string id, bool on)
    {
        var size = ImGui.GetTextLineHeight();
        var min = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, new Vector2(size, size));
        // Scrolled out of view: nothing to draw.
        if (!ImGui.IsItemVisible()) return clicked;

        var hovered = ImGui.IsItemHovered();

        var centre = min + new Vector2(size * 0.5f, size * 0.54f);

        Span<Vector2> at = stackalloc Vector2[10];
        for (var k = 0; k < 10; k++) at[k] = centre + (StarShape[k] * (size * 0.5f));

        var draw = ImGui.GetWindowDrawList();

        if (on)
        {
            var gold = ImGui.GetColorU32(Gold);

            // The five points, then the five-sided middle they sit on.
            for (var k = 0; k < 10; k += 2)
                draw.AddTriangleFilled(at[k], at[(k + 1) % 10], at[(k + 9) % 10], gold);

            draw.AddTriangleFilled(at[1], at[3], at[5], gold);
            draw.AddTriangleFilled(at[1], at[5], at[7], gold);
            draw.AddTriangleFilled(at[1], at[7], at[9], gold);
        }
        else
        {
            var line = ImGui.GetColorU32(hovered ? Gold : Dim);
            for (var k = 0; k < 10; k++)
                draw.AddLine(at[k], at[(k + 1) % 10], line, 1.2f);
        }

        return clicked;
    }

    private static string SortName(PlaylistSort sort) => sort switch
    {
        PlaylistSort.Alphabetical => "Alphabetical",
        PlaylistSort.DateCreated => "Date Created",
        _ => "Custom",
    };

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

    private void Save()
    {
        saveRev++;
        Cfg.Save(Plugin.PluginInterface);
    }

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

        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) FlushOrder();
    }

    // ---------- playlists ----------

    private void DrawPlaylists()
    {
        ImGui.TextUnformatted("Playlists");

        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##mixsort", $"Sort by: {SortName(Cfg.Sort)}"))
        {
            foreach (var option in SortOptions)
            {
                if (!ImGui.Selectable(SortName(option), option == Cfg.Sort)) continue;

                Cfg.Sort = option;
                Save();
            }

            ImGui.EndCombo();
        }

        ImGui.Separator();

        var custom = Cfg.Sort == PlaylistSort.Custom;

        if (viewRev != saveRev || viewSort != Cfg.Sort)
        {
            viewRev = saveRev;
            viewSort = Cfg.Sort;
            view = Cfg.Sort switch
            {
                PlaylistSort.Alphabetical => Cfg.Playlists
                    .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
                PlaylistSort.DateCreated => Cfg.Playlists
                    .OrderByDescending(p => p.CreatedUtc ?? DateTime.MinValue).ToList(),
                _ => Cfg.Playlists,
            };
        }

        var swap = (From: -1, To: -1);

        for (var i = 0; i < view.Count; i++)
        {
            var list = view[i];
            var title = string.IsNullOrWhiteSpace(list.Name) ? "Unnamed playlist" : list.Name;

            if (ImGui.Selectable($"{title}###mixlist{list.Id}", list.Id == selectedId))
            {
                selectedId = list.Id;
                deleteId = string.Empty;
            }

            if (!custom) continue;

            var by = DragStep();
            if (by != 0 && i + by >= 0 && i + by < view.Count) swap = (i, i + by);
        }

        if (swap.From >= 0)
        {
            (Cfg.Playlists[swap.From], Cfg.Playlists[swap.To]) = (Cfg.Playlists[swap.To], Cfg.Playlists[swap.From]);
            reorderDirty = true;
        }

        if (custom && Cfg.Playlists.Count > 1) ImGui.TextColored(Hint, "Drag to reorder.");

        ImGui.Spacing();

        if (ImGui.Button("New playlist"))
        {
            var made = new Playlist { Name = $"Playlist {Cfg.Playlists.Count + 1}", CreatedUtc = DateTime.UtcNow };
            Cfg.Playlists.Add(made);
            selectedId = made.Id;
            Save();
        }

        if (ImGui.Button("Randomize")) MakeRandom();

        if (ImGui.IsItemHovered())
        {
            var picked = CategoryName();
            ImGui.SetTooltip($"Makes a new playlist of up to {MaxTracks} random songs you own,\n" +
                             $"drawn from what the two lists on the right are set to ({RandomSource(picked)}).");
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
            var made = new Playlist
            {
                Name = $"Orchestrion playlist {Cfg.Playlists.Count + 1}",
                Tracks = rolls,
                CreatedUtc = DateTime.UtcNow,
            };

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

    /// <summary>The name of the category picked on the right. Empty when it is not one the game has.</summary>
    private string CategoryName()
    {
        if (category == FavoritesId) return "Favorites";
        if (category == AllId) return "All";

        foreach (var (id, name) in plugin.Tracks.Categories)
            if (id == category) return name;

        return string.Empty;
    }

    /// <summary>What Randomize is drawing from, in words: "Stormblood Trials", "Favorites", "mix".</summary>
    private string RandomSource(string picked)
    {
        var release = expansion < 0 ? string.Empty : Tracks.ExpansionName(expansion);
        var kind = category == AllId ? string.Empty : picked;

        return release.Length > 0 && kind.Length > 0 ? $"{release} {kind}"
            : release.Length > 0 ? release
            : kind.Length > 0 ? kind
            : "mix";
    }

    /// <summary>Whether a roll passes both lists on the right: the category and the release.</summary>
    private bool InCategory(Track t) =>
        (expansion < 0 || t.Expansion == expansion)
        && (category == AllId
            || (category == FavoritesId ? Cfg.Favorites.Contains(t.Id) : t.CategoryId == category));

    /// <summary>A new playlist of random rolls this character owns, from the category picked on the right.</summary>
    private void MakeRandom()
    {
        var pool = plugin.Tracks.All
            .Where(t => InCategory(t) && IsOwned(t.Id))
            .Select(t => t.Id)
            .ToList();

        // Shuffle only as far as the playlist is long.
        var take = Math.Min(MaxTracks, pool.Count);
        for (var i = 0; i < take; i++)
        {
            var j = Random.Shared.Next(i, pool.Count);
            (pool[i], pool[j]) = (pool[j], pool[i]);
        }

        var picked = CategoryName();
        var made = new Playlist
        {
            Name = $"Random {RandomSource(picked)}",
            Tracks = pool.Take(take).ToList(),
            CreatedUtc = DateTime.UtcNow,
        };

        Cfg.Playlists.Add(made);
        selectedId = made.Id;
        deleteId = string.Empty;
        Save();

        importNoteId = made.Id;
        importNote = take > 0 ? string.Empty
            : category == FavoritesId && expansion < 0
                ? "You have no favorites that this character owns yet, so the playlist is empty."
            : "You do not own any rolls matching the two lists on the right, so the playlist is empty.";
    }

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

    /// <summary>Takes a pasted share code and adds the playlist it holds.</summary>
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
                    CreatedUtc = DateTime.UtcNow,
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

            if (ImGui.SmallButton($"X###mixrm{i}")) remove = i;

            ImGui.SameLine();

            // A row you can pick up: drag it past a neighbour to move it.
            var missing = track != null && !IsOwned(track.Id);
            var rollName = track?.Name ?? $"Roll {list.Tracks[i]}";
            var label = missing ? $"{i + 1}. {rollName}  (not owned)" : $"{i + 1}. {rollName}";

            // Grey for a roll not owned, gold for a favorite, as in the song list.
            var tinted = missing || Cfg.Favorites.Contains(list.Tracks[i]);

            if (tinted) ImGui.PushStyleColor(ImGuiCol.Text, missing ? Muted : Gold);
            ImGui.Selectable($"{label}###mixtrk{list.Tracks[i]}");
            if (tinted) ImGui.PopStyleColor();

            var by = DragStep();
            if (by != 0 && i + by >= 0 && i + by < list.Tracks.Count)
                move = (i, i + by);
            else if (missing && ImGui.IsItemHovered())
                ImGui.SetTooltip("This character does not have this roll, so the orchestrion cannot play it.");
        }

        if (move.From >= 0)
        {
            (list.Tracks[move.From], list.Tracks[move.To]) = (list.Tracks[move.To], list.Tracks[move.From]);
            reorderDirty = true;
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

            if (list.Tracks.Count > 1) ImGui.TextColored(Hint, "Drag to reorder.");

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
                    CreatedUtc = DateTime.UtcNow,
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

            owned.Clear();
            foreach (var t in plugin.Tracks.All)
                if (Tracks.Owned(t.Id)) owned.Add(t.Id);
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

        // Before a category is picked, or if the game drops one: start on the first.
        if (CategoryName().Length == 0) category = categories[0].Id;

        // Two lists and the search box. With room, all three share a line. Without, the
        // lists share one line (or take one each) and the search box gets its own, so the
        // word "Search" always shows.
        var scale = ImGuiHelpers.GlobalScale;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var room = ImGui.GetContentRegionAvail().X;
        var oneLine = room >= 520f * scale;
        var half = (room - gap) / 2f;
        var stacked = !oneLine && half < 100f * scale;

        ImGui.SetNextItemWidth(oneLine ? 150f * scale : stacked ? -1 : half);
        if (ImGui.BeginCombo("##mixcategory", CategoryName()))
        {
            if (ImGui.Selectable("All", category == AllId)) category = AllId;
            if (ImGui.Selectable("Favorites", category == FavoritesId)) category = FavoritesId;

            foreach (var (id, name) in categories)
                if (ImGui.Selectable(name, id == category)) category = id;

            ImGui.EndCombo();
        }

        if (!stacked) ImGui.SameLine();
        ImGui.SetNextItemWidth(oneLine ? 190f * scale : -1);
        if (ImGui.BeginCombo("##mixexpansion", expansion < 0 ? "By expansion released" : Tracks.ExpansionName(expansion)))
        {
            if (ImGui.Selectable("All", expansion < 0)) expansion = -1;

            foreach (var e in plugin.Tracks.Releases)
                if (ImGui.Selectable(Tracks.ExpansionName(e), e == expansion)) expansion = e;

            ImGui.EndCombo();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("By expansion released: narrows the list beside it to rolls added\n" +
                             "during that expansion. The orchestrion arrived in Heavensward, so\n" +
                             "songs from A Realm Reborn are listed there.");

        if (oneLine) ImGui.SameLine();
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
        var key = (category, expansion, search, Cfg.OwnedOnly, owned.Count, favoritesRev);

        if (!shownBuilt || key != shownKey)
        {
            shownBuilt = true;
            shownKey = key;
            var needle = search.Trim();

            shown = plugin.Tracks.All
                .Where(t => searching
                    ? t.Name.Contains(needle, StringComparison.CurrentCultureIgnoreCase)
                    : InCategory(t))
                .Where(t => !Cfg.OwnedOnly || owned.Contains(t.Id))
                .ToList();

            // Each row's text is made here once, not again on every frame.
            var withCategory = searching || category == FavoritesId || category == AllId;

            shownLabels.Clear();
            foreach (var t in shown)
                shownLabels.Add(withCategory ? $"{t.Number}  {t.Name}  ({t.Category})" : $"{t.Number}  {t.Name}");
        }

        if (shown.Count == 0)
        {
            ImGui.TextColored(Muted, searching ? "No roll by that name."
                : category == FavoritesId ? "No favorites here yet. Press the star beside a song to add it."
                : "Nothing here.");
            return;
        }

        var full = list != null && list.Tracks.Count >= MaxTracks;

        if (!ImGui.BeginChild("##mixrolls")) { ImGui.EndChild(); return; }

        for (var i = 0; i < shown.Count; i++)
        {
            var t = shown[i];
            var has = owned.Contains(t.Id);
            var on = list != null && list.Tracks.Contains(t.Id);

            // A filled gold star when it is a favorite; press to change that.
            var favorite = Cfg.Favorites.Contains(t.Id);

            // The roll's number tells this row's star and name apart from every other row's.
            ImGui.PushID((int)t.Id);
            var toggled = StarButton("##fav", favorite);

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(favorite ? "A favorite. Press to take it off the Favorites list."
                                          : "Press to add this song to your Favorites list.");

            if (toggled)
            {
                if (!Cfg.Favorites.Remove(t.Id)) Cfg.Favorites.Add(t.Id);
                favoritesRev++;
                Save();
            }

            ImGui.SameLine();

            var tinted = !has || favorite;

            if (tinted) ImGui.PushStyleColor(ImGuiCol.Text, has ? Gold : Muted);
            var clicked = ImGui.Selectable(shownLabels[i], on);
            if (tinted) ImGui.PopStyleColor();
            ImGui.PopID();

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
