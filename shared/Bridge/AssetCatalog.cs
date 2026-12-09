using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HENGINE.Engine.App.Ui.Bridge
{
    public enum AssetKind { Folder, Project, Painting, Material, Image }

    public sealed record AssetEntry(string Path, string Name, AssetKind Kind, long Size, DateTime Modified, string Detail);

    // Lists one folder's HENGINE assets for the asset browser. Only cheap metadata is read here
    // (manifests, node counts); thumbnails are the window's job.
    public static class AssetCatalog
    {
        public const string MaterialExtension = ".hzmat.json";
        static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp" };

        // null for files the browser doesn't show
        public static AssetKind? KindOf(string path)
        {
            var name = System.IO.Path.GetFileName(path).ToLowerInvariant();
            if (name.EndsWith(EditorProject.Extension)) return AssetKind.Project;
            if (name.EndsWith(PaintDocument.Extension)) return AssetKind.Painting;
            if (name.EndsWith(MaterialExtension)) return AssetKind.Material;
            if (ImageExtensions.Any(name.EndsWith)) return AssetKind.Image;
            return null;
        }

        // Folders first, then files, each by name. Hidden/dot entries and unreadable folders are skipped;
        // a folder that can't be listed at all throws (the caller reports it).
        public static List<AssetEntry> Scan(string folder)
        {
            var dir = new DirectoryInfo(folder);
            var result = new List<AssetEntry>();
            foreach (var d in dir.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (IsHidden(d)) continue;
                result.Add(new AssetEntry(d.FullName, d.Name, AssetKind.Folder, 0, d.LastWriteTime, CountAssets(d)));
            }
            foreach (var f in dir.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (IsHidden(f) || KindOf(f.Name) is not AssetKind k) continue;
                result.Add(new AssetEntry(f.FullName, DisplayName(f.Name, k), k, f.Length, f.LastWriteTime, Describe(f, k)));
            }
            return result;
        }

        static bool IsHidden(FileSystemInfo i) => i.Name.StartsWith('.') || (i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

        static string DisplayName(string file, AssetKind k) => k == AssetKind.Material
            ? file[..^MaterialExtension.Length]
            : System.IO.Path.GetFileNameWithoutExtension(file);

        static string CountAssets(DirectoryInfo d)
        {
            try
            {
                int n = d.EnumerateFiles().Count(f => !IsHidden(f) && KindOf(f.Name) != null);
                return n == 1 ? "1 asset" : $"{n} assets";
            }
            catch (Exception) { return "no access"; }
        }

        static string Describe(FileInfo f, AssetKind k)
        {
            switch (k)
            {
                case AssetKind.Painting:
                    return PaintDocument.ReadInfo(f.FullName) is var (w, h, n)
                        ? $"{w}×{h} · {n} layer{(n == 1 ? "" : "s")}" : "unreadable painting";
                case AssetKind.Material:
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(f.FullName));
                        return (doc.RootElement.TryGetProperty("Nodes", out var nodes) || doc.RootElement.TryGetProperty("nodes", out nodes)) && nodes.ValueKind == JsonValueKind.Array
                            ? $"{nodes.GetArrayLength()} nodes" : "unreadable material";
                    }
                    catch (Exception) { return "unreadable material"; }
                case AssetKind.Project:
                    return "3D project · " + FormatSize(f.Length);
                default:
                    return FormatSize(f.Length);
            }
        }

        public static string FormatSize(long b) =>
            b < 1024 ? $"{b} B" : b < 1024 * 1024 ? $"{b / 1024.0:0.#} KB" : $"{b / (1024.0 * 1024):0.#} MB";

        // Case-insensitive name filter plus a kind filter (null = everything). Folders always stay visible
        // so the user can keep navigating while a filter is on.
        public static IEnumerable<AssetEntry> Filter(IEnumerable<AssetEntry> all, AssetKind? kind, string? search) =>
            all.Where(e => e.Kind == AssetKind.Folder || kind == null || e.Kind == kind)
               .Where(e => string.IsNullOrWhiteSpace(search) || e.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
