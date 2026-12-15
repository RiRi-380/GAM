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
	        public void EnableAddon(string addonId)
	        {
	            if (TryHandleLocalAddonToggle(addonId, enable: true))
	            {
	                return;
	            }
	            if (!IsBulkStateUpdate)
	            {
	                InvalidateWorkshopScanCache();
	            }
	            if (IsBulkStateUpdate)
	            {
	                modeStrategy.EnableAddon(this, addonId);
	                return;
	            }

	            if (IsGmodCurrentlyRunning())
	            {
	                DeferRuntimeApplyIfGmodRunning(allowConflictSupersede: true);
	                throw new InvalidOperationException(
	                    $"Failed to persist enabled state for addon {addonId}.");
	            }

	            _runtimeReconcileGate.Wait();
	            try
	            {
	                modeStrategy.EnableAddon(this, addonId);
	            }
	            finally
	            {
	                _runtimeReconcileGate.Release();
	            }
	        }

	        internal void EnableAddonHard(string addonId)
	        {
            // Exception: if we removed a disabled stub, fall through to restore workshop/cache presence.
            if (!IsBulkStateUpdate)
            {
                if (!TryPersistSingleAddonRuntimeState(addonId, true, "EnableAddon"))
                {
                    throw new InvalidOperationException(
                        $"Failed to persist enabled state for addon {addonId}.");
                }
            }

            // Remove any legacy stub directory first (for backward compatibility)
            bool removedStub = RemoveDisabledStub(workshopPath, addonId);
            TryRestoreMovedAsideWorkshopFolder(addonId);
            
            // Check if this is a GMA file addon - both from metadata and runtime check
            var addonInfo = configuration.AddonMetadata.ContainsKey(addonId) ? configuration.AddonMetadata[addonId] : null;
            
            // Runtime check for GMA files in cache
            bool isGmaRuntime = IsGmaAddonRuntime(addonId);

            // Soft mode: only toggle addonnomount.txt / metadata (no filesystem operations)
            // Exception: if we removed a disabled stub, fall through to restore workshop/cache presence.
            if (DisableMode == DisableMode.Soft && !removedStub)
            {
                if (Interlocked.Exchange(ref _softModeNoFileOpsNoticeLogged, 1) == 0)
                {
                    errorHandler.HandleInfo(
                        "DisableMode=Soft: ON/OFF will only update garrysmod/cfg/addonnomount.txt (no workshop/cache file operations).",
                        "EnableAddon");
                }
                if (addonInfo != null)
                {
                    addonInfo.IsEnabled = true;
                    if (isGmaRuntime && !addonInfo.IsGmaFile)
                    {
                        addonInfo.IsGmaFile = true;
                    }
                }
                return;
            }
            
	            if (isGmaRuntime || (addonInfo != null && addonInfo.IsGmaFile))
	            {
                // GMAファイルがない場合は従来のジャンクション方式を使用
	                if (addonInfo != null && !addonInfo.IsGmaFile && isGmaRuntime)
	                {
	                    errorHandler.HandleWarning($"Addon {addonId} detected as GMA at runtime but metadata says otherwise. Updating metadata.", "EnableAddon");
	                    addonInfo.IsGmaFile = true;
	                }
	                
	                EnableGmaAddon(addonId);
	                if (addonInfo != null)
	                {
	                    addonInfo.IsEnabled = true;
	                }
	                return;
	            }

            string sourcePath = Path.Combine(addonsPath, addonId);
            string workshopAddonPath = Path.Combine(workshopPath, addonId);
            ValidatePath(sourcePath, "sourcePath");
            ValidatePath(workshopAddonPath, "workshopAddonPath");

            if (!Directory.Exists(sourcePath))
            {
                throw new DirectoryNotFoundException($"Addon not found: {addonId}");
            }

            // 新方式: 通常のディレクトリを作成し、中のGMAファイルだけハードリンク化
            string sourceGmaPath = Path.Combine(sourcePath, $"{addonId}.gma");
            
	            if (File.Exists(sourceGmaPath))
	            {
	                        // ジャンクションが既に存在する場合も、ターゲット整合性のためCreateJunctionに処理を委ねる
	                junctionService.CreateWorkshopAddonStructure(workshopPath, addonId, sourceGmaPath);
	            }
	            else
	            {
                // GMAファイルがない場合は従来のジャンクション方式を使用
                if (Directory.Exists(workshopAddonPath))
                {
                    if (!junctionService.IsJunction(workshopAddonPath))
                    {
                        // 実体フォルダが存在する場合、まず管理フォルダに移動
                        errorHandler.HandleWarning($"Found real folder instead of junction for addon {addonId}. Converting to managed addon.", "EnableAddon");
                        
                        string tempPath = workshopAddonPath + "_temp_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                        ValidatePath(tempPath, "tempPath");
                        Directory.Move(workshopAddonPath, tempPath);
                        
                        try
                        {
                            // 既存の管理フォルダとマージ
                            MergeDirectories(tempPath, sourcePath);
                            Directory.Delete(tempPath, true);
                        }
                        catch
                        {
                            // 失敗した場合は元に戻す
                            if (Directory.Exists(tempPath))
                            {
                                Directory.Move(tempPath, workshopAddonPath);
                            }
                            throw;
                        }
                    }
	                    else
	                    {
	                        // ジャンクションが既に存在する場合も、ターゲット整合性のためCreateJunctionに処理を委ねる
	                        }
	                }

	                CreateJunctionWithMetrics(workshopAddonPath, sourcePath);
	            }

            if (addonInfo != null)
            {
                addonInfo.IsEnabled = true;
                if (File.Exists(sourceGmaPath))
                {
                    addonInfo.IsGmaFile = true;
                }
            }
        }

        internal void EnableAddonSoft(string addonId)
        {
            if (!IsBulkStateUpdate)
            {
                if (!TryPersistSingleAddonRuntimeState(addonId, true, "EnableAddon"))
                {
                    throw new InvalidOperationException(
                        $"Failed to persist enabled state for addon {addonId}.");
                }
            }

            if (Interlocked.Exchange(ref _softModeNoFileOpsNoticeLogged, 1) == 0)
            {
                errorHandler.HandleInfo(
                    "DisableMode=Soft: ON/OFF will only update garrysmod/cfg/addonnomount.txt (no workshop/cache file operations).",
                    "EnableAddon");
            }

            var addonInfo = configuration.AddonMetadata.ContainsKey(addonId) ? configuration.AddonMetadata[addonId] : null;
            var isGmaRuntime = IsGmaAddonRuntime(addonId);
            if (addonInfo != null)
            {
                addonInfo.IsEnabled = true;
                if (isGmaRuntime)
                {
                    addonInfo.IsGmaFile = true;
                }
            }
        }

        public void DisableAddon(string addonId)
        {
            if (TryHandleLocalAddonToggle(addonId, enable: false))
            {
                return;
            }
            if (!IsBulkStateUpdate)
            {
                InvalidateWorkshopScanCache();
            }
            if (IsBulkStateUpdate)
            {
                modeStrategy.DisableAddon(this, addonId);
                return;
            }

            if (IsGmodCurrentlyRunning())
            {
                DeferRuntimeApplyIfGmodRunning(allowConflictSupersede: true);
                throw new InvalidOperationException(
                    $"Failed to persist disabled state for addon {addonId}.");
            }

            _runtimeReconcileGate.Wait();
            try
            {
                modeStrategy.DisableAddon(this, addonId);
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }
        }

        internal void DisableAddonHard(string addonId)
        {
            if (!IsBulkStateUpdate)
            {
                if (!TryPersistSingleAddonRuntimeState(addonId, false, "DisableAddon"))
                {
                    throw new InvalidOperationException(
                        $"Failed to persist disabled state for addon {addonId}.");
                }
            }

	            var runtimeIsGma = IsGmaAddonRuntime(addonId);
	            var addonInfo = configuration.AddonMetadata.ContainsKey(addonId) ? configuration.AddonMetadata[addonId] : null;
	            var isGmaAddon = runtimeIsGma || (addonInfo?.IsGmaFile ?? false);
	
	            if (addonInfo != null)
	            {
	                addonInfo.IsEnabled = false;
	                if (runtimeIsGma && !addonInfo.IsGmaFile)
	                {
	                    addonInfo.IsGmaFile = true;
	                    isGmaAddon = true;
	                }
	            }

	            if (DisableMode == DisableMode.Soft)
	            {
	                // ソフト無効化: ファイル構造は残し、addonnomount.txtとメタデータのみ更新
	                return;
	            }
	
	            // ハード無効化: 先にGMAの管理コピーを確保してから削除/移動する（戻らない問題の防止）
	            if (isGmaAddon)
	            {
	                try
	                {
	                    var managedGma = EnsureManagedGmaAvailable(addonId, addonInfo);
	                    if (managedGma == null)
	                    {
	                        errorHandler.HandleWarning(
	                            $"Hard disable skipped for addon {addonId} because no GMA source could be located; performed soft disable only. {BuildGmaSourceDiagnostics(addonId, addonInfo)}",
	                            "DisableAddon");
	                        return;
	                    }
	                }
	                catch (Exception ex)
	                {
	                    errorHandler.HandleWarning($"Failed to ensure managed GMA copy for addon {addonId}: {ex.Message}", "DisableAddon");
	                    return;
	                }
	            }
	

            // Remove legacy stub directories if they exist
            RemoveDisabledStub(workshopPath, addonId);

	            // Tear down workshop presence to keep state consistent while disabled
	            RemoveWorkshopPresence(addonId, isGmaAddon);

            // Leave a lightweight stub to discourage immediate Steam re-download
            CreateDisabledStub(workshopPath, addonId);
        }

        internal void DisableAddonSoft(string addonId)
        {
            if (!IsBulkStateUpdate)
            {
                if (!TryPersistSingleAddonRuntimeState(addonId, false, "DisableAddon"))
                {
                    throw new InvalidOperationException(
                        $"Failed to persist disabled state for addon {addonId}.");
                }
            }

            var runtimeIsGma = IsGmaAddonRuntime(addonId);
            var addonInfo = configuration.AddonMetadata.ContainsKey(addonId) ? configuration.AddonMetadata[addonId] : null;
            if (addonInfo != null)
            {
                addonInfo.IsEnabled = false;
                if (runtimeIsGma)
                {
                    addonInfo.IsGmaFile = true;
                }
            }
        }

	        private void EnableGmaAddon(string addonId)
	        {
            if (!IsBulkStateUpdate)
            {
                if (!TryPersistSingleAddonRuntimeState(addonId, true, "EnableGmaAddon"))
                {
                    throw new InvalidOperationException(
                        $"Failed to persist enabled state for GMA addon {addonId}.");
                }
            }
            
		            // Remove any legacy stub directory first (for backward compatibility)
		            RemoveDisabledStub(workshopPath, addonId);
		            TryRestoreMovedAsideWorkshopFolder(addonId);

		            var addonInfo = configuration.AddonMetadata.ContainsKey(addonId) ? configuration.AddonMetadata[addonId] : null;

			            // Soft mode: do not touch workshop/cache files; addonnomount.txt is enough.
			            if (DisableMode == DisableMode.Soft)
			            {
			                if (Interlocked.Exchange(ref _softModeNoFileOpsNoticeLogged, 1) == 0)
			                {
			                    errorHandler.HandleInfo(
			                        "DisableMode=Soft: ON/OFF will only update garrysmod/cfg/addonnomount.txt (no workshop/cache file operations).",
			                        "EnableGmaAddon");
			                }
			                if (addonInfo != null)
			                {
			                    addonInfo.IsEnabled = true;
			                    addonInfo.IsGmaFile = true;
			                }
		                return;
		            }
		
		            var sourceGmaPath = ResolveGmaSourcePath(addonId, addonInfo);
	            if (sourceGmaPath == null)
	            {
	                errorHandler.HandleWarning(
	                    $"GMA file for addon {addonId} could not be located; skipping enable operation. {BuildGmaSourceDiagnostics(addonId, addonInfo)}",
	                    "EnableGmaAddon");
	                return;
	            }
	
	            var managedGmaPath = EnsureManagedGmaAvailable(addonId, addonInfo, sourceGmaPath);
	            var primaryGmaPath = managedGmaPath ?? sourceGmaPath;
	
	            EnsureWorkshopStructureForGma(addonId, primaryGmaPath);
	            EnsureCacheStructureForGma(addonId, primaryGmaPath);

		            if (addonInfo != null)
		            {
		                addonInfo.IsEnabled = true;
		                addonInfo.IsGmaFile = true;
		            }
		        }

        private void EnsureWorkshopContentPresence(string addonId)
        {
            var addonInfo = configuration.AddonMetadata.ContainsKey(addonId) ? configuration.AddonMetadata[addonId] : null;
            bool isGmaAddon = addonInfo?.IsGmaFile ?? IsGmaAddonRuntime(addonId);

            if (isGmaAddon)
            {
                var sourcePath = ResolveGmaSourcePath(addonId, addonInfo);
                if (sourcePath != null)
                {
                    try
                    {
                        EnsureWorkshopStructureForGma(addonId, sourcePath);
                    }
                    catch (Exception ex)
                    {
                        errorHandler.HandleWarning($"Failed to ensure workshop structure for addon {addonId}: {ex.Message}", "EnsureWorkshopContentPresence");
                    }
                }
                return;
            }

            string managedPath = Path.Combine(addonsPath, addonId);
            ValidatePath(managedPath, "managedAddonPath");
            if (!Directory.Exists(managedPath))
            {
                return;
            }

            string workshopAddonPath = Path.Combine(workshopPath, addonId);
            ValidatePath(workshopAddonPath, "workshopAddonPath");

            if (!Directory.Exists(workshopAddonPath) || !junctionService.IsJunction(workshopAddonPath))
            {
                try
                {
                    CreateJunctionWithMetrics(workshopAddonPath, managedPath);
                }
                catch (Exception ex)
                {
                    errorHandler.HandleWarning($"Failed to ensure workshop junction for addon {addonId}: {ex.Message}", "EnsureWorkshopContentPresence");
                }
            }
        }

		        private string? ResolveGmaSourcePath(string addonId, WorkshopAddon? addonInfo)
		        {
		            var candidates = new List<string>();

		            if (addonInfo != null &&
		                !string.IsNullOrEmpty(addonInfo.FolderPath) &&
		                addonInfo.FolderPath.EndsWith(".gma", StringComparison.OrdinalIgnoreCase))
		            {
		                candidates.Add(addonInfo.FolderPath);
		            }

		            // Workshopの生データ（信頼できるソース）
		            candidates.Add(Path.Combine(workshopPath, addonId, $"{addonId}.gma"));
		            candidates.Add(Path.Combine(workshopPath, addonId, $"{addonId}.cache"));

		            // 管理フォルダ（優先）
		            if (!string.IsNullOrEmpty(gmodCacheAddonsPath))
		            {
		                candidates.Add(Path.Combine(gmodCacheAddonsPath, addonId + ".gma"));
		            }

		            candidates.Add(Path.Combine(addonsPath, addonId, $"{addonId}.gma"));
		            candidates.Add(Path.Combine(addonsPath, $"{addonId}.gma"));

		            // GModキャッシュ（最後の手段）
		            if (!string.IsNullOrEmpty(gmodCachePath))
		            {
		                candidates.Add(Path.Combine(gmodCachePath, addonId + ".gma"));
		                candidates.Add(Path.Combine(gmodCachePath, addonId + ".cache"));
		            }

		            string? best = null;
		            long bestLength = -1;

		            foreach (var candidate in candidates)
		            {
		                try
		                {
		                    ValidatePath(candidate, "gmaCandidatePath");
		                    if (!File.Exists(candidate))
		                    {
		                        continue;
		                    }

		                    if (!LooksLikeGmaFile(candidate))
		                    {
		                        continue;
		                    }

		                    var length = new FileInfo(candidate).Length;
		                    if (length > bestLength)
		                    {
		                        best = candidate;
		                        bestLength = length;
		                    }
		                }
		                catch
		                {
		                    // Ignore invalid candidate paths
		                }
		            }

		            return best;
		        }

                private string BuildGmaSourceDiagnostics(string addonId, WorkshopAddon? addonInfo)
                {
                    try
                    {
                        var candidates = new List<string>();

                        if (addonInfo != null &&
                            !string.IsNullOrEmpty(addonInfo.FolderPath) &&
                            addonInfo.FolderPath.EndsWith(".gma", StringComparison.OrdinalIgnoreCase))
                        {
                            candidates.Add(addonInfo.FolderPath);
                        }

                        candidates.Add(Path.Combine(workshopPath, addonId, $"{addonId}.gma"));
                        candidates.Add(Path.Combine(workshopPath, addonId, $"{addonId}.cache"));

                        if (!string.IsNullOrEmpty(gmodCacheAddonsPath))
                        {
                            candidates.Add(Path.Combine(gmodCacheAddonsPath, addonId + ".gma"));
                        }

                        candidates.Add(Path.Combine(addonsPath, addonId, $"{addonId}.gma"));
                        candidates.Add(Path.Combine(addonsPath, $"{addonId}.gma"));

                        if (!string.IsNullOrEmpty(gmodCachePath))
                        {
                            candidates.Add(Path.Combine(gmodCachePath, addonId + ".gma"));
                            candidates.Add(Path.Combine(gmodCachePath, addonId + ".cache"));
                        }

                        var unique = candidates
                            .Where(candidate => !string.IsNullOrWhiteSpace(candidate))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        var rows = new List<string>();
                        var headerBuffer = new byte[4];
                        foreach (var candidate in unique.Take(10))
                        {
                            try
                            {
                                ValidatePath(candidate, "gmaCandidatePath");
                                if (!File.Exists(candidate))
                                {
                                    rows.Add($"{candidate}: missing");
                                    continue;
                                }

                                long length;
                                try
                                {
                                    length = new FileInfo(candidate).Length;
                                }
                                catch
                                {
                                    length = -1;
                                }

                                string header = "????";
                                try
                                {
                                    using var stream = File.Open(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                                    int read = stream.Read(headerBuffer, 0, headerBuffer.Length);
                                    if (read == headerBuffer.Length)
                                    {
                                        header = $"{(char)headerBuffer[0]}{(char)headerBuffer[1]}{(char)headerBuffer[2]}{(char)headerBuffer[3]}";
                                    }
                                }
                                catch
                                {
                                    header = "readfail";
                                }

                                bool looksLikeGma = length >= 8 && header == "GMAD";
                                rows.Add($"{candidate}: len={length} header={header} gma={looksLikeGma}");
                            }
                            catch (Exception ex)
                            {
                                rows.Add($"{candidate}: invalid ({ex.GetType().Name})");
                            }
                        }

                        return "GMA candidates: " + string.Join(" | ", rows);
                    }
                    catch (Exception ex)
                    {
                        return $"GMA candidates: (failed to inspect: {ex.GetType().Name})";
                    }
                }

		        private bool LooksLikeGmaFile(string path)
		        {
		            try
		            {
		                ValidatePath(path, "gmaPath");
		                if (!File.Exists(path))
		                {
		                    return false;
		                }

		                var fileInfo = new FileInfo(path);
		                if (fileInfo.Length < 8)
		                {
		                    return false;
		                }

		                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		                Span<byte> header = stackalloc byte[4];
		                var read = stream.Read(header);
		                if (read != 4)
		                {
		                    return false;
		                }

		                return header[0] == (byte)'G' &&
		                       header[1] == (byte)'M' &&
		                       header[2] == (byte)'A' &&
		                       header[3] == (byte)'D';
		            }
		            catch
		            {
		                return false;
		            }
		        }
		
		        private string? EnsureManagedGmaAvailable(string addonId, WorkshopAddon? addonInfo, string? preferredSourcePath = null)
		        {
		            try
		            {
		                string managedGmaPath = Path.Combine(addonsPath, addonId, $"{addonId}.gma");
		
		                ValidatePath(managedGmaPath, "managedGmaPath");

		                long? managedLength = null;
		                if (File.Exists(managedGmaPath))
		                {
		                    if (LooksLikeGmaFile(managedGmaPath))
		                    {
		                        managedLength = new FileInfo(managedGmaPath).Length;
		                    }
		                    else
		                    {
		                        try
		                        {
		                            File.SetAttributes(managedGmaPath, FileAttributes.Normal);
		                        }
		                        catch (Exception ex)
		                        {
		                            errorHandler.HandleWarning(
		                                $"Failed to normalize attributes for invalid managed GMA {managedGmaPath}: {ex.Message}",
		                                "EnsureManagedGmaAvailable");
		                        }

		                        try
		                        {
		                            File.Delete(managedGmaPath);
		                        }
		                        catch (Exception ex)
		                        {
		                            errorHandler.HandleWarning(
		                                $"Failed to delete invalid managed GMA {managedGmaPath}: {ex.Message}",
		                                "EnsureManagedGmaAvailable");
		                        }
		                    }
		                }
		
		                string? source = null;
		                if (!string.IsNullOrEmpty(preferredSourcePath))
		                {
		                    try
		                    {
		                        ValidatePath(preferredSourcePath, "preferredSourcePath");
		                        if (LooksLikeGmaFile(preferredSourcePath))
		                        {
		                            source = preferredSourcePath;
		                        }
		                    }
		                    catch
		                    {
		                        // Ignore invalid preferred path
		                    }
		                }
		
		                source ??= ResolveGmaSourcePath(addonId, addonInfo);

		                // If we already have a valid managed copy and can't locate a better source, keep it.
		                if (string.IsNullOrEmpty(source) || !LooksLikeGmaFile(source))
		                {
		                    return managedLength.HasValue ? managedGmaPath : null;
		                }
		
		                if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(managedGmaPath), StringComparison.OrdinalIgnoreCase))
		                {
		                    return managedGmaPath;
		                }

		                var sourceLength = new FileInfo(source).Length;
		                if (managedLength.HasValue && managedLength.Value >= sourceLength)
		                {
		                    return managedGmaPath;
		                }
		
		                var managedDirectory = Path.GetDirectoryName(managedGmaPath);
		                if (!string.IsNullOrEmpty(managedDirectory) && !Directory.Exists(managedDirectory))
		                {
		                    Directory.CreateDirectory(managedDirectory);
		                }

		                if (File.Exists(managedGmaPath))
		                {
		                    try
		                    {
		                        File.SetAttributes(managedGmaPath, FileAttributes.Normal);
		                    }
		                    catch (Exception ex)
		                    {
		                        errorHandler.HandleWarning(
		                            $"Failed to normalize attributes for managed GMA {managedGmaPath}: {ex.Message}",
		                            "EnsureManagedGmaAvailable");
		                    }

		                    File.Delete(managedGmaPath);
		                }
		
                        if (AreSameDrive(source, managedGmaPath))
                        {
                            if (!CreateHardLinkSafe(managedGmaPath, source))
                            {
                                CopyFileForLinkFallback(addonId, source, managedGmaPath, "EnsureManagedGmaAvailable");
                            }
                        }
                        else
                        {
                            CopyFileForLinkFallback(addonId, source, managedGmaPath, "EnsureManagedGmaAvailable");
                        }

                        return managedGmaPath;
                    }
                    catch (Exception ex)
                    {
                        if (ex is StrictLinkModeException)
                        {
                            throw;
                        }

                        errorHandler.HandleWarning($"Failed to ensure managed GMA for addon {addonId}: {ex.Message}", "EnsureManagedGmaAvailable");
                        return null;
                    }
                }

	        private void EnsureGmaFileLinkedOrCopied(string addonId, string destinationPath, string sourceGmaPath, string context)
	        {
	            try
	            {
	                ValidatePath(sourceGmaPath, "sourceGmaPath");
	                ValidatePath(destinationPath, "destinationPath");
	
	                if (!LooksLikeGmaFile(sourceGmaPath))
	                {
	                    errorHandler.HandleWarning($"Source GMA for addon {addonId} is invalid or missing: {sourceGmaPath}", context);
	                    return;
	                }
	
	                var destinationDirectory = Path.GetDirectoryName(destinationPath);
	                if (!string.IsNullOrEmpty(destinationDirectory) && !Directory.Exists(destinationDirectory))
	                {
	                    Directory.CreateDirectory(destinationDirectory);
	                }
	
	                var sameDrive = AreSameDrive(sourceGmaPath, destinationPath);
	
	                if (File.Exists(destinationPath))
	                {
	                    bool isOk = false;
	                    if (LooksLikeGmaFile(destinationPath))
	                    {
	                        if (sameDrive)
	                        {
	                            isOk = IsHardLink(destinationPath, sourceGmaPath);
	                        }
	                        else
	                        {
	                            isOk = new FileInfo(destinationPath).Length == new FileInfo(sourceGmaPath).Length;
	                        }
	                    }
	
	                    if (isOk)
	                    {
	                        return;
	                    }
	
	                    try
	                    {
	                        File.SetAttributes(destinationPath, FileAttributes.Normal);
	                    }
	                    catch (Exception ex)
	                    {
	                        errorHandler.HandleWarning(
	                            $"Failed to normalize attributes for destination GMA {destinationPath}: {ex.Message}",
	                            context);
	                    }
	                    File.Delete(destinationPath);
	                }
	
                    if (sameDrive)
                    {
                        if (!CreateHardLinkSafe(destinationPath, sourceGmaPath))
                        {
                            if (!StrictLinkMode)
                            {
                                errorHandler.HandleWarning($"Failed to create hard link for {Path.GetFileName(destinationPath)}; copying file instead.", context);
                            }
                            CopyFileForLinkFallback(addonId, sourceGmaPath, destinationPath, context);
                        }
                    }
                    else
                    {
                        CopyFileForLinkFallback(addonId, sourceGmaPath, destinationPath, context);
                    }
                }
                catch (Exception ex)
                {
                    if (ex is StrictLinkModeException)
                    {
                        throw;
                    }

                    errorHandler.HandleWarning($"Failed to ensure GMA file for addon {addonId}: {ex.Message}", context);
                }
            }
	
	        private void EnsureCacheStructureForGma(string addonId, string sourceGmaPath)
	        {
	            if (string.IsNullOrEmpty(gmodCachePath))
	            {
	                return;
	            }
	
	            string cacheGmaPath = Path.Combine(gmodCachePath, $"{addonId}.gma");
	            ValidatePath(cacheGmaPath, "cacheGmaPath");
	
	            EnsureGmaFileLinkedOrCopied(addonId, cacheGmaPath, sourceGmaPath, "EnableGmaAddon");
	        }

        private void RemoveWorkshopPresence(string addonId, bool isGmaAddon)
        {
            string workshopAddonPath = Path.Combine(workshopPath, addonId);
            ValidatePath(workshopAddonPath, "workshopAddonPath");

            try
            {
                if (Directory.Exists(workshopAddonPath))
                {
                    if (junctionService.IsJunction(workshopAddonPath))
                    {
                        junctionService.RemoveJunction(workshopAddonPath);
                    }
                    else if (File.Exists(Path.Combine(workshopAddonPath, $"{addonId}.gma")))
                    {
                        // Hard link or copy case
                        var gmaFile = Path.Combine(workshopAddonPath, $"{addonId}.gma");
                        File.Delete(gmaFile);
                        // Clean up empty directory
                        if (!Directory.EnumerateFileSystemEntries(workshopAddonPath).Any())
                        {
                            Directory.Delete(workshopAddonPath, true);
                        }
                    }
                    else if (File.Exists(Path.Combine(workshopAddonPath, ".gam_disabled")))
                    {
                        Directory.Delete(workshopAddonPath, true);
                    }
                    else
                    {
                        // Unknown directory type: move aside to avoid Steam seeing active content
                        var backup = workshopAddonPath + "_disabled_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                        Directory.Move(workshopAddonPath, backup);
                    }
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to remove workshop entry for {addonId}: {ex.Message}", "RemoveWorkshopPresence");
            }

	            if (isGmaAddon)
	            {
	                try
	                {
	                    if (!string.IsNullOrEmpty(gmodCachePath))
	                    {
	                        var cacheGma = Path.Combine(gmodCachePath, $"{addonId}.gma");
	                        if (File.Exists(cacheGma))
                        {
                            File.Delete(cacheGma);
                        }

                        var cacheCache = Path.Combine(gmodCachePath, $"{addonId}.cache");
                        if (File.Exists(cacheCache) && LooksLikeGmaFile(cacheCache))
                        {
                            File.Delete(cacheCache);
                        }
                    }
                }
                catch (Exception ex)
                {
                    errorHandler.HandleWarning($"Failed to clean cache copy for {addonId}: {ex.Message}", "RemoveWorkshopPresence");
                }
            }
        }

        private void CreateDisabledStub(string workshopRoot, string addonId)
        {
            try
            {
                var stubPath = Path.Combine(workshopRoot, addonId);
                ValidatePath(stubPath, "stubPath");

                if (!Directory.Exists(stubPath))
                {
                    Directory.CreateDirectory(stubPath);
                }

                var markerPath = Path.Combine(stubPath, ".gam_disabled");
                File.WriteAllText(markerPath, "disabled by GmodAddonManager");
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to create disabled stub for addon {addonId}: {ex.Message}", "CreateDisabledStub");
            }
        }

        private void TryRestoreMovedAsideWorkshopFolder(string addonId)
        {
            try
            {
                string workshopAddonPath = Path.Combine(workshopPath, addonId);
                ValidatePath(workshopAddonPath, "workshopAddonPath");

                if (Directory.Exists(workshopAddonPath) && !File.Exists(Path.Combine(workshopAddonPath, ".gam_disabled")))
                {
                    return;
                }

                var candidates = new List<string>();
                candidates.AddRange(Directory.GetDirectories(workshopPath, addonId + "_disabled_*"));
                candidates.AddRange(Directory.GetDirectories(workshopPath, addonId + "_backup_*"));

                if (candidates.Count == 0)
                {
                    return;
                }

                string bestCandidate = candidates
                    .OrderByDescending(path =>
                    {
                        try { return Directory.GetLastWriteTimeUtc(path); } catch { return DateTime.MinValue; }
                    })
                    .First();

                RemoveDisabledStub(workshopPath, addonId);
                if (Directory.Exists(workshopAddonPath))
                {
                    return;
                }

                Directory.Move(bestCandidate, workshopAddonPath);
                errorHandler.HandleInfo(
                    $"Restored workshop folder for addon {addonId} from {Path.GetFileName(bestCandidate)}",
                    "RestoreWorkshopBackup");
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning(
                    $"Failed to restore workshop folder for addon {addonId}: {ex.Message}",
                    "RestoreWorkshopBackup");
            }
        }

	        private void EnsureWorkshopStructureForGma(string addonId, string sourceGmaPath)
	        {
	            ValidatePath(sourceGmaPath, "sourceGmaPath");

	            try
	            {
	                string addonDirectory = Path.Combine(workshopPath, addonId);
	                ValidatePath(addonDirectory, "addonDirectory");

	                if (!Directory.Exists(addonDirectory))
	                {
	                    Directory.CreateDirectory(addonDirectory);
	                }
	                else if (File.GetAttributes(addonDirectory).HasFlag(FileAttributes.ReparsePoint))
	                {
	                    // Ensure a normal directory for GMA-style workshop layout.
	                    try
	                    {
	                        if (junctionService.IsJunction(addonDirectory))
	                        {
	                            junctionService.RemoveJunction(addonDirectory);
	                        }
	                    }
	                    catch (Exception ex)
	                    {
	                        errorHandler.HandleWarning($"Failed to normalize workshop directory for addon {addonId}: {ex.Message}", "EnableGmaAddon");
	                    }

	                    if (!Directory.Exists(addonDirectory))
	                    {
	                        Directory.CreateDirectory(addonDirectory);
	                    }
	                }

	                string workshopGmaPath = Path.Combine(addonDirectory, $"{addonId}.gma");
	                ValidatePath(workshopGmaPath, "workshopGmaPath");

	                EnsureGmaFileLinkedOrCopied(addonId, workshopGmaPath, sourceGmaPath, "EnableGmaAddon");
	            }
	            catch (Exception ex)
	            {
	                errorHandler.HandleWarning($"Failed to ensure workshop GMA for addon {addonId}: {ex.Message}", "EnableGmaAddon");
	            }
	        }
        
        /// <summary>
        /// Remove stub directory before enabling an addon
        /// </summary>
        private bool RemoveDisabledStub(string workshopPath, string addonId)
        {
            bool removed = false;
            try
            {
                string stubPath = Path.Combine(workshopPath, addonId);
                string markerPath = Path.Combine(stubPath, ".gam_disabled");
                
                // Only remove if it's a GAM stub directory
                if (Directory.Exists(stubPath) && File.Exists(markerPath))
                {
                    foreach (var file in Directory.GetFiles(stubPath))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                        File.Delete(file);
                    }
                    
                    Directory.Delete(stubPath, true);
                    errorHandler.HandleInfo($"Removed stub directory for addon {addonId}", "RemoveDisabledStub");
                    removed = true;
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to remove stub for addon {addonId}: {ex.Message}", "RemoveDisabledStub");
                // Don't throw - continue with enable operation
            }
            return removed;
        }

    }
}
