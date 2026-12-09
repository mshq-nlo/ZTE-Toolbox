namespace ZteToolbox.Services;

public sealed class AppServices
{
    public SettingsService Settings { get; private set; } = null!;
    public LogService Log { get; private set; } = null!;
    public LocalizationService Localization { get; private set; } = null!;
    public ThemeService Theme { get; private set; } = null!;
    public PayloadPaths Paths { get; private set; } = null!;
    public ProcessRunner Process { get; private set; } = null!;
    public ModelDatabase Models { get; private set; } = null!;
    public DeviceDetector Detector { get; private set; } = null!;
    public AdbService Adb { get; private set; } = null!;
    public FastbootService Fastboot { get; private set; } = null!;
    public EdlService Edl { get; private set; } = null!;
    public GptToolService Gpt { get; private set; } = null!;
    public MagiskPatcher Magisk { get; private set; } = null!;
    public DriverService Drivers { get; private set; } = null!;
    public QcnService Qcn { get; private set; } = null!;
    public ScrcpyService Scrcpy { get; private set; } = null!;
    public VariantFlagService VariantFlags { get; private set; } = null!;
    public PartitionImageAnalyzer ImageAnalyzer { get; private set; } = null!;
    public ToolboxOperations Operations { get; private set; } = null!;

    public void Initialize()
    {
        Settings = new SettingsService();
        Log = new LogService();
        Localization = new LocalizationService(Log);
        Theme = new ThemeService(Settings, Log);
        Paths = new PayloadPaths(Settings);
        Process = new ProcessRunner(Log);
        Models = new ModelDatabase(Paths, Log);
        Detector = new DeviceDetector(Process, Paths, Log);
        Adb = new AdbService(Process, Paths, Log);
        Fastboot = new FastbootService(Process, Paths, Log);
        Edl = new EdlService(Process, Paths, Log);
        Gpt = new GptToolService(Process, Paths, Log);
        Magisk = new MagiskPatcher(Process, Paths, Log);
        Drivers = new DriverService(Process, Paths, Log);
        Qcn = new QcnService(Process, Paths, Log);
        Scrcpy = new ScrcpyService(Paths, Log);
        VariantFlags = new VariantFlagService(Paths, Log);
        ImageAnalyzer = new PartitionImageAnalyzer(Process, Paths);
        Operations = new ToolboxOperations(Paths, Log, Adb, Fastboot, Edl, Gpt, Magisk, Process);
        Theme.Initialize();
        Log.Info("app", "ZTE Toolbox Native started.");
        Log.Info("app", "Payload root: " + Paths.Root);
    }
}
