using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AsistenteFotosAndroid.Models;

namespace AsistenteFotosAndroid.Services;

public class LocalFolderScanner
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
        @"(20\d{2}|199\d)[-_]?(\d{2})[-_]?(\d{2})",
        RegexOptions.Compiled);

    private static readonly Regex WhatsAppFileRegex = new(
        @"-WA\d{3,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public Task<List<MediaCategoryGroup>> ScanAsync(
        IEnumerable<string> sourceFolders,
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
                [MediaCategoryType.Screenshots] = new(),
                [MediaCategoryType.Downloads] = new(),
                [MediaCategoryType.Documents] = new()
            };

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string folder in sourceFolders)
            {
                if (ct.IsCancellationRequested) break;
                if (!Directory.Exists(folder)) continue;

                statusProgress?.Report($"Analizando carpeta: {Path.GetFileName(folder)}...");
                EnumerateSafe(folder, buckets, seenPaths, statusProgress, ct);
            }

            var meta = new Dictionary<MediaCategoryType, (string Title, string Subtitle, string Icon, string FolderName)>
            {
                [MediaCategoryType.Camera] = ("Fotos y vídeos de cámara / álbumes", "Fotos y vídeos encontrados en tus carpetas", "📸", "01_Camara"),
                [MediaCategoryType.WhatsApp] = ("Fotos y vídeos de WhatsApp", "Detectados automáticamente por carpeta o nombre de WhatsApp", "💬", "02_WhatsApp"),
                [MediaCategoryType.Telegram] = ("Fotos y vídeos de Telegram", "Recuerdos guardados desde Telegram", "✈️", "03_Telegram"),
                [MediaCategoryType.Screenshots] = ("Capturas de pantalla", "Pantallazos detectados en tus carpetas", "📱", "04_Capturas"),
                [MediaCategoryType.Downloads] = ("Fotos descargadas", "Imágenes y vídeos en carpetas de Descargas", "📥", "05_Descargas"),
                [MediaCategoryType.Documents] = ("Documentos importantes (PDF, Word, Excel...)", "PDFs, Word, Excel y documentos encontrados", "📄", "06_Documentos")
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

    public Task LoadPreviewThumbnailsAsync(
        IEnumerable<MediaCategoryGroup> categories,
        Dispatcher uiDispatcher,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            foreach (var cat in categories)
            {
                if (ct.IsCancellationRequested) break;

                var candidates = cat.AllItems
                    .Where(i => !i.IsVideo && !i.IsDocument && SmartMediaAnalyzer.CanAnalyzeImage(i.RemotePath))
                    .Take(3)
                    .ToList();

                foreach (var item in candidates)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        using var fs = new FileStream(item.RemotePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.DecodePixelWidth = 120;
                        bmp.StreamSource = fs;
                        bmp.EndInit();
                        bmp.Freeze();

                        uiDispatcher.BeginInvoke(() =>
                        {
                            if (cat.PreviewThumbnails.Count < 3)
                                cat.PreviewThumbnails.Add(bmp);
                        });
                    }
                    catch { }
                }
            }
        }, ct);
    }

    private static void EnumerateSafe(
        string directory,
        Dictionary<MediaCategoryType, List<MediaItemInfo>> buckets,
        HashSet<string> seenPaths,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(directory);
        int scannedFiles = 0;

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string current = stack.Pop();

            string dirName = Path.GetFileName(current);
            if (dirName.StartsWith(".") ||
                dirName.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                dirName.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current);
            }
            catch
            {
                continue;
            }

            foreach (string filePath in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!seenPaths.Add(filePath)) continue;

                string name = Path.GetFileName(filePath);
                if (string.IsNullOrEmpty(name) || name.StartsWith(".")) continue;

                string ext = Path.GetExtension(name);
                bool isImage = ImageExtensions.Contains(ext);
                bool isVideo = VideoExtensions.Contains(ext);
                bool isDoc = DocumentExtensions.Contains(ext);
                if (!isImage && !isVideo && !isDoc) continue;

                scannedFiles++;
                if (scannedFiles % 50 == 0)
                    statusProgress?.Report($"Encontrados {scannedFiles:N0} archivos (leyendo fechas reales)...");

                try
                {
                    var fi = new FileInfo(filePath);
                    if (!fi.Exists || fi.Length == 0) continue;

                    var category = ClassifyLocalFile(filePath, name, isDoc);
                    string folderName = category switch
                    {
                        MediaCategoryType.Camera => "01_Camara",
                        MediaCategoryType.WhatsApp => "02_WhatsApp",
                        MediaCategoryType.Telegram => "03_Telegram",
                        MediaCategoryType.Screenshots => "04_Capturas",
                        MediaCategoryType.Downloads => "05_Descargas",
                        MediaCategoryType.Documents => "06_Documentos",
                        _ => "01_Camara"
                    };

                    DateTime realDate = ResolveRealLocalDate(filePath, name, fi, isImage);

                    buckets[category].Add(new MediaItemInfo
                    {
                        RemotePath = filePath,
                        FileName = name,
                        SizeBytes = (ulong)fi.Length,
                        DateTaken = realDate,
                        IsVideo = isVideo,
                        IsDocument = isDoc,
                        Category = category,
                        CategoryFolderName = folderName
                    });
                }
                catch { }
            }

            try
            {
                foreach (string sub in Directory.EnumerateDirectories(current))
                {
                    stack.Push(sub);
                }
            }
            catch { }
        }
    }

    private static MediaCategoryType ClassifyLocalFile(string fullPath, string fileName, bool isDocument)
    {
        if (isDocument)
            return MediaCategoryType.Documents;

        if (fullPath.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase) ||
            WhatsAppFileRegex.IsMatch(fileName))
            return MediaCategoryType.WhatsApp;

        if (fullPath.Contains("Telegram", StringComparison.OrdinalIgnoreCase))
            return MediaCategoryType.Telegram;

        if (fullPath.Contains("Screenshot", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains("Captura", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("Screenshot", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("Captura", StringComparison.OrdinalIgnoreCase))
            return MediaCategoryType.Screenshots;

        if (fullPath.Contains(@"\Download\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\Downloads\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\Descargas\", StringComparison.OrdinalIgnoreCase))
            return MediaCategoryType.Downloads;

        return MediaCategoryType.Camera;
    }

    public static DateTime ResolveRealLocalDate(string filePath, string fileName, FileInfo fi, bool isImage)
    {
        // 1. Real camera EXIF DateTimeOriginal (highest accuracy!)
        if (isImage)
        {
            DateTime? exif = SmartMediaAnalyzer.TryReadExifDateTaken(filePath);
            if (exif.HasValue)
                return exif.Value;
        }

        // 2. Date encoded in filename (e.g. IMG_20210412_183000.jpg, IMG-20220215-WA0012.jpg)
        var m = FileNameDateRegex.Match(fileName);
        if (m.Success &&
            int.TryParse(m.Groups[1].Value, out int y) &&
            int.TryParse(m.Groups[2].Value, out int mo) &&
            int.TryParse(m.Groups[3].Value, out int d) &&
            mo >= 1 && mo <= 12 && d >= 1 && d <= 31)
        {
            try
            {
                var parsed = new DateTime(y, mo, d, fi.LastWriteTime.Hour, fi.LastWriteTime.Minute, fi.LastWriteTime.Second);
                if (parsed <= DateTime.Now.AddDays(2))
                    return parsed;
            }
            catch { }
        }

        // 3. Earliest valid filesystem timestamp (Windows often sets CreationTime to copy date while LastWriteTime stays older)
        var candidates = new List<DateTime>();
        if (fi.LastWriteTime.Year >= 1995 && fi.LastWriteTime <= DateTime.Now.AddDays(2))
            candidates.Add(fi.LastWriteTime);
        if (fi.CreationTime.Year >= 1995 && fi.CreationTime <= DateTime.Now.AddDays(2))
            candidates.Add(fi.CreationTime);

        return candidates.Count > 0 ? candidates.Min() : DateTime.Now;
    }
}
