using System;
using System.IO;

namespace GmodAddonManager.UI.ViewModels;

internal readonly record struct AssetImageVersionKey(
    string? Path,
    DateTime LastWriteUtc,
    long Length)
{
    public static AssetImageVersionKey Empty => new(null, default, 0);

    public static AssetImageVersionKey FromPath(string? resolvedPath)
    {
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return Empty;
        }

        try
        {
            var info = new FileInfo(resolvedPath);
            if (!info.Exists)
            {
                return Empty;
            }

            return new AssetImageVersionKey(
                info.FullName,
                info.LastWriteTimeUtc,
                info.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Empty;
        }
    }
}
