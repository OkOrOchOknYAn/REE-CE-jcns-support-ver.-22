using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ContentEditor;
using ReeLib;

namespace ContentEditor.App.ImguiHandling;

internal static class WwiseNamesCatalog
{
    private static readonly Regex NameEntryRegex = new(
        @"^\s*#?\s*(?<id>(?:0x)?[0-9a-f]+)\s*:\s*(?<name>.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NameThenIdRegex = new(
        @"^\s*(?<name>[a-z_][a-z0-9_()\-, ]*?)\s*(?:=|\||\t)\s*(?<id>(?:0x)?[0-9a-f]+)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HashableNameRegex = new(
        @"^[a-z_][a-z0-9_]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ExtendedHashableNameRegex = new(
        @"^[a-z_0-9][a-z0-9_()\-, ]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed class NameFileCache
    {
        public readonly object Gate = new();
        public DateTime LastWriteTimeUtc;
        public DateTime CheckedAtUtc;
        public long Length = -1;
        public Dictionary<ulong, string> Names = new();
    }

    private static readonly ConcurrentDictionary<string, NameFileCache> cache = new(StringComparer.OrdinalIgnoreCase);

    public static string? GetNameForGame(GameIdentifier game, ulong id)
    {
        var path = AppConfig.Instance.GetGameWwiseNamesPath(game);
        return GetName(path, id);
    }

    public static string? GetName(string? path, ulong id)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var names = GetNames(path);
        return names.TryGetValue(id, out var name) ? name : null;
    }

    public static int GetNameCount(string? path) => string.IsNullOrWhiteSpace(path) ? 0 : GetNames(path).Count;

    public static int Reload(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        cache.TryRemove(Path.GetFullPath(path), out _);
        return GetNames(path).Count;
    }

    private static Dictionary<ulong, string> GetNames(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var entry = cache.GetOrAdd(fullPath, _ => new NameFileCache());
        lock (entry.Gate) {
            var now = DateTime.UtcNow;
            if (now - entry.CheckedAtUtc < TimeSpan.FromSeconds(1)) return entry.Names;
            entry.CheckedAtUtc = now;
            if (!File.Exists(fullPath)) {
                entry.LastWriteTimeUtc = default;
                entry.Length = -1;
                entry.Names = new Dictionary<ulong, string>();
                return entry.Names;
            }

            var file = new FileInfo(fullPath);
            if (entry.LastWriteTimeUtc == file.LastWriteTimeUtc && entry.Length == file.Length) return entry.Names;

            var parsed = new Dictionary<ulong, string>();
            var explicitNames = new Dictionary<ulong, string>();
            var inNamesSection = false;
            var tabIdColumn = -1;
            var tabNameColumn = -1;
            foreach (var line in File.ReadLines(fullPath)) {
                var trimmedLine = line.Trim();
                if (line.Contains('\t')) {
                    var columns = line.Split('\t');
                    var normalizedColumns = columns.Select(column => column.Trim()).ToArray();
                    var idHeader = Array.FindIndex(normalizedColumns, column => column.Equals("ID", StringComparison.OrdinalIgnoreCase));
                    var nameHeader = Array.FindIndex(normalizedColumns, column => column.Equals("Name", StringComparison.OrdinalIgnoreCase));
                    if (idHeader >= 0 && nameHeader >= 0) {
                        tabIdColumn = idHeader;
                        tabNameColumn = nameHeader;
                        continue;
                    }
                    if (tabIdColumn >= 0 && tabNameColumn >= 0
                        && Math.Max(tabIdColumn, tabNameColumn) < columns.Length
                        && TryParseWwiseId(columns[tabIdColumn].Trim(), out var tabId)) {
                        var tabName = columns[tabNameColumn].Trim();
                        if (tabName.Length > 0) explicitNames[tabId] = tabName;
                        continue;
                    }
                }
                if (trimmedLine.StartsWith("###", StringComparison.Ordinal)) {
                    inNamesSection = true;
                    continue;
                }

                var match = NameEntryRegex.Match(line);
                if (!match.Success) {
                    var reverseMatch = NameThenIdRegex.Match(line);
                    if (reverseMatch.Success) {
                        match = reverseMatch;
                    }
                }
                if (match.Success) {
                    var idText = match.Groups["id"].Value;
                    if (!TryParseWwiseId(idText, out var id)) continue;
                    var name = match.Groups["name"].Value.Trim();
                    var rejectedMarker = name.IndexOf(" #ko", StringComparison.OrdinalIgnoreCase);
                    if (rejectedMarker >= 0) name = name[..rejectedMarker].TrimEnd();
                    if (name.Length > 0) explicitNames[id] = name;
                    continue;
                }

                if (!inNamesSection || trimmedLine.Length == 0 || trimmedLine.StartsWith('#')) continue;
                var lowerName = trimmedLine.ToLowerInvariant();
                if (!HashableNameRegex.IsMatch(lowerName) && !ExtendedHashableNameRegex.IsMatch(lowerName)) continue;
                var hashedId = GetWwiseNameHash(lowerName);
                parsed.TryAdd(hashedId, trimmedLine);
            }

            foreach (var (id, name) in explicitNames) parsed[id] = name;

            entry.LastWriteTimeUtc = file.LastWriteTimeUtc;
            entry.Length = file.Length;
            entry.Names = parsed;
            return parsed;
        }
    }

    private static bool TryParseWwiseId(string value, out ulong id)
    {
        var text = value.Trim();
        var isHex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (isHex) text = text[2..];
        if (isHex) return ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out id);
        if (ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id)) return true;
        return ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out id);
    }

    private static ulong GetWwiseNameHash(string lowerName)
    {
        uint hash = 2166136261;
        foreach (var value in Encoding.UTF8.GetBytes(lowerName)) {
            hash = unchecked(hash * 16777619);
            hash ^= value;
        }
        return hash;
    }
}
