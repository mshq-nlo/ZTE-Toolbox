using System.IO;
using ZteToolbox.Models;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

public sealed class TestEnvironment : IDisposable
{
    public string Root { get; }
    public SettingsService Settings { get; }
    public PayloadPaths Paths { get; }
    public LogService Log { get; }
    public FakeProcessRunner Process { get; }
    public AdbService Adb { get; }
    public FastbootService Fastboot { get; }
    public EdlService Edl { get; }
    public GptToolService Gpt { get; }
    public MagiskPatcher Magisk { get; }
    public VariantFlagService VariantFlags { get; }
    public QcnService Qcn { get; }
    public ToolboxOperations Operations { get; }

    public TestEnvironment(byte[]? gpt = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "zte-toolbox-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);

        Settings = new SettingsService();
        Settings.Current.BackupFolder = Path.Combine(Root, "backups");
        Directory.CreateDirectory(Settings.Current.BackupFolder);

        Paths = new PayloadPaths(Settings)
        {
            BackupRoot = Settings.Current.BackupFolder
        };
        Log = new LogService();
        Process = new FakeProcessRunner { GptBytes = gpt ?? GptSynthetic.CreateDefault() };
        Adb = new AdbService(Process, Paths, Log);
        Fastboot = new FastbootService(Process, Paths, Log);
        Edl = new EdlService(Process, Paths, Log);
        Gpt = new GptToolService(Process, Paths, Log);
        Magisk = new MagiskPatcher(Process, Paths, Log);
        VariantFlags = new VariantFlagService(Paths, Log);
        Qcn = new QcnService(Process, Paths, Log);
        Operations = new ToolboxOperations(Paths, Log, Adb, Fastboot, Edl, Gpt, Magisk, Process);
    }

    public static DestructiveOperationIdentity Identity(string product = "NX769J", string tag = "A") =>
        new()
        {
            SchemeVersion = DeviceIdentityService.CurrentSchemeVersion,
            TokenSha256 = DeviceIdentityService.Hash($"test-device|{product}|{tag}"),
            Source = "test",
            Confidence = "verified",
            Verified = true,
            Product = product
        };

    public EdlSession NewSession()
    {
        var work = Path.Combine(Root, "work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        return new EdlSession(41, EdlStorage.Ufs, work, "programmer.elf");
    }

    public ToolboxModel LoadRedMagic9()
    {
        var database = new ModelDatabase(Paths, Log);
        return database.Find("NX769J")
               ?? throw new InvalidOperationException("NX769J is missing from the test dev.csv.");
    }

    public ToolboxModel LoadModel(string product)
    {
        var database = new ModelDatabase(Paths, Log);
        return database.Find(product)
               ?? throw new InvalidOperationException(product + " is missing from the test dev.csv.");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
        catch
        {
            // Test cleanup is best effort.
        }
    }
}
