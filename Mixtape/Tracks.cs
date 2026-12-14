using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace Mixtape;

public sealed class Track
{
    public uint Id;
    public string Name = string.Empty;
    public uint CategoryId;
    public string Category = string.Empty;

    /// <summary>The number the game shows beside it. 65535 is the game's "no number".</summary>
    public int Order;

    public string Number => Order is <= 0 or >= 65535 ? "-" : Order.ToString("D3");

    /// <summary>The expansion its roll was added in: 1 Heavensward, 2 Stormblood, and so on.</summary>
    public int Expansion;
}

/// <summary>
/// Every orchestrion roll in the game, from the game's own files, walked once at load.
/// </summary>
public sealed unsafe class Tracks
{
    private readonly Dictionary<uint, Track> byId = new();

    public List<Track> All { get; private set; } = new();

    /// <summary>Categories in the order the game's files hold them.</summary>
    public List<(uint Id, string Name)> Categories { get; private set; } = new();

    /// <summary>
    /// Category ids in the order the game's own windows show their tabs, as far as the
    /// game's files say. A starting point: Apply corrects it from what it sees.
    /// </summary>
    public List<uint> TabOrder { get; private set; } = new();

    /// <summary>The releases that have rolls, in order: 1 Heavensward, 2 Stormblood, and so on.</summary>
    public List<int> Releases { get; private set; } = new();

    private static readonly string[] ExpansionNames =
    {
        "A Realm Reborn", "Heavensward", "Stormblood", "Shadowbringers", "Endwalker", "Dawntrail",
    };

    public static string ExpansionName(int expansion) =>
        expansion >= 0 && expansion < ExpansionNames.Length ? ExpansionNames[expansion] : $"Expansion {expansion}";

    // The expansion each roll was ADDED to the game in, one digit per row of the game's
    // Orchestrion sheet (a dot where there is no such row). The game's own files do not
    // say this, so it is kept here, taken from the community's patch records as of patch
    // 7.57. The orchestrion arrived in Heavensward, so no roll is older than that:
    // songs from A Realm Reborn are under Heavensward, when their rolls came out.
    // A roll newer than this list counts as the newest expansion in it.
    private const string ReleaseOf =
        ".1111111111111111111111111111111111111111111111111111111111111111111111111111111" +
        "11111111111111111111111111111111111111111111111111111111111111111111222222222222" +
        "22222222222222222222222222222222222222222222222222222222222222222222222222222222" +
        "22222222222222222222222222222222222222222222222222222222222222222223333333333333" +
        "33333333333333333333333333333333333333333333333.3333333333333333.333333333333333" +
        "333333333333333333333333333333333333333333333333333333333333333333.3333333344444" +
        "4444.444444444444444444444444444444444444444444444444444444444444444444444444444" +
        "44444444444444444444444444444444444444444444444444444444444444444444444444444444" +
        "44444444444444444455555555555555555555555555555555555555555555555555555555555555" +
        "5.555555555555555555555555555555555555555555555555555555555555555555555555555555" +
        "55555555555555555555555555555555555555555555555555555555555555555555555555555555" +
        "555555555555";

    private static readonly int NewestRelease = ReleaseOf.Where(char.IsDigit).Max() - '0';

    private static int ReleaseFor(uint roll) =>
        roll < ReleaseOf.Length && char.IsDigit(ReleaseOf[(int)roll]) ? ReleaseOf[(int)roll] - '0' : NewestRelease;

    public void Load(IDataManager data, IPluginLog log)
    {
        byId.Clear();

        var names = data.GetExcelSheet<Orchestrion>();
        var ui = data.GetExcelSheet<OrchestrionUiparam>();
        var categories = new Dictionary<uint, string>();
        var order = new Dictionary<uint, int>();

        foreach (var c in data.GetExcelSheet<OrchestrionCategory>())
        {
            var name = c.Name.ExtractText();
            if (string.IsNullOrEmpty(name)) continue;

            categories[c.RowId] = name;
            order[c.RowId] = c.Order;
        }

        foreach (var row in names)
        {
            var name = row.Name.ExtractText();
            if (string.IsNullOrEmpty(name)) continue;

            var track = new Track { Id = row.RowId, Name = name };

            if (ui.TryGetRow(row.RowId, out var param))
            {
                track.CategoryId = param.OrchestrionCategory.RowId;
                track.Order = param.Order;
                track.Category = categories.GetValueOrDefault(track.CategoryId, string.Empty);
            }

            // A roll with no category is one the game does not list either.
            if (track.Category.Length == 0) continue;

            track.Expansion = ReleaseFor(track.Id);

            byId[track.Id] = track;
        }

        All = byId.Values
            .OrderBy(t => t.CategoryId)
            .ThenBy(t => t.Order)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Categories = categories
            .Where(c => All.Any(t => t.CategoryId == c.Key))
            .OrderBy(c => c.Key)
            .Select(c => (c.Key, c.Value))
            .ToList();

        TabOrder = Categories
            .OrderBy(c => order[c.Id])
            .ThenBy(c => c.Id)
            .Select(c => c.Id)
            .ToList();

        Releases = All.Select(t => t.Expansion).Distinct().OrderBy(e => e).ToList();

        log.Information($"[Mixtape] Indexed {All.Count:N0} orchestrion rolls in {Categories.Count} categories.");
    }

    public Track? Find(uint id) => byId.GetValueOrDefault(id);

    /// <summary>Whether the logged-in character has this roll. False when it cannot be read.</summary>
    public static bool Owned(uint id)
    {
        try
        {
            var state = PlayerState.Instance();
            return state != null && state->IsOrchestrionRollUnlocked(id);
        }
        catch
        {
            return false;
        }
    }
}
