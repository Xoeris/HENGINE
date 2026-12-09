using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HENGINE;

/// <summary>
/// The Hub's project list: every .hzproj created, opened or saved, newest first, kept in
/// %AppData%/HENGINE/recent-projects.json. Entries whose file is gone are dropped on load.
/// </summary>
public static class RecentProjects
{
    public sealed class Entry
    {
        public string Path { get; set; } = "";
        public string Suite { get; set; } = "3D";
        public DateTime OpenedUtc { get; set; } = DateTime.UtcNow;
    }

    private const int Max = 50;
    private static readonly string StoreFile = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HENGINE", "recent-projects.json");

    public static string DefaultLocation => HENGINE.Core.EngineSettings.GetString(HENGINE.Core.EngineSettings.ProjectsLocation, BuiltInLocation);

    public static string BuiltInLocation => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HENGINE Projects");

    public static event Action? Changed;

    public static List<Entry> Load()
    {
        try
        {
            if (!File.Exists(StoreFile)) return new();
            var list = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(StoreFile)) ?? new();
            return list.Where(e => File.Exists(e.Path)).OrderByDescending(e => e.OpenedUtc).ToList();
        }
        catch { return new(); }
    }

    public static void Add(string path, string suite)
    {
        try
        {
            path = System.IO.Path.GetFullPath(path);
            var list = Load();
            list.RemoveAll(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, new Entry { Path = path, Suite = suite, OpenedUtc = DateTime.UtcNow });
            Save(list.Take(Max).ToList());
        }
        catch { /* the list is a convenience; never fail a save over it */ }
    }

    public static void Remove(string path)
    {
        var list = Load();
        list.RemoveAll(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
        Save(list);
    }

    private static void Save(List<Entry> list)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StoreFile)!);
            File.WriteAllText(StoreFile, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
        Changed?.Invoke();
    }
}
