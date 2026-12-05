using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using PN532.Contracts;
using PN532.Core.Cards;

namespace PN532.Presentation;

public enum DeviceRole
{
    None,
    Reader,
    Chameleon,
    Ultra,
}

public sealed record SectorSummaryRow(int Sector, string StatusText, string DetailText, bool IsComplete);

public sealed class SlotCardItem(int slot) : INotifyPropertyChanged
{
    private string _uidText = "未查询";
    private string _configText = "";

    public int Slot { get; } = slot;

    public string UidText
    {
        get => _uidText;
        set
        {
            if (_uidText == value)
                return;
            _uidText = value;
            PropertyChanged?.Invoke(this, new(nameof(UidText)));
            PropertyChanged?.Invoke(this, new(nameof(Summary)));
        }
    }

    public string ConfigText
    {
        get => _configText;
        set
        {
            if (_configText == value)
                return;
            _configText = value;
            PropertyChanged?.Invoke(this, new(nameof(ConfigText)));
            PropertyChanged?.Invoke(this, new(nameof(Summary)));
        }
    }

    public string Summary => string.IsNullOrEmpty(ConfigText)
        ? $"槽 {Slot} · {UidText}"
        : $"槽 {Slot} · {UidText} ({ConfigText})";

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record LocalCardItem(string Name, string FullPath, string SizeText);

/// <summary>Single-screen workbench ViewModel combining one-click crack/read, detection, and card storage.</summary>
public sealed class WorkbenchViewModel : INotifyPropertyChanged
{
    private readonly IDocumentWorkspace _workspace;
    private readonly IReaderService? _reader;
    private readonly IChameleonService? _chameleon;
    private readonly IUltraService? _ultra;
    private readonly Func<bool> _confirmDiscard;
    private readonly Func<IReadOnlyList<string>> _loadSavedKeys;
    private readonly Action<IEnumerable<string>> _saveKeys;
    private readonly Func<IReadOnlyList<string>> _loadCommunityKeys;
    private readonly string _vaultDirectory;

    private CancellationTokenSource? _operation;
    private bool _isSimpleView = true;
    private bool _showExpertTools;

    public WorkbenchViewModel(
        IDocumentWorkspace workspace,
        IReaderService? reader,
        IChameleonService? chameleon,
        IUltraService? ultra,
        Func<bool> confirmDiscard,
        Func<IReadOnlyList<string>> loadSavedKeys,
        Action<IEnumerable<string>> saveKeys,
        Func<IReadOnlyList<string>> loadCommunityKeys,
        string? vaultDirectory = null)
    {
        _workspace = workspace;
        _reader = reader;
        _chameleon = chameleon;
        _ultra = ultra;
        _confirmDiscard = confirmDiscard;
        _loadSavedKeys = loadSavedKeys;
        _saveKeys = saveKeys;
        _loadCommunityKeys = loadCommunityKeys;
        _vaultDirectory = vaultDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PN532",
            "Cards");

        Document = new DocumentViewModel(workspace);
        var slotCount = chameleon?.SlotCount ?? 8;
        for (var i = 1; i <= slotCount; i++)
            Slots.Add(new SlotCardItem(i));

        workspace.CurrentChanged += (_, _) => RebuildCardView();
        ReloadKeyPool();
        RefreshLocalCards();
        RebuildCardView();
    }

    public DocumentViewModel Document { get; }
    public ObservableCollection<SectorSummaryRow> SectorSummaries { get; } = [];
    public ObservableCollection<SlotCardItem> Slots { get; } = [];
    public ObservableCollection<LocalCardItem> LocalCards { get; } = [];

    public IReadOnlyList<string> Ports { get; private set; } = [];
    public string? SelectedPort { get; set; }
    public DeviceRole ActiveRole { get; private set; }
    public bool IsBusy => _operation is not null;
    public bool CanCancel => IsBusy;
    public bool IsConnected => ActiveRole != DeviceRole.None;
    public bool CanOperate => !IsBusy && (!string.IsNullOrWhiteSpace(SelectedPort) || IsConnected);
    public int Percent { get; private set; }
    public string Status { get; private set; } = "请选择设备端口，或直接点击一键读卡";

    public string ConnectionText => ActiveRole switch
    {
        DeviceRole.Reader => $"已连接读卡器（{_reader?.Port}）",
        DeviceRole.Chameleon => $"已连接变色龙（{_chameleon?.Port}）",
        DeviceRole.Ultra => $"已连接 Ultra（{_ultra?.Port}）",
        _ => "未连接",
    };

    public int KeyCount { get; private set; }
    public string KeyBadgeText => $"密钥库 {KeyCount}";

    public string CardUidText { get; private set; } = "—";
    public string CardTypeText { get; private set; } = "尚未读卡";
    public string CardStateText { get; private set; } = "请将卡片贴近读卡器后点击「一键读卡 / 解卡」";

    public bool IsSimpleView
    {
        get => _isSimpleView;
        set
        {
            if (_isSimpleView == value)
                return;
            _isSimpleView = value;
            Notify(nameof(IsSimpleView));
            Notify(nameof(IsHexView));
        }
    }

    public bool IsHexView => !IsSimpleView;

    public bool ShowExpertTools
    {
        get => _showExpertTools;
        set
        {
            if (_showExpertTools == value)
                return;
            _showExpertTools = value;
            Notify(nameof(ShowExpertTools));
        }
    }

    public string DetectionUidHex { get; set; } = "";
    public string LastDetectionSummary { get; private set; } = "尚未读取侦测记录";
    public string RawAtOutput { get; private set; } = "";
    public string ExpertOutput { get; private set; } = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void RefreshPorts()
    {
        var list = _reader?.PortNames()
            ?? _chameleon?.PortNames()
            ?? _ultra?.PortNames()
            ?? [];

        Ports = [.. list.Distinct(StringComparer.OrdinalIgnoreCase)];
        if (SelectedPort is null || !Ports.Contains(SelectedPort))
            SelectedPort = Ports.Count > 0 ? Ports[0] : null;
        Notify();
    }

    public async Task RefreshPortsAsync()
    {
        Status = "正在扫描串口与蓝牙设备…";
        Notify(nameof(Status));
        var list = await Task.Run(() =>
            _reader?.PortNames()
            ?? _chameleon?.PortNames()
            ?? _ultra?.PortNames()
            ?? []);

        Ports = [.. list.Distinct(StringComparer.OrdinalIgnoreCase)];
        if (SelectedPort is null || !Ports.Contains(SelectedPort))
            SelectedPort = Ports.Count > 0 ? Ports[0] : null;
        if (!IsBusy)
            Status = Ports.Count > 0 ? $"已发现 {Ports.Count} 个设备端口" : "未发现串口或蓝牙设备";
        Notify();
    }

    public Task ConnectAsync() => RunAsync("连接设备…", async (_, cancel) =>
    {
        var target = _reader is not null ? DeviceRole.Reader
            : _chameleon is not null ? DeviceRole.Chameleon
            : _ultra is not null ? DeviceRole.Ultra
            : throw new DeviceException("未加载任何设备模块。");
        await EnsureRoleAsync(target, cancel);
        return ConnectionText;
    });

    public void Disconnect()
    {
        DisconnectAll();
        Status = "已断开";
        Notify();
    }

    public void Cancel() => _operation?.Cancel();

    public Task OneClickCrackReadAsync() => RunAsync("智能解卡读取中…", async (progress, cancel) =>
    {
        await EnsureRoleAsync(DeviceRole.Reader, cancel);
        var reader = _reader!;
        var target = await reader.DetectAsync(cancel);

        if (target is null)
        {
            var id14443B = await reader.ReadIso14443BIdAsync(cancel);
            if (id14443B is not null)
            {
                CardUidText = id14443B.PupiText;
                CardTypeText = "ISO14443-B 卡（如二代证物理 ID）";
                CardStateText = $"物理 ID：{id14443B.PhysicalIdText}";
                Notify();
                return $"已读取 ISO14443-B：PUPI {id14443B.PupiText}，ID {id14443B.PhysicalIdText}";
            }

            var lf = await reader.ReadLowFrequencyIdAsync(cancel);
            if (lf is not null)
            {
                CardUidText = lf.HexText;
                CardTypeText = lf.Kind;
                CardStateText = "125kHz 低频 ID 卡";
                Notify();
                return $"已读取 {lf.Kind}：{lf.HexText}";
            }

            throw new DeviceException("未检测到卡片，请贴近读卡器后重试。");
        }

        var profile = CardProfile.IdentifyIso14443A(target.Uid, target.Sak, target.Atqa);
        if (profile.Family == CardFamily.NtagUltralight)
        {
            var ntag = await reader.ReadNtagAsync(null, progress, cancel);
            var info = await reader.GetNtagInfoAsync(cancel);
            CardUidText = target.UidText;
            CardTypeText = $"{ntag.TypeName} · {profile.Manufacturer}";
            CardStateText = info is not null
                ? $"已读取 {ntag.Data.Length}B · 版本 {Convert.ToHexString(info.Version8)}"
                : $"已读取 {ntag.Data.Length}B";
            Notify();
            return $"NTAG 读取完成（{ntag.TypeName}，{ntag.Data.Length} 字节）";
        }

        if (profile.Layout is null)
        {
            CardUidText = target.UidText;
            CardTypeText = $"{profile.TypeName} · {profile.Manufacturer}";
            CardStateText = "暂不支持直接读取该卡扇区（已识别卡型）";
            Notify();
            return $"已识别卡片：{CardTypeText}";
        }

        var keys = BuildKeyBytes();
        var result = await reader.ReadSmartAsync(keys, null, ReadStrategy.AutoWithNested, progress, cancel);
        if (!_confirmDiscard())
            return "已保留当前编辑数据，读取结果未替换工作区";

        _workspace.Show(CardDocument.FromImage(result.Image));
        var extracted = ExtractKeysFromImage(result.Image);
        if (extracted.Count > 0)
        {
            _saveKeys(extracted);
            ReloadKeyPool();
        }

        var magic = result.EncryptionState == CardEncryptionState.Gen1aBackdoor
            ? MagicCardKind.Gen1aUid
            : MagicCardKind.None;
        var resolved = CardProfile.IdentifyIso14443A(result.Target.Uid, result.Target.Sak, result.Target.Atqa, magic);
        CardUidText = result.Target.UidText;
        CardTypeText = $"{resolved.TypeName} · {resolved.Manufacturer}";
        CardStateText = FormatReadSummary(result);
        if (result.Target.UidText.Length == 8)
            DetectionUidHex = result.Target.UidText;
        Notify();
        return $"读卡完成：{CardStateText}";
    });

    public Task OneClickWriteAsync() => RunAsync("智能写卡中…", async (progress, cancel) =>
    {
        var image = _workspace.Current?.Image ?? throw new DeviceException("请先读卡或打开一份卡片数据。");
        await EnsureRoleAsync(DeviceRole.Reader, cancel);
        var reader = _reader!;
        var mode = await DetectWriteModeAsync(reader, cancel);
        var opts = new CardWriteOptions(mode, WriteBlock0: mode != WriteMode.Normal, WriteTrailers: false, VerifyAfterWrite: true);
        var res = await reader.WriteAsync(image, BuildKeyBytes(), opts, progress, cancel);
        return res.Succeeded
            ? $"写卡成功（模式 {mode}，已写入并校验 {res.WrittenBlocks} 块）"
            : $"写卡结束：写入 {res.WrittenBlocks} 块，失败 {res.FailedBlocks.Count} 块，不一致 {res.MismatchedBlocks.Count} 块 {res.Problem}";
    });

    public Task OneClickWriteUidAsync(string uidHex) => RunAsync("写入 UID 中…", async (_, cancel) =>
    {
        var clean = uidHex.Replace(" ", "").Replace("-", "").Trim().ToUpperInvariant();
        if (clean.Length != 8 || !clean.All(char.IsAsciiHexDigit))
            throw new DeviceException("请输入 8 位十六进制 UID（例如 A1B2C3D4）。");

        var uid = Convert.FromHexString(clean);
        var block0 = new byte[16];
        uid.CopyTo(block0, 0);
        block0[4] = CardChecks.ComputeBcc(uid);
        block0[5] = 0x08;
        block0[6] = 0x04;

        await EnsureRoleAsync(DeviceRole.Reader, cancel);
        var reader = _reader!;
        var mode = await DetectWriteModeAsync(reader, cancel);
        var res = await reader.WriteUidAsync(block0, BuildKeyBytes(), mode, cancel);
        return res.Succeeded ? $"UID 已改为 {clean}（模式 {mode}）" : $"改 UID 失败：{res.Problem}";
    });

    public Task InspectCardAsync() => RunAsync("卡片体检中…", async (_, cancel) =>
    {
        await EnsureRoleAsync(DeviceRole.Reader, cancel);
        var reader = _reader!;
        var card = await reader.DetectAsync(cancel) ?? throw new DeviceException("未检测到卡片。");
        var isGen1a = await reader.DetectGen1aAsync(cancel);
        var isGdm = await reader.DetectGdmAsync(cancel);
        var report = CardInfo.FormatInspectionReport(card.Uid, card.Sak, card.Atqa, card.Layout, isGen1a);
        var full = isGdm ? $"{report} · 支持 GDM 后门" : report;
        CardUidText = card.UidText;
        CardTypeText = CardInfo.DescribeCard(card.Uid, card.Sak, card.Atqa);
        CardStateText = full;
        Notify();
        return full;
    });

    public Task FormatCardAsync() => RunAsync("格式化卡片中…", async (progress, cancel) =>
    {
        await EnsureRoleAsync(DeviceRole.Reader, cancel);
        var res = await _reader!.FormatAsync(BuildKeyBytes(), _workspace.Current?.Image.Layout, includeBlock0: false, progress, cancel);
        return res.Succeeded
            ? $"格式化完成（已重置并校验 {res.WrittenBlocks} 块）"
            : $"格式化完成，失败 {res.FailedBlocks.Count} 块：{res.Problem}";
    });

    public Task RecoverDetectionAsync() => RunAsync("读取侦测并离线算密…", async (progress, cancel) =>
    {
        var hex = DetectionUidHex.Trim();
        if (hex.Length == 0 && CardUidText.Length == 8 && CardUidText.All(char.IsAsciiHexDigit))
        {
            hex = CardUidText;
            DetectionUidHex = hex;
        }

        if (hex.Length != 8 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var uid32))
            throw new DeviceException("请输入 8 位十六进制卡号 UID（或先读一次卡自动填充）。");

        await EnsureRoleAsync(DeviceRole.Chameleon, cancel);
        var res = await _chameleon!.ReadDetectionAndRecoverKeysAsync(uid32, progress, cancel);
        if (res.RecoveredKeys.Count == 0)
        {
            LastDetectionSummary = $"已解析 {res.RecordCount} 条侦测记录，未匹配到成对密钥";
            Notify();
            return LastDetectionSummary;
        }

        _saveKeys(res.RecoveredKeys.Select(k => k.KeyHex));
        ReloadKeyPool();
        LastDetectionSummary = $"解析 {res.RecordCount} 条记录，恢复 {res.RecoveredKeys.Count} 把密钥："
            + string.Join(" ", res.RecoveredKeys.Select(k => $"S{k.Sector}{(k.IsKeyB ? 'B' : 'A')}={k.KeyHex}"));
        Notify();
        return LastDetectionSummary;
    });

    public Task ClearDetectionAsync() => RunAsync("清空侦测缓存…", async (_, cancel) =>
    {
        await EnsureRoleAsync(DeviceRole.Chameleon, cancel);
        await _chameleon!.ClearDetectionAsync(cancel);
        LastDetectionSummary = "侦测缓存已清空";
        Notify();
        return LastDetectionSummary;
    });

    public Task QuerySlotAsync(int slot) => RunAsync($"查询卡槽 {slot}…", async (_, cancel) =>
    {
        await EnsureRoleAsync(DeviceRole.Chameleon, cancel);
        var info = await _chameleon!.QuerySlotAsync(slot, cancel);
        var item = Slots.FirstOrDefault(s => s.Slot == slot);
        if (item is not null)
        {
            item.UidText = info.Uid;
            item.ConfigText = info.Config;
        }
        return $"槽 {slot}：{info.Uid} ({info.Config})";
    });

    public Task SaveCurrentToSlotAsync(int slot) => RunAsync($"存入变色龙卡槽 {slot}…", async (progress, cancel) =>
    {
        var image = _workspace.Current?.Image ?? throw new DeviceException("没有可存入的卡片数据。");
        await EnsureRoleAsync(DeviceRole.Chameleon, cancel);
        var res = await _chameleon!.UploadAsync(slot, image, progress, cancel);
        var info = await _chameleon.QuerySlotAsync(slot, cancel);
        var item = Slots.FirstOrDefault(s => s.Slot == slot);
        if (item is not null)
        {
            item.UidText = info.Uid;
            item.ConfigText = info.Config;
        }
        return res.Verified ? $"已存入卡槽 {slot} 并校验一致" : $"已存入卡槽 {slot}（{res.MismatchedBlocks.Count} 块不一致）";
    });

    public Task LoadSlotAsync(int slot) => RunAsync($"读取卡槽 {slot}…", async (progress, cancel) =>
    {
        await EnsureRoleAsync(DeviceRole.Chameleon, cancel);
        var image = await _chameleon!.DownloadAsync(slot, progress, cancel);
        if (!_confirmDiscard())
            return "已保留当前数据";
        _workspace.Show(CardDocument.FromImage(image));
        return $"已从卡槽 {slot} 载入卡片数据";
    });

    public Task ClearSlotAsync(int slot) => RunAsync($"清空卡槽 {slot}…", async (_, cancel) =>
    {
        await EnsureRoleAsync(DeviceRole.Chameleon, cancel);
        await _chameleon!.ClearSlotAsync(slot, cancel);
        var item = Slots.FirstOrDefault(s => s.Slot == slot);
        if (item is not null)
        {
            item.UidText = "已清空";
            item.ConfigText = "";
        }
        return $"卡槽 {slot} 已清空";
    });

    public void RefreshLocalCards()
    {
        LocalCards.Clear();
        if (!Directory.Exists(_vaultDirectory))
            return;

        foreach (var file in Directory.GetFiles(_vaultDirectory)
                     .Where(f => f.EndsWith(".mct", StringComparison.OrdinalIgnoreCase)
                              || f.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                              || f.EndsWith(".mfd", StringComparison.OrdinalIgnoreCase)
                              || f.EndsWith(".dump", StringComparison.OrdinalIgnoreCase)
                              || f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            var fi = new FileInfo(file);
            LocalCards.Add(new LocalCardItem(Path.GetFileName(file), file, $"{fi.Length} B"));
        }
    }

    public void SaveCurrentToVault(string name)
    {
        var doc = _workspace.Current ?? throw new DeviceException("当前没有可保存的卡片数据。");
        Directory.CreateDirectory(_vaultDirectory);
        var safeName = string.Concat(name.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (string.IsNullOrWhiteSpace(safeName))
            safeName = $"Card_{DateTime.Now:yyyyMMdd_HHmmss}";
        if (!safeName.EndsWith(".mct", StringComparison.OrdinalIgnoreCase))
            safeName += ".mct";
        doc.Save(Path.Combine(_vaultDirectory, safeName));
        RefreshLocalCards();
        Status = $"已保存至本地卡包：{safeName}";
        Notify();
    }

    public void LoadLocalCard(LocalCardItem item)
    {
        if (!_confirmDiscard())
            return;
        _workspace.Show(CardDocument.Open(item.FullPath));
        Status = $"已载入：{item.Name}";
        Notify();
    }

    // ── Expert Tools ──────────────────────────────────────────────────────────

    public Task SetBaudRateAsync(int baud) => RunExpertAsync("切换波特率…", DeviceRole.Reader,
        c => _reader!.SetBaudRateAsync(baud, c));

    public Task DiagnosePrngAsync() => RunExpertAsync("PRNG 漏洞诊断…", DeviceRole.Reader, async c =>
    {
        var report = await _reader!.DiagnosePrngAsync(BuildKeyBytes(), c);
        return $"{report.State}：{report.Summary}";
    });

    public Task UnlockFuidAsync() => RunExpertAsync("FUID 解锁…", DeviceRole.Reader, async c =>
        await _reader!.UnlockFuidAsync(c) ? "FUID 解锁成功" : "卡片不支持 FUID 解锁");

    public Task LockUfuidAsync() => RunExpertAsync("UFUID 锁定…", DeviceRole.Reader, async c =>
        await _reader!.LockUfuidAsync(c) ? "UFUID 已锁定" : "UFUID 锁定失败");

    public Task OperateValueBlockAsync(int block, ValueBlockOp op, int amount) =>
        RunExpertAsync("执行值块原生指令…", DeviceRole.Reader, async c =>
        {
            var keys = BuildKeyBytes();
            return await _reader!.OperateValueBlockAsync(block, op, amount, keys[0], false, c)
                ? $"块 {block} {op} ({amount}) 成功"
                : $"块 {block} 操作失败";
        });

    public Task ReadNtagInfoAsync() => RunExpertAsync("读取 NTAG 版本与签名…", DeviceRole.Reader, async c =>
    {
        var info = await _reader!.GetNtagInfoAsync(c) ?? throw new DeviceException("未能读取 NTAG 版本。");
        return $"版本 {Convert.ToHexString(info.Version8)} · 签名 {Convert.ToHexString(info.Signature32)}";
    });

    public Task ConfigureNtagPasswordAsync(string pwdHex, string packHex, byte auth0, bool readProtect) =>
        RunExpertAsync("配置 NTAG 密码保护…", DeviceRole.Reader, async c =>
        {
            var pwd = Convert.FromHexString(pwdHex.Trim());
            var pack = Convert.FromHexString(packHex.Trim());
            return await _reader!.ConfigureNtagPasswordAsync(pwd, pack, auth0, readProtect, c)
                ? "NTAG 密码保护已写入"
                : "NTAG 密码写入失败";
        });

    public Task ReadIso14443BAsync() => RunExpertAsync("读取 ISO14443-B…", DeviceRole.Reader, async c =>
    {
        var info = await _reader!.ReadIso14443BIdAsync(c) ?? throw new DeviceException("未检测到 ISO14443-B 卡片。");
        return $"PUPI {info.PupiText} · 物理 ID {info.PhysicalIdText}";
    });

    public Task Read125kIdAsync() => RunExpertAsync("读取 125kHz ID…", DeviceRole.Reader, async c =>
    {
        var card = await _reader!.ReadLowFrequencyIdAsync(c) ?? throw new DeviceException("未检测到 125kHz ID 卡。");
        return $"{card.Kind}：{card.HexText}";
    });

    public Task Write125kIdAsync(string idHex) => RunExpertAsync("写入 125kHz ID…", DeviceRole.Reader, async c =>
    {
        var id = Convert.FromHexString(idHex.Trim());
        return await _reader!.WriteLowFrequencyIdAsync(id, 0, c) ? $"已写入 125kHz ID：{idHex}" : "写入失败";
    });

    public Task Read125kHidAsync() => RunExpertAsync("读取 125kHz HID…", DeviceRole.Reader, async c =>
    {
        var card = await _reader!.ReadLowFrequencyHidAsync(c) ?? throw new DeviceException("未检测到 125kHz HID 卡。");
        return $"{card.Kind}：{card.HexText}";
    });

    public Task SetLowPowerAsync() => RunExpertAsync("进入射频低功耗…", DeviceRole.Reader, async c =>
    {
        await _reader!.SetLowPowerModeAsync(c);
        return "读卡器已关闭射频场并进入低功耗";
    });

    public Task SetGroupAsync(int group) => RunExpertAsync($"切换分组 {group}…", DeviceRole.Chameleon, async c =>
    {
        await _chameleon!.SetGroupAsync(group, c);
        return $"已切换至分组 {group}";
    });

    public Task SetSakModeAsync(bool enabled) => RunExpertAsync("设置 SAKMODE…", DeviceRole.Chameleon, async c =>
    {
        await _chameleon!.SetSakModeAsync(enabled, c);
        return $"SAKMODE {(enabled ? "已开启" : "已关闭")}";
    });

    public Task SetUidModeAsync(bool enabled) => RunExpertAsync("设置 UIDMODE…", DeviceRole.Chameleon, async c =>
    {
        await _chameleon!.SetUidModeAsync(enabled, c);
        return $"UIDMODE {(enabled ? "已开启" : "已关闭")}";
    });

    public Task QueryRssiAsync() => RunExpertAsync("查询 RSSI…", DeviceRole.Chameleon, async c =>
        $"RSSI：{await _chameleon!.QueryRssiAsync(c)}");

    public Task IdentifyChameleonAsync() => RunExpertAsync("触发识别灯…", DeviceRole.Chameleon, async c =>
    {
        await _chameleon!.IdentifyAsync(c);
        return "已触发识别灯";
    });

    public Task ResetChameleonAsync() => RunExpertAsync("复位变色龙…", DeviceRole.Chameleon, async c =>
    {
        await _chameleon!.ResetAsync(c);
        return "已发送复位指令";
    });

    public Task SendRawAtAsync(string command) => RunExpertAsync("发送 AT 指令…", DeviceRole.Chameleon, async c =>
    {
        RawAtOutput = await _chameleon!.SendRawCommandAsync(command.Trim(), c);
        Notify(nameof(RawAtOutput));
        return $"AT {command.Trim()} 执行完成";
    });

    public Task UltraConnectAndInspectAsync() => RunExpertAsync("读取 Ultra 状态…", DeviceRole.Ultra, async c =>
    {
        var bat = await _ultra!.GetBatteryAsync(c);
        var slot = await _ultra.GetActiveSlotAsync(c);
        var grp = await _ultra.GetActiveGroupAsync(c);
        var chipId = await _ultra.GetChipIdAsync(c);
        return $"电量 {bat.Percent}% ({bat.VoltageMv}mV) · 槽 {slot} · 分组 {grp} · Chip {Convert.ToHexString(chipId)}";
    });

    public Task UltraSetSlotNicknameAsync(int slot, string name) => RunExpertAsync("设置 Ultra 槽位昵称…", DeviceRole.Ultra, async c =>
    {
        await _ultra!.SetSlotNicknameAsync(slot, 0, name, c);
        return $"Ultra 槽 {slot} 昵称已设为 {name}";
    });

    public Task UltraEnterBootloaderAsync() => RunExpertAsync("进入 Ultra Bootloader…", DeviceRole.Ultra, async c =>
    {
        await _ultra!.EnterBootloaderAsync(c);
        return "Ultra 已进入 Nordic DFU Bootloader";
    });

    private Task RunExpertAsync(string stage, DeviceRole role, Func<CancellationToken, Task<string>> action) =>
        RunAsync(stage, async (_, cancel) =>
        {
            await EnsureRoleAsync(role, cancel);
            var msg = await action(cancel);
            ExpertOutput = msg;
            Notify(nameof(ExpertOutput));
            return msg;
        });

    private async Task EnsureRoleAsync(DeviceRole target, CancellationToken cancel)
    {
        var port = SelectedPort ?? ActiveRole switch
        {
            DeviceRole.Reader => _reader?.Port,
            DeviceRole.Chameleon => _chameleon?.Port,
            DeviceRole.Ultra => _ultra?.Port,
            _ => null,
        } ?? throw new DeviceException("请先选择设备串口或蓝牙设备。");

        if (ActiveRole == target)
        {
            var currentPort = target switch
            {
                DeviceRole.Reader => _reader?.Port,
                DeviceRole.Chameleon => _chameleon?.Port,
                DeviceRole.Ultra => _ultra?.Port,
                _ => null,
            };
            if (string.Equals(currentPort, port, StringComparison.OrdinalIgnoreCase))
                return;
        }

        DisconnectAll();
        switch (target)
        {
            case DeviceRole.Reader:
                if (_reader is null)
                    throw new DeviceException("读卡器模块未加载。");
                _ = await _reader.ConnectAsync(port, cancel);
                break;
            case DeviceRole.Chameleon:
                if (_chameleon is null)
                    throw new DeviceException("变色龙模块未加载。");
                _ = await _chameleon.ConnectAsync(port, cancel);
                break;
            case DeviceRole.Ultra:
                if (_ultra is null)
                    throw new DeviceException("ChameleonUltra 模块未加载。");
                _ = await _ultra.ConnectAsync(port, cancel);
                break;
        }

        ActiveRole = target;
        Notify(nameof(ActiveRole));
        Notify(nameof(IsConnected));
        Notify(nameof(ConnectionText));
    }

    private void DisconnectAll()
    {
        _reader?.Disconnect();
        _chameleon?.Disconnect();
        _ultra?.Disconnect();
        ActiveRole = DeviceRole.None;
    }

    private static async Task<WriteMode> DetectWriteModeAsync(IReaderService reader, CancellationToken cancel)
    {
        if (await reader.DetectGen1aAsync(cancel))
            return WriteMode.Gen1aBackdoor;
        if (await reader.DetectGdmAsync(cancel))
            return WriteMode.Gdm;
        return WriteMode.Normal;
    }

    private static string FormatReadSummary(CardReadResult result)
    {
        var total = result.Image.Layout.SectorCount;
        var ok = total - result.IncompleteSectors.Count;
        return result.EncryptionState switch
        {
            CardEncryptionState.Gen1aBackdoor => $"Gen1a 后门卡 · {ok}/{total} 扇区完整",
            CardEncryptionState.Complete => $"{ok}/{total} 扇区完整读取",
            CardEncryptionState.HalfEncrypted => $"已解 {ok}/{total} 扇区（剩余 {result.IncompleteSectors.Count} 扇区未解）",
            CardEncryptionState.HardnestedRequired => $"已解 {ok}/{total} 扇区（含强化型 PRNG 扇区）",
            CardEncryptionState.FullyEncrypted => "全加密卡（0 扇区已解）",
            _ => $"{ok}/{total} 扇区",
        };
    }

    private void RebuildCardView()
    {
        SectorSummaries.Clear();
        var doc = _workspace.Current;
        if (doc is null)
        {
            Notify(nameof(SectorSummaries));
            return;
        }

        var image = doc.Image;
        if (CardUidText == "—")
        {
            var b0 = image.GetBlock(0);
            if (b0[0].HasValue && b0[1].HasValue && b0[2].HasValue && b0[3].HasValue)
                CardUidText = $"{b0[0]!.Value:X2}{b0[1]!.Value:X2}{b0[2]!.Value:X2}{b0[3]!.Value:X2}";
        }

        for (var s = 0; s < image.Layout.SectorCount; s++)
        {
            var first = CardLayout.FirstBlock(s);
            var count = CardLayout.BlocksInSector(s);
            var blocks = Enumerable.Range(first, count).Select(image.GetBlock).ToList();
            var complete = blocks.All(b => b.All(x => x.HasValue));
            var anyKnown = blocks.Any(b => b.Any(x => x.HasValue));
            var status = complete ? "已解" : anyKnown ? "部分" : "加密";

            var detail = s == 0
                ? "厂商块 / UID"
                : FindValueBlockText(blocks) ?? (complete ? "数据正常" : "未知密钥");

            SectorSummaries.Add(new SectorSummaryRow(s, status, detail, complete));
        }

        Notify(nameof(SectorSummaries));
    }

    private static List<string> ExtractKeysFromImage(CardImage image)
    {
        var keys = new List<string>();
        for (var s = 0; s < image.Layout.SectorCount; s++)
        {
            var trailer = image.GetBlock(CardLayout.TrailerBlock(s));
            TryAddKey(trailer.AsSpan(0, 6), keys);
            TryAddKey(trailer.AsSpan(10, 6), keys);
        }
        return keys;
    }

    private static void TryAddKey(ReadOnlySpan<byte?> slice, List<string> keys)
    {
        Span<byte> buf = stackalloc byte[6];
        for (var i = 0; i < 6; i++)
        {
            if (slice[i] is not { } b)
                return;
            buf[i] = b;
        }
        keys.Add(Convert.ToHexString(buf));
    }

    private static string? FindValueBlockText(List<byte?[]> blocks)
    {
        for (var i = 0; i < blocks.Count - 1; i++)
        {
            if (ValueBlock.TryDecode(blocks[i], out var val, out _))
                return $"值块余额：{val}";
        }
        return null;
    }

    private void ReloadKeyPool()
    {
        var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in _loadSavedKeys().Concat(_loadCommunityKeys()))
        {
            var clean = k.Replace(" ", "").Replace("-", "").Trim().ToUpperInvariant();
            if (clean.Length == 12 && clean.All(char.IsAsciiHexDigit))
                merged.Add(clean);
        }
        KeyCount = merged.Count;
        Notify(nameof(KeyCount));
        Notify(nameof(KeyBadgeText));
    }

    private List<byte[]> BuildKeyBytes()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<byte[]>();
        foreach (var k in _loadSavedKeys().Concat(_loadCommunityKeys()))
        {
            var clean = k.Replace(" ", "").Replace("-", "").Trim().ToUpperInvariant();
            if (clean.Length == 12 && clean.All(char.IsAsciiHexDigit) && seen.Add(clean))
                list.Add(Convert.FromHexString(clean));
        }
        return list;
    }

    private async Task RunAsync(string stage, Func<IProgress<DeviceProgress>, CancellationToken, Task<string>> op)
    {
        if (IsBusy)
            return;
        using var cts = new CancellationTokenSource();
        _operation = cts;
        Status = stage;
        Percent = 0;
        Notify();

        var progress = new Progress<DeviceProgress>(p =>
        {
            if (_operation != cts)
                return;
            Percent = p.Total == 0 ? 0 : p.Done * 100 / p.Total;
            Status = p.Stage;
            Notify();
        });

        string result;
        try
        {
            result = await op(progress, cts.Token);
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
        Status = result;
        Notify();
    }

    private void Notify(string propertyName = "") => PropertyChanged?.Invoke(this, new(propertyName));
}
