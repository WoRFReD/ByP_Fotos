namespace AsistenteFotosAndroid.Models;

public class BackupOptions
{
    public bool SeparateVideosSubfolder { get; set; } = true;
    public bool SkipWhatsAppGifsAndStickers { get; set; } = true;
    public bool SkipDuplicates { get; set; } = true;
    public bool SeparateWhatsAppMemes { get; set; } = true;
}

public class BackupProgress
{
    public int CompletedCount { get; set; }
    public int TotalCount { get; set; }
    public string CurrentFileName { get; set; } = string.Empty;
    public string CurrentCategoryTitle { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;
    public double Percentage => TotalCount > 0 ? (double)CompletedCount / TotalCount * 100.0 : 0;
}

public class VerifiedCopiedItem
{
    public MediaItemInfo SourceItem { get; set; } = new();
    public string LocalPath { get; set; } = string.Empty;
}

public class BackupResult
{
    public int CopiedCount { get; set; }
    public int SkippedAlreadySavedCount { get; set; }
    public int SkippedDuplicatesCount { get; set; }
    public int SkippedGifsStickersCount { get; set; }
    public int SeparatedMemesCount { get; set; }
    public int FailedCount { get; set; }
    public ulong CopiedBytes { get; set; }
    public bool WasCancelled { get; set; }
    public string DestinationRoot { get; set; } = string.Empty;
    public string MemesReviewFolder { get; set; } = string.Empty;
    public List<VerifiedCopiedItem> VerifiedItems { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}

public class DestinationDriveOption
{
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string Icon { get; set; } = "💻";
    public ulong FreeBytes { get; set; }
}
