using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SkiaSharp;

namespace GmodAddonManager.Core.Services
{
    public partial class AddonManager
    {
        private async Task<List<WorkshopAddon>> ScanLocalAddonsAsync()
        {
            var results = new List<WorkshopAddon>();
            if (!EnableLocalAddonDiscovery)
            {
                return results;
            }

            if (string.IsNullOrWhiteSpace(localAddonsPath))
            {
                errorHandler.HandleWarning("Local addon paths are unavailable; skipping local addon scan.", "ScanLocalAddons");
                return results;
            }

            if (!Directory.Exists(localAddonsPath))
            {
                return results;
            }

            var mountEntries = new List<(string path, bool isGma)>();
            foreach (var dir in Directory.GetDirectories(localAddonsPath))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(name) || name.StartsWith(".", StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(name, "gma", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                mountEntries.Add((dir, false));
            }

            var gmaPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddGmaFiles(localAddonsPath, gmaPaths);
            AddGmaFiles(localGmaAddonsPath, gmaPaths);
            AddGmaFiles(localRootGmaPath, gmaPaths);

            foreach (var gmaPath in gmaPaths)
            {
                mountEntries.Add((gmaPath, true));
            }

            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in mountEntries)
            {
                var addon = await BuildLocalAddonAsync(entry.path, entry.isGma);
                if (addon != null)
                {
                    results.Add(addon);
                    seenIds.Add(addon.Id);
                }
            }

            var removedLocalIds = new List<string>();
            foreach (var kvp in configuration.AddonMetadata.Where(kvp => kvp.Value.IsLocal).ToList())
            {
                if (seenIds.Contains(kvp.Key))
                {
                    continue;
                }

                // Discovery-only mode reflects only payloads currently mounted in
                // Garry's Mod. Legacy managed metadata is deliberately preserved for
                // recovery, but it is neither displayed nor touched here.
                if (!EnableLocalAddonManagement)
                {
                    continue;
                }

                var addon = kvp.Value;
                if (LocalAddonExistsOnDisk(addon))
                {
                    addon.IsEnabled = IsLocalMountPresent(addon);
                    addon.FolderPath = ResolveLocalDataPath(addon) ?? addon.FolderPath;
                    results.Add(addon);
                    seenIds.Add(addon.Id);
                }
                else
                {
                    removedLocalIds.Add(kvp.Key);
                }
            }

            if (removedLocalIds.Count > 0)
            {
                foreach (var addonId in removedLocalIds)
                {
                    configuration.AddonMetadata.Remove(addonId);
                    foreach (var asset in configuration.Assets)
                    {
                        if (asset.ContainsAllAddons() || asset.Addons.Contains(addonId))
                        {
                            asset.RemoveAddon(addonId);
                            if (asset.AddonStates.ContainsKey(addonId))
                            {
                                asset.AddonStates.Remove(addonId);
                            }
                        }
                    }
                    configuration.JunctionHistory.Remove(addonId);
                }

                await SaveConfigurationAsync();
            }

            return results;
        }

        private void AddGmaFiles(string? directory, HashSet<string> target)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return;
            }

            foreach (var file in Directory.GetFiles(directory, "*.gma"))
            {
                target.Add(file);
            }
        }

        private async Task<WorkshopAddon?> BuildLocalAddonAsync(string mountPath, bool isGma)
        {
            if (string.IsNullOrWhiteSpace(mountPath))
            {
                return null;
            }

            var normalizedMount = NormalizeLocalPath(mountPath);
            var addonId = GetLocalAddonIdFromPath(normalizedMount);

            if (!configuration.AddonMetadata.TryGetValue(addonId, out var addon))
            {
                addon = new WorkshopAddon(addonId, normalizedMount);
            }

            addon.IsLocal = true;
            addon.IsGmaFile = isGma;
            addon.LocalMountPath = normalizedMount;
            addon.NeedsTitleUpdate = false;

            if (EnableLocalAddonManagement &&
                string.IsNullOrWhiteSpace(addon.LocalManagedPath))
            {
                addon.LocalManagedPath = GetDefaultLocalManagedPath(addonId, isGma);
            }

            addon.IsEnabled = isGma ? File.Exists(normalizedMount) : Directory.Exists(normalizedMount);

            var dataPath = EnableLocalAddonManagement
                ? ResolveLocalDataPath(addon) ?? normalizedMount
                : normalizedMount;
            addon.FolderPath = dataPath;

            if (isGma)
            {
                if (File.Exists(dataPath))
                {
                    var fileInfo = new FileInfo(dataPath);
                    addon.Size = fileInfo.Length;
                    addon.LastUpdated = fileInfo.LastWriteTimeUtc;
                    ReadGmaMetadata(dataPath, addon);
                }
                else if (File.Exists(normalizedMount))
                {
                    var fileInfo = new FileInfo(normalizedMount);
                    addon.Size = fileInfo.Length;
                    addon.LastUpdated = fileInfo.LastWriteTimeUtc;
                    ReadGmaMetadata(normalizedMount, addon);
                }
            }
            else
            {
                if (Directory.Exists(dataPath))
                {
                    var dirInfo = new DirectoryInfo(dataPath);
                    addon.Size = await CalculateDirectorySizeAsync(dirInfo);
                    addon.LastUpdated = dirInfo.LastWriteTimeUtc;
                    PopulateLocalAddonMetadata(dataPath, addon);
                }
                else if (Directory.Exists(normalizedMount))
                {
                    var dirInfo = new DirectoryInfo(normalizedMount);
                    addon.Size = await CalculateDirectorySizeAsync(dirInfo);
                    addon.LastUpdated = dirInfo.LastWriteTimeUtc;
                    PopulateLocalAddonMetadata(normalizedMount, addon);
                }
            }

            if (string.IsNullOrWhiteSpace(addon.Title))
            {
                addon.Title = isGma
                    ? Path.GetFileNameWithoutExtension(normalizedMount)
                    : Path.GetFileName(normalizedMount);
            }

            configuration.AddonMetadata[addonId] = addon;
            return addon;
        }

        private void PopulateLocalAddonMetadata(string folderPath, WorkshopAddon addon)
        {
            if (!Directory.Exists(folderPath))
            {
                return;
            }

            ReadLocalAddonJson(folderPath, addon);

            if (string.IsNullOrWhiteSpace(addon.Title))
            {
                var gmaFiles = Directory.GetFiles(folderPath, "*.gma");
                if (gmaFiles.Length > 0)
                {
                    ReadGmaMetadata(gmaFiles[0], addon);
                }
            }
        }

        private void ReadLocalAddonJson(string folderPath, WorkshopAddon addon)
        {
            var jsonPath = Path.Combine(folderPath, "addon.json");
            try
            {
                var json = ReadBoundedUtf8Text(
                    jsonPath,
                    MaximumLocalAddonJsonBytes);
                var obj = JObject.Parse(json);

                var title = obj.Value<string>("title") ?? obj.Value<string>("name");
                if (!string.IsNullOrWhiteSpace(title))
                {
                    addon.Title = title.Trim();
                }

                var rawType = obj.Value<string>("type");
                var parsedType = string.IsNullOrWhiteSpace(rawType)
                    ? string.Empty
                    : rawType.Trim();

                var description = obj.Value<string>("description");
                if (!string.IsNullOrWhiteSpace(description))
                {
                    addon.Description = description.Trim();
                }

                var author = obj.Value<string>("author") ?? obj.Value<string>("creator");
                if (!string.IsNullOrWhiteSpace(author))
                {
                    addon.Author = author.Trim();
                }

                var tagsToken = obj["tags"];
                string[] parsedTags;
                if (tagsToken is JArray tagsArray)
                {
                    parsedTags = tagsArray
                        .Select(t => t?.ToString())
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .Select(t => t!.Trim())
                        .ToArray();
                }
                else if (tagsToken is JValue tagsValue && !string.IsNullOrWhiteSpace(tagsValue.ToString()))
                {
                    parsedTags = tagsValue.ToString()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(t => t.Trim())
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .ToArray();
                }
                else
                {
                    parsedTags = Array.Empty<string>();
                }

                var sourceLastWriteTimeUtc = File.GetLastWriteTimeUtc(jsonPath);
                addon.Type = parsedType;
                addon.Tags = parsedTags;
                addon.TypeMetadataStatus =
                    AddonClassificationMetadataStatus.Known;
                addon.TagsMetadataStatus =
                    AddonClassificationMetadataStatus.Known;
                addon.ClassificationSourceLastWriteTimeUtc =
                    sourceLastWriteTimeUtc;
            }
            catch (FileNotFoundException)
            {
                // Successful absence is authoritative: classifications previously
                // supplied by addon.json no longer exist.
                ClearLocalAddonJsonClassification(addon);
            }
            catch (Exception ex)
            {
                // A transient read/parse failure is not proof that the previous
                // classification disappeared. Preserve the values, but mark their
                // authority unknown until a successful scan can confirm them.
                addon.TypeMetadataStatus =
                    AddonClassificationMetadataStatus.Unknown;
                addon.TagsMetadataStatus =
                    AddonClassificationMetadataStatus.Unknown;
                errorHandler.HandleWarning($"Failed to read addon.json from {folderPath}: {ex.Message}", "ReadLocalAddonJson");
            }
        }

        private static void ClearLocalAddonJsonClassification(WorkshopAddon addon)
        {
            addon.Type = string.Empty;
            addon.Tags = Array.Empty<string>();
            addon.TypeMetadataStatus = AddonClassificationMetadataStatus.Known;
            addon.TagsMetadataStatus = AddonClassificationMetadataStatus.Known;
            addon.ClassificationSourceLastWriteTimeUtc = null;
        }

        private static string ReadBoundedUtf8Text(string path, int maximumBytes)
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > maximumBytes)
            {
                throw new InvalidDataException(
                    $"addon.json exceeds the {maximumBytes}-byte safety limit.");
            }

            using var content = new MemoryStream((int)stream.Length);
            var buffer = new byte[8192];
            var totalBytesRead = 0;
            while (true)
            {
                var remainingBeforeLimit = maximumBytes + 1 - totalBytesRead;
                if (remainingBeforeLimit <= 0)
                {
                    throw new InvalidDataException(
                        $"addon.json exceeds the {maximumBytes}-byte safety limit.");
                }

                var read = stream.Read(
                    buffer,
                    0,
                    Math.Min(buffer.Length, remainingBeforeLimit));
                if (read == 0)
                {
                    break;
                }

                totalBytesRead += read;
                if (totalBytesRead > maximumBytes)
                {
                    throw new InvalidDataException(
                        $"addon.json exceeds the {maximumBytes}-byte safety limit.");
                }

                content.Write(buffer, 0, read);
            }

            var json = new UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false,
                throwOnInvalidBytes: true).GetString(
                    content.GetBuffer(),
                    0,
                    totalBytesRead);
            return json.Length > 0 && json[0] == '\uFEFF'
                ? json.Substring(1)
                : json;
        }

        private static string NormalizeLocalPath(string path)
        {
            var full = Path.GetFullPath(path);
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        internal static bool IsPathWithinRoot(string? candidatePath, string? rootPath)
        {
            if (string.IsNullOrWhiteSpace(candidatePath) ||
                string.IsNullOrWhiteSpace(rootPath))
            {
                return false;
            }

            try
            {
                var candidateFullPath = Path.GetFullPath(candidatePath);
                var candidate = candidateFullPath.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                if (candidate.Length == 0)
                {
                    candidate = Path.GetPathRoot(candidateFullPath) ?? candidateFullPath;
                }

                var rootFullPath = Path.GetFullPath(rootPath);
                var root = rootFullPath.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                if (root.Length == 0)
                {
                    root = Path.GetPathRoot(rootFullPath) ?? rootFullPath;
                }

                if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                    candidate.Length <= root.Length)
                {
                    return false;
                }

                if (root[root.Length - 1] == Path.DirectorySeparatorChar ||
                    root[root.Length - 1] == Path.AltDirectorySeparatorChar)
                {
                    return true;
                }

                var boundary = candidate[root.Length];
                return boundary == Path.DirectorySeparatorChar ||
                       boundary == Path.AltDirectorySeparatorChar;
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is NotSupportedException ||
                ex is PathTooLongException)
            {
                return false;
            }
        }

        private string GetLocalAddonIdFromPath(string mountPath)
        {
            var normalized = NormalizeLocalPath(mountPath);
            foreach (var kvp in configuration.AddonMetadata)
            {
                var addon = kvp.Value;
                if (!addon.IsLocal || string.IsNullOrWhiteSpace(addon.LocalMountPath))
                {
                    continue;
                }

                if (string.Equals(NormalizeLocalPath(addon.LocalMountPath), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return kvp.Key;
                }
            }

            using var sha = SHA256.Create();
            var bytes = Encoding.UTF8.GetBytes(normalized.ToLowerInvariant());
            var hash = sha.ComputeHash(bytes);
            var hex = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            return $"local_{hex.Substring(0, 12)}";
        }

        private string? GetDefaultLocalManagedPath(string addonId, bool isGma)
        {
            var root = EnsureLocalManagedRootDirectory();
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            return isGma
                ? Path.Combine(root, $"{addonId}.gma")
                : Path.Combine(root, addonId);
        }

        private string? EnsureLocalManagedRootDirectory()
        {
            if (string.IsNullOrWhiteSpace(localManagedRootPath))
            {
                return null;
            }

            try
            {
                if (!Directory.Exists(localManagedRootPath))
                {
                    ValidatePath(localManagedRootPath, "localManagedRootPath");
                    Directory.CreateDirectory(localManagedRootPath);
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to create local addon manager directory: {ex.Message}", "LocalAddon");
                return null;
            }

            return localManagedRootPath;
        }

        private bool LocalAddonExistsOnDisk(WorkshopAddon addon)
        {
            var mountPath = ResolveLocalMountPath(addon);
            if (addon.IsGmaFile)
            {
                if (!string.IsNullOrWhiteSpace(mountPath) && File.Exists(mountPath))
                {
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(addon.LocalManagedPath) && File.Exists(addon.LocalManagedPath))
                {
                    return true;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(mountPath) && Directory.Exists(mountPath))
                {
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(addon.LocalManagedPath) && Directory.Exists(addon.LocalManagedPath))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsLocalMountPresent(WorkshopAddon addon)
        {
            var mountPath = ResolveLocalMountPath(addon);
            if (string.IsNullOrWhiteSpace(mountPath))
            {
                return false;
            }

            return addon.IsGmaFile ? File.Exists(mountPath) : Directory.Exists(mountPath);
        }

        internal string? ResolveLocalMountPath(WorkshopAddon addon)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(addon.LocalMountPath))
                {
                    var configuredMountPath = NormalizeLocalPath(addon.LocalMountPath);
                    return IsAllowedLocalMountPath(addon, configuredMountPath)
                        ? configuredMountPath
                        : null;
                }

                if (!string.IsNullOrWhiteSpace(addon.FolderPath))
                {
                    var candidate = NormalizeLocalPath(addon.FolderPath);
                    return IsAllowedLocalMountPath(addon, candidate)
                        ? candidate
                        : null;
                }
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is NotSupportedException ||
                ex is PathTooLongException)
            {
                return null;
            }

            return null;
        }

        private bool IsAllowedLocalMountPath(WorkshopAddon addon, string candidate)
        {
            if (!string.IsNullOrWhiteSpace(localAddonsPath) &&
                IsPathWithinRoot(candidate, localAddonsPath) &&
                !string.Equals(
                    NormalizeLocalPath(candidate),
                    NormalizeLocalPath(localAddonsPath),
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!addon.IsGmaFile || string.IsNullOrWhiteSpace(localRootGmaPath))
            {
                return false;
            }

            var candidateParent = Path.GetDirectoryName(candidate);
            return !string.IsNullOrWhiteSpace(candidateParent) &&
                   string.Equals(
                       NormalizeLocalPath(candidateParent),
                       NormalizeLocalPath(localRootGmaPath),
                       StringComparison.OrdinalIgnoreCase);
        }

        private string? ResolveLocalDataPath(WorkshopAddon addon)
        {
            if (!string.IsNullOrWhiteSpace(addon.LocalManagedPath))
            {
                if (addon.IsGmaFile && File.Exists(addon.LocalManagedPath))
                {
                    return addon.LocalManagedPath;
                }

                if (!addon.IsGmaFile && Directory.Exists(addon.LocalManagedPath))
                {
                    return addon.LocalManagedPath;
                }
            }

            if (!string.IsNullOrWhiteSpace(addon.LocalMountPath))
            {
                if (addon.IsGmaFile && File.Exists(addon.LocalMountPath))
                {
                    return addon.LocalMountPath;
                }

                if (!addon.IsGmaFile && Directory.Exists(addon.LocalMountPath))
                {
                    return addon.LocalMountPath;
                }
            }

            return addon.LocalManagedPath ?? addon.LocalMountPath;
        }

        private bool TryHandleLocalAddonToggle(string addonId, bool enable)
        {
            if (!IsLocalAddonId(addonId))
            {
                return false;
            }

            if (!EnableLocalAddonManagement)
            {
                if (Interlocked.Exchange(ref _localManagementDisabledNoticeLogged, 1) == 0)
                {
                    errorHandler.HandleInfo(
                        "Local addon management is disabled. Enable 'Local addons (experimental)' in settings to use local ON/OFF.",
                        "LocalAddon");
                }
                return true;
            }

            if (!configuration.AddonMetadata.TryGetValue(addonId, out var addon))
            {
                errorHandler.HandleWarning($"Local addon metadata not found: {addonId}", "LocalAddon");
                return true;
            }

            try
            {
                if (enable)
                {
                    EnableLocalAddon(addon);
                }
                else
                {
                    DisableLocalAddon(addon);
                }
            }
            catch (Exception ex)
            {
                var strictFailure = FindStrictLinkModeException(ex);
                if (strictFailure != null)
                {
                    throw strictFailure;
                }

                errorHandler.HandleError(ex,
                    $"Failed to {(enable ? "enable" : "disable")} local addon {addonId}",
                    ErrorSeverity.Warning);
            }

            return true;
        }

        private void EnableLocalAddon(WorkshopAddon addon)
        {
            if (addon == null || !addon.IsLocal)
            {
                return;
            }

            var mountPath = ResolveLocalMountPath(addon);
            if (string.IsNullOrWhiteSpace(mountPath))
            {
                errorHandler.HandleWarning($"Local addon {addon.Id} has no mount path; cannot enable.", "LocalAddon");
                return;
            }

            mountPath = NormalizeLocalPath(mountPath);
            addon.LocalMountPath = mountPath;

            if (addon.IsGmaFile)
            {
                EnableLocalGmaAddon(addon, mountPath);
            }
            else
            {
                EnableLocalFolderAddon(addon, mountPath);
            }

            addon.IsEnabled = IsLocalMountPresent(addon);
            addon.FolderPath = ResolveLocalDataPath(addon) ?? addon.FolderPath;
        }

        private void DisableLocalAddon(WorkshopAddon addon)
        {
            if (addon == null || !addon.IsLocal)
            {
                return;
            }

            var mountPath = ResolveLocalMountPath(addon);
            if (string.IsNullOrWhiteSpace(mountPath))
            {
                errorHandler.HandleWarning($"Local addon {addon.Id} has no mount path; cannot disable.", "LocalAddon");
                return;
            }

            mountPath = NormalizeLocalPath(mountPath);
            addon.LocalMountPath = mountPath;

            if (addon.IsGmaFile)
            {
                DisableLocalGmaAddon(addon, mountPath);
            }
            else
            {
                DisableLocalFolderAddon(addon, mountPath);
            }

            addon.IsEnabled = IsLocalMountPresent(addon);
            addon.FolderPath = ResolveLocalDataPath(addon) ?? addon.FolderPath;
        }

        private void EnableLocalFolderAddon(WorkshopAddon addon, string mountPath)
        {
            if (Directory.Exists(mountPath))
            {
                return;
            }

            var managedPath = addon.LocalManagedPath ?? GetDefaultLocalManagedPath(addon.Id, false);
            if (string.IsNullOrWhiteSpace(managedPath) || !Directory.Exists(managedPath))
            {
                errorHandler.HandleWarning($"Local addon {addon.Id} data not found; cannot enable.", "LocalAddon");
                return;
            }

            EnsureLocalMountParentDirectory(mountPath);
            ValidatePath(mountPath, "localMountPath");
            ValidatePath(managedPath, "localManagedPath");

            CreateLocalJunction(mountPath, managedPath);
            addon.LocalManagedPath = managedPath;
        }

        private void DisableLocalFolderAddon(WorkshopAddon addon, string mountPath)
        {
            if (!Directory.Exists(mountPath))
            {
                return;
            }

            try
            {
                if (junctionService.IsJunction(mountPath))
                {
                    junctionService.RemoveJunction(mountPath);
                    return;
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to inspect local junction for {addon.Id}: {ex.Message}", "LocalAddon");
            }

            var managedPath = addon.LocalManagedPath ?? GetDefaultLocalManagedPath(addon.Id, false);
            if (string.IsNullOrWhiteSpace(managedPath))
            {
                errorHandler.HandleWarning($"Local addon {addon.Id} manager path unavailable; cannot disable.", "LocalAddon");
                return;
            }

            var root = EnsureLocalManagedRootDirectory();
            if (string.IsNullOrWhiteSpace(root))
            {
                errorHandler.HandleWarning($"Local addon manager directory unavailable; cannot disable {addon.Id}.", "LocalAddon");
                return;
            }

            ValidatePath(mountPath, "localMountPath");
            ValidatePath(managedPath, "localManagedPath");

            if (Directory.Exists(managedPath))
            {
                MergeDirectories(mountPath, managedPath);
                Directory.Delete(mountPath, true);
            }
            else
            {
                MoveDirectoryWithFallback(addon.Id, mountPath, managedPath, "DisableLocalFolder");
            }

            addon.LocalManagedPath = managedPath;
        }

        private void EnableLocalGmaAddon(WorkshopAddon addon, string mountPath)
        {
            if (File.Exists(mountPath))
            {
                return;
            }

            var managedPath = addon.LocalManagedPath ?? GetDefaultLocalManagedPath(addon.Id, true);
            if (string.IsNullOrWhiteSpace(managedPath) || !File.Exists(managedPath))
            {
                errorHandler.HandleWarning($"Local addon {addon.Id} GMA not found; cannot enable.", "LocalAddon");
                return;
            }

            EnsureLocalMountParentDirectory(mountPath);
            ValidatePath(mountPath, "localMountPath");
            ValidatePath(managedPath, "localManagedPath");

            if (AreSameDrive(mountPath, managedPath))
            {
                if (!CreateHardLinkSafe(mountPath, managedPath))
                {
                    CopyFileForLinkFallback(addon.Id, managedPath, mountPath, "EnableLocalGma");
                }
            }
            else
            {
                CopyFileForLinkFallback(addon.Id, managedPath, mountPath, "EnableLocalGma");
            }

            addon.LocalManagedPath = managedPath;
        }

        private void DisableLocalGmaAddon(WorkshopAddon addon, string mountPath)
        {
            if (!File.Exists(mountPath))
            {
                return;
            }

            var managedPath = addon.LocalManagedPath ?? GetDefaultLocalManagedPath(addon.Id, true);
            if (string.IsNullOrWhiteSpace(managedPath))
            {
                errorHandler.HandleWarning($"Local addon {addon.Id} manager path unavailable; cannot disable.", "LocalAddon");
                return;
            }

            var root = EnsureLocalManagedRootDirectory();
            if (string.IsNullOrWhiteSpace(root))
            {
                errorHandler.HandleWarning($"Local addon manager directory unavailable; cannot disable {addon.Id}.", "LocalAddon");
                return;
            }

            ValidatePath(mountPath, "localMountPath");
            ValidatePath(managedPath, "localManagedPath");

            if (File.Exists(managedPath))
            {
                if (IsHardLink(mountPath, managedPath))
                {
                    File.Delete(mountPath);
                }
                else
                {
                    CopyFileForLinkFallback(addon.Id, mountPath, managedPath, "DisableLocalGma");
                    File.Delete(mountPath);
                }
            }
            else
            {
                MoveFileWithFallback(addon.Id, mountPath, managedPath, "DisableLocalGma");
            }

            addon.LocalManagedPath = managedPath;
        }

        private void EnsureLocalMountParentDirectory(string mountPath)
        {
            var parent = Path.GetDirectoryName(mountPath);
            if (string.IsNullOrWhiteSpace(parent))
            {
                return;
            }

            if (!Directory.Exists(parent))
            {
                ValidatePath(parent, "localMountParent");
                Directory.CreateDirectory(parent);
            }
        }

        private void CreateLocalJunction(string junctionPath, string targetPath)
        {
            try
            {
                if (Directory.Exists(junctionPath) && junctionService.IsJunction(junctionPath))
                {
                    var existingTarget = junctionService.GetJunctionTarget(junctionPath);
                    var normalizedTarget = Path.GetFullPath(targetPath);
                    if (string.Equals(existingTarget, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
            }
            catch
            {
                // Fall through and attempt creation; metrics will be recorded on success.
            }

            junctionService.CreateJunction(junctionPath, targetPath);
            linkMetricsContext.Value?.RecordJunction();
        }

        private void MoveDirectoryWithFallback(string addonId, string source, string destination, string context)
        {
            ValidatePath(source, "localMoveSource");
            ValidatePath(destination, "localMoveDestination");

            if (Directory.Exists(destination))
            {
                MergeDirectories(source, destination);
                Directory.Delete(source, true);
                return;
            }

            try
            {
                Directory.Move(source, destination);
            }
            catch (IOException)
            {
                CopyDirectory(addonId, source, destination, context);
                Directory.Delete(source, true);
            }
        }

        private void MoveFileWithFallback(string addonId, string source, string destination, string context)
        {
            ValidatePath(source, "localMoveSource");
            ValidatePath(destination, "localMoveDestination");

            if (File.Exists(destination))
            {
                File.Delete(destination);
            }

            try
            {
                File.Move(source, destination);
            }
            catch (IOException)
            {
                CopyFileForLinkFallback(addonId, source, destination, context);
                File.Delete(source);
            }
        }

        private void CopyDirectory(string addonId, string source, string destination, string context)
        {
            ValidatePath(source, "localCopySource");
            ValidatePath(destination, "localCopyDestination");

            if (!Directory.Exists(destination))
            {
                Directory.CreateDirectory(destination);
            }

            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            {
                var relativePath = dir.Substring(source.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var targetDir = Path.Combine(destination, relativePath);
                if (!Directory.Exists(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }
            }

            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var relativePath = file.Substring(source.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var destFile = Path.Combine(destination, relativePath);
                var destDir = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrWhiteSpace(destDir) && !Directory.Exists(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                CopyFileForLinkFallback(addonId, file, destFile, context);
            }
        }
        
    }
}
