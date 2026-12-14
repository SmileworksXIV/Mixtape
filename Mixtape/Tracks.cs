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
