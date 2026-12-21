using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AsistenteFotosAndroid.Models;

namespace AsistenteFotosAndroid.Services;

public class GoogleTakeoutScanner
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif", ".gif", ".bmp"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".3gp", ".mkv", ".webm", ".avi", ".m4v"
    };

    private static readonly Regex FileNameDateRegex = new(
        @"(20\d{2}|199\d)[-_]?(\d{2})[-_]?(\d{2})",
        RegexOptions.Compiled);

    private static readonly Regex WhatsAppFileRegex = new(
        @"-WA\d{3,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DuplicateNumberRegex = new(
        @"^(.*?)(\(\d+\))(\.[^.]+)$",
        RegexOptions.Compiled);

    private static readonly Regex EditedSuffixRegex = new(
        @"-(edited|editado|modificado)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public Task<List<MediaCategoryGroup>> ScanAsync(
        IEnumerable<string> sources,
        int testLimit,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var buckets = new Dictionary<MediaCategoryType, List<MediaItemInfo>>
            {
                [MediaCategoryType.Camera] = new(),
                [MediaCategoryType.WhatsApp] = new(),
                [MediaCategoryType.Telegram] = new(),
                [MediaCategoryType.Screenshots] = new()
            };

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string source in sources)
            {
                if (ct.IsCancellationRequested) break;

                if (File.Exists(source) && source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    statusProgress?.Report($"Leyendo archivo ZIP: {Path.GetFileName(source)}...");
                    ScanZipArchive(source, buckets, seenKeys, statusProgress, ct);
                }
                else if (Directory.Exists(source))
                {
                    statusProgress?.Report($"Analizando carpeta Takeout: {Path.GetFileName(source)}...");
                    ScanExtractedFolder(source, buckets, seenKeys, statusProgress, ct);
                }
            }

            var meta = new Dictionary<MediaCategoryType, (string Title, string Subtitle, string Icon, string FolderName)>
            {
                [MediaCategoryType.Camera] = ("Fotos y vídeos de Google Fotos", "Recuerdos rescatados de tu nube de Google con su fecha real", "☁️", "01_GoogleFotos"),
                [MediaCategoryType.WhatsApp] = ("Fotos y vídeos de WhatsApp (en Google Fotos)", "Archivos de WhatsApp que se habían subido a la nube", "💬", "02_WhatsApp"),
                [MediaCategoryType.Telegram] = ("Fotos y vídeos de Telegram (en Google Fotos)", "Recuerdos de Telegram guardados en la nube", "✈️", "03_Telegram"),
                [MediaCategoryType.Screenshots] = ("Capturas de pantalla (en Google Fotos)", "Pantallazos guardados en tu cuenta de Google", "📱", "04_Capturas")
            };

            var result = new List<MediaCategoryGroup>();
            foreach (var kv in buckets)
            {
                if (kv.Value.Count == 0) continue;

                kv.Value.Sort((a, b) =>
                {
                    int cmp = b.DateTaken.CompareTo(a.DateTaken);
                    return cmp != 0 ? cmp : string.Compare(b.FileName, a.FileName, StringComparison.OrdinalIgnoreCase);
                });

                var info = meta[kv.Key];
                result.Add(new MediaCategoryGroup
                {
                    CategoryType = kv.Key,
                    Title = info.Title,
                    Subtitle = info.Subtitle,
                    Icon = info.Icon,
                    FolderName = info.FolderName,
                    AllItems = kv.Value,
                    TestLimit = testLimit,
                    IsSelected = true
                });
            }

            return result;
        }, ct);
    }

    private static void ScanZipArchive(
        string zipPath,
        Dictionary<MediaCategoryType, List<MediaItemInfo>> buckets,
        HashSet<string> seenKeys,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);

            // First pass: index all JSON sidecar entries by directory + normalized filename
            var jsonEntriesByDir = new Dictionary<string, List<ZipArchiveEntry>>(StringComparer.OrdinalIgnoreCase);
            var mediaEntries = new List<ZipArchiveEntry>();

            foreach (var entry in archive.Entries)
            {
                if (ct.IsCancellationRequested) return;
                if (string.IsNullOrEmpty(entry.Name)) continue; // Directory entry

                string fullNorm = entry.FullName.Replace('\\', '/');
                if (IsIgnoredTakeoutPath(fullNorm)) continue;

                string ext = Path.GetExtension(entry.Name);
                if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    string dir = GetZipDirectory(fullNorm);
                    if (!jsonEntriesByDir.TryGetValue(dir, out var list))
                    {
                        list = new List<ZipArchiveEntry>();
                        jsonEntriesByDir[dir] = list;
                    }
                    list.Add(entry);
                }
                else if (ImageExtensions.Contains(ext) || VideoExtensions.Contains(ext))
                {
                    mediaEntries.Add(entry);
                }
            }

            int count = 0;
            foreach (var entry in mediaEntries)
            {
                if (ct.IsCancellationRequested) return;

                string fullNorm = entry.FullName.Replace('\\', '/');
                string uniqueKey = $"{zipPath}||{fullNorm}";
                if (!seenKeys.Add(uniqueKey)) continue;

                string ext = Path.GetExtension(entry.Name);
                bool isVideo = VideoExtensions.Contains(ext);

                // Match Google Takeout JSON sidecar for the REAL photoTakenTime
                string dir = GetZipDirectory(fullNorm);
                DateTime? jsonDate = null;
                if (jsonEntriesByDir.TryGetValue(dir, out var dirJsons))
                {
                    var matchedJson = FindMatchingJsonEntry(entry.Name, dirJsons);
                    if (matchedJson != null)
                        jsonDate = TryReadTimestampFromZipJson(matchedJson);
                }

                DateTime dateTaken = jsonDate
                    ?? TryParseDateFromFileName(entry.Name)
                    ?? (entry.LastWriteTime.Year >= 1995 ? entry.LastWriteTime.LocalDateTime : DateTime.Now);

                var (category, folderName) = ClassifyTakeoutItem(fullNorm, entry.Name);

                buckets[category].Add(new MediaItemInfo
                {
                    RemotePath = entry.FullName,
                    ZipArchivePath = zipPath,
                    FileName = entry.Name,
                    SizeBytes = (ulong)Math.Max(0L, entry.Length),
                    DateTaken = dateTaken,
                    HasVerifiedTakeoutDate = jsonDate.HasValue,
                    IsVideo = isVideo,
                    IsDocument = false,
                    Category = category,
                    CategoryFolderName = folderName
                });

                count++;
                if (count % 250 == 0)
                    statusProgress?.Report($"Leyendo {Path.GetFileName(zipPath)}: {count:N0} recuerdos encontrados...");
            }
        }
        catch
        {
            // Skip unreadable or corrupted zip files gracefully
        }
    }

    private static void ScanExtractedFolder(
        string rootDir,
        Dictionary<MediaCategoryType, List<MediaItemInfo>> buckets,
        HashSet<string> seenKeys,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);
        int count = 0;

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) return;
            string currentDir = stack.Pop();

            string normDir = currentDir.Replace('\\', '/');
            if (IsIgnoredTakeoutPath(normDir + "/")) continue;

            try
            {
                foreach (string sub in Directory.EnumerateDirectories(currentDir))
                    stack.Push(sub);
            }
            catch { }

            string[] files;
            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch
            {
                continue;
            }

            var jsonFiles = files
                .Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (string file in files)
            {
                if (ct.IsCancellationRequested) return;
                if (!seenKeys.Add(file)) continue;

                string fileName = Path.GetFileName(file);
                string ext = Path.GetExtension(fileName);
                bool isImage = ImageExtensions.Contains(ext);
                bool isVideo = VideoExtensions.Contains(ext);
                if (!isImage && !isVideo) continue;

                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length <= 0) continue;

                    DateTime? jsonDate = null;
                    string? matchedJsonPath = FindMatchingJsonFile(fileName, jsonFiles);
                    if (matchedJsonPath != null)
                        jsonDate = TryReadTimestampFromJsonFile(matchedJsonPath);

                    DateTime dateTaken = jsonDate
                        ?? (isImage ? SmartMediaAnalyzer.TryReadExifDateTaken(file) : null)
                        ?? TryParseDateFromFileName(fileName)
                        ?? fi.LastWriteTime;

                    var (category, folderName) = ClassifyTakeoutItem(file.Replace('\\', '/'), fileName);

                    buckets[category].Add(new MediaItemInfo
                    {
                        RemotePath = file,
                        ZipArchivePath = null,
                        FileName = fileName,
                        SizeBytes = (ulong)fi.Length,
                        DateTaken = dateTaken,
                        HasVerifiedTakeoutDate = jsonDate.HasValue,
                        IsVideo = isVideo,
                        IsDocument = false,
                        Category = category,
                        CategoryFolderName = folderName
                    });

                    count++;
                    if (count % 200 == 0)
                        statusProgress?.Report($"Analizando carpeta Takeout: {count:N0} recuerdos encontrados...");
                }
                catch { }
            }
        }
    }

    public Task LoadPreviewThumbnailsAsync(
        IEnumerable<MediaCategoryGroup> categories,
        Dispatcher uiDispatcher,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var openArchives = new Dictionary<string, ZipArchive>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var cat in categories)
                {
                    if (ct.IsCancellationRequested) break;

                    var candidates = cat.AllItems
                        .Where(i => !i.IsVideo && !i.IsDocument && SmartMediaAnalyzer.CanAnalyzeImage(i.FileName))
                        .Take(3)
                        .ToList();

                    foreach (var item in candidates)
                    {
                        if (ct.IsCancellationRequested) break;

                        try
                        {
                            byte[]? imgBytes = null;
                            if (!string.IsNullOrEmpty(item.ZipArchivePath))
                            {
                                if (!openArchives.TryGetValue(item.ZipArchivePath, out var archive))
                                {
                                    archive = ZipFile.OpenRead(item.ZipArchivePath);
                                    openArchives[item.ZipArchivePath] = archive;
                                }

                                var entry = archive.GetEntry(item.RemotePath);
                                if (entry != null && entry.Length > 0 && entry.Length < 35 * 1024 * 1024)
                                {
                                    using var es = entry.Open();
                                    using var ms = new MemoryStream();
                                    es.CopyTo(ms);
                                    imgBytes = ms.ToArray();
                                }
                            }
                            else if (File.Exists(item.RemotePath))
                            {
                                imgBytes = File.ReadAllBytes(item.RemotePath);
                            }

                            if (imgBytes == null || imgBytes.Length == 0) continue;

                            using var imgStream = new MemoryStream(imgBytes);
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.DecodePixelWidth = 110;
                            bmp.StreamSource = imgStream;
                            bmp.EndInit();
                            bmp.Freeze();

                            uiDispatcher.Invoke(() =>
                            {
                                if (cat.PreviewThumbnails.Count < 3)
                                    cat.PreviewThumbnails.Add(bmp);
                            });
                        }
                        catch { }
                    }
                }
            }
            finally
            {
                foreach (var a in openArchives.Values)
                {
                    try { a.Dispose(); } catch { }
                }
            }
        }, ct);
    }

    private static bool IsIgnoredTakeoutPath(string normalizedPath)
    {
        return normalizedPath.Contains("/Trash/", StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.Contains("/Papelera/", StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.Contains("/__MACOSX/", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetZipDirectory(string normalizedFullName)
    {
        int idx = normalizedFullName.LastIndexOf('/');
        return idx >= 0 ? normalizedFullName.Substring(0, idx) : string.Empty;
    }

    private static (MediaCategoryType Category, string FolderName) ClassifyTakeoutItem(string normalizedPath, string fileName)
    {
        if (WhatsAppFileRegex.IsMatch(fileName) ||
            normalizedPath.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase))
            return (MediaCategoryType.WhatsApp, "02_WhatsApp");

        if (normalizedPath.Contains("Telegram", StringComparison.OrdinalIgnoreCase))
            return (MediaCategoryType.Telegram, "03_Telegram");

        if (fileName.StartsWith("Screenshot", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("Captura", StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.Contains("/Screenshots/", StringComparison.OrdinalIgnoreCase))
            return (MediaCategoryType.Screenshots, "04_Capturas");

        return (MediaCategoryType.Camera, "01_GoogleFotos");
    }

    /// <summary>
    /// Matches a Google Takeout media filename to its JSON metadata sidecar,
    /// handling .json, .supplemental-metadata.json, truncated suffixes, (1) duplicates, and -edited variants.
    /// </summary>
    private static ZipArchiveEntry? FindMatchingJsonEntry(string mediaFileName, List<ZipArchiveEntry> candidates)
    {
        string? matchedName = FindMatchingJsonName(mediaFileName, candidates.Select(c => c.Name));
        if (matchedName == null) return null;
        return candidates.FirstOrDefault(c => c.Name.Equals(matchedName, StringComparison.OrdinalIgnoreCase));
    }

    private static string? FindMatchingJsonFile(string mediaFileName, List<string> jsonPaths)
    {
        var names = jsonPaths.Select(Path.GetFileName).Where(n => n != null).Cast<string>();
        string? matchedName = FindMatchingJsonName(mediaFileName, names);
        if (matchedName == null) return null;
        return jsonPaths.FirstOrDefault(p => Path.GetFileName(p).Equals(matchedName, StringComparison.OrdinalIgnoreCase));
    }

    private static string? FindMatchingJsonName(string mediaFileName, IEnumerable<string> jsonFileNames)
    {
        var jsonSet = new HashSet<string>(jsonFileNames, StringComparer.OrdinalIgnoreCase);
        if (jsonSet.Count == 0) return null;

        // Build candidate base names (exact, un-edited, and un-duplicated)
        var baseNames = new List<string> { mediaFileName };

        // Handle "IMG_1234(1).jpg" -> Google writes "IMG_1234.jpg(1).json" or "IMG_1234.jpg.supplemental-metadata(1).json"
        var dupMatch = DuplicateNumberRegex.Match(mediaFileName);
        if (dupMatch.Success)
        {
            string stem = dupMatch.Groups[1].Value;
            string num = dupMatch.Groups[2].Value;
            string ext = dupMatch.Groups[3].Value;
            string reordered = $"{stem}{ext}{num}";
            if (jsonSet.Contains($"{reordered}.json")) return $"{reordered}.json";
            if (jsonSet.Contains($"{stem}{ext}.supplemental-metadata{num}.json"))
                return $"{stem}{ext}.supplemental-metadata{num}.json";
            baseNames.Add($"{stem}{ext}");
        }

        // Handle "IMG_1234-edited.jpg" -> shares "IMG_1234.jpg.json"
        string noExt = Path.GetFileNameWithoutExtension(mediaFileName);
        string mediaExt = Path.GetExtension(mediaFileName);
        if (EditedSuffixRegex.IsMatch(noExt))
        {
            string unedited = EditedSuffixRegex.Replace(noExt, "") + mediaExt;
            baseNames.Add(unedited);
        }

        foreach (string candidate in baseNames)
        {
            // 1. Exact classic: file.jpg.json
            string classic = $"{candidate}.json";
            if (jsonSet.Contains(classic)) return classic;

            // 2. Modern Google Takeout (2024-2026): file.jpg.supplemental-metadata.json
            string supp = $"{candidate}.supplemental-metadata.json";
            if (jsonSet.Contains(supp)) return supp;

            // 3. Google truncates long JSON filenames to 46 chars + ".json"
            if (candidate.Length >= 46)
            {
                string trunc46 = candidate.Substring(0, 46) + ".json";
                if (jsonSet.Contains(trunc46)) return trunc46;
            }

            // 4. Prefix match for truncated ".supplemental-metadat.json" / ".suppl.json"
            string prefixDot = candidate + ".";
            string? prefixMatch = jsonSet.FirstOrDefault(j =>
                j.StartsWith(prefixDot, StringComparison.OrdinalIgnoreCase) &&
                j.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            if (prefixMatch != null) return prefixMatch;
        }

        return null;
    }

    private static DateTime? TryReadTimestampFromZipJson(ZipArchiveEntry entry)
    {
        try
        {
            using var stream = entry.Open();
            return TryParseTakeoutJsonStream(stream);
        }
        catch
        {
            return null;
        }
    }

    private static DateTime? TryReadTimestampFromJsonFile(string jsonPath)
    {
        try
        {
            using var stream = File.OpenRead(jsonPath);
            return TryParseTakeoutJsonStream(stream);
        }
        catch
        {
            return null;
        }
    }

    private static DateTime? TryParseTakeoutJsonStream(Stream stream)
    {
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;

        // Prefer photoTakenTime.timestamp, fallback to creationTime.timestamp
        foreach (string propName in new[] { "photoTakenTime", "creationTime" })
        {
            if (root.TryGetProperty(propName, out var timeObj) &&
                timeObj.TryGetProperty("timestamp", out var tsProp))
            {
                long unixSeconds = 0;
                if (tsProp.ValueKind == JsonValueKind.String && long.TryParse(tsProp.GetString(), out long parsed))
                    unixSeconds = parsed;
                else if (tsProp.ValueKind == JsonValueKind.Number && tsProp.TryGetInt64(out long num))
                    unixSeconds = num;

                if (unixSeconds > 0)
                {
                    var dt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime;
                    if (dt.Year >= 1995 && dt <= DateTime.Now.AddDays(2))
                        return dt;
                }
            }
        }

        return null;
    }

    private static DateTime? TryParseDateFromFileName(string fileName)
    {
        var match = FileNameDateRegex.Match(fileName);
        if (match.Success &&
            int.TryParse(match.Groups[1].Value, out int year) &&
            int.TryParse(match.Groups[2].Value, out int month) &&
            int.TryParse(match.Groups[3].Value, out int day))
        {
            if (year >= 1995 && year <= DateTime.Now.Year + 1 && month >= 1 && month <= 12 && day >= 1 && day <= 31)
            {
                try { return new DateTime(year, month, day, 12, 0, 0); }
                catch { }
            }
        }
        return null;
    }
}
