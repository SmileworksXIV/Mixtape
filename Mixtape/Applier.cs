using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Mixtape;

/// <summary>
/// Puts a saved playlist into the game's Playlist Editor.
///
/// It works only while you have that editor open, which the game allows only where you
/// may edit the orchestrion. It does what your clicks do: opens the chooser for a slot,
/// tells the chooser which category tab was pressed, picks a track, clears a slot. It never presses
/// the editor's save button. Nothing changes on the estate until you press that yourself
/// and answer the game's own question.
/// </summary>
public sealed unsafe class Applier : IDisposable
{
    private const string EditorName = "OrchestrionPlayListEdit";
    private const string ChooserName = "OrchestrionPlayListSelect";

    /// <summary>How many slots the game's playlist has.</summary>
    public const int Slots = 8;

    // Where the editor keeps each slot's name and its filled flag, among the values the
    // game hands the window. Read off a recording of the editor.
    private const int NameBase = 14;
    private const int LabelBase = 22;
    private const int FilledBase = 30;

    // The requests the game's own windows send, read off the same recording.
    private const int OpenChooser = 27;
    private const int ClearSlot = 45;
    private const int ChooseTrack = 16;

    // The chooser only changes its list when it is told a category tab was pressed;
    // telling the game the tab number on its own does nothing. It has this many tabs:
    // eleven categories and a search.
    private const int TabCount = 12;
    private const int TabTries = 4;

    // What the chooser is told when a tab is pressed: this number plus the tab's place.
    private const uint TabButtonBase = 12;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private enum Step { Idle, Next, WaitChooser, WaitCategory, WaitSlot, WaitChooserGone, WaitCleared }

    private readonly IGameGui gui;
    private readonly IPluginLog log;
    private readonly IAddonLifecycle lifecycle;
    private readonly Tracks tracks;

    // The chooser is on screen a moment before it has finished building itself, and
    // anything it is told before then is thrown away when it finishes. These say when
    // the game reported it built, and how many frames have passed since it last changed.
    private bool chooserBuilt;
    private int chooserQuiet;

    private Step step = Step.Idle;
    private List<Track> wanted = new();
    private int slot;
    private int guess;
    private int sentTab;
    private bool retried;

    // Learned as tracks land: which tab each category is on. Kept between runs, since it
    // does not change.
    private readonly Dictionary<uint, int> tabOf = new();
    private int tabTries;

    private int frames;
    private int settle;
    private int picks;
    private int clears;
    private DateTime deadline;
    private string before = string.Empty;

    public bool Running => step != Step.Idle;

    /// <summary>What happened last, for the window to show. Empty until Apply has been used.</summary>
    public string Status { get; private set; } = string.Empty;

    public bool Failed { get; private set; }

    public Applier(IGameGui gui, IPluginLog log, IAddonLifecycle lifecycle, Tracks tracks)
    {
        this.gui = gui;
        this.log = log;
        this.lifecycle = lifecycle;
        this.tracks = tracks;

        lifecycle.RegisterListener(AddonEvent.PostSetup, ChooserName, OnChooser);
        lifecycle.RegisterListener(AddonEvent.PostRefresh, ChooserName, OnChooser);
    }

    public void Dispose() => lifecycle.UnregisterListener(OnChooser);

    private void OnChooser(AddonEvent type, AddonArgs args)
    {
        if (type == AddonEvent.PostSetup) chooserBuilt = true;
        chooserQuiet = 0;
    }

    private AtkUnitBase* Find(string name)
    {
        try
        {
            var ptr = gui.GetAddonByName(name);
            if (ptr == nint.Zero) return null;

            var addon = (AtkUnitBase*)ptr.Address;
            return addon != null && addon->IsVisible ? addon : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True while the game still holds a window by this name, shown or fading out.</summary>
    private bool Present(string name)
    {
        try
        {
            var ptr = gui.GetAddonByName(name);
            return !(ptr == nint.Zero);
        }
        catch
        {
            return false;
        }
    }

    private AtkUnitBase* Editor()
    {
        var addon = Find(EditorName);
        return addon != null && addon->AtkValuesCount >= FilledBase + Slots ? addon : null;
    }

    /// <summary>True while the game's Playlist Editor is open.</summary>
    public bool EditorOpen() => Editor() != null;

    /// <summary>Where the Playlist Editor sits on screen and how wide it is. False when it is closed.</summary>
    public bool EditorPlace(out Vector2 corner, out float width)
    {
        corner = default;
        width = 0;

        var editor = Find(EditorName);
        if (editor == null || editor->RootNode == null) return false;

        corner = new Vector2(editor->X, editor->Y);
        width = editor->RootNode->Width * editor->Scale;
        return true;
    }

    private static string Text(AtkUnitBase* addon, int i)
    {
        if (i < 0 || i >= addon->AtkValuesCount) return string.Empty;

        var v = addon->AtkValues[i];
        if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString)) return string.Empty;

        try
        {
            return v.String.Value == null
                ? string.Empty
                : MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool Filled(AtkUnitBase* editor, int i)
    {
        var v = editor->AtkValues[FilledBase + i];
        return v.Type is AtkValueType.UInt or AtkValueType.Int && v.UInt != 0;
    }

    /// <summary>The track in a slot, or empty for a slot with none.</summary>
    private static string SlotName(AtkUnitBase* editor, int i) =>
        Filled(editor, i) ? Text(editor, NameBase + i) : string.Empty;

    /// <summary>
    /// Each filled slot in the editor right now, in order: the track's name and the label
    /// under it. Empty when the editor is closed.
    /// </summary>
    public List<(string Name, string Label)> CurrentSlots()
    {
        var slots = new List<(string Name, string Label)>();
        var editor = Editor();
        if (editor == null) return slots;

        for (var i = 0; i < Slots; i++)
        {
            var name = SlotName(editor, i);
            if (name.Length > 0) slots.Add((name, Text(editor, LabelBase + i)));
        }

        return slots;
    }

    /// <summary>The rolls of one category this character has, in the order the game lists them.</summary>
    private List<Track> OwnedIn(uint category) =>
        tracks.All
            .Where(t => t.CategoryId == category && Tracks.Owned(t.Id))
            .OrderBy(t => t.Order)
            .ThenBy(t => t.Id)
            .ToList();

    public void Start(IEnumerable<Track> playlist)
    {
        if (Running) return;

        wanted = playlist.Where(t => Tracks.Owned(t.Id)).Take(Slots).ToList();
        Failed = false;

        if (wanted.Count == 0)
        {
            Fail("This playlist has no rolls this character owns.");
            return;
        }

        if (!EditorOpen())
        {
            Fail("Open the orchestrion's Playlist Editor first.");
            return;
        }

        slot = 0;
        retried = false;
        tabTries = 0;
        Status = "Filling the editor...";

        picks = 0;
        clears = 0;

        log.Debug("[Mixtape] Apply: wanted " + string.Join(", ",
            wanted.Select(t => $"\"{t.Name}\" ({t.Category} {t.Number})")));
        step = Step.Next;
    }

    public void Cancel()
    {
        if (!Running) return;

        step = Step.Idle;
        Status = "Stopped. Nothing is saved until you press the editor's save button.";
    }

    private void Fail(string why)
    {
        step = Step.Idle;
        Failed = true;
        Status = why;
        log.Warning($"[Mixtape] Apply stopped: {why}");

        // Do not leave the chooser hanging open over the editor.
        try
        {
            var chooser = Find(ChooserName);
            if (chooser != null) chooser->Close(true);
        }
        catch
        {
            // Closing is a courtesy; the message above is what matters.
        }
    }

    /// <summary>
    /// The game's own record of a press of one of a window's buttons, made when the
    /// window finished building. Null when the window has no button by that number.
    /// </summary>
    private static AtkEvent* FindClick(AtkUldManager* uld, uint number, int depth = 0)
    {
        if (uld == null || depth > 2) return null;

        var count = uld->NodeListCount;
        var nodes = uld->NodeList;
        if (nodes == null) return null;

        for (var i = 0; i < count; i++)
        {
            var node = nodes[i];
            if (node == null) continue;

            var guard = 0;
            for (var e = node->AtkEventManager.Event; e != null && guard < 64; e = e->NextEvent, guard++)
            {
                if (e->State.EventType == AtkEventType.ButtonClick && e->Param == number)
                    return e;
            }

            // A part made of smaller parts: look inside it.
            if ((ushort)node->Type >= 1000)
            {
                var part = ((AtkComponentNode*)node)->Component;
                AtkEvent* found = part == null ? null : FindClick(&part->UldManager, number, depth + 1);
                if (found != null) return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Tells the chooser that a tab was pressed, the way the tab itself does when you
    /// click it. The chooser then changes its list and reports the change to the game.
    /// </summary>
    /// <returns>True when the chooser's own record of that tab's press was used.</returns>
    private static bool AnnounceTab(AtkUnitBase* chooser, int tab)
    {
        var number = TabButtonBase + (uint)tab;
        AtkEventData data = default;

        var record = FindClick(&chooser->UldManager, number);

        if (record != null)
        {
            ((AtkEventListener*)chooser)->ReceiveEvent(AtkEventType.ButtonClick, (int)number, record, &data);
            return true;
        }

        // No record of its own: describe the press by hand.
        AtkEvent press = default;
        press.Node = chooser->RootNode;
        press.Target = (AtkEventTarget*)chooser->RootNode;
        press.Listener = (AtkEventListener*)chooser;
        press.Param = number;
        press.State.EventType = AtkEventType.ButtonClick;

        ((AtkEventListener*)chooser)->ReceiveEvent(AtkEventType.ButtonClick, (int)number, &press, &data);
        return false;
    }

    private static void Send(AtkUnitBase* addon, int request, uint value, int count)
    {
        // Sent exactly as the game's windows send them: the request, an unset value, then
        // the slot or position. The chooser adds a fourth, unset.
        var values = stackalloc AtkValue[4];

        values[0].Type = AtkValueType.Int;
        values[0].Int = request;
        values[2].Type = AtkValueType.UInt;
        values[2].UInt = value;

        addon->FireCallback((uint)count, values, true);
    }

    /// <summary>Run once a frame. Does nothing unless Apply is under way.</summary>
    public void Tick()
    {
        if (step == Step.Idle) return;

        try
        {
            Advance();
        }
        catch (Exception ex)
        {
            log.Error(ex, "[Mixtape] Apply failed.");
            Fail("Something went wrong. Nothing is saved; close the editor without saving.");
        }
    }

    private void Advance()
    {
        var editor = Editor();

        if (editor == null)
        {
            Fail("The Playlist Editor was closed before the playlist was filled in.");
            return;
        }

        var now = DateTime.UtcNow;

        switch (step)
        {
            case Step.Next:
                // Slots that already hold the right track are left alone.
                while (slot < wanted.Count && SlotName(editor, slot) == wanted[slot].Name) slot++;

                if (slot < wanted.Count)
                {
                    var owned = OwnedIn(wanted[slot].CategoryId);
                    guess = owned.FindIndex(t => t.Id == wanted[slot].Id);

                    if (guess < 0)
                    {
                        Fail($"\"{wanted[slot].Name}\" is not among this character's rolls.");
                        return;
                    }

                    retried = false;
                    tabTries = 0;
                    OpenChooserForSlot(editor, now);
                    return;
                }

                // Past the playlist's last track: clear whatever is left.
                while (slot < Slots && !Filled(editor, slot)) slot++;

                if (slot < Slots)
                {
                    clears++;
                    Send(editor, ClearSlot, (uint)slot, 3);
                    deadline = now + Patience;
                    step = Step.WaitCleared;
                    return;
                }

                step = Step.Idle;
                Status = "Filled in. Check the editor, then press its save button to keep it.";
                log.Information($"[Mixtape] Apply: {wanted.Count} wanted, {picks} picked, {clears} cleared.");
                return;

            case Step.WaitChooser:
            {
                var chooser = Find(ChooserName);

                if (chooser == null)
                {
                    if (now > deadline) Fail("The track chooser did not open.");
                    return;
                }

                // Wait until the game says the chooser is built and it has stopped changing.
                // A chooser the game never reports is taken as built after half a second.
                frames++;
                if (!chooserBuilt && frames < 30) return;
                if (++chooserQuiet < 3) return;

                var category = wanted[slot].CategoryId;
                var place = tracks.TabOrder.IndexOf(category);
                var tab = tabOf.TryGetValue(category, out var known) ? known : place;

                if (place < 0 || tab < 0)
                {
                    Fail($"\"{wanted[slot].Name}\" has no category the chooser lists.");
                    return;
                }

                if (tab >= TabCount)
                {
                    Fail($"The chooser has no tab {tab + 1} to press for {wanted[slot].Category}. " +
                         "Close the editor without saving.");
                    return;
                }

                sentTab = tab;
                var own = AnnounceTab(chooser, tab);
                log.Debug($"[Mixtape] Slot {slot + 1}: tab {tab + 1} for {wanted[slot].Category}" +
                                (own ? "." : " (described by hand)."));

                frames = 0;
                step = Step.WaitCategory;
                return;
            }

            case Step.WaitCategory:
            {
                var chooser = Find(ChooserName);

                if (chooser == null)
                {
                    Fail("The track chooser closed before a track was picked.");
                    return;
                }

                if (++frames < 3) return;

                picks++;
                log.Debug($"[Mixtape] Slot {slot + 1}: asking for \"{wanted[slot].Name}\" at position {guess}.");
                Send(chooser, ChooseTrack, (uint)guess, 4);
                deadline = now + Patience;
                step = Step.WaitSlot;
                return;
            }

            case Step.WaitSlot:
            {
                var name = SlotName(editor, slot);

                if (name == wanted[slot].Name)
                {
                    tabOf[wanted[slot].CategoryId] = sentTab;
                    frames = 0;
                    deadline = now + Patience;
                    step = Step.WaitChooserGone;
                    return;
                }

                // A different track landed. Its label says which category it came from, which
                // shows how the chooser numbers its tabs or counts its list. Correct and ask again.
                if (name.Length > 0 && name != before)
                {
                    var label = Text(editor, LabelBase + slot);
                    var landedTrack = tracks.All.FirstOrDefault(t => t.Name == name && label.StartsWith(t.Category))
                                      ?? tracks.All.FirstOrDefault(t => t.Name == name);

                    log.Information($"[Mixtape] Slot {slot + 1}: asked tab {sentTab} position {guess} for " +
                                    $"\"{wanted[slot].Name}\" ({wanted[slot].Category} {wanted[slot].Number}), " +
                                    $"got \"{name}\" [{label}].");

                    if (landedTrack == null)
                    {
                        Fail($"The chooser gave \"{name}\", which is not a roll Mixtape knows. Close the editor without saving.");
                        return;
                    }

                    if (landedTrack.CategoryId != wanted[slot].CategoryId)
                    {
                        // Wrong category: the tab pressed belongs to the category that landed.
                        // Remember that, and aim again by how far apart the two sit.
                        var landedPlace = tracks.TabOrder.IndexOf(landedTrack.CategoryId);
                        var wantedPlace = tracks.TabOrder.IndexOf(wanted[slot].CategoryId);

                        var stuck = tabOf.TryGetValue(landedTrack.CategoryId, out var was) && was != sentTab;
                        var aim = sentTab + (wantedPlace - landedPlace);

                        if (stuck || landedPlace < 0 || aim < 0 || aim == sentTab || ++tabTries >= TabTries)
                        {
                            Fail($"The chooser stayed on {landedTrack.Category} when asked for {wanted[slot].Category}. " +
                                 "Close the editor without saving.");
                            return;
                        }

                        tabOf[landedTrack.CategoryId] = sentTab;
                        tabOf[wanted[slot].CategoryId] = aim;

                        log.Information($"[Mixtape] Tab {sentTab + 1} is {landedTrack.Category}; " +
                                        $"aiming for tab {aim + 1} next.");
                    }
                    else
                    {
                        var owned = OwnedIn(wanted[slot].CategoryId);
                        var landed = owned.FindIndex(t => t.Id == landedTrack.Id);
                        var shifted = landed < 0 ? -1 : guess + (guess - landed);

                        if (retried || shifted < 0 || shifted == guess)
                        {
                            Fail($"The chooser gave \"{name}\" where \"{wanted[slot].Name}\" was asked for. " +
                                 "Close the editor without saving.");
                            return;
                        }

                        log.Information($"[Mixtape] Position {guess} was \"{name}\"; trying {shifted}.");
                        retried = true;
                        guess = shifted;
                    }

                    step = Step.WaitChooserGone;
                    frames = 0;
                    deadline = now + Patience;
                    return;
                }

                if (now > deadline)
                {
                    Fail($"The editor did not take \"{wanted[slot].Name}\" " +
                         $"(tab {sentTab}, position {guess}). Close the editor without saving.");
                }

                return;
            }

            case Step.WaitChooserGone:
            {
                var chooser = Find(ChooserName);

                if (chooser != null)
                {
                    // The game closes the chooser itself after a pick. If it has not, close it.
                    if (++frames == 20) chooser->Close(true);
                    if (now > deadline) Fail("The track chooser did not close.");
                    return;
                }

                // Hidden is not gone: the window fades out first, and one asked for while
                // it fades comes back half built. Wait for the game to let go of it.
                if (Present(ChooserName))
                {
                    settle = 0;
                    if (now > deadline) Fail("The track chooser did not close.");
                    return;
                }

                if (++settle < 3) return;
                settle = 0;

                if (SlotName(editor, slot) == wanted[slot].Name)
                {
                    slot++;
                    step = Step.Next;
                }
                else
                {
                    // Here after a wrong track landed: ask again with what was learned.
                    OpenChooserForSlot(editor, now);
                }

                return;
            }

            case Step.WaitCleared:
                if (!Filled(editor, slot))
                {
                    slot++;
                    step = Step.Next;
                    return;
                }

                if (now > deadline) Fail("The editor did not clear a slot.");
                return;
        }
    }

    private void OpenChooserForSlot(AtkUnitBase* editor, DateTime now)
    {
        before = SlotName(editor, slot);
        chooserBuilt = false;
        chooserQuiet = 0;
        Status = $"Filling slot {slot + 1} of {wanted.Count}...";

        Send(editor, OpenChooser, (uint)slot, 3);
        frames = 0;
        deadline = now + Patience;
        step = Step.WaitChooser;
    }
}
