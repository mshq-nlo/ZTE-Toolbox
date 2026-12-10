using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using ZteToolbox.Models;
using ZteToolbox.Services;
using ZteToolbox.Views;

namespace ZteToolbox.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly AppServices _s;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private DeviceSnapshot _device = DeviceSnapshot.Empty;
    private ToolboxModel? _selectedModel;
    private PortInfo? _selectedPort;
    private string _selectedMemory = EdlStorage.Auto;
    private string _searchText = "";
    private string _statusText = "";
    private string _operationTitle = "";
    private bool _isBusy;
    private bool _progressIndeterminate;
    private double _progressPercent;
    private CancellationTokenSource? _operationCts;
    private readonly CancellationTokenSource _recoveryCts = new();
    private readonly EdlConfirmationCache _edlConfirmations = new();
    private EdlTargetConfirmation? _lastConfirmedEdlTarget;
    private string _selectedLanguage = "zh-CN";
    private string _slot = "";
    private string _targetSlot = "a";
    private string _bootImagePath = "";
    private string _magiskApkPath = "";
    private string _patchedBootPath = "";
    private string _flashSource = "";
    private PartitionLocation? _selectedPartition;
    private bool _includeUserData;
    private string _partitionStatus = "";
    private string _manualPartitionName = "";
    private string _manualPartitionImage = "";
    private PartitionImageAnalysis? _partitionAnalysis;
    private string? _partitionMapFingerprint;
    private string? _analysisGptFingerprint;
    private CancellationTokenSource? _autoAnalysisCts;
    private bool _isAnalyzingImage;
    private string _lastAutoProduct = "";
    private string _driverServiceState = "unknown";
    private bool _testSigningEnabled;
    private SecureBootState _secureBootState = SecureBootState.Unknown;
    private bool _showLogPanel = true;
    private string _selectedTheme = ThemeService.Auto;
    private VariantOption? _selectedVariantOption;
    private string _currentVariantText = "—";

    public MainViewModel(AppServices services)
    {
        _s = services;
        CancelCommand = new RelayCommand(CancelOperation, () => IsBusy);
        RefreshCommand = new RelayCommand(() => _ = RefreshDeviceAsync(showStatus: true));
        ApplyVariantCommand = new RelayCommand(() => _ = ApplyVariantFlagAsync(), () => CanApplyVariant && IsIdle);
        SelectedLanguage = services.Settings.Current.Language;
        _flashSource = services.Settings.Current.LastFlashFolder ?? "";
        _bootImagePath = services.Settings.Current.LastImageFolder ?? "";
        _magiskApkPath = string.IsNullOrWhiteSpace(services.Settings.Current.MagiskApk)
            ? services.Paths.MagiskApk
            : services.Settings.Current.MagiskApk!;
        _includeUserData = false;
        _showLogPanel = services.Settings.Current.ShowLogPanel;
        _selectedTheme = ThemeService.Normalize(services.Settings.Current.Theme);

        foreach (var model in services.Models.Models.OrderBy(m => m.EnglishName).ThenBy(m => m.Product))
            Models.Add(model);

        foreach (var language in LocalizationService.Languages)
            Languages.Add(language);

        BuildThemeOptions();

        SelectedModel = services.Models.Find(services.Settings.Current.SelectedProduct);
        if (SelectedModel is null && Models.Count > 0)
            SelectedModel = Models.FirstOrDefault();

        _ = RefreshDeviceAsync();
        _ = RefreshDriverStatusAsync();
    }

    public AppServices Services => _s;
    public ObservableCollection<ToolboxModel> Models { get; } = [];
    public ObservableCollection<PortInfo> Ports { get; } = [];
    public ObservableCollection<string> MemoryOptions { get; } = [EdlStorage.Auto, EdlStorage.Ufs, EdlStorage.Emmc, EdlStorage.Spinor];
    public ObservableCollection<LanguageOption> Languages { get; } = [];
    public ObservableCollection<ThemeOption> Themes { get; } = [];
    public ObservableCollection<PartitionLocation> Partitions { get; } = [];
    public ObservableCollection<LogEntry> Logs => _s.Log.Entries;
    public string LogFolder => _s.Log.LogDirectory;
    public string ApplicationVersion => "2.0.4";

    public DeviceSnapshot Device
    {
        get => _device;
        private set
        {
            _device = value;
            OnPropertyChanged();
            NotifyDeviceDerived();
        }
    }

    public ToolboxModel? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (!SetProperty(ref _selectedModel, value)) return;
            if (value is not null)
            {
                _s.Settings.Current.SelectedProduct = value.Product;
                if (!string.IsNullOrWhiteSpace(value.StorageType))
                    SelectedMemory = value.StorageType;
            }
            _s.Settings.Save();
            OnPropertyChanged(nameof(HasModel));
            OnPropertyChanged(nameof(ModelTitle));
            OnPropertyChanged(nameof(ModelSchemeText));
            OnPropertyChanged(nameof(ModelLayoutText));
            OnPropertyChanged(nameof(ModelCpuText));
            OnPropertyChanged(nameof(ModelBootPartitionText));
            OnPropertyChanged(nameof(ModelUnlockSupportText));
            OnPropertyChanged(nameof(CanUnlock));
            OnPropertyChanged(nameof(HasFlashSource));
            OnPropertyChanged(nameof(MismatchWarning));
            ReloadVariantOptions();
            OnPropertyChanged(nameof(HasVariantSupport));
            OnPropertyChanged(nameof(CanApplyVariant));
        }
    }

    public ObservableCollection<VariantOption> VariantOptions { get; } = [];

    public VariantOption? SelectedVariantOption
    {
        get => _selectedVariantOption;
        set
        {
            if (!SetProperty(ref _selectedVariantOption, value)) return;
            OnPropertyChanged(nameof(CanApplyVariant));
            OnPropertyChanged(nameof(VariantDetailText));
            ApplyVariantCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasVariantSupport => _s.VariantFlags.Supports(SelectedModel);

    public bool CanApplyVariant => HasVariantSupport && SelectedVariantOption is not null;

    public string VariantSupportText => SelectedModel is null
        ? L("variant.selectModel", "Select the phone model first.")
        : HasVariantSupport
            ? _s.Localization.Format("variant.supported", "{0} variant(s) are available for this model.", VariantOptions.Count)
            : L("variant.unsupported", "This model has no variant table in the payload (res\\<product>\\variantflag.csv).");

    public string CurrentVariantText
    {
        get => _currentVariantText;
        private set => SetProperty(ref _currentVariantText, value);
    }

    public string VariantDetailText
    {
        get
        {
            if (SelectedVariantOption is null) return "";
            var note = SelectedVariantOption.Note;
            return string.IsNullOrWhiteSpace(note) ? SelectedVariantOption.Hex : SelectedVariantOption.Hex + "  ·  " + note;
        }
    }

    private void ReloadVariantOptions()
    {
        VariantOptions.Clear();
        SelectedVariantOption = null;

        var entries = _s.VariantFlags.Load(SelectedModel);
        foreach (var entry in entries)
        {
            var display = L("variant.flag." + entry.Code, entry.RawName);
            var note = entry.HasDuplicateHex
                ? L("variant.duplicateHex", "same value as another variant in this table")
                : "";
            VariantOptions.Add(new VariantOption(entry, display, note));
        }

        SelectedVariantOption = VariantOptions.FirstOrDefault();
        OnPropertyChanged(nameof(VariantSupportText));
    }

    public PortInfo? SelectedPort
    {
        get => _selectedPort;
        set
        {
            if (!SetProperty(ref _selectedPort, value)) return;
            if (value is { IsEdl: true })
            {
                _s.Settings.Current.LastEdlPort = value.Number;
                _s.Settings.Save();
            }
            OnPropertyChanged(nameof(PortText));
        }
    }

    public string SelectedMemory
    {
        get => _selectedMemory;
        set
        {
            if (!SetProperty(ref _selectedMemory, value)) return;
            OnPropertyChanged(nameof(StorageChoiceText));
        }
    }

    public string SearchText
    {
        get => _searchText;
        set => SetProperty(ref _searchText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string OperationTitle
    {
        get => _operationTitle;
        private set => SetProperty(ref _operationTitle, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            CancelCommand.RaiseCanExecuteChanged();
            ApplyVariantCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsIdle => !IsBusy;

    public bool ProgressIndeterminate
    {
        get => _progressIndeterminate;
        private set => SetProperty(ref _progressIndeterminate, value);
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public string SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !SetProperty(ref _selectedLanguage, value)) return;
            _s.Settings.Current.Language = value;
            _s.Settings.Save();
            _s.Localization.Apply(value);
            OnPropertyChanged(nameof(LanguageDisplay));
            LanguageChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string LanguageDisplay => _s.Localization.LanguageName(SelectedLanguage);

    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            var normalized = ThemeService.Normalize(value);
            if (!SetProperty(ref _selectedTheme, normalized)) return;
            _s.Settings.Current.Theme = normalized;
            _s.Settings.Save();
            _s.Theme.SetMode(normalized);
        }
    }

    public string Slot
    {
        get => _slot;
        private set
        {
            if (!SetProperty(ref _slot, value)) return;
            OnPropertyChanged(nameof(DeviceSlotText));
        }
    }

    public string TargetSlot
    {
        get => _targetSlot;
        set => SetProperty(ref _targetSlot, value);
    }

    public string BootImagePath
    {
        get => _bootImagePath;
        set
        {
            if (!SetProperty(ref _bootImagePath, value)) return;
            OnPropertyChanged(nameof(HasBootImage));
        }
    }

    public string MagiskApkPath
    {
        get => _magiskApkPath;
        set => SetProperty(ref _magiskApkPath, value);
    }

    public string PatchedBootPath
    {
        get => _patchedBootPath;
        private set
        {
            if (!SetProperty(ref _patchedBootPath, value)) return;
            OnPropertyChanged(nameof(HasPatchedBoot));
        }
    }

    public string FlashSource
    {
        get => _flashSource;
        set
        {
            if (!SetProperty(ref _flashSource, value)) return;
            _s.Settings.Current.LastFlashFolder = value;
            _s.Settings.Save();
            OnPropertyChanged(nameof(HasFlashSource));
            OnPropertyChanged(nameof(FlashSourceName));
        }
    }

    public PartitionLocation? SelectedPartition
    {
        get => _selectedPartition;
        set
        {
            if (!SetProperty(ref _selectedPartition, value)) return;
            OnPropertyChanged(nameof(HasSelectedPartition));
            OnPropertyChanged(nameof(SelectedPartitionText));
        }
    }

    public string ManualPartitionName
    {
        get => _manualPartitionName;
        set => SetProperty(ref _manualPartitionName, value);
    }

    public string ManualPartitionImage
    {
        get => _manualPartitionImage;
        set
        {
            if (!SetProperty(ref _manualPartitionImage, value)) return;
            PartitionAnalysis = null;
            _analysisGptFingerprint = null;
            ScheduleAutoAnalysis();
        }
    }

    public PartitionImageAnalysis? PartitionAnalysis
    {
        get => _partitionAnalysis;
        private set
        {
            if (!SetProperty(ref _partitionAnalysis, value)) return;
            OnPropertyChanged(nameof(HasPartitionAnalysis));
            OnPropertyChanged(nameof(PartitionAnalysisSummary));
            OnPropertyChanged(nameof(PartitionCandidates));
            OnPropertyChanged(nameof(PartitionAnalysisWarnings));
        }
    }

    public bool HasPartitionAnalysis => PartitionAnalysis is not null;

    public IReadOnlyList<PartitionCandidateDisplay> PartitionCandidates =>
        PartitionAnalysis?.Candidates
            .Select(candidate => new PartitionCandidateDisplay(
                candidate.Label,
                candidate.Lun,
                candidate.SizeText,
                AnalysisConfidenceLabel(candidate.Confidence),
                candidate.ReasonCodes.Count > 0
                    ? string.Join("; ", candidate.ReasonCodes.Select(AnalysisReasonLabel))
                    : candidate.ReasonsText))
            .ToList() ?? [];

    public IReadOnlyList<string> PartitionAnalysisWarnings =>
        PartitionAnalysis?.WarningCodes.Select(AnalysisWarningLabel).ToList() ?? [];
    public bool IsAnalyzingImage
    {
        get => _isAnalyzingImage;
        private set => SetProperty(ref _isAnalyzingImage, value);
    }

    public string PartitionAnalysisSummary
    {
        get
        {
            var analysis = PartitionAnalysis;
            if (analysis is null) return "";
            var expanded = PartitionCandidate.FormatSize(analysis.ExpandedSizeBytes);
            var original = PartitionCandidate.FormatSize(analysis.OriginalSizeBytes);
            var sparse = analysis.IsSparse
                ? _s.Localization.Format("analysis.sparseStatus",
                    "Sparse: {0}. Checksum: {1}.",
                    analysis.SparseValid ? L("analysis.valid", "valid") : L("analysis.invalid", "invalid"),
                    AnalysisChecksumLabel(analysis.SparseChecksumStatus))
                : L("analysis.rawImage", "Raw image");
            var header = analysis.BootHeaderVersion is { } version
                ? _s.Localization.Format("analysis.bootHeader", "Boot header version: {0}.", version)
                : "";
            return _s.Localization.Format("analysis.summary",
                "Detected: {0}. Original: {1}. Expanded: {2}. {3} {4} Candidates: {5}.",
                AnalysisKindLabel(analysis.Kind), original, expanded, sparse, header,
                analysis.Candidates.Count);
        }
    }

    private string AnalysisKindLabel(PartitionImageKind kind) => kind switch
    {
        PartitionImageKind.AndroidBoot => L("analysis.kind.androidBoot", "Android boot"),
        PartitionImageKind.VendorBoot => L("analysis.kind.vendorBoot", "Android vendor_boot"),
        PartitionImageKind.Vbmeta => L("analysis.kind.vbmeta", "AVB vbmeta"),
        PartitionImageKind.Sparse => L("analysis.kind.sparse", "Android sparse"),
        PartitionImageKind.Ext4 => L("analysis.kind.ext4", "ext4 filesystem"),
        PartitionImageKind.F2fs => L("analysis.kind.f2fs", "F2FS filesystem"),
        PartitionImageKind.Erofs => L("analysis.kind.erofs", "EROFS filesystem"),
        PartitionImageKind.SuperContainer => L("analysis.kind.super", "dynamic super container"),
        PartitionImageKind.PayloadPackage => L("analysis.kind.payload", "payload.bin package"),
        PartitionImageKind.Archive => L("analysis.kind.archive", "firmware archive"),
        _ => L("analysis.kind.unknown", "unknown")
    };

    private string AnalysisConfidenceLabel(CandidateConfidence confidence) => confidence switch
    {
        CandidateConfidence.High => L("analysis.confidence.high", "High"),
        CandidateConfidence.Medium => L("analysis.confidence.medium", "Medium"),
        _ => L("analysis.confidence.low", "Low")
    };

    private string AnalysisChecksumLabel(string status) => status switch
    {
        "header-checksum-verified" => L("analysis.checksum.headerVerified",
            "header checksum verified"),
        "header-checksum-unverified" => L("analysis.checksum.headerUnverified",
            "header checksum mismatch"),
        "crc32-chunks-verified" => L("analysis.checksum.crc32Chunks",
            "CRC32 chunks verified"),
        _ => L("analysis.checksum.notProvided", "content checksum not provided")
    };

    private string AnalysisReasonLabel(string code) =>
        L("analysis.reason." + code, code);

    private string AnalysisWarningLabel(string code) =>
        L("analysis.warn." + code, code);

    public bool IncludeUserData
    {
        get => _includeUserData;
        set => SetProperty(ref _includeUserData, value);
    }

    public string PartitionStatus
    {
        get => _partitionStatus;
        private set => SetProperty(ref _partitionStatus, value);
    }

    public bool ShowLogPanel
    {
        get => _showLogPanel;
        set
        {
            if (!SetProperty(ref _showLogPanel, value)) return;
            _s.Settings.Current.ShowLogPanel = value;
            _s.Settings.Save();
        }
    }

    public string BackupFolder
    {
        get => _s.Settings.Current.BackupFolder;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            _s.Settings.Current.BackupFolder = value;
            _s.Paths.BackupRoot = value;
            _s.Settings.Save();
            OnPropertyChanged();
        }
    }

    public bool TestSigningEnabled
    {
        get => _testSigningEnabled;
        private set
        {
            if (!SetProperty(ref _testSigningEnabled, value)) return;
            OnPropertyChanged(nameof(TestSigningStatusText));
        }
    }

    public SecureBootState SecureBootState
    {
        get => _secureBootState;
        private set
        {
            if (!SetProperty(ref _secureBootState, value)) return;
            OnPropertyChanged(nameof(SecureBootEnabled));
            OnPropertyChanged(nameof(SecureBootStatusText));
        }
    }

    public bool SecureBootEnabled => SecureBootState == SecureBootState.Enabled;

    public string DriverServiceState
    {
        get => _driverServiceState;
        private set
        {
            if (!SetProperty(ref _driverServiceState, value)) return;
            OnPropertyChanged(nameof(DriverStatusText));
        }
    }

    public string TestSigningStatusText => TestSigningEnabled
        ? L("common.enabled", "Enabled")
        : L("common.disabled", "Disabled");

    public string SecureBootStatusText => SecureBootState switch
    {
        SecureBootState.Enabled => L("common.enabled", "Enabled"),
        SecureBootState.Disabled => L("common.disabled", "Disabled"),
        _ => L("common.unknown", "Unknown")
    };

    public string DriverStatusText => DriverServiceState switch
    {
        "running" => L("driver.stateRunning", "Running"),
        "installed" => L("driver.stateInstalled", "Installed"),
        "not-installed" => L("driver.stateMissing", "Not installed"),
        _ => L("common.unknown", "Unknown")
    };

    public string DeviceStatusText
    {
        get
        {
            if (!Device.IsConnected) return L("device.notConnected", "No device connected");
            var model = !string.IsNullOrWhiteSpace(Device.DisplayModel) && Device.DisplayModel != "—"
                ? " · " + Device.DisplayModel
                : "";
            return ModeLocalized(Device.Mode) + model;
        }
    }

    public string DeviceProductText
    {
        get
        {
            var model = _s.Models.Find(Device.Product) ?? _s.Models.Find(Device.FastbootProduct);
            return model?.ShortName ?? Device.DisplayModel;
        }
    }

    public string DeviceSerialText => string.IsNullOrWhiteSpace(Device.Serial) ? "—" : Device.Serial;
    public string DeviceAndroidText => string.IsNullOrWhiteSpace(Device.AndroidVersion) ? "—" : Device.AndroidVersion;
    public string DeviceSlotText => !string.IsNullOrWhiteSpace(Device.Slot) ? Device.Slot
        : !string.IsNullOrWhiteSpace(Device.FastbootSlot) ? Device.FastbootSlot
        : string.IsNullOrWhiteSpace(Slot) ? "—" : Slot;

    public string DeviceBootloaderText => Device.BootloaderState.ToLowerInvariant() switch
    {
        "unlocked" => L("device.unlocked", "Unlocked"),
        "locked" => L("device.locked", "Locked"),
        "orange" => L("device.unlocked", "Unlocked"),
        "green" or "yellow" => L("device.locked", "Locked"),
        "" => "—",
        var state => state
    };

    public string DeviceBootloaderCheckText
    {
        get
        {
            if (!Device.IsConnected || string.IsNullOrWhiteSpace(Device.BootloaderState))
                return "—";
            if (Device.BootloaderSource.Equals("Fastboot getvar", StringComparison.OrdinalIgnoreCase))
                return L("device.blFastboot", "Verified via fastboot");
            var confidence = Device.BootloaderConfidence switch
            {
                "high" => L("device.confidenceHigh", "High confidence"),
                "medium" => L("device.confidenceMedium", "Medium confidence"),
                _ => L("device.confidenceLow", "Low confidence")
            };
            return _s.Localization.Format("device.blAdb", "ADB properties · {0}", confidence);
        }
    }

    public string DeviceRootText
    {
        get
        {
            if (!Device.IsConnected) return "—";
            var root = Device.Root;
            if (!root.IsDetected)
            {
                if (root.ManagerInstalled)
                    return _s.Localization.Format("device.rootManagerOnly",
                        "Not rooted · {0} installed",
                        string.IsNullOrWhiteSpace(root.Manager) ? L("device.rootManager", "Root manager") : root.Manager);
                return L("device.notRooted", "Not rooted");
            }
            var manager = string.IsNullOrWhiteSpace(root.Manager)
                ? L("device.rooted", "Rooted")
                : root.Manager;
            return string.IsNullOrWhiteSpace(root.Version) ? manager : $"{manager} {root.Version}";
        }
    }

    public string DeviceRootHint
    {
        get
        {
            if (!Device.IsConnected) return "";
            var root = Device.Root;
            if (root.IsDetected)
                return string.IsNullOrWhiteSpace(root.Evidence)
                    ? L("device.rootGranted", "Root access granted")
                    : root.Evidence;
            if (root.ManagerInstalled)
                return L("device.rootNoGrant", "Manager app found, but su access is not granted.");
            return L("device.rootClean", "No su binary or manager package detected.");
        }
    }

    public string DeviceFirmwareText => Device.IsConnected && !string.IsNullOrWhiteSpace(Device.Firmware.Name)
        ? Device.Firmware.DisplayName
        : "—";

    public string DeviceFirmwareHint
    {
        get
        {
            if (!Device.IsConnected) return "";
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Device.Firmware.Android))
                parts.Add("Android " + Device.Firmware.Android);
            if (!string.IsNullOrWhiteSpace(Device.Firmware.SecurityPatch))
                parts.Add("patch " + Device.Firmware.SecurityPatch);
            if (!string.IsNullOrWhiteSpace(Device.Firmware.Build)
                && !Device.Firmware.DisplayName.Contains(Device.Firmware.Build, StringComparison.OrdinalIgnoreCase))
                parts.Add(Device.Firmware.Build);
            return string.Join(" · ", parts);
        }
    }

    public string DeviceIntegrityWarning
    {
        get
        {
            if (!Device.IsConnected) return "";
            if (Device.BootloaderRootConflict)
                return L("device.rootLockedConflict",
                    "Root is active while the bootloader reports locked. This can be a spoofer or an engineering build.");
            if (Device.BootloaderConflict)
                return _s.Localization.Format("device.blConflict",
                    "Bootloader signals conflict ({0}). Treat the state as unverified.",
                    Device.BootloaderConflictDetail);
            return "";
        }
    }

    public string DeviceModeText => ModeLocalized(Device.Mode);
    public string DeviceDescription => string.IsNullOrWhiteSpace(Device.Description) ? "—" : Device.Description;

    public bool HasDevice => Device.IsConnected;
    public bool HasAdb => Device.IsAdb;
    public bool HasFastboot => Device.IsFastboot;
    public bool HasEdl => Device.Mode == DeviceMode.Edl;
    public bool HasModel => SelectedModel is not null;
    public bool HasBootImage => File.Exists(BootImagePath);
    public bool HasPatchedBoot => File.Exists(PatchedBootPath);
    public bool HasFlashSource => !string.IsNullOrWhiteSpace(FlashSource)
                                  && (File.Exists(FlashSource) || Directory.Exists(FlashSource));
    public bool HasSelectedPartition => SelectedPartition is not null;
    public bool CanUnlock => SelectedModel?.SupportsUnlock == true;
    public bool IsEdlPortSelected => SelectedPort?.IsEdl == true;
    public string FlashSourceName => string.IsNullOrWhiteSpace(FlashSource)
        ? L("flash.noPackage", "No package selected")
        : Path.GetFileName(FlashSource.TrimEnd(Path.DirectorySeparatorChar));
    public string SelectedPartitionText => SelectedPartition is null
        ? L("partition.noneSelected", "No partition selected")
        : $"{SelectedPartition.Name}  ·  LUN {SelectedPartition.Lun}  ·  {SelectedPartition.SizeText}";
    public string PortText => SelectedPort is null ? "—" : SelectedPort.ToString();
    public string ModelTitle => SelectedModel?.DisplayName ?? L("model.none", "No model selected");
    public string ModelSchemeText => SelectedModel is null ? "—" : SchemeName(SelectedModel.BlPlan);
    public string ModelLayoutText => SelectedModel is null ? "—" : SelectedModel.ParLayout;
    public string ModelCpuText => SelectedModel?.Cpu ?? "—";
    public string ModelBootPartitionText => SelectedModel?.BootPartition ?? "—";
    public string ModelUnlockSupportText => SelectedModel is null
        ? "—"
        : SelectedModel.SupportsUnlock ? L("common.supported", "Supported") : L("common.notSupported", "Not supported");
    public string StorageChoiceText => SelectedMemory switch
    {
        EdlStorage.Ufs => "UFS",
        EdlStorage.Emmc => "eMMC",
        EdlStorage.Spinor => "SPI NOR",
        _ => L("common.auto", "Auto")
    };

    public string MismatchWarning
    {
        get
        {
            if (!Device.IsConnected || SelectedModel is null) return "";
            var detected = _s.Models.Find(Device.Product) ?? _s.Models.Find(Device.FastbootProduct);
            if (detected is null || detected.Product == SelectedModel.Product) return "";
            return _s.Localization.Format("device.modelMismatch",
                "Connected device is {0}, but {1} is selected.",
                detected.ShortName, SelectedModel.ShortName);
        }
    }

    public event EventHandler? LanguageChanged;

    public void RefreshLocalizedProperties()
    {
        BuildThemeOptions();
        ReloadVariantOptions();
        foreach (var name in new[]
                 {
                     nameof(DeviceStatusText), nameof(DeviceModeText), nameof(ModelSchemeText),
                     nameof(ModelUnlockSupportText), nameof(StorageChoiceText), nameof(DriverStatusText),
                     nameof(TestSigningStatusText), nameof(SecureBootStatusText), nameof(MismatchWarning),
                     nameof(LanguageDisplay), nameof(FlashSourceName), nameof(SelectedPartitionText),
                     nameof(ModelTitle), nameof(DeviceBootloaderText), nameof(DeviceBootloaderCheckText),
                     nameof(DeviceRootText), nameof(DeviceRootHint), nameof(DeviceFirmwareText),
                     nameof(DeviceFirmwareHint), nameof(DeviceIntegrityWarning), nameof(SelectedTheme),
                     nameof(VariantSupportText), nameof(VariantDetailText), nameof(CurrentVariantText)
                 })
            OnPropertyChanged(name);
    }

    private void BuildThemeOptions()
    {
        if (Themes.Count == 0)
        {
            Themes.Add(new ThemeOption(ThemeService.Auto, ""));
            Themes.Add(new ThemeOption(ThemeService.Light, ""));
            Themes.Add(new ThemeOption(ThemeService.Dark, ""));
        }

        Themes[0].Name = L("theme.auto", "Auto (System)");
        Themes[1].Name = L("theme.light", "Light");
        Themes[2].Name = L("theme.dark", "Dark");
    }

    public RelayCommand CancelCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ApplyVariantCommand { get; }

    public void CancelOperation()
    {
        try { _operationCts?.Cancel(); } catch { }
    }

    public async Task RefreshDeviceAsync(bool showStatus = false)
    {
        if (IsBusy) return;
        if (!await _refreshGate.WaitAsync(0)) return;
        try
        {
            if (showStatus) SetStatus(L("status.scanning", "Scanning for connected devices..."));
            var snapshot = await _s.Detector.DetectAsync(forceRoot: showStatus);
            Device = snapshot;
            _edlConfirmations.PruneToLiveTargets(
                snapshot.Ports.Where(p => p.IsEdl && p.HasComPort).Select(p => p.TargetKey));
            if (_lastConfirmedEdlTarget is { } confirmedEdl
                && !snapshot.Ports.Any(p => p.IsEdl && p.HasComPort
                    && p.TargetKey.Equals(confirmedEdl.TargetKey, StringComparison.OrdinalIgnoreCase)))
                _lastConfirmedEdlTarget = null;

            var selectedName = SelectedPort?.Name;
            var selectedInstance = SelectedPort?.InstanceId;
            Ports.Clear();
            foreach (var port in snapshot.Ports.OrderBy(p => p.Number))
                Ports.Add(port);

            var selected = !string.IsNullOrWhiteSpace(selectedInstance)
                ? Ports.FirstOrDefault(p => p.InstanceId.Equals(selectedInstance,
                    StringComparison.OrdinalIgnoreCase))
                : null;
            selected ??= Ports.FirstOrDefault(p => p.Name.Equals(selectedName,
                StringComparison.OrdinalIgnoreCase));
            selected ??= snapshot.EdlPort ?? snapshot.DiagPort;
            if (selected is not null)
                SelectedPort = selected;
            else if (SelectedPort is not null && !Ports.Contains(SelectedPort))
                SelectedPort = null;

            AutoSelectModel(snapshot);

            if (showStatus)
                SetStatus(Device.IsConnected
                    ? _s.Localization.Format("status.detected", "Detected: {0}", DeviceStatusText)
                    : L("status.noDevice", "No device detected. Connect a phone or put it into 9008 mode."));
        }
        catch (Exception ex)
        {
            _s.Log.Trace("device", "Detection failed: " + ex.Message);
            if (showStatus) SetStatus(ex.Message);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private void AutoSelectModel(DeviceSnapshot snapshot)
    {
        var detected = _s.Models.Find(snapshot.Product)
                       ?? _s.Models.Find(snapshot.FastbootProduct)
                       ?? _s.Models.FindByProductOrName(snapshot.DeviceName);
        if (detected is null) return;
        if (_lastAutoProduct.Equals(detected.Product, StringComparison.OrdinalIgnoreCase)) return;
        _lastAutoProduct = detected.Product;
        if (SelectedModel is null || SelectedModel.Product != detected.Product)
        {
            SelectedModel = detected;
            _s.Log.Info("device", $"Matched connected product {detected.Product} to {detected.DisplayName}.");
        }
    }

    private void NotifyDeviceDerived()
    {
        foreach (var name in new[]
                 {
                     nameof(DeviceStatusText), nameof(DeviceProductText), nameof(DeviceSerialText),
                     nameof(DeviceAndroidText), nameof(DeviceSlotText), nameof(DeviceBootloaderText),
                     nameof(DeviceModeText), nameof(DeviceDescription), nameof(HasDevice), nameof(HasAdb),
                     nameof(HasFastboot), nameof(HasEdl), nameof(MismatchWarning), nameof(IsEdlPortSelected),
                     nameof(DeviceBootloaderText), nameof(DeviceBootloaderCheckText), nameof(DeviceRootText),
                     nameof(DeviceRootHint), nameof(DeviceFirmwareText), nameof(DeviceFirmwareHint),
                     nameof(DeviceIntegrityWarning), nameof(DeviceProductText)
                 })
            OnPropertyChanged(name);
    }

    private string ModeLocalized(DeviceMode mode) => mode switch
    {
        DeviceMode.Adb => "ADB",
        DeviceMode.AdbRecovery => L("mode.adbRecovery", "ADB · Recovery"),
        DeviceMode.AdbSideload => L("mode.adbSideload", "ADB · Sideload"),
        DeviceMode.AdbUnauthorized => L("mode.adbUnauthorized", "ADB · Unauthorized"),
        DeviceMode.Fastboot => "Fastboot",
        DeviceMode.Fastbootd => "Fastbootd",
        DeviceMode.Edl => "EDL 9008",
        DeviceMode.QcDiag => L("mode.diag", "QDLoader · Diag"),
        _ => L("mode.none", "No device")
    };

    private string SchemeName(string scheme) => scheme switch
    {
        "direct" => L("scheme.direct", "Direct fastboot"),
        "flashabl" => L("scheme.flashabl", "EDL ABL exploit"),
        "efisp" => L("scheme.efisp", "EDL efisp exploit"),
        "avb" => L("scheme.avb", "EDL AVB / UEFI exploit"),
        "special__ailsa_ii" => L("scheme.ailsa", "EDL ailsa II exploit"),
        "n" => L("scheme.none", "Bootloader unlock not supported"),
        _ => string.IsNullOrWhiteSpace(scheme) ? "—" : scheme
    };

    public void SetStatus(string text) => StatusText = text;

    private async Task ExecuteAsync(string title, Func<CancellationToken, Task> action,
        bool allowRecovery = false, bool allowDestructiveResume = false,
        bool allowQcnRecovery = false)
    {
        if (IsBusy)
        {
            MessageBox.Show(L("busy.message", "Another operation is already running. Wait for it to finish or cancel it."),
                "ZTE Toolbox", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        IsBusy = true;
        OperationTitle = title;
        StatusText = title;
        ProgressIndeterminate = true;
        ProgressPercent = 0;
        _operationCts = new CancellationTokenSource();
        try
        {
            _s.Operations.EnsureNoDestructiveRecovery(allowRecovery, allowDestructiveResume,
                allowQcnRecovery);
            await action(_operationCts.Token);
            if (!StatusText.Equals(L("status.cancelled", "Operation cancelled."), StringComparison.Ordinal))
                SetStatus(L("status.done", "Done."));
        }
        catch (OperationCanceledException)
        {
            _s.Log.Warn("app", title + " cancelled by user.");
            SetStatus(L("status.cancelled", "Operation cancelled."));
        }
        catch (Exception ex)
        {
            _s.Log.Error("app", ex.ToString());
            SetStatus(ex.Message);
            MessageBox.Show(ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ProgressIndeterminate = false;
            IsBusy = false;
            try { _operationCts.Dispose(); } catch { }
            _operationCts = null;
            await RefreshDeviceAsync();
        }
    }

    private IProgress<BackupProgress> CreateProgress() => new Progress<BackupProgress>(p =>
    {
        ProgressIndeterminate = false;
        ProgressPercent = Math.Clamp(p.Percent, 0, 100);
        SetStatus(p.Message);
    });

    private ToolboxModel RequireModel() => SelectedModel
        ?? throw new InvalidOperationException(L("error.selectModel", "Select the device model first."));

    private PortInfo ResolveEdlPort(IReadOnlyList<PortInfo> ports)
    {
        var selected = SelectedPort is { IsEdl: true, HasComPort: true } current
            ? ports.FirstOrDefault(p => p.IsEdl && p.HasComPort
                && p.TargetKey.Equals(current.TargetKey, StringComparison.OrdinalIgnoreCase))
            : null;
        if (selected is not null)
        {
            SelectedPort = selected;
            return selected;
        }

        var candidates = ports.Where(p => p.IsEdl && p.HasComPort).ToList();
        if (candidates.Count == 1)
        {
            SelectedPort = candidates[0];
            return candidates[0];
        }
        if (candidates.Count > 1)
            throw new InvalidOperationException(L("error.multipleEdlPorts",
                "More than one Qualcomm 9008 COM port was found. Select the correct port in the list before continuing."));

        if (ports.Any(p => p.IsEdl && !p.HasComPort))
            throw new InvalidOperationException(L("error.edlNoCom",
                "The Qualcomm 9008 device is visible on USB, but Windows did not create a COM port. " +
                "Install or reinstall the Qualcomm QDLoader 9008 driver, then reconnect the phone. " +
                "The EDL tools cannot use a USB-only interface."));

        throw new InvalidOperationException(L("error.noEdlPort",
            "No Qualcomm 9008 (EDL) port found. Put the phone into EDL mode and install the QDLoader driver."));
    }

    private int RequireEdlPort() => ResolveEdlPort(Ports).Number;

    private int RequireDiagPort()
    {
        var candidates = Ports.Where(p => p.IsDiag && p.HasComPort).ToList();
        if (SelectedPort is { IsDiag: true, HasComPort: true } selected)
        {
            var live = candidates.FirstOrDefault(p =>
                p.TargetKey.Equals(selected.TargetKey, StringComparison.OrdinalIgnoreCase));
            if (live is not null)
            {
                SelectedPort = live;
                return live.Number;
            }
            SelectedPort = null;
        }

        if (candidates.Count == 1)
        {
            SelectedPort = candidates[0];
            return candidates[0].Number;
        }
        if (candidates.Count > 1)
            throw new InvalidOperationException(L("error.multipleDiagPorts",
                "More than one diagnostic (Diag) COM port was found. Select the correct port in the list before continuing."));

        throw new InvalidOperationException(L("error.noDiagPort",
            "No diagnostic (Diag) port found. Enable USB debugging, then use 'Enable Diag mode' or dial *#*#2846579#*#* and select the diagnostic USB mode."));
    }

    private async Task<string> RequireFastbootAsync(CancellationToken ct, bool bootloaderOnly = false)
    {
        var modes = bootloaderOnly
            ? new HashSet<DeviceMode> { DeviceMode.Fastboot }
            : new HashSet<DeviceMode> { DeviceMode.Fastboot, DeviceMode.Fastbootd };
        var snapshot = await _s.Detector.DetectAsync(ct);
        Device = snapshot;
        if (snapshot.IsFastboot && (!bootloaderOnly || snapshot.Mode == DeviceMode.Fastboot))
        {
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleDevice(snapshot));
            return snapshot.Serial.Trim();
        }

        if (snapshot.IsFastboot && bootloaderOnly)
        {
            // fastbootd is userspace fastboot; it cannot run "flashing unlock/lock".
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleDevice(snapshot));
            SetStatus(L("status.rebootingBootloader", "Rebooting from fastbootd to the bootloader..."));
            var fresh = await _s.Detector.DetectAsync(ct);
            Device = fresh;
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckTargetUnchanged(snapshot.Serial, fresh));
            await _s.Fastboot.RebootBootloaderAsync(fresh.Serial.Trim(), ct);
        }
        else if (snapshot.IsAdb)
        {
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleRebootTarget(snapshot, RebootTransport.Adb));
            var fresh = await _s.Detector.DetectAsync(ct);
            Device = fresh;
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckRebootTargetUnchanged(
                snapshot, fresh, RebootTransport.Adb));
            await _s.Adb.RebootAsync(fresh.Serial.Trim(), "bootloader", ct);
        }
        else
        {
            if (snapshot.Mode == DeviceMode.AdbUnauthorized)
                EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleDevice(snapshot)
                    ?? new DeviceUiRefusal(
                        DeviceUiRefusalKind.UnauthorizedAdb, snapshot.Serial.Trim()));
            if (!Confirm(L("prompt.fastboot.title", "Fastboot required"),
                    L("prompt.fastboot.text",
                        "Put the phone into bootloader (fastboot) mode, connect USB, and click Yes to scan again.")))
                throw new OperationCanceledException();
        }

        if (snapshot.IsFastboot || snapshot.IsAdb)
        {
            try
            {
                var fs = await _s.Detector.WaitForModeAsync(
                    modes, TimeSpan.FromSeconds(60), ct, SetStatus);
                EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleDevice(fs));
                Device = fs;
                return fs.Serial.Trim();
            }
            catch (TimeoutException)
            {
                // fall through to the manual prompt
            }
        }

        if (!Confirm(L("prompt.fastboot.title", "Fastboot required"),
                L("prompt.fastboot.text",
                    "Put the phone into bootloader (fastboot) mode, connect USB, and click Yes to scan again.")))
            throw new OperationCanceledException();

        var result = await _s.Detector.WaitForModeAsync(
            modes, TimeSpan.FromMinutes(2), ct, SetStatus);
        EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleDevice(result));
        Device = result;
        return result.Serial.Trim();
    }

    private async Task RequireFastbootUnlockedAsync(string serial, CancellationToken ct)
    {
        var state = (await _s.Fastboot.GetVarAsync(serial, "unlocked", ct)).Trim();
        if (!state.Equals("yes", StringComparison.OrdinalIgnoreCase)
            && !state.Equals("true", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "fastboot reports that the bootloader is locked. Unlocking erases all data. " +
                "A patched boot image will not start on a locked bootloader. Refusing to flash it.");
    }

    private async Task<DeviceSnapshot> RequireAdbAsync(ToolboxModel? model, CancellationToken ct,
        bool requireRoot = false)
    {
        var snapshot = await _s.Detector.DetectAsync(ct);
        Device = snapshot;
        if (snapshot.HasMultipleDevices)
            throw new InvalidOperationException(
                "More than one Android device is connected. Disconnect all but the target phone " +
                "and scan again. Refusing to guess which device to modify.\n\nDetected: "
                + snapshot.AmbiguousDevices);
        if (!snapshot.IsAdb)
            throw new InvalidOperationException(L("root.needAdb",
                "Connect the phone in Android with USB debugging enabled."));
        if (model is not null)
            await RequireAdbProductAsync(snapshot.Serial, model, ct);
        if (requireRoot)
            await _s.Adb.EnsureRootAsync(snapshot.Serial, ct);
        return snapshot;
    }

    private async Task<QcnDeviceIdentity> GetQcnIdentityAsync(ToolboxModel model,
        PortInfo? diagPort, CancellationToken ct)
    {
        var snapshot = await _s.Detector.DetectAsync(ct);
        Device = snapshot;
        if (snapshot.HasMultipleDevices)
            throw new InvalidOperationException(
                "More than one Android device is connected. Disconnect all but the target phone " +
                "and scan again. Refusing to guess which QCN target to modify.\n\nDetected: "
                + snapshot.AmbiguousDevices);
        if (!snapshot.IsAdb)
            throw new InvalidOperationException(
                "The phone must be connected in Android with USB debugging enabled " +
                "before a QCN operation can be bound to a physical device.");
        var serial = snapshot.Serial.Trim();
        if (serial.Length == 0)
            throw new InvalidOperationException(
                "ADB did not report a serial. The QCN operation is blocked because the DIAG " +
                "port cannot be tied to a physical phone.");
        await RequireAdbProductAsync(serial, model, ct);
        ReplacePorts(snapshot);
        diagPort = ResolveLiveDiag(snapshot, diagPort);
        if (diagPort is null || !diagPort.IsDiag || !diagPort.HasComPort)
            throw new InvalidOperationException(
                "A single mapped diagnostic (DIAG) COM port is required. " +
                "Select the correct DIAG port before continuing.");
        if (diagPort.MappingSource is "ambiguous" or "none" or "")
            throw new InvalidOperationException(
                "Windows did not map the diagnostic device to exactly one COM port. " +
                "Refusing to guess which physical phone the QCN operation would modify.");
        var instanceId = diagPort.InstanceId?.Trim() ?? "";
        if (instanceId.Length == 0)
            throw new InvalidOperationException(
                "The diagnostic port has no PnP instance id. Refusing to bind QCN data " +
                "to a port without physical-device evidence.");
        var container = DeviceIdentityService.PortContainer(diagPort);
        if (string.IsNullOrWhiteSpace(container))
            throw new InvalidOperationException(
                "The diagnostic port has no USB PnP container id. Refusing to bind QCN data " +
                "to a port without physical-device evidence.");
        var adbContainer = _s.Detector.GetUsbContainerForSerial(serial);
        if (string.IsNullOrWhiteSpace(adbContainer)
            || !container.Equals(adbContainer, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "The ADB target and the diagnostic COM port are not proven to be the same " +
                "physical USB device. Disconnect other phones, reconnect the target phone, " +
                "and do not use a DIAG port that belongs to another device.");
        SelectedPort = diagPort;
        return new QcnDeviceIdentity(model.Product, serial, container, instanceId);
    }

    private void ReplacePorts(DeviceSnapshot snapshot)
    {
        var selectedInstance = SelectedPort?.InstanceId;
        var selectedName = SelectedPort?.Name;
        Ports.Clear();
        foreach (var port in snapshot.Ports.OrderBy(p => p.Number))
            Ports.Add(port);
        SelectedPort = !string.IsNullOrWhiteSpace(selectedInstance)
            ? Ports.FirstOrDefault(p => p.InstanceId.Equals(selectedInstance,
                StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedPort ??= !string.IsNullOrWhiteSpace(selectedName)
            ? Ports.FirstOrDefault(p => p.Name.Equals(selectedName,
                StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedPort ??= snapshot.DiagPort ?? snapshot.EdlPort;
    }

    private static PortInfo? ResolveLiveDiag(DeviceSnapshot snapshot, PortInfo? requested)
    {
        if (requested is null) return snapshot.DiagPort;
        return snapshot.Ports.FirstOrDefault(p => p.IsDiag && p.HasComPort
                   && p.InstanceId.Equals(requested.InstanceId,
                       StringComparison.OrdinalIgnoreCase))
               ?? snapshot.Ports.FirstOrDefault(p => p.IsDiag && p.HasComPort
                   && p.Name.Equals(requested.Name, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<QcnVerifiedTarget> RevalidateQcnTargetAsync(ToolboxModel model,
        QcnDeviceIdentity expected, CancellationToken ct)
    {
        var live = await GetQcnIdentityAsync(model,
            SelectedPort is { IsDiag: true } selected ? selected : null, ct);
        if (!live.Product.Equals(expected.Product, StringComparison.OrdinalIgnoreCase)
            || !live.Serial.Equals(expected.Serial, StringComparison.OrdinalIgnoreCase)
            || !live.UsbContainer.Equals(expected.UsbContainer, StringComparison.OrdinalIgnoreCase)
            || !live.UsbInstanceId.Equals(expected.UsbInstanceId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "The ADB serial, product, DIAG PnP instance or USB container changed after the " +
                "pre-restore backup. Reconnect the same phone and start the QCN restore again.");
        return new QcnVerifiedTarget(RequireDiagPort(), live);
    }

    private async Task RequireAdbProductAsync(string serial, ToolboxModel model,
        CancellationToken ct)
    {
        var product = (await _s.Adb.GetPropAsync(serial, "ro.product.device", ct)).Trim();
        if (string.IsNullOrWhiteSpace(product))
            product = (await _s.Adb.GetPropAsync(serial, "ro.boot.product.hardware.sku", ct)).Trim();
        if (string.IsNullOrWhiteSpace(product))
            throw new InvalidOperationException(
                "ADB did not report a product name. Refusing to guess which device to modify.");
        var detected = _s.Models.Find(product);
        if (detected is null
            || !detected.Product.Equals(model.Product, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"ADB reports product '{product}', but '{model.Product}' is selected. " +
                "Refusing to modify this device.");
    }

    private async Task<string> RequireFastbootProductAsync(string serial, ToolboxModel model,
        CancellationToken ct)
    {
        var product = (await _s.Fastboot.GetVarAsync(serial, "product", ct)).Trim();
        EnsureDeviceUiAllowed(DeviceUiGuard.CheckFastbootProduct(
            product, model, probe => _s.Models.Find(probe)?.Product));
        return product;
    }

    private async Task<PortInfo> EnterEdlAsync(ToolboxModel model, CancellationToken ct)
    {
        var snapshot = await _s.Detector.DetectAsync(ct);
        Device = snapshot;
        _edlConfirmations.PruneToLiveTargets(
            snapshot.Ports.Where(p => p.IsEdl && p.HasComPort).Select(p => p.TargetKey));
        if (snapshot.EdlPorts.Count > 0)
            return ResolveEdlPort(snapshot.Ports);

        if (snapshot.Mode == DeviceMode.AdbUnauthorized)
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleDevice(snapshot)
                ?? new DeviceUiRefusal(
                    DeviceUiRefusalKind.UnauthorizedAdb, snapshot.Serial.Trim()));

        var autoAttempted = false;
        if (snapshot.IsAdb)
        {
            // An automatic reboot must have exactly one eligible target, and the
            // target is re-scanned immediately before the reboot command is sent.
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleRebootTarget(
                snapshot, RebootTransport.Adb));
            if (!Confirm(L("prompt.edl.title", "Enter EDL (9008) mode"),
                    model.PressKeyToEdl
                        ? L("prompt.edl.pressKey",
                            "Disconnect nothing. Hold Volume Up + Volume Down, then click Yes. The phone will reboot and should enter 9008 mode.\n\nYou can release the buttons when the screen turns off.")
                        : L("prompt.edl.adb",
                            "The phone will reboot to EDL (9008) mode. Click Yes to continue.")))
                throw new OperationCanceledException();

            var live = await _s.Detector.DetectAsync(ct);
            Device = live;
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckRebootTargetUnchanged(
                snapshot, live, RebootTransport.Adb));
            var adbSerial = live.Serial.Trim();
            try
            {
                if (model.PressKeyToEdl)
                {
                    // The original UNLOCKBL-FLASHABL-PRESSKEYTOEDL step reboots to the
                    // bootloader first; a plain reboot does not reach the key-combo path.
                    var target = model.BlPlan.Equals("flashabl", StringComparison.OrdinalIgnoreCase)
                        ? "bootloader" : "";
                    _s.Log.Info("edl", "ADB reboot target: " +
                                       (string.IsNullOrEmpty(target) ? "system" : target));
                    await _s.Adb.RebootAsync(adbSerial, target, ct);
                }
                else
                {
                    await _s.Adb.RebootAsync(adbSerial, "edl", ct);
                }
                autoAttempted = true;
            }
            catch (Exception ex)
            {
                _s.Log.Warn("edl", "ADB reboot to EDL failed: " + ex.Message);
            }
        }
        else if (snapshot.IsFastboot)
        {
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleRebootTarget(
                snapshot, RebootTransport.Fastboot));
            if (!Confirm(L("prompt.edl.title", "Enter EDL (9008) mode"),
                    L("prompt.edl.fastboot", "The phone will reboot from fastboot to EDL (9008). Click Yes to continue.")))
                throw new OperationCanceledException();

            var live = await _s.Detector.DetectAsync(ct);
            Device = live;
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckRebootTargetUnchanged(
                snapshot, live, RebootTransport.Fastboot));
            try
            {
                await _s.Fastboot.RebootEdlAsync(live.Serial.Trim(), ct);
                autoAttempted = true;
            }
            catch (Exception ex)
            {
                _s.Log.Warn("edl", "fastboot reboot edl failed: " + ex.Message);
            }
        }

        if (autoAttempted)
        {
            try
            {
                return await WaitForEdlPortAsync(TimeSpan.FromSeconds(120), ct);
            }
            catch (TimeoutException)
            {
                _s.Log.Warn("edl", "Automatic EDL entry timed out.");
            }
        }

        if (!Confirm(L("prompt.edl.manual.title", "Waiting for 9008"),
                L("prompt.edl.manual.text",
                    "Put the phone into EDL (9008) mode now (usually: power off, hold Volume Up + Volume Down while connecting USB).\n\nClick Yes to scan for the Qualcomm 9008 port.")))
            throw new OperationCanceledException();

        return await WaitForEdlPortAsync(TimeSpan.FromMinutes(3), ct);
    }

    private async Task<PortInfo> WaitForEdlPortAsync(TimeSpan timeout, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var detected = _s.Detector.GetPorts();
            var comPorts = detected.Where(p => p.IsEdl && p.HasComPort).ToList();
            if (comPorts.Count > 0)
            {
                var port = ResolveEdlPort(detected);
                Ports.Clear();
                foreach (var item in detected) Ports.Add(item);
                SetStatus(L("status.edlFound", "Qualcomm 9008 port found: ") + port.Name);
                return port;
            }
            SetStatus(detected.Any(p => p.IsEdl && !p.HasComPort)
                ? L("status.edlNoCom",
                    "9008 is detected on USB, but Windows has no COM port for it. Installing / reinstalling the QDLoader 9008 driver...")
                : L("status.waitingEdl", "Waiting for Qualcomm HS-USB QDLoader 9008 (COM port)..."));
            await Task.Delay(1200, ct);
        }
        var usbOnly = _s.Detector.GetPorts().Any(p => p.IsEdl && !p.HasComPort);
        throw new TimeoutException(usbOnly
            ? "Qualcomm 9008 is visible on USB but Windows did not create a COM port. " +
              "Install or reinstall the QDLoader 9008 driver and reconnect the phone."
            : L("error.edlTimeout",
                "Timed out waiting for the 9008 COM port. Check the USB cable and install/reinstall the Qualcomm QDLoader 9008 driver."));
    }

    private async Task<EdlSession> OpenEdlSessionAsync(ToolboxModel model, CancellationToken ct)
    {
        var target = await EnterEdlAsync(model, ct);
        if (!_edlConfirmations.IsConfirmed(model.Product, target.TargetKey))
        {
            var owner = Application.Current?.MainWindow;
            var confirmed = LockConfirmDialog.Show(owner,
                L("edl.confirmTargetTitle", "Confirm the EDL target"),
                _s.Localization.Format("edl.confirmTargetText",
                    "EDL (9008) cannot report the phone product code. The programmer and partition " +
                    "layout are selected from the model you chose in the app.\n\n" +
                    "Selected model: {0} ({1})\nPort: {2}\nPnP: {3}\n\n" +
                    "Physically check the phone and its box before continuing. A wrong model can " +
                    "hard-brick the device. Nothing has been written to the phone yet.",
                    model.ShortName, model.Product, target.Name, target.InstanceId),
                _s.Localization.Format("edl.confirmTargetCheck",
                    "I physically verified that the connected phone is {0} ({1}).",
                    model.ShortName, model.Product),
                L("edl.confirmTargetButton", "Continue to EDL"),
                L("common.cancel", "Cancel"));
            if (!confirmed) throw new OperationCanceledException();
            _edlConfirmations.Confirm(model.Product, target.TargetKey);
        }

        // Recheck the exact PnP instance and COM number immediately before opening
        // Firehose. A reconnect that changed the port must not inherit confirmation.
        var live = _s.Detector.GetPorts().FirstOrDefault(p => p.IsEdl && p.HasComPort
            && p.TargetKey.Equals(target.TargetKey, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                "The confirmed EDL device disconnected or its COM port changed. " +
                "Reconnect the phone and confirm the target again.");
        SelectedPort = live;
        _lastConfirmedEdlTarget = new EdlTargetConfirmation(
            model.Product, live.TargetKey, live.Name, live.InstanceId);
        SetStatus(L("status.verifyingEdl",
            "Sending the programmer; verifying Firehose and GPT (read-only)..."));
        var session = await _s.Operations.OpenSessionAsync(model, live.Number, SelectedMemory, ct);
        SetStatus(L("status.edlReady", "EDL is ready. Storage: ") + session.Memory.ToUpperInvariant());
        return session;
    }

    /// <summary>
    /// Captures the physical-device token for the current session. The token is
    /// built from the pre-EDL ADB/fastboot identity and the confirmed EDL PnP
    /// container; raw serials and instance paths are never stored or logged.
    /// </summary>
    private DestructiveOperationIdentity? CaptureOperationIdentity(EdlSession session)
    {
        var preEdl = DeviceIdentityService.FromSnapshot(Device);
        var port = Ports.FirstOrDefault(p => p.IsEdl && p.HasComPort
                                             && p.Number == session.Port)
                   ?? SelectedPort;
        var identity = DeviceIdentityService.CombineWithEdl(preEdl, port);
        if (identity is not null)
            _s.Log.Info("identity",
                $"Operation identity {DeviceIdentityService.ShortToken(identity)} " +
                $"source={identity.Source} confidence={identity.Confidence}.");
        return identity;
    }

    public Task UnlockBootloaderAsync() => ExecuteAsync(
        L("op.unlock", "Unlock bootloader"), ct => RunUnlockAsync(false, ct));

    public Task LockBootloaderAsync() => ExecuteAsync(
        L("op.lock", "Lock bootloader"), ct => RunUnlockAsync(true, ct));

    private async Task RunUnlockAsync(bool lockDevice, CancellationToken ct)
    {
        var model = RequireModel();
        if (lockDevice ? !model.SupportsLock : !model.SupportsUnlock)
            throw new InvalidOperationException(lockDevice
                ? L("unlock.errorLockUnsupported", "This model does not support bootloader locking in the native app.")
                : L("unlock.errorUnlockUnsupported", "This model does not have a bootloader unlock plan."));

        if (lockDevice)
        {
            await RunBootloaderLockAsync(model, ct);
            return;
        }

        var plan = UnlockPlanPolicy.Build(model.BlPlan);
        var warningFallback = plan.CreatesEdlSafetyBackup
            ? "Unlocking the bootloader wipes all user data and disables verified boot. The phone may show a warning screen on every boot.\n\nFor this EDL-based scheme the app first creates a safety backup of the original partitions in the backup folder.\n\nDo you want to continue?"
            : "DIRECT FASTBOOT UNLOCK - no EDL safety backup.\n\nThis scheme runs fastboot flashing unlock directly. The app does not use EDL, does not read the original partitions, and does not create a safety backup or a backup manifest.\n\nUnlocking wipes all user data and disables verified boot. You must make your own full external backup before continuing. A failed unlock without a backup can leave the phone unbootable with no way to restore it.\n\nDevice: {0}\n\nDo you want to continue?";
        var warning = _s.Localization.Format(plan.WarningKey, warningFallback, model.DisplayName);
        var title = plan.CreatesEdlSafetyBackup
            ? L("op.unlock", "Unlock bootloader")
            : L(plan.TitleKey, "Direct fastboot unlock (no EDL backup)");
        if (!Confirm(title, warning, destructive: true))
            return;

        if (UnlockPlanPolicy.IsDirect(model.BlPlan))
        {
            if (plan.RequiresExternalBackupAssertion
                && !ConfirmDirectUnlockExternalBackup(model))
                return;

            var fastbootSerial = await RequireFastbootAsync(ct, bootloaderOnly: true);
            await RequireFastbootProductAsync(fastbootSerial, model, ct);
            _s.Log.Warn("unlock", "Direct fastboot unlock: the app does not create an EDL " +
                                   "safety backup or backup manifest. Only the user-asserted " +
                                   "external backup exists.");
            SetStatus(L("status.fastbootUnlock", "Running fastboot flashing unlock..."));
            await _s.Fastboot.UnlockAsync(fastbootSerial, ct);
            MessageBox.Show(L("unlock.deviceConfirm",
                    "Confirm the operation on the phone screen. The phone may wipe data and reboot."),
                L("op.unlock", "Unlock bootloader"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var slot = "";
        UnlockBackupManifest? manifest = null;
        try
        {
            var session = await OpenEdlSessionAsync(model, ct);
            if (model.IsAB)
            {
                SetStatus(L("unlock.readingSlot", "Reading the active slot from the GPT..."));
                slot = await _s.Operations.GetCurrentSlotEdlAsync(session, ct) ?? "";
            }
            if (model.IsAB && slot is not ("a" or "b"))
                throw new InvalidOperationException(L("unlock.slotUnknown",
                    "Could not determine the active slot. Refusing to modify the bootloader."));
            if (!model.IsAB) slot = "";
            Slot = slot;

            SetStatus(L("unlock.preparing", "Creating a safety backup before modifying the bootloader..."));
            manifest = await _s.Operations.PrepareUnlockAsync(session, model, slot, CreateProgress(), ct,
                saved => manifest = saved);
            _s.Log.Success("unlock", "Safety backup: " + manifest.BackupFolder);

            if (model.BlPlan.StartsWith("special__", StringComparison.OrdinalIgnoreCase))
            {
                await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
                MessageBox.Show(L("unlock.specialDone",
                        "The unlock files were written. The phone will reboot. If it does not boot to the system, enter fastboot and run:\n\nfastboot oem unlock"),
                    L("op.unlock", "Unlock bootloader"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (model.BlPlan.Equals("efisp", StringComparison.OrdinalIgnoreCase))
            {
                await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
                MessageBox.Show(L("unlock.efispDone",
                        "The efisp exploit was written. The phone should now boot with a yellow unlock warning. The bootloader is unlocked.\n\nImportant: the app must now restore the original abl/efisp partitions. Put the phone into 9008 mode again when prompted."),
                    L("op.unlock", "Unlock bootloader"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                // flashabl / avb: boot to fastboot, run the unlock command, then restore.
                await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
                var serial = await RequireFastbootAsync(ct, bootloaderOnly: true);
                var fastbootProduct = await RequireFastbootProductAsync(serial, model, ct);
                ConfirmFastbootAfterEdl(_lastConfirmedEdlTarget, model, serial, fastbootProduct);
                var unlocked = await _s.Fastboot.GetVarAsync(serial, "unlocked", ct);
                var ranUnlock = false;
                if (unlocked.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    _s.Log.Info("unlock", "Bootloader is already unlocked; skipping fastboot flashing unlock.");
                    MessageBox.Show(L("unlock.alreadyUnlocked",
                            "The bootloader is already unlocked. The app will go straight to restoring the original partitions."),
                        L("op.unlock", "Unlock bootloader"), MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    SetStatus(L("status.fastbootUnlock", "Running fastboot flashing unlock..."));
                    await _s.Fastboot.UnlockAsync(serial, ct);
                    ranUnlock = true;
                    MessageBox.Show(L("unlock.screenUnlock",
                            "Confirm the bootloader unlock on the phone screen now. Wait until the phone shows that the bootloader is unlocked, then click OK."),
                        L("op.unlock", "Unlock bootloader"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                var confirmed = await _s.Fastboot.GetVarAsync(serial, "unlocked", ct);
                if (confirmed.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    manifest.BootloaderUnlockConfirmed = true;
                    manifest.LastStep = "bootloader-confirmed";
                    ToolboxOperations.SaveUnlockManifest(manifest.BackupFolder, manifest);
                }
                else if (ranUnlock)
                {
                    throw new InvalidOperationException(
                        "Fastboot did not report the bootloader as unlocked after the unlock command. " +
                        "The original partitions were not restored automatically because the unlock is unconfirmed.");
                }

                if (ranUnlock && model.BlPlanFrp.Equals("y", StringComparison.OrdinalIgnoreCase))
                    ConfirmWipeAfterPhoneUnlock(manifest);
            }
        }
        catch (OperationCanceledException) when (manifest is null)
        {
            throw;
        }
        catch (Exception ex) when (manifest is not null)
        {
            _s.Log.Error("unlock", "Unlock failed after the first write. Forcing recovery. " + ex);
            manifest.RecoveryRequired = true;
            manifest.LastStep = "recovery-required";
            ToolboxOperations.SaveUnlockManifest(manifest.BackupFolder, manifest);
            await ForceRestoreAfterUnlockFailureAsync(manifest);
            return;
        }

        if (manifest is null) return;
        if (model.BlPlan.Equals("efisp", StringComparison.OrdinalIgnoreCase)
            || model.BlPlan.Equals("flashabl", StringComparison.OrdinalIgnoreCase)
            || model.BlPlan.Equals("avb", StringComparison.OrdinalIgnoreCase))
            await RestoreAfterUnlockAsync(manifest);
    }

    private async Task RunBootloaderLockAsync(ToolboxModel model, CancellationToken ct)
    {
        var snapshot = await _s.Detector.DetectAsync(ct, forceRoot: true);
        Device = snapshot;
        if (snapshot.IsConnected)
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleDevice(snapshot));

        var cameFromEdl = snapshot.Mode == DeviceMode.Edl;
        EdlTargetConfirmation? edlTransition = null;
        if (cameFromEdl)
        {
            var edlPort = snapshot.EdlPort
                ?? throw new InvalidOperationException(L("error.edlTargetAmbiguous",
                    "Cannot identify a single EDL port for the fastboot transition. " +
                    "Reconnect the phone and scan again."));
            edlTransition = new EdlTargetConfirmation(
                model.Product, edlPort.TargetKey, edlPort.Name, edlPort.InstanceId);
        }

        if (snapshot.IsAdb)
        {
            var rooted = snapshot.Root.IsDetected || snapshot.Root.ManagerInstalled
                         || await _s.Adb.IsRootAsync(snapshot.Serial, ct)
                         || await _s.Adb.HasPackageAsync(snapshot.Serial, "com.topjohnwu.magisk", ct);
            var manager = string.IsNullOrWhiteSpace(snapshot.Root.Manager)
                ? "root / Magisk"
                : snapshot.Root.Manager;

            var verifiedBoot = (await _s.Adb.GetPropAsync(snapshot.Serial,
                "ro.boot.verifiedbootstate", ct)).Trim();
            var locked = (await _s.Adb.GetPropAsync(snapshot.Serial,
                "ro.boot.flash.locked", ct)).Trim();
            EnsureDeviceUiAllowed(DeviceUiGuard.CheckAdbLockPreconditions(
                verifiedBoot, locked, rooted, manager));
            _s.Log.Info("unlock", "Bootloader lock preconditions verified by the app over ADB: " +
                                   "verifiedbootstate=green, ro.boot.flash.locked=" + locked +
                                   ", no root/Magisk. This is not a cryptographic firmware attestation.");
            if (!ConfirmBootloaderLock(model)) return;
        }
        else if (snapshot.Mode == DeviceMode.Fastbootd)
        {
            EnsureDeviceUiAllowed(new DeviceUiRefusal(
                DeviceUiRefusalKind.UserspaceFastboot, snapshot.Serial.Trim()));
        }
        else if (!ConfirmFastbootLock(model))
        {
            return;
        }
        else
        {
            _s.Log.Warn("unlock", "Bootloader lock stock state is USER-ASSERTED, not verified by the app: " +
                                   "fastboot cannot read boot/init_boot or attest the firmware. " +
                                   "The user confirmed a stock boot image and no root manually.");
        }

        // Locking never uses the EDL unlock exploit path. A fastboot lock leaves every
        // partition untouched and is the only safe operation the native toolbox can offer.
        var lockSerial = await RequireFastbootAsync(ct, bootloaderOnly: true);
        var lockProduct = await RequireFastbootProductAsync(lockSerial, model, ct);
        if (cameFromEdl)
            ConfirmFastbootAfterEdl(edlTransition, model, lockSerial, lockProduct);
        SetStatus(L("status.fastbootLock", "Running fastboot flashing lock..."));
        await _s.Fastboot.LockAsync(lockSerial, ct);
        var unlockState = (await _s.Fastboot.GetVarAsync(lockSerial, "unlocked", ct)).Trim();
        EnsureDeviceUiAllowed(DeviceUiGuard.CheckLockStateAfterCommand(unlockState));
        MessageBox.Show(L("unlock.lockDeviceConfirm",
                "Confirm the bootloader lock on the phone screen if prompted. The phone may reboot."),
            L("op.lock", "Lock bootloader"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private bool ConfirmBootloaderLock(ToolboxModel model)
    {
        var owner = Application.Current?.MainWindow;
        var title = L("unlock.lockWarning1Title", "Lock the bootloader?");
        var message = L("unlock.lockVerifiedByAppHeader",
                            "APP-VERIFIED STATE: ADB reports verified boot green and no root/Magisk. This is not a cryptographic stock-firmware attestation.") +
                        "\n\n" +
                        L("unlock.lockWarning1Text",
                            "Are you sure you want to lock the bootloader?\n\nLocking is only safe with fully stock firmware, a stock boot image, and no root or system modifications.");
        if (!SafetyConfirmDialog.Show(owner, title, message,
                L("common.yes", "Yes"), L("common.noGoBack", "No, go back"), 3))
            return false;

        var deviceName = model.ShortName;
        var product = string.IsNullOrWhiteSpace(model.Product) ? "" : " (" + model.Product + ")";
        title = L("unlock.lockWarning2Title", "Confirm bootloader lock");
        message = _s.Localization.Format("unlock.lockWarning2Text",
            "Do you confirm bootloader locking on {0}?\n\nThis can lead to a hard brick, bootloop, data loss, or other errors. The phone must have fully stock firmware and a stock boot image. Do not disconnect USB or power off the phone during the operation.",
            deviceName + product);
        return SafetyConfirmDialog.Show(owner, title, message,
            L("common.yes", "Yes"), L("common.noGoBack", "No, go back"), 3);
    }

    private bool ConfirmFastbootLock(ToolboxModel model)
    {
        var owner = Application.Current?.MainWindow;
        var title = L("unlock.fastbootLockTitle", "Confirm bootloader lock");
        var message = L("unlock.lockUserAssertedHeader",
                            "USER-ASSERTED STOCK STATE - NOT verified by the app. Fastboot cannot read boot/init_boot or attest the installed firmware.") +
                        "\n\n" +
                        _s.Localization.Format("unlock.fastbootLockText",
                            "The phone is connected in fastboot mode, so the app cannot verify that boot/init_boot is stock.\n\nLocking a phone with a patched boot image can hard-brick it. Flash the stock boot/init_boot image and remove root first.\n\nDevice: {0}",
                            model.ShortName);
        return LockConfirmDialog.Show(owner, title, message,
            L("unlock.fastbootLockCheck", "I flashed the stock boot/init_boot image and removed root."),
            L("unlock.fastbootLockInputLabel", "Type LOCK to confirm:"),
            L("unlock.fastbootLockConfirm", "Lock bootloader"),
            L("common.cancel", "Cancel"), "LOCK");
    }

    private bool ConfirmDirectUnlockExternalBackup(ToolboxModel model)
    {
        var owner = Application.Current?.MainWindow;
        var confirmed = LockConfirmDialog.Show(owner,
            L("unlock.directBackupTitle", "External backup required"),
            _s.Localization.Format("unlock.directBackupText",
                "The direct fastboot unlock does not use EDL. The app cannot and will not create " +
                "an EDL safety backup or a backup manifest for this phone.\n\n" +
                "There is no app-verified backup to restore if unlocking fails. Make a full " +
                "external backup (for example a full EDL backup with another tool), store it " +
                "outside the phone, and type BACKUP only after it is complete.\n\nDevice: {0}",
                model.DisplayName),
            L("unlock.directBackupCheck",
                "I made a full external backup and I understand the app will not create one."),
            L("unlock.directBackupInputLabel", "Type BACKUP to confirm:"),
            L("unlock.directBackupConfirm", "Continue to fastboot unlock"),
            L("common.cancel", "Cancel"),
            "BACKUP");
        if (confirmed)
            _s.Log.Info("unlock", "Direct fastboot unlock: user asserted an external backup. " +
                                   "No EDL safety backup or manifest is created by the app.");
        return confirmed;
    }

    private void ConfirmFastbootAfterEdl(EdlTargetConfirmation? edl, ToolboxModel model,
        string serial, string product)
    {
        if (!CrossModeTargetGuard.RequiresFreshPhysicalConfirmation(edl, serial, product))
            throw new InvalidOperationException(L("error.crossModeConfirmationRequired",
                "The EDL-to-fastboot target confirmation was skipped. " +
                "Refusing to send a bootloader command."));

        var spec = CrossModeTargetGuard.BuildFastbootConfirmation(serial, product, model.Product);
        var owner = Application.Current?.MainWindow;
        var confirmed = LockConfirmDialog.Show(owner,
            L(spec.TitleKey, "Confirm the fastboot target"),
            _s.Localization.Format(spec.MessageKey,
                "The phone has rebooted from EDL into fastboot. EDL cannot report a serial or " +
                "product, so the app cannot prove that this is the same physical phone. " +
                "A matching product code alone is not proof.\n\n" +
                "Fastboot serial: {0}\nFastboot product: {1}\nSelected model: {2}\n\n" +
                "Physically check the phone and type its fastboot serial exactly.",
                serial, product, model.Product),
            L(spec.CheckKey,
                "I physically checked that this phone is the same unit I confirmed in EDL."),
            L(spec.InputLabelKey, "Type the fastboot serial to confirm:"),
            L(spec.ConfirmKey, "Continue with fastboot"),
            L("common.cancel", "Cancel"),
            spec.RequiredWord);
        if (!confirmed) throw new OperationCanceledException();
        _s.Log.Info("unlock", "EDL-to-fastboot target confirmed by typed fastboot serial " +
                               serial + " (product " + product + ", model " + model.Product +
                               "). Physical linkage is user-asserted, not proven by EDL.");
    }

    private void ConfirmWipeAfterPhoneUnlock(UnlockBackupManifest manifest)
    {
        var confirmed = Confirm(L("unlock.wipeTitle", "Wipe user data?"),
            L("unlock.wipeText",
                "I confirmed the bootloader unlock on the phone screen. Set the data-wipe flag now?\n\nThis performs a factory reset when the original partitions are restored. Select No to keep the data."),
            destructive: true);
        if (!confirmed) return;

        manifest.EraseDataAfterUnlock = true;
        ToolboxOperations.SaveUnlockManifest(manifest.BackupFolder, manifest);
        _s.Log.Info("unlock", "Data-wipe flag confirmed by the user.");
    }

    private ToolboxModel ResolveManifestModel(UnlockBackupManifest manifest)
    {
        var model = _s.Models.Find(manifest.Product)
                    ?? throw new InvalidOperationException(
                        L("unlock.modelMissing", "The model from the unlock backup was not found in dev.csv."));
        SelectedModel = model;
        return model;
    }

    private async Task RestoreAfterUnlockAsync(UnlockBackupManifest manifest)
    {
        // Recovery is deliberately independent from the operation token: pressing
        // Cancel during the unlock must not abort the restore that makes the phone bootable.
        var ct = _recoveryCts.Token;
        MessageBox.Show(
            L("unlock.restorePrompt",
                "The bootloader operation is complete. Put the phone into EDL (9008) mode so the original partitions can be restored.\n\nKeep USB connected and do not boot the phone before the restore finishes."),
            L("unlock.restoreTitle", "Restore original partitions"),
            MessageBoxButton.OK, MessageBoxImage.Information);

        var model = ResolveManifestModel(manifest);
        var session = await OpenEdlSessionAsync(model, ct);
        SetStatus(L("unlock.restoring", "Restoring original partitions..."));
        await _s.Operations.RestoreUnlockBackupAsync(session, manifest.BackupFolder, manifest, model, ct);
        MessageBox.Show(L("unlock.restoreDone", "Original partitions were restored. The phone is rebooting."),
            L("op.unlock", "Unlock bootloader"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task ForceRestoreAfterUnlockFailureAsync(UnlockBackupManifest manifest)
    {
        var ct = _recoveryCts.Token;
        var choice = MessageBox.Show(
            _s.Localization.Format("unlock.recoveryText",
                "The phone is in an intermediate state. Put it into EDL (9008) mode now, connect USB, and press OK to restore the original partitions.\n\nBackup: {0}\n\nPress Cancel only if you will restore manually. Do not boot the phone.",
                manifest.BackupFolder),
            L("unlock.recoveryTitle", "Restore required"),
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.OK);
        if (choice != MessageBoxResult.OK)
        {
            _s.Log.Warn("unlock", "Forced restore was cancelled. Backup: " + manifest.BackupFolder);
            MessageBox.Show(
                _s.Localization.Format("unlock.recoveryCancelled",
                    "Restore was not started. The phone must stay in EDL (9008). Use this folder to restore later:\n\n{0}",
                    manifest.BackupFolder),
                L("unlock.recoveryTitle", "Restore required"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var model = ResolveManifestModel(manifest);
        var session = await OpenEdlSessionAsync(model, ct);
        SetStatus(L("unlock.restoring", "Restoring original partitions..."));
        await _s.Operations.RestoreUnlockBackupAsync(session, manifest.BackupFolder, manifest, model, ct);
        MessageBox.Show(L("unlock.restoreDone", "Original partitions were restored. The phone is rebooting."),
            L("op.unlock", "Unlock bootloader"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    public async Task CheckPendingRestoreAsync()
    {
        var destructive = _s.Operations.GetDestructiveOperationState();
        if (destructive.Status != DestructiveOperationStatus.Missing
            && await HandleDestructiveOperationRecoveryAsync(destructive))
            return;
        var qcn = _s.Operations.GetQcnOperationState();
        if (qcn.Status != QcnOperationStatus.Missing
            && await HandleQcnOperationRecoveryAsync(qcn))
            return;
        var state = _s.Operations.GetPendingRestoreState();
        if (state.Status == PendingRestoreStatus.Missing) return;
        if (state.Status == PendingRestoreStatus.Corrupt)
        {
            _s.Log.Error("unlock", "Corrupt pending restore marker: " + state.Error);
            MessageBox.Show(
                state.Error + "\n\nThe marker was kept at:\n" +
                Path.Combine(_s.Paths.BackupRoot, "pending-restore.json"),
                L("unlock.pendingTitle", "Previous unlock not completed"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var marker = state.Marker!;
        _s.Log.Warn("unlock", "Pending restore marker found: " + marker.BackupFolder);
        if (!Directory.Exists(marker.BackupFolder))
        {
            MessageBox.Show(
                _s.Localization.Format("unlock.pendingMissingFolder",
                    "A previous bootloader unlock was not completed, but its backup folder is missing:\n\n{0}",
                    marker.BackupFolder),
                L("unlock.pendingTitle", "Previous unlock not completed"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var manifest = ToolboxOperations.LoadUnlockManifest(marker.BackupFolder);
        if (manifest is null)
        {
            MessageBox.Show(
                _s.Localization.Format("unlock.pendingMissingManifest",
                    "A previous bootloader unlock was not completed, but unlock-backup.json is missing from:\n\n{0}",
                    marker.BackupFolder),
                L("unlock.pendingTitle", "Previous unlock not completed"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        ToolboxModel model;
        try
        {
            model = ResolveManifestModel(manifest);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message + "\n\n" + marker.BackupFolder,
                L("unlock.pendingTitle", "Previous unlock not completed"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var restore = MessageBox.Show(
            _s.Localization.Format("unlock.pendingText",
                "A previous bootloader unlock was not completed. Restore the original partitions from the safety backup now?\n\nBackup: {0}",
                marker.BackupFolder),
            L("unlock.pendingTitle", "Previous unlock not completed"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
        if (restore != MessageBoxResult.Yes) return;

        await ExecuteAsync(L("unlock.recoveryTitle", "Restore original partitions"), async _ =>
        {
            // This is recovery, not a normal cancellable operation.
            var token = _recoveryCts.Token;
            var session = await OpenEdlSessionAsync(model, token);
            SetStatus(L("unlock.restoring", "Restoring original partitions..."));
            await _s.Operations.RestoreUnlockBackupAsync(session, marker.BackupFolder, manifest, model, token);
            MessageBox.Show(L("unlock.restoreDone", "Original partitions were restored. The phone is rebooting."),
                L("unlock.pendingTitle", "Previous unlock not completed"),
                MessageBoxButton.OK, MessageBoxImage.Information);
        }, allowRecovery: true);
    }

    /// <summary>
    /// Startup recovery for a QCN restore that reached write-started. The rollback
    /// file, its hash, its backup metadata and the physical-device identity are all
    /// revalidated by QcnService before QCNTool is allowed to write it back.
    /// </summary>
    private async Task<bool> HandleQcnOperationRecoveryAsync(QcnOperationState state)
    {
        if (state.Status == QcnOperationStatus.Corrupt)
        {
            _s.Log.Error("recovery", "Corrupt QCN operation journal: " + state.Error);
            MessageBox.Show(
                _s.Localization.Format("recovery.qcnCorrupt",
                    "The QCN operation journal is corrupt. New destructive writes are blocked.\n\nKeep this file for manual recovery:\n{0}\n\n{1}",
                    _s.Operations.QcnOperationJournalPath, state.Error),
                L("recovery.qcnTitle", "QCN restore requires recovery"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return true;
        }

        var journal = state.Journal;
        if (journal is null) return true;
        if (state.Status is QcnOperationStatus.Prepared
            or QcnOperationStatus.CompletedToolReported)
        {
            _s.Log.Info("recovery",
                $"Previous QCN operation is in terminal state {journal.State}; no recovery is required.");
            return false;
        }

        var rollback = string.IsNullOrWhiteSpace(journal.RollbackFile)
            ? "—" : journal.RollbackFile;
        var details = _s.Localization.Format("recovery.qcnText",
            "Product: {0}\nState: {1}\nInput: {2}\nRollback backup: {3}",
            journal.Product, journal.State, journal.InputFile, rollback);
        var resume = MessageBox.Show(
            details + "\n\n" + L("recovery.qcnPrompt",
                "Connect the same physical phone in Android with USB debugging enabled and a DIAG port available, then press Yes to revalidate the journal, the rollback hash and the device identity, and write the pre-restore QCN backup. Press No to keep the journal and do nothing."),
            L("recovery.qcnTitle", "QCN restore requires recovery"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (resume != MessageBoxResult.Yes) return true;

        var model = _s.Models.Find(journal.Product);
        if (model is null)
        {
            MessageBox.Show(
                _s.Localization.Format("recovery.modelMissing",
                    "The model '{0}' from the operation journal is not present in dev.csv.",
                    journal.Product),
                L("recovery.qcnTitle", "QCN restore requires recovery"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return true;
        }
        SelectedModel = model;

        await ExecuteAsync(L("recovery.qcnTitle", "QCN restore requires recovery"), async ct =>
        {
            await RequireAdbAsync(model, ct);
            var identity = await GetQcnIdentityAsync(model,
                SelectedPort is { IsDiag: true } selected ? selected : null, ct);
            var diagPort = RequireDiagPort();
            await _s.Qcn.RecoverRollbackAsync(diagPort, journal, identity, ct);
            MessageBox.Show(L("recovery.qcnDone",
                    "The pre-restore QCN backup was written. QCNTool does not read NV content back; verify the modem manually before clearing the journal."),
                L("recovery.qcnTitle", "QCN restore requires recovery"),
                MessageBoxButton.OK, MessageBoxImage.Information);
        }, allowRecovery: true, allowQcnRecovery: true);
        return true;
    }

    /// <summary>
    /// Startup recovery for a whole Full Flash/Full Restore operation. Only Full
    /// Restore can be resumed automatically, and only after every input hash, the
    /// live GPT and the physical-device identity are revalidated. A Full Flash
    /// journal is never cleared by this method.
    /// </summary>
    private async Task<bool> HandleDestructiveOperationRecoveryAsync(
        DestructiveOperationState state)
    {
        if (state.Status == DestructiveOperationStatus.Corrupt)
        {
            _s.Log.Error("recovery", "Corrupt destructive operation journal: " + state.Error);
            MessageBox.Show(
                _s.Localization.Format("recovery.destructiveCorrupt",
                    "The destructive operation journal is corrupt. New writes are blocked.\n\nKeep this file for manual recovery:\n{0}\n\n{1}",
                    _s.Operations.DestructiveOperationJournalPath, state.Error),
                L("recovery.destructiveTitle", "Unfinished destructive operation"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return true;
        }

        var journal = state.Journal;
        if (journal is null) return true;
        if (state.Status is DestructiveOperationStatus.Verified
            or DestructiveOperationStatus.CompletedToolReported
            or DestructiveOperationStatus.RolledBack)
        {
            _s.Log.Info("recovery",
                $"Previous {journal.OperationType} operation is in terminal state {journal.State}; " +
                "no recovery is required.");
            return false;
        }

        var stepName = journal.CurrentStepIndex >= 0 && journal.CurrentStepIndex < journal.Steps.Count
            ? journal.Steps[journal.CurrentStepIndex].Name
            : "—";
        var rollback = string.IsNullOrWhiteSpace(journal.RollbackBackupFolder)
            ? "—" : journal.RollbackBackupFolder;
        var batchUnknown = journal.OperationType == DestructiveOperationTypes.FullFlash
                           && state.Status is DestructiveOperationStatus.WriteStarted
                               or DestructiveOperationStatus.RecoveryRequired;
        var details = batchUnknown
            ? _s.Localization.Format("recovery.destructiveTextBatch",
                "Operation: {0}\nModel: {1} ({2})\nStorage: {3}\nState: {4}\nProgress: {5}\nAll {6} XML program(s) are unconfirmed until readback or rollback.\nSource: {7}\nRollback backup: {8}",
                journal.OperationType, journal.Model, journal.Product, journal.Memory,
                journal.State,
                L("recovery.flashBatchUnknown",
                    "batch in progress — exact in-flight program unknown"),
                journal.Steps.Count, journal.SourceFolder, rollback)
            : _s.Localization.Format("recovery.destructiveText",
                "Operation: {0}\nModel: {1} ({2})\nStorage: {3}\nState: {4}\nCurrent step: {5}/{6} — {7}\nSource: {8}\nRollback backup: {9}",
                journal.OperationType, journal.Model, journal.Product, journal.Memory,
                journal.State, Math.Min(journal.CurrentStepIndex + 1, journal.Steps.Count),
                journal.Steps.Count, stepName, journal.SourceFolder, rollback);

        if (journal.OperationType == DestructiveOperationTypes.FullRestore)
        {
            var resume = MessageBox.Show(
                details + "\n\n" + L("recovery.restorePrompt",
                    "Reconnect the same physical phone in EDL (9008) mode and press Yes to verify every input, the live GPT and the device identity, then resume only the steps that do not already match the backup. Press No to keep the journal and do nothing."),
                L("recovery.destructiveTitle", "Unfinished destructive operation"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (resume != MessageBoxResult.Yes) return true;

            var model = _s.Models.Find(journal.Product);
            if (model is null)
            {
                MessageBox.Show(
                    _s.Localization.Format("recovery.modelMissing",
                        "The model '{0}' from the operation journal is not present in dev.csv.",
                        journal.Product),
                    L("recovery.destructiveTitle", "Unfinished destructive operation"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return true;
            }
            SelectedModel = model;
            await ExecuteAsync(L("recovery.resumeTitle", "Resume full restore"), async ct =>
            {
                var session = await OpenEdlSessionAsync(model, ct);
                var identity = CaptureOperationIdentity(session)
                    ?? throw new InvalidOperationException(L("identity.unavailable",
                        "The physical identity of this phone could not be verified. Resume is blocked."));
                await _s.Operations.ResumeFullRestoreAsync(session, model, model.IsAB,
                    CreateProgress(), ct, identity);
                await _s.Edl.RebootToSystemAsync(session.Port, session.Memory,
                    session.WorkDirectory, ct);
                MessageBox.Show(L("recovery.resumeDone",
                        "The full restore was resumed. Partition and GPT data was read back and verified " +
                        "against the backup SHA-256 values; the bootable-drive setting was only reported by the tool."),
                    L("recovery.resumeTitle", "Resume full restore"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }, allowRecovery: true, allowDestructiveResume: true);
            return true;
        }

        if (journal.OperationType == DestructiveOperationTypes.FullFlash)
        {
            var rollbackChoice = MessageBox.Show(
                details + "\n\n" + L("recovery.flashRollbackPrompt",
                    "Reconnect the same physical phone in EDL (9008) mode and press Yes to restore the pre-flash backup. Every partition and both GPT copies will be written and read back against the backup SHA-256. Press No to keep the journal and do nothing."),
                L("recovery.destructiveTitle", "Unfinished destructive operation"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (rollbackChoice != MessageBoxResult.Yes) return true;

            var model = _s.Models.Find(journal.Product);
            if (model is null)
            {
                MessageBox.Show(
                    _s.Localization.Format("recovery.modelMissing",
                        "The model '{0}' from the operation journal is not present in dev.csv.",
                        journal.Product),
                    L("recovery.destructiveTitle", "Unfinished destructive operation"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return true;
            }
            SelectedModel = model;
            await ExecuteAsync(L("recovery.flashRollbackTitle", "Roll back interrupted full flash"),
                async ct =>
                {
                    var session = await OpenEdlSessionAsync(model, ct);
                    var identity = CaptureOperationIdentity(session)
                        ?? throw new InvalidOperationException(L("identity.unavailable",
                            "The physical identity of this phone could not be verified. Rollback is blocked."));
                    await _s.Operations.RollbackInterruptedFlashAsync(session, model, model.IsAB,
                        CreateProgress(), ct, identity);
                    await _s.Edl.RebootToSystemAsync(session.Port, session.Memory,
                        session.WorkDirectory, ct);
                    MessageBox.Show(L("recovery.flashRollbackDone",
                            "The interrupted full flash was rolled back from the pre-flash backup. Every partition and both GPT copies were read back and verified against the backup SHA-256 values."),
                        L("recovery.flashRollbackTitle", "Roll back interrupted full flash"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }, allowRecovery: true, allowDestructiveResume: true);
            return true;
        }

        MessageBox.Show(
            details + "\n\n" + L("recovery.fullFlashText",
                "A destructive operation started writing but was not verified. Automatic continuation is not offered. The journal and rollback backup are kept, and new destructive operations stay blocked. Do not start another flash or manual write."),
            L("recovery.destructiveTitle", "Unfinished destructive operation"),
            MessageBoxButton.OK, MessageBoxImage.Error);
        return true;
    }

    public Task RestoreUnlockFolderAsync()
    {
        var dialog = new OpenFolderDialog { Title = L("unlock.pickBackup", "Select an unlock safety backup folder") };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var folder = dialog.FolderName;
        var manifest = ToolboxOperations.LoadUnlockManifest(folder);
        if (manifest is null)
        {
            MessageBox.Show(L("unlock.noManifest", "This folder does not contain unlock-backup.json."),
                L("unlock.restoreTitle", "Restore original partitions"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        return ExecuteAsync(L("unlock.restoreTitle", "Restore original partitions"), async ct =>
        {
            var model = ResolveManifestModel(manifest);
            var session = await OpenEdlSessionAsync(model, ct);
            SetStatus(L("unlock.restoring", "Restoring original partitions..."));
            await _s.Operations.RestoreUnlockBackupAsync(session, folder, manifest, model, ct);
            MessageBox.Show(L("unlock.restoreDone", "Original partitions were restored. The phone is rebooting."),
                L("unlock.restoreTitle", "Restore original partitions"), MessageBoxButton.OK, MessageBoxImage.Information);
        }, allowRecovery: true);
    }

    public Task FlashFullPackageAsync() => ExecuteAsync(L("op.fullFlash", "EDL full flash"), async ct =>
    {
        var model = RequireModel();
        if (!HasFlashSource)
            throw new InvalidOperationException(L("flash.noPackageError", "Select a firmware folder or ZIP package first."));
        if (!Confirm(L("flash.confirmTitle", "Full EDL flash"),
                L("flash.confirmText",
                    "This will overwrite the bootloader, boot and system partitions. All user data will be erased.\n\nUse only a firmware package made for this exact model. Continue?"),
                destructive: true))
            return;

        var folder = FlashSource;
        if (File.Exists(folder) && (folder.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                                    || folder.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus(L("flash.extracting", "Extracting firmware package..."));
            folder = await _s.Operations.ExtractFlashPackageAsync(folder, ct);
        }
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException(folder);

        // Preflight before the phone is touched: strict file selection, no <erase>,
        // every referenced image present.
        var expectedMemory = SelectedMemory == EdlStorage.Auto ? model.StorageType : SelectedMemory;
        var plan = ToolboxOperations.BuildFlashPlan(folder, expectedMemory, requireAllLuns: true);
        plan.ValidateForMemory(expectedMemory);

        string? archiveSha = null;
        if (File.Exists(FlashSource))
        {
            await using var archive = new FileStream(FlashSource, FileMode.Open, FileAccess.Read,
                FileShare.Read, 1024 * 1024, useAsync: true);
            archiveSha = Convert.ToHexString(
                await System.Security.Cryptography.SHA256.HashDataAsync(archive, ct));
        }

        SetStatus(L("flash.preflight", "Hashing firmware XML and images before flashing..."));
        var snapshot = await plan.ComputeSnapshotAsync(ct);
        var session = await OpenEdlSessionAsync(model, ct);
        var identity = CaptureOperationIdentity(session)
            ?? throw new InvalidOperationException(L("identity.unavailable",
                "The physical identity of this phone could not be verified. Full flash is blocked " +
                "because a same-device rollback backup cannot be guaranteed."));
        var requiredBackup = _s.Operations.FindLatestCompleteBackup(model.Product, session.Memory,
                                 identity)
            ?? throw new InvalidOperationException(L("backup.sameDeviceRequired",
                "No complete full EDL backup taken from this exact physical phone is available. " +
                "Run 'Full EDL backup' on this phone first and wait until it completes."));
        var preflightFolder = Path.Combine(_s.Paths.BackupRoot, "flash-preflight");
        Directory.CreateDirectory(preflightFolder);
        var reportFile = Path.Combine(preflightFolder,
            $"preflight_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        var report = new
        {
            FormatVersion = 1,
            Created = DateTimeOffset.Now,
            Product = model.Product,
            Memory = expectedMemory,
            AbLayout = model.IsAB,
            Package = FlashSource,
            ArchiveSha256 = archiveSha,
            BackupFolder = requiredBackup.BackupFolder,
            XmlFiles = snapshot.XmlFiles,
            Images = snapshot.Images
        };
        await File.WriteAllTextAsync(reportFile,
            System.Text.Json.JsonSerializer.Serialize(report,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), ct);
        _s.Log.Info("flash",
            $"Preflight: {snapshot.XmlFiles.Count} XML file(s) and {snapshot.Images.Count} image(s) " +
            $"hashed for {model.Product}; backup {requiredBackup.BackupFolder}; report {reportFile}");

        await _s.Operations.FlashXmlFolderAsync(session, plan, snapshot, requiredBackup, model.IsAB,
            ct, CreateProgress(), model, identity);
        await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
        MessageBox.Show(L("flash.done", "Full flash completed. The phone is rebooting."),
            L("op.fullFlash", "EDL full flash"), MessageBoxButton.OK, MessageBoxImage.Information);
    });

    public Task BackupAllAsync() => ExecuteAsync(L("op.backup", "Full EDL backup"), async ct =>
    {
        var model = RequireModel();
        if (!Confirm(L("backup.confirmTitle", "Full EDL backup"),
                L("backup.confirmText",
                    "The app will read every partition from the phone and save raw images plus flashable XML files.\n\nThis can take a long time and needs enough free disk space. Keep the phone connected and powered. Continue?"),
                destructive: false))
            return;
        var session = await OpenEdlSessionAsync(model, ct);
        var identity = CaptureOperationIdentity(session);
        if (identity is null)
            _s.Log.Warn("identity",
                "No provable physical-device identity is available. Device-specific partitions " +
                "will be excluded from this backup.");
        SetStatus(L("backup.readingSlot", "Reading current slot..."));
        var slot = await _s.Operations.GetCurrentSlotEdlAsync(session, ct) ?? (Device.Slot is { Length: > 0 } s ? s : "a");
        var manifest = await _s.Operations.BackupAllAsync(session, model, slot, IncludeUserData,
            CreateProgress(), ct, identity);
        var excludedUserdata = manifest.ExcludedPartitions
            .Where(name => name.Equals("userdata", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var excludedDeviceSpecific = manifest.ExcludedDeviceSpecificPartitions.ToList();
        var excludedOther = manifest.ExcludedPartitions
            .Except(excludedUserdata, StringComparer.OrdinalIgnoreCase)
            .Except(excludedDeviceSpecific, StringComparer.OrdinalIgnoreCase)
            .ToList();
        string ListText(IReadOnlyList<string> names) => names.Count == 0
            ? L("backup.none", "none")
            : string.Join(", ", names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
        var identityText = manifest.DeviceIdentity is { Verified: true }
            ? L("backup.identityVerified", "verified physical-device fingerprint")
            : L("backup.identityUnverified",
                "unverified; device-specific partitions were excluded");
        var message = _s.Localization.Format("backup.doneDetail",
            "Backup complete:\n\n{0}\n{1}\n\nCompleteness: {2}.\nSaved: {3} of {4} policy-permitted partitions.\nDevice identity: {5}\n\nExcluded userdata: {6}\nExcluded device identity / calibration / modem NV: {7}\nOther policy exclusions: {8}\n\nThis is not a raw image of every memory region.",
            manifest.Product, manifest.BackupFolder,
            L("backup.scopePolicy", "policy-permitted partitions, not every memory region"),
            manifest.Partitions.Count, manifest.ExpectedPartitions, identityText,
            ListText(excludedUserdata), ListText(excludedDeviceSpecific), ListText(excludedOther));
        MessageBox.Show(message, L("op.backup", "Full EDL backup"),
            MessageBoxButton.OK, MessageBoxImage.Information);
    });

    public Task RestoreFullBackupAsync()
    {
        var dialog = new OpenFolderDialog { Title = L("backup.pickFolder", "Select a full backup folder") };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var folder = dialog.FolderName;
        if (!Directory.Exists(folder)) return Task.CompletedTask;
        return ExecuteAsync(L("backup.restore", "Restore full backup"), async ct =>
        {
            var model = RequireModel();
            if (!Confirm(L("backup.restoreTitle", "Restore full backup"),
                    L("backup.restoreText",
                        "Every partition listed in the backup XML files will be written back to the phone. This is destructive.\n\nContinue?"),
                    destructive: true))
                return;
            var session = await OpenEdlSessionAsync(model, ct);
            if (ToolboxOperations.LoadUnlockManifest(folder) is { } unlock)
            {
                await _s.Operations.RestoreUnlockBackupAsync(session, folder, unlock, model, ct);
                return;
            }
            var identity = CaptureOperationIdentity(session)
                ?? throw new InvalidOperationException(L("identity.unavailable",
                    "The physical identity of this phone could not be verified. Full restore is blocked."));
            await _s.Operations.RestoreAllAsync(session, folder, model, model.IsAB, CreateProgress(),
                ct, identity);
            await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
            SetStatus(L("backup.restoreDone",
                "Restore finished: partition and GPT data was read back and verified; " +
                "the bootable-drive setting was only reported by the tool."));
        });
    }

    public Task LoadPartitionsAsync() => ExecuteAsync(L("op.readGpt", "Read partition table"), async ct =>
    {
        var model = RequireModel();
        var session = await OpenEdlSessionAsync(model, ct);
        SetStatus(L("partition.reading", "Reading GPT from all LUNs..."));
        var tables = await _s.Operations.ReadPartitionMapAsync(
            session, ct, CreateProgress(), requireValidGpt: false);
        Partitions.Clear();
        foreach (var p in tables.SelectMany(t => t.Partitions)
                     .OrderBy(p => p.Lun).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            Partitions.Add(p);
        SelectedPartition = Partitions.FirstOrDefault();
        _partitionMapFingerprint = ComputePartitionFingerprint(Partitions);
        _analysisGptFingerprint = null;
        PartitionAnalysis = null;
        PartitionStatus = _s.Localization.Format("partition.loaded", "Loaded {0} partitions.", Partitions.Count);
        _s.Settings.Current.LastImageFolder = session.WorkDirectory;
        _s.Settings.Save();
        if (!string.IsNullOrWhiteSpace(ManualPartitionImage)) ScheduleAutoAnalysis();
    });

    public Task ReadSelectedPartitionAsync()
    {
        var part = SelectedPartition;
        if (part is null)
        {
            MessageBox.Show(L("partition.selectFirst", "Select a partition first."), L("op.readPartition", "Read partition"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        var dialog = new SaveFileDialog
        {
            Title = L("partition.saveImage", "Save partition image"),
            Filter = "Raw image (*.img)|*.img|All files (*.*)|*.*",
            FileName = part.Name + ".img",
            InitialDirectory = Directory.Exists(BackupFolder) ? BackupFolder : null
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var file = dialog.FileName;
        return ExecuteAsync(L("op.readPartition", "Read partition"), async ct =>
        {
            var model = RequireModel();
            var session = await OpenEdlSessionAsync(model, ct);
            SetStatus(L("partition.readingOne", "Reading ") + part.Name + $" ({part.SizeText})...");
            await _s.Edl.ReadPartitionAsync(session.Port, session.Memory, part.Name, part.Lun,
                part.StartSector, part.SectorCount, file, session.WorkDirectory, ct);
            PartitionStatus = L("partition.readDone", "Saved: ") + file;
            _s.Log.Success("partition", "Read " + part.Name + " -> " + file);
        });
    }

    public Task WriteSelectedPartitionAsync()
    {
        var part = SelectedPartition;
        if (part is null)
        {
            MessageBox.Show(L("partition.selectFirst", "Select a partition first."), L("op.writePartition", "Write partition"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        var dialog = new OpenFileDialog
        {
            Title = L("partition.pickImage", "Select an image for ") + part.Name,
            Filter = "Image files (*.img;*.bin)|*.img;*.bin|All files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_s.Settings.Current.LastImageFolder ?? "")
                ? _s.Settings.Current.LastImageFolder : null
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var file = dialog.FileName;
        try
        {
            PartitionWriteGuard.EnsureWritableImage(file, allowSparse: false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(_s.Localization.Format("partition.manualUnsafe",
                    "This file cannot be written as a raw partition image:\n{0}", ex.Message),
                L("op.writePartition", "Write partition"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        var confirmText = _s.Localization.Format("partition.writeConfirm",
            "Write {0} to partition {1}?\n\nLUN: {2}\nOffset: {3}\nSize: {4}\n\nA wrong image can hard-brick the phone.",
            file, part.Name, part.Lun, part.StartSector, part.SizeText);
        if (!ConfirmPartitionWrite(part, L("op.writePartition", "Write partition"), confirmText))
            return Task.CompletedTask;
        return ExecuteAsync(L("op.writePartition", "Write partition"), async ct =>
        {
            var model = RequireModel();
            var session = await OpenEdlSessionAsync(model, ct);
            var current = await _s.Operations.ResolveCurrentPartitionAsync(session, part, ct);
            var identity = CaptureOperationIdentity(session);
            await _s.Operations.WriteUserPartitionAsync(session, model, current, file, ct, identity);
            PartitionStatus = L("partition.writeDone", "Written: ") + current.Name;
            MessageBox.Show(L("partition.rebootHint", "Partition written. Reboot the phone to apply the change."),
                L("op.writePartition", "Write partition"), MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    private void ScheduleAutoAnalysis()
    {
        _autoAnalysisCts?.Cancel();
        var cts = new CancellationTokenSource();
        _autoAnalysisCts = cts;
        _ = AutoAnalyzeAfterDelayAsync(cts);
    }

    private async Task AutoAnalyzeAfterDelayAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(550, cts.Token);
            var image = ManualPartitionImage.Trim().Trim('"');
            if (image.Length == 0) return;
            string full;
            try { full = Path.GetFullPath(image); }
            catch { return; }
            if (!File.Exists(full) || Partitions.Count == 0 || SelectedModel is null)
            {
                if (Partitions.Count == 0)
                    SetStatus(L("analysis.loadGptFirst",
                        "Read the live partition table first, so candidates are based on the current GPT."));
                return;
            }
            IsAnalyzingImage = true;
            try
            {
                SetStatus(L("analysis.autoRunning",
                    "Detecting the image type and building candidates from the current GPT..."));
                var analysis = await _s.ImageAnalyzer.AnalyzeAsync(full, Partitions.ToList(),
                    SelectedModel, cts.Token);
                if (cts.IsCancellationRequested) return;
                var current = ManualPartitionImage.Trim().Trim('"');
                if (!File.Exists(current)
                    || !Path.GetFullPath(current).Equals(full, StringComparison.OrdinalIgnoreCase))
                    return;
                PartitionAnalysis = analysis;
                _analysisGptFingerprint = _partitionMapFingerprint
                                          ?? ComputePartitionFingerprint(Partitions);
                SetStatus(analysis.Candidates.Count == 0
                    ? L("analysis.noCandidate", "No safe GPT candidate was found.")
                    : _s.Localization.Format("analysis.done",
                        "Analysis finished: {0} candidate(s).", analysis.Candidates.Count));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message);
            }
            finally
            {
                IsAnalyzingImage = false;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_autoAnalysisCts, cts)) _autoAnalysisCts = null;
            cts.Dispose();
        }
    }

    public Task AnalyzePartitionImageAsync()
    {
        _autoAnalysisCts?.Cancel();
        var image = ManualPartitionImage.Trim().Trim('"');
        if (image.Length == 0)
        {
            MessageBox.Show(L("partition.manualMissingImage",
                    "Select an image file or enter its full path."),
                L("analysis.title", "Analyze image"), MessageBoxButton.OK,
                MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        string fullPath;
        try { fullPath = Path.GetFullPath(image); }
        catch
        {
            MessageBox.Show(L("partition.manualMissingImage",
                    "Select an image file or enter its full path."),
                L("analysis.title", "Analyze image"), MessageBoxButton.OK,
                MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        if (!File.Exists(fullPath))
        {
            MessageBox.Show(_s.Localization.Format("partition.manualImageNotFound",
                    "Image file not found:\n{0}", fullPath),
                L("analysis.title", "Analyze image"), MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        if (Partitions.Count == 0)
        {
            MessageBox.Show(L("analysis.loadGptFirst",
                    "Read the live partition table first, so candidates are based on the current GPT."),
                L("analysis.title", "Analyze image"), MessageBoxButton.OK,
                MessageBoxImage.Information);
            return Task.CompletedTask;
        }

        return ExecuteAsync(L("analysis.title", "Analyze image"), async ct =>
        {
            var model = RequireModel();
            IsAnalyzingImage = true;
            try
            {
                SetStatus(L("analysis.running", "Analyzing the image header and live GPT..."));
                var analysis = await _s.ImageAnalyzer.AnalyzeAsync(fullPath, Partitions.ToList(),
                    model, ct);
                PartitionAnalysis = analysis;
                _analysisGptFingerprint = _partitionMapFingerprint
                                          ?? ComputePartitionFingerprint(Partitions);
                _s.Settings.Current.LastImageFolder = Path.GetDirectoryName(fullPath);
                _s.Settings.Save();
                PartitionStatus = analysis.Candidates.Count == 0
                    ? L("analysis.noCandidate", "No safe GPT candidate was found.")
                    : _s.Localization.Format("analysis.done", "Analysis finished: {0} candidate(s).",
                        analysis.Candidates.Count);
            }
            finally
            {
                IsAnalyzingImage = false;
            }
        });
    }

    public void UsePartitionCandidate(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return;
        if (PartitionAnalysis is not { } analysis
            || !analysis.Candidates.Any(c => c.Label.Equals(label, StringComparison.Ordinal)))
            return;
        if (!IsAnalysisCurrent(analysis, out var reason))
        {
            InvalidateAnalysis();
            MessageBox.Show(reason, L("analysis.title", "Analyze image"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ManualPartitionName = label;
        SetStatus(_s.Localization.Format("analysis.applied",
            "Candidate {0} copied to the partition name field. Nothing was written.", label));
    }

    private bool IsAnalysisCurrent(PartitionImageAnalysis analysis, out string reason)
    {
        reason = "";
        var image = ManualPartitionImage.Trim().Trim('"');
        if (image.Length == 0 || !File.Exists(image))
        {
            reason = L("analysis.imageChanged",
                "The image file changed or disappeared after the analysis. Analyze it again.");
            return false;
        }
        var full = Path.GetFullPath(image);
        if (!Path.GetFullPath(analysis.SourcePath).Equals(full, StringComparison.OrdinalIgnoreCase)
            || analysis.FileFingerprint is not { } fingerprint
            || !fingerprint.Matches(full))
        {
            reason = L("analysis.imageChanged",
                "The image file changed after the analysis. Analyze it again before using a candidate.");
            return false;
        }
        var gpt = _partitionMapFingerprint ?? ComputePartitionFingerprint(Partitions);
        if (_analysisGptFingerprint is not null
            && !_analysisGptFingerprint.Equals(gpt, StringComparison.Ordinal))
        {
            reason = L("analysis.gptChanged",
                "The live GPT changed after the image analysis. The suggestion is stale. " +
                "Read the partition table and analyze the image again.");
            return false;
        }
        return true;
    }

    private void InvalidateAnalysis()
    {
        PartitionAnalysis = null;
        _analysisGptFingerprint = null;
    }

    private static string ComputePartitionFingerprint(IEnumerable<PartitionLocation> partitions)
    {
        var text = string.Join('\n', partitions
            .OrderBy(p => p.Lun)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"{p.Lun}|{p.Name}|{p.StartSector}|{p.SectorCount}|{p.SectorSize}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    public void BrowseManualPartitionImage()
    {
        var dialog = new OpenFileDialog
        {
            Title = L("partition.manualPickImage", "Select an image for the partition"),
            Filter = "Image files (*.img;*.bin)|*.img;*.bin|All files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_s.Settings.Current.LastImageFolder ?? "")
                ? _s.Settings.Current.LastImageFolder : null
        };
        if (dialog.ShowDialog() != true) return;
        ManualPartitionImage = dialog.FileName;
        PartitionAnalysis = null;
        _analysisGptFingerprint = null;
        _s.Settings.Current.LastImageFolder = Path.GetDirectoryName(dialog.FileName);
        _s.Settings.Save();
    }

    public Task WriteManualPartitionAsync()
    {
        _autoAnalysisCts?.Cancel();
        var requestedName = ManualPartitionName.Trim();
        var image = ManualPartitionImage.Trim().Trim('"');
        if (requestedName.Length == 0)
        {
            MessageBox.Show(L("partition.manualMissingName",
                    "Enter the exact partition name, for example vendor_a or vendor_b."),
                L("partition.manualTitle", "Flash a single partition"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        if (requestedName.Any(char.IsWhiteSpace))
        {
            MessageBox.Show(L("partition.manualBadName",
                    "The partition name cannot contain spaces. Enter the exact GPT label, for example vendor_a."),
                L("partition.manualTitle", "Flash a single partition"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        if (image.Length == 0)
        {
            MessageBox.Show(L("partition.manualMissingImage",
                    "Select an image file or enter its full path."),
                L("partition.manualTitle", "Flash a single partition"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }

        string fullPath;
        try { fullPath = Path.GetFullPath(image); }
        catch
        {
            MessageBox.Show(L("partition.manualMissingImage",
                    "Select an image file or enter its full path."),
                L("partition.manualTitle", "Flash a single partition"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        if (!File.Exists(fullPath))
        {
            MessageBox.Show(_s.Localization.Format("partition.manualImageNotFound",
                    "Image file not found:\n{0}", fullPath),
                L("partition.manualTitle", "Flash a single partition"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        var imageInfo = new FileInfo(fullPath);
        var isSparse = EdlService.IsSparse(fullPath);
        long imageSize;
        if (isSparse)
        {
            try { imageSize = SparseImage.GetDeclaredExpandedSize(fullPath); }
            catch (Exception ex)
            {
                MessageBox.Show(_s.Localization.Format("partition.manualSparse",
                        "The sparse image is invalid:\n{0}", ex.Message),
                    L("partition.manualTitle", "Flash a single partition"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return Task.CompletedTask;
            }
        }
        else imageSize = imageInfo.Length;
        if (imageSize == 0)
        {
            MessageBox.Show(L("partition.manualEmptyImage", "The selected image is empty."),
                L("partition.manualTitle", "Flash a single partition"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        try
        {
            PartitionWriteGuard.EnsureWritableImage(fullPath, allowSparse: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(_s.Localization.Format("partition.manualUnsafe",
                    "This file cannot be written as a raw partition image:\n{0}", ex.Message),
                L("partition.manualTitle", "Flash a single partition"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }

        if (PartitionAnalysis is { } analyzed
            && !IsAnalysisCurrent(analyzed, out var staleReason))
        {
            InvalidateAnalysis();
            MessageBox.Show(staleReason, L("partition.manualTitle", "Flash a single partition"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }

        return ExecuteAsync(L("partition.manualTitle", "Flash a single partition"), async ct =>
        {
            var model = RequireModel();
            var session = await OpenEdlSessionAsync(model, ct);
            SetStatus(L("partition.manualReading", "Reading the live partition table..."));
            var tables = await _s.Operations.ReadPartitionMapAsync(session, ct);
            if (_analysisGptFingerprint is not null)
            {
                var liveFingerprint = ComputePartitionFingerprint(
                    tables.SelectMany(t => t.Partitions));
                if (!_analysisGptFingerprint.Equals(liveFingerprint, StringComparison.Ordinal))
                    throw new InvalidOperationException(L("analysis.gptChanged",
                        "The live GPT changed after the image analysis. The suggestion is stale. " +
                        "Read the partition table and analyze the image again."));
            }
            var part = ToolboxOperations.FindPartition(tables, requestedName)
                ?? throw new InvalidOperationException(_s.Localization.Format(
                    "partition.manualNotFound",
                    "Partition '{0}' was not found in the live GPT. Enter the exact name with its slot, for example vendor_a or vendor_b.",
                    requestedName));
            if (part.Name.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase)
                || part.Name.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(L("partition.manualGptRefused",
                    "Writing the GPT through the manual partition flow is not allowed. Use the dedicated GPT or slot tools."));
            if (imageSize > part.SizeBytes)
                throw new InvalidOperationException(_s.Localization.Format(
                    "partition.manualTooLarge",
                    "Image is {0} bytes, but partition {1} is only {2} bytes. Choose a smaller image or the correct partition.",
                    imageSize, part.Name, part.SizeBytes));
            if (isSparse)
            {
                SetStatus(L("partition.manualValidatingSparse",
                    "Validating the sparse image within the target partition limit..."));
                SparseImageInfo sparseInfo;
                try
                {
                    sparseInfo = await Task.Run(
                        () => SparseImage.Validate(fullPath, ct, part.SizeBytes), ct);
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidOperationException(_s.Localization.Format(
                        "partition.manualSparse",
                        "The sparse image is invalid:\n{0}", ex.Message), ex);
                }
                imageSize = sparseInfo.ExpandedSize;
            }

            var confirmText = _s.Localization.Format("partition.manualConfirm",
                "Write {0} to partition {1}?\n\nLUN: {2}\nStart sector: {3}\nPartition size: {4}\nImage size: {5} bytes\n\nA complete pre-write backup of the partition will be created first. A wrong image can hard-brick the phone.",
                Path.GetFileName(fullPath), part.Name, part.Lun, part.StartSector, part.SizeText, imageSize);
            if (isSparse)
                confirmText += "\n\n" + _s.Localization.Format("partition.manualSparseExpanded",
                    "The sparse image will be expanded to {0} bytes before writing.", imageSize);
            if (imageSize < part.SizeBytes)
                confirmText += "\n\n" + L("partition.manualPartialWarning",
                    "The image is smaller than the partition. It will be written at the start; the remaining bytes will stay unchanged.");
            if (PartitionAnalysis is { } currentAnalysis
                && !IsAnalysisCurrent(currentAnalysis, out var changedReason))
                throw new InvalidOperationException(changedReason);
            if (!ConfirmPartitionWrite(part, L("op.writePartition", "Write partition"), confirmText))
                throw new OperationCanceledException();
            if (PartitionAnalysis is { } confirmedAnalysis
                && !IsAnalysisCurrent(confirmedAnalysis, out var confirmedReason))
                throw new InvalidOperationException(confirmedReason);

            var identity = CaptureOperationIdentity(session);
            await _s.Operations.WriteManualPartitionAsync(session, model, part, fullPath, ct, identity);
            _s.Settings.Current.LastImageFolder = Path.GetDirectoryName(fullPath);
            _s.Settings.Save();
            ManualPartitionName = part.Name;
            PartitionStatus = L("partition.writeDone", "Written: ") + part.Name;
            MessageBox.Show(L("partition.rebootHint", "Partition written. Reboot the phone to apply the change."),
                L("op.writePartition", "Write partition"), MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    public Task FlashRecoveryAsync(bool injectIntoBoot) => ExecuteAsync(
        injectIntoBoot ? L("op.injectRecovery", "Inject TWRP into boot") : L("op.flashRecovery", "Flash recovery"),
        async ct =>
        {
            var model = RequireModel();
            var dialog = new OpenFileDialog
            {
                Title = L("recovery.pick", "Select a TWRP/recovery image"),
                Filter = "Images (*.img)|*.img|All files (*.*)|*.*",
                InitialDirectory = Directory.Exists(_s.Settings.Current.LastImageFolder ?? "")
                    ? _s.Settings.Current.LastImageFolder : null
            };
            if (dialog.ShowDialog() != true) return;
            var image = dialog.FileName;
            _s.Settings.Current.LastRecoveryImage = image;
            _s.Settings.Current.LastImageFolder = Path.GetDirectoryName(image);
            _s.Settings.Save();
            if (!Confirm(L("recovery.confirmTitle", "Flash recovery"),
                    L("recovery.confirmText",
                        "The current boot/recovery partition will be backed up first. The bootloader must be unlocked.\n\nContinue?"),
                    destructive: true))
                return;
            var session = await OpenEdlSessionAsync(model, ct);
            var slot = await ResolveBootSlotAsync(model, ct, session);
            await _s.Operations.FlashRecoveryAsync(session, model, slot, image, injectIntoBoot, ct);
            await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
            MessageBox.Show(L("recovery.done", "Recovery operation completed. Reboot to recovery manually if needed."),
                L("op.flashRecovery", "Flash recovery"), MessageBoxButton.OK, MessageBoxImage.Information);
        });

    public Task BootRecoveryFastbootAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = L("recovery.pick", "Select a TWRP/recovery image"),
            Filter = "Images (*.img)|*.img|All files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_s.Settings.Current.LastImageFolder ?? "")
                ? _s.Settings.Current.LastImageFolder : null
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var image = dialog.FileName;
        return ExecuteAsync(L("op.bootRecovery", "Temporarily boot recovery"), async ct =>
        {
            var serial = await RequireFastbootAsync(ct);
            await _s.Fastboot.BootAsync(serial, image, ct);
            MessageBox.Show(L("recovery.booted", "The recovery image was sent. Check the phone screen."),
                L("op.bootRecovery", "Temporarily boot recovery"), MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    public void BrowseBootImage()
    {
        var dialog = new OpenFileDialog
        {
            Title = L("root.pickBoot", "Select a boot/init_boot image"),
            Filter = "Images (*.img)|*.img|All files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_s.Settings.Current.LastImageFolder ?? "")
                ? _s.Settings.Current.LastImageFolder : null
        };
        if (dialog.ShowDialog() != true) return;
        BootImagePath = dialog.FileName;
        _s.Settings.Current.LastImageFolder = Path.GetDirectoryName(dialog.FileName);
        _s.Settings.Save();
    }

    public void BrowseMagiskApk()
    {
        var dialog = new OpenFileDialog
        {
            Title = L("root.pickMagisk", "Select the Magisk APK"),
            Filter = "Android packages (*.apk)|*.apk|All files (*.*)|*.*",
            InitialDirectory = File.Exists(MagiskApkPath) ? Path.GetDirectoryName(MagiskApkPath) : null
        };
        if (dialog.ShowDialog() != true) return;
        MagiskApkPath = dialog.FileName;
        _s.Settings.Current.MagiskApk = dialog.FileName;
        _s.Settings.Save();
    }

    public void BrowseFlashSource()
    {
        var dialog = new OpenFolderDialog { Title = L("flash.pickFolder", "Select a firmware folder") };
        if (dialog.ShowDialog() == true)
        {
            FlashSource = dialog.FolderName;
            return;
        }
        var file = new OpenFileDialog
        {
            Title = L("flash.pickZip", "Select a firmware ZIP/7z"),
            Filter = "Firmware packages (*.zip;*.7z)|*.zip;*.7z|All files (*.*)|*.*"
        };
        if (file.ShowDialog() == true) FlashSource = file.FileName;
    }

    public Task ReadBootViaAdbAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = L("root.saveBoot", "Save boot image"),
            Filter = "Raw image (*.img)|*.img",
            FileName = (SelectedModel?.BootPartition ?? "boot") + ".img",
            InitialDirectory = Directory.Exists(BackupFolder) ? BackupFolder : null
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var output = dialog.FileName;
        return ExecuteAsync(L("root.readBoot", "Read boot image"), async ct =>
        {
            var model = RequireModel();
            var adb = await RequireAdbAsync(model, ct);
            var slot = await _s.Adb.GetSlotAsync(adb.Serial, ct) ?? Slot;
            if (model.IsAB && slot is not ("a" or "b"))
                throw new InvalidOperationException(L("unlock.slotUnknown",
                    "Could not determine the active slot. Refusing to read the boot partition."));
            var partition = model.BootPartition + (model.IsAB ? "_" + slot : "");
            SetStatus(L("root.readingBoot", "Reading ") + partition + " via ADB (root required)...");
            await _s.Adb.ReadPartitionToFileAsync(adb.Serial, partition, output, ct);
            BootImagePath = output;
            _s.Settings.Current.LastImageFolder = Path.GetDirectoryName(output);
            _s.Settings.Save();
        });
    }

    public Task ReadBootViaEdlAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = L("root.saveBoot", "Save boot image"),
            Filter = "Raw image (*.img)|*.img",
            FileName = (SelectedModel?.BootPartition ?? "boot") + "_edl.img",
            InitialDirectory = Directory.Exists(BackupFolder) ? BackupFolder : null
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var output = dialog.FileName;
        return ExecuteAsync(L("root.readBoot", "Read boot image"), async ct =>
        {
            var model = RequireModel();
            var session = await OpenEdlSessionAsync(model, ct);
            var tables = await _s.Operations.ReadPartitionMapAsync(session, ct);
            var slot = string.IsNullOrWhiteSpace(Device.Slot) ? Slot : Device.Slot;
            var boot = ToolboxOperations.FindPartition(tables,
                           model.BootPartition + "_" + slot, model.BootPartition)
                       ?? ToolboxOperations.FindPartition(tables, model.BootPartition)
                       ?? throw new InvalidOperationException(L("root.noBoot", "Boot partition not found."));
            await _s.Edl.ReadPartitionAsync(session.Port, session.Memory, boot.Name, boot.Lun,
                boot.StartSector, boot.SectorCount, output, session.WorkDirectory, ct);
            BootImagePath = output;
            _s.Settings.Current.LastImageFolder = Path.GetDirectoryName(output);
            _s.Settings.Save();
        });
    }

    private async Task<bool> IsLegacySarDeviceAsync(CancellationToken ct)
    {
        if (!Device.IsAdb)
        {
            _s.Log.Info("magisk",
                "No ADB device connected. The legacy-SAR kernel patch is disabled (conservative default).");
            return false;
        }

        try
        {
            var sdk = (await _s.Adb.GetPropAsync(Device.Serial, "ro.build.version.sdk", ct)).Trim();
            var systemRoot = (await _s.Adb.GetPropAsync(Device.Serial, "ro.build.system_root_image", ct)).Trim();
            var dynamicPartitions = (await _s.Adb.GetPropAsync(Device.Serial, "ro.boot.dynamic_partitions", ct)).Trim();

            // Matches Magisk's legacy-SAR definition closely enough for an offline patcher:
            // Android 9 system-as-root without dynamic partitions. Anything newer keeps the
            // original skip_initramfs string and is never hex-patched here.
            var legacy = sdk == "28"
                         && systemRoot.Equals("true", StringComparison.OrdinalIgnoreCase)
                         && !dynamicPartitions.Equals("true", StringComparison.OrdinalIgnoreCase);
            _s.Log.Info("magisk",
                $"Legacy SAR detection: sdk={sdk}, system_root_image={systemRoot}, " +
                $"dynamic_partitions={dynamicPartitions} -> {legacy}");
            return legacy;
        }
        catch (Exception ex)
        {
            _s.Log.Warn("magisk",
                "Could not query legacy-SAR properties; keeping the kernel unchanged. " + ex.Message);
            return false;
        }
    }

    public Task PatchBootAsync() => ExecuteAsync(L("op.patchBoot", "Patch boot with Magisk"), async ct =>
    {
        var model = RequireModel();
        if (!File.Exists(BootImagePath))
            throw new InvalidOperationException(L("root.needBoot", "Select a boot image first."));
        if (!File.Exists(MagiskApkPath))
            throw new InvalidOperationException(L("root.needMagisk", "Select the Magisk APK first."));
        var folder = Directory.Exists(BackupFolder) ? BackupFolder : _s.Paths.BackupRoot;
        var output = Path.Combine(folder, $"{model.Product}_{model.BootPartition}_magisk_{DateTime.Now:yyyyMMdd_HHmmss}.img");
        var legacySar = await IsLegacySarDeviceAsync(ct);
        PatchedBootPath = await _s.Magisk.PatchBootAsync(BootImagePath, MagiskApkPath, output,
            legacySar: legacySar, ct: ct);
        SetStatus(L("root.patched", "Patched image created: ") + output);
        MessageBox.Show(L("root.patchedHint",
                "The patched image is ready. Flash it to the boot/init_boot partition using fastboot, EDL, or ADB root."),
            L("op.patchBoot", "Patch boot with Magisk"), MessageBoxButton.OK, MessageBoxImage.Information);
    });

    public Task FlashPatchedBootAsync(string method) => ExecuteAsync(
        L("op.flashBoot", "Flash patched boot"), async ct =>
        {
            var model = RequireModel();
            if (!File.Exists(PatchedBootPath))
                throw new InvalidOperationException(L("root.needPatched", "Patch a boot image first."));
            var slot = method == "edl" ? "" : await ResolveBootSlotAsync(model, ct);
            var partition = model.BootPartition + (model.IsAB && slot.Length > 0 ? "_" + slot : "");
            if (!Confirm(L("root.flashConfirmTitle", "Flash patched boot"),
                    _s.Localization.Format("root.flashConfirm",
                        "Flash {0} to the {1} partition?\n\nA wrong boot image can prevent the phone from booting. The original image should be backed up.",
                        Path.GetFileName(PatchedBootPath), partition), destructive: true))
                return;

            switch (method)
            {
                case "fastboot":
                {
                    var serial = await RequireFastbootAsync(ct, bootloaderOnly: true);
                    await RequireFastbootProductAsync(serial, model, ct);
                    await RequireFastbootUnlockedAsync(serial, ct);
                    var backupFolder = Directory.Exists(BackupFolder)
                        ? Path.Combine(BackupFolder, "boot-backups")
                        : Path.Combine(_s.Paths.BackupRoot, "boot-backups");
                    Directory.CreateDirectory(backupFolder);
                    var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    var backup = Path.Combine(backupFolder, $"{partition}_{stamp}.img");
                    SetStatus(L("root.backupBoot", "Backing up the current boot image..."));
                    await _s.Fastboot.FetchAsync(serial, partition, backup, ct);
                    var backupBytes = await File.ReadAllBytesAsync(backup, ct);
                    var backupHash = Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(backupBytes));
                    await File.WriteAllTextAsync(backup + ".sha256", backupHash + Environment.NewLine, ct);
                    _s.Log.Info("root", "Boot backup: " + backup);

                    await _s.Fastboot.FlashAsync(serial, partition, PatchedBootPath, ct);
                    var verify = Path.Combine(backupFolder,
                        $"{partition}_verify_{Guid.NewGuid():N}.img");
                    try
                    {
                        await _s.Fastboot.FetchAsync(serial, partition, verify, ct);
                        var verifyBytes = await File.ReadAllBytesAsync(verify, ct);
                        var verifyHash = Convert.ToHexString(
                            System.Security.Cryptography.SHA256.HashData(verifyBytes));
                        var imageHash = Convert.ToHexString(
                            System.Security.Cryptography.SHA256.HashData(
                                await File.ReadAllBytesAsync(PatchedBootPath, ct)));
                        if (!verifyHash.Equals(imageHash, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException(
                                "The boot partition readback does not match the patched image. " +
                                "The original is backed up at " + backup);
                    }
                    finally
                    {
                        try { if (File.Exists(verify)) File.Delete(verify); } catch { }
                    }
                    break;
                }
                case "adb":
                {
                    var adb = await RequireAdbAsync(model, ct, requireRoot: true);
                    var locked = (await _s.Adb.GetPropAsync(adb.Serial, "ro.boot.flash.locked", ct)).Trim();
                    if (locked == "1")
                        throw new InvalidOperationException(
                            "ADB reports that the bootloader is locked. Unlocking erases all data. " +
                            "A patched boot image will not start on a locked bootloader. Refusing to flash it.");
                    if (locked != "0" && adb.BootloaderUnlocked != true)
                        throw new InvalidOperationException(
                            "The bootloader lock state could not be verified over ADB. Refusing to flash a patched boot image. " +
                            "Use fastboot or EDL after confirming the bootloader is unlocked.");
                    await _s.Adb.WritePartitionFromFileAsync(adb.Serial, partition, PatchedBootPath, ct);
                    break;
                }
                default:
                {
                    if (Device.BootloaderUnlocked is false)
                        throw new InvalidOperationException(
                            "The connected device reports a locked bootloader. A patched boot image will not start. " +
                            "Unlock the bootloader first; EDL flashing does not make a locked bootloader accept a patched image.");
                    var session = await OpenEdlSessionAsync(model, ct);
                    slot = await ResolveBootSlotAsync(model, ct, session);
                    await _s.Operations.FlashBootAsync(session, model, PatchedBootPath, slot, ct);
                    await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
                    break;
                }
            }
            MessageBox.Show(L("root.flashDone", "The boot image was flashed. Reboot the phone to start Magisk."),
                L("op.flashBoot", "Flash patched boot"), MessageBoxButton.OK, MessageBoxImage.Information);
        });

    private async Task<string> ResolveBootSlotAsync(ToolboxModel model, CancellationToken ct,
        EdlSession? edlSession = null)
    {
        if (!model.IsAB) return "";
        if (Device.IsAdb)
        {
            var fromAdb = await _s.Adb.GetSlotAsync(Device.Serial, ct);
            if (fromAdb is "a" or "b")
            {
                Slot = fromAdb;
                return fromAdb;
            }
        }
        if (Device.IsFastboot)
        {
            var current = await _s.Fastboot.GetVarAsync(Device.Serial, "current-slot", ct);
            if (current is "a" or "b")
            {
                Slot = current;
                return current;
            }
        }
        if (edlSession is not null)
        {
            var fromEdl = await _s.Operations.GetCurrentSlotEdlAsync(edlSession, ct);
            if (fromEdl is "a" or "b")
            {
                Slot = fromEdl;
                return fromEdl;
            }
        }
        throw new InvalidOperationException(L("unlock.slotUnknown",
            "Could not determine the active slot from a live device. Refusing to write a boot/recovery partition."));
    }

    public Task InstallMagiskApkAsync() => ExecuteAsync(L("op.installMagisk", "Install Magisk APK"), async ct =>
    {
        var adb = await RequireAdbAsync(null, ct);
        if (!File.Exists(MagiskApkPath))
            throw new FileNotFoundException("Magisk APK not found", MagiskApkPath);
        var result = await _s.Process.RunAsync(_s.Paths.Tool("adb.exe"),
            ["-s", adb.Serial, "install", "-r", MagiskApkPath], source: "adb-install",
            timeout: TimeSpan.FromMinutes(5), cancellationToken: ct);
        if (!result.Success)
            throw new InvalidOperationException("ADB install failed.\n" + result.Combined);
        MessageBox.Show(L("root.magiskInstalled",
                "Magisk was installed. Open the app and complete the additional setup."),
            L("op.installMagisk", "Install Magisk APK"), MessageBoxButton.OK, MessageBoxImage.Information);
    });

    public Task DetectSlotAsync() => ExecuteAsync(L("op.detectSlot", "Detect current slot"), async ct =>
    {
        var snapshot = await _s.Detector.DetectAsync(ct);
        Device = snapshot;
        string? slot = null;
        if (snapshot.IsAdb) slot = await _s.Adb.GetSlotAsync(snapshot.Serial, ct) ?? snapshot.Slot;
        else if (snapshot.IsFastboot) slot = snapshot.FastbootSlot;
        else if (snapshot.Mode == DeviceMode.Edl)
        {
            var model = RequireModel();
            var session = await OpenEdlSessionAsync(model, ct);
            slot = await _s.Operations.GetCurrentSlotEdlAsync(session, ct);
        }
        else if (!string.IsNullOrWhiteSpace(snapshot.Slot)) slot = snapshot.Slot;

        if (string.IsNullOrWhiteSpace(slot))
            throw new InvalidOperationException(L("slot.notDetected", "Could not determine the active slot."));
        Slot = slot;
        TargetSlot = slot;
        SetStatus(L("slot.detected", "Active slot: ") + slot);
    });

    public Task ApplySlotAsync() => ExecuteAsync(L("op.setSlot", "Switch active slot"), async ct =>
    {
        var target = TargetSlot;
        if (target is not ("a" or "b"))
            throw new InvalidOperationException(L("slot.pickTarget", "Select slot A or B."));
        if (!Confirm(L("op.setSlot", "Switch active slot"),
                _s.Localization.Format("slot.confirm", "Make slot {0} the active boot slot?", target),
                destructive: false))
            return;

        var snapshot = await _s.Detector.DetectAsync(ct);
        Device = snapshot;
        if (snapshot.IsFastboot)
        {
            var model = RequireModel();
            if (!model.IsAB)
                throw new InvalidOperationException(L("slot.notAb",
                    "This model is not A/B. The active slot cannot be changed."));
            await RequireFastbootProductAsync(snapshot.Serial, model, ct);
            await _s.Fastboot.SetActiveAsync(snapshot.Serial, target, ct);
            var current = await _s.Fastboot.GetVarAsync(snapshot.Serial, "current-slot", ct);
            if (current is not ("a" or "b") || !current.Equals(target, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Fastboot reported active slot '{current}' instead of '{target}'.");
        }
        else if (snapshot.IsAdb)
        {
            var model = RequireModel();
            if (!model.IsAB)
                throw new InvalidOperationException(L("slot.notAb",
                    "This model is not A/B. The active slot cannot be changed."));
            await _s.Adb.EnsureRootAsync(snapshot.Serial, ct);
            await RequireAdbProductAsync(snapshot.Serial, model, ct);

            var bootctl = _s.Paths.Tool("bootctl");
            var remote = "/data/local/tmp/bootctl";
            await _s.Adb.PushAsync(snapshot.Serial, bootctl, remote, ct);
            var value = target == "a" ? 0 : 1;
            var result = await _s.Adb.ShellAsync(snapshot.Serial,
                $"su -c \"chmod 755 {remote} && {remote} set-active-boot-slot {value}\"", ct,
                TimeSpan.FromSeconds(30));
            if (!result.Success)
                throw new InvalidOperationException("bootctl failed; the active slot was not changed.\n"
                    + result.Combined);

            await _s.Adb.RebootAsync(snapshot.Serial, "", ct);
            try
            {
                var rebooted = await _s.Detector.WaitForModeAsync(
                    new HashSet<DeviceMode> { DeviceMode.Adb, DeviceMode.AdbRecovery },
                    TimeSpan.FromSeconds(90), ct);
                Device = rebooted;
                var actual = await _s.Adb.GetSlotAsync(rebooted.Serial, ct);
                if (!string.Equals(actual, target, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"The phone rebooted with slot '{actual ?? "unknown"}', expected '{target}'.");
                SetStatus(_s.Localization.Format(
                    "slot.doneVerified", "Active slot set to {0} and verified after reboot.", target));
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    "The slot command was sent, but the phone did not return to ADB in time. " +
                    "The slot could not be verified. Do not assume the switch succeeded.");
            }
        }
        else if (snapshot.Mode == DeviceMode.Edl)
        {
            var model = RequireModel();
            var session = await OpenEdlSessionAsync(model, ct);
            if (!model.IsAB)
                throw new InvalidOperationException(L("slot.notAb",
                    "This model is not A/B. The active slot cannot be changed."));
            await _s.Operations.SetSlotEdlAsync(session, model, target, ct);
            await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
        }
        else
        {
            throw new InvalidOperationException(L("slot.needMode",
                "Connect the phone in Android, fastboot, or EDL mode to switch slots."));
        }
        Slot = target;
        SetStatus(_s.Localization.Format("slot.done", "Active slot set to {0}.", target));
    });

    public Task EnableDiagAsync() => ExecuteAsync(L("op.enableDiag", "Enable diagnostic mode"), async ct =>
    {
        var adb = await RequireAdbAsync(null, ct, requireRoot: true);
        var adbContainer = _s.Detector.GetUsbContainerForSerial(adb.Serial.Trim())
            ?? throw new InvalidOperationException(
                "Windows did not expose a USB PnP container for the ADB target. " +
                "The diagnostic port cannot be bound to this phone; refusing to guess.");
        SetStatus(L("qcn.enabling", "Switching USB to diagnostic mode..."));
        await _s.Adb.ShellAsync(adb.Serial, "su -c 'setprop sys.usb.config diag,adb'", ct,
            TimeSpan.FromSeconds(30));
        for (var i = 0; i < 20; i++)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = _s.Detector.GetPorts()
                .Where(p => p.IsDiag && p.HasComPort
                            && p.MappingSource is not ("ambiguous" or "none" or ""))
                .ToList();
            var matched = candidates
                .Where(p => p.ContainerId.Equals(adbContainer, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matched.Count == 1)
            {
                SelectedPort = matched[0];
                SetStatus(L("qcn.diagReady", "Diagnostic port: ") + matched[0].Name);
                return;
            }
            if (matched.Count > 1)
                throw new InvalidOperationException(
                    "More than one diagnostic COM port claims the same USB container as the " +
                    "ADB target. Refusing to guess which port to use.");
            await Task.Delay(1000, ct);
        }
        throw new TimeoutException(L("qcn.diagTimeout",
            "The diagnostic port did not appear. Reconnect USB and check the Qualcomm driver."));
    });

    public Task QcnBackupAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = L("qcn.save", "Save QCN backup"),
            Filter = "QCN backup (*.qcn)|*.qcn|All files (*.*)|*.*",
            FileName = $"qcn_{DateTime.Now:yyyyMMdd_HHmmss}.qcn",
            InitialDirectory = Directory.Exists(BackupFolder) ? BackupFolder : null
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var file = dialog.FileName;
        return ExecuteAsync(L("op.qcnBackup", "QCN backup"), async ct =>
        {
            var model = RequireModel();
            var identity = await GetQcnIdentityAsync(model,
                SelectedPort is { IsDiag: true } selected ? selected : null, ct);
            var port = RequireDiagPort();
            await _s.Qcn.BackupAsync(port, file, identity, ct);
            _s.Settings.Current.LastQcnFolder = Path.GetDirectoryName(file);
            _s.Settings.Save();
        });
    }

    public Task QcnRestoreAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = L("qcn.open", "Select a QCN backup"),
            Filter = "QCN backup (*.qcn)|*.qcn|All files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_s.Settings.Current.LastQcnFolder ?? "")
                ? _s.Settings.Current.LastQcnFolder : null
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var file = dialog.FileName;
        if (!Confirm(L("qcn.restoreTitle", "Restore QCN"),
                L("qcn.restoreText",
                    "Writing QCN data changes modem calibration and IMEI-related settings. Use only a backup from this exact phone.\n\nContinue?"),
                destructive: true))
            return Task.CompletedTask;
        return ExecuteAsync(L("op.qcnRestore", "QCN restore"), async ct =>
        {
            var model = RequireModel();
            var identity = await GetQcnIdentityAsync(model,
                SelectedPort is { IsDiag: true } selected ? selected : null, ct);
            var port = RequireDiagPort();
            var rollbackFolder = Directory.Exists(_s.Settings.Current.BackupFolder)
                ? _s.Settings.Current.BackupFolder
                : _s.Paths.BackupRoot;
            Directory.CreateDirectory(rollbackFolder);
            var rollback = Path.Combine(rollbackFolder,
                $"qcn_rollback_{DateTime.Now:yyyyMMdd_HHmmss}.qcn");
            SetStatus(L("qcn.backupBeforeRestore", "Saving the current QCN before restore..."));
            await _s.Qcn.BackupAsync(port, rollback, identity, ct);
            _s.Log.Info("qcn", "Pre-restore QCN backup: " + rollback);

            var target = await RevalidateQcnTargetAsync(model, identity, ct);
            port = target.DiagPort;
            identity = target.Identity;
            QcnTargetVerifier verifier = (_, expected, token) =>
                RevalidateQcnTargetAsync(model, expected, token);

            QcnRestoreResult result;
            try
            {
                result = await _s.Qcn.RestoreAsync(port, file,
                    new QcnRestoreOptions(identity, AllowUnverifiedImport: false, rollback,
                        TargetVerifier: verifier), ct);
            }
            catch (InvalidOperationException ex)
                when (ex.Message.Contains("not proven", StringComparison.OrdinalIgnoreCase))
            {
                var allow = Confirm(L("qcn.unverifiedTitle", "Unverified QCN import"),
                    L("qcn.unverifiedText",
                        "This QCN file has no matching identity record for the connected phone. " +
                        "Writing QCN data from another device can break modem calibration.\n\n" +
                        "Import it anyway as unverified?"),
                    destructive: true);
                if (!allow)
                    throw new OperationCanceledException();
                var unverifiedTarget = await RevalidateQcnTargetAsync(model, identity, ct);
                port = unverifiedTarget.DiagPort;
                identity = unverifiedTarget.Identity;
                result = await _s.Qcn.RestoreAsync(port, file,
                    new QcnRestoreOptions(identity, AllowUnverifiedImport: true, rollback,
                        TargetVerifier: verifier), ct);
            }

            var identityText = result.IdentityVerified
                ? L("qcn.restoreVerified", "The backup identity matched this phone.")
                : L("qcn.restoreUnverified", "This was an unverified import. NV content was not read back.");
            SetStatus(_s.Localization.Format("qcn.restoreToolReported",
                "QCN write finished: the tool reported success; NV content was not read back. {0}",
                identityText));
        });
    }

    public Task RebootDeviceAsync(string target) => ExecuteAsync(
        _s.Localization.Format("op.reboot", "Reboot: {0}", target), async ct =>
        {
            var snapshot = await _s.Detector.DetectAsync(ct);
            Device = snapshot;
            if (snapshot.IsAdb)
            {
                EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleDevice(snapshot));
                var adbSerial = snapshot.Serial.Trim();
                var adbTarget = target switch
                {
                    "system" => "",
                    "recovery" => "recovery",
                    "bootloader" => "bootloader",
                    "fastbootd" => "fastboot",
                    "edl" => "edl",
                    "poweroff" => "-p",
                    _ => ""
                };
                await _s.Adb.RebootAsync(adbSerial, adbTarget, ct);
                return;
            }
            if (snapshot.IsFastboot)
            {
                EnsureDeviceUiAllowed(DeviceUiGuard.CheckSingleDevice(snapshot));
                var fastbootSerial = snapshot.Serial.Trim();
                switch (target)
                {
                    case "recovery":
                        await _s.Fastboot.RunAsyncOemRebootRecoveryAsync(fastbootSerial, ct);
                        break;
                    case "edl":
                        await _s.Fastboot.RebootEdlAsync(fastbootSerial, ct);
                        break;
                    case "fastbootd":
                        await _s.Fastboot.RebootFastbootdAsync(fastbootSerial, ct);
                        break;
                    case "bootloader":
                        await _s.Fastboot.RebootBootloaderAsync(fastbootSerial, ct);
                        break;
                    default:
                        await _s.Fastboot.RebootAsync(fastbootSerial, "", ct);
                        break;
                }
                return;
            }
            if (snapshot.Mode == DeviceMode.Edl)
            {
                var model = RequireModel();
                var session = await OpenEdlSessionAsync(model, ct);
                if (target is "recovery" or "fastbootd")
                {
                    var image = Path.Combine(_s.Paths.AndroidDirectory,
                        target == "recovery" ? "misc_torecovery.img" : "misc_tofastbootd.img");
                    var tables = await _s.Operations.ReadPartitionMapAsync(session, ct);
                    var misc = ToolboxOperations.FindPartition(tables, "misc")
                               ?? throw new InvalidOperationException("misc partition not found.");
                    var identity = CaptureOperationIdentity(session);
                    await _s.Operations.WriteUserPartitionAsync(session, model, misc, image, ct, identity);
                    await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
                    return;
                }
                if (target == "poweroff")
                {
                    await _s.Edl.SendPowerAsync(session.Port, session.Memory, "off", session.WorkDirectory, ct);
                    return;
                }
                if (target == "edl")
                {
                    await _s.Edl.RebootToEdlAsync(session.Port, session.Memory, session.WorkDirectory, ct);
                    return;
                }
                await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
                return;
            }
            throw new InvalidOperationException(L("reboot.needDevice",
                "No phone is connected. Connect it in Android, fastboot, or EDL mode."));
        });

    public Task ClearFrpAsync() => ExecuteAsync(L("op.clearFrp", "Clear FRP"), async ct =>
    {
        var model = RequireModel();
        if (!Confirm(L("tools.clearFrpTitle", "Clear FRP"),
                L("tools.clearFrpText",
                    "The FRP partition will be overwritten with an empty image. This is only for a phone you own. A backup is created first.\n\nContinue?"),
                destructive: true))
            return;
        var session = await OpenEdlSessionAsync(model, ct);
        await _s.Operations.ClearFrpAsync(session, ct);
        await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
    });

    public Task ClearEfispAsync() => ExecuteAsync(L("op.clearEfisp", "Clear efisp"), async ct =>
    {
        var model = RequireModel();
        if (!Confirm(L("tools.clearEfispTitle", "Clear efisp"),
                L("tools.clearEfispText",
                    "The efisp partition will be overwritten with an empty image. A backup is created first.\n\nContinue?"),
                destructive: true))
            return;
        var session = await OpenEdlSessionAsync(model, ct);
        await _s.Operations.ClearEfispAsync(session, ct);
        await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
    });

    public Task ApplyVariantFlagAsync() => ExecuteAsync(L("op.variant", "Change firmware variant"), async ct =>
    {
        var model = RequireModel();
        if (!_s.VariantFlags.Supports(model))
            throw new InvalidOperationException(L("variant.unsupported",
                "This model has no variant table in the payload (res\\<product>\\variantflag.csv)."));

        var option = SelectedVariantOption
                     ?? throw new InvalidOperationException(
                         L("variant.pickVariant", "Select the variant you want to write."));

        var warning = _s.Localization.Format("variant.applyText",
            "The 32-byte firmware variant identifier in the ztecfg partition of {0} will be replaced.\n\n"
            + "· Bootloader unlock is NOT required and the device SN is NOT changed.\n"
            + "· Branded themes only work on the official firmware for this model.\n"
            + "· The operation can require a data wipe, and a wrong variant can cause a bootloop.\n"
            + "· A full ztecfg backup is created in the backup folder first.\n\n"
            + "Variant to write: {1} ({2})\n\nContinue?",
            model.ShortName, option.DisplayName, option.Code);

        if (!Confirm(L("variant.applyTitle", "Change firmware variant"), warning, destructive: true))
            return;

        var session = await OpenEdlSessionAsync(model, ct);
        var known = _s.VariantFlags.Load(model).Select(e => e.Code).ToList();

        VariantChangeResult result;
        try
        {
            result = await _s.Operations.ChangeVariantFlagAsync(session, model, option.Entry, known,
                CreateProgress(), ct);
        }
        catch (UnknownVariantException ex)
        {
            throw new InvalidOperationException(_s.Localization.Format("variant.unknownText",
                "The variant currently stored on the phone is '{0}', and it is not listed in the variant table of this model.\n\n"
                + "Nothing was written to the phone. The ztecfg backup is here: {1}", ex.Code, ex.BackupFile));
        }

        CurrentVariantText = result.TargetCode;
        SetStatus(_s.Localization.Format("variant.doneStatus", "Variant written: {0}", result.TargetCode));
        MessageBox.Show(_s.Localization.Format("variant.doneText",
                "The variant '{0}' was written to ztecfg.\n\nPrevious value: {1}\nBackup: {2}\n\nThe phone will now reboot into the system. The branded theme may require a data wipe to appear.",
                result.TargetCode, string.IsNullOrWhiteSpace(result.PreviousCode) ? "—" : result.PreviousCode,
                result.BackupFile),
            L("variant.doneTitle", "Variant written"), MessageBoxButton.OK, MessageBoxImage.Information);

        await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
    });

    public Task WipeDataFlagAsync() => ExecuteAsync(L("op.wipeData", "Set data-wipe flag"), async ct =>
    {
        var model = RequireModel();
        if (!Confirm(L("tools.wipeTitle", "Factory reset"),
                L("tools.wipeText",
                    "The app will write the misc data-wipe flag. The phone will factory-reset on the next boot.\n\nContinue?"),
                destructive: true))
            return;
        var session = await OpenEdlSessionAsync(model, ct);
        await _s.Operations.ApplyWipeDataFlagAsync(session, model, ct);
        await _s.Edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
    });

    public Task SendFirehoseAsync() => ExecuteAsync(L("op.sendFirehose", "Send firehose programmer"), async ct =>
    {
        var model = RequireModel();
        var port = RequireEdlPort();
        await _s.Operations.SendProgrammerOnlyAsync(model, port, ct);
        SetStatus(L("tools.firehoseSent", "Programmer sent. The device is in Firehose mode; configure it with a partition operation."));
    });

    public Task ScrcpyAsync() => ExecuteAsync(L("op.scrcpy", "Start scrcpy"), async ct =>
    {
        if (!Device.IsAdb)
            throw new InvalidOperationException(L("scrcpy.needAdb",
                "Connect the phone in Android mode with USB debugging enabled."));
        await _s.Scrcpy.LaunchAsync(Device.Serial, "ZTE Toolbox · " + (SelectedModel?.ShortName ?? Device.DisplayModel), ct);
    });

    public Task InstallDriverAsync() => ExecuteAsync(L("op.installDriver", "Install QDLoader driver"), async ct =>
    {
        var certificate = _s.Drivers.TryReadCertificateInfo();
        var details = certificate is null ? "" : "\n\n" + _s.Localization.Format(
            "driver.certificateDetails",
            "Subject: {0}\nIssuer: {1}\nThumbprint: {2}\nSHA-256: {3}\nValid until: {4}\n\n" +
            "Stores: LocalMachine\\Root and LocalMachine\\TrustedPublisher.",
            certificate.Subject, certificate.Issuer, certificate.Thumbprint,
            certificate.Sha256, certificate.NotAfter.ToString("yyyy-MM-dd"));
        if (!Confirm(L("driver.confirmTitle", "Install Qualcomm QDLoader driver"),
                L("driver.confirmText",
                    "The included driver is test-signed. Windows may require test signing to be enabled and Secure Boot to be disabled.\n\nThe test certificate will be added to the trusted root and trusted publisher stores, and the driver will be installed with pnputil.\n\nContinue?") + details,
                destructive: false))
            return;
        var ok = await _s.Drivers.InstallQualcommDriverAsync(ct);
        await RefreshDriverStatusAsync();
        if (!ok)
            throw new InvalidOperationException(L("driver.installFailed",
                "Driver installation failed. Check the log, then try the bundled 64-bit installer."));
        MessageBox.Show(L("driver.installed",
                "The driver was installed. Reconnect the phone in EDL mode and check Device Manager."),
            L("op.installDriver", "Install QDLoader driver"), MessageBoxButton.OK, MessageBoxImage.Information);
    });

    public Task RemoveDriverCertificateAsync() => ExecuteAsync(
        L("driver.removeCertTitle", "Remove test certificate"), async ct =>
        {
            if (!Confirm(L("driver.removeCertTitle", "Remove test certificate"),
                    L("driver.removeCertConfirm",
                        "Remove the bundled test certificate from LocalMachine\\Root and LocalMachine\\TrustedPublisher?\n\nA driver installed with this certificate may stop loading. Secure Boot and test signing are not changed."),
                    destructive: false))
                return;
            var ok = await _s.Drivers.RemoveCertificateAsync(ct);
            if (!ok)
                throw new InvalidOperationException(L("driver.removeCertPartial",
                    "The certificate could not be removed from every store. Check the log."));
            MessageBox.Show(L("driver.removeCertDone",
                    "The certificate was removed from both stores. Secure Boot and test signing were not changed."),
                L("driver.removeCertTitle", "Remove test certificate"),
                MessageBoxButton.OK, MessageBoxImage.Information);
        });

    public Task SetTestSigningAsync(bool enabled) => ExecuteAsync(
        enabled ? L("op.enableTestSigning", "Enable test signing") : L("op.disableTestSigning", "Disable test signing"),
        async ct =>
        {
            if (enabled && SecureBootState == SecureBootState.Enabled)
                MessageBox.Show(L("driver.secureBootWarning",
                        "Secure Boot is enabled. Test signing may not activate until Secure Boot is disabled in the UEFI/BIOS setup."),
                    L("op.enableTestSigning", "Enable test signing"), MessageBoxButton.OK, MessageBoxImage.Warning);
            else if (enabled && SecureBootState == SecureBootState.Unknown)
                MessageBox.Show(L("driver.secureBootUnknown",
                        "The app could not determine whether Secure Boot is enabled. Test signing may not activate until Secure Boot is disabled in the UEFI/BIOS setup."),
                    L("op.enableTestSigning", "Enable test signing"), MessageBoxButton.OK, MessageBoxImage.Warning);
            if (!Confirm(enabled ? L("driver.testSigningConfirm", "Enable Windows test signing and reboot later?")
                    : L("driver.testSigningDisableConfirm", "Disable Windows test signing and reboot later?"),
                    L("driver.testSigningText",
                        "This changes the Windows boot configuration with bcdedit. A reboot is required. You can turn it off again after installing the driver."),
                    destructive: false))
                return;
            await _s.Drivers.SetTestSigningAsync(enabled, ct);
            await RefreshDriverStatusAsync();
        });

    public async Task RefreshDriverStatusAsync()
    {
        try
        {
            TestSigningEnabled = await _s.Drivers.IsTestSigningEnabledAsync();
            SecureBootState = _s.Drivers.SecureBootState;
            DriverServiceState = await _s.Drivers.GetDriverServiceStateAsync();
        }
        catch (Exception ex)
        {
            _s.Log.Trace("driver", "Status query failed: " + ex.Message);
        }
    }

    public void OpenDriverInstaller(bool x64)
    {
        try { _s.Drivers.OpenInstaller(x64); }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, L("op.installDriver", "Install QDLoader driver"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public Task RestartComputerAsync()
    {
        if (!Confirm(L("driver.rebootTitle", "Restart Windows"),
                L("driver.rebootText", "Windows will restart in 10 seconds to apply the driver/test-signing change. Save your work first."),
                destructive: false))
            return Task.CompletedTask;
        _s.Drivers.RestartComputer(10);
        return Task.CompletedTask;
    }

    public void BrowseBackupFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = L("settings.pickBackup", "Select the backup folder"),
            InitialDirectory = Directory.Exists(BackupFolder) ? BackupFolder : null
        };
        if (dialog.ShowDialog() == true)
            BackupFolder = dialog.FolderName;
    }

    public void OpenFolder(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "ZTE Toolbox", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void OpenBackupFolder() => OpenFolder(BackupFolder);
    public void OpenLogFolder() => OpenFolder(_s.Log.LogDirectory);
    public void OpenPayloadFolder() => OpenFolder(_s.Paths.Root);
    public void OpenSettingsFile()
    {
        try { Process.Start(new ProcessStartInfo { FileName = _s.Settings.SettingsFile, UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
    }

    public void ClearLog()
    {
        _s.Log.Clear();
        _s.Log.Info("app", "Log view cleared.");
    }

    public void CopyLogToClipboard()
    {
        try
        {
            var text = string.Join(Environment.NewLine, Logs.Select(e => e.ToString()));
            System.Windows.Clipboard.SetText(text);
            SetStatus(L("logs.copied", "Log copied to the clipboard."));
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message);
        }
    }

    public void ExportEdlDiagnostics()
    {
        var dialog = new SaveFileDialog
        {
            Title = L("logs.diagnostics", "EDL diagnostics"),
            Filter = "ZIP archive (*.zip)|*.zip",
            FileName = $"ZTE-Toolbox-EDL-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            InitialDirectory = Directory.Exists(BackupFolder) ? BackupFolder : null
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var preview = EdlDiagnosticPackage.Preview(_s.Paths.WorkDirectory);
            var listing = string.Join(Environment.NewLine,
                preview.Files.Select(file => $"  {file.Name}  ({file.Size} bytes)"));
            var question = L("logs.diagnosticsWarning", preview.Warning) + Environment.NewLine + Environment.NewLine +
                           listing + Environment.NewLine + Environment.NewLine +
                           L("logs.diagnosticsContinue", "Create the diagnostic archive?");
            if (MessageBox.Show(question, L("logs.diagnostics", "EDL diagnostics"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            var path = EdlDiagnosticPackage.Create(_s.Paths.WorkDirectory, _s.Log.LogDirectory,
                dialog.FileName, _s.Paths.Root);
            _s.Log.Success("diagnostics", "EDL diagnostic package saved: " + path);
            SetStatus(L("logs.diagnosticsSaved", "EDL diagnostics saved: ") + path);
        }
        catch (Exception ex)
        {
            _s.Log.Error("diagnostics", "Could not create EDL diagnostic package: " + ex.Message);
            MessageBox.Show(ex.Message, "ZTE Toolbox", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private bool Confirm(string title, string message, bool destructive = false)
    {
        var result = MessageBox.Show(message, title,
            MessageBoxButton.YesNo, destructive ? MessageBoxImage.Warning : MessageBoxImage.Question,
            MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }

    private bool ConfirmPartitionWrite(PartitionLocation part, string title, string message)
    {
        if (!PartitionSafetyPolicy.IsSensitive(part.Name))
            return Confirm(title, message, destructive: true);
        var risk = PartitionSafetyPolicy.Classify(part.Name) switch
        {
            PartitionRiskClass.BootChain => L("partition.riskBootChain", "boot chain"),
            PartitionRiskClass.DeviceSpecific => L("partition.riskDeviceSpecific",
                "device identity / calibration / modem NV"),
            _ => L("partition.riskGpt", "GPT / metadata")
        };
        var warning = _s.Localization.Format("partition.sensitiveWarning",
            "Risk class: {0}.\nExact target: {1}\nLUN: {2}\nStart sector: {3}\nSector count: {4}\nSize: {5}",
            risk, part.Name, part.Lun, part.StartSector, part.SectorCount, part.SizeText);
        var check = _s.Localization.Format("partition.sensitiveCheck",
            "I verified the phone, the exact partition label, LUN and geometry, and I have a valid backup.",
            part.Name);
        var inputLabel = _s.Localization.Format("partition.sensitiveType",
            "Type the exact partition label {0} to unlock the write button:", part.Name);
        return LockConfirmDialog.Show(Application.Current?.MainWindow, title,
            message + "\n\n" + warning, check, inputLabel,
            L("partition.sensitiveConfirmButton", "Write to this partition"),
            L("common.cancel", "Cancel"), part.Name);
    }

    private string L(string key, string fallback)
    {
        var value = _s.Localization[key];
        return value.Equals(key, StringComparison.Ordinal) ? fallback : value;
    }

    private void EnsureDeviceUiAllowed(DeviceUiRefusal? refusal)
    {
        if (refusal is null) return;
        var fallback = DeviceUiMessage.Fallback(refusal);
        var key = DeviceUiMessage.Key(refusal.Kind);
        var message = refusal.Detail2.Length > 0
            ? _s.Localization.Format(key, fallback, refusal.Detail, refusal.Detail2)
            : refusal.Detail.Length > 0
                ? _s.Localization.Format(key, fallback, refusal.Detail)
                : L(key, fallback);
        throw new InvalidOperationException(message);
    }
}

public enum RebootTransport
{
    Adb,
    Fastboot
}

public enum DeviceUiRefusalKind
{
    MultipleDevices,
    AmbiguousDevices,
    UnauthorizedAdb,
    NotInAdb,
    NotInFastboot,
    UserspaceFastboot,
    MissingSerial,
    TargetChanged,
    RootOrMagisk,
    AlreadyLocked,
    VerifiedBootNotGreen,
    FastbootProductNotSupported,
    FastbootProductMissing,
    FastbootProductMismatch,
    LockStateNotVerified
}

public sealed record DeviceUiRefusal(DeviceUiRefusalKind Kind, string Detail = "", string Detail2 = "");

public static class DeviceUiMessage
{
    public static string Key(DeviceUiRefusalKind kind) => kind switch
    {
        DeviceUiRefusalKind.MultipleDevices => "error.multipleDevices",
        DeviceUiRefusalKind.AmbiguousDevices => "error.ambiguousDevices",
        DeviceUiRefusalKind.UnauthorizedAdb => "error.adbUnauthorized",
        DeviceUiRefusalKind.NotInAdb => "error.rebootNeedAdb",
        DeviceUiRefusalKind.NotInFastboot => "error.rebootNeedFastboot",
        DeviceUiRefusalKind.UserspaceFastboot => "error.rebootFastbootd",
        DeviceUiRefusalKind.MissingSerial => "error.deviceSerialMissing",
        DeviceUiRefusalKind.TargetChanged => "error.rebootTargetChanged",
        DeviceUiRefusalKind.RootOrMagisk => "unlock.lockRootBlocked",
        DeviceUiRefusalKind.AlreadyLocked => "error.alreadyLockedVerified",
        DeviceUiRefusalKind.VerifiedBootNotGreen => "error.lockVerifiedBootNotGreen",
        DeviceUiRefusalKind.FastbootProductNotSupported => "error.lockProductNotSupported",
        DeviceUiRefusalKind.FastbootProductMissing => "error.lockProductMissing",
        DeviceUiRefusalKind.FastbootProductMismatch => "error.lockProductMismatch",
        DeviceUiRefusalKind.LockStateNotVerified => "error.lockStateNotVerified",
        _ => "error.deviceSelection"
    };

    public static string Fallback(DeviceUiRefusal refusal) => refusal.Kind switch
    {
        DeviceUiRefusalKind.MultipleDevices =>
            "More than one Android device is connected. Disconnect all but the target phone and scan " +
            "again. Refusing to guess which phone to use.\n\nDetected: " + refusal.Detail,
        DeviceUiRefusalKind.AmbiguousDevices =>
            "The device list is ambiguous. Disconnect all but the target phone and scan again. " +
            "Refusing to guess which phone to use.\n\nDetected: " + refusal.Detail,
        DeviceUiRefusalKind.UnauthorizedAdb =>
            "ADB reports the device as unauthorized (serial: " + refusal.Detail + "). Unlock the phone " +
            "screen, accept the USB debugging prompt, then scan again.",
        DeviceUiRefusalKind.NotInAdb =>
            "The phone is not connected in ADB mode. Reconnect it with USB debugging enabled and scan again.",
        DeviceUiRefusalKind.NotInFastboot =>
            "The phone is not connected in bootloader (fastboot) mode. Refusing to continue.",
        DeviceUiRefusalKind.UserspaceFastboot =>
            "The phone is in fastbootd (userspace fastboot), not the real bootloader. " +
            "Refusing this operation; use bootloader mode.",
        DeviceUiRefusalKind.MissingSerial =>
            "The connected device did not report a serial number. Refusing to guess which phone to use.",
        DeviceUiRefusalKind.TargetChanged =>
            "The connected device changed between the scan and the reboot (was '" + refusal.Detail +
            "', now '" + refusal.Detail2 + "'). Nothing was rebooted. Scan again and retry.",
        DeviceUiRefusalKind.RootOrMagisk =>
            "Root or Magisk was detected on the phone (" + refusal.Detail + "). Flash the stock " +
            "boot/init_boot image and remove root before locking the bootloader.",
        DeviceUiRefusalKind.AlreadyLocked =>
            "The bootloader is already locked and verified boot is green. Nothing to do.",
        DeviceUiRefusalKind.VerifiedBootNotGreen =>
            "ADB reports verified boot state '" + (refusal.Detail.Length == 0 ? "unknown" : refusal.Detail) +
            "', not green. The app cannot prove that boot/init_boot and the system are stock. " +
            "Flash the full stock firmware, remove root, then lock from fastboot.",
        DeviceUiRefusalKind.FastbootProductNotSupported =>
            "The selected model product '" + refusal.Detail + "' is not a fastboot product. " +
            "Refusing to run a bootloader lock/unlock command.",
        DeviceUiRefusalKind.FastbootProductMissing =>
            "fastboot did not report a product name. Refusing to run a bootloader lock/unlock command.",
        DeviceUiRefusalKind.FastbootProductMismatch =>
            "fastboot reports product '" + refusal.Detail + "', but '" + refusal.Detail2 +
            "' is selected. Refusing to run a bootloader lock/unlock command.",
        DeviceUiRefusalKind.LockStateNotVerified =>
            "fastboot still reports unlocked='" + (refusal.Detail.Length == 0 ? "unknown" : refusal.Detail) +
            "' after the lock command. Do not assume the bootloader is locked.",
        _ => "The device state does not allow this operation."
    };
}

public static class DeviceUiGuard
{
    public static DeviceUiRefusal? CheckSingleDevice(DeviceSnapshot snapshot)
    {
        if (snapshot.HasMultipleDevices)
            return new DeviceUiRefusal(DeviceUiRefusalKind.MultipleDevices, SerialList(snapshot));
        if (!string.IsNullOrWhiteSpace(snapshot.AmbiguousDevices))
            return new DeviceUiRefusal(DeviceUiRefusalKind.AmbiguousDevices,
                snapshot.AmbiguousDevices.Trim());
        if (string.IsNullOrWhiteSpace(snapshot.Serial))
            return new DeviceUiRefusal(DeviceUiRefusalKind.MissingSerial);
        return null;
    }

    public static DeviceUiRefusal? CheckSingleRebootTarget(DeviceSnapshot snapshot, RebootTransport transport)
    {
        var single = CheckSingleDevice(snapshot);
        if (single is not null) return single;

        if (transport == RebootTransport.Adb)
        {
            if (snapshot.Mode == DeviceMode.AdbUnauthorized)
                return new DeviceUiRefusal(DeviceUiRefusalKind.UnauthorizedAdb, snapshot.Serial.Trim());
            if (!snapshot.IsAdb)
                return new DeviceUiRefusal(DeviceUiRefusalKind.NotInAdb, snapshot.Mode.ToString());
            return null;
        }

        if (snapshot.Mode == DeviceMode.Fastbootd)
            return new DeviceUiRefusal(DeviceUiRefusalKind.UserspaceFastboot, snapshot.Serial.Trim());
        if (!snapshot.IsFastboot)
            return new DeviceUiRefusal(DeviceUiRefusalKind.NotInFastboot, snapshot.Mode.ToString());
        return null;
    }

    public static DeviceUiRefusal? CheckRebootTargetUnchanged(DeviceSnapshot before,
        DeviceSnapshot after, RebootTransport transport)
    {
        var check = CheckSingleRebootTarget(after, transport);
        if (check is not null) return check;
        var previous = (before.Serial ?? "").Trim();
        var current = after.Serial.Trim();
        if (!current.Equals(previous, StringComparison.OrdinalIgnoreCase))
            return new DeviceUiRefusal(DeviceUiRefusalKind.TargetChanged, previous, current);
        return null;
    }

    public static DeviceUiRefusal? CheckTargetUnchanged(string beforeSerial, DeviceSnapshot after)
    {
        var check = CheckSingleDevice(after);
        if (check is not null) return check;
        var previous = (beforeSerial ?? "").Trim();
        var current = after.Serial.Trim();
        if (!current.Equals(previous, StringComparison.OrdinalIgnoreCase))
            return new DeviceUiRefusal(DeviceUiRefusalKind.TargetChanged, previous, current);
        return null;
    }

    public static DeviceUiRefusal? CheckAdbLockPreconditions(string verifiedBootState,
        string flashLocked, bool rooted, string rootDescription)
    {
        if (rooted)
            return new DeviceUiRefusal(DeviceUiRefusalKind.RootOrMagisk,
                string.IsNullOrWhiteSpace(rootDescription) ? "root / Magisk" : rootDescription);
        if (verifiedBootState.Equals("green", StringComparison.OrdinalIgnoreCase)
            && flashLocked.Trim() == "1")
            return new DeviceUiRefusal(DeviceUiRefusalKind.AlreadyLocked);
        if (!verifiedBootState.Equals("green", StringComparison.OrdinalIgnoreCase))
            return new DeviceUiRefusal(DeviceUiRefusalKind.VerifiedBootNotGreen, verifiedBootState.Trim());
        return null;
    }

    public static DeviceUiRefusal? CheckFastbootLockTarget(DeviceSnapshot snapshot)
    {
        var single = CheckSingleDevice(snapshot);
        if (single is not null) return single;
        if (snapshot.Mode == DeviceMode.Fastbootd)
            return new DeviceUiRefusal(DeviceUiRefusalKind.UserspaceFastboot, snapshot.Serial.Trim());
        if (snapshot.Mode != DeviceMode.Fastboot)
            return new DeviceUiRefusal(DeviceUiRefusalKind.NotInFastboot, snapshot.Mode.ToString());
        return null;
    }

    public static DeviceUiRefusal? CheckFastbootProduct(string reportedProduct, ToolboxModel model,
        Func<string, string?> resolveProduct)
    {
        if (!model.Product.StartsWith("NX", StringComparison.OrdinalIgnoreCase)
            && !model.Product.StartsWith("PQ", StringComparison.OrdinalIgnoreCase))
            return new DeviceUiRefusal(DeviceUiRefusalKind.FastbootProductNotSupported, model.Product);
        var product = (reportedProduct ?? "").Trim();
        if (product.Length == 0)
            return new DeviceUiRefusal(DeviceUiRefusalKind.FastbootProductMissing);
        var detected = resolveProduct(product);
        if (detected is null || !detected.Equals(model.Product, StringComparison.OrdinalIgnoreCase))
            return new DeviceUiRefusal(DeviceUiRefusalKind.FastbootProductMismatch,
                product, model.Product);
        return null;
    }

    public static DeviceUiRefusal? CheckLockStateAfterCommand(string unlockState)
    {
        var state = (unlockState ?? "").Trim();
        if (state.Equals("no", StringComparison.OrdinalIgnoreCase)
            || state.Equals("false", StringComparison.OrdinalIgnoreCase))
            return null;
        return new DeviceUiRefusal(DeviceUiRefusalKind.LockStateNotVerified, state);
    }

    private static string SerialList(DeviceSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.AmbiguousDevices))
            return snapshot.AmbiguousDevices.Trim();
        return string.IsNullOrWhiteSpace(snapshot.Serial) ? "unknown" : snapshot.Serial.Trim();
    }
}

public sealed record EdlTargetConfirmation(string Product, string TargetKey, string PortName,
    string InstanceId = "");

public sealed class EdlConfirmationCache
{
    private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _keys.Count;

    public bool IsConfirmed(string product, string targetKey) =>
        _keys.Contains(Key(product, targetKey));

    public void Confirm(string product, string targetKey)
    {
        if (string.IsNullOrWhiteSpace(product) || string.IsNullOrWhiteSpace(targetKey)) return;
        _keys.Add(Key(product, targetKey));
    }

    public void Clear() => _keys.Clear();

    public void PruneToLiveTargets(IEnumerable<string> liveEdlTargetKeys)
    {
        var live = (liveEdlTargetKeys ?? Array.Empty<string>())
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToArray();
        if (live.Length == 0)
        {
            _keys.Clear();
            return;
        }

        _keys.RemoveWhere(key => !live.Any(target =>
            key.EndsWith("|" + target, StringComparison.OrdinalIgnoreCase)));
    }

    private static string Key(string product, string targetKey) => product + "|" + targetKey;
}

public sealed record CrossModeConfirmationSpec(string TitleKey, string MessageKey, string CheckKey,
    string InputLabelKey, string ConfirmKey, string RequiredWord, bool PhysicalLinkProven);

public static class CrossModeTargetGuard
{
    public static bool RequiresFreshPhysicalConfirmation(EdlTargetConfirmation? edlConfirmation,
        string fastbootSerial, string fastbootProduct)
    {
        // EDL does not expose a serial or product that can be tied to the fastboot
        // serial, so a matching product string is not proof of the same physical unit.
        // Every EDL-to-fastboot transition therefore needs a fresh confirmation.
        return edlConfirmation is not null;
    }

    public static CrossModeConfirmationSpec BuildFastbootConfirmation(string fastbootSerial,
        string fastbootProduct, string modelProduct)
    {
        var serial = (fastbootSerial ?? "").Trim();
        if (serial.Length == 0)
            throw new ArgumentException("A fastboot serial is required for confirmation.",
                nameof(fastbootSerial));
        return new CrossModeConfirmationSpec(
            "unlock.crossModeFastbootTitle",
            "unlock.crossModeFastbootText",
            "unlock.crossModeFastbootCheck",
            "unlock.crossModeFastbootInputLabel",
            "unlock.crossModeFastbootConfirm",
            serial,
            PhysicalLinkProven: false);
    }
}

public sealed record UnlockConfirmationSpec(string TitleKey, string WarningKey,
    bool CreatesEdlSafetyBackup, bool RequiresExternalBackupAssertion);

public static class UnlockPlanPolicy
{
    public static bool IsDirect(string blPlan) =>
        (blPlan ?? "").Trim().Equals("direct", StringComparison.OrdinalIgnoreCase);

    public static UnlockConfirmationSpec Build(string blPlan) => IsDirect(blPlan)
        ? new UnlockConfirmationSpec("unlock.directTitle", "unlock.confirmDirectUnlock",
            CreatesEdlSafetyBackup: false, RequiresExternalBackupAssertion: true)
        : new UnlockConfirmationSpec("op.unlock", "unlock.confirmUnlock",
            CreatesEdlSafetyBackup: true, RequiresExternalBackupAssertion: false);
}
