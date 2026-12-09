using System.Buffers.Binary;
using System.IO;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

public static class PnpSparseTests
{
    private const ushort Raw = 0xCAC1;
    private const ushort Fill = 0xCAC2;
    private const ushort DontCare = 0xCAC3;
    private const ushort CrcChunk = 0xCAC4;

    public static Task PnpPortMappingAsync()
    {
        var containerA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var containerB = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var containerC = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var containerD = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var containerE = Guid.Parse("55555555-5555-5555-5555-555555555555");

        var devices = new List<PnpDeviceNode>
        {
            new()
            {
                InstanceId = @"USB\VID_05C6&PID_9008&MI_00\AAA",
                DevInst = 10,
                ParentDevInst = 5,
                ParentInstanceId = @"USB\VID_05C6&PID_9008\AAA",
                ContainerId = containerA,
                HardwareIds = @"USB\VID_05C6&PID_9008&REV_0000 USB\VID_05C6&PID_9008",
                FriendlyName = "Qualcomm HS-USB QDLoader 9008"
            },
            new()
            {
                InstanceId = @"USB\VID_05C6&PID_9008&MI_00\BBB",
                DevInst = 20,
                ParentDevInst = 6,
                ParentInstanceId = @"USB\VID_05C6&PID_9008\BBB",
                ContainerId = Guid.Empty,
                HardwareIds = @"USB\VID_05C6&PID_9008&REV_0000 USB\VID_05C6&PID_9008",
                FriendlyName = "Qualcomm HS-USB QDLoader 9008"
            },
            new()
            {
                InstanceId = @"USB\VID_05C6&PID_9008\CCC",
                DevInst = 30,
                ContainerId = Guid.Empty,
                HardwareIds = @"USB\VID_05C6&PID_9008",
                FriendlyName = "Qualcomm HS-USB QDLoader 9008"
            },
            new()
            {
                InstanceId = @"USB\VID_05C6&PID_9008&MI_00\EEE",
                DevInst = 50,
                ContainerId = containerE,
                HardwareIds = @"USB\VID_05C6&PID_9008",
                FriendlyName = "Qualcomm HS-USB QDLoader 9008"
            },
            new()
            {
                InstanceId = @"USB\VID_05C6&PID_9008&MI_00\FFF",
                DevInst = 60,
                ContainerId = Guid.Empty,
                HardwareIds = @"USB\VID_05C6&PID_9008",
                FriendlyName = "Qualcomm HS-USB QDLoader 9008 (COM13)"
            },
            new()
            {
                InstanceId = @"USB\VID_05C6&PID_9008\GGG",
                DevInst = 70,
                ContainerId = Guid.Empty,
                HardwareIds = @"USB\VID_05C6&PID_9008",
                FriendlyName = "Qualcomm HS-USB QDLoader 9008",
                PortName = "COM17"
            },
            new()
            {
                InstanceId = @"USB\VID_0403&PID_6001\FTDI",
                DevInst = 40,
                ContainerId = containerC,
                HardwareIds = @"USB\VID_0403&PID_6001",
                FriendlyName = "USB Serial Port (COM3)",
                PortName = "COM3"
            }
        };

        var comPorts = new List<PnpComPort>
        {
            new()
            {
                PortName = "COM7",
                DevInst = 11,
                ParentDevInst = 5,
                ParentInstanceId = @"USB\VID_05C6&PID_9008\AAA",
                ContainerId = containerA,
                FriendlyName = "Qualcomm HS-USB QDLoader 9008 (COM7)",
                Source = "devkey-port-name"
            },
            new()
            {
                PortName = "COM9",
                DevInst = 21,
                ParentDevInst = 6,
                ParentInstanceId = @"USB\VID_05C6&PID_9008\BBB",
                ContainerId = Guid.Empty,
                FriendlyName = "Qualcomm HS-USB QDLoader 9008 (COM9)",
                Source = "devkey-port-name"
            },
            new()
            {
                PortName = "COM11",
                DevInst = 51,
                ContainerId = containerE,
                Source = "devkey-port-name"
            },
            new()
            {
                PortName = "COM12",
                DevInst = 52,
                ContainerId = containerE,
                Source = "devkey-port-name"
            },
            new()
            {
                PortName = "COM3",
                DevInst = 40,
                ContainerId = containerC,
                Source = "devkey-port-name"
            },
            new()
            {
                PortName = "COM4",
                DevInst = 41,
                ContainerId = containerD,
                Source = "devkey-port-name"
            }
        };

        var logs = new List<string>();
        var resolutions = DeviceDetector.ResolvePnpPorts(devices, comPorts, logs.Add);

        TestAssert.Equal(6, resolutions.Count, "Qualcomm resolution count");
        TestAssert.True(resolutions.All(r => r.Port.IsQualcomm), "only Qualcomm nodes are resolved");

        var containerMapped = resolutions.Single(r => r.InstanceId.EndsWith("AAA", StringComparison.Ordinal));
        TestAssert.True(containerMapped.Port.HasComPort, "container mapping finds a COM port");
        TestAssert.Equal("COM7", containerMapped.Port.Name, "container mapping uses its own COM");
        TestAssert.Equal("container-id", containerMapped.MappingSource, "container mapping source");

        var parentMapped = resolutions.Single(r => r.InstanceId.EndsWith("BBB", StringComparison.Ordinal));
        TestAssert.True(parentMapped.Port.HasComPort, "parent-chain mapping finds a COM port");
        TestAssert.Equal("COM9", parentMapped.Port.Name, "parent-chain mapping uses its own COM");
        TestAssert.Equal("parent-chain", parentMapped.MappingSource, "parent-chain mapping source");

        var usbOnly = resolutions.Single(r => r.InstanceId.EndsWith("CCC", StringComparison.Ordinal));
        TestAssert.False(usbOnly.Port.HasComPort, "USB-only 9008 stays without a COM port");
        TestAssert.Equal("USB 9008", usbOnly.Port.Name, "USB-only 9008 display name");
        TestAssert.Equal("none", usbOnly.MappingSource, "USB-only mapping source");

        var ambiguous = resolutions.Single(r => r.InstanceId.EndsWith("EEE", StringComparison.Ordinal));
        TestAssert.False(ambiguous.Port.HasComPort, "ambiguous COM candidates are not guessed");
        TestAssert.True(ambiguous.AmbiguousCom, "ambiguous COM candidates are reported");
        TestAssert.Equal("ambiguous", ambiguous.MappingSource, "ambiguous mapping source");

        var friendlyMapped = resolutions.Single(r => r.InstanceId.EndsWith("FFF", StringComparison.Ordinal));
        TestAssert.Equal("COM13", friendlyMapped.Port.Name, "friendly-name fallback stays on the same devnode");
        TestAssert.Equal("devnode", friendlyMapped.MappingSource, "friendly-name fallback mapping source");
        TestAssert.Equal("friendly-name", friendlyMapped.PortSource, "friendly-name port source");

        var propertyMapped = resolutions.Single(r => r.InstanceId.EndsWith("GGG", StringComparison.Ordinal));
        TestAssert.Equal("COM17", propertyMapped.Port.Name, "a port name kept only in the PnP property is mapped");
        TestAssert.Equal("devnode", propertyMapped.MappingSource, "PnP property mapping source");
        TestAssert.Equal("devnode-port-property", propertyMapped.PortSource, "PnP property port source");

        TestAssert.False(resolutions.Any(r => r.Port.Name is "COM3" or "COM4"),
            "unrelated serial ports are never mapped to Qualcomm");
        TestAssert.True(logs.Any(line => line.Contains("hardware=", StringComparison.Ordinal)
                                         && line.Contains("instance=", StringComparison.Ordinal)
                                         && line.Contains("container=", StringComparison.Ordinal)
                                         && line.Contains("friendly=", StringComparison.Ordinal)
                                         && line.Contains("mapping=", StringComparison.Ordinal)),
            "PnP resolution logs include hardware, instance, container, friendly and mapping");
        TestAssert.True(logs.Any(line => line.Contains("USB-only", StringComparison.Ordinal)),
            "PnP resolution logs record the USB-only case");
        TestAssert.True(logs.Any(line => line.Contains("ambiguous", StringComparison.Ordinal)),
            "PnP resolution logs record the ambiguous case");

        var reconnected = DeviceDetector.ResolvePnpPorts(
            new[] { devices[0] },
            new[]
            {
                new PnpComPort
                {
                    PortName = "COM21",
                    DevInst = 11,
                    ParentDevInst = 5,
                    ParentInstanceId = @"USB\VID_05C6&PID_9008\AAA",
                    ContainerId = containerA,
                    Source = "devkey-port-name"
                }
            });
        TestAssert.Equal("COM21", reconnected.Single().Port.Name,
            "a reconnect with a new COM is resolved fresh, not from a stale mapping");

        var physical = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var adbAndDiag = new[]
        {
            new PnpDeviceNode
            {
                InstanceId = @"USB\VID_18D1&PID_4EE7\SERIAL-PHYSICAL",
                ContainerId = physical,
                HardwareIds = @"USB\VID_18D1&PID_4EE7",
                FriendlyName = "Android ADB Interface"
            },
            new PnpDeviceNode
            {
                InstanceId = @"USB\VID_05C6&PID_901D&MI_02\SERIAL-PHYSICAL",
                ContainerId = physical,
                HardwareIds = @"USB\VID_05C6&PID_901D",
                FriendlyName = "Qualcomm HS-USB Diagnostics"
            }
        };
        TestAssert.Equal(physical.ToString("D"),
            DeviceDetector.SelectContainerForSerial(adbAndDiag, "SERIAL-PHYSICAL"),
            "ADB and DIAG interfaces in one USB container are physically matched");
        TestAssert.True(DeviceDetector.SelectContainerForSerial(adbAndDiag, "OTHER") is null,
            "a serial absent from PnP has no container proof");
        TestAssert.True(DeviceDetector.SelectContainerForSerial(
                adbAndDiag.Append(new PnpDeviceNode
                {
                    InstanceId = @"USB\VID_05C6&PID_901D&MI_02\SERIAL-PHYSICAL",
                    ContainerId = containerA,
                    HardwareIds = @"USB\VID_05C6&PID_901D"
                }), "SERIAL-PHYSICAL") is null,
            "conflicting containers for one serial are rejected");

        return Task.CompletedTask;
    }

    public static async Task SparseCrcVerificationAsync()
    {
        var root = NewTempFolder();
        try
        {
            var raw = Enumerable.Range(0, 4096).Select(i => (byte)(i * 31)).ToArray();
            var fill = new byte[] { 0x44, 0x33, 0x22, 0x11 };
            var fillExpanded = Enumerable.Range(0, 8192).Select(i => fill[i % fill.Length]).ToArray();
            var zeros = new byte[4096];
            var expanded = raw.Concat(fillExpanded).Concat(zeros).ToArray();
            var firstCrc = Crc32(raw);
            var finalCrc = Crc32(expanded);

            var valid = BuildSparse(4096,
                (Raw, 1, raw),
                (CrcChunk, 0, Le(firstCrc)),
                (Fill, 2, fill),
                (DontCare, 1, Array.Empty<byte>()),
                (CrcChunk, 0, Le(finalCrc)));
            var validPath = Path.Combine(root, "valid-crc.img");
            File.WriteAllBytes(validPath, valid);
            var info = SparseImage.Validate(validPath);
            TestAssert.Equal(4L, info.BlockCount, "CRC image block count");
            TestAssert.Equal(16384L, info.ExpandedSize, "CRC image expanded size");
            TestAssert.Equal(2, info.Crc32ChunkCount, "CRC checkpoint count");
            TestAssert.True(info.Crc32Verified, "CRC checkpoints match the streamed data");
            TestAssert.True(info.Crc32CoversAllBlocks, "the final CRC checkpoint covers all blocks");
            TestAssert.True(info.ContentVerified, "content CRC is verified for the whole image");

            var partial = BuildSparse(4096,
                (Raw, 1, raw),
                (CrcChunk, 0, Le(firstCrc)),
                (Fill, 2, fill));
            var partialPath = Path.Combine(root, "partial-crc.img");
            File.WriteAllBytes(partialPath, partial);
            var partialInfo = SparseImage.Validate(partialPath);
            TestAssert.True(partialInfo.Crc32Verified, "a mid-image CRC checkpoint is verified");
            TestAssert.False(partialInfo.Crc32CoversAllBlocks,
                "a mid-image CRC checkpoint does not claim whole-image coverage");
            TestAssert.False(partialInfo.ContentVerified,
                "partial CRC is reported as not fully content-verified");

            var noCrc = BuildSparse(4096,
                (Raw, 1, raw),
                (DontCare, 1, Array.Empty<byte>()));
            var noCrcPath = Path.Combine(root, "no-crc.img");
            File.WriteAllBytes(noCrcPath, noCrc);
            var noCrcInfo = SparseImage.Validate(noCrcPath);
            TestAssert.Equal(0, noCrcInfo.Crc32ChunkCount, "no CRC chunks are reported");
            TestAssert.False(noCrcInfo.Crc32Verified, "no content CRC is claimed without CRC chunks");
            TestAssert.False(noCrcInfo.ContentVerified, "structural validation is not content verification");

            var smallFill = new byte[] { 0x01, 0x02, 0x03, 0x04 };
            var smallExpanded = Enumerable.Range(0, 6).Select(i => smallFill[i % smallFill.Length]).ToArray();
            var small = BuildSparse(2,
                (Fill, 3, smallFill),
                (CrcChunk, 0, Le(Crc32(smallExpanded))));
            var smallPath = Path.Combine(root, "crc-small-block.img");
            File.WriteAllBytes(smallPath, small);
            TestAssert.True(SparseImage.Validate(smallPath).ContentVerified,
                "fill CRC stays aligned across stream buffer boundaries");

            var mismatch = BuildSparse(4096,
                (Raw, 1, raw),
                (CrcChunk, 0, Le(finalCrc + 1)));
            var mismatchPath = Path.Combine(root, "crc-mismatch.img");
            File.WriteAllBytes(mismatchPath, mismatch);
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(mismatchPath)),
                "a stored CRC mismatch is rejected");

            var tampered = (byte[])valid.Clone();
            tampered[28 + 12 + 100] ^= 0xFF;
            var tamperedPath = Path.Combine(root, "crc-tampered.img");
            File.WriteAllBytes(tamperedPath, tampered);
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(tamperedPath)),
                "tampered raw data is rejected by the CRC check");

            var trailingPath = Path.Combine(root, "crc-trailing.img");
            File.WriteAllBytes(trailingPath, valid.Concat(new byte[] { 0 }).ToArray());
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(trailingPath)),
                "trailing bytes are rejected");

            var truncatedPath = Path.Combine(root, "crc-truncated.img");
            File.WriteAllBytes(truncatedPath, valid.AsSpan(0, 28 + 12 + 1000).ToArray());
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(truncatedPath)),
                "a truncated raw chunk is rejected");

            var truncatedCrcPath = Path.Combine(root, "crc-truncated-checkpoint.img");
            File.WriteAllBytes(truncatedCrcPath, valid.AsSpan(0, valid.Length - 2).ToArray());
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(truncatedCrcPath)),
                "a truncated CRC checkpoint is rejected");

            var badBlockCount = (byte[])valid.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badBlockCount.AsSpan(16), 5);
            var badBlockPath = Path.Combine(root, "crc-bad-block-count.img");
            File.WriteAllBytes(badBlockPath, badBlockCount);
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(badBlockPath)),
                "a declared expanded size that disagrees with chunks is rejected");

            var badCrcChunk = BuildSparse(4096,
                (Raw, 1, raw),
                (CrcChunk, 1, Le(Crc32(raw))));
            var badCrcPath = Path.Combine(root, "crc-bad-chunk.img");
            File.WriteAllBytes(badCrcPath, badCrcChunk);
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(badCrcPath)),
                "a CRC chunk that declares blocks is rejected");

            var headerChecksum = BuildSparse(4096, (Raw, 1, raw));
            BinaryPrimitives.WriteUInt32LittleEndian(headerChecksum.AsSpan(24), Crc32(raw));
            var headerPath = Path.Combine(root, "header-checksum.img");
            File.WriteAllBytes(headerPath, headerChecksum);
            var headerInfo = SparseImage.Validate(headerPath);
            TestAssert.True(headerInfo.HeaderChecksumPresent, "the sparse header checksum is present");
            TestAssert.True(headerInfo.HeaderChecksumVerified, "the sparse header checksum matches");
            TestAssert.True(headerInfo.ContentVerified, "a verified header checksum proves the content");
            TestAssert.Equal("header-checksum-verified", headerInfo.ChecksumStatus,
                "the header checksum status is explicit");

            var badHeader = (byte[])headerChecksum.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badHeader.AsSpan(24), Crc32(raw) ^ 0xFFFFu);
            var badHeaderPath = Path.Combine(root, "header-checksum-bad.img");
            File.WriteAllBytes(badHeaderPath, badHeader);
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(badHeaderPath)),
                "a wrong sparse header checksum is rejected");

            var noHeader = BuildSparse(4096, (Raw, 1, raw));
            var noHeaderPath = Path.Combine(root, "header-checksum-absent.img");
            File.WriteAllBytes(noHeaderPath, noHeader);
            TestAssert.Equal("no-content-checksum", SparseImage.Validate(noHeaderPath).ChecksumStatus,
                "an absent header checksum is not mistaken for content verification");
        }
        finally
        {
            TryDelete(root);
        }
    }

    public static Task SparseLimitsAndCancellationAsync()
    {
        var root = NewTempFolder();
        try
        {
            var declared = BuildSparse(4096, (DontCare, 1, Array.Empty<byte>()));
            BinaryPrimitives.WriteUInt32LittleEndian(declared.AsSpan(16), uint.MaxValue);
            var declaredPath = Path.Combine(root, "declared-huge.img");
            File.WriteAllBytes(declaredPath, declared);
            TestAssert.Throws<InvalidDataException>(
                () => SparseImage.Validate(declaredPath, default, 1024L * 1024),
                "the declared expanded size is rejected before chunk work");
            TestAssert.Throws<InvalidDataException>(
                () => SparseImage.GetDeclaredExpandedSize(declaredPath),
                "the cheap declared-size check also enforces the hard limit");

            var valid = BuildSparse(4096, (Raw, 1, new byte[4096]));
            var validPath = Path.Combine(root, "cancel.img");
            File.WriteAllBytes(validPath, valid);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            TestAssert.Throws<OperationCanceledException>(
                () => SparseImage.Validate(validPath, cts.Token),
                "sparse validation observes cancellation");
            var destination = Path.Combine(root, "expanded.img");
            TestAssert.Throws<OperationCanceledException>(
                () => SparseImage.ExpandToFile(validPath, destination, cts.Token),
                "sparse expansion observes cancellation");
            TestAssert.False(File.Exists(destination),
                "cancelled expansion leaves no destination file");
        }
        finally
        {
            TryDelete(root);
        }
        return Task.CompletedTask;
    }

    private static byte[] BuildSparse(uint blockSize, params (ushort Type, uint Blocks, byte[] Data)[] chunks)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(0xED26FF3Au);
            writer.Write((ushort)1);
            writer.Write((ushort)0);
            writer.Write((ushort)28);
            writer.Write((ushort)12);
            writer.Write(blockSize);
            writer.Write((uint)chunks.Sum(chunk => (long)chunk.Blocks));
            writer.Write((uint)chunks.Length);
            writer.Write(0u);
            foreach (var (type, blocks, data) in chunks)
            {
                writer.Write(type);
                writer.Write((ushort)0);
                writer.Write(blocks);
                writer.Write((uint)(12 + data.Length));
                writer.Write(data);
            }
        }
        return memory.ToArray();
    }

    private static byte[] Le(uint value)
    {
        var buffer = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        return buffer;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var item in data)
        {
            crc ^= item;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    private static string NewTempFolder()
    {
        var path = Path.Combine(Path.GetTempPath(), "zte-toolbox-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
        }
    }
}
