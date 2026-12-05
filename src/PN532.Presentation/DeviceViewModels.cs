using System.ComponentModel;
using PN532.Contracts;
using PN532.Core.Cards;

namespace PN532.Presentation;

/// <summary>Connection state and single-operation execution shared by the device pages. UI thread only.</summary>
public abstract class DeviceViewModel : INotifyPropertyChanged
{
    private CancellationTokenSource? _operation;

    public IReadOnlyList<string> Ports { get; private set; } = [];
    public string? SelectedPort { get; set; }

    public string LowFreqIdHex { get; set; } = "";
    public string LowFreqHidHex { get; set; } = "";

    public bool IsBusy => _operation is not null;
    public bool IsConnected => ConnectedPort is not null;
    public bool CanConnect => !IsBusy && !IsConnected;
    public bool CanOperate => !IsBusy && IsConnected;
    public bool CanDisconnect => !IsBusy && IsConnected;

    /// <summary>Outcome of the last operation, or the stage of the running one.</summary>
    public string Status { get; protected set; } = "未连接";

    /// <summary>0..100.</summary>
    public int Percent { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected abstract string? ConnectedPort { get; }

    protected abstract IReadOnlyList<string> ListPorts();

    protected abstract Task<string> ConnectCoreAsync(string port, CancellationToken cancel);

    protected abstract void DisconnectCore();

    public void RefreshPorts()
    {
        Ports = ListPorts();
        if (SelectedPort is null || !Ports.Contains(SelectedPort))
            SelectedPort = Ports.Count > 0 ? Ports[0] : null;
        if (Ports.Count == 0)
            Status = "未发现串口";
        Notify();
    }

    public Task ConnectAsync() => RunAsync("连接中…", async (_, cancel) =>
    {
        var port = SelectedPort ?? throw new DeviceException("请选择串口。");
        return $"已连接 {port}：{await ConnectCoreAsync(port, cancel)}";
    });

    public void Disconnect()
    {
        DisconnectCore();
        Status = "未连接";
        Notify();
    }

    public void Cancel() => _operation?.Cancel();

    /// <param name="operation">Returns the status text to show on success.</param>
    protected async Task RunAsync(string stage, Func<IProgress<DeviceProgress>, CancellationToken, Task<string>> operation)
    {
        if (IsBusy)
            return;
        using var source = new CancellationTokenSource();
        _operation = source;
        Status = stage;
        Percent = 0;
        Notify();

        var progress = new Progress<DeviceProgress>(p =>
        {
            // A report may be delivered after the operation has already ended.
            if (_operation != source)
                return;
            Percent = p.Total == 0 ? 0 : p.Done * 100 / p.Total;
            Status = p.Stage;
            Notify();
        });

        string result;
        try
        {
            result = await operation(progress, source.Token);
        }
        catch (OperationCanceledException)
        {
            result = "已取消";
        }
        catch (Exception ex)
        {
            result = $"失败：{ex.Message}";
        }

        _operation = null;
        Percent = 0;
        Status = IsConnected ? result : $"{result}（未连接）";
        Notify();
    }

    // An empty name refreshes every binding on this object.
    protected void Notify(string propertyName = "") => PropertyChanged?.Invoke(this, new(propertyName));
}

public sealed record LayoutChoice(string Label, CardLayout? Layout);

public sealed class ReaderViewModel : DeviceViewModel
{
    private readonly IReaderService _reader;
    private readonly IDocumentWorkspace _workspace;
    private readonly Func<bool> _confirmDiscard;
    private readonly Action<IEnumerable<string>>? _saveKeys;
    private readonly Func<IReadOnlyList<string>>? _loadCommunityKeys;

    public ReaderViewModel(
        IReaderService reader,
        IDocumentWorkspace workspace,
        Func<bool> confirmDiscard,
        Func<IReadOnlyList<string>>? loadKeys = null,
        Action<IEnumerable<string>>? saveKeys = null,
        Func<IReadOnlyList<string>>? loadCommunityKeys = null)
    {
        _reader = reader;
        _workspace = workspace;
        _confirmDiscard = confirmDiscard;
        _saveKeys = saveKeys;
        _loadCommunityKeys = loadCommunityKeys;

        var initialKeys = loadKeys?.Invoke();
        KeysText = initialKeys is { Count: > 0 }
            ? string.Join(Environment.NewLine, initialKeys)
            : string.Join(Environment.NewLine, "FFFFFFFFFFFF", "A0A1A2A3A4A5", "D3F7D3F7D3F7", "000000000000");
    }

    public IReadOnlyList<LayoutChoice> LayoutChoices { get; } =
    [
        new("自动（按 SAK）", null),
        .. CardLayout.Supported.Select(l => new LayoutChoice($"{l.SectorCount} 扇区（{l.ByteLength}B）", l)),
    ];

    public LayoutChoice SelectedLayout { get; set; } = new("自动（按 SAK）", null);

    public IReadOnlyList<int> BaudRates { get; } = [115200, 230400, 460800, 921600];

    public int SelectedBaudRate { get; set; } = 115200;

    /// <summary>One 12-digit hex key per line; blank lines and '#' comments are ignored.</summary>
    public string KeysText { get; set; }

    protected override string? ConnectedPort => _reader.Port;

    protected override IReadOnlyList<string> ListPorts() => _reader.PortNames();

    protected override Task<string> ConnectCoreAsync(string port, CancellationToken cancel) =>
        _reader.ConnectAsync(port, cancel);

    protected override void DisconnectCore() => _reader.Disconnect();

    public Task DetectAsync() => RunAsync("寻卡中…", async (_, cancel) =>
        await _reader.DetectAsync(cancel) is { } card
            ? $"UID {card.UidText}  SAK {card.Sak:X2}  ATQA {card.Atqa:X4}"
              + (card.Layout is { } layout ? $"  {layout.SectorCount} 扇区" : "  非 MIFARE Classic")
            : "未检测到卡片");

    public Task DetectGen1aAsync() => RunAsync("探测 Gen1a 后门…", async (_, cancel) =>
        await _reader.DetectGen1aAsync(cancel)
            ? "检测到 Gen1a（UID 可改写）后门卡"
            : "未响应 Gen1a 后门指令");

    public Task InspectCardAsync() => RunAsync("一键体检中…", async (_, cancel) =>
    {
        var card = await _reader.DetectAsync(cancel);
        if (card is null)
            return "未检测到卡片";
        var isGen1a = await _reader.DetectGen1aAsync(cancel);
        var isGdm = !isGen1a && await _reader.DetectGdmAsync(cancel);
        var report = CardInfo.FormatInspectionReport(card.Uid, card.Sak, card.Atqa, card.Layout, isGen1a);
        return isGdm ? report + " | GDM 魔术卡" : report;
    });

    public Task DiagnosePrngAsync() => RunAsync("PRNG 漏洞诊断中…", async (_, cancel) =>
    {
        var keys = ParseKeys(KeysText, allowEmpty: true);
        var report = await _reader.DiagnosePrngAsync(keys, cancel);
        return report.Summary;
    });

    public Task DetectGdmAsync() => RunAsync("探测 GDM 魔术卡…", async (_, cancel) =>
        await _reader.DetectGdmAsync(cancel)
            ? "检测到 GDM 魔术卡（支持 0x80/0xA8 指令）"
            : "未响应 GDM 探测指令");

    public Task UnlockFuidAsync() => RunAsync("解锁 FUID 卡…", async (_, cancel) =>
        await _reader.UnlockFuidAsync(cancel)
            ? "FUID 卡解锁成功（0x20/0x23）"
            : "FUID 卡解锁未响应");

    public Task LockUfuidAsync() => RunAsync("锁定 UFUID 卡…", async (_, cancel) =>
        await _reader.LockUfuidAsync(cancel)
            ? "UFUID 卡已锁定为普通只读卡"
            : "UFUID 锁定失败");

    public int LoadCommunityKeys()
    {
        if (_loadCommunityKeys is null)
            return 0;
        var keys = _loadCommunityKeys();
        return ImportKeysFromText(string.Join(Environment.NewLine, keys));
    }

    public Task ApplyBaudRateAsync() => RunAsync($"切换串口速率至 {SelectedBaudRate}…", async (_, cancel) =>
    {
        var firmware = await _reader.SetBaudRateAsync(SelectedBaudRate, cancel);
        return $"已切换至 {SelectedBaudRate} bps：{firmware}";
    });

    public Task ReadAsync(ReadStrategy strategy = ReadStrategy.AutoWithNested) => RunAsync("读取中…", async (progress, cancel) =>
    {
        var keys = strategy == ReadStrategy.Gen1aBackdoorOnly
            ? []
            : ParseKeys(KeysText, allowEmpty: strategy is ReadStrategy.Auto or ReadStrategy.AutoWithNested);
        var result = await _reader.ReadSmartAsync(keys, SelectedLayout.Layout, strategy, progress, cancel);
        SaveDiscoveredKeys(result.Image);

        var total = result.Image.Layout.SectorCount;
        var summary = result.Problem ?? result.EncryptionState switch
        {
            CardEncryptionState.Gen1aBackdoor => "Gen1a 后门直读完成（含完整密钥）",
            CardEncryptionState.Complete => "整卡读取完成",
            CardEncryptionState.HalfEncrypted =>
                $"半加密卡：已读 {total - result.IncompleteSectors.Count}/{total} 扇区，未知扇区 {string.Join("、", result.IncompleteSectors)}",
            CardEncryptionState.HardnestedRequired =>
                "半加密无漏洞卡：PRNG 不可预测，Nested 无法破解（需要 Hardnested）",
            CardEncryptionState.FullyEncrypted =>
                "全加密卡：当前字典未命中任何扇区（可导入更大字典，或后续用 Darkside 解卡）",
            _ => "读取完成",
        };
        if (!_confirmDiscard())
            return $"{summary}；已按要求保留当前数据，读取结果丢弃";
        _workspace.Show(CardDocument.FromImage(result.Image));
        return $"UID {result.Target.UidText}：{summary}";
    });

    public int ImportKeysFromText(string text)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existing in ParseKeys(KeysText, allowEmpty: true))
        {
            var hex = Convert.ToHexString(existing);
            if (seen.Add(hex))
                merged.Add(hex);
        }

        var added = 0;
        foreach (var raw in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.StartsWith('#') || raw.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (raw.Length == 12 && raw.All(char.IsAsciiHexDigit))
            {
                var upper = raw.ToUpperInvariant();
                if (seen.Add(upper))
                {
                    merged.Add(upper);
                    added++;
                }
            }
        }

        if (added > 0)
        {
            KeysText = string.Join(Environment.NewLine, merged);
            _saveKeys?.Invoke(merged);
            Notify(nameof(KeysText));
        }

        Status = added > 0 ? $"已导入 {added} 个新密钥（当前共 {merged.Count} 个）" : "未发现新的有效 12 位十六进制密钥";
        Notify(nameof(Status));
        return added;
    }

    public Task WriteAsync(WriteMode mode, bool writeBlock0, bool writeTrailers, int? singleSector) => RunAsync("写卡中…",
        async (progress, cancel) =>
        {
            var image = _workspace.Current?.Image ?? throw new DeviceException("没有可写入的卡片数据。");
            var options = new CardWriteOptions(mode, writeBlock0, writeTrailers, singleSector, VerifyAfterWrite: true);
            var result = await _reader.WriteAsync(image, ParseKeys(KeysText), options, progress, cancel);
            return FormatWriteResult("写卡", result);
        });

    public Task FormatAsync(bool includeBlock0) => RunAsync("格式化中…", async (progress, cancel) =>
    {
        var result = await _reader.FormatAsync(ParseKeys(KeysText), SelectedLayout.Layout, includeBlock0, progress, cancel);
        return FormatWriteResult("格式化", result);
    });

    public Task WriteUidAsync(string uidHex, WriteMode mode) => RunAsync("写入 UID 中…", async (_, cancel) =>
    {
        var clean = uidHex.Replace(" ", "").Replace("-", "").Trim();
        if (clean.Length != 8 || !clean.All(char.IsAsciiHexDigit))
            throw new DeviceException("请输入 8 位十六进制（4 字节）UID。");

        var uid = Convert.FromHexString(clean);
        byte[] block0;
        if (_workspace.Current?.Image is { } current && current.GetBlock(0).All(b => b.HasValue))
        {
            block0 = Array.ConvertAll(current.GetBlock(0), b => b!.Value);
            uid.CopyTo(block0, 0);
        }
        else
        {
            block0 = [uid[0], uid[1], uid[2], uid[3], 0x00, 0x08, 0x04, 0x00, 0x62, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69];
        }

        block0 = CardChecks.FixBlock0Bcc(block0);
        var result = await _reader.WriteUidAsync(block0, ParseKeys(KeysText), mode, cancel);
        return FormatWriteResult($"UID 写入 ({clean.ToUpperInvariant()})", result);
    });

    public Task ReadNtagAsync(string? passwordHex) => RunAsync("读取 NTAG 中…", async (progress, cancel) =>
    {
        var pwd = ParseOptionalPassword4(passwordHex);
        var ntag = await _reader.ReadNtagAsync(pwd, progress, cancel);
        return $"UID {ntag.Target.UidText}  {ntag.TypeName}（{ntag.Data.Length}B）读取完成";
    });

    public Task ReadIso14443BIdAsync() => RunAsync("读取 14443B ID 中…", async (_, cancel) =>
        await _reader.ReadIso14443BIdAsync(cancel) is { } info
            ? $"14443B PUPI {info.PupiText}  物理 ID {info.PhysicalIdText}"
            : "未检测到 ISO14443B 卡片");

    private static byte[]? ParseOptionalPassword4(string? passwordHex)
    {
        var clean = passwordHex?.Replace(" ", "").Replace("-", "").Trim() ?? "";
        if (clean.Length == 0)
            return null;
        if (clean.Length != 8 || !clean.All(char.IsAsciiHexDigit))
            throw new DeviceException("NTAG 密码应为空或 8 位十六进制（4 字节）。");
        return Convert.FromHexString(clean);
    }

    public Task ReadLowFreqIdAsync() => RunAsync("读取 125K ID 卡…", async (_, cancel) =>
    {
        var card = await _reader.ReadLowFrequencyIdAsync(cancel);
        if (card is null)
            return "未检测到 125K ID 卡";
        LowFreqIdHex = card.HexText.Length >= 8 ? card.HexText[..8] : card.HexText;
        Notify(nameof(LowFreqIdHex));
        return $"检测到 {card.Kind}：{card.HexText}";
    });

    public Task WriteLowFreqIdAsync() => RunAsync("写入 125K ID 卡…", async (_, cancel) =>
    {
        var clean = LowFreqIdHex.Replace(" ", "").Replace("-", "").Trim();
        if (clean.Length != 8 || !clean.All(char.IsAsciiHexDigit))
            throw new DeviceException("125K ID 应为 8 位十六进制（4 字节）。");
        var ok = await _reader.WriteLowFrequencyIdAsync(Convert.FromHexString(clean), 0, cancel);
        return ok ? $"已写入 125K ID：{clean.ToUpperInvariant()}" : "写入 125K ID 失败";
    });

    public Task ReadLowFreqHidAsync() => RunAsync("读取 125K HID 卡…", async (_, cancel) =>
    {
        var card = await _reader.ReadLowFrequencyHidAsync(cancel);
        if (card is null)
            return "未检测到 125K HID 卡";
        LowFreqHidHex = card.HexText;
        Notify(nameof(LowFreqHidHex));
        return $"检测到 {card.Kind}：{card.HexText}";
    });

    public Task WriteLowFreqHidAsync() => RunAsync("写入 125K HID 卡…", async (_, cancel) =>
    {
        var clean = LowFreqHidHex.Replace(" ", "").Replace("-", "").Trim();
        if (clean.Length < 8 || clean.Length % 2 != 0 || !clean.All(char.IsAsciiHexDigit))
            throw new DeviceException("125K HID 数据应为偶数长度十六进制（至少 4 字节）。");
        var ok = await _reader.WriteLowFrequencyHidAsync(Convert.FromHexString(clean), cancel);
        return ok ? $"已写入 125K HID：{clean.ToUpperInvariant()}" : "写入 125K HID 失败";
    });

    public Task WriteNtagFromBytesAsync(byte[] data, string? passwordHex) => RunAsync("写入 NTAG / Amiibo…", async (progress, cancel) =>
    {
        var password = ParseOptionalPassword4(passwordHex);
        var pages = await _reader.WriteNtagAsync(data, password, progress, cancel);
        return $"NTAG / Amiibo 写入完成（共写入 {pages} 页并读回校验一致）";
    });

    public Task SetLowPowerModeAsync() => RunAsync("进入低功耗休眠…", async (_, cancel) =>
    {
        await _reader.SetLowPowerModeAsync(cancel);
        return "已关闭射频场并进入低功耗休眠";
    });

    private void SaveDiscoveredKeys(CardImage image)
    {
        if (_saveKeys is null)
            return;
        var found = new List<string>();
        Span<byte> buf = stackalloc byte[6];
        for (var sector = 0; sector < image.Layout.SectorCount; sector++)
        {
            var trailer = image.GetBlock(CardLayout.TrailerBlock(sector));
            if (TryReadKey(trailer.AsSpan(0, 6), buf, out var keyA))
                found.Add(keyA);
            if (TryReadKey(trailer.AsSpan(10, 6), buf, out var keyB))
                found.Add(keyB);
        }

        if (found.Count > 0)
        {
            var existing = new HashSet<string>(ParseKeys(KeysText, allowEmpty: true).Select(Convert.ToHexString), StringComparer.Ordinal);
            var added = found.Where(existing.Add).ToList();
            if (added.Count > 0)
            {
                var all = existing.ToList();
                KeysText = string.Join(Environment.NewLine, all);
                Notify(nameof(KeysText));
            }

            _saveKeys(found);
        }
    }

    private static bool TryReadKey(ReadOnlySpan<byte?> slice, Span<byte> buf, out string hex)
    {
        for (var i = 0; i < 6; i++)
        {
            if (!slice[i].HasValue)
            {
                hex = "";
                return false;
            }

            buf[i] = slice[i]!.Value;
        }

        hex = Convert.ToHexString(buf);
        return true;
    }

    private static string FormatWriteResult(string action, CardWriteResult result)
    {
        if (result.Succeeded)
            return $"UID {result.Target.UidText}：{action}完成，已写入 {result.WrittenBlocks} 块并读回校验一致";
        var parts = new List<string>();
        if (result.Problem is not null)
            parts.Add(result.Problem);
        if (result.FailedBlocks.Count > 0)
            parts.Add($"失败块 {string.Join("、", result.FailedBlocks)}");
        if (result.MismatchedBlocks.Count > 0)
            parts.Add($"校验不一致块 {string.Join("、", result.MismatchedBlocks)}");
        return $"UID {result.Target.UidText}：{action}未完全通过（已写 {result.WrittenBlocks} 块；{string.Join("；", parts)}）";
    }

    public static IReadOnlyList<byte[]> ParseKeys(string text, bool allowEmpty = false)
    {
        var keys = new List<byte[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (line.Length != 12 || !line.All(char.IsAsciiHexDigit))
                throw new DeviceException($"密钥应为 12 个十六进制字符：{line}");
            if (seen.Add(line.ToUpperInvariant()))
                keys.Add(Convert.FromHexString(line));
        }

        return keys.Count > 0 || allowEmpty ? keys : throw new DeviceException("密钥列表为空。");
    }
}

public sealed class ChameleonViewModel(
    IChameleonService chameleon,
    IDocumentWorkspace workspace,
    Func<bool> confirmDiscard,
    Action<IEnumerable<string>>? saveKeys = null)
    : DeviceViewModel
{
    public IReadOnlyList<int> Slots { get; } = [.. Enumerable.Range(1, chameleon.SlotCount)];
    public int Slot { get; set; } = 1;
    public int Group { get; set; } = 1;
    public string DetectionUidHex { get; set; } = "";
    public IReadOnlyList<string> ConfigChoices { get; } = ["MF_CLASSIC_1K", "MF_CLASSIC_1K_7B", "MF_CLASSIC_4K", "MF_CLASSIC_4K_7B", "MF_ULTRALIGHT"];
    public string SelectedConfig { get; set; } = "MF_CLASSIC_1K";
    public string SlotUidHex { get; set; } = "";
    public string RawCommandText { get; set; } = "VERSION?";
    public string RawCommandOutput { get; private set; } = "";

    protected override string? ConnectedPort => chameleon.Port;

    protected override IReadOnlyList<string> ListPorts() => chameleon.PortNames();

    protected override Task<string> ConnectCoreAsync(string port, CancellationToken cancel) =>
        chameleon.ConnectAsync(port, cancel);

    protected override void DisconnectCore() => chameleon.Disconnect();

    public Task QueryAsync() => RunAsync("查询中…", async (_, cancel) =>
    {
        var info = await chameleon.QuerySlotAsync(Slot, cancel);
        return $"卡槽 {info.Slot}：UID {info.Uid}  类型 {info.Config}  容量 {info.MemorySize}";
    });

    /// <summary>The caller confirms overwriting the slot first.</summary>
    public Task UploadAsync() => RunAsync("上传中…", async (progress, cancel) =>
    {
        // Slot and image are fixed here; later edits do not affect the transfer.
        var slot = Slot;
        var image = workspace.Current?.Image ?? throw new DeviceException("没有可上传的卡片数据。");
        var result = await chameleon.UploadAsync(slot, image, progress, cancel);
        return result.Verified
            ? $"卡槽 {slot}：已上传、保存，下载校验一致"
            : $"卡槽 {slot}：下载校验不一致，块 {string.Join("、", result.MismatchedBlocks)}";
    });

    public Task DownloadAsync() => RunAsync("下载中…", async (progress, cancel) =>
    {
        var slot = Slot;
        var image = await chameleon.DownloadAsync(slot, progress, cancel);
        if (!confirmDiscard())
            return "已按要求保留当前数据，下载结果丢弃";
        workspace.Show(CardDocument.FromImage(image));
        return $"卡槽 {slot}：下载完成";
    });

    public Task RecoverDetectionKeysAsync() => RunAsync("读取侦测并算密…", async (progress, cancel) =>
    {
        var hex = DetectionUidHex.Trim();
        if (hex.Length != 8 || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var uid32))
            throw new DeviceException("请输入 8 位十六进制卡号 UID（例如 DEADBEEF）。");

        var result = await chameleon.ReadDetectionAndRecoverKeysAsync(uid32, progress, cancel);
        if (result.RecoveredKeys.Count == 0)
            return $"解析 {result.RecordCount} 条侦测记录，未匹配到成对密钥";

        saveKeys?.Invoke(result.RecoveredKeys.Select(k => k.KeyHex));
        var summary = string.Join("  ", result.RecoveredKeys.Select(k => $"S{k.Sector}{(k.IsKeyB ? 'B' : 'A')}={k.KeyHex}"));
        return $"解析 {result.RecordCount} 条侦测记录，恢复 {result.RecoveredKeys.Count} 把密钥（已入库）：{summary}";
    });

    public Task ClearDetectionAsync() => RunAsync("清空侦测数据…", async (_, cancel) =>
    {
        await chameleon.ClearDetectionAsync(cancel);
        return "已清空变色龙侦测缓存";
    });

    public Task QueryGroupAsync() => RunAsync("查询分组…", async (_, cancel) =>
        $"当前卡槽分组：{await chameleon.QueryGroupAsync(cancel)}");

    public Task SetGroupAsync() => RunAsync($"切换分组 {Group}…", async (_, cancel) =>
    {
        await chameleon.SetGroupAsync(Group, cancel);
        return $"已切换至分组 {Group}";
    });

    public Task SetSakModeAsync(bool enabled) => RunAsync("设置 SAKMODE…", async (_, cancel) =>
    {
        await chameleon.SetSakModeAsync(enabled, cancel);
        return $"SAKMODE 已{(enabled ? "开启" : "关闭")}";
    });

    public Task SetUidModeAsync(bool enabled) => RunAsync("设置 UIDMODE…", async (_, cancel) =>
    {
        await chameleon.SetUidModeAsync(enabled, cancel);
        return $"UIDMODE 已{(enabled ? "开启" : "关闭")}";
    });

    public Task IdentifyAsync() => RunAsync("闪烁识别灯…", async (_, cancel) =>
    {
        await chameleon.IdentifyAsync(cancel);
        return "已触发变色龙识别灯";
    });

    public Task ClearSlotAsync() => RunAsync($"清空卡槽 {Slot}…", async (_, cancel) =>
    {
        var slot = Slot;
        await chameleon.ClearSlotAsync(slot, cancel);
        return $"卡槽 {slot} 已清空并保存";
    });

    public Task ConfigureSlotAsync() => RunAsync($"配置卡槽 {Slot}…", async (_, cancel) =>
    {
        var slot = Slot;
        var uid = SlotUidHex.Replace(" ", "").Replace("-", "").Trim();
        if (uid.Length > 0 && (uid.Length is not (8 or 14) || !uid.All(char.IsAsciiHexDigit)))
            throw new DeviceException("卡槽 UID 应为空、8 位或 14 位十六进制。");
        await chameleon.ConfigureSlotAsync(slot, SelectedConfig, uid.Length == 0 ? null : uid, cancel);
        return $"卡槽 {slot} 已设为 {SelectedConfig}" + (uid.Length > 0 ? $"（UID {uid.ToUpperInvariant()}）" : "");
    });

    public Task ResetAsync() => RunAsync("复位变色龙…", async (_, cancel) =>
    {
        await chameleon.ResetAsync(cancel);
        return "已发送复位指令";
    });

    public Task QueryRssiAsync() => RunAsync("查询 RSSI…", async (_, cancel) =>
        $"信号强度（RSSI）：{await chameleon.QueryRssiAsync(cancel)}");

    public Task SetButtonAsync(string buttonName, string action) => RunAsync($"设置按键 {buttonName}…", async (_, cancel) =>
    {
        await chameleon.SetButtonAsync(buttonName, action, cancel);
        return $"按键 {buttonName} 已设为 {action}";
    });

    public Task SendRawCommandAsync() => RunAsync("发送 AT 指令…", async (_, cancel) =>
    {
        var cmd = RawCommandText.Trim();
        if (cmd.Length == 0)
            throw new DeviceException("请输入 AT 指令。");
        RawCommandOutput = await chameleon.SendRawCommandAsync(cmd, cancel);
        Notify(nameof(RawCommandOutput));
        return $"已执行：{cmd}";
    });
}
