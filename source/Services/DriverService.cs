using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace ZteToolbox.Services;

public enum SecureBootState
{
    Unknown,
    Disabled,
    Enabled
}

public sealed record DriverCertificateInfo(
    string Subject,
    string Issuer,
    string Thumbprint,
    DateTime NotAfter,
    string Sha256);

public sealed class DriverService
{
    private const string ExpectedCertificateSha256 =
        "D7F2C685F0AADF936BF6CC96C8FF5A9BB79973C6A0BC9DDD98F30813F20760F6";

    private readonly IProcessRunner _process;
    private readonly PayloadPaths _paths;
    private readonly LogService _log;

    public DriverService(IProcessRunner process, PayloadPaths paths, LogService log)
    {
        _process = process;
        _paths = paths;
        _log = log;
    }

    public string DriverRoot => Path.Combine(_paths.DriversDirectory, "qdloader");
    public string Amd64Inf => Path.Combine(DriverRoot, "amd64", "qcser.inf");
    public string X86Inf => Path.Combine(DriverRoot, "x86", "qcser.inf");
    public string Certificate => Path.Combine(DriverRoot, "qcusbtest.cer");
    public string Installer64 => Path.Combine(_paths.DriversDirectory, "QDLoader_HS-USB_Driver_64bit_Setup.exe");
    public string Installer32 => Path.Combine(_paths.DriversDirectory, "QDLoader_HS-USB_Driver_32bit_Setup.exe");

    public SecureBootState SecureBootState
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
                var value = key?.GetValue("UEFISecureBootEnabled");
                if (value is null) return SecureBootState.Unknown;
                return Convert.ToInt32(value) == 1
                    ? SecureBootState.Enabled
                    : SecureBootState.Disabled;
            }
            catch (Exception ex)
            {
                _log.Warn("driver", "Secure Boot state could not be read: " + ex.Message);
                return SecureBootState.Unknown;
            }
        }
    }

    public bool IsSecureBootEnabled => SecureBootState == SecureBootState.Enabled;

    public async Task<bool> IsTestSigningEnabledAsync(CancellationToken ct = default)
    {
        var result = await _process.RunAsync(Path.Combine(Environment.SystemDirectory, "bcdedit.exe"),
            ["/enum", "{current}"], source: "bcdedit", timeout: TimeSpan.FromSeconds(20),
            cancellationToken: ct, mirrorOutput: false);
        return result.Combined.Contains("testsigning", StringComparison.OrdinalIgnoreCase)
               && result.Combined.Split('\n').Any(line =>
                   line.Contains("testsigning", StringComparison.OrdinalIgnoreCase)
                   && line.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()
                       ?.Equals("Yes", StringComparison.OrdinalIgnoreCase) == true);
    }

    public async Task<string> GetDriverServiceStateAsync(CancellationToken ct = default)
    {
        var result = await _process.RunAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"),
            ["query", "qcusbser"], source: "driver", timeout: TimeSpan.FromSeconds(15),
            cancellationToken: ct, mirrorOutput: false);
        if (!result.Success) return "not-installed";
        if (result.Combined.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return "running";
        if (result.Combined.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)
            || result.Combined.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase)) return "installed";
        return "installed";
    }

    public DriverCertificateInfo? TryReadCertificateInfo()
    {
        if (!File.Exists(Certificate)) return null;
        try
        {
            using var cert = X509CertificateLoader.LoadCertificateFromFile(Certificate);
            var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Certificate)));
            return new DriverCertificateInfo(cert.Subject, cert.Issuer,
                cert.Thumbprint, cert.NotAfter, sha);
        }
        catch (Exception ex)
        {
            _log.Warn("driver-cert", "Could not read the bundled certificate: " + ex.Message);
            return null;
        }
    }

    public async Task<bool> InstallQualcommDriverAsync(CancellationToken ct = default)
    {
        if (!File.Exists(Amd64Inf))
            throw new FileNotFoundException("The bundled qcser.inf driver was not found.", Amd64Inf);

        var certificate = TryReadCertificateInfo()
            ?? throw new InvalidDataException(
                "The bundled qcusbtest.cer certificate is missing or unreadable. " +
                "Refusing to install a driver without its test certificate.");
        if (!certificate.Sha256.Equals(ExpectedCertificateSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The bundled test certificate does not match the audited release (SHA-256 " +
                certificate.Sha256 + "). Refusing to add an unexpected certificate to the Windows stores.");
        if (certificate.NotAfter <= DateTime.Now)
            throw new InvalidDataException(
                "The bundled test certificate expired on " + certificate.NotAfter.ToString("u") + ".");
        _log.Info("driver-cert",
            $"Certificate subject: {certificate.Subject}; issuer: {certificate.Issuer}; " +
            $"thumbprint: {certificate.Thumbprint}; SHA-256: {certificate.Sha256}; " +
            $"valid until: {certificate.NotAfter:u}");

        if (SecureBootState == SecureBootState.Enabled)
            _log.Warn("driver", "Secure Boot is enabled. A test-signed kernel driver may not load until Secure Boot is disabled.");
        else if (SecureBootState == SecureBootState.Unknown)
            _log.Warn("driver", "Secure Boot state is unknown. Do not assume the test driver will load.");

        if (!await IsTestSigningEnabledAsync(ct))
            _log.Warn("driver", "Windows test signing is disabled. The driver may show Code 52 until you enable it and reboot.");

        if (File.Exists(Certificate))
        {
            await AddCertificateAsync("Root", ct);
            await AddCertificateAsync("TrustedPublisher", ct);
        }

        var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        _log.Info("driver", "Installing Qualcomm QDLoader HS-USB driver from qcser.inf...");
        var result = await _process.RunAsync(pnputil, ["/add-driver", Amd64Inf, "/install"],
            source: "driver", timeout: TimeSpan.FromMinutes(3), cancellationToken: ct);
        if (!result.Success)
        {
            _log.Error("driver", "pnputil failed: " + result.Combined);
            return false;
        }

        await _process.RunAsync(pnputil, ["/scan-devices"], source: "driver",
            timeout: TimeSpan.FromMinutes(2), cancellationToken: ct, mirrorOutput: false);
        _log.Success("driver", "Qualcomm QDLoader driver installed.");
        return true;
    }

    private async Task AddCertificateAsync(string store, CancellationToken ct)
    {
        var certutil = Path.Combine(Environment.SystemDirectory, "certutil.exe");
        var result = await _process.RunAsync(certutil, ["-addstore", "-f", store, Certificate],
            source: "driver-cert", timeout: TimeSpan.FromMinutes(1), cancellationToken: ct);
        if (!result.Success)
            throw new InvalidOperationException(
                $"Certificate import into LocalMachine\\{store} failed: " + result.Combined);
        _log.Info("driver-cert", $"Test certificate added to LocalMachine\\{store}.");
    }

    public async Task<bool> RemoveCertificateAsync(CancellationToken ct = default)
    {
        var certificate = TryReadCertificateInfo();
        if (certificate is null)
            throw new InvalidDataException("The bundled qcusbtest.cer certificate is missing or unreadable.");
        if (!certificate.Sha256.Equals(ExpectedCertificateSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The bundled certificate does not match the audited release. Refusing to remove an unexpected certificate.");
        var certutil = Path.Combine(Environment.SystemDirectory, "certutil.exe");
        var ok = true;
        foreach (var store in new[] { "Root", "TrustedPublisher" })
        {
            var result = await _process.RunAsync(certutil,
                ["-delstore", store, certificate.Thumbprint], source: "driver-cert",
                timeout: TimeSpan.FromMinutes(1), cancellationToken: ct);
            if (result.Success)
                _log.Info("driver-cert", $"Certificate removed from LocalMachine\\{store}.");
            else
            {
                ok = false;
                _log.Warn("driver-cert",
                    $"Certificate removal from LocalMachine\\{store} returned an error: " + result.Combined);
            }
        }
        return ok;
    }

    public async Task<bool> SetTestSigningAsync(bool enabled, CancellationToken ct = default)
    {
        var bcdedit = Path.Combine(Environment.SystemDirectory, "bcdedit.exe");
        var result = await _process.RunAsync(bcdedit, ["/set", "testsigning", enabled ? "on" : "off"],
            source: "bcdedit", timeout: TimeSpan.FromSeconds(30), cancellationToken: ct);
        if (!result.Success)
            _log.Error("bcdedit", result.Combined);
        return result.Success;
    }

    public void OpenInstaller(bool sixtyFourBit)
    {
        var file = sixtyFourBit ? Installer64 : Installer32;
        if (!File.Exists(file))
            throw new FileNotFoundException("Driver installer not found", file);
        Process.Start(new ProcessStartInfo { FileName = file, UseShellExecute = true });
    }

    public void RestartComputer(int seconds = 10)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
            Arguments = $"/r /t {Math.Max(2, seconds)} /c \"ZTE Toolbox: reboot to apply driver test signing\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }
}
