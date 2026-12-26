using System.Globalization;
using System.IO;
using System.IO.Compression;
using AsistenteFotosAndroid.Models;
using MediaDevices;

namespace AsistenteFotosAndroid.Services;

public class BackupService
{
    public const string MemesReviewFolderName = "Fotos para eliminar (revisar antes)";
    private static readonly CultureInfo SpanishCulture = new("es-ES");

    public List<DestinationDriveOption> GetSuggestedDestinations(string suggestedFolderName)
    {
        var list = new List<DestinationDriveOption>();
        string folderName = string.IsNullOrWhiteSpace(suggestedFolderName) ? "Copia - Mi Móvil" : suggestedFolderName;

        // 1. Default: Windows Pictures\<Copia - Nombre del Móvil>
        string picturesDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        string defaultPath = Path.Combine(picturesDir, folderName);
        ulong pcFree = GetFreeBytesForPath(picturesDir);

        list.Add(new DestinationDriveOption
        {
            Title = "En este ordenador (Recomendado)",
            Subtitle = $"{defaultPath}  ·  {DetectedPhoneInfo.FormatBytes(pcFree)} libres",
            FullPath = defaultPath,
            Icon = "💻",
            FreeBytes = pcFree
        });

        // 2. Check external USB drives / pendrives
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType != DriveType.Removable && drive.DriveType != DriveType.Fixed) continue;

                string root = drive.RootDirectory.FullName;
                if (defaultPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;

                if (drive.DriveType == DriveType.Removable || drive.TotalFreeSpace > 1024L * 1024 * 1024)
                {
                    string label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                        ? (drive.DriveType == DriveType.Removable ? "Pendrive USB" : $"Disco ({drive.Name.TrimEnd('\\')})")
                        : $"{drive.VolumeLabel} ({drive.Name.TrimEnd('\\')})";

                    string target = Path.Combine(root, folderName);
                    ulong free = (ulong)Math.Max(0, drive.AvailableFreeSpace);

                    list.Add(new DestinationDriveOption
                    {
                        Title = label,
                        Subtitle = $"{target}  ·  {DetectedPhoneInfo.FormatBytes(free)} libres",
                        FullPath = target,
                        Icon = drive.DriveType == DriveType.Removable ? "💾" : "🗄️",
                        FreeBytes = free
                    });
                }
            }
        }
        catch { }

        return list;
    }

    public static ulong GetFreeBytesForPath(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                    return (ulong)Math.Max(0, drive.AvailableFreeSpace);
            }
        }
        catch { }
        return 0;
    }

    public Task<BackupResult> CopySelectedAsync(
        string deviceId,
        List<MediaCategoryGroup> selectedCategories,
        string destinationRoot,
        BackupOptions options,
        IProgress<BackupProgress>? progress,
        CancellationToken ct,
        Action<string, ulong, string>? onFileVerified = null)
    {
        return Task.Run(async () =>
        {
            var result = new BackupResult
            {
                DestinationRoot = destinationRoot,
                MemesReviewFolder = Path.Combine(destinationRoot, MemesReviewFolderName)
            };

            // Process Camera first so high-res camera photos always win over compressed WhatsApp duplicates
            var workList = selectedCategories
                .Where(c => c.IsSelected)
                .OrderBy(c => c.CategoryType)
                .SelectMany(c => c.ItemsToCopy.Select(item => (Category: c, Item: item)))
                .ToList();

            int total = workList.Count;
            if (total == 0)
                return result;

            Directory.CreateDirectory(destinationRoot);

            var phoneDevices = MediaDevice.GetDevices().Where(UsbAndroidDetector.IsRealPortablePhoneDevice).ToList();
            var device = phoneDevices.FirstOrDefault(d => d.DeviceId == deviceId)
                         ?? phoneDevices.FirstOrDefault();

            if (device == null)
            {
                result.Errors.Add("No se ha encontrado el móvil conectado.");
                return result;
            }

            var analyzer = new SmartMediaAnalyzer();
            var seenSha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var seenDHashes = new List<(ulong Hash, string LocalPath)>();
            if (options.SkipDuplicates)
                SessionCheckpointService.LoadHashCache(destinationRoot, seenSha256, seenDHashes);

            try
            {
                device.Connect();
                int completed = 0;

                foreach (var (category, item) in workList)
                {
                    if (ct.IsCancellationRequested)
                    {
                        result.WasCancelled = true;
                        break;
                    }

                    progress?.Report(new BackupProgress
                    {
                        CompletedCount = completed,
                        TotalCount = total,
                        CurrentFileName = item.FileName,
                        CurrentCategoryTitle = category.Title,
                        StatusMessage = $"Procesando {completed + 1} de {total}: {item.FileName}"
                    });

                    try
                    {
                        // 1. Instant pre-download filter: GIFs & stickers
                        if (options.SkipWhatsAppGifsAndStickers && SmartMediaAnalyzer.IsGifOrSticker(item))
                        {
                            result.SkippedGifsStickersCount++;
                            completed++;
                            continue;
                        }

                        string normalDir = BuildTargetDirectory(destinationRoot, item, options.SeparateVideosSubfolder);
                        string safeName = SanitizeFileName(item.FileName);
                        string normalPath = Path.Combine(normalDir, safeName);
                        string memeCandidatePath = Path.Combine(result.MemesReviewFolder, safeName);

                        // 2. Incremental check: already saved on PC before?
                        string? existingMatch = FindExistingMatch(normalPath, memeCandidatePath, item.SizeBytes);
                        if (existingMatch != null)
                        {
                            if (options.SkipDuplicates)
                            {
                                RegisterKnownFile(existingMatch, item, seenSha256, seenDHashes);
                            }

                            result.SkippedAlreadySavedCount++;
                            result.VerifiedItems.Add(new VerifiedCopiedItem
                            {
                                SourceItem = item,
                                LocalPath = existingMatch
                            });
                            completed++;
                            continue;
                        }

                        // 3. Safe download to temporary file + size verification
                        string tempPath = Path.Combine(destinationRoot, $".byp_tmp_{Guid.NewGuid():N}{Path.GetExtension(safeName)}");
                        try
                        {
                            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                device.DownloadFile(item.RemotePath, fs);
                                fs.Flush();
                            }

                            var written = new FileInfo(tempPath);
                            bool sizeValid = written.Exists && written.Length > 0 &&
                                             (item.SizeBytes == 0 || (ulong)written.Length == item.SizeBytes);

                            if (!sizeValid)
                            {
                                SafeDeleteFile(tempPath);
                                result.FailedCount++;
                                result.Errors.Add($"No se pudo verificar el tamaño de {item.FileName}");
                                completed++;
                                continue;
                            }

                            // 4. Smart Duplicate Detection (Exact SHA-256 + Visual dHash)
                            string? sha = null;
                            ulong? dHash = null;

                            if (options.SkipDuplicates)
                            {
                                sha = SmartMediaAnalyzer.ComputeSha256(tempPath);
                                if (seenSha256.TryGetValue(sha, out string? existingExactPath))
                                {
                                    SafeDeleteFile(tempPath);
                                    result.SkippedDuplicatesCount++;
                                    result.VerifiedItems.Add(new VerifiedCopiedItem
                                    {
                                        SourceItem = item,
                                        LocalPath = existingExactPath
                                    });
                                    completed++;
                                    continue;
                                }

                                if (!item.IsVideo && !item.IsDocument && SmartMediaAnalyzer.CanAnalyzeImage(tempPath))
                                {
                                    dHash = SmartMediaAnalyzer.ComputeDHash(tempPath);
                                    if (dHash.HasValue)
                                    {
                                        string? visualMatch = FindVisualDuplicate(dHash.Value, seenDHashes);
                                        if (visualMatch != null)
                                        {
                                            SafeDeleteFile(tempPath);
                                            result.SkippedDuplicatesCount++;
                                            result.VerifiedItems.Add(new VerifiedCopiedItem
                                            {
                                                SourceItem = item,
                                                LocalPath = visualMatch
                                            });
                                            completed++;
                                            continue;
                                        }
                                    }
                                }
                            }

                            // 5. Refine real photo date from EXIF if available (fixes Windows copy-date issue!)
                            DateTime realDate = item.DateTaken;
                            if (!item.IsVideo && !item.IsDocument)
                            {
                                DateTime? exifDate = SmartMediaAnalyzer.TryReadExifDateTaken(tempPath);
                                if (exifDate.HasValue)
                                {
                                    realDate = exifDate.Value;
                                    item.DateTaken = realDate;
                                    normalDir = BuildTargetDirectory(destinationRoot, item, options.SeparateVideosSubfolder);
                                }
                            }

                            // 6. WhatsApp Meme / "Buenos días" separation (ONLY for WhatsApp images!)
                            bool isMeme = false;
                            if (options.SeparateWhatsAppMemes &&
                                item.Category == MediaCategoryType.WhatsApp &&
                                !item.IsVideo && !item.IsDocument)
                            {
                                isMeme = await analyzer.IsLikelyWhatsAppMemeAsync(tempPath);
                            }

                            string finalDir = isMeme ? result.MemesReviewFolder : normalDir;
                            Directory.CreateDirectory(finalDir);
                            string finalPath = Path.Combine(finalDir, safeName);
                            if (File.Exists(finalPath))
                                finalPath = GetUniqueFilePath(finalDir, safeName);

                            File.Move(tempPath, finalPath, overwrite: true);
                            ApplyRealTimestamps(finalPath, realDate);

                            if (options.SkipDuplicates)
                            {
                                if (sha != null) seenSha256[sha] = finalPath;
                                if (dHash.HasValue) seenDHashes.Add((dHash.Value, finalPath));
                            }

                            if (isMeme)
                                result.SeparatedMemesCount++;

                            result.CopiedCount++;
                            result.CopiedBytes += (ulong)written.Length;
                            result.VerifiedItems.Add(new VerifiedCopiedItem
                            {
                                SourceItem = item,
                                LocalPath = finalPath
                            });
                            onFileVerified?.Invoke(finalPath, (ulong)written.Length, item.FileName);

                            if (options.SkipDuplicates && result.CopiedCount % 50 == 0)
                                SessionCheckpointService.SaveHashCache(destinationRoot, seenSha256, seenDHashes);
                        }
                        catch
                        {
                            SafeDeleteFile(tempPath);
                            throw;
                        }
                    }
                    catch (Exception ex)
                    {
                        result.FailedCount++;
                        result.Errors.Add($"{item.FileName}: {ex.Message}");
                    }

                    completed++;
                }

                progress?.Report(new BackupProgress
                {
                    CompletedCount = completed,
                    TotalCount = total,
                    StatusMessage = result.WasCancelled ? "Copia detenida por el usuario." : "¡Copia completada!"
                });
            }
            finally
            {
                if (options.SkipDuplicates && seenSha256.Count > 0)
                    SessionCheckpointService.SaveHashCache(destinationRoot, seenSha256, seenDHashes);
                try { if (device.IsConnected) device.Disconnect(); } catch { }
            }

            return result;
        }, ct);
    }

    public Task<BackupResult> OrganizeLocalFoldersAsync(
        List<MediaCategoryGroup> selectedCategories,
        string destinationRoot,
        BackupOptions options,
        IProgress<BackupProgress>? progress,
        CancellationToken ct,
        Action<string, ulong, string>? onFileVerified = null)
    {
        return Task.Run(async () =>
        {
            var result = new BackupResult
            {
                DestinationRoot = destinationRoot,
                MemesReviewFolder = Path.Combine(destinationRoot, MemesReviewFolderName)
            };

            var workList = selectedCategories
                .Where(c => c.IsSelected)
                .OrderBy(c => c.CategoryType)
                .SelectMany(c => c.ItemsToCopy.Select(item => (Category: c, Item: item)))
                .ToList();

            int total = workList.Count;
            if (total == 0)
                return result;

            Directory.CreateDirectory(destinationRoot);

            var analyzer = new SmartMediaAnalyzer();
            var seenSha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var seenDHashes = new List<(ulong Hash, string LocalPath)>();
            if (options.SkipDuplicates)
                SessionCheckpointService.LoadHashCache(destinationRoot, seenSha256, seenDHashes);

            int completed = 0;
            foreach (var (category, item) in workList)
            {
                if (ct.IsCancellationRequested)
                {
                    result.WasCancelled = true;
                    break;
                }

                progress?.Report(new BackupProgress
                {
                    CompletedCount = completed,
                    TotalCount = total,
                    CurrentFileName = item.FileName,
                    CurrentCategoryTitle = category.Title,
                    StatusMessage = $"Organizando {completed + 1} de {total}: {item.FileName}"
                });

                try
                {
                    if (!File.Exists(item.RemotePath))
                    {
                        result.FailedCount++;
                        completed++;
                        continue;
                    }

                    // 1. Instant filter: GIFs & stickers
                    if (options.SkipWhatsAppGifsAndStickers && SmartMediaAnalyzer.IsGifOrSticker(item))
                    {
                        result.SkippedGifsStickersCount++;
                        completed++;
                        continue;
                    }

                    string normalDir = BuildTargetDirectory(destinationRoot, item, options.SeparateVideosSubfolder);
                    string safeName = SanitizeFileName(item.FileName);
                    string normalPath = Path.Combine(normalDir, safeName);
                    string memeCandidatePath = Path.Combine(result.MemesReviewFolder, safeName);

                    // 2. Already saved in destination before?
                    string? existingMatch = FindExistingMatch(normalPath, memeCandidatePath, item.SizeBytes);
                    if (existingMatch != null)
                    {
                        if (options.SkipDuplicates)
                            RegisterKnownFile(existingMatch, item, seenSha256, seenDHashes);

                        result.SkippedAlreadySavedCount++;
                        result.VerifiedItems.Add(new VerifiedCopiedItem { SourceItem = item, LocalPath = existingMatch });
                        completed++;
                        continue;
                    }

                    // 3. Duplicate check directly on local source file (super fast!)
                    string? sha = null;
                    ulong? dHash = null;

                    if (options.SkipDuplicates)
                    {
                        sha = SmartMediaAnalyzer.ComputeSha256(item.RemotePath);
                        if (seenSha256.TryGetValue(sha, out string? existingExact))
                        {
                            result.SkippedDuplicatesCount++;
                            result.VerifiedItems.Add(new VerifiedCopiedItem { SourceItem = item, LocalPath = existingExact });
                            completed++;
                            continue;
                        }

                        if (!item.IsVideo && !item.IsDocument && SmartMediaAnalyzer.CanAnalyzeImage(item.RemotePath))
                        {
                            dHash = SmartMediaAnalyzer.ComputeDHash(item.RemotePath);
                            if (dHash.HasValue)
                            {
                                string? visualMatch = FindVisualDuplicate(dHash.Value, seenDHashes);
                                if (visualMatch != null)
                                {
                                    result.SkippedDuplicatesCount++;
                                    result.VerifiedItems.Add(new VerifiedCopiedItem { SourceItem = item, LocalPath = visualMatch });
                                    completed++;
                                    continue;
                                }
                            }
                        }
                    }

                    // 4. WhatsApp Meme / "Buenos días" check
                    bool isMeme = false;
                    if (options.SeparateWhatsAppMemes &&
                        item.Category == MediaCategoryType.WhatsApp &&
                        !item.IsVideo && !item.IsDocument)
                    {
                        isMeme = await analyzer.IsLikelyWhatsAppMemeAsync(item.RemotePath);
                    }

                    string finalDir = isMeme ? result.MemesReviewFolder : normalDir;
                    Directory.CreateDirectory(finalDir);
                    string finalPath = Path.Combine(finalDir, safeName);
                    if (File.Exists(finalPath))
                        finalPath = GetUniqueFilePath(finalDir, safeName);

                    // 5. Atomic copy via *.byp_tmp (never leaves half-written files!) + apply REAL capture timestamp
                    string atomicTmp = finalPath + ".byp_tmp";
                    try
                    {
                        File.Copy(item.RemotePath, atomicTmp, overwrite: true);
                        var writtenInfo = new FileInfo(atomicTmp);
                        if (!writtenInfo.Exists || writtenInfo.Length <= 0)
                        {
                            SafeDeleteFile(atomicTmp);
                            result.FailedCount++;
                            completed++;
                            continue;
                        }
                        File.Move(atomicTmp, finalPath, overwrite: false);
                        ApplyRealTimestamps(finalPath, item.DateTaken);

                        if (options.SkipDuplicates)
                        {
                            if (sha != null) seenSha256[sha] = finalPath;
                            if (dHash.HasValue) seenDHashes.Add((dHash.Value, finalPath));
                        }

                        if (isMeme)
                            result.SeparatedMemesCount++;

                        result.CopiedCount++;
                        result.CopiedBytes += (ulong)writtenInfo.Length;
                        result.VerifiedItems.Add(new VerifiedCopiedItem { SourceItem = item, LocalPath = finalPath });
                        onFileVerified?.Invoke(finalPath, (ulong)writtenInfo.Length, item.FileName);

                        if (options.SkipDuplicates && result.CopiedCount % 50 == 0)
                            SessionCheckpointService.SaveHashCache(destinationRoot, seenSha256, seenDHashes);
                    }
                    catch
                    {
                        SafeDeleteFile(atomicTmp);
                        throw;
                    }
                }
                catch (Exception ex)
                {
                    result.FailedCount++;
                    result.Errors.Add($"{item.FileName}: {ex.Message}");
                }

                completed++;
            }

            if (options.SkipDuplicates && seenSha256.Count > 0)
                SessionCheckpointService.SaveHashCache(destinationRoot, seenSha256, seenDHashes);

            progress?.Report(new BackupProgress
            {
                CompletedCount = completed,
                TotalCount = total,
                StatusMessage = result.WasCancelled ? "Organización detenida por el usuario." : "¡Organización completada!"
            });

            return result;
        }, ct);
    }

    /// <summary>
    /// Extracts (directly from Google Takeout ZIPs or extracted folders), restores real JSON/EXIF dates,
    /// deduplicates (SHA-256 + visual dHash), filters memes/GIFs, and organizes cleanly into destinationRoot.
    /// </summary>
    public Task<BackupResult> ExtractAndOrganizeTakeoutAsync(
        List<MediaCategoryGroup> selectedCategories,
        string destinationRoot,
        BackupOptions options,
        IProgress<BackupProgress>? progress,
        CancellationToken ct,
        Action<string, ulong, string>? onFileVerified = null)
    {
        return Task.Run(async () =>
        {
            var result = new BackupResult
            {
                DestinationRoot = destinationRoot,
                MemesReviewFolder = Path.Combine(destinationRoot, MemesReviewFolderName)
            };

            var workList = selectedCategories
                .Where(c => c.IsSelected)
                .OrderBy(c => c.CategoryType)
                .SelectMany(c => c.ItemsToCopy.Select(item => (Category: c, Item: item)))
                .ToList();

            int total = workList.Count;
            if (total == 0)
                return result;

            Directory.CreateDirectory(destinationRoot);
            string tempDir = Path.Combine(destinationRoot, ".byp_takeout_tmp");
            Directory.CreateDirectory(tempDir);

            var analyzer = new SmartMediaAnalyzer();
            var seenSha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var seenDHashes = new List<(ulong Hash, string LocalPath)>();
            if (options.SkipDuplicates)
                SessionCheckpointService.LoadHashCache(destinationRoot, seenSha256, seenDHashes);
            var openArchives = new Dictionary<string, ZipArchive>(StringComparer.OrdinalIgnoreCase);

            int completed = 0;
            try
            {
                foreach (var (category, item) in workList)
                {
                    if (ct.IsCancellationRequested)
                    {
                        result.WasCancelled = true;
                        break;
                    }

                    progress?.Report(new BackupProgress
                    {
                        CompletedCount = completed,
                        TotalCount = total,
                        CurrentFileName = item.FileName,
                        CurrentCategoryTitle = category.Title,
                        StatusMessage = $"Rescatando {completed + 1} de {total}: {item.FileName}"
                    });

                    string? tempExtractedPath = null;
                    try
                    {
                        // 1. Instant filter: GIFs & stickers
                        if (options.SkipWhatsAppGifsAndStickers && SmartMediaAnalyzer.IsGifOrSticker(item))
                        {
                            result.SkippedGifsStickersCount++;
                            completed++;
                            continue;
                        }

                        string workingPath;
                        bool isFromZip = !string.IsNullOrEmpty(item.ZipArchivePath);

                        if (isFromZip)
                        {
                            if (!openArchives.TryGetValue(item.ZipArchivePath!, out var archive))
                            {
                                archive = ZipFile.OpenRead(item.ZipArchivePath!);
                                openArchives[item.ZipArchivePath!] = archive;
                            }

                            var entry = archive.GetEntry(item.RemotePath);
                            if (entry == null)
                            {
                                result.FailedCount++;
                                completed++;
                                continue;
                            }

                            string safeExt = Path.GetExtension(item.FileName);
                            tempExtractedPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}{safeExt}");
                            entry.ExtractToFile(tempExtractedPath, overwrite: true);
                            workingPath = tempExtractedPath;
                        }
                        else
                        {
                            if (!File.Exists(item.RemotePath))
                            {
                                result.FailedCount++;
                                completed++;
                                continue;
                            }
                            workingPath = item.RemotePath;
                        }

                        // If no Google Takeout JSON timestamp was found, try reading EXIF from the extracted image
                        DateTime effectiveDate = item.DateTaken;
                        if (!item.HasVerifiedTakeoutDate && !item.IsVideo && !item.IsDocument)
                        {
                            DateTime? exifDate = SmartMediaAnalyzer.TryReadExifDateTaken(workingPath);
                            if (exifDate.HasValue)
                                effectiveDate = exifDate.Value;
                        }

                        item.DateTaken = effectiveDate;

                        string normalDir = BuildTargetDirectory(destinationRoot, item, options.SeparateVideosSubfolder);
                        string safeName = SanitizeFileName(item.FileName);
                        string normalPath = Path.Combine(normalDir, safeName);
                        string memeCandidatePath = Path.Combine(result.MemesReviewFolder, safeName);

                        // 2. Already saved in destination before?
                        string? existingMatch = FindExistingMatch(normalPath, memeCandidatePath, item.SizeBytes);
                        if (existingMatch != null)
                        {
                            if (options.SkipDuplicates)
                                RegisterKnownFile(existingMatch, item, seenSha256, seenDHashes);

                            if (tempExtractedPath != null) SafeDeleteFile(tempExtractedPath);
                            result.SkippedAlreadySavedCount++;
                            result.VerifiedItems.Add(new VerifiedCopiedItem { SourceItem = item, LocalPath = existingMatch });
                            completed++;
                            continue;
                        }

                        // 3. Deduplication (eliminates Takeout album duplicates + cross-ZIP duplicates!)
                        string? sha = null;
                        ulong? dHash = null;

                        if (options.SkipDuplicates)
                        {
                            sha = SmartMediaAnalyzer.ComputeSha256(workingPath);
                            if (seenSha256.TryGetValue(sha, out string? existingExact))
                            {
                                if (tempExtractedPath != null) SafeDeleteFile(tempExtractedPath);
                                result.SkippedDuplicatesCount++;
                                result.VerifiedItems.Add(new VerifiedCopiedItem { SourceItem = item, LocalPath = existingExact });
                                completed++;
                                continue;
                            }

                            if (!item.IsVideo && !item.IsDocument && SmartMediaAnalyzer.CanAnalyzeImage(workingPath))
                            {
                                dHash = SmartMediaAnalyzer.ComputeDHash(workingPath);
                                if (dHash.HasValue)
                                {
                                    string? visualMatch = FindVisualDuplicate(dHash.Value, seenDHashes);
                                    if (visualMatch != null)
                                    {
                                        if (tempExtractedPath != null) SafeDeleteFile(tempExtractedPath);
                                        result.SkippedDuplicatesCount++;
                                        result.VerifiedItems.Add(new VerifiedCopiedItem { SourceItem = item, LocalPath = visualMatch });
                                        completed++;
                                        continue;
                                    }
                                }
                            }
                        }

                        // 4. WhatsApp Meme / "Buenos días" check
                        bool isMeme = false;
                        if (options.SeparateWhatsAppMemes &&
                            item.Category == MediaCategoryType.WhatsApp &&
                            !item.IsVideo && !item.IsDocument)
                        {
                            isMeme = await analyzer.IsLikelyWhatsAppMemeAsync(workingPath);
                        }

                        string finalDir = isMeme ? result.MemesReviewFolder : normalDir;
                        Directory.CreateDirectory(finalDir);
                        string finalPath = Path.Combine(finalDir, safeName);
                        if (File.Exists(finalPath))
                            finalPath = GetUniqueFilePath(finalDir, safeName);

                        // 5. Atomic Move from temp staging (if ZIP) or Atomic Copy (if extracted folder) + apply REAL timestamp
                        ulong verifiedSize = item.SizeBytes;
                        if (tempExtractedPath != null)
                        {
                            var fi = new FileInfo(tempExtractedPath);
                            verifiedSize = fi.Exists ? (ulong)fi.Length : item.SizeBytes;
                            File.Move(tempExtractedPath, finalPath, overwrite: false);
                            tempExtractedPath = null;
                        }
                        else
                        {
                            string atomicTmp = finalPath + ".byp_tmp";
                            try
                            {
                                File.Copy(workingPath, atomicTmp, overwrite: true);
                                var fi = new FileInfo(atomicTmp);
                                verifiedSize = fi.Exists ? (ulong)fi.Length : item.SizeBytes;
                                File.Move(atomicTmp, finalPath, overwrite: false);
                            }
                            catch
                            {
                                SafeDeleteFile(atomicTmp);
                                throw;
                            }
                        }

                        ApplyRealTimestamps(finalPath, effectiveDate);

                        if (options.SkipDuplicates)
                        {
                            if (sha != null) seenSha256[sha] = finalPath;
                            if (dHash.HasValue) seenDHashes.Add((dHash.Value, finalPath));
                        }

                        if (isMeme)
                            result.SeparatedMemesCount++;

                        result.CopiedCount++;
                        result.CopiedBytes += verifiedSize;
                        result.VerifiedItems.Add(new VerifiedCopiedItem { SourceItem = item, LocalPath = finalPath });
                        onFileVerified?.Invoke(finalPath, verifiedSize, item.FileName);

                        if (options.SkipDuplicates && result.CopiedCount % 50 == 0)
                            SessionCheckpointService.SaveHashCache(destinationRoot, seenSha256, seenDHashes);
                    }
                    catch (Exception ex)
                    {
                        if (tempExtractedPath != null) SafeDeleteFile(tempExtractedPath);
                        result.FailedCount++;
                        result.Errors.Add($"{item.FileName}: {ex.Message}");
                    }

                    completed++;
                }
            }
            finally
            {
                if (options.SkipDuplicates && seenSha256.Count > 0)
                    SessionCheckpointService.SaveHashCache(destinationRoot, seenSha256, seenDHashes);
                foreach (var archive in openArchives.Values)
                {
                    try { archive.Dispose(); } catch { }
                }
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }

            progress?.Report(new BackupProgress
            {
                CompletedCount = completed,
                TotalCount = total,
                StatusMessage = result.WasCancelled ? "Rescate detenido por el usuario." : "¡Rescate de Google Fotos completado!"
            });

            return result;
        }, ct);
    }

    private static void ApplyRealTimestamps(string filePath, DateTime realDate)
    {
        try
        {
            if (realDate.Year >= 1995 && realDate <= DateTime.Now.AddDays(2))
            {
                File.SetCreationTime(filePath, realDate);
                File.SetLastWriteTime(filePath, realDate);
            }
        }
        catch { }
    }

    public Task<(int Deleted, int Failed)> DeleteVerifiedFromPhoneAsync(
        string deviceId,
        List<VerifiedCopiedItem> verifiedItems,
        IProgress<BackupProgress>? progress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            int deleted = 0;
            int failed = 0;
            int total = verifiedItems.Count;

            var phoneDevices = MediaDevice.GetDevices().Where(UsbAndroidDetector.IsRealPortablePhoneDevice).ToList();
            var device = phoneDevices.FirstOrDefault(d => d.DeviceId == deviceId)
                         ?? phoneDevices.FirstOrDefault();

            if (device == null) return (0, total);

            try
            {
                device.Connect();
                int idx = 0;

                foreach (var entry in verifiedItems)
                {
                    if (ct.IsCancellationRequested) break;

                    idx++;
                    progress?.Report(new BackupProgress
                    {
                        CompletedCount = idx,
                        TotalCount = total,
                        CurrentFileName = entry.SourceItem.FileName,
                        StatusMessage = $"Liberando espacio ({idx} de {total})..."
                    });

                    // Double safety check: ONLY delete from phone if the local PC copy still exists and is non-empty!
                    if (!File.Exists(entry.LocalPath) || new FileInfo(entry.LocalPath).Length == 0)
                    {
                        failed++;
                        continue;
                    }

                    try
                    {
                        device.DeleteFile(entry.SourceItem.RemotePath);
                        deleted++;
                    }
                    catch
                    {
                        failed++;
                    }
                }
            }
            finally
            {
                try { if (device.IsConnected) device.Disconnect(); } catch { }
            }

            return (deleted, failed);
        }, ct);
    }

    private static string? FindExistingMatch(string normalPath, string memePath, ulong expectedSize)
    {
        foreach (string candidate in new[] { normalPath, memePath })
        {
            if (File.Exists(candidate))
            {
                var fi = new FileInfo(candidate);
                if (fi.Length > 0 && (expectedSize == 0 || (ulong)fi.Length == expectedSize))
                    return candidate;
            }
        }
        return null;
    }

    private static void RegisterKnownFile(
        string filePath,
        MediaItemInfo item,
        Dictionary<string, string> seenSha256,
        List<(ulong Hash, string LocalPath)> seenDHashes)
    {
        try
        {
            string sha = SmartMediaAnalyzer.ComputeSha256(filePath);
            seenSha256.TryAdd(sha, filePath);

            if (!item.IsVideo && !item.IsDocument && SmartMediaAnalyzer.CanAnalyzeImage(filePath))
            {
                ulong? dHash = SmartMediaAnalyzer.ComputeDHash(filePath);
                if (dHash.HasValue)
                    seenDHashes.Add((dHash.Value, filePath));
            }
        }
        catch { }
    }

    private static string? FindVisualDuplicate(ulong targetHash, List<(ulong Hash, string LocalPath)> seenDHashes)
    {
        foreach (var entry in seenDHashes)
        {
            if (SmartMediaAnalyzer.HammingDistance(targetHash, entry.Hash) <= 5)
                return entry.LocalPath;
        }
        return null;
    }

    private static void SafeDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string BuildTargetDirectory(string root, MediaItemInfo item, bool separateVideosSubfolder)
    {
        string year = item.DateTaken.Year.ToString("0000");
        string monthName = SpanishCulture.TextInfo.ToTitleCase(item.DateTaken.ToString("MMMM", SpanishCulture));
        string monthFolder = $"{item.DateTaken.Month:00} - {monthName}";
        string monthPath = Path.Combine(root, year, item.CategoryFolderName, monthFolder);

        if (separateVideosSubfolder && item.IsVideo)
            return Path.Combine(monthPath, "Videos");

        return monthPath;
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    private static string GetUniqueFilePath(string dir, string fileName)
    {
        string nameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        int counter = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{nameWithoutExt}_{counter}{ext}");
            counter++;
        } while (File.Exists(candidate));
        return candidate;
    }
}
