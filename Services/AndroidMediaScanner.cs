using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AsistenteFotosAndroid.Models;
using MediaDevices;

namespace AsistenteFotosAndroid.Services;

public class AndroidMediaScanner
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif", ".gif", ".bmp"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".3gp", ".mkv", ".webm", ".avi", ".m4v"
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp", ".rtf", ".txt", ".csv"
    };

    private static readonly Regex FileNameDateRegex = new(
        @"(20\d{2})[-_]?(\d{2})[-_]?(\d{2})(?:[-_](\d{2})(\d{2})(\d{2}))?",
        RegexOptions.Compiled);

    private record CategoryScanRule(
        MediaCategoryType Type,
        string Title,
        string Subtitle,
        string Icon,
        string FolderName,
        string[] RelativePaths,
        bool IncludeSubdirectories,
        bool OnlyDocuments = false);

    private static readonly CategoryScanRule[] Rules =
    {
        new(
            MediaCategoryType.Camera,
            "Fotos y vídeos de la cámara",
            "Las fotos y vídeos que has hecho con tu móvil",
            "📸",
            "01_Camara",
            new[] { @"DCIM\Camera", @"DCIM\OpenCamera", @"DCIM\100ANDRO", @"DCIM\100MEDIA", @"DCIM\Restored", @"DCIM\Videocaptures", @"Movies" },
            true
        ),
        new(
            MediaCategoryType.WhatsApp,
            "Fotos y vídeos de WhatsApp",
            "Las fotos y vídeos que te han enviado por WhatsApp",
            "💬",
            "02_WhatsApp",
            new[]
            {
                @"Android\media\com.whatsapp\WhatsApp\Media\WhatsApp Images",
                @"Android\media\com.whatsapp\WhatsApp\Media\WhatsApp Video",
                @"WhatsApp\Media\WhatsApp Images",
                @"WhatsApp\Media\WhatsApp Video",
                @"Android\media\com.whatsapp.w4b\WhatsApp Business\Media\WhatsApp Business Images",
                @"Android\media\com.whatsapp.w4b\WhatsApp Business\Media\WhatsApp Business Video"
            },
            false
        ),
        new(
            MediaCategoryType.Telegram,
            "Fotos y vídeos de Telegram",
            "Recuerdos guardados desde Telegram",
            "✈️",
            "03_Telegram",
            new[]
            {
                @"Pictures\Telegram",
                @"Movies\Telegram",
                @"Telegram\Telegram Images",
                @"Telegram\Telegram Video",
                @"Android\media\org.telegram.messenger\Telegram\Telegram Images",
                @"Android\media\org.telegram.messenger\Telegram\Telegram Video"
            },
            false
        ),
        new(
            MediaCategoryType.Screenshots,
            "Capturas de pantalla",
            "Pantallazos que has guardado en el móvil",
            "📱",
            "04_Capturas",
            new[] { @"DCIM\Screenshots", @"Pictures\Screenshots" },
            true
        ),
        new(
            MediaCategoryType.Downloads,
            "Fotos descargadas y redes",
            "Imágenes y vídeos en Descargas, Pictures, Instagram, Facebook...",
            "📥",
            "05_Descargas",
            new[] { @"Download", @"Downloads", @"Pictures\Instagram", @"Pictures\Facebook", @"Pictures\Messenger", @"Pictures\Pinterest", @"DCIM\Facebook" },
            false
        ),
        new(
            MediaCategoryType.Documents,
            "Documentos importantes (PDF, Word, Excel...)",
            "Facturas, PDFs, Word, Excel y archivos guardados en tu móvil o WhatsApp",
            "📄",
            "06_Documentos",
            new[]
            {
                @"Documents",
                @"Documentos",
                @"Download",
                @"Downloads",
                @"Android\media\com.whatsapp\WhatsApp\Media\WhatsApp Documents",
                @"WhatsApp\Media\WhatsApp Documents",
                @"Android\media\com.whatsapp.w4b\WhatsApp Business\Media\WhatsApp Business Documents",
                @"Telegram\Telegram Documents",
                @"Android\media\org.telegram.messenger\Telegram\Telegram Documents"
            },
            true,
            OnlyDocuments: true
        )
    };

    public static string LastDiagnosticLogPath { get; private set; } = string.Empty;

    public Task<List<MediaCategoryGroup>> ScanAsync(
        string deviceId,
        int testLimit,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var log = new System.Text.StringBuilder();
            log.AppendLine($"=== B&P MTP DIAGNOSTIC LOG ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
            log.AppendLine($"AppVersion: {App.AppVersion}");

            var result = new List<MediaCategoryGroup>();
            var allDevices = MediaDevice.GetDevices().ToList();
            var phoneDevices = allDevices.Where(UsbAndroidDetector.IsRealPortablePhoneDevice).ToList();
            log.AppendLine($"MediaDevice.GetDevices() total={allDevices.Count}, filteredPhones={phoneDevices.Count}");
            foreach (var d in allDevices)
            {
                bool isPhone = UsbAndroidDetector.IsRealPortablePhoneDevice(d);
                string fn = "";
                string desc = "";
                try { fn = d.FriendlyName ?? ""; } catch { }
                try { desc = d.Description ?? ""; } catch { }
                log.AppendLine($"  - [isPhone={isPhone}] Friendly='{fn}' Desc='{desc}' Id='{d.DeviceId}'");
            }

            var device = phoneDevices.FirstOrDefault(d => d.DeviceId == deviceId)
                         ?? phoneDevices.FirstOrDefault();

            if (device == null)
            {
                log.AppendLine("ERROR: No Android MTP phone found (only USB drives or disconnected).");
                WriteDiagnosticLog(log);
                return result;
            }

            try
            {
                device.Connect();
                string connFriendly = "";
                string connModel = "";
                try { connFriendly = device.FriendlyName ?? ""; } catch { }
                try { connModel = device.Model ?? ""; } catch { }
                log.AppendLine($"Connected to: Friendly='{connFriendly}' Model='{connModel}'");

                var roots = GetStorageRoots(device, log);
                log.AppendLine($"Resolved storage roots ({roots.Count}): {string.Join(" | ", roots)}");

                foreach (var root in roots)
                {
                    try
                    {
                        var topDirs = device.GetDirectories(root);
                        log.AppendLine($"Top dirs under '{root}' ({topDirs.Length}): {string.Join(", ", topDirs.Take(30))}");
                    }
                    catch (Exception ex)
                    {
                        log.AppendLine($"GetDirectories('{root}') FAILED: {ex.GetType().Name}: {ex.Message}");
                    }

                    try
                    {
                        string dcimPath = CombineMtpPath(root, "DCIM");
                        bool dcimExists = device.DirectoryExists(dcimPath);
                        log.AppendLine($"DCIM check '{dcimPath}' exists={dcimExists}");
                        if (dcimExists)
                        {
                            var dcimSubs = device.GetDirectories(dcimPath);
                            log.AppendLine($"  DCIM subdirs ({dcimSubs.Length}): {string.Join(", ", dcimSubs.Take(20))}");
                        }
                    }
                    catch (Exception ex)
                    {
                        log.AppendLine($"DCIM inspect FAILED: {ex.GetType().Name}: {ex.Message}");
                    }
                }

                foreach (var rule in Rules)
                {
                    ct.ThrowIfCancellationRequested();
                    statusProgress?.Report($"Buscando en: {rule.Title}...");

                    var items = new List<MediaItemInfo>();
                    var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var root in roots)
                    {
                        foreach (var relPath in rule.RelativePaths)
                        {
                            ct.ThrowIfCancellationRequested();
                            string fullDirPath = CombineMtpPath(root, relPath);

                            try
                            {
                                bool exists = device.DirectoryExists(fullDirPath);
                                if (!exists)
                                    continue;

                                log.AppendLine($"[Rule:{rule.Type}] Scanning '{fullDirPath}' (recursive={rule.IncludeSubdirectories}, onlyDocs={rule.OnlyDocuments})");
                                int before = items.Count;
                                EnumerateMediaFilesSafe(device, fullDirPath, rule, items, seenPaths, rule.IncludeSubdirectories, ct, log);
                                log.AppendLine($"  -> Added {items.Count - before} items from '{fullDirPath}'");
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                log.AppendLine($"[Rule:{rule.Type}] ERROR on '{fullDirPath}': {ex.GetType().Name}: {ex.Message}");
                            }
                        }
                    }

                    if (items.Count > 0)
                    {
                        // Sort newest first so both previews and --limit N pick the latest photos!
                        items.Sort((a, b) =>
                        {
                            int cmp = b.DateTaken.CompareTo(a.DateTaken);
                            return cmp != 0 ? cmp : string.Compare(b.FileName, a.FileName, StringComparison.OrdinalIgnoreCase);
                        });

                        result.Add(new MediaCategoryGroup
                        {
                            CategoryType = rule.Type,
                            Title = rule.Title,
                            Subtitle = rule.Subtitle,
                            Icon = rule.Icon,
                            FolderName = rule.FolderName,
                            AllItems = items,
                            TestLimit = testLimit,
                            IsSelected = true
                        });
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.AppendLine($"FATAL SCAN ERROR: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                throw;
            }
            finally
            {
                WriteDiagnosticLog(log);
                try { if (device.IsConnected) device.Disconnect(); } catch { }
            }

            return result;
        }, ct);
    }

    private static void WriteDiagnosticLog(System.Text.StringBuilder log)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string logPath = Path.Combine(desktop, "ByP_diagnostico.log");
            File.WriteAllText(logPath, log.ToString());
            LastDiagnosticLogPath = logPath;
        }
        catch { }
    }

    public Task LoadPreviewThumbnailsAsync(
        string deviceId,
        IEnumerable<MediaCategoryGroup> categories,
        Dispatcher uiDispatcher,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var phoneDevices = MediaDevice.GetDevices().Where(UsbAndroidDetector.IsRealPortablePhoneDevice).ToList();
            var device = phoneDevices.FirstOrDefault(d => d.DeviceId == deviceId)
                         ?? phoneDevices.FirstOrDefault();
            if (device == null) return;

            try
            {
                device.Connect();

                foreach (var cat in categories)
                {
                    if (ct.IsCancellationRequested) break;

                    // Pick up to 3 recent image files (skip videos, documents & huge >18MB raw images for speed)
                    var candidates = cat.AllItems
                        .Where(i => !i.IsVideo && !i.IsDocument &&
                                    (i.FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                     i.FileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                     i.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                     i.FileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) &&
                                    (i.SizeBytes == 0 || i.SizeBytes < 18 * 1024 * 1024))
                        .Take(3)
                        .ToList();

                    foreach (var item in candidates)
                    {
                        if (ct.IsCancellationRequested) break;

                        try
                        {
                            using var ms = new MemoryStream();
                            device.DownloadFile(item.RemotePath, ms);
                            ms.Position = 0;

                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.DecodePixelWidth = 120;
                            bmp.StreamSource = ms;
                            bmp.EndInit();
                            bmp.Freeze();

                            uiDispatcher.BeginInvoke(() =>
                            {
                                if (cat.PreviewThumbnails.Count < 3)
                                    cat.PreviewThumbnails.Add(bmp);
                            });
                        }
                        catch
                        {
                            // Skip corrupt/unsupported thumbnail gracefully
                        }
                    }
                }
            }
            catch
            {
                // Ignore thumbnail loading errors if cable was unplugged
            }
            finally
            {
                try { if (device.IsConnected) device.Disconnect(); } catch { }
            }
        }, ct);
    }

    private static void EnumerateMediaFilesSafe(
        MediaDevice device,
        string fullDirPath,
        CategoryScanRule rule,
        List<MediaItemInfo> items,
        HashSet<string> seenPaths,
        bool recursive,
        CancellationToken ct,
        System.Text.StringBuilder log)
    {
        bool enumeratedViaInfo = false;
        int itemsBefore = items.Count;

        // Strategy 1: Try MediaDirectoryInfo.EnumerateFiles() (fast batch metadata when MTP driver behaves)
        try
        {
            var dirInfo = device.GetDirectoryInfo(fullDirPath);
            using var enumerator = dirInfo.EnumerateFiles().GetEnumerator();
            int rawSeen = 0;
            var sampleNames = new List<string>();
            while (enumerator.MoveNext())
            {
                ct.ThrowIfCancellationRequested();
                rawSeen++;
                var f = enumerator.Current;
                try
                {
                    string name = f.Name ?? string.Empty;
                    if (sampleNames.Count < 5) sampleNames.Add(name);
                    if (string.IsNullOrEmpty(name) || name.StartsWith("."))
                        continue;

                    string ext = Path.GetExtension(name);
                    bool isDocument = DocumentExtensions.Contains(ext);
                    bool isImage = ImageExtensions.Contains(ext);
                    bool isVideo = VideoExtensions.Contains(ext);

                    if (rule.OnlyDocuments)
                    {
                        if (!isDocument) continue;
                    }
                    else
                    {
                        if (!isImage && !isVideo) continue;
                    }

                    string fullPath = f.FullName;
                    if (string.IsNullOrEmpty(fullPath) || !seenPaths.Add(fullPath))
                        continue;

                    ulong sizeBytes = 0;
                    try { sizeBytes = f.Length; } catch { }

                    DateTime dateTaken = ResolveBestDate(f, name);

                    items.Add(new MediaItemInfo
                    {
                        RemotePath = fullPath,
                        FileName = name,
                        SizeBytes = sizeBytes,
                        DateTaken = dateTaken,
                        IsVideo = isVideo,
                        IsDocument = isDocument,
                        Category = rule.Type,
                        CategoryFolderName = rule.FolderName
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (rawSeen <= 3) log.AppendLine($"    [S1 inner err] {ex.GetType().Name}: {ex.Message}");
                }
            }
            enumeratedViaInfo = true;
            log.AppendLine($"    [S1] rawSeen={rawSeen}, matched={items.Count - itemsBefore}, samples=[{string.Join(", ", sampleNames)}]");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.AppendLine($"    [S1 FAILED] {ex.GetType().Name}: {ex.Message}");
            enumeratedViaInfo = false;
        }

        // Strategy 2 (Samsung MTP bulletproof fallback): device.GetFiles(fullDirPath) returns raw string paths
        // without constructing MediaFileInfo objects or crashing on Samsung DateAuthored!
        if (!enumeratedViaInfo || items.Count == itemsBefore)
        {
            string[] rawFiles;
            try
            {
                rawFiles = device.GetFiles(fullDirPath);
                log.AppendLine($"    [S2] GetFiles count={rawFiles.Length}, samples=[{string.Join(", ", rawFiles.Take(5))}]");
            }
            catch (Exception ex)
            {
                log.AppendLine($"    [S2 FAILED] {ex.GetType().Name}: {ex.Message}");
                rawFiles = Array.Empty<string>();
            }

            int consecutiveInfoFailures = 0;
            foreach (string filePath in rawFiles)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (string.IsNullOrWhiteSpace(filePath)) continue;
                    string name = Path.GetFileName(filePath);
                    if (string.IsNullOrEmpty(name) || name.StartsWith(".")) continue;

                    string ext = Path.GetExtension(name);
                    bool isDocument = DocumentExtensions.Contains(ext);
                    bool isImage = ImageExtensions.Contains(ext);
                    bool isVideo = VideoExtensions.Contains(ext);

                    if (rule.OnlyDocuments)
                    {
                        if (!isDocument) continue;
                    }
                    else
                    {
                        if (!isImage && !isVideo) continue;
                    }

                    if (!seenPaths.Add(filePath))
                        continue;

                    ulong sizeBytes = 0;
                    DateTime? fileDate = TryParseDateFromFileName(name);

                    // Try GetFileInfo only if it hasn't been failing on this folder
                    if (consecutiveInfoFailures < 3)
                    {
                        try
                        {
                            var fi = device.GetFileInfo(filePath);
                            sizeBytes = fi.Length;
                            fileDate ??= ResolveBestDate(fi, name);
                            consecutiveInfoFailures = 0;
                        }
                        catch
                        {
                            consecutiveInfoFailures++;
                        }
                    }

                    items.Add(new MediaItemInfo
                    {
                        RemotePath = filePath,
                        FileName = name,
                        SizeBytes = sizeBytes,
                        DateTaken = fileDate ?? DateTime.Now,
                        IsVideo = isVideo,
                        IsDocument = isDocument,
                        Category = rule.Type,
                        CategoryFolderName = rule.FolderName
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }

        if (recursive)
        {
            string[] subDirs;
            try { subDirs = device.GetDirectories(fullDirPath); }
            catch { return; }

            foreach (string subPath in subDirs)
            {
                try
                {
                    string subName = Path.GetFileName(subPath.TrimEnd('\\'));
                    if (string.IsNullOrEmpty(subName) ||
                        subName.Equals("Sent", StringComparison.OrdinalIgnoreCase) ||
                        subName.Equals("Private", StringComparison.OrdinalIgnoreCase) ||
                        subName.Equals(".thumbnails", StringComparison.OrdinalIgnoreCase) ||
                        subName.StartsWith("."))
                    {
                        continue;
                    }
                    EnumerateMediaFilesSafe(device, subPath, rule, items, seenPaths, true, ct, log);
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }
    }

    private static DateTime ResolveBestDate(MediaFileInfo file, string fileName)
    {
        var fromName = TryParseDateFromFileName(fileName);
        if (fromName.HasValue)
            return fromName.Value;

        try
        {
            if (file.DateAuthored.HasValue && file.DateAuthored.Value.Year >= 2000)
                return file.DateAuthored.Value;
        }
        catch { }

        try
        {
            if (file.LastWriteTime.HasValue && file.LastWriteTime.Value.Year >= 2000)
                return file.LastWriteTime.Value;
        }
        catch { }

        try
        {
            if (file.CreationTime.HasValue && file.CreationTime.Value.Year >= 2000)
                return file.CreationTime.Value;
        }
        catch { }

        return DateTime.Now;
    }

    private static DateTime? TryParseDateFromFileName(string fileName)
    {
        var m = FileNameDateRegex.Match(fileName);
        if (m.Success &&
            int.TryParse(m.Groups[1].Value, out int y) &&
            int.TryParse(m.Groups[2].Value, out int mo) &&
            int.TryParse(m.Groups[3].Value, out int d) &&
            mo >= 1 && mo <= 12 && d >= 1 && d <= 31)
        {
            int hh = 12, mm = 0, ss = 0;
            if (m.Groups[4].Success &&
                int.TryParse(m.Groups[4].Value, out int h) && h >= 0 && h <= 23 &&
                int.TryParse(m.Groups[5].Value, out int min) && min >= 0 && min <= 59 &&
                int.TryParse(m.Groups[6].Value, out int sec) && sec >= 0 && sec <= 59)
            {
                hh = h; mm = min; ss = sec;
            }
            try { return new DateTime(y, mo, d, hh, mm, ss); } catch { }
        }
        return null;
    }

    private static List<string> GetStorageRoots(MediaDevice device, System.Text.StringBuilder log)
    {
        var roots = new List<string>();
        try
        {
            var drives = device.GetDrives();
            log.AppendLine($"GetDrives() count: {drives.Length}");
            foreach (var drive in drives)
            {
                log.AppendLine($"  Drive: Name='{drive.Name}' RootFull='{drive.RootDirectory?.FullName}' Total={drive.TotalSize} Free={drive.TotalFreeSpace}");
                if (!string.IsNullOrWhiteSpace(drive.RootDirectory?.FullName))
                    roots.Add(drive.RootDirectory.FullName);
            }
        }
        catch (Exception ex)
        {
            log.AppendLine($"GetDrives() FAILED: {ex.GetType().Name}: {ex.Message}");
        }

        if (roots.Count == 0)
        {
            try
            {
                foreach (var dir in device.GetRootDirectory().EnumerateDirectories())
                {
                    log.AppendLine($"  RootDir child: Name='{dir.Name}' Full='{dir.FullName}'");
                    if (!string.IsNullOrWhiteSpace(dir.FullName))
                        roots.Add(dir.FullName);
                }
            }
            catch (Exception ex)
            {
                log.AppendLine($"GetRootDirectory() FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return roots;
    }

    private static string CombineMtpPath(string root, string relative)
    {
        string cleanRoot = root.TrimEnd('\\');
        string cleanRel = relative.TrimStart('\\');
        return $"{cleanRoot}\\{cleanRel}";
    }
}
