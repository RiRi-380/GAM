using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;

namespace GmodAddonManager.UI.Services;

internal static class EnvironmentExchange
{
    public const string Extension = ".gamset";
    private const string Format = "GAM.EnabledWorkshopIds";

    public static async Task WriteAsync(string path, AddonEnvironment current)
    {
        ValidatePath(path);
        // Allowlist only the two portable fields. Local record names and capture times stay private.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { format = Format, version = 1, enabled = current.Enabled });
        if (bytes.Length > EnvironmentHistory.MaxBytes) throw new InvalidDataException("Comparison is too large.");
        using (var check = JsonDocument.Parse(bytes))
            _ = EnvironmentHistory.ReadEntries(check.RootElement);

        var target = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $".gamset-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static IReadOnlyDictionary<string, DateTime?> Read(string path)
    {
        ValidatePath(path);
        using var json = EnvironmentHistory.ReadDocument(path);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Any(p => p.Name is not ("format" or "version" or "enabled")) ||
            !root.TryGetProperty("format", out var format) || format.GetString() != Format)
            throw new InvalidDataException("Invalid comparison file.");
        return EnvironmentHistory.ReadEntries(root);
    }

    private static void ValidatePath(string path)
    {
        if (!string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A .gamset file is required.", nameof(path));
    }
}
