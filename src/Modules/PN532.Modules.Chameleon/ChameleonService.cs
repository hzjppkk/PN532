using System.Globalization;
using Crapto1Sharp;
using PN532.Contracts;
using PN532.Core.Cards;
using PN532.Platform.Serial;

namespace PN532.Modules.Chameleon;

internal sealed class ChameleonService(ISerialPorts ports, IPortOwnership ownership) : IChameleonService
{
    private const int BaudRate = 115200;

    private readonly DeviceSession<ChameleonLink> _session = new(ports, ownership, "变色龙");

    public int SlotCount => 8;

    public string? Port => _session.Port;

    public IReadOnlyList<string> PortNames() => _session.PortNames();

    public async Task<string> ConnectAsync(string port, CancellationToken cancel)
    {
        var version = await _session.ConnectAsync(port, BaudRate, controlLines: true, (stream, token) =>
        {
            var link = new ChameleonLink(stream) { Cancel = token };
            if (port.StartsWith("BLE:", StringComparison.Ordinal))
            {
                try { stream.Write("HELP\r\n"u8); }
                catch { }
            }

            var ver = link.Query("PCRPANDA?");
            return ver.Contains("Chameleon", StringComparison.Ordinal)
                ? (link, ver)
                : throw new DeviceException($"不是已支持的变色龙 GP 设备：{ver}");
        }, cancel);
        if (port.StartsWith("BLE:", StringComparison.Ordinal))
        {
            _session.EnableKeepAlive(TimeSpan.FromSeconds(10), link =>
            {
                link.Cancel = CancellationToken.None;
                _ = link.Query("SETTING?");
            });
        }

        return version;
    }

    public void Disconnect() => _session.Disconnect();

    public Task<SlotInfo> QuerySlotAsync(int slot, CancellationToken cancel) => Run(slot, cancel, link =>
        new SlotInfo(slot, link.Query("UID?"), link.Query("CONFIG?"), MemorySize(link)));

    public Task<UploadResult> UploadAsync(int slot, CardImage image, IProgress<DeviceProgress>? progress,
        CancellationToken cancel)
    {
        // All input checks come before the slot is touched.
        var config = image.Layout.SectorCount switch
        {
            16 => "MF_CLASSIC_1K",
            40 => "MF_CLASSIC_4K",
            var n => throw new DeviceException($"变色龙上传只支持 1K 与 4K 数据，当前为 {n} 扇区。"),
        };
        if (!image.IsComplete)
            throw new DeviceException("数据含未知字节，请先补全后再上传。");
        var data = image.ToBytes();
        if (IsSevenByteUid(data))
            config += "_7B";

        return Run(slot, cancel, link =>
        {
            link.Command($"CONFIG={config}");
            link.Command("PCRUPLOAD");
            link.Send(data, (done, total) => progress?.Report(new(done, total, "上传")));
            link.Command("STORE");

            link.Command("DOWNLOAD");
            var back = link.Receive(data.Length, (done, total) => progress?.Report(new(done, total, "下载校验")));
            const int size = CardLayout.BlockSize;
            return new UploadResult(Enumerable.Range(0, image.Layout.BlockCount)
                .Where(block => !data.AsSpan(block * size, size).SequenceEqual(back.AsSpan(block * size, size)))
                .ToList());
        });
    }

    public Task<CardImage> DownloadAsync(int slot, IProgress<DeviceProgress>? progress, CancellationToken cancel) =>
        Run(slot, cancel, link =>
        {
            var size = MemorySize(link);
            if (CardLayout.FromByteLength(size) is null)
                throw new DeviceException($"卡槽容量 {size} 字节不是已支持的 MIFARE Classic 布局。");
            link.Command("DOWNLOAD");
            // Truncate by size: stripping trailing 0x1A, as the original does, would eat real data.
            var data = link.Receive(size, (done, total) => progress?.Report(new(done, total, "下载")));
            return CardImage.FromBytes(data.AsSpan(0, size));
        });

    public Task<ChameleonDetectionResult> ReadDetectionAndRecoverKeysAsync(
        uint uid32,
        IProgress<DeviceProgress>? progress,
        CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        link.Command("PCRDETECTION?");
        var raw = link.ReceiveVariable(done => progress?.Report(new(done, Math.Max(done, 1), "下载侦测数据")));

        var records = new List<DetectionRecord>();
        for (var offset = 0; offset + DetectionRecord.FrameLength <= raw.Length; offset += DetectionRecord.FrameLength)
        {
            var slice = raw.AsSpan(offset, DetectionRecord.FrameLength);
            // Stop at trailing XMODEM 0x1A padding or empty zero records.
            if (slice[0] == 0x1A && slice[1] == 0x1A)
                break;
            if (!DetectionRecord.TryParse(slice, out var rec))
                continue;
            if (rec.Nt == 0 && rec.NrEnc == 0 && rec.ArEnc == 0)
                continue;
            records.Add(rec);
        }

        var recovered = new List<RecoveredKey>();
        foreach (var group in records.GroupBy(r => (Sector: r.BlockNumber / 4, IsKeyB: r.AuthType == 0x61)))
        {
            var items = group.ToList();
            if (items.Count < 2)
                continue;

            ulong? found = null;
            for (var i = 0; i < items.Count && found is null; i++)
            {
                for (var j = i + 1; j < items.Count && found is null; j++)
                {
                    cancel.ThrowIfCancellationRequested();
                    found = RecoverKey32(uid32, items[i], items[j]);
                }
            }

            if (found is { } key48)
                recovered.Add(new RecoveredKey(group.Key.Sector, group.Key.IsKeyB, key48.ToString("X12", CultureInfo.InvariantCulture)));
        }

        return new ChameleonDetectionResult(records.Count, recovered);
    });

    public Task ClearDetectionAsync(CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        link.Command("PCRDETECTION=0");
        return true;
    });

    public Task<string> QueryGroupAsync(CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        return link.Query("GROUPS?");
    });

    public Task SetGroupAsync(int group, CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        link.Command($"GROUPS={group}");
        return true;
    });

    public Task SetSakModeAsync(bool enabled, CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        link.Command(enabled ? "SAKMODE=1" : "SAKMODE=0");
        return true;
    });

    public Task SetUidModeAsync(bool enabled, CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        link.Command(enabled ? "UIDMODE=1" : "UIDMODE=0");
        return true;
    });

    public Task IdentifyAsync(CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        link.Command("IDENTIFY");
        return true;
    });

    public Task ClearSlotAsync(int slot, CancellationToken cancel) => Run(slot, cancel, link =>
    {
        link.Command("CLEAR");
        link.Command("STORE");
        return true;
    });

    public Task ConfigureSlotAsync(int slot, string config, string? uidHex, CancellationToken cancel) => Run(slot, cancel, link =>
    {
        link.Command($"CONFIG={config}");
        if (!string.IsNullOrWhiteSpace(uidHex))
            link.Command($"UID={uidHex.Trim().ToUpperInvariant()}");
        link.Command("STORE");
        return true;
    });

    public Task ResetAsync(CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        link.Command("RESET");
        return true;
    });

    public Task<string> QueryRssiAsync(CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        return link.Query("RSSI?");
    });

    public Task SetButtonAsync(string buttonName, string action, CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        link.Command($"{buttonName}={action}");
        return true;
    });

    public Task<string> SendRawCommandAsync(string command, CancellationToken cancel) => _session.RunAsync(link =>
    {
        link.Cancel = cancel;
        return link.QueryRaw(command);
    });

    private static ulong? RecoverKey32(uint uid32, DetectionRecord first, DetectionRecord second)
    {
        var ks2 = first.ArEnc ^ Crypto1.PrngSuccessor(first.Nt, 64);
        var expectedAr1Plain = Crypto1.PrngSuccessor(second.Nt, 64);

        foreach (var state in Crapto1.LfsrRecovery32(ks2, 0))
        {
            var rolled = state;
            Crapto1.LfsrRollbackWord(ref rolled, 0, false);
            Crapto1.LfsrRollbackWord(ref rolled, first.NrEnc, true);
            Crapto1.LfsrRollbackWord(ref rolled, first.Nt ^ uid32, false);
            var candidate = rolled.Lfsr;

            var check = new Crypto1State(candidate);
            Crypto1.Crypto1Word(ref check, second.Nt ^ uid32, false);
            Crypto1.Crypto1Word(ref check, second.NrEnc, true);
            if ((expectedAr1Plain ^ Crypto1.Crypto1Word(ref check, 0, false)) == second.ArEnc)
                return candidate;
        }

        return null;
    }

    public void Dispose() => _session.Dispose();

    // Same heuristic as the original program (frm_main.method_34).
    private static bool IsSevenByteUid(byte[] data) =>
        ((byte)(data[0] ^ data[1] ^ data[2] ^ data[3]) != data[4] || (data[6] & 0xC0) != 0) && (data[8] & 0xC0) == 0x40;

    private static int MemorySize(ChameleonLink link)
    {
        var text = link.Query("MEMSIZE?");
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) && size > 0
            ? size
            : throw new LinkException($"MEMSIZE 响应无法识别：{text}");
    }

    private Task<T> Run<T>(int slot, CancellationToken cancel, Func<ChameleonLink, T> operation)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slot, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(slot, SlotCount);

        return _session.RunAsync(link =>
        {
            link.Cancel = cancel;
            link.Command($"SETTING={slot}");
            // Confirm the selection so data never lands in another slot.
            var active = link.Query("SETTING?");
            if (string.Concat(active.Where(char.IsAsciiDigit)) != slot.ToString(CultureInfo.InvariantCulture))
                throw new DeviceException($"卡槽切换失败，设备报告：{active}");
            return operation(link);
        });
    }
}
