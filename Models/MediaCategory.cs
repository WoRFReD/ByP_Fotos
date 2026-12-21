using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace AsistenteFotosAndroid.Models;

public enum MediaCategoryType
{
    Camera,
    WhatsApp,
    Telegram,
    Screenshots,
    Downloads,
    Documents
}

public class MediaItemInfo
{
    public string RemotePath { get; set; } = string.Empty;
    public string? ZipArchivePath { get; set; }
    public string FileName { get; set; } = string.Empty;
    public ulong SizeBytes { get; set; }
    public DateTime DateTaken { get; set; }
    public bool HasVerifiedTakeoutDate { get; set; }
    public bool IsVideo { get; set; }
    public bool IsDocument { get; set; }
    public MediaCategoryType Category { get; set; }
    public string CategoryFolderName { get; set; } = string.Empty;
}

public class MediaCategoryGroup : INotifyPropertyChanged
{
    private bool _isSelected = true;
    private int _testLimit;

    public MediaCategoryType CategoryType { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Icon { get; set; } = "📷";
    public string FolderName { get; set; } = string.Empty;
    public List<MediaItemInfo> AllItems { get; set; } = new();
    public ObservableCollection<ImageSource> PreviewThumbnails { get; } = new();

    public int TestLimit
    {
        get => _testLimit;
        set
        {
            _testLimit = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ItemsToCopy));
            OnPropertyChanged(nameof(SummaryLine));
            OnPropertyChanged(nameof(TestLimitBadge));
        }
    }

    public List<MediaItemInfo> ItemsToCopy =>
        TestLimit > 0 ? AllItems.Take(TestLimit).ToList() : AllItems;

    public int TotalCount => AllItems.Count;
    public int PhotosCount => AllItems.Count(i => !i.IsVideo && !i.IsDocument);
    public int VideosCount => AllItems.Count(i => i.IsVideo);
    public int DocumentsCount => AllItems.Count(i => i.IsDocument);
    public ulong TotalBytes => AllItems.Aggregate(0UL, (acc, item) => acc + item.SizeBytes);
    public ulong CopyBytes => ItemsToCopy.Aggregate(0UL, (acc, item) => acc + item.SizeBytes);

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
            if (PhotosCount > 0) parts.Add(PhotosCount == 1 ? "1 foto" : $"{PhotosCount:N0} fotos");
            if (VideosCount > 0) parts.Add(VideosCount == 1 ? "1 vídeo" : $"{VideosCount:N0} vídeos");
            if (DocumentsCount > 0) parts.Add(DocumentsCount == 1 ? "1 documento" : $"{DocumentsCount:N0} documentos");
            string countText = parts.Count > 0 ? string.Join(" y ", parts) : "0 archivos";
            return $"{countText}  ·  {DetectedPhoneInfo.FormatBytes(TotalBytes)}";
        }
    }

    public string TestLimitBadge =>
        TestLimit > 0 && TotalCount > TestLimit
            ? $"Modo prueba: se copiarán las {TestLimit} más recientes ({DetectedPhoneInfo.FormatBytes(CopyBytes)})"
            : string.Empty;

    public bool HasTestLimitBadge => !string.IsNullOrEmpty(TestLimitBadge);

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
