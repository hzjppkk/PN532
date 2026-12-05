using PN532.Contracts;
using PN532.Core.Cards;
using PN532.Modules.Reader.Pipeline;
using PN532.Platform.Serial;

namespace PN532.Modules.Reader;

internal sealed class ReaderService(ISerialPorts ports, IPortOwnership ownership, bool leaveEmulation) : IReaderService
{
    private const int DefaultBaudRate = 115200;

    private readonly DeviceSession<Pn532> _session = new(ports, ownership, "读卡器");
    private int _baudRate = DefaultBaudRate;

    public string? Port => _session.Port;

    public int BaudRate => _baudRate;

    public IReadOnlyList<string> PortNames() => _session.PortNames();

    public async Task<string> ConnectAsync(string port, CancellationToken cancel)
    {
        _baudRate = DefaultBaudRate;
        var firmware = await _session.ConnectAsync(port, DefaultBaudRate, controlLines: false, (stream, token) =>
        {
            var chip = new Pn532(stream);
            return (chip, chip.Initialize(leaveEmulation, token));
        }, cancel);
        EnableBleKeepAlive(port);
        return firmware;
    }

    public void Disconnect()
    {
        _session.Disconnect();
        _baudRate = DefaultBaudRate;
    }

    public async Task<string> SetBaudRateAsync(int baudRate, CancellationToken cancel)
    {
        var port = _session.Port ?? throw new DeviceException("读卡器未连接。");
        await _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            chip.SetSerialBaudRate(baudRate);
            return true;
        }, cancelKeepsSession: true);

        _session.Disconnect();
        await Task.Delay(30, cancel);

        try
        {
            var firmware = await _session.ConnectAsync(port, baudRate, controlLines: false, (stream, token) =>
            {
                var chip = new Pn532(stream);
                return (chip, chip.Initialize(leaveEmulation, token));
            }, cancel);
            _baudRate = baudRate;
            EnableBleKeepAlive(port);
            return firmware;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _baudRate = DefaultBaudRate;
            throw new DeviceException($"串口切换到 {baudRate} bps 失败，请重新连接或复位读卡器：{ex.Message}", ex);
        }
    }

    public Task<CardTarget?> DetectAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        return chip.SelectCard();
    }, cancelKeepsSession: true);

    public Task<bool> DetectGen1aAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        return chip.UnlockGen1a();
    }, cancelKeepsSession: true);

    public Task<CardReadResult> ReadAsync(IReadOnlyList<byte[]> keys, CardLayout? layout,
        IProgress<DeviceProgress>? progress, CancellationToken cancel) =>
        ReadSmartAsync(keys, layout, ReadStrategy.KnownKeysOnly, progress, cancel);

    public Task<CardReadResult> ReadSmartAsync(IReadOnlyList<byte[]> keys, CardLayout? layout, ReadStrategy strategy,
        IProgress<DeviceProgress>? progress, CancellationToken cancel)
    {
        if (strategy == ReadStrategy.KnownKeysOnly)
            _ = ValidateKeys(keys);
        else if (strategy is ReadStrategy.Auto or ReadStrategy.AutoWithNested && keys.Any(k => k.Length != 6))
            throw new DeviceException("密钥长度必须为 6 字节。");

        // Cancellation is honoured between commands, so the link stays in step.
        return _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            var card = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
            var effective = layout ?? card.Layout
                ?? throw new DeviceException($"SAK {card.Sak:X2} 不是已支持的 MIFARE Classic 卡。");

            var candidates = keys.Select(k => k.ToArray()).ToList();
            var context = new ReadPipelineContext(chip, card, effective, strategy, candidates, progress, cancel);
            return SmartReadPipeline.Default.Execute(context);
        }, cancelKeepsSession: true);
    }

    public Task<CardWriteResult> WriteAsync(CardImage image, IReadOnlyList<byte[]> keys, CardWriteOptions options,
        IProgress<DeviceProgress>? progress, CancellationToken cancel)
    {
        var candidates = ValidateKeys(keys);
        return _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            var card = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
            return new CardWriter(chip, card, candidates, cancel).Write(image, options, progress);
        }, cancelKeepsSession: true);
    }

    public Task<CardWriteResult> FormatAsync(IReadOnlyList<byte[]> keys, CardLayout? layout, bool includeBlock0,
        IProgress<DeviceProgress>? progress, CancellationToken cancel)
    {
        var candidates = ValidateKeys(keys);
        return _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            var card = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
            var effective = layout ?? card.Layout
                ?? throw new DeviceException($"SAK {card.Sak:X2} 不是已支持的 MIFARE Classic 卡。");
            var blank = CardChecks.CreateBlankImage(effective);
            var options = new CardWriteOptions(
                includeBlock0 ? WriteMode.Gen1aBackdoor : WriteMode.Normal,
                WriteBlock0: includeBlock0,
                WriteTrailers: true,
                SingleSector: null,
                VerifyAfterWrite: true);
            return new CardWriter(chip, card, candidates, cancel).Write(blank, options, progress);
        }, cancelKeepsSession: true);
    }

    public Task<CardWriteResult> WriteUidAsync(ReadOnlyMemory<byte> block0, IReadOnlyList<byte[]> keys, WriteMode mode,
        CancellationToken cancel)
    {
        var candidates = ValidateKeys(keys);
        return _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            var card = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
            return new CardWriter(chip, card, candidates, cancel).WriteBlock0(block0.Span, mode);
        }, cancelKeepsSession: true);
    }

    public Task<NtagImage> ReadNtagAsync(byte[]? password4, IProgress<DeviceProgress>? progress, CancellationToken cancel)
    {
        if (password4 is { Length: not 4 })
            throw new DeviceException("NTAG 密码必须为 4 字节。");

        return _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            var card = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
            if (password4 is not null && !chip.AuthenticateNtag(password4))
                throw new DeviceException("NTAG 密码认证失败。");

            var head = chip.ReadNtagPages(0) ?? throw new DeviceException("读取 NTAG 头部页（0..3）失败。");
            var (typeName, totalPages) = head[14] switch
            {
                0x12 => ("NTAG213", 45),
                0x3E => ("NTAG215", 135),
                0x6D => ("NTAG216", 231),
                _ => ("Ultralight/兼容", 16),
            };

            var data = new byte[totalPages * 4];
            head.CopyTo(data, 0);
            for (var page = 4; page < totalPages; page += 4)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report(new(page, totalPages, $"读取 NTAG 页 {page}/{totalPages}"));
                var chunk = chip.ReadNtagPages((byte)page) ?? throw new DeviceException($"读取 NTAG 页 {page} 失败。");
                var copyBytes = Math.Min(16, data.Length - page * 4);
                chunk.AsSpan(0, copyBytes).CopyTo(data.AsSpan(page * 4, copyBytes));
            }

            return new NtagImage(card, typeName, data);
        }, cancelKeepsSession: true);
    }

    public Task<int> WriteNtagAsync(ReadOnlyMemory<byte> data, byte[]? password4, IProgress<DeviceProgress>? progress,
        CancellationToken cancel)
    {
        if (password4 is { Length: not 4 })
            throw new DeviceException("NTAG 密码必须为 4 字节。");
        if (data.Length < 20 || data.Length % 4 != 0)
            throw new DeviceException("NTAG 数据长度必须为 4 字节的倍数且至少 20 字节。");

        return _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            _ = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
            if (password4 is not null && !chip.AuthenticateNtag(password4))
                throw new DeviceException("NTAG 密码认证失败。");

            var totalPages = data.Length / 4;
            var written = 0;
            // Start at page 4 to avoid overwriting UID, lock bytes, and capability container (pages 0..3).
            for (var page = 4; page < totalPages; page++)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report(new(page - 4, totalPages - 4, $"写入 NTAG 页 {page}/{totalPages}"));
                var slice = data.Span.Slice(page * 4, 4);
                if (!chip.WriteNtagPage((byte)page, slice))
                    throw new DeviceException($"写入 NTAG 页 {page} 失败。");
                written++;
            }

            for (var page = 4; page < totalPages; page += 4)
            {
                cancel.ThrowIfCancellationRequested();
                var verify = chip.ReadNtagPages((byte)page) ?? throw new DeviceException($"读回校验 NTAG 页 {page} 失败。");
                var checkBytes = Math.Min(16, data.Length - page * 4);
                if (!verify.AsSpan(0, checkBytes).SequenceEqual(data.Span.Slice(page * 4, checkBytes)))
                    throw new DeviceException($"NTAG 页 {page} 读回校验不一致。");
            }

            return written;
        }, cancelKeepsSession: true);
    }

    public Task<Iso14443BInfo?> ReadIso14443BIdAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        var pupi = chip.SelectIso14443B();
        if (pupi is null)
            return null;
        var id = chip.ReadIso14443BPhysicalId() ?? throw new DeviceException("读取 ISO14443B 物理 ID 失败。");
        return new Iso14443BInfo(pupi, id);
    }, cancelKeepsSession: true);

    public Task<LowFrequencyCard?> ReadLowFrequencyIdAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        var raw = chip.ReadLowFrequencyId();
        return raw is null ? null : new LowFrequencyCard("ID (125kHz)", raw);
    }, cancelKeepsSession: true);

    public Task<bool> WriteLowFrequencyIdAsync(ReadOnlyMemory<byte> id4, byte mode, CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        return chip.WriteLowFrequencyId(id4.Span, mode);
    }, cancelKeepsSession: true);

    public Task<LowFrequencyCard?> ReadLowFrequencyHidAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        var raw = chip.ReadLowFrequencyHid();
        return raw is null ? null : new LowFrequencyCard("HID (125kHz)", raw);
    }, cancelKeepsSession: true);

    public Task SetLowPowerModeAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        chip.SetLowPowerMode();
        return true;
    }, cancelKeepsSession: true);

    private void EnableBleKeepAlive(string port)
    {
        if (port.StartsWith("BLE:", StringComparison.Ordinal))
            _session.EnableKeepAlive(TimeSpan.FromSeconds(10), chip => chip.Ping());
    }

    public Task<bool> DetectGdmAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        _ = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
        return chip.DetectGdm();
    }, cancelKeepsSession: true);

    public Task<bool> UnlockFuidAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        return chip.UnlockFuid();
    }, cancelKeepsSession: true);

    public Task<bool> LockUfuidAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        return chip.LockUfuid();
    }, cancelKeepsSession: true);

    public Task<bool> WriteLowFrequencyHidAsync(ReadOnlyMemory<byte> payload, CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        return chip.WriteLowFrequencyHid(payload.Span);
    }, cancelKeepsSession: true);

    public Task<PrngReport> DiagnosePrngAsync(IReadOnlyList<byte[]> keys, CancellationToken cancel)
    {
        var candidates = keys.Count > 0 ? ValidateKeys(keys) : [];
        return _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            var card = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
            return PrngCheck.Diagnose(chip, card, candidates, cancel);
        }, cancelKeepsSession: true);
    }

    public Task<bool> OperateValueBlockAsync(int block, ValueBlockOp op, int amount, byte[] key6, bool isKeyB, CancellationToken cancel)
    {
        if (key6.Length != 6)
            throw new DeviceException("密钥长度必须为 6 字节。");
        return _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            var card = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
            if (!chip.Authenticate(block, isKeyB, key6, card))
                throw new DeviceException($"块 {block} 认证失败。");
            return chip.ValueBlockOperation(block, (byte)op, amount);
        }, cancelKeepsSession: true);
    }

    public Task<NtagInfo?> GetNtagInfoAsync(CancellationToken cancel) => _session.RunAsync(chip =>
    {
        cancel.ThrowIfCancellationRequested();
        _ = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
        var version = chip.GetNtagVersion();
        if (version is null)
            return null;
        var sig = chip.ReadNtagSignature() ?? [];
        return new NtagInfo(version, sig);
    }, cancelKeepsSession: true);

    public Task<bool> ConfigureNtagPasswordAsync(byte[] password4, byte[] pack2, byte auth0, bool readProtect, CancellationToken cancel)
    {
        if (password4.Length != 4 || pack2.Length != 2)
            throw new DeviceException("NTAG 密码必须为 4 字节且 PACK 必须为 2 字节。");
        return _session.RunAsync(chip =>
        {
            cancel.ThrowIfCancellationRequested();
            _ = chip.SelectCard() ?? throw new DeviceException("未检测到卡片。");
            return chip.ConfigureNtagPassword(password4, pack2, auth0, readProtect);
        }, cancelKeepsSession: true);
    }

    private static List<byte[]> ValidateKeys(IReadOnlyList<byte[]> keys)
    {
        if (keys.Count == 0 || keys.Any(k => k.Length != 6))
            throw new DeviceException("需要至少一个 6 字节密钥。");
        return [.. keys.Select(k => k.ToArray())];
    }

    public void Dispose() => _session.Dispose();
}
