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
        public bool AssetNameExists(string name)
        {
            return assetGroupService.NameExists(configuration, name);
        }

        private static void ThrowIfProtectedSystemAsset(string? assetId)
        {
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                throw new InvalidOperationException(
                    $"Protected system asset cannot be edited: {assetId}");
            }
        }

        /// <summary>
        /// In-memory staged asset rename. Callers are responsible for persisting
        /// via SaveConfigurationAsync / SaveConfigurationImmediatelyAsync.
        /// </summary>
        public void RenameAsset(string assetId, string newName)
        {
            ThrowIfProtectedSystemAsset(assetId);
            assetStatesGate.Wait();
            try
            {
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId && !a.IsSystem);
                if (asset == null)
                {
                    throw new InvalidOperationException($"Asset not found or is system asset: {assetId}");
                }

                var trimmed = NormalizeGamAssetName(newName);
                if (string.Equals(asset.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (assetGroupService.NameExists(
                        configuration,
                        trimmed,
                        exceptAssetId: asset.Id))
                {
                    throw new InvalidOperationException($"Asset name already exists: {trimmed}");
                }

                undoManager.RecordAction(new UndoAction(
                    UndoActionType.AssetRenamed,
                    $"Renamed asset '{asset.Name}' to '{trimmed}'")
                {
                    AssetId = asset.Id,
                    AssetName = trimmed,
                    PreviousAssetName = asset.Name
                });
                asset.Name = trimmed;
                Interlocked.Increment(ref _configMutationVersion);
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        public async Task SetAssetFavoriteAsync(string assetId, bool isFavorite)
        {
            RequireNoActiveTrial();
            ThrowIfProtectedSystemAsset(assetId);
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                using var tx = BeginConfigurationTransaction();
                var undoAction = assetGroupService.SetFavorite(
                    configuration,
                    AssetListEntryKind.Asset,
                    assetId,
                    isFavorite);
                if (undoAction == null)
                {
                    return;
                }

                try
                {
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, "Asset favorite change");
                    throw;
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        public string? ResolveAssetImagePath(Asset asset)
        {
            if (asset == null || string.IsNullOrWhiteSpace(asset.ImagePath))
            {
                return null;
            }

            try
            {
                var candidate = asset.ImagePath.Trim();
                var fullPath = Path.IsPathRooted(candidate)
                    ? candidate
                    : Path.Combine(managerPath, candidate);

                var ownedImageDirectory = Path.Combine(
                    managerPath,
                    AssetImageDirectoryName);
                if (!IsPathWithinRoot(fullPath, ownedImageDirectory))
                {
                    return null;
                }

                ValidatePath(fullPath, "assetImagePath");
                return Path.GetFullPath(fullPath);
            }
            catch
            {
                return null;
            }
        }

        public string? ResolveAssetGroupImagePath(AssetGroup group)
        {
            if (group == null || string.IsNullOrWhiteSpace(group.ImagePath))
            {
                return null;
            }

            try
            {
                var candidate = group.ImagePath.Trim();
                var fullPath = Path.IsPathRooted(candidate)
                    ? candidate
                    : Path.Combine(managerPath, candidate);
                var ownedImageDirectory = Path.Combine(
                    managerPath,
                    AssetImageDirectoryName);
                if (!IsPathWithinRoot(fullPath, ownedImageDirectory))
                {
                    return null;
                }

                ValidatePath(fullPath, "assetGroupImagePath");
                return Path.GetFullPath(fullPath);
            }
            catch
            {
                return null;
            }
        }

        public async Task<bool> ApplyAssetGroupEditAsync(
            string groupId,
            string newName,
            string? sourceImagePath,
            AssetImageCrop? crop,
            bool removeImage)
        {
            RequireNoActiveTrial();
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var group = configuration.AssetGroups.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, groupId, StringComparison.Ordinal));
                if (group == null)
                {
                    throw new InvalidOperationException($"Asset Group not found: {groupId}");
                }

                var normalizedName = NormalizeGamAssetName(newName);
                var nameChanged = !string.Equals(
                    group.Name,
                    normalizedName,
                    StringComparison.Ordinal);
                if (nameChanged && assetGroupService.NameExists(
                        configuration,
                        normalizedName,
                        exceptGroupId: group.Id))
                {
                    throw new InvalidOperationException(
                        $"Asset or Group name already exists: {normalizedName}");
                }

                var replacementImageBytes =
                    !removeImage && !string.IsNullOrWhiteSpace(sourceImagePath)
                        ? CreateAssetImagePngFromFile(sourceImagePath, crop)
                        : null;
                var previousImageReference = group.ImagePath;
                var previousImagePath = ResolveAssetGroupImagePath(group);
                var imageChanged =
                    replacementImageBytes != null ||
                    (removeImage &&
                     (!string.IsNullOrWhiteSpace(previousImageReference) ||
                      (!string.IsNullOrWhiteSpace(previousImagePath) &&
                       File.Exists(previousImagePath))));
                if (!nameChanged && !imageChanged)
                {
                    return false;
                }

                string? replacementImagePath = null;
                if (replacementImageBytes != null)
                {
                    replacementImagePath = Path.Combine(
                        GetAssetImageDirectory(),
                        $"group-{group.Id}.png");
                    ValidatePath(replacementImagePath, "assetGroupImagePath");
                }

                var fileSnapshots =
                    new Dictionary<string, (bool Exists, byte[]? Bytes, FileAttributes Attributes)>(
                        StringComparer.OrdinalIgnoreCase);
                foreach (var path in new[] { previousImagePath, replacementImagePath }
                             .Where(path => !string.IsNullOrWhiteSpace(path))
                             .Cast<string>()
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var exists = File.Exists(path);
                    fileSnapshots[path] = exists
                        ? (true, File.ReadAllBytes(path), File.GetAttributes(path))
                        : (false, null, FileAttributes.Normal);
                }

                var previousName = group.Name;
                UndoAction undoAction;
                using var tx = BeginConfigurationTransaction();
                try
                {
                    group.Name = normalizedName;
                    if (replacementImageBytes != null)
                    {
                        File.WriteAllBytes(replacementImagePath!, replacementImageBytes);
                        group.ImagePath = Path.Combine(
                            AssetImageDirectoryName,
                            $"group-{group.Id}.png");
                    }
                    else if (imageChanged)
                    {
                        if (!string.IsNullOrWhiteSpace(previousImagePath) &&
                            File.Exists(previousImagePath))
                        {
                            File.SetAttributes(previousImagePath, FileAttributes.Normal);
                            File.Delete(previousImagePath);
                        }
                        group.ImagePath = null;
                    }

                    var previousImageBytes =
                        !string.IsNullOrWhiteSpace(previousImagePath) &&
                        fileSnapshots.TryGetValue(previousImagePath, out var previousSnapshot) &&
                        previousSnapshot.Exists
                            ? previousSnapshot.Bytes
                            : null;
                    undoAction = new UndoAction(
                        imageChanged
                            ? UndoActionType.AssetGroupImageChanged
                            : UndoActionType.AssetGroupRenamed,
                        $"Edited Asset Group '{previousName}'")
                    {
                        GroupId = group.Id,
                        GroupName = group.Name,
                        PreviousGroupName = nameChanged ? previousName : null,
                        PreviousGroupImagePath = previousImageReference,
                        PreviousGroupImageBytes = previousImageBytes
                    };
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        "Asset Group edit",
                        () =>
                        {
                            group.Name = previousName;
                            group.ImagePath = previousImageReference;
                        });
                    RestoreImageFileSnapshotsSafely(fileSnapshots, "Asset Group edit");
                    throw;
                }

                undoManager.RecordAction(undoAction);
                return true;
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        public Task<bool> RenameAssetGroupAsync(string groupId, string newName)
        {
            return ApplyAssetGroupEditAsync(
                groupId,
                newName,
                sourceImagePath: null,
                crop: null,
                removeImage: false);
        }

        private void RestoreImageFileSnapshotsSafely(
            IReadOnlyDictionary<string, (bool Exists, byte[]? Bytes, FileAttributes Attributes)> snapshots,
            string operationName)
        {
            foreach (var snapshot in snapshots)
            {
                try
                {
                    if (!snapshot.Value.Exists)
                    {
                        if (File.Exists(snapshot.Key))
                        {
                            File.SetAttributes(snapshot.Key, FileAttributes.Normal);
                            File.Delete(snapshot.Key);
                        }
                        continue;
                    }

                    var directory = Path.GetDirectoryName(snapshot.Key);
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                    File.WriteAllBytes(snapshot.Key, snapshot.Value.Bytes!);
                    File.SetAttributes(snapshot.Key, snapshot.Value.Attributes);
                }
                catch (Exception rollbackEx)
                {
                    SafeLogWarning(
                        $"Failed to restore image file '{snapshot.Key}' after {operationName} error: {rollbackEx.Message}",
                        operationName);
                }
            }
        }

        /// <summary>
        /// In-memory staged asset image replacement. Callers are responsible for
        /// persisting configuration via SaveConfigurationAsync / SaveConfigurationImmediatelyAsync.
        /// </summary>
        public string SetAssetImage(string assetId, byte[] pngBytes)
        {
            ThrowIfProtectedSystemAsset(assetId);
            if (pngBytes == null || pngBytes.Length == 0)
            {
                throw new ArgumentException("Image data cannot be empty.", nameof(pngBytes));
            }

            assetStatesGate.Wait();
            try
            {
                var asset = configuration.Assets.FirstOrDefault(a =>
                    a.Id == assetId &&
                    (!a.IsSystem || a.Id == SubscribeSystemAssetId));
                if (asset == null)
                {
                    throw new InvalidOperationException($"Asset not found or is system asset: {assetId}");
                }

                var imageDir = GetAssetImageDirectory();
                var fileName = $"{assetId}.png";
                var fullPath = Path.Combine(imageDir, fileName);
                ValidatePath(fullPath, "assetImagePath");

                var previousPath = asset.ImagePath;
                byte[]? previousBytes = null;
                var resolvedPreviousPath = ResolveAssetImagePath(asset);
                if (!string.IsNullOrWhiteSpace(resolvedPreviousPath) && File.Exists(resolvedPreviousPath))
                {
                    previousBytes = File.ReadAllBytes(resolvedPreviousPath);
                }

                File.WriteAllBytes(fullPath, pngBytes);

                asset.ImagePath = Path.Combine(AssetImageDirectoryName, fileName);
                Interlocked.Increment(ref _configMutationVersion);
                undoManager.RecordAction(new UndoAction(
                    UndoActionType.AssetImageChanged,
                    $"Changed image for asset '{asset.Name}'")
                {
                    AssetId = asset.Id,
                    AssetName = asset.Name,
                    PreviousImagePath = previousPath,
                    PreviousImageBytes = previousBytes
                });
                return asset.ImagePath;
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        public string SetAssetImageFromFile(string assetId, string sourcePath, AssetImageCrop? crop)
        {
            return SetAssetImage(
                assetId,
                CreateAssetImagePngFromFile(sourcePath, crop));
        }

        private static byte[] CreateAssetImagePngFromFile(
            string sourcePath,
            AssetImageCrop? crop)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                throw new ArgumentException("Source path cannot be empty.", nameof(sourcePath));
            }

            if (!File.Exists(sourcePath))
            {
                throw new FileNotFoundException("Source image file not found.", sourcePath);
            }

            using var bitmap = DecodeBitmapFromFile(sourcePath);
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                throw new InvalidOperationException("Failed to decode image.");
            }

            var cropRect = NormalizeCropRect(crop, bitmap.Width, bitmap.Height);

            using var cropped = new SKBitmap(cropRect.Width, cropRect.Height, bitmap.ColorType, bitmap.AlphaType);
            if (!bitmap.ExtractSubset(cropped, cropRect))
            {
                throw new InvalidOperationException("Failed to crop image.");
            }

            using var resized = new SKBitmap(AssetImageOutputSize, AssetImageOutputSize, SKColorType.Rgba8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(resized))
            using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
            {
                canvas.Clear(SKColors.Transparent);
                var cornerRadius = AssetImageOutputSize * AssetImageCornerRadiusRatio;
                using var clipPath = new SKPath();
                clipPath.AddRoundRect(new SKRect(0, 0, AssetImageOutputSize, AssetImageOutputSize), cornerRadius, cornerRadius);
                canvas.ClipPath(clipPath, SKClipOperation.Intersect, true);

                var scale = Math.Min(
                    (float)AssetImageOutputSize / cropped.Width,
                    (float)AssetImageOutputSize / cropped.Height);
                var drawWidth = cropped.Width * scale;
                var drawHeight = cropped.Height * scale;
                var left = (AssetImageOutputSize - drawWidth) / 2f;
                var top = (AssetImageOutputSize - drawHeight) / 2f;

                canvas.DrawBitmap(
                    cropped,
                    new SKRect(left, top, left + drawWidth, top + drawHeight),
                    paint);
            }

            using var data = resized.Encode(SKEncodedImageFormat.Png, 100);
            if (data == null)
            {
                throw new InvalidOperationException("Failed to encode image.");
            }

            return data.ToArray();
        }

        public async Task<bool> ApplyAssetEditAsync(
            string assetId,
            string newName,
            string? sourceImagePath,
            AssetImageCrop? crop,
            bool removeImage)
        {
            RequireNoActiveTrial();
            ThrowIfProtectedSystemAsset(assetId);
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a =>
                    a.Id == assetId &&
                    (!a.IsSystem || a.Id == SubscribeSystemAssetId));
                if (asset == null)
                {
                    throw new InvalidOperationException($"Asset not found: {assetId}");
                }

                var normalizedName = asset.IsSystem
                    ? asset.Name
                    : NormalizeGamAssetName(newName);
                var nameChanged =
                    !asset.IsSystem &&
                    !string.Equals(
                        asset.Name,
                        normalizedName,
                        StringComparison.OrdinalIgnoreCase);
                if (nameChanged)
                {
                    if (assetGroupService.NameExists(
                            configuration,
                            normalizedName,
                            exceptAssetId: asset.Id))
                    {
                        throw new InvalidOperationException(
                            $"Asset name already exists: {normalizedName}");
                    }
                }

                var replacementImageBytes =
                    !removeImage && !string.IsNullOrWhiteSpace(sourceImagePath)
                        ? CreateAssetImagePngFromFile(sourceImagePath, crop)
                        : null;
                var previousImageReference = asset.ImagePath;
                var previousImagePath = ResolveAssetImagePath(asset);
                var imageChanged =
                    replacementImageBytes != null ||
                    (removeImage &&
                     (!string.IsNullOrWhiteSpace(previousImageReference) ||
                      (!string.IsNullOrWhiteSpace(previousImagePath) &&
                       File.Exists(previousImagePath))));
                if (!nameChanged && !imageChanged)
                {
                    return false;
                }

                string? replacementImagePath = null;
                if (replacementImageBytes != null)
                {
                    replacementImagePath = Path.Combine(
                        GetAssetImageDirectory(),
                        $"{asset.Id}.png");
                    ValidatePath(replacementImagePath, "assetImagePath");
                }

                var fileSnapshots =
                    new Dictionary<string, (bool Exists, byte[]? Bytes, FileAttributes Attributes)>(
                        StringComparer.OrdinalIgnoreCase);
                foreach (var path in new[] { previousImagePath, replacementImagePath }
                             .Where(path => !string.IsNullOrWhiteSpace(path))
                             .Cast<string>()
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var exists = File.Exists(path);
                    fileSnapshots[path] = exists
                        ? (true, File.ReadAllBytes(path), File.GetAttributes(path))
                        : (false, null, FileAttributes.Normal);
                }

                var previousName = asset.Name;
                UndoAction undoAction;
                using var tx = BeginConfigurationTransaction();
                try
                {
                    if (nameChanged)
                    {
                        asset.Name = normalizedName;
                    }

                    if (replacementImageBytes != null)
                    {
                        File.WriteAllBytes(replacementImagePath!, replacementImageBytes);
                        asset.ImagePath = Path.Combine(
                            AssetImageDirectoryName,
                            $"{asset.Id}.png");
                    }
                    else if (imageChanged)
                    {
                        if (!string.IsNullOrWhiteSpace(previousImagePath) &&
                            File.Exists(previousImagePath))
                        {
                            File.SetAttributes(previousImagePath, FileAttributes.Normal);
                            File.Delete(previousImagePath);
                        }
                        asset.ImagePath = null;
                    }

                    var previousImageBytes =
                        !string.IsNullOrWhiteSpace(previousImagePath) &&
                        fileSnapshots.TryGetValue(previousImagePath, out var previousSnapshot) &&
                        previousSnapshot.Exists
                            ? previousSnapshot.Bytes
                            : null;
                    undoAction = new UndoAction(
                        UndoActionType.AssetEdited,
                        $"Edited asset '{previousName}'")
                    {
                        AssetId = asset.Id,
                        AssetName = asset.Name,
                        PreviousAssetName = previousName,
                        PreviousImagePath = previousImageReference,
                        PreviousImageBytes = previousImageBytes,
                        AssetNameChanged = nameChanged,
                        AssetImageChanged = imageChanged
                    };
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        "Asset edit",
                        () =>
                        {
                            asset.Name = previousName;
                            asset.ImagePath = previousImageReference;
                        });
                    RestoreImageFileSnapshotsSafely(fileSnapshots, "Asset edit");
                    throw;
                }

                undoManager.RecordAction(undoAction);
                return true;
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        /// <summary>
        /// In-memory staged asset image removal. Callers are responsible for persisting
        /// configuration via SaveConfigurationAsync / SaveConfigurationImmediatelyAsync.
        /// </summary>
        public void RemoveAssetImage(string assetId)
        {
            ThrowIfProtectedSystemAsset(assetId);
            assetStatesGate.Wait();
            try
            {
                var asset = configuration.Assets.FirstOrDefault(a =>
                    a.Id == assetId && (!a.IsSystem || a.Id == SubscribeSystemAssetId));
                if (asset == null)
                {
                    throw new InvalidOperationException($"Asset not found or is system asset: {assetId}");
                }

                var existingPath = ResolveAssetImagePath(asset);
                byte[]? previousBytes = null;
                if (!string.IsNullOrWhiteSpace(existingPath) && File.Exists(existingPath))
                {
                    previousBytes = File.ReadAllBytes(existingPath);
                    File.SetAttributes(existingPath, FileAttributes.Normal);
                    File.Delete(existingPath);
                }

                var previousPath = asset.ImagePath;
                asset.ImagePath = null;
                Interlocked.Increment(ref _configMutationVersion);
                undoManager.RecordAction(new UndoAction(
                    UndoActionType.AssetImageChanged,
                    $"Removed image from asset '{asset.Name}'")
                {
                    AssetId = asset.Id,
                    AssetName = asset.Name,
                    PreviousImagePath = previousPath,
                    PreviousImageBytes = previousBytes
                });
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        private string GetAssetImageDirectory()
        {
            EnsureDataDirectory();
            var imageDir = Path.Combine(managerPath, AssetImageDirectoryName);
            ValidatePath(imageDir, "assetImageDirectory");
            if (!Directory.Exists(imageDir))
            {
                Directory.CreateDirectory(imageDir);
            }
            return imageDir;
        }

        private static SKBitmap? DecodeBitmapFromFile(string path)
        {
            using var stream = File.OpenRead(path);
            using var codec = SKCodec.Create(stream);
            if (codec == null)
            {
                return null;
            }

            var info = codec.Info;
            ValidateAssetImageDecodeInfo(info);
            var bitmap = new SKBitmap(info.Width, info.Height, info.ColorType, info.AlphaType);
            var result = codec.GetPixels(info, bitmap.GetPixels());
            if (result == SKCodecResult.Success || result == SKCodecResult.IncompleteInput)
            {
                return bitmap;
            }

            bitmap.Dispose();
            return null;
        }

        internal static void ValidateAssetImageDecodeInfo(SKImageInfo info)
        {
            if (info.Width <= 0 || info.Height <= 0)
            {
                throw new InvalidOperationException("The source image has invalid dimensions.");
            }

            if (info.Width > GamAssetDocumentImageNormalizer.MaximumDimension ||
                info.Height > GamAssetDocumentImageNormalizer.MaximumDimension)
            {
                throw new InvalidOperationException(
                    $"The source image exceeds the {GamAssetDocumentImageNormalizer.MaximumDimension}-pixel dimension limit.");
            }

            var pixelCount = (long)info.Width * info.Height;
            if (pixelCount > GamAssetDocumentImageNormalizer.MaximumPixelCount ||
                info.BytesPerPixel <= 0 ||
                info.BytesSize64 > GamAssetDocumentImageNormalizer.MaximumDecodedBytes)
            {
                throw new InvalidOperationException(
                    "The source image is too large to decode safely.");
            }
        }

        private static SKRectI NormalizeCropRect(AssetImageCrop? crop, int width, int height)
        {
            if (width <= 0 || height <= 0)
            {
                return new SKRectI(0, 0, Math.Max(1, width), Math.Max(1, height));
            }

            var xNorm = crop?.X ?? 0;
            var yNorm = crop?.Y ?? 0;
            var wNorm = crop?.Width ?? 1;
            var hNorm = crop?.Height ?? 1;

            xNorm = Math.Clamp(xNorm, 0, 1);
            yNorm = Math.Clamp(yNorm, 0, 1);
            wNorm = Math.Clamp(wNorm, 0, 1);
            hNorm = Math.Clamp(hNorm, 0, 1);

            var x = (int)Math.Round(xNorm * width);
            var y = (int)Math.Round(yNorm * height);
            var w = (int)Math.Round(wNorm * width);
            var h = (int)Math.Round(hNorm * height);

            if (w <= 0 || h <= 0)
            {
                x = 0;
                y = 0;
                w = width;
                h = height;
            }

            if (x < 0) x = 0;
            if (y < 0) y = 0;
            if (x + w > width) w = width - x;
            if (y + h > height) h = height - y;

            if (w <= 0 || h <= 0)
            {
                x = 0;
                y = 0;
                w = width;
                h = height;
            }

            return new SKRectI(x, y, x + w, y + h);
        }

    }
}
