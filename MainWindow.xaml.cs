using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using AsistenteFotosAndroid.Models;
using AsistenteFotosAndroid.Services;

namespace AsistenteFotosAndroid;

public partial class MainWindow : Window
{
    private enum WizardMode
    {
        Phone,
        PcFolders,
        GooglePhotos
    }

    private readonly int _testLimit;
    private readonly UsbAndroidDetector _detector = new();
    private readonly AndroidMediaScanner _scanner = new();
    private readonly LocalFolderScanner _localScanner = new();
    private readonly GoogleTakeoutScanner _googleScanner = new();
    private readonly DrivePhotoDiscoverer _driveDiscoverer = new();
    private readonly SessionCheckpointService _checkpoint = new();
    private readonly BackupService _backupService = new();
    private readonly OtaUpdateService _otaService = new();
    private readonly VoiceGuideService _voice = new();
    private readonly DispatcherTimer _pollTimer;

    private OtaReleaseInfo? _availableUpdate;
    private bool _isDownloadingOta;

    private WizardMode _mode = WizardMode.Phone;
    private bool _isAllInOne;
    private int _allInOneMission; // 0 = Setup, 1 = Phone, 2 = Google, 3 = PC & Drives, 4 = Finale
    private SavedSessionState? _activeSession;
    private bool _isCopying;

    private int _currentStep; // 0 = Home, -1 = AllInOneSetup, 1..5 = Wizard steps
    private bool _isDetecting;
    private DeviceConnectionStatus _lastSpokenStatus = DeviceConnectionStatus.Disconnected;
    private DetectedPhoneInfo _currentPhone = new();
    private readonly ObservableCollection<string> _pcSourceFolders = new();
    private readonly ObservableCollection<DiscoveredPhotoFolder> _discoveredFolders = new();
    private readonly ObservableCollection<string> _googleSources = new();
    private List<MediaCategoryGroup> _scannedCategories = new();
    private string _selectedDestination = string.Empty;
    private string _customFolderName = string.Empty;
    private bool _userPickedCustomDestination;
    private BackupResult? _lastBackupResult;

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _copyCts;
    private CancellationTokenSource? _discoverCts;

    public MainWindow(int testLimit)
    {
        InitializeComponent();
        _testLimit = testLimit;

        VersionBadgeText.Text = $"v{App.AppVersion}";
        Title = _testLimit > 0
            ? $"B&P — Backup SmartPhone & Ordena tus Fotos en PC v{App.AppVersion} [MODO PRUEBA: {_testLimit} por carpeta]"
            : $"B&P — Backup SmartPhone & Ordena tus Fotos en PC v{App.AppVersion}";

        if (_testLimit > 0)
        {
            TestModeBanner.Visibility = Visibility.Visible;
            TestModeBannerText.Text = $"🧪 MODO PRUEBA · Máx. {_testLimit} por carpeta";
        }

        PcFoldersItemsControl.ItemsSource = _pcSourceFolders;
        DiscoveredFoldersItemsControl.ItemsSource = _discoveredFolders;
        GoogleSourcesItemsControl.ItemsSource = _googleSources;

        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        _selectedDestination = Path.Combine(pictures, "Fotos Organizadas");

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _pollTimer.Tick += async (_, _) => await PollPhoneAsync();
        _pollTimer.Start();

        Loaded += async (_, _) =>
        {
            // Fit window flush from the top of the screen down to the taskbar, centered horizontally
            var wa = SystemParameters.WorkArea;
            Width = Math.Max(MinWidth, Math.Min(860, wa.Width * 0.94));
            Height = wa.Height;
            Left = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
            Top = wa.Top;

            ShowStep(0);
            RefreshResumeBanner();
            await PollPhoneAsync();
            _ = CheckOtaAsync(showUpToDateMessage: false);
        };

        Closing += (_, _) =>
        {
            if (_isCopying || _isAllInOne)
            {
                if (_isCopying)
                {
                    _copyCts?.Cancel();
                    if (_activeSession != null)
                        _activeSession.WasInterruptedDuringCopy = true;
                }
                PersistCurrentSession();
            }
        };

        Closed += (_, _) =>
        {
            PowerKeepAwakeService.ForceReset();
            _pollTimer.Stop();
            _scanCts?.Cancel();
            _thumbCts?.Cancel();
            _copyCts?.Cancel();
            _discoverCts?.Cancel();
            _voice.Dispose();
        };
    }

    // ==================== WIZARD NAVIGATION & MODE SELECTION ====================

    private void ShowStep(int step)
    {
        _currentStep = step;

        HomePanel.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        AllInOneSetupPanel.Visibility = step == -1 ? Visibility.Visible : Visibility.Collapsed;
        BackHomeHeaderBtn.Visibility = step != 0 ? Visibility.Visible : Visibility.Collapsed;
        PauseSaveHeaderBtn.Visibility = (_isAllInOne && step != 0) ? Visibility.Visible : Visibility.Collapsed;
        AllInOneBar.Visibility = (_isAllInOne && step != 0) ? Visibility.Visible : Visibility.Collapsed;
        StepperBar.Visibility = step > 0 ? Visibility.Visible : Visibility.Collapsed;

        Step1Panel.Visibility = (step == 1 && _mode == WizardMode.Phone) ? Visibility.Visible : Visibility.Collapsed;
        PcStep1Panel.Visibility = (step == 1 && _mode == WizardMode.PcFolders) ? Visibility.Visible : Visibility.Collapsed;
        GoogleStep1Panel.Visibility = (step == 1 && _mode == WizardMode.GooglePhotos) ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3Panel.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        Step4Panel.Visibility = step == 4 ? Visibility.Visible : Visibility.Collapsed;
        Step5Panel.Visibility = step == 5 ? Visibility.Visible : Visibility.Collapsed;

        // Show All-in-One skip buttons only when inside All-in-One mode
        PhoneAllInOneSkipBar.Visibility = _isAllInOne ? Visibility.Visible : Visibility.Collapsed;
        GoogleAllInOneSkipBtn.Visibility = _isAllInOne ? Visibility.Visible : Visibility.Collapsed;
        PcAllInOneSkipBtn.Visibility = _isAllInOne ? Visibility.Visible : Visibility.Collapsed;

        StepText1.Text = _mode switch
        {
            WizardMode.PcFolders => "1. PC y Discos",
            WizardMode.GooglePhotos => "1. Google Takeout",
            _ => "1. Conectar móvil"
        };

        if (step > 0)
            UpdateStepperVisuals(step);

        if (_isAllInOne && step != 0)
            UpdateAllInOneMissionBar();

        if (step == 0)
            RefreshResumeBanner();

        // Poll USB on Home (for live phone badge) and on Phone Step 1
        if (step == 0 || (step == 1 && _mode == WizardMode.Phone))
            _pollTimer.Start();
        else
            _pollTimer.Stop();
    }

    private void UpdateStepperVisuals(int activeStep)
    {
        var pills = new[] { StepPill1, StepPill2, StepPill3, StepPill4, StepPill5 };
        var texts = new[] { StepText1, StepText2, StepText3, StepText4, StepText5 };

        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0xF6, 0xFF));
        var doneBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xFD, 0xF4));
        var activeFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x25, 0x63, 0xEB));
        var doneFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0xA3, 0x4A));
        var mutedFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x64, 0x74, 0x8B));

        for (int i = 0; i < 5; i++)
        {
            int num = i + 1;
            if (num == activeStep)
            {
                pills[i].Background = activeBg;
                texts[i].Foreground = activeFg;
                texts[i].FontWeight = FontWeights.Bold;
            }
            else if (num < activeStep)
            {
                pills[i].Background = doneBg;
                texts[i].Foreground = doneFg;
                texts[i].FontWeight = FontWeights.SemiBold;
            }
            else
            {
                pills[i].Background = System.Windows.Media.Brushes.Transparent;
                texts[i].Foreground = mutedFg;
                texts[i].FontWeight = FontWeights.Normal;
            }
        }
    }

    private async void ChoosePhoneMode_Click(object sender, RoutedEventArgs e)
    {
        _isAllInOne = false;
        _activeSession = null;
        _mode = WizardMode.Phone;
        _userPickedCustomDestination = false;
        _customFolderName = string.Empty;
        _lastSpokenStatus = DeviceConnectionStatus.Disconnected;
        ShowStep(1);
        await PollPhoneAsync();
    }

    private void ChoosePcMode_Click(object sender, RoutedEventArgs e)
    {
        _isAllInOne = false;
        _activeSession = null;
        _mode = WizardMode.PcFolders;
        _userPickedCustomDestination = false;
        _customFolderName = string.Empty;
        RefreshPcFoldersUi();
        ShowStep(1);
        _voice.Speak("Pulsa buscar fotos en este PC y discos externos para encontrar todas tus fotos automáticamente, o añade carpetas a mano.");
    }

    private void ChooseGooglePhotosMode_Click(object sender, RoutedEventArgs e)
    {
        _isAllInOne = false;
        _activeSession = null;
        _mode = WizardMode.GooglePhotos;
        _userPickedCustomDestination = false;
        _customFolderName = string.Empty;
        RefreshGoogleSourcesUi();
        ShowStep(1);
        _voice.Speak("Vamos a rescatar tus fotos de Google Fotos. Si aún no tienes los archivos zip de Google Takeout, pulsa abrir Google Takeout. Si ya los descargaste, añádelos abajo.");
    }

    // ==================== ALL-IN-ONE COMPLETE RESCUE + PAUSE / RESUME ====================

    private void ChooseAllInOneMode_Click(object sender, RoutedEventArgs e)
    {
        _isAllInOne = true;
        _allInOneMission = 0;
        _userPickedCustomDestination = false;
        _customFolderName = "Rescate Completo";

        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        _selectedDestination = Path.Combine(pictures, "Rescate Completo");

        _activeSession = new SavedSessionState
        {
            Mode = "AllInOne",
            ActiveMission = 0,
            DestinationRoot = _selectedDestination,
            CustomFolderName = _customFolderName,
            Options = ReadCurrentBackupOptions()
        };

        var options = _backupService.GetSuggestedDestinations(_customFolderName);
        AllInOneDestinationsItemsControl.ItemsSource = options;
        if (options.Count > 0)
            _selectedDestination = options[0].FullPath;

        RefreshAllInOneDestinationDisplay();
        ShowStep(-1);
        _voice.Speak("Bienvenido al Rescate Completo. Primero elige dónde guardaremos todas tus fotos del móvil, Google Fotos, ordenador y discos externos en un solo lugar sin duplicados.");
    }

    private void SelectAllInOneDestination_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string path)
        {
            _selectedDestination = path;
            _userPickedCustomDestination = true;
            RefreshAllInOneDestinationDisplay();
        }
    }

    private void BrowseAllInOneDestination_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Elige la carpeta maestra donde guardar todo el Rescate Completo",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_selectedDestination)
                ? _selectedDestination
                : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            _selectedDestination = dialog.SelectedPath;
            _userPickedCustomDestination = true;
            RefreshAllInOneDestinationDisplay();
        }
    }

    private void RefreshAllInOneDestinationDisplay()
    {
        AllInOneDestText.Text = _selectedDestination;
        ulong freeBytes = BackupService.GetFreeBytesForPath(_selectedDestination);
        AllInOneDestSpaceText.Text = freeBytes > 0
            ? $"✅ Espacio libre en esta unidad: {DetectedPhoneInfo.FormatBytes(freeBytes)}"
            : "Carpeta seleccionada lista";
        if (_activeSession != null)
            _activeSession.DestinationRoot = _selectedDestination;
    }

    private async void StartAllInOneMission1_Click(object sender, RoutedEventArgs e)
    {
        _userPickedCustomDestination = true;
        _allInOneMission = 1;
        _mode = WizardMode.Phone;
        _lastSpokenStatus = DeviceConnectionStatus.Disconnected;

        if (_activeSession != null)
        {
            _activeSession.DestinationRoot = _selectedDestination;
            _activeSession.ActiveMission = 1;
            _activeSession.PhoneMission = MissionStatus.InProgress;
            PersistCurrentSession();
        }

        ShowStep(1);
        await PollPhoneAsync();
    }

    private void SkipPhoneMission_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSession != null)
            _activeSession.PhoneMission = MissionStatus.Skipped;
        EnterAllInOneMission2Google();
    }

    private void SkipGoogleMission_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSession != null)
            _activeSession.GoogleMission = MissionStatus.Skipped;
        EnterAllInOneMission3Pc();
    }

    private void SkipPcMission_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSession != null)
            _activeSession.PcMission = MissionStatus.Skipped;
        ShowAllInOneGrandFinale();
    }

    private void EnterAllInOneMission2Google()
    {
        _allInOneMission = 2;
        _mode = WizardMode.GooglePhotos;
        if (_activeSession != null)
        {
            _activeSession.ActiveMission = 2;
            _activeSession.GoogleMission = MissionStatus.InProgress;
            PersistCurrentSession();
        }
        RefreshGoogleSourcesUi();
        ShowStep(1);
        _voice.Speak("Misión 2: Google Fotos. Añade tus archivos zip de Google Takeout, o pulsa pausar si aún estás esperando el correo de Google.");
    }

    private void EnterAllInOneMission3Pc()
    {
        _allInOneMission = 3;
        _mode = WizardMode.PcFolders;
        if (_activeSession != null)
        {
            _activeSession.ActiveMission = 3;
            _activeSession.PcMission = MissionStatus.InProgress;
            PersistCurrentSession();
        }
        RefreshPcFoldersUi();
        ShowStep(1);
        _voice.Speak("Misión 3: Ordenador y discos externos. Pulsa el botón azul para buscar automáticamente fotos en este ordenador y en cualquier disco duro externo conectado.");
    }

    private void ContinueNextAllInOneMission_Click(object sender, RoutedEventArgs e)
    {
        if (_allInOneMission == 1)
            EnterAllInOneMission2Google();
        else if (_allInOneMission == 2)
            EnterAllInOneMission3Pc();
        else
            ShowAllInOneGrandFinale();
    }

    private void ShowAllInOneGrandFinale()
    {
        _allInOneMission = 4;
        var summary = _activeSession ?? new SavedSessionState { DestinationRoot = _selectedDestination };
        _checkpoint.ClearSession();

        ShowStep(5);
        AllInOneNextMissionCard.Visibility = Visibility.Collapsed;
        SafeDeleteCard.Visibility = Visibility.Collapsed;
        GoogleCloudCleanupCard.Visibility = Visibility.Collapsed;
        PcOriginalsSafeCard.Visibility = Visibility.Visible;

        FinishHeadlineText.Text = "🏆 ¡Rescate Completo terminado con éxito!";
        var lines = new List<string>
        {
            $"• 📱 Móvil Android: {FormatMissionStatus(summary.PhoneMission)}",
            $"• ☁️ Google Fotos (15 GB): {FormatMissionStatus(summary.GoogleMission)}",
            $"• 💻 PC y Discos Externos: {FormatMissionStatus(summary.PcMission)}",
            $"• 💾 Total archivos guardados: {summary.TotalCopiedAcrossMissions:N0} ({DetectedPhoneInfo.FormatBytes(summary.TotalBytesAcrossMissions)})"
        };
        if (summary.TotalDuplicatesSkippedAcrossMissions > 0)
            lines.Add($"• 👯 Total duplicados evitados entre móvil, Google y discos: {summary.TotalDuplicatesSkippedAcrossMissions:N0}");
        if (summary.TotalMemesSeparatedAcrossMissions > 0)
            lines.Add($"• 🧹 Posibles memes apartados: {summary.TotalMemesSeparatedAcrossMissions:N0}");
        lines.Add($"Carpeta maestra: {summary.DestinationRoot}");

        FinishSummaryText.Text = string.Join("\n", lines);
        _lastBackupResult = new BackupResult
        {
            DestinationRoot = summary.DestinationRoot,
            MemesReviewFolder = Path.Combine(summary.DestinationRoot, BackupService.MemesReviewFolderName)
        };
        OpenMemesFolderBtn.Visibility = Directory.Exists(_lastBackupResult.MemesReviewFolder) ? Visibility.Visible : Visibility.Collapsed;
        _voice.Speak("¡Enhorabuena! El Rescate Completo ha terminado. Todas tus fotos del móvil, Google Fotos, ordenador y discos externos están guardadas y ordenadas sin duplicados.");
    }

    private static string FormatMissionStatus(MissionStatus status) => status switch
    {
        MissionStatus.Completed => "✅ Completado",
        MissionStatus.Skipped => "⏭️ Saltado",
        _ => "⬜ Pendiente"
    };

    private void UpdateAllInOneMissionBar()
    {
        var pills = new[] { MissionPill0, MissionPill1, MissionPill2, MissionPill3, MissionPill4 };
        var texts = new[] { MissionText0, MissionText1, MissionText2, MissionText3, MissionText4 };

        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xED, 0xE9, 0xFE));
        var doneBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xFD, 0xF4));
        var activeFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6D, 0x28, 0xD9));
        var doneFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0xA3, 0x4A));
        var mutedFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x64, 0x74, 0x8B));

        for (int i = 0; i < 5; i++)
        {
            if (i == _allInOneMission)
            {
                pills[i].Background = activeBg;
                texts[i].Foreground = activeFg;
                texts[i].FontWeight = FontWeights.Bold;
            }
            else if (i < _allInOneMission)
            {
                pills[i].Background = doneBg;
                texts[i].Foreground = doneFg;
                texts[i].FontWeight = FontWeights.SemiBold;
            }
            else
            {
                pills[i].Background = System.Windows.Media.Brushes.Transparent;
                texts[i].Foreground = mutedFg;
                texts[i].FontWeight = FontWeights.Normal;
            }
        }
    }

    private void PauseAndSaveSession_Click(object sender, RoutedEventArgs e)
    {
        if (_isCopying)
        {
            _copyCts?.Cancel();
            if (_activeSession != null)
                _activeSession.WasInterruptedDuringCopy = true;
        }

        PersistCurrentSession();
        System.Windows.MessageBox.Show(
            $"✅ Progreso guardado correctamente.\n\nPuedes cerrar el programa tranquilo. La próxima vez que abras B&P verás el botón verde «▶️ Continuar donde lo dejé» (y comprobaremos automáticamente que tu última foto se guardó perfecta).\n\nCarpeta destino: {_selectedDestination}",
            "Progreso guardado para mañana",
            MessageBoxButton.OK,
            MessageBoxImage.Information);

        _scanCts?.Cancel();
        _thumbCts?.Cancel();
        _discoverCts?.Cancel();
        ShowStep(0);
    }

    private void PersistCurrentSession()
    {
        if (string.IsNullOrWhiteSpace(_selectedDestination))
            return;

        _activeSession ??= new SavedSessionState();
        _activeSession.Mode = _isAllInOne ? "AllInOne" : _mode.ToString();
        _activeSession.ActiveMission = _allInOneMission;
        _activeSession.DestinationRoot = _selectedDestination;
        _activeSession.CustomFolderName = _customFolderName;
        _activeSession.Options = ReadCurrentBackupOptions();
        _activeSession.GoogleSources = _googleSources.ToList();
        _activeSession.PcSources = GetAllSelectedPcFolders();

        _checkpoint.SaveSession(_activeSession);
    }

    private void RefreshResumeBanner()
    {
        var saved = _checkpoint.LoadActiveSession();
        if (saved == null)
        {
            ResumeSessionBanner.Visibility = Visibility.Collapsed;
            return;
        }

        ResumeSessionBanner.Visibility = Visibility.Visible;
        string modeLabel = saved.Mode switch
        {
            "AllInOne" => "Rescate Completo (Todo en Uno)",
            "GooglePhotos" => "Rescatar Google Fotos (15 GB)",
            "PcFolders" => "Organizar PC y Discos Externos",
            _ => "Copia desde móvil Android"
        };

        ResumeSessionTitleText.Text = $"Tienes un «{modeLabel}» guardado ({saved.UpdatedAt:dd/MM HH:mm})";

        var details = new List<string>();
        if (saved.Mode == "AllInOne")
        {
            details.Add($"Móvil: {FormatMissionStatus(saved.PhoneMission)}  ·  Google Fotos: {FormatMissionStatus(saved.GoogleMission)}  ·  PC/Discos: {FormatMissionStatus(saved.PcMission)}");
        }
        else if (saved.WasInterruptedDuringCopy)
        {
            details.Add("Se pausó o cerró durante la copia — al continuar verificaremos el último archivo y seguiremos sin duplicar nada.");
        }

        details.Add($"Destino: {saved.DestinationRoot}");
        if (!string.IsNullOrWhiteSpace(saved.LastVerifiedFileName))
            details.Add($"Último archivo guardado: {saved.LastVerifiedFileName}");

        ResumeSessionDetailsText.Text = string.Join("\n", details);
    }

    private async void ResumeSavedSession_Click(object sender, RoutedEventArgs e)
    {
        var saved = _checkpoint.LoadActiveSession();
        if (saved == null)
        {
            RefreshResumeBanner();
            return;
        }

        // Verify destination integrity: clean half-written *.byp_tmp files and verify the last saved photo
        var report = await Task.Run(() => _checkpoint.VerifyAndCleanDestination(saved));
        ResumeVerificationText.Text = report.SummaryMessage;
        ResumeVerificationBanner.Visibility = Visibility.Visible;

        _activeSession = saved;
        _selectedDestination = saved.DestinationRoot;
        _customFolderName = saved.CustomFolderName;
        _userPickedCustomDestination = true;

        SeparateVideosCheckbox.IsChecked = saved.Options.SeparateVideosSubfolder;
        SkipDuplicatesCheckbox.IsChecked = saved.Options.SkipDuplicates;
        SkipGifsCheckbox.IsChecked = saved.Options.SkipWhatsAppGifsAndStickers;
        SeparateMemesCheckbox.IsChecked = saved.Options.SeparateWhatsAppMemes;

        _googleSources.Clear();
        foreach (string s in saved.GoogleSources.Where(p => File.Exists(p) || Directory.Exists(p)))
            _googleSources.Add(s);

        _pcSourceFolders.Clear();
        foreach (string p in saved.PcSources.Where(Directory.Exists))
            _pcSourceFolders.Add(p);

        if (saved.Mode == "AllInOne")
        {
            _isAllInOne = true;
            _allInOneMission = Math.Clamp(saved.ActiveMission, 0, 3);
            if (_allInOneMission == 0)
            {
                var options = _backupService.GetSuggestedDestinations(string.IsNullOrWhiteSpace(_customFolderName) ? "Rescate Completo" : _customFolderName);
                AllInOneDestinationsItemsControl.ItemsSource = options;
                RefreshAllInOneDestinationDisplay();
                ShowStep(-1);
            }
            else if (_allInOneMission == 1)
            {
                _mode = WizardMode.Phone;
                ShowStep(1);
                await PollPhoneAsync();
            }
            else if (_allInOneMission == 2)
            {
                EnterAllInOneMission2Google();
            }
            else
            {
                EnterAllInOneMission3Pc();
            }
        }
        else
        {
            _isAllInOne = false;
            if (saved.Mode == "GooglePhotos")
            {
                _mode = WizardMode.GooglePhotos;
                RefreshGoogleSourcesUi();
                ShowStep(1);
            }
            else if (saved.Mode == "PcFolders")
            {
                _mode = WizardMode.PcFolders;
                RefreshPcFoldersUi();
                ShowStep(1);
            }
            else
            {
                _mode = WizardMode.Phone;
                ShowStep(1);
                await PollPhoneAsync();
            }
        }

        _voice.Speak($"Sesión recuperada. {report.SummaryMessage}");
    }

    private void DiscardSavedSession_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            "¿Seguro que quieres descartar el progreso guardado para empezar de cero?\n\n(Las fotos que ya se copiaron en tu carpeta destino NO se borrarán).",
            "Descartar sesión guardada",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
            _checkpoint.ClearSession();
            _activeSession = null;
            ResumeVerificationBanner.Visibility = Visibility.Collapsed;
            RefreshResumeBanner();
        }
    }

    private void DismissResumeToast_Click(object sender, RoutedEventArgs e)
    {
        ResumeVerificationBanner.Visibility = Visibility.Collapsed;
    }

    private BackupOptions ReadCurrentBackupOptions() => new()
    {
        SeparateVideosSubfolder = SeparateVideosCheckbox.IsChecked == true,
        SkipDuplicates = SkipDuplicatesCheckbox.IsChecked == true,
        SkipWhatsAppGifsAndStickers = SkipGifsCheckbox.IsChecked == true,
        SeparateWhatsAppMemes = SeparateMemesCheckbox.IsChecked == true
    };

    // ==================== GOOGLE PHOTOS STEP 1: TAKEOUT GUIDE & PICKER ====================

    private void OpenGoogleTakeout_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl("https://takeout.google.com/settings/takeout/custom/photos");
    }

    private void AddGoogleTakeoutZips_Click(object sender, RoutedEventArgs e)
    {
        string downloadsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");

        using var dialog = new System.Windows.Forms.OpenFileDialog
        {
            Title = "Elige los archivos .ZIP descargados de Google Takeout",
            Filter = "Archivos ZIP de Google Takeout (*.zip)|*.zip|Todos los archivos (*.*)|*.*",
            Multiselect = true,
            InitialDirectory = Directory.Exists(downloadsDir)
                ? downloadsDir
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && dialog.FileNames.Length > 0)
        {
            foreach (string file in dialog.FileNames)
            {
                if (!_googleSources.Any(s => s.Equals(file, StringComparison.OrdinalIgnoreCase)))
                    _googleSources.Add(file);
            }
            RefreshGoogleSourcesUi();
        }
    }

    private void AddGoogleTakeoutFolder_Click(object sender, RoutedEventArgs e)
    {
        string downloadsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");

        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Elige una carpeta de Google Takeout ya descomprimida",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(downloadsDir)
                ? downloadsDir
                : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            string chosen = dialog.SelectedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!_googleSources.Any(s => s.Equals(chosen, StringComparison.OrdinalIgnoreCase)))
            {
                _googleSources.Add(chosen);
                RefreshGoogleSourcesUi();
            }
        }
    }

    private void AutoFindTakeoutZips_Click(object sender, RoutedEventArgs e)
    {
        string downloadsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");

        if (!Directory.Exists(downloadsDir))
        {
            System.Windows.MessageBox.Show(
                "No hemos encontrado la carpeta Descargas.",
                "Buscar ZIPs de Google Takeout",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var found = Directory.GetFiles(downloadsDir, "takeout*.zip", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (found.Count == 0)
        {
            System.Windows.MessageBox.Show(
                "No hemos encontrado ningún archivo «takeout*.zip» en tu carpeta Descargas.\n\nSi los guardaste en otro sitio, pulsa «📦 Añadir archivos .ZIP de Takeout» para seleccionarlos.",
                "Sin ZIPs en Descargas",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        int added = 0;
        foreach (string zip in found)
        {
            if (!_googleSources.Any(s => s.Equals(zip, StringComparison.OrdinalIgnoreCase)))
            {
                _googleSources.Add(zip);
                added++;
            }
        }

        RefreshGoogleSourcesUi();
        if (added > 0)
            _voice.Speak($"Hemos encontrado y añadido {added} archivos zip de Google Takeout en tu carpeta Descargas.");
    }

    private void RemoveGoogleSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string source)
        {
            _googleSources.Remove(source);
            RefreshGoogleSourcesUi();
        }
    }

    private void RefreshGoogleSourcesUi()
    {
        bool hasSources = _googleSources.Count > 0;
        GoogleSourcesEmptyHint.Visibility = hasSources ? Visibility.Collapsed : Visibility.Visible;
        StartGoogleScanBtn.IsEnabled = hasSources;
        StartGoogleScanBtn.Content = hasSources
            ? (_googleSources.Count == 1
                ? "🔍 Analizar 1 archivo/carpeta Takeout  →"
                : $"🔍 Analizar {_googleSources.Count} archivos/carpetas Takeout  →")
            : "🔍 Analizar Google Takeout  →";
    }

    private async void StartGoogleScan_Click(object sender, RoutedEventArgs e)
    {
        if (_googleSources.Count == 0) return;

        ShowStep(2);
        ScanningCard.Visibility = Visibility.Visible;
        ScanResultsPanel.Visibility = Visibility.Collapsed;
        NoPhotosFoundCard.Visibility = Visibility.Collapsed;
        ScanStatusText.Text = "Leyendo archivos de Google Takeout y recuperando fechas reales desde los JSON...";
        ScanWarningText.Text = "Tus archivos .zip originales no se modificarán ni borrarán.";

        _scanCts?.Cancel();
        _thumbCts?.Cancel();
        _scanCts = new CancellationTokenSource();

        _voice.Speak("Analizando tus archivos de Google Takeout y recuperando la fecha real de cada foto.");

        var progress = new Progress<string>(msg => ScanStatusText.Text = msg);

        PowerKeepAwakeService.PreventSleep();
        try
        {
            _scannedCategories = await _googleScanner.ScanAsync(
                _googleSources.ToList(),
                _testLimit,
                progress,
                _scanCts.Token);

            DisplayScanResults();

            if (_scannedCategories.Sum(c => c.TotalCount) > 0)
            {
                _thumbCts = new CancellationTokenSource();
                _ = _googleScanner.LoadPreviewThumbnailsAsync(_scannedCategories, Dispatcher, _thumbCts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ScanningCard.Visibility = Visibility.Collapsed;
            System.Windows.MessageBox.Show($"Error al analizar Google Takeout:\n{ex.Message}", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
            ShowStep(1);
        }
        finally
        {
            PowerKeepAwakeService.AllowSleep();
        }
    }

    private async void GoHome_Click(object sender, RoutedEventArgs e)
    {
        if (_isAllInOne)
            PersistCurrentSession();

        _scanCts?.Cancel();
        _thumbCts?.Cancel();
        _copyCts?.Cancel();
        _discoverCts?.Cancel();
        _isAllInOne = false;
        _userPickedCustomDestination = false;
        _customFolderName = string.Empty;
        ShowStep(0);
        await PollPhoneAsync();
    }

    // ==================== PC & EXTERNAL DRIVES STEP 1: AUTO-DISCOVER + MULTI-FOLDER PICKER ====================

    private async void AutoDiscoverPcAndDrives_Click(object sender, RoutedEventArgs e)
    {
        _discoverCts?.Cancel();
        _discoverCts = new CancellationTokenSource();

        AutoDiscoverDrivesBtn.IsEnabled = false;
        PcDiscoverStatusBar.Visibility = Visibility.Visible;
        PcDiscoverStatusText.Text = "Buscando carpetas con fotos en tu PC, discos duros externos y pendrives...";
        _voice.Speak("Buscando fotos en tu ordenador y en los discos duros externos conectados.");

        var progress = new Progress<string>(msg => PcDiscoverStatusText.Text = msg);

        PowerKeepAwakeService.PreventSleep();
        try
        {
            string? excludeDest = _isAllInOne || _userPickedCustomDestination ? _selectedDestination : null;
            var found = await _driveDiscoverer.DiscoverAsync(excludeDest, progress, _discoverCts.Token);

            _discoveredFolders.Clear();
            foreach (var item in found)
                _discoveredFolders.Add(item);

            DiscoveredFoldersPanel.Visibility = _discoveredFolders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshPcFoldersUi();

            if (_discoveredFolders.Count == 0)
            {
                System.Windows.MessageBox.Show(
                    "No hemos encontrado carpetas con fotos automáticamente. Si tienes tus fotos en una ruta especial, pulsa «➕ Añadir carpeta manualmente».",
                    "Búsqueda completada",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {
                int totalPhotos = _discoveredFolders.Sum(f => f.TotalFiles);
                _voice.Speak($"Hemos encontrado {_discoveredFolders.Count} carpetas con {totalPhotos} archivos entre tu ordenador y discos externos. Marca las que quieras incluir y pulsa analizar.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Error buscando en los discos:\n{ex.Message}", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            PowerKeepAwakeService.AllowSleep();
            PcDiscoverStatusBar.Visibility = Visibility.Collapsed;
            AutoDiscoverDrivesBtn.IsEnabled = true;
        }
    }

    private void DiscoveredFolderCheckbox_Changed(object sender, RoutedEventArgs e)
    {
        RefreshPcFoldersUi();
    }

    private List<string> GetAllSelectedPcFolders()
    {
        var combined = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in _discoveredFolders.Where(f => f.IsSelected))
        {
            if (seen.Add(d.FolderPath))
                combined.Add(d.FolderPath);
        }
        foreach (string manual in _pcSourceFolders)
        {
            if (seen.Add(manual))
                combined.Add(manual);
        }
        return combined;
    }

    private void AddPcFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Elige una carpeta con fotos, vídeos o documentos para organizar",
            UseDescriptionForTitle = true,
            SelectedPath = _pcSourceFolders.Count > 0
                ? Path.GetDirectoryName(_pcSourceFolders[^1]) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
                : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            string chosen = dialog.SelectedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!_pcSourceFolders.Any(f => f.Equals(chosen, StringComparison.OrdinalIgnoreCase)))
            {
                _pcSourceFolders.Add(chosen);
                RefreshPcFoldersUi();
            }
        }
    }

    private void RemovePcFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string folder)
        {
            _pcSourceFolders.Remove(folder);
            RefreshPcFoldersUi();
        }
    }

    private void RefreshPcFoldersUi()
    {
        var selected = GetAllSelectedPcFolders();
        bool hasFolders = selected.Count > 0;
        PcFoldersEmptyHint.Visibility = (_discoveredFolders.Count == 0 && _pcSourceFolders.Count == 0) ? Visibility.Visible : Visibility.Collapsed;
        StartPcScanBtn.IsEnabled = hasFolders;
        StartPcScanBtn.Content = hasFolders
            ? (selected.Count == 1
                ? "🔍 Analizar 1 carpeta seleccionada  →"
                : $"🔍 Analizar {selected.Count} carpetas seleccionadas  →")
            : "🔍 Analizar carpetas seleccionadas  →";
    }

    private async void StartPcScan_Click(object sender, RoutedEventArgs e)
    {
        var foldersToScan = GetAllSelectedPcFolders();
        if (foldersToScan.Count == 0) return;

        ShowStep(2);
        ScanningCard.Visibility = Visibility.Visible;
        ScanResultsPanel.Visibility = Visibility.Collapsed;
        NoPhotosFoundCard.Visibility = Visibility.Collapsed;
        ScanStatusText.Text = "Leyendo tus carpetas del PC y discos externos...";
        ScanWarningText.Text = "Tus carpetas y discos originales no se modificarán ni borrarán.";

        _scanCts?.Cancel();
        _thumbCts?.Cancel();
        _scanCts = new CancellationTokenSource();

        _voice.Speak("Analizando tus carpetas y leyendo la fecha real de cada foto.");

        var progress = new Progress<string>(msg => ScanStatusText.Text = msg);

        PowerKeepAwakeService.PreventSleep();
        try
        {
            _scannedCategories = await _localScanner.ScanAsync(
                foldersToScan,
                _testLimit,
                progress,
                _scanCts.Token);

            DisplayScanResults();

            if (_scannedCategories.Sum(c => c.TotalCount) > 0)
            {
                _thumbCts = new CancellationTokenSource();
                _ = _localScanner.LoadPreviewThumbnailsAsync(_scannedCategories, Dispatcher, _thumbCts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ScanningCard.Visibility = Visibility.Collapsed;
            System.Windows.MessageBox.Show($"Error al analizar las carpetas:\n{ex.Message}", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
            ShowStep(1);
        }
        finally
        {
            PowerKeepAwakeService.AllowSleep();
        }
    }

    // ==================== PHONE STEP 1: PHONE DETECTION ====================

    private async Task PollPhoneAsync()
    {
        if (_isDetecting) return;
        if (_currentStep != 0 && !(_currentStep == 1 && _mode == WizardMode.Phone)) return;

        _isDetecting = true;
        try
        {
            var detected = await Task.Run(() => _detector.Detect());
            _currentPhone = detected;

            // Update Home screen live pill
            if (detected.Status == DeviceConnectionStatus.Ready)
            {
                HomePhoneDetectedPill.Visibility = Visibility.Visible;
                HomePhoneDetectedText.Text = $"✅ ¡{detected.DisplayName} detectado!";
            }
            else if (detected.Status == DeviceConnectionStatus.ChargingOnly ||
                     detected.Status == DeviceConnectionStatus.LockedOrNoStorage)
            {
                HomePhoneDetectedPill.Visibility = Visibility.Visible;
                HomePhoneDetectedText.Text = $"📱 {detected.DisplayName} conectado (pulsa para guía)";
            }
            else
            {
                HomePhoneDetectedPill.Visibility = Visibility.Collapsed;
            }

            if (_currentStep == 1 && _mode == WizardMode.Phone)
            {
                RenderPhoneState(detected);
            }
        }
        finally
        {
            _isDetecting = false;
        }
    }

    private void RenderPhoneState(DetectedPhoneInfo info)
    {
        StateDisconnectedCard.Visibility = Visibility.Collapsed;
        StateChargingOnlyCard.Visibility = Visibility.Collapsed;
        StateLockedCard.Visibility = Visibility.Collapsed;
        StateReadyCard.Visibility = Visibility.Collapsed;

        switch (info.Status)
        {
            case DeviceConnectionStatus.Disconnected:
                StateDisconnectedCard.Visibility = Visibility.Visible;
                break;

            case DeviceConnectionStatus.ChargingOnly:
            case DeviceConnectionStatus.LockedOrNoStorage:
                StateChargingOnlyCard.Visibility = Visibility.Visible;
                string phoneLabel = !string.IsNullOrWhiteSpace(info.DisplayName) ? info.DisplayName : $"móvil {info.Brand}";
                ChargingBrandTitle.Text = $"¡Ya vemos tu {phoneLabel}! Desbloquéalo y activa «Transferir archivos»";
                ChargingStepsText.Text = info.BrandHintSteps;
                bool wasAlreadyWaiting = _lastSpokenStatus == DeviceConnectionStatus.ChargingOnly ||
                                         _lastSpokenStatus == DeviceConnectionStatus.LockedOrNoStorage;
                if (!wasAlreadyWaiting)
                    _voice.Speak($"Ya vemos tu {phoneLabel}. {info.BrandHintSteps}");
                break;

            case DeviceConnectionStatus.Ready:
                StateReadyCard.Visibility = Visibility.Visible;
                ReadyPhoneName.Text = $"¡{info.DisplayName} conectado y listo!";
                ReadyStorageInfo.Text = string.IsNullOrEmpty(info.StorageSummaryText)
                    ? "Pulsa el botón verde para buscar tus fotos y vídeos."
                    : info.StorageSummaryText;
                if (_lastSpokenStatus != DeviceConnectionStatus.Ready)
                    _voice.Speak($"Móvil {info.DisplayName} conectado y listo. Pulsa el botón verde para buscar tus fotos.");
                break;
        }

        _lastSpokenStatus = info.Status;
    }

    private async void RecheckPhone_Click(object sender, RoutedEventArgs e)
    {
        await PollPhoneAsync();
    }

    // ==================== STEP 2: SCANNING & SELECTION ====================

    private async void StartScan_Click(object sender, RoutedEventArgs e)
    {
        ShowStep(2);
        ScanningCard.Visibility = Visibility.Visible;
        ScanResultsPanel.Visibility = Visibility.Collapsed;
        NoPhotosFoundCard.Visibility = Visibility.Collapsed;
        ScanStatusText.Text = "Revisando la cámara, WhatsApp y documentos...";
        ScanWarningText.Text = "Por favor, no desconectes el cable del móvil.";

        _scanCts?.Cancel();
        _thumbCts?.Cancel();
        _scanCts = new CancellationTokenSource();

        _voice.Speak("Buscando tus fotos y vídeos. Por favor, no desconectes el cable.");

        var progress = new Progress<string>(msg => ScanStatusText.Text = msg);

        PowerKeepAwakeService.PreventSleep();
        try
        {
            _scannedCategories = await _scanner.ScanAsync(
                _currentPhone.DeviceId,
                _testLimit,
                progress,
                _scanCts.Token);

            DisplayScanResults();

            if (_scannedCategories.Sum(c => c.TotalCount) > 0)
            {
                _thumbCts = new CancellationTokenSource();
                _ = _scanner.LoadPreviewThumbnailsAsync(_currentPhone.DeviceId, _scannedCategories, Dispatcher, _thumbCts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ScanningCard.Visibility = Visibility.Collapsed;
            System.Windows.MessageBox.Show(
                $"Hubo un problema al leer el móvil:\n{ex.Message}\n\nComprueba que el cable sigue bien conectado.",
                "Aviso",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            ShowStep(1);
        }
        finally
        {
            PowerKeepAwakeService.AllowSleep();
        }
    }

    private void DisplayScanResults()
    {
        ScanningCard.Visibility = Visibility.Collapsed;
        ScanResultsPanel.Visibility = Visibility.Visible;
        CategoriesItemsControl.ItemsSource = _scannedCategories;
        OpenDiagLogBtn.Visibility = (_mode == WizardMode.Phone && File.Exists(AndroidMediaScanner.LastDiagnosticLogPath))
            ? Visibility.Visible
            : Visibility.Collapsed;

        int totalFiles = _scannedCategories.Sum(c => c.TotalCount);
        ulong totalBytes = _scannedCategories.Aggregate(0UL, (acc, c) => acc + c.TotalBytes);

        if (totalFiles == 0)
        {
            NoPhotosFoundCard.Visibility = Visibility.Visible;
            ScanTotalHeadline.Text = "No hemos encontrado fotos ni documentos";
            ScanTotalSubtext.Text = _mode switch
            {
                WizardMode.PcFolders => "Comprueba que las carpetas añadidas contengan fotos, vídeos o documentos.",
                WizardMode.GooglePhotos => "Comprueba que los archivos .zip o carpetas añadidos sean una exportación de Google Fotos (Google Takeout).",
                _ => "Asegúrate de que el móvil esté desbloqueado y en modo Transferir archivos."
            };
            GoToStep3Btn.IsEnabled = false;
        }
        else
        {
            NoPhotosFoundCard.Visibility = Visibility.Collapsed;
            ScanTotalHeadline.Text = _mode switch
            {
                WizardMode.PcFolders => $"¡Hemos encontrado {totalFiles:N0} archivos en tus carpetas! ({DetectedPhoneInfo.FormatBytes(totalBytes)})",
                WizardMode.GooglePhotos => $"¡Hemos encontrado {totalFiles:N0} recuerdos en tu Google Takeout! ({DetectedPhoneInfo.FormatBytes(totalBytes)})",
                _ => $"¡Hemos encontrado {totalFiles:N0} archivos en tu móvil! ({DetectedPhoneInfo.FormatBytes(totalBytes)})"
            };

            if (_testLimit > 0)
            {
                int willCopy = _scannedCategories.Sum(c => c.ItemsToCopy.Count);
                ScanTotalSubtext.Text = $"Modo prueba activo: se copiarán como máximo los {_testLimit} últimos de cada categoría marcada ({willCopy} en total).";
            }
            else
            {
                ScanTotalSubtext.Text = "Marca las casillas de las fotos, vídeos o documentos que quieras guardar y ordenar:";
            }

            UpdateStep2ButtonState();
            _voice.Speak($"Hemos encontrado {totalFiles} archivos entre fotos, vídeos y documentos. Pulsa siguiente para elegir dónde guardarlos.");
        }
    }

    private void CategoryCheckbox_Changed(object sender, RoutedEventArgs e)
    {
        UpdateStep2ButtonState();
    }

    private void UpdateStep2ButtonState()
    {
        int selectedCopyCount = _scannedCategories.Where(c => c.IsSelected).Sum(c => c.ItemsToCopy.Count);
        GoToStep3Btn.IsEnabled = selectedCopyCount > 0;
        GoToStep3Btn.Content = selectedCopyCount > 0
            ? $"Siguiente: Guardar {selectedCopyCount:N0} archivos  →"
            : "Marca al menos una carpeta";
    }

    private void BackToStep1_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        _thumbCts?.Cancel();
        ShowStep(1);
    }

    private void OpenDiagnosticLog_Click(object sender, RoutedEventArgs e)
    {
        if (File.Exists(AndroidMediaScanner.LastDiagnosticLogPath))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = AndroidMediaScanner.LastDiagnosticLogPath,
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }

    // ==================== STEP 3: DESTINATION ====================

    private string GetDefaultFolderNameForCurrentMode()
    {
        if (!string.IsNullOrWhiteSpace(_customFolderName))
            return _customFolderName;

        return _mode switch
        {
            WizardMode.PcFolders => "Fotos Organizadas",
            WizardMode.GooglePhotos => "Copia - Google Fotos",
            _ => _currentPhone.GetSuggestedFolderName()
        };
    }

    private void GoToStep3_Click(object sender, RoutedEventArgs e)
    {
        _thumbCts?.Cancel();
        FolderNameEditPanel.Visibility = Visibility.Collapsed;

        string activeFolderName = GetDefaultFolderNameForCurrentMode();
        var options = _backupService.GetSuggestedDestinations(activeFolderName);
        DestinationsItemsControl.ItemsSource = options;

        if (!_userPickedCustomDestination && options.Count > 0)
            _selectedDestination = options[0].FullPath;

        RefreshDestinationDisplay();
        ShowStep(3);
        _voice.Speak($"Elige dónde quieres guardar los archivos ordenados. Ya hemos preparado la carpeta {activeFolderName}, puedes cambiarle el nombre si quieres o pulsar Guardar ahora.");
    }

    private void SelectSuggestedDestination_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string path)
        {
            _selectedDestination = path;
            _userPickedCustomDestination = true;
            FolderNameEditPanel.Visibility = Visibility.Collapsed;
            RefreshDestinationDisplay();
        }
    }

    private void EditFolderName_Click(object sender, RoutedEventArgs e)
    {
        string currentName = Path.GetFileName(_selectedDestination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(currentName))
            currentName = GetDefaultFolderNameForCurrentMode();

        FolderNameEditBox.Text = currentName;
        FolderNameEditPanel.Visibility = Visibility.Visible;
        FolderNameEditBox.Focus();
        FolderNameEditBox.SelectAll();
    }

    private void SaveFolderName_Click(object sender, RoutedEventArgs e)
    {
        ApplyEditedFolderName();
    }

    private void CancelFolderName_Click(object sender, RoutedEventArgs e)
    {
        FolderNameEditPanel.Visibility = Visibility.Collapsed;
    }

    private void FolderNameEditBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            ApplyEditedFolderName();
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.Escape)
        {
            FolderNameEditPanel.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    private void ApplyEditedFolderName()
    {
        string raw = FolderNameEditBox.Text.Trim();
        foreach (char c in Path.GetInvalidFileNameChars())
            raw = raw.Replace(c, ' ');
        while (raw.Contains("  "))
            raw = raw.Replace("  ", " ");
        raw = raw.Trim().TrimEnd('.');

        if (string.IsNullOrWhiteSpace(raw))
        {
            System.Windows.MessageBox.Show(
                "Por favor, escribe un nombre válido para la carpeta.",
                "Nombre de carpeta",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            FolderNameEditBox.Focus();
            return;
        }

        _customFolderName = raw;

        string trimmed = _selectedDestination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parentDir = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            parentDir = Path.GetPathRoot(_selectedDestination)
                        ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        }

        _selectedDestination = Path.Combine(parentDir, _customFolderName);
        _userPickedCustomDestination = true;
        FolderNameEditPanel.Visibility = Visibility.Collapsed;

        DestinationsItemsControl.ItemsSource = _backupService.GetSuggestedDestinations(_customFolderName);
        RefreshDestinationDisplay();
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Elige la carpeta donde guardar las fotos y documentos ordenados",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_selectedDestination)
                ? _selectedDestination
                : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            _selectedDestination = dialog.SelectedPath;
            _userPickedCustomDestination = true;
            FolderNameEditPanel.Visibility = Visibility.Collapsed;
            RefreshDestinationDisplay();
        }
    }

    private void RefreshDestinationDisplay()
    {
        SelectedFolderText.Text = _selectedDestination;

        ulong neededBytes = _scannedCategories
            .Where(c => c.IsSelected)
            .Aggregate(0UL, (acc, c) => acc + c.CopyBytes);

        ulong freeBytes = BackupService.GetFreeBytesForPath(_selectedDestination);
        int count = _scannedCategories.Where(c => c.IsSelected).Sum(c => c.ItemsToCopy.Count);

        if (freeBytes > 0)
        {
            if (freeBytes > neededBytes + 50UL * 1024 * 1024)
            {
                SelectedFolderSpaceText.Text = $"✅ Tienes espacio de sobra: {DetectedPhoneInfo.FormatBytes(freeBytes)} libres (necesitas {DetectedPhoneInfo.FormatBytes(neededBytes)})";
                SelectedFolderSpaceText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x65, 0x34));
                StartCopyBtn.IsEnabled = count > 0;
            }
            else
            {
                SelectedFolderSpaceText.Text = $"⚠️ Queda poco espacio libre ({DetectedPhoneInfo.FormatBytes(freeBytes)}). Elige otro disco o pendrive.";
                SelectedFolderSpaceText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDC, 0x26, 0x26));
                StartCopyBtn.IsEnabled = false;
            }
        }
        else
        {
            SelectedFolderSpaceText.Text = $"Se copiarán {count:N0} archivos ({DetectedPhoneInfo.FormatBytes(neededBytes)})";
            StartCopyBtn.IsEnabled = count > 0;
        }

        StartCopyBtn.Content = _testLimit > 0
            ? $"🧪 Guardar {count:N0} archivos (Prueba)  →"
            : _mode switch
            {
                WizardMode.PcFolders => $"🗂️ Organizar {count:N0} archivos ahora  →",
                WizardMode.GooglePhotos => $"☁️ Rescatar {count:N0} recuerdos ahora  →",
                _ => $"💾 Guardar {count:N0} fotos y vídeos ahora  →"
            };
    }

    private void BackToStep2_Click(object sender, RoutedEventArgs e)
    {
        ShowStep(2);
    }

    // ==================== STEP 4: COPYING / ORGANIZING ====================

    private async void StartCopy_Click(object sender, RoutedEventArgs e)
    {
        // Safety check in PC / Google Takeout folder mode: destination cannot be inside one of the source folders
        if (_mode == WizardMode.PcFolders || _mode == WizardMode.GooglePhotos)
        {
            var folderSources = _mode == WizardMode.PcFolders
                ? GetAllSelectedPcFolders().AsEnumerable()
                : _googleSources.Where(Directory.Exists);

            string destFull = Path.GetFullPath(_selectedDestination).TrimEnd('\\') + "\\";
            foreach (string src in folderSources)
            {
                string srcFull = Path.GetFullPath(src).TrimEnd('\\') + "\\";
                if (destFull.StartsWith(srcFull, StringComparison.OrdinalIgnoreCase))
                {
                    System.Windows.MessageBox.Show(
                        "La carpeta de destino no puede estar dentro de una de las carpetas que estás organizando.\n\nPor favor, elige otra carpeta de destino.",
                        "Elige otro destino",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }
            }
        }

        ShowStep(4);
        CopyProgressBar.Value = 0;
        CopyPercentText.Text = "0%";
        CopyStatusText.Text = _mode switch
        {
            WizardMode.PcFolders => "Iniciando organización y corrección de fechas...",
            WizardMode.GooglePhotos => "Extrayendo Google Takeout, restaurando fechas reales y limpiando duplicados...",
            _ => "Iniciando copia segura..."
        };
        CopyCategoryText.Text = string.Empty;
        CopyWarningText.Text = _mode switch
        {
            WizardMode.PcFolders => "✨ Organizando tus carpetas, corrigiendo fechas reales y limpiando duplicados...",
            WizardMode.GooglePhotos => "☁️ Rescatando tus recuerdos de Google Fotos, restaurando fechas reales y quitando duplicados...",
            _ => "⚠️  Por favor, NO desconectes el cable del móvil hasta que termine."
        };

        _copyCts?.Cancel();
        _copyCts = new CancellationTokenSource();

        _voice.Speak(_mode switch
        {
            WizardMode.PcFolders => "Estamos organizando tus carpetas y corrigiendo las fechas reales de tus fotos.",
            WizardMode.GooglePhotos => "Estamos rescatando tus fotos de Google Fotos, restaurando sus fechas reales y quitando duplicados.",
            _ => "Estamos guardando tus fotos en el ordenador. Por favor, no desconectes el cable hasta que termine."
        });

        var progress = new Progress<BackupProgress>(p =>
        {
            CopyProgressBar.Value = p.Percentage;
            CopyPercentText.Text = $"{(int)Math.Round(p.Percentage)}%";
            CopyStatusText.Text = p.StatusMessage;
            CopyCategoryText.Text = string.IsNullOrEmpty(p.CurrentCategoryTitle) ? "" : $"Categoría: {p.CurrentCategoryTitle}";
        });

        var backupOptions = ReadCurrentBackupOptions();

        // Persist session before starting copy so even a power loss / crash can resume cleanly
        _isCopying = true;
        _activeSession ??= new SavedSessionState();
        _activeSession.WasInterruptedDuringCopy = true;
        PersistCurrentSession();

        int verifiedSinceLastSave = 0;
        Action<string, ulong, string> onFileVerified = (localPath, sizeBytes, fileName) =>
        {
            if (_activeSession == null) return;
            _activeSession.LastVerifiedFilePath = localPath;
            _activeSession.LastVerifiedFileSize = sizeBytes;
            _activeSession.LastVerifiedFileName = fileName;

            verifiedSinceLastSave++;
            if (verifiedSinceLastSave % 10 == 0)
                _checkpoint.SaveSession(_activeSession);
        };

        PowerKeepAwakeService.PreventSleep();
        try
        {
            _lastBackupResult = _mode switch
            {
                WizardMode.PcFolders => await _backupService.OrganizeLocalFoldersAsync(
                    _scannedCategories,
                    _selectedDestination,
                    backupOptions,
                    progress,
                    _copyCts.Token,
                    onFileVerified),
                WizardMode.GooglePhotos => await _backupService.ExtractAndOrganizeTakeoutAsync(
                    _scannedCategories,
                    _selectedDestination,
                    backupOptions,
                    progress,
                    _copyCts.Token,
                    onFileVerified),
                _ => await _backupService.CopySelectedAsync(
                    _currentPhone.DeviceId,
                    _scannedCategories,
                    _selectedDestination,
                    backupOptions,
                    progress,
                    _copyCts.Token,
                    onFileVerified)
            };

            _isCopying = false;
            if (_activeSession != null)
            {
                _activeSession.WasInterruptedDuringCopy = _lastBackupResult.WasCancelled;
                if (_lastBackupResult.WasCancelled)
                    PersistCurrentSession();
            }

            ShowFinishScreen(_lastBackupResult);
        }
        catch (Exception ex)
        {
            _isCopying = false;
            PersistCurrentSession();
            System.Windows.MessageBox.Show(
                $"Se interrumpió el proceso (tu progreso ha quedado guardado para continuar):\n{ex.Message}",
                "Aviso",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            ShowStep(3);
        }
        finally
        {
            PowerKeepAwakeService.AllowSleep();
        }
    }

    private void CancelCopy_Click(object sender, RoutedEventArgs e)
    {
        _copyCts?.Cancel();
        CopyStatusText.Text = "Deteniendo de forma segura...";
    }

    // ==================== STEP 5: FINISH & SAFE DELETE ====================

    private void ShowFinishScreen(BackupResult result)
    {
        ShowStep(5);
        DeleteStatusText.Visibility = Visibility.Collapsed;
        DeleteFromPhoneBtn.IsEnabled = true;

        int totalSafe = result.VerifiedItems.Count;

        if (result.WasCancelled)
        {
            FinishHeadlineText.Text = "⏸️ Proceso pausado y guardado";
        }
        else if (totalSafe > 0)
        {
            FinishHeadlineText.Text = _mode switch
            {
                WizardMode.PcFolders => "¡Tus carpetas y discos ya están perfectamente organizados!",
                WizardMode.GooglePhotos => "¡Tus fotos de Google Fotos ya están a salvo en el PC!",
                _ => "¡Tus fotos ya están a salvo en el ordenador!"
            };
        }
        else
        {
            FinishHeadlineText.Text = "No se copió ningún archivo nuevo";
        }

        // Handle checkpoint state and All-in-One mission progression
        AllInOneNextMissionCard.Visibility = Visibility.Collapsed;
        if (_isAllInOne && _activeSession != null)
        {
            _activeSession.TotalCopiedAcrossMissions += result.CopiedCount;
            _activeSession.TotalDuplicatesSkippedAcrossMissions += result.SkippedDuplicatesCount;
            _activeSession.TotalMemesSeparatedAcrossMissions += result.SeparatedMemesCount;
            _activeSession.TotalBytesAcrossMissions += result.CopiedBytes;

            if (!result.WasCancelled)
            {
                if (_allInOneMission == 1)
                {
                    _activeSession.PhoneMission = MissionStatus.Completed;
                    _activeSession.ActiveMission = 2;
                    PersistCurrentSession();
                    AllInOneNextMissionCard.Visibility = Visibility.Visible;
                    AllInOneNextTitleText.Text = "✅ ¡Misión 1 (Móvil Android) completada!";
                    AllInOneNextSubtitleText.Text = "Ahora podemos pasar a la Misión 2: Rescatar Google Fotos (15 GB), o puedes pausar y seguir mañana.";
                    AllInOneNextMissionBtn.Content = "➡️ Continuar a Misión 2: Google Fotos";
                }
                else if (_allInOneMission == 2)
                {
                    _activeSession.GoogleMission = MissionStatus.Completed;
                    _activeSession.ActiveMission = 3;
                    PersistCurrentSession();
                    AllInOneNextMissionCard.Visibility = Visibility.Visible;
                    AllInOneNextTitleText.Text = "✅ ¡Misión 2 (Google Fotos) completada!";
                    AllInOneNextSubtitleText.Text = "Solo queda la Misión 3: buscar fotos viejas en tu PC y discos externos para unirlas sin duplicados.";
                    AllInOneNextMissionBtn.Content = "➡️ Continuar a Misión 3: PC y Discos";
                }
                else if (_allInOneMission == 3)
                {
                    _activeSession.PcMission = MissionStatus.Completed;
                    ShowAllInOneGrandFinale();
                    return;
                }
            }
        }
        else if (!result.WasCancelled)
        {
            // Standalone mode completed cleanly -> clear checkpoint
            _checkpoint.ClearSession();
        }

        var lines = new List<string>();
        if (result.CopiedCount > 0)
            lines.Add($"• {result.CopiedCount:N0} archivos nuevos guardados con su fecha real ({DetectedPhoneInfo.FormatBytes(result.CopiedBytes)}).");
        if (result.SkippedAlreadySavedCount > 0)
            lines.Add($"• {result.SkippedAlreadySavedCount:N0} ya estaban guardados de antes (no se duplicaron).");
        if (result.SkippedDuplicatesCount > 0)
            lines.Add($"• 👯 {result.SkippedDuplicatesCount:N0} fotos/archivos repetidos evitados automáticamente.");
        if (result.SkippedGifsStickersCount > 0)
            lines.Add($"• 🚫 {result.SkippedGifsStickersCount:N0} GIFs/stickers de WhatsApp ignorados.");
        if (result.SeparatedMemesCount > 0)
            lines.Add($"• 🧹 {result.SeparatedMemesCount:N0} posibles memes apartados en «{BackupService.MemesReviewFolderName}».");
        if (result.FailedCount > 0)
            lines.Add($"• {result.FailedCount:N0} archivos no se pudieron copiar.");
        lines.Add($"Carpeta: {result.DestinationRoot}");

        FinishSummaryText.Text = string.Join("\n", lines);

        OpenMemesFolderBtn.Visibility = result.SeparatedMemesCount > 0 && Directory.Exists(result.MemesReviewFolder)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_mode == WizardMode.PcFolders)
        {
            SafeDeleteCard.Visibility = Visibility.Collapsed;
            GoogleCloudCleanupCard.Visibility = Visibility.Collapsed;
            PcOriginalsSafeCard.Visibility = Visibility.Visible;
        }
        else if (_mode == WizardMode.GooglePhotos)
        {
            SafeDeleteCard.Visibility = Visibility.Collapsed;
            PcOriginalsSafeCard.Visibility = Visibility.Collapsed;
            GoogleCloudCleanupCard.Visibility = Visibility.Visible;
        }
        else if (totalSafe > 0)
        {
            PcOriginalsSafeCard.Visibility = Visibility.Collapsed;
            GoogleCloudCleanupCard.Visibility = Visibility.Collapsed;
            SafeDeleteCard.Visibility = Visibility.Visible;
            string testNote = _testLimit > 0
                ? $" (En modo prueba, solo se borrarían estas {totalSafe} fotos ya comprobadas, nunca el resto de tu móvil)."
                : "";
            SafeDeleteInfoText.Text =
                $"Hemos comprobado una a una que estas {totalSafe:N0} fotos/vídeos están bien guardados en tu ordenador.{testNote} Si quieres liberar espacio en tu móvil, pulsa el botón de abajo:";
            DeleteFromPhoneBtn.Content = $"🗑️ Borrar del móvil estas {totalSafe:N0} fotos ya guardadas";
        }
        else
        {
            PcOriginalsSafeCard.Visibility = Visibility.Collapsed;
            GoogleCloudCleanupCard.Visibility = Visibility.Collapsed;
            SafeDeleteCard.Visibility = Visibility.Collapsed;
        }

        _voice.Speak(_mode == WizardMode.GooglePhotos
            ? $"¡Listo! Tus {totalSafe} recuerdos de Google Fotos ya están guardados y ordenados en tu ordenador. Ahora sigue los tres pasos de abajo para desactivar la copia en el móvil y liberar los 15 gigas de Google."
            : $"¡Listo! Tus {totalSafe} archivos ya están guardados y ordenados en tu ordenador.");
    }

    private void OpenGooglePhotosWeb_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl("https://photos.google.com/");
    }

    private void OpenGooglePhotosTrash_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl("https://photos.google.com/trash");
    }

    private void OpenGoogleOneStorage_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl("https://one.google.com/storage/management");
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OpenDestinationFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastBackupResult != null && Directory.Exists(_lastBackupResult.DestinationRoot))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _lastBackupResult.DestinationRoot,
                UseShellExecute = true
            });
        }
    }

    private void OpenMemesFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastBackupResult != null && Directory.Exists(_lastBackupResult.MemesReviewFolder))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _lastBackupResult.MemesReviewFolder,
                UseShellExecute = true
            });
        }
    }

    private async void DeleteVerifiedFromPhone_Click(object sender, RoutedEventArgs e)
    {
        if (_lastBackupResult == null || _lastBackupResult.VerifiedItems.Count == 0)
            return;

        int count = _lastBackupResult.VerifiedItems.Count;
        var confirm = System.Windows.MessageBox.Show(
            $"¿Seguro que quieres borrar del móvil las {count:N0} fotos/vídeos que acabamos de guardar?\n\n" +
            $"✅ Tus copias en el ordenador ({_lastBackupResult.DestinationRoot}) permanecerán intactas.\n" +
            $"⚠️ Solo se borrarán del móvil para liberar espacio.",
            "Confirmar limpieza de espacio",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        DeleteFromPhoneBtn.IsEnabled = false;
        DeleteStatusText.Visibility = Visibility.Visible;
        DeleteStatusText.Text = "Liberando espacio en tu móvil...";

        var progress = new Progress<BackupProgress>(p => DeleteStatusText.Text = p.StatusMessage);

        PowerKeepAwakeService.PreventSleep();
        int deleted, failed;
        try
        {
            (deleted, failed) = await _backupService.DeleteVerifiedFromPhoneAsync(
                _currentPhone.DeviceId,
                _lastBackupResult.VerifiedItems,
                progress,
                CancellationToken.None);
        }
        finally
        {
            PowerKeepAwakeService.AllowSleep();
        }

        DeleteStatusText.Text = failed == 0
            ? $"✅ ¡Listo! Se han borrado {deleted:N0} archivos del móvil para liberar espacio. Tus copias siguen a salvo en el ordenador."
            : $"✅ Se han borrado {deleted:N0} archivos del móvil ({failed} no se pudieron borrar).";

        _voice.Speak($"Listo. Se han borrado {deleted} archivos del móvil para liberar espacio.");
    }

    private async void RestartWizard_Click(object sender, RoutedEventArgs e)
    {
        _isAllInOne = false;
        _lastSpokenStatus = DeviceConnectionStatus.Disconnected;
        _userPickedCustomDestination = false;
        _customFolderName = string.Empty;
        ShowStep(0);
        await PollPhoneAsync();
    }

    // ==================== OTA UPDATES (GITHUB RELEASES) ====================

    private async Task CheckOtaAsync(bool showUpToDateMessage)
    {
        var release = await _otaService.CheckLatestReleaseAsync(App.AppVersion);
        if (release != null && release.IsNewer)
        {
            _availableUpdate = release;
            string sizeText = release.SizeBytes > 0 ? $" ({DetectedPhoneInfo.FormatBytes((ulong)release.SizeBytes)})" : "";
            OtaBannerTitle.Text = $"🚀 Nueva versión disponible: {release.TagName}{sizeText}";
            OtaBannerNotes.Text = release.ReleaseNotes.Replace("\r", " ").Replace("\n", " ").Trim();
            OtaUpdateBanner.Visibility = Visibility.Visible;

            // Automatic popup asking the user if they want to install the new version right away
            var ask = System.Windows.MessageBox.Show(
                $"🚀 ¡Hay una nueva versión disponible de B&P ({release.TagName}{sizeText})!\n\n" +
                $"{release.ReleaseNotes}\n\n" +
                $"¿Quieres descargar e instalar la actualización ahora?",
                "Nueva actualización disponible",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (ask == MessageBoxResult.Yes)
            {
                await StartOtaDownloadAsync();
            }
        }
        else if (showUpToDateMessage)
        {
            System.Windows.MessageBox.Show(
                release == null
                    ? $"No se pudo conectar con GitHub para comprobar actualizaciones.\nVersión actual: v{App.AppVersion}"
                    : $"✅ Ya tienes la última versión instalada (v{App.AppVersion}).",
                "Actualizaciones B&P (OTA)",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private async void CheckOtaManual_Click(object sender, RoutedEventArgs e)
    {
        CheckOtaBtn.IsEnabled = false;
        try
        {
            await CheckOtaAsync(showUpToDateMessage: true);
        }
        finally
        {
            CheckOtaBtn.IsEnabled = true;
        }
    }

    private async void DownloadOtaUpdate_Click(object sender, RoutedEventArgs e)
    {
        await StartOtaDownloadAsync();
    }

    private async Task StartOtaDownloadAsync()
    {
        if (_availableUpdate == null || _isDownloadingOta)
            return;

        _isDownloadingOta = true;
        OtaDownloadBtn.IsEnabled = false;
        OtaDownloadBtn.Content = "Descargando...";
        OtaProgressBar.Visibility = Visibility.Visible;
        OtaProgressBar.Value = 0;

        var progress = new Progress<double>(pct =>
        {
            OtaProgressBar.Value = pct;
            OtaDownloadBtn.Content = $"Descargando {(int)Math.Round(pct)}%...";
        });

        try
        {
            string? tempExe = await _otaService.DownloadUpdateExeAsync(_availableUpdate.DownloadUrl, progress, CancellationToken.None);
            if (!string.IsNullOrEmpty(tempExe))
            {
                OtaBannerTitle.Text = "✅ Descarga completada. Reiniciando para actualizar...";
                if (OtaUpdateService.ApplyUpdateAndRestart(tempExe))
                {
                    System.Windows.Application.Current.Shutdown();
                    return;
                }
            }

            System.Windows.MessageBox.Show(
                "No se pudo completar la actualización automática. Puedes descargar la nueva versión directamente desde GitHub.",
                "Error de actualización",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            _isDownloadingOta = false;
            OtaDownloadBtn.IsEnabled = true;
            OtaDownloadBtn.Content = "⬇️ Actualizar ahora";
            OtaProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void DismissOtaBanner_Click(object sender, RoutedEventArgs e)
    {
        OtaUpdateBanner.Visibility = Visibility.Collapsed;
    }

    // ==================== ACCESSIBILITY & FOOTER LINKS ====================

    private void VoiceToggle_Changed(object sender, RoutedEventArgs e)
    {
        _voice.IsEnabled = VoiceToggle.IsChecked == true;
        if (_voice.IsEnabled)
            _voice.Speak("Guía por voz activada. Te iré leyendo cada paso.");
        else
            _voice.Stop();
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = e.Uri.AbsoluteUri,
                UseShellExecute = true
            });
            e.Handled = true;
        }
        catch { }
    }
}
