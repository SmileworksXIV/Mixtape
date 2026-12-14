using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Plugin;

namespace Mixtape;

/// <summary>One saved playlist: a name and the orchestrion rolls on it, in order.</summary>
public sealed class Playlist
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;

    /// <summary>When it was made. Playlists from before this was kept are dated in their saved order.</summary>
    public DateTime? CreatedUtc { get; set; }

    /// <summary>Rows of the game's Orchestrion sheet.</summary>
    public List<uint> Tracks { get; set; } = new();
}

/// <summary>How the list of playlists is ordered. Custom is the order you drag them into.</summary>
public enum PlaylistSort
{
    Custom,
    Alphabetical,
    DateCreated,
}

/// <summary>
/// Everything the plugin keeps: your playlists and a few options. A file on this
/// computer, sent nowhere. Nothing about any player or estate is in it.
/// </summary>
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public List<Playlist> Playlists { get; set; } = new();

    public PlaylistSort Sort { get; set; } = PlaylistSort.Custom;

    /// <summary>Rolls marked as favorites, by their row in the game's Orchestrion sheet.</summary>
    public HashSet<uint> Favorites { get; set; } = new();

    /// <summary>Only list rolls this character has.</summary>
    public bool OwnedOnly { get; set; } = true;

    /// <summary>Open beside the game's Playlist Editor, and close again with it.</summary>
    public bool OpenWithEditor { get; set; } = true;

    public void Save(IDalamudPluginInterface pi) => pi.SavePluginConfig(this);
}
