using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AsistenteFotosAndroid.Models;

public enum MissionStatus
{
    Pending,
    InProgress,
    Completed,
    Skipped
}

public class SavedSessionState
{
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// "AllInOne", "Phone", "PcFolders", or "GooglePhotos"
    /// </summary>
    public string Mode { get; set; } = "AllInOne";

    /// <summary>
    /// For AllInOne: 0 = Setup, 1 = Phone, 2 = GooglePhotos, 3 = PcAndDrives, 4 = Finished
    /// </summary>
    public int ActiveMission { get; set; } = 1;

    public MissionStatus PhoneMission { get; set; } = MissionStatus.Pending;
    public MissionStatus GoogleMission { get; set; } = MissionStatus.Pending;
    public MissionStatus PcMission { get; set; } = MissionStatus.Pending;

    public string DestinationRoot { get; set; } = string.Empty;
    public string CustomFolderName { get; set; } = string.Empty;
    public BackupOptions Options { get; set; } = new();

    public List<string> GoogleSources { get; set; } = new();
    public List<string> PcSources { get; set; } = new();

    public bool WasInterruptedDuringCopy { get; set; }
    public string LastVerifiedFilePath { get; set; } = string.Empty;
    public ulong LastVerifiedFileSize { get; set; }
    public string LastVerifiedFileName { get; set; } = string.Empty;

    public int TotalCopiedAcrossMissions { get; set; }
    public int TotalDuplicatesSkippedAcrossMissions { get; set; }
    public int TotalMemesSeparatedAcrossMissions { get; set; }
    public ulong TotalBytesAcrossMissions { get; set; }
}

public class ResumeVerificationReport
{
    public int CleanedTempFiles { get; set; }
    public bool LastFileVerifiedOk { get; set; }
    public bool LastFileWasCorruptedAndRemoved { get; set; }
    public string SummaryMessage { get; set; } = string.Empty;
}

public class DiscoveredPhotoFolder : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public string FolderPath { get; set; } = string.Empty;
    public string DisplayTitle { get; set; } = string.Empty;
    public string DriveIcon { get; set; } = "💻";
    public int PhotoCount { get; set; }
    public int VideoCount { get; set; }
    public int DocumentCount { get; set; }
    public ulong TotalBytes { get; set; }

    public int TotalFiles => PhotoCount + VideoCount + DocumentCount;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public string SummaryLine
    {
        get
        {
            var parts = new List<string>();
            if (PhotoCount > 0) parts.Add(PhotoCount == 1 ? "1 foto" : $"{PhotoCount:N0} fotos");
            if (VideoCount > 0) parts.Add(VideoCount == 1 ? "1 vídeo" : $"{VideoCount:N0} vídeos");
            if (DocumentCount > 0) parts.Add(DocumentCount == 1 ? "1 documento" : $"{DocumentCount:N0} documentos");
            string counts = parts.Count > 0 ? string.Join(", ", parts) : "0 archivos";
            return $"{counts}  ·  {DetectedPhoneInfo.FormatBytes(TotalBytes)}";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
