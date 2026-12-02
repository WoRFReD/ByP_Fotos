namespace AsistenteFotosAndroid.Models;

public enum DeviceConnectionStatus
{
    Disconnected,
    ChargingOnly,
    LockedOrNoStorage,
    Ready
}

public class DetectedPhoneInfo
{
    public DeviceConnectionStatus Status { get; set; } = DeviceConnectionStatus.Disconnected;
    public string Brand { get; set; } = "Android";
    public string DisplayName { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public int StorageCount { get; set; }
    public ulong TotalStorageBytes { get; set; }
    public ulong FreeStorageBytes { get; set; }
    public string BrandHintTitle { get; set; } = string.Empty;
    public string BrandHintSteps { get; set; } = string.Empty;

    public string StorageSummaryText
    {
        get
        {
            if (TotalStorageBytes == 0) return string.Empty;
            ulong usedBytes = TotalStorageBytes > FreeStorageBytes ? TotalStorageBytes - FreeStorageBytes : 0;
            int usedPercent = (int)Math.Round((double)usedBytes / TotalStorageBytes * 100);
            return $"Espacio usado en el móvil: {FormatBytes(usedBytes)} de {FormatBytes(TotalStorageBytes)} ({usedPercent}%)";
        }
    }

    public string GetSuggestedFolderName()
    {
        string raw = !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName.Trim() : "Mi Móvil";
        foreach (char c in System.IO.Path.GetInvalidFileNameChars())
            raw = raw.Replace(c, ' ');
        while (raw.Contains("  "))
            raw = raw.Replace("  ", " ");
        raw = raw.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(raw))
            raw = "Mi Móvil";
        return $"Copia - {raw}";
    }

    public static string FormatBytes(ulong bytes)
    {
        double value = bytes;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }
        return unitIndex >= 2 ? $"{value:0.0} {units[unitIndex]}" : $"{value:0} {units[unitIndex]}";
    }
}
