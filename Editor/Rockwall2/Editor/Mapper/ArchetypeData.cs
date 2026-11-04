#nullable disable
using Newtonsoft.Json.Linq;
using Rockwall;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Rockwall2.Editor.Mapper;

/// <summary>
/// The game's archetypes (keyvalue presets per entity class, Source's way) as the inspector shows them.
/// The game writes the resolved table to <c>Data/archetypes.json</c>, next to entMETA.gff, every time it starts
/// (the game's Archetypes.WriteTable, so <c>-compile -batch</c> writes it too). A placed entity's blank key is filled from
/// its "Archetype" preset, or from its class's base preset when Archetype is blank; the inspector shows that value grey.
/// No file, or a class with no presets: nothing changes in the inspector. Hooked from MapperView.ReadEntityMetadata.
/// </summary>
public static class ArchetypeData
{
    public const string FileName = "archetypes.json";
    public const string Key = "Archetype";

    public sealed class Preset
    {
        public string Name, Class, Base, File;
        /// <summary>Every key, in file order: its value and the preset it came from.</summary>
        public readonly List<(string key, string value, string from)> Keys = new();

        public bool TryGet(string key, out string value, out string from)
        {
            foreach (var k in Keys)
                if (string.Equals(k.key, key, StringComparison.OrdinalIgnoreCase)) { value = k.value; from = k.from; return true; }
            value = from = null;
            return false;
        }
    }

    static readonly Dictionary<string, Preset> presets = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, string> classBase = new(StringComparer.Ordinal);
    static string path;
    static DateTime loadedStamp;

    /// <summary>Reads archetypes.json from the folder that holds entMETA.gff.</summary>
    public static void Load(string metadataPath)
    {
        path = string.IsNullOrEmpty(metadataPath) ? null : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(metadataPath)) ?? "", FileName);
        Read();
    }

    static void Read()
    {
        presets.Clear();
        classBase.Clear();
        loadedStamp = default;
        if (path == null || !File.Exists(path)) return;
        try
        {
            loadedStamp = File.GetLastWriteTimeUtc(path);
            var root = JObject.Parse(File.ReadAllText(path));
            if (root["classes"] is JObject classes)
                foreach (var c in classes.Properties()) classBase[c.Name] = (string)c.Value;
            if (root["presets"] is JObject list)
                foreach (var p in list.Properties())
                {
                    if (p.Value is not JObject o) continue;
                    var preset = new Preset { Name = p.Name, Class = (string)o["class"], Base = (string)o["base"], File = (string)o["file"] };
                    if (o["keys"] is JObject keys)
                        foreach (var k in keys.Properties())
                            preset.Keys.Add((k.Name, (string)k.Value["value"] ?? "", (string)k.Value["from"] ?? p.Name));
                    presets[p.Name] = preset;
                }
            Console.WriteLine($"[archetypes] {path}: {presets.Count} presets");
        }
        catch (Exception e)
        {
            presets.Clear();
            classBase.Clear();
            Console.WriteLine($"[archetypes] can't read {path}: {e.Message}");
        }
    }

    /// <summary>Re-reads the file if the game rewrote it since (a game run writes it).</summary>
    static void Refresh()
    {
        if (path == null) return;
        DateTime stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
        if (stamp != loadedStamp) Read();
    }

    /// <summary>True when the class has any preset; false keeps the inspector exactly as upstream's.</summary>
    public static bool HasPresets(string className)
    {
        Refresh();
        return className != null && classBase.ContainsKey(className);
    }

    /// <summary>The presets for a class, its base preset first.</summary>
    public static IEnumerable<Preset> ForClass(string className)
    {
        Refresh();
        classBase.TryGetValue(className ?? "", out var baseName);
        return presets.Values.Where(p => p.Class == className)
            .OrderBy(p => p.Name == baseName ? 0 : 1).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase);
    }

    public static string BaseOf(string className) => className != null && classBase.TryGetValue(className, out var b) ? b : null;

    /// <summary>The preset a placed entity uses, as the game picks it at spawn: its Archetype if that is one for its
    /// class, else its class's base preset. Null when the class has none.</summary>
    public static Preset For(EntityReference e)
    {
        if (e == null) return null;
        string asked = e.Properties?.FirstOrDefault(p => p.Name == Key).Value;
        if (!string.IsNullOrWhiteSpace(asked) && presets.TryGetValue(asked, out var p) && p.Class == e.EntityName) return p;
        return presets.TryGetValue(BaseOf(e.EntityName) ?? "", out var b) ? b : null;
    }
}
