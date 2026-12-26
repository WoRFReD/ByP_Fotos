using System.IO;
using System.Text.Json;
using AsistenteFotosAndroid.Models;

namespace AsistenteFotosAndroid.Services;

public class SessionCheckpointService
{
    private static readonly string SessionDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ByP_Fotos");

    private static readonly string SessionFilePath = Path.Combine(SessionDir, "sesion_activa.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public SavedSessionState? LoadActiveSession()
    {
        try
        {
            if (!File.Exists(SessionFilePath))
                return null;

            string json = File.ReadAllText(SessionFilePath);
            var state = JsonSerializer.Deserialize<SavedSessionState>(json);
            if (state == null || string.IsNullOrWhiteSpace(state.DestinationRoot))
                return null;

            return state;
        }
        catch
        {
            return null;
        }
    }

    public void SaveSession(SavedSessionState state)
    {
        try
        {
            Directory.CreateDirectory(SessionDir);
            state.UpdatedAt = DateTime.Now;
            string json = JsonSerializer.Serialize(state, JsonOpts);

            // Atomic write so the session file itself can never be half-written
            string tmpPath = SessionFilePath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, SessionFilePath, overwrite: true);
        }
        catch { }
    }

    public void ClearSession()
    {
        try
        {
            if (File.Exists(SessionFilePath))
                File.Delete(SessionFilePath);
            string tmpPath = SessionFilePath + ".tmp";
            if (File.Exists(tmpPath))
                File.Delete(tmpPath);
        }
        catch { }
    }

    /// <summary>
    /// Cleans up any interrupted *.byp_tmp files in the destination folder and verifies
    /// that the last recorded file before closing was saved completely and intact.
    /// </summary>
    public ResumeVerificationReport VerifyAndCleanDestination(SavedSessionState state)
    {
        var report = new ResumeVerificationReport();
        var notes = new List<string>();

        if (!string.IsNullOrWhiteSpace(state.DestinationRoot) && Directory.Exists(state.DestinationRoot))
        {
            // 1. Delete any half-written *.byp_tmp or .byp_tmp_* files left over from an abrupt close / power loss
            try
            {
                foreach (string pattern in new[] { "*.byp_tmp", ".byp_tmp_*" })
                {
                    foreach (string tmp in Directory.EnumerateFiles(state.DestinationRoot, pattern, SearchOption.AllDirectories))
                    {
                        try
                        {
                            File.Delete(tmp);
                            report.CleanedTempFiles++;
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        // 2. Verify the last file written before closing
        if (!string.IsNullOrWhiteSpace(state.LastVerifiedFilePath))
        {
            if (File.Exists(state.LastVerifiedFilePath))
            {
                var fi = new FileInfo(state.LastVerifiedFilePath);
                bool sizeOk = fi.Length > 0 &&
                              (state.LastVerifiedFileSize == 0 || (ulong)fi.Length == state.LastVerifiedFileSize);
                bool contentOk = sizeOk && SmartMediaAnalyzer.IsFileIntact(state.LastVerifiedFilePath);

                if (contentOk)
                {
                    report.LastFileVerifiedOk = true;
                    notes.Add($"✅ Último archivo verificado intacto: «{Path.GetFileName(state.LastVerifiedFilePath)}».");
                }
                else
                {
                    // Corrupted or truncated — remove so it gets re-copied cleanly
                    try { File.Delete(state.LastVerifiedFilePath); } catch { }
                    report.LastFileWasCorruptedAndRemoved = true;
                    notes.Add($"🔧 El último archivo («{Path.GetFileName(state.LastVerifiedFilePath)}») quedó incompleto al cerrar y se volverá a copiar limpio.");
                }
            }
        }

        if (report.CleanedTempFiles > 0)
        {
            notes.Add($"🧹 Se limpiaron {report.CleanedTempFiles} archivo(s) temporal(es) que quedaron a medias al cerrar.");
        }

        report.SummaryMessage = notes.Count > 0
            ? string.Join(" ", notes)
            : "✅ Carpeta de destino comprobada y lista para continuar.";

        return report;
    }

    // ==================== PERSISTENT DUPLICATE HASH CACHE (CROSS-MISSION & RESUME) ====================

    private class HashCacheEntry
    {
        public string RelativePath { get; set; } = string.Empty;
        public string? Sha256 { get; set; }
        public ulong? DHash { get; set; }
    }

    public static void LoadHashCache(
        string destinationRoot,
        Dictionary<string, string> seenSha256,
        List<(ulong Hash, string LocalPath)> seenDHashes)
    {
        try
        {
            string cachePath = Path.Combine(destinationRoot, ".byp_cache", "hash_index.json");
            if (!File.Exists(cachePath))
                return;

            string json = File.ReadAllText(cachePath);
            var entries = JsonSerializer.Deserialize<List<HashCacheEntry>>(json);
            if (entries == null) return;

            foreach (var e in entries)
            {
                if (string.IsNullOrWhiteSpace(e.RelativePath)) continue;
                string fullPath = Path.Combine(destinationRoot, e.RelativePath);
                if (!File.Exists(fullPath)) continue;

                if (!string.IsNullOrEmpty(e.Sha256))
                    seenSha256.TryAdd(e.Sha256, fullPath);

                if (e.DHash.HasValue)
                    seenDHashes.Add((e.DHash.Value, fullPath));
            }
        }
        catch { }
    }

    public static void SaveHashCache(
        string destinationRoot,
        Dictionary<string, string> seenSha256,
        List<(ulong Hash, string LocalPath)> seenDHashes)
    {
        try
        {
            string cacheDir = Path.Combine(destinationRoot, ".byp_cache");
            Directory.CreateDirectory(cacheDir);

            // Hide the technical cache folder so older adults don't get confused by it
            try
            {
                var dirInfo = new DirectoryInfo(cacheDir);
                dirInfo.Attributes |= FileAttributes.Hidden;
            }
            catch { }

            var byPath = new Dictionary<string, HashCacheEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (var kv in seenSha256)
            {
                string rel = Path.GetRelativePath(destinationRoot, kv.Value);
                if (!byPath.TryGetValue(rel, out var entry))
                {
                    entry = new HashCacheEntry { RelativePath = rel };
                    byPath[rel] = entry;
                }
                entry.Sha256 = kv.Key;
            }

            foreach (var (hash, localPath) in seenDHashes)
            {
                string rel = Path.GetRelativePath(destinationRoot, localPath);
                if (!byPath.TryGetValue(rel, out var entry))
                {
                    entry = new HashCacheEntry { RelativePath = rel };
                    byPath[rel] = entry;
                }
                entry.DHash = hash;
            }

            string cachePath = Path.Combine(cacheDir, "hash_index.json");
            string tmpPath = cachePath + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(byPath.Values.ToList()));
            File.Move(tmpPath, cachePath, overwrite: true);
        }
        catch { }
    }
}
