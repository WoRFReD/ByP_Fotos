using System.IO;
using AsistenteFotosAndroid.Models;

namespace AsistenteFotosAndroid.Services;

public class DrivePhotoDiscoverer
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif", ".bmp"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".3gp", ".mkv", ".webm", ".avi", ".m4v"
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx"
    };

    // Folders that should NEVER be scanned on C: or external drives (system, programs, dev caches)
    private static readonly HashSet<string> IgnoredFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "AppData",
        "$Recycle.Bin", "$RECYCLE.BIN", "System Volume Information", "Recovery",
        "PerfLogs", "MSOCache", "WindowsApps", "WpSystem", "Windows.old",
        "Intel", "AMD", "NVIDIA", "Drivers", "Temp", "tmp",
        "node_modules", ".git", ".vs", "bin", "obj", ".nuget", ".cache",
        ".byp_cache", ".byp_takeout_tmp", "__MACOSX", "Config.Msi"
    };

    /// <summary>
    /// Scans the user's PC profile folders and all connected external HDDs / USB drives / secondary drives,
    /// returning a clean, grouped list of folders that actually contain real photos or videos.
    /// Automatically excludes the chosen destinationRoot so it never scans its own output.
    /// </summary>
    public Task<List<DiscoveredPhotoFolder>> DiscoverAsync(
        string? excludeDestinationRoot,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var results = new List<DiscoveredPhotoFolder>();
            string? excludedNorm = null;
            if (!string.IsNullOrWhiteSpace(excludeDestinationRoot))
            {
                try
                {
                    excludedNorm = Path.GetFullPath(excludeDestinationRoot).TrimEnd('\\') + "\\";
                }
                catch { }
            }

            var candidateRoots = new List<(string Path, string Title, string Icon)>();
            var addedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAddRoot(string path, string title, string icon)
            {
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
                string full = Path.GetFullPath(path).TrimEnd('\\');
                if (IsExcluded(full, excludedNorm)) return;
                if (addedRoots.Add(full))
                    candidateRoots.Add((full, title, icon));
            }

            // 1. User's standard Windows folders on PC (safe, zero Windows/ProgramData noise)
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            TryAddRoot(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Imágenes de este PC", "💻");
            TryAddRoot(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "Escritorio de este PC", "💻");
            TryAddRoot(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Vídeos de este PC", "💻");
            TryAddRoot(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Documentos de este PC", "💻");
            TryAddRoot(Path.Combine(userProfile, "Downloads"), "Descargas de este PC", "💻");

            // OneDrive if present
            string oneDrive = Path.Combine(userProfile, "OneDrive");
            if (Directory.Exists(oneDrive))
            {
                TryAddRoot(Path.Combine(oneDrive, "Imágenes"), "OneDrive — Imágenes", "💻");
                TryAddRoot(Path.Combine(oneDrive, "Pictures"), "OneDrive — Pictures", "💻");
            }

            // Custom non-system top-level folders directly on C:\ (e.g. C:\Fotos_Viejas)
            string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(systemRoot))
                {
                    string name = Path.GetFileName(dir);
                    if (IgnoredFolderNames.Contains(name) || name.Equals("Users", StringComparison.OrdinalIgnoreCase) || name.StartsWith("."))
                        continue;
                    if (IsHiddenOrSystem(dir)) continue;
                    TryAddRoot(dir, $"Carpeta en PC ({dir})", "💻");
                }
            }
            catch { }

            // 2. All External HDDs, USB Pendrives, and Secondary Drives (D:\, E:\, F:\...)
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (ct.IsCancellationRequested) break;
                    if (!drive.IsReady) continue;
                    if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) continue;

                    string root = drive.RootDirectory.FullName;
                    if (root.Equals(systemRoot, StringComparison.OrdinalIgnoreCase)) continue;

                    string icon = drive.DriveType == DriveType.Removable ? "💾" : "🗄️";
                    string driveLabel = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                        ? (drive.DriveType == DriveType.Removable ? $"Pendrive ({drive.Name.TrimEnd('\\')})" : $"Disco externo ({drive.Name.TrimEnd('\\')})")
                        : $"{drive.VolumeLabel} ({drive.Name.TrimEnd('\\')})";

                    // Check root files first, and group by top-level folders on the external drive
                    bool hasDirectMediaInRoot = HasDirectMediaFiles(root);
                    if (hasDirectMediaInRoot)
                    {
                        TryAddRoot(root, $"{driveLabel} (todo el disco)", icon);
                    }
                    else
                    {
                        try
                        {
                            foreach (string subDir in Directory.EnumerateDirectories(root))
                            {
                                string name = Path.GetFileName(subDir);
                                if (IgnoredFolderNames.Contains(name) || name.StartsWith(".") || name.StartsWith("$"))
                                    continue;
                                if (IsHiddenOrSystem(subDir)) continue;
                                TryAddRoot(subDir, $"{driveLabel} — {name}", icon);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // 3. Scan each candidate root and count real photos/videos
            foreach (var (rootPath, title, icon) in candidateRoots)
            {
                if (ct.IsCancellationRequested) break;
                statusProgress?.Report($"Buscando fotos en: {title}...");

                var (photos, videos, docs, bytes) = CountMediaInTree(rootPath, excludedNorm, ct);
                // Only propose folders that actually contain at least 1 photo or video
                if (photos + videos > 0)
                {
                    results.Add(new DiscoveredPhotoFolder
                    {
                        FolderPath = rootPath,
                        DisplayTitle = title,
                        DriveIcon = icon,
                        PhotoCount = photos,
                        VideoCount = videos,
                        DocumentCount = docs,
                        TotalBytes = bytes,
                        IsSelected = true
                    });
                }
            }

            // Sort: external drives & largest photo collections first
            results.Sort((a, b) => b.TotalBytes.CompareTo(a.TotalBytes));
            return results;
        }, ct);
    }

    private static (int Photos, int Videos, int Docs, ulong Bytes) CountMediaInTree(
        string rootDir,
        string? excludedNorm,
        CancellationToken ct)
    {
        int photos = 0, videos = 0, docs = 0;
        ulong totalBytes = 0;

        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) break;
            string current = stack.Pop();

            if (IsExcluded(current, excludedNorm))
                continue;

            try
            {
                foreach (string file in Directory.EnumerateFiles(current))
                {
                    if (ct.IsCancellationRequested) break;
                    string ext = Path.GetExtension(file);
                    bool isImg = ImageExtensions.Contains(ext);
                    bool isVid = VideoExtensions.Contains(ext);
                    bool isDoc = DocumentExtensions.Contains(ext);
                    if (!isImg && !isVid && !isDoc) continue;

                    try
                    {
                        var fi = new FileInfo(file);
                        // Skip tiny app icons/thumbnails (< 15 KB) during PC auto-discovery
                        if (isImg && fi.Length < 15 * 1024) continue;
                        if (fi.Length <= 0) continue;

                        if (isImg) photos++;
                        else if (isVid) videos++;
                        else docs++;

                        totalBytes += (ulong)fi.Length;
                    }
                    catch { }
                }
            }
            catch { }

            try
            {
                foreach (string sub in Directory.EnumerateDirectories(current))
                {
                    string name = Path.GetFileName(sub);
                    if (IgnoredFolderNames.Contains(name) || name.StartsWith(".") || name.StartsWith("$"))
                        continue;
                    if (IsExcluded(sub, excludedNorm))
                        continue;
                    if (IsHiddenOrSystem(sub))
                        continue;

                    stack.Push(sub);
                }
            }
            catch { }
        }

        return (photos, videos, docs, totalBytes);
    }

    private static bool HasDirectMediaFiles(string dir)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string ext = Path.GetExtension(file);
                if (ImageExtensions.Contains(ext) || VideoExtensions.Contains(ext))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool IsExcluded(string path, string? excludedNorm)
    {
        if (string.IsNullOrEmpty(excludedNorm)) return false;
        try
        {
            string norm = Path.GetFullPath(path).TrimEnd('\\') + "\\";
            return norm.StartsWith(excludedNorm, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHiddenOrSystem(string dirPath)
    {
        try
        {
            var attrs = File.GetAttributes(dirPath);
            return (attrs & FileAttributes.Hidden) != 0 || (attrs & FileAttributes.System) != 0;
        }
        catch
        {
            return false;
        }
    }
}
