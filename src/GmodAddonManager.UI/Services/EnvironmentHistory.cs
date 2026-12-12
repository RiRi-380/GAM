using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using GmodAddonManager.Core.Models;

namespace GmodAddonManager.UI.Services;

internal sealed record EnvironmentRecord(Guid Id, string Name, DateTime CapturedUtc,
    IReadOnlyDictionary<string, DateTime?> Enabled, IReadOnlySet<string>? Disabled = null)
{
    public override string ToString() => Id == Guid.Empty ? $"↔  {Name}  ({Enabled.Count})" :
        $"{CapturedUtc.ToLocalTime():yyyy-MM-dd HH:mm}   {Name}   ({Enabled.Count})";
}

// Records deliberately contain no profile paths, notes, asset definitions or local addon IDs.
internal sealed class EnvironmentHistory(string profile)
{
    internal const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxEntries = 100_000;
    private readonly string directory = Path.Combine(profile, "environment-history");

    public EnvironmentRecord Save(string name, AddonEnvironment environment)
    {
        name = name.Trim();
        if (!ValidName(name)) throw new ArgumentException("Invalid record name.", nameof(name));
        var disabled = environment.Items.Values.Where(item => !item.Enabled).Select(item => item.Id)
            .ToHashSet(StringComparer.Ordinal);
        var record = new EnvironmentRecord(Guid.NewGuid(), name, environment.ObservedUtc, environment.Enabled, disabled);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 2,
            name = record.Name,
            capturedUtc = record.CapturedUtc,
            enabled = record.Enabled,
            disabled
        });
        if (bytes.Length > MaxBytes || environment.Items.Count > MaxEntries ||
            environment.Items.Keys.Any(key => !ValidId(key)))
            throw new InvalidDataException("Unexpected environment ID list.");
        Directory.CreateDirectory(directory);
        var destination = PathFor(record.Id);
        var temp = destination + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, destination);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        return record;
    }

    public IReadOnlyList<EnvironmentRecord> List(out int unreadable)
    {
        var items = new List<EnvironmentRecord>();
        unreadable = 0;
        if (!Directory.Exists(directory)) return items;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
            try
            {
                using var document = ReadDocument(path);
                var root = document.RootElement;
                var name = root.GetProperty("name").GetString();
                var captured = root.GetProperty("capturedUtc").GetDateTime();
                if (!ValidName(name) || captured.Kind != DateTimeKind.Utc)
                    throw new InvalidDataException("Invalid history metadata.");
                var version = root.GetProperty("version").GetInt32();
                if (version is not (1 or 2)) throw new InvalidDataException("Unsupported history version.");
                var enabled = ReadEntries(root, version);
                HashSet<string>? disabled = null;
                if (version == 2)
                {
                    disabled = new(StringComparer.Ordinal);
                    foreach (var value in root.GetProperty("disabled").EnumerateArray())
                    {
                        var key = value.GetString();
                        if (key == null || !ValidId(key) || enabled.ContainsKey(key) ||
                            enabled.Count + disabled.Count >= MaxEntries || !disabled.Add(key))
                            throw new InvalidDataException("Invalid disabled ID.");
                    }
                }
                items.Add(new EnvironmentRecord(id, name!, captured, enabled, disabled));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
                InvalidOperationException or FormatException or KeyNotFoundException or UnauthorizedAccessException)
            {
                // One damaged file must not prevent access to the rest of the history.
                unreadable++;
            }
        }
        return items.OrderByDescending(item => item.CapturedUtc).ToArray();
    }

    public void Delete(Guid id) => File.Delete(PathFor(id));

    private string PathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".json");

    private static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 100 && !name.Any(char.IsControl);

    private static bool ValidId(string id) =>
        id.Length is >= 1 and <= 20 && id[0] != '0' &&
        ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    internal static JsonDocument ReadDocument(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > MaxBytes) throw new InvalidDataException("Invalid record size.");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
    }

    internal static Dictionary<string, DateTime?> ReadEntries(JsonElement root, int version = 1)
    {
        if (root.GetProperty("version").GetInt32() != version)
            throw new InvalidDataException("Unsupported record version.");
        var entries = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        foreach (var item in root.GetProperty("enabled").EnumerateObject())
        {
            DateTime? date = item.Value.ValueKind == JsonValueKind.Null ? null : item.Value.GetDateTime();
            if (date <= DateTime.UnixEpoch) date = null;
            if (!ValidId(item.Name) || entries.Count >= MaxEntries ||
                (date.HasValue && date.Value.Kind != DateTimeKind.Utc) || !entries.TryAdd(item.Name, date))
                throw new InvalidDataException("Invalid Workshop ID or timestamp.");
        }
        return entries;
    }
}
