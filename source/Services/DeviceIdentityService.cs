using System.Security.Cryptography;
using System.Text;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

/// <summary>
/// Hashed, versioned physical-device fingerprint. Raw serial numbers, IMEI and
/// USB instance paths never enter a backup manifest or a log line.
/// </summary>
public static class DeviceIdentityService
{
    public const int CurrentSchemeVersion = 2;
    private const string Domain = "zte-toolbox-device-v2";

    public static DestructiveOperationIdentity? FromSnapshot(DeviceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var product = FirstNonEmpty(snapshot.Product, snapshot.FastbootProduct, snapshot.DeviceName);
        var serial = snapshot.Serial.Trim();
        var container = UniquePortContainer(snapshot.Ports);
        if (HasConflictingContainers(snapshot.Ports))
            return null;

        if (!string.IsNullOrWhiteSpace(serial) && !IsPlaceholderSerial(serial))
            return FromSerial(product, serial, container);

        if (!string.IsNullOrWhiteSpace(container))
        {
            var containerToken = Hash(
                $"{Domain}|usb-container|{product.ToUpperInvariant()}|{container}");
            return new DestructiveOperationIdentity
            {
                SchemeVersion = CurrentSchemeVersion,
                TokenSha256 = containerToken,
                SerialTokenSha256 = "",
                UsbContainerSha256 = containerToken,
                Source = "usb-container",
                Confidence = "pnp-container",
                Verified = true,
                Product = product
            };
        }

        return null;
    }

    /// <summary>
    /// Builds a serial-backed identity from a known product/serial pair and an
    /// optional USB container observed on the diagnostic interface.
    /// </summary>
    public static DestructiveOperationIdentity FromSerial(string product, string serial,
        string? usbContainer, string source = "adb-serial")
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("A serial number is required.", nameof(serial));
        if (IsPlaceholderSerial(serial))
            throw new ArgumentException(
                "The serial is a generic or placeholder value and is not physical-device proof.",
                nameof(serial));
        var serialToken = Hash($"{Domain}|serial|{product.ToUpperInvariant()}|{serial.Trim()}");
        var containerToken = string.IsNullOrWhiteSpace(usbContainer)
            ? ""
            : Hash($"{Domain}|usb-container|{product.ToUpperInvariant()}|{usbContainer.Trim().ToUpperInvariant()}");
        return new DestructiveOperationIdentity
        {
            SchemeVersion = CurrentSchemeVersion,
            TokenSha256 = serialToken,
            SerialTokenSha256 = serialToken,
            UsbContainerSha256 = containerToken,
            Source = string.IsNullOrWhiteSpace(containerToken)
                ? source : source + "+usb-container",
            Confidence = "verified",
            Verified = true,
            Product = product
        };
    }

    /// <summary>
    /// Combines an identity captured in Android/fastboot with the live EDL USB
    /// container. The resulting token proves both the serial and the physical USB
    /// device used for the destructive operation, so swapping phones between the
    /// backup and the flash cannot reuse the rollback backup.
    /// </summary>
    public static DestructiveOperationIdentity? CombineWithEdl(
        DestructiveOperationIdentity? preEdl, PortInfo? edlPort)
    {
        var container = PortContainer(edlPort);
        if (string.IsNullOrWhiteSpace(container)) return preEdl;
        var product = preEdl?.Product ?? "";
        var containerToken = Hash(
            $"{Domain}|usb-container|{product.ToUpperInvariant()}|{container}");
        if (preEdl is { Verified: true } && !string.IsNullOrWhiteSpace(preEdl.TokenSha256))
        {
            return new DestructiveOperationIdentity
            {
                SchemeVersion = CurrentSchemeVersion,
                // A serial-based token stays stable across modes and USB ports. The
                // EDL container is stored separately as evidence for EDL-only recovery.
                TokenSha256 = preEdl.TokenSha256,
                SerialTokenSha256 = preEdl.SerialTokenSha256,
                UsbContainerSha256 = containerToken,
                Source = preEdl.Source + "+edl-container",
                Confidence = "verified",
                Verified = true,
                Product = product,
                CapturedUtc = preEdl.CapturedUtc
            };
        }

        return new DestructiveOperationIdentity
        {
            SchemeVersion = CurrentSchemeVersion,
            TokenSha256 = containerToken,
            SerialTokenSha256 = "",
            UsbContainerSha256 = containerToken,
            Source = "edl-container",
            Confidence = "pnp-container",
            Verified = true,
            Product = product
        };
    }

    public static bool IsPlaceholderSerial(string? serial)
    {
        var value = serial?.Trim() ?? "";
        if (value.Length == 0) return true;
        if (value.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase)) return true;
        var upper = value.ToUpperInvariant();
        if (upper is "UNKNOWN" or "UNNAMED" or "NONE" or "NULL" or "N/A" or "NA"
            or "SERIAL" or "SERIALNO" or "ANDROID" or "0123456789ABCDEF"
            or "0123456789" or "1234567890" or "123456789" or "0000000000000000"
            or "ABCDEF0123456789" or "0123456789ABCDEF0123456789ABCDEF")
            return true;
        if (upper.All(c => c == upper[0])) return true;
        return upper.All(c => c is '0' or 'F' or 'X' or '?');
    }

    private static bool HasConflictingContainers(IEnumerable<PortInfo> ports)
    {
        foreach (var group in ports.Where(port => port.HasComPort)
                     .GroupBy(port => (port.IsEdl, port.IsDiag)))
        {
            var containers = group.Select(PortContainer)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            if (containers > 1) return true;
        }
        return false;
    }

    public static string? PortContainer(PortInfo? port)
    {
        if (port is null || string.IsNullOrWhiteSpace(port.ContainerId)) return null;
        return port.ContainerId.Trim().ToUpperInvariant();
    }

    public static string? UniquePortContainer(IEnumerable<PortInfo> ports)
    {
        var containers = ports
            .Where(p => p is { HasComPort: true } && (p.IsEdl || p.IsDiag))
            .Select(PortContainer)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return containers.Count == 1 ? containers[0] : null;
    }

    public static bool IsSameVerifiedDevice(DestructiveOperationIdentity? expected,
        DestructiveOperationIdentity? current)
    {
        if (expected is null || current is null) return false;
        if (!expected.Verified || !current.Verified) return false;
        if (expected.SchemeVersion != current.SchemeVersion) return false;
        if (string.IsNullOrWhiteSpace(expected.TokenSha256)
            || string.IsNullOrWhiteSpace(current.TokenSha256)) return false;

        var expectedSerial = expected.SerialTokenSha256;
        var currentSerial = current.SerialTokenSha256;
        if (!string.IsNullOrWhiteSpace(expectedSerial) && !string.IsNullOrWhiteSpace(currentSerial))
            return expectedSerial.Equals(currentSerial, StringComparison.OrdinalIgnoreCase);

        // An EDL-only session has no serial token. In that case the recorded EDL
        // container is the only physical proof, so it must match exactly.
        if (!string.IsNullOrWhiteSpace(expected.UsbContainerSha256)
            && !string.IsNullOrWhiteSpace(current.UsbContainerSha256))
            return expected.UsbContainerSha256.Equals(current.UsbContainerSha256,
                StringComparison.OrdinalIgnoreCase);

        // Compatibility for callers that supply a complete token but no separate
        // evidence components (tests and externally constructed identities).
        return string.IsNullOrWhiteSpace(expectedSerial)
               && string.IsNullOrWhiteSpace(currentSerial)
               && expected.TokenSha256.Equals(current.TokenSha256,
                   StringComparison.OrdinalIgnoreCase);
    }

    public static string ShortToken(DestructiveOperationIdentity? identity) =>
        identity is { TokenSha256.Length: >= 12 }
            ? identity.TokenSha256[..12]
            : "unknown";

    public static string? Validate(DestructiveOperationIdentity? identity)
    {
        if (identity is null) return "The device identity is missing.";
        if (identity.SchemeVersion != CurrentSchemeVersion)
            return $"Unknown device identity scheme version {identity.SchemeVersion}.";
        if (!DestructiveOperationJournalStore.IsSha256(identity.TokenSha256))
            return "The device identity has an invalid token.";
        if (!string.IsNullOrWhiteSpace(identity.SerialTokenSha256)
            && !DestructiveOperationJournalStore.IsSha256(identity.SerialTokenSha256))
            return "The device identity has an invalid serial token.";
        if (!string.IsNullOrWhiteSpace(identity.UsbContainerSha256)
            && !DestructiveOperationJournalStore.IsSha256(identity.UsbContainerSha256))
            return "The device identity has an invalid USB-container token.";
        if (string.IsNullOrWhiteSpace(identity.Source)
            || string.IsNullOrWhiteSpace(identity.Confidence))
            return "The device identity has no source or confidence.";
        if (!identity.Verified)
            return "The device identity is explicitly unverified.";
        return null;
    }

    public static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";
}