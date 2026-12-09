using System.Text.Json;
using ZteToolbox.Models;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Tests;

public static class DeviceUiTests
{
    public static async Task RunAllAsync()
    {
        await RebootGatingAsync();
        await DirectUnlockWordingAsync();
        await CrossModeConfirmationAsync();
        await LockRefusalsAsync();
    }

    public static Task RebootGatingAsync()
    {
        var multiAdb = Snapshot(DeviceMode.Adb, "SER1", 2, "SER1, SER2");
        var refusal = DeviceUiGuard.CheckSingleRebootTarget(multiAdb, RebootTransport.Adb);
        TestAssert.Equal(DeviceUiRefusalKind.MultipleDevices, refusal?.Kind, "multi ADB reboot refusal");
        TestAssert.True(refusal!.Detail.Contains("SER1", StringComparison.Ordinal)
                        && refusal.Detail.Contains("SER2", StringComparison.Ordinal),
            "multi-device refusal lists both serials");

        var multiFastboot = Snapshot(DeviceMode.Fastboot, "FB1", 2, "FB1, FB2");
        refusal = DeviceUiGuard.CheckSingleRebootTarget(multiFastboot, RebootTransport.Fastboot);
        TestAssert.Equal(DeviceUiRefusalKind.MultipleDevices, refusal?.Kind, "multi fastboot reboot refusal");

        var unauthorized = Snapshot(DeviceMode.AdbUnauthorized, "UNAUTH1");
        refusal = DeviceUiGuard.CheckSingleRebootTarget(unauthorized, RebootTransport.Adb);
        TestAssert.Equal(DeviceUiRefusalKind.UnauthorizedAdb, refusal?.Kind, "unauthorized ADB reboot refusal");
        TestAssert.Equal("UNAUTH1", refusal!.Detail, "unauthorized refusal carries the serial");

        var devicePlusUnauthorized = Snapshot(DeviceMode.Adb, "OK1", 2, "OK1, BAD1");
        refusal = DeviceUiGuard.CheckSingleRebootTarget(devicePlusUnauthorized, RebootTransport.Adb);
        TestAssert.Equal(DeviceUiRefusalKind.MultipleDevices, refusal?.Kind,
            "authorized plus unauthorized is still ambiguous");
        TestAssert.True(refusal!.Detail.Contains("OK1", StringComparison.Ordinal)
                        && refusal.Detail.Contains("BAD1", StringComparison.Ordinal),
            "ambiguous refusal lists both serials");

        var before = Snapshot(DeviceMode.Adb, "AAA");
        var after = Snapshot(DeviceMode.Adb, "BBB");
        refusal = DeviceUiGuard.CheckRebootTargetUnchanged(before, after, RebootTransport.Adb);
        TestAssert.Equal(DeviceUiRefusalKind.TargetChanged, refusal?.Kind,
            "target change between scan and reboot is refused");
        TestAssert.Equal("AAA", refusal!.Detail, "target change reports the old serial");
        TestAssert.Equal("BBB", refusal.Detail2, "target change reports the new serial");

        refusal = DeviceUiGuard.CheckRebootTargetUnchanged(before, before, RebootTransport.Adb);
        TestAssert.Equal<DeviceUiRefusal?>(null, refusal, "unchanged target is allowed");

        var rescanUnauthorized = Snapshot(DeviceMode.AdbUnauthorized, "AAA");
        refusal = DeviceUiGuard.CheckRebootTargetUnchanged(before, rescanUnauthorized, RebootTransport.Adb);
        TestAssert.Equal(DeviceUiRefusalKind.UnauthorizedAdb, refusal?.Kind,
            "re-scan that becomes unauthorized is refused");

        var fastbootd = Snapshot(DeviceMode.Fastbootd, "FB3");
        refusal = DeviceUiGuard.CheckSingleRebootTarget(fastbootd, RebootTransport.Fastboot);
        TestAssert.Equal(DeviceUiRefusalKind.UserspaceFastboot, refusal?.Kind,
            "fastbootd cannot run fastboot reboot-edl");

        var fastboot = Snapshot(DeviceMode.Fastboot, "FB4");
        refusal = DeviceUiGuard.CheckSingleRebootTarget(fastboot, RebootTransport.Fastboot);
        TestAssert.Equal<DeviceUiRefusal?>(null, refusal, "single fastboot target is eligible");

        var noSerial = Snapshot(DeviceMode.Adb, "");
        refusal = DeviceUiGuard.CheckSingleRebootTarget(noSerial, RebootTransport.Adb);
        TestAssert.Equal(DeviceUiRefusalKind.MissingSerial, refusal?.Kind,
            "missing serial is refused instead of guessing");

        foreach (var kind in Enum.GetValues<DeviceUiRefusalKind>())
            RequireKey(DeviceUiMessage.Key(kind));
        return Task.CompletedTask;
    }

    public static Task DirectUnlockWordingAsync()
    {
        var direct = UnlockPlanPolicy.Build("direct");
        TestAssert.True(UnlockPlanPolicy.IsDirect(" DIRECT "), "direct plan detection is case-insensitive");
        TestAssert.Equal("unlock.confirmDirectUnlock", direct.WarningKey,
            "direct unlock uses its own warning");
        TestAssert.Equal("unlock.directTitle", direct.TitleKey, "direct unlock uses its own title");
        TestAssert.False(direct.CreatesEdlSafetyBackup,
            "direct unlock does not create an EDL safety backup");
        TestAssert.True(direct.RequiresExternalBackupAssertion,
            "direct unlock requires an external backup assertion");

        var edl = UnlockPlanPolicy.Build("flashabl");
        TestAssert.True(edl.CreatesEdlSafetyBackup, "EDL unlock plans still create a safety backup");
        TestAssert.Equal("unlock.confirmUnlock", edl.WarningKey, "EDL unlock keeps the backup warning");
        TestAssert.False(edl.RequiresExternalBackupAssertion,
            "EDL unlock does not ask for an external backup assertion");

        var en = Text("en", direct.WarningKey);
        TestAssert.True(en.Contains("does not create a safety backup or a backup manifest",
            StringComparison.Ordinal), "EN direct warning denies any backup or manifest");
        TestAssert.True(en.Contains("external backup", StringComparison.OrdinalIgnoreCase),
            "EN direct warning requires an external backup");
        TestAssert.False(en.Contains("The app will first create a safety backup", StringComparison.Ordinal),
            "EN direct warning must not promise an EDL backup");
        TestAssert.True(Text("en", "unlock.directBackupText").Contains(
                "cannot and will not create an EDL safety backup or a backup manifest",
                StringComparison.Ordinal),
            "EN external-backup dialog denies app-created backup and manifest");
        TestAssert.True(Text("en", "unlock.step1Text").Contains(
                "Direct fastboot unlock creates no EDL backup", StringComparison.Ordinal),
            "EN how-to text does not promise an EDL backup for direct unlock");
        TestAssert.True(Text("ru", "unlock.step1Text").Contains(
                "Прямая разблокировка через fastboot не создаёт резервную копию EDL",
                StringComparison.Ordinal),
            "RU how-to text does not promise an EDL backup for direct unlock");
        TestAssert.True(Text("zh-CN", "unlock.step1Text").Contains(
                "直接 fastboot 解锁不会创建 EDL 备份", StringComparison.Ordinal),
            "ZH how-to text does not promise an EDL backup for direct unlock");

        var ru = Text("ru", direct.WarningKey);
        TestAssert.True(ru.Contains("не создаёт", StringComparison.Ordinal),
            "RU direct warning denies backup creation");
        TestAssert.True(ru.Contains("внешнюю", StringComparison.OrdinalIgnoreCase),
            "RU direct warning requires an external backup");
        TestAssert.False(ru.Contains("Сначала приложение создаст", StringComparison.Ordinal),
            "RU direct warning must not promise an EDL backup");

        var zh = Text("zh-CN", direct.WarningKey);
        TestAssert.True(zh.Contains("不会创建", StringComparison.Ordinal),
            "ZH direct warning denies backup creation");
        TestAssert.True(zh.Contains("外部备份", StringComparison.Ordinal),
            "ZH direct warning requires an external backup");

        TestAssert.True(Text("en", edl.WarningKey).Contains("creates a safety backup",
                StringComparison.Ordinal),
            "EN EDL warning still promises the safety backup");
        TestAssert.True(Text("ru", edl.WarningKey).Contains("создаст резервную копию",
                StringComparison.Ordinal),
            "RU EDL warning still promises the safety backup");
        TestAssert.True(Text("zh-CN", edl.WarningKey).Contains("安全备份", StringComparison.Ordinal),
            "ZH EDL warning still promises the safety backup");

        foreach (var key in new[]
                 {
                     direct.TitleKey, direct.WarningKey, "unlock.directBackupTitle",
                     "unlock.directBackupText", "unlock.directBackupCheck",
                     "unlock.directBackupInputLabel", "unlock.directBackupConfirm"
                 })
            RequireKey(key);
        return Task.CompletedTask;
    }

    public static Task CrossModeConfirmationAsync()
    {
        var cache = new EdlConfirmationCache();
        cache.Confirm("NX769J", "USB\\VID_05C6&PID_9008\\X|COM5");
        TestAssert.True(cache.IsConfirmed("NX769J", "USB\\VID_05C6&PID_9008\\X|COM5"),
            "confirmed EDL target is cached");
        TestAssert.False(cache.IsConfirmed("NX769J", "USB\\VID_05C6&PID_9008\\X|COM6"),
            "a different EDL target is not confirmed");
        TestAssert.False(cache.IsConfirmed("NX799J", "USB\\VID_05C6&PID_9008\\X|COM5"),
            "a different model product is not confirmed");

        cache.PruneToLiveTargets(["USB\\VID_05C6&PID_9008\\Y|COM6"]);
        TestAssert.False(cache.IsConfirmed("NX769J", "USB\\VID_05C6&PID_9008\\X|COM5"),
            "target change on re-scan drops the cached confirmation");
        cache.Confirm("NX769J", "USB\\VID_05C6&PID_9008\\Y|COM6");
        cache.PruneToLiveTargets(["USB\\VID_05C6&PID_9008\\Y|COM6"]);
        TestAssert.True(cache.IsConfirmed("NX769J", "USB\\VID_05C6&PID_9008\\Y|COM6"),
            "the live target keeps its confirmation");
        cache.PruneToLiveTargets([]);
        TestAssert.Equal(0, cache.Count, "disconnect clears all cached EDL confirmations");

        var edl = new EdlTargetConfirmation("NX769J", "USB\\VID_05C6&PID_9008\\X|COM5", "COM5");
        TestAssert.True(CrossModeTargetGuard.RequiresFreshPhysicalConfirmation(
                edl, "FB-SERIAL-1", "NX769J"),
            "product equality alone is not proof for an EDL-to-fastboot transition");
        TestAssert.False(CrossModeTargetGuard.RequiresFreshPhysicalConfirmation(
                null, "FB-SERIAL-1", "NX769J"),
            "a pure fastboot flow without EDL does not need cross-mode confirmation");

        var spec = CrossModeTargetGuard.BuildFastbootConfirmation("FB-SERIAL-1", "NX769J", "NX769J");
        TestAssert.Equal("FB-SERIAL-1", spec.RequiredWord,
            "cross-mode confirmation requires typing the actual fastboot serial");
        TestAssert.False(spec.PhysicalLinkProven,
            "the app does not claim a proven physical link across EDL and fastboot");
        TestAssert.Equal("unlock.crossModeFastbootText", spec.MessageKey,
            "cross-mode confirmation uses a dedicated message");

        var en = string.Format(Text("en", spec.MessageKey),
            "FB-SERIAL-1", "NX769J", "NX769J");
        TestAssert.True(en.Contains("FB-SERIAL-1", StringComparison.Ordinal)
                        && en.Contains("NX769J", StringComparison.Ordinal),
            "EN cross-mode message shows the actual fastboot serial and product");
        TestAssert.True(en.Contains("not proof", StringComparison.OrdinalIgnoreCase),
            "EN cross-mode message says product equality is not proof");

        var ru = string.Format(Text("ru", spec.MessageKey),
            "FB-SERIAL-1", "NX769J", "NX769J");
        TestAssert.True(ru.Contains("FB-SERIAL-1", StringComparison.Ordinal)
                        && ru.Contains("не является доказательством", StringComparison.Ordinal),
            "RU cross-mode message shows the serial and denies product-only proof");

        var zh = string.Format(Text("zh-CN", spec.MessageKey),
            "FB-SERIAL-1", "NX769J", "NX769J");
        TestAssert.True(zh.Contains("FB-SERIAL-1", StringComparison.Ordinal)
                        && zh.Contains("并不构成证明", StringComparison.Ordinal),
            "ZH cross-mode message shows the serial and denies product-only proof");

        var thrown = false;
        try
        {
            CrossModeTargetGuard.BuildFastbootConfirmation("", "NX769J", "NX769J");
        }
        catch (ArgumentException)
        {
            thrown = true;
        }
        TestAssert.True(thrown, "cross-mode confirmation refuses an empty fastboot serial");

        foreach (var key in new[]
                 {
                     spec.TitleKey, spec.MessageKey, spec.CheckKey,
                     spec.InputLabelKey, spec.ConfirmKey,
                     "unlock.lockVerifiedByAppHeader", "unlock.lockUserAssertedHeader"
                 })
            RequireKey(key);
        return Task.CompletedTask;
    }

    public static Task ManualPartitionLocalizationAsync()
    {
        foreach (var key in new[]
                 {
                     "edl.confirmTargetTitle", "edl.confirmTargetText", "edl.confirmTargetCheck",
                     "edl.confirmTargetButton", "partition.manualTitle", "partition.manualText",
                     "nav.manualflash", "page.manualflash.subtitle", "partition.manualPickFromGpt",
                     "partition.manualNameLabel", "partition.manualImageLabel", "partition.manualBrowse",
                     "partition.manualWrite", "partition.manualHint", "partition.manualMissingName",
                     "partition.manualBadName", "partition.manualMissingImage",
                     "partition.manualImageNotFound", "partition.manualEmptyImage",
                     "partition.manualSparse", "partition.manualSparseExpanded",
                     "partition.manualReading", "partition.manualNotFound",
                     "partition.manualGptRefused", "partition.manualTooLarge",
                     "partition.manualConfirm", "partition.manualPartialWarning",
                     "partition.manualPickImage"
                 })
            RequireKey(key);

        TestAssert.True(Text("ru", "edl.confirmTargetCheck").Contains("физически",
                StringComparison.Ordinal),
            "RU EDL confirmation asks for a physical check");
        TestAssert.False(Text("ru", "edl.confirmTargetText").Contains("Введите код продукта",
                StringComparison.Ordinal),
            "RU EDL confirmation no longer asks for a product code");
        TestAssert.True(Text("ru", "partition.manualHint").Contains("vendor_a",
                StringComparison.Ordinal),
            "RU manual flash explains the exact slot name");
        return Task.CompletedTask;
    }

    public static Task LockRefusalsAsync()
    {
        var refusal = DeviceUiGuard.CheckAdbLockPreconditions("orange", "0", false, "");
        TestAssert.Equal(DeviceUiRefusalKind.VerifiedBootNotGreen, refusal?.Kind,
            "verified boot other than green blocks locking");
        TestAssert.Equal("orange", refusal!.Detail, "refusal reports the actual verified boot state");

        refusal = DeviceUiGuard.CheckAdbLockPreconditions("green", "1", true, "Magisk");
        TestAssert.Equal(DeviceUiRefusalKind.RootOrMagisk, refusal?.Kind,
            "root or Magisk blocks locking even when verified boot is green");
        TestAssert.Equal("Magisk", refusal!.Detail, "refusal reports the root manager");

        refusal = DeviceUiGuard.CheckAdbLockPreconditions("green", "1", false, "");
        TestAssert.Equal(DeviceUiRefusalKind.AlreadyLocked, refusal?.Kind,
            "an already locked phone with green verified boot is a no-op");
        TestAssert.Equal<DeviceUiRefusal?>(null,
            DeviceUiGuard.CheckAdbLockPreconditions("green", "0", false, ""),
            "green verified boot without root allows locking");

        var multi = Snapshot(DeviceMode.Fastboot, "FB1", 2, "FB1, FB2");
        TestAssert.Equal(DeviceUiRefusalKind.MultipleDevices,
            DeviceUiGuard.CheckFastbootLockTarget(multi)?.Kind,
            "multiple devices block a fastboot lock");

        var fastbootd = Snapshot(DeviceMode.Fastbootd, "FB3");
        TestAssert.Equal(DeviceUiRefusalKind.UserspaceFastboot,
            DeviceUiGuard.CheckFastbootLockTarget(fastbootd)?.Kind,
            "fastbootd instead of the bootloader blocks a lock");

        var adb = Snapshot(DeviceMode.Adb, "ADB1");
        TestAssert.Equal(DeviceUiRefusalKind.NotInFastboot,
            DeviceUiGuard.CheckFastbootLockTarget(adb)?.Kind,
            "ADB mode blocks a direct fastboot lock guard");
        TestAssert.Equal<DeviceUiRefusal?>(null,
            DeviceUiGuard.CheckFastbootLockTarget(Snapshot(DeviceMode.Fastboot, "FB4")),
            "a single fastboot target passes the lock guard");

        var model = new ToolboxModel { Product = "NX769J", EnglishName = "ZTE Test" };
        static string? Resolve(string product) => product.ToUpperInvariant() switch
        {
            "NX769J" => "NX769J",
            "NX799J" => "NX799J",
            _ => null
        };

        TestAssert.Equal<DeviceUiRefusal?>(null,
            DeviceUiGuard.CheckFastbootProduct("NX769J", model, Resolve),
            "matching fastboot product passes");
        TestAssert.Equal(DeviceUiRefusalKind.FastbootProductMismatch,
            DeviceUiGuard.CheckFastbootProduct("NX799J", model, Resolve)?.Kind,
            "product mismatch blocks lock/unlock");
        TestAssert.Equal(DeviceUiRefusalKind.FastbootProductMissing,
            DeviceUiGuard.CheckFastbootProduct("", model, Resolve)?.Kind,
            "missing fastboot product blocks lock/unlock");
        TestAssert.Equal(DeviceUiRefusalKind.FastbootProductNotSupported,
            DeviceUiGuard.CheckFastbootProduct("NX769J",
                new ToolboxModel { Product = "OTHER" }, Resolve)?.Kind,
            "non-NX/PQ selected product blocks lock/unlock");

        TestAssert.Equal(DeviceUiRefusalKind.LockStateNotVerified,
            DeviceUiGuard.CheckLockStateAfterCommand("")?.Kind,
            "empty unlocked state after lock is not proof");
        TestAssert.Equal(DeviceUiRefusalKind.LockStateNotVerified,
            DeviceUiGuard.CheckLockStateAfterCommand("yes")?.Kind,
            "unlocked=yes after lock is a failure");
        TestAssert.Equal<DeviceUiRefusal?>(null,
            DeviceUiGuard.CheckLockStateAfterCommand("no"),
            "unlocked=no after lock is accepted");
        TestAssert.Equal<DeviceUiRefusal?>(null,
            DeviceUiGuard.CheckLockStateAfterCommand("false"),
            "unlocked=false after lock is accepted");

        foreach (var kind in Enum.GetValues<DeviceUiRefusalKind>())
            RequireKey(DeviceUiMessage.Key(kind));
        return Task.CompletedTask;
    }

    private static DeviceSnapshot Snapshot(DeviceMode mode, string serial, int count = 1,
        string ambiguous = "", string fastbootProduct = "") => new()
    {
        Mode = mode,
        Serial = serial,
        DeviceCount = count,
        AmbiguousDevices = ambiguous,
        FastbootProduct = fastbootProduct
    };

    private static readonly Lazy<Dictionary<string, Dictionary<string, string>>> LanguageTables =
        new(LoadLanguageTables);

    private static Dictionary<string, Dictionary<string, string>> LoadLanguageTables()
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var code in new[] { "en", "ru", "zh-CN" })
            result[code] = LoadLanguage(code);
        return result;
    }

    private static Dictionary<string, string> LoadLanguage(string code)
    {
        var assembly = typeof(MainViewModel).Assembly;
        var name = assembly.GetManifestResourceNames().FirstOrDefault(n =>
            n.EndsWith("Localization." + code + ".json", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Embedded localization is missing: " + code);
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("Cannot open embedded localization: " + code);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidOperationException("Cannot parse embedded localization: " + code);
    }

    private static string Text(string code, string key) =>
        LanguageTables.Value[code].TryGetValue(key, out var value) && value.Length > 0
            ? value
            : throw new InvalidOperationException($"{code} localization key is missing: {key}");

    private static void RequireKey(string key)
    {
        foreach (var (code, table) in LanguageTables.Value)
            TestAssert.True(table.TryGetValue(key, out var value)
                            && !string.IsNullOrWhiteSpace(value),
                $"{code} localization key is present: {key}");
    }
}
