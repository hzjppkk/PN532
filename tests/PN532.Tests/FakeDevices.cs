using System.IO;
using System.Text;
using Crapto1Sharp;
using PN532.Modules.Reader;
using PN532.Platform.Serial;

namespace PN532.Tests;

/// <summary>Serial endpoint that answers whatever the host writes.</summary>
internal abstract class FakeStream : ISerialStream, ISerialPorts
{
    private readonly Queue<byte> _pending = new();

    public bool Opened { get; private set; }
    public int OpenedBaudRate { get; private set; }

    public IReadOnlyList<string> PortNames() => ["COM7"];

    public ISerialStream Open(string port, int baudRate, bool controlLines)
    {
        Opened = true;
        OpenedBaudRate = baudRate;
        _pending.Clear();
        return this;
    }

    public void Write(ReadOnlySpan<byte> data) => Receive(data.ToArray());

    // One byte per call exercises reassembly of split replies.
    public int Read(Span<byte> buffer, TimeSpan timeout)
    {
        if (_pending.Count == 0)
        {
            Thread.Sleep(1);
            return 0;
        }

        buffer[0] = _pending.Dequeue();
        return 1;
    }

    public void DiscardInput() => _pending.Clear();

    public void Dispose() => Opened = false;

    protected abstract void Receive(byte[] data);

    protected void Reply(params byte[] data)
    {
        foreach (var b in data)
            _pending.Enqueue(b);
    }

    protected void Reply(string line) => Reply(Encoding.ASCII.GetBytes(line + "\r\n"));
}

/// <summary>PN532 over HSU with one virtual MIFARE Classic 1K card.</summary>
internal sealed class FakePn532 : FakeStream
{
    private bool _selected;
    private int _sector = -1;
    private bool _keyB;
    private bool _gen1aUnlocked;
    private int _gen1aStep;
    private int _pendingGen1aWriteBlock = -1;
    private byte _reg633d;
    private bool _autoCrc = true;
    private bool _autoParity = true;
    private byte _rxLastBits;
    private Crypto1State _pcs;
    private uint _lastNt;
    private uint _ntSeed = 0x1234;
    private bool _awaitingAr;
    private bool _cryptoAuthed;
    private bool _typeBSelected;
    private bool _ntagAuthed;
    private int? _pendingBaudRate;
    private int _pendingGdmWriteBlock = -1;
    private int _staticNestedCounter;

    public int ChipBaudRate { get; private set; } = 115200;
    public int RawTransceiveCount { get; private set; }
    public int PingCount { get; private set; }
    public int PowerDownCount { get; private set; }
    public byte[]? LastLfIdWrite { get; private set; }
    public bool StaticNonceMode { get; set; }
    public byte[] Card { get; } = new byte[1024];
    public byte[] Uid { get; } = [0xDE, 0xAD, 0xBE, 0xEF];
    public bool SupportsGen1a { get; set; }
    public bool SupportsGdm { get; set; }
    public bool SupportsFuid { get; set; }
    public bool SupportsUfuidLock { get; set; }
    public ulong? Fm11rf08sBackdoorKey { get; set; }
    public bool AllowNormalBlock0Write { get; set; }
    public bool WeakPrng { get; set; } = true;
    public int NestedDistance { get; set; } = 160;
    public bool NtagMode { get; set; }
    public byte[] NtagMemory { get; } = new byte[180];
    public byte[]? NtagPassword { get; set; }
    public byte[]? TypeBPupi { get; set; }
    public byte[] TypeBPhysicalId { get; } = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];

    /// <summary>Number of block reads after which the card leaves the field.</summary>
    public int RemoveAfterReads { get; set; } = int.MaxValue;

    public bool CorruptChecksum { get; set; }

    public FakePn532()
    {
        for (var i = 0; i < Card.Length; i++)
            Card[i] = (byte)i;
        for (var sector = 0; sector < 16; sector++)
            SetTrailer(sector, Repeat(0xFF), [0xFF, 0x07, 0x80, 0x69], Repeat(0xFF));
        NtagMemory[14] = 0x12; // CC byte 2 for NTAG213 (180 bytes).
    }

    public static byte[] Repeat(byte value) => Enumerable.Repeat(value, 6).ToArray();

    public void SetTrailer(int sector, byte[] keyA, byte[] access, byte[] keyB) =>
        new byte[][] { keyA, access, keyB }.SelectMany(x => x).ToArray().CopyTo(Card, (sector * 4 + 3) * 16);

    protected override void Receive(byte[] data)
    {
        if (OpenedBaudRate != ChipBaudRate)
            return;

        // Host ACK after SetSerialBaudRate commits the new baud rate on the chip side.
        if (data.Length == 6 && data is [0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00])
        {
            if (_pendingBaudRate is { } nextBaud)
            {
                ChipBaudRate = nextBaud;
                _pendingBaudRate = null;
            }
            return;
        }

        // Text mode switch and the wake-up preamble get no answer.
        if (data.Length < 8 || data[0] != 0 || data[2] != 0xFF)
            return;

        var command = data[6..(6 + data[3] - 1)];
        Reply(0, 0, 0xFF, 0, 0xFF, 0);
        byte[] result = command[0] switch
        {
            0x02 => HandlePing(),
            0x06 => ReadRegister(command),
            0x08 => WriteRegisters(command),
            0x10 => SetSerialBaudRate(command),
            0x16 => HandlePowerDown(),
            0x42 => CommunicateThru(command),
            0x4A => Select(command),
            0x40 => Exchange(command),
            0x86 => HandleTgGetData(),
            0x8C => HandleTgInitAsTarget(command),
            0x8E => HandleTgSetData(command),
            0xAC => [0x01, 0x23, 0x45, 0x67, 0x89],
            0xAD => [26, 0xAA, 0xBB, 0xCC],
            0xAB => [0x00],
            0xB2 => HandleLfWrite(command),
            _ => [],
        };
        byte[] body = [0xD5, (byte)(command[0] + 1), .. result];
        var checksum = (byte)(-body.Sum(b => b) + (CorruptChecksum ? 1 : 0));
        Reply([0, 0, 0xFF, (byte)body.Length, (byte)-body.Length, .. body, checksum, 0]);
    }

    private byte[] SetSerialBaudRate(byte[] command)
    {
        _pendingBaudRate = command[1] switch
        {
            0x04 => 115200,
            0x05 => 230400,
            0x06 => 460800,
            0x07 => 921600,
            _ => throw new InvalidOperationException($"Unexpected baudrate code: {command[1]:X2}"),
        };
        return [];
    }

    private byte[] HandlePing()
    {
        PingCount++;
        return [0x32, 1, 6, 7];
    }

    private byte[] HandlePowerDown()
    {
        PowerDownCount++;
        return [0x00];
    }

    private byte[] HandleLfWrite(byte[] command)
    {
        LastLfIdWrite = command.Skip(1).Take(4).ToArray();
        return [0x00];
    }

    private byte[] Select(byte[] command)
    {
        _sector = -1;
        _awaitingAr = false;
        _cryptoAuthed = false;
        _ntagAuthed = false;
        _rxLastBits = 0;
        if (command.Length >= 4 && command[2] == 0x03)
        {
            _selected = false;
            _typeBSelected = TypeBPupi is not null;
            return _typeBSelected ? [1, 1, 0x50, .. TypeBPupi!, 0, 0, 0, 0, 0, 0, 0] : [0];
        }

        _typeBSelected = false;
        _pendingGdmWriteBlock = -1;
        _selected = RemoveAfterReads > 0;
        if (!_selected)
            return [0];
        return NtagMode
            ? [1, 1, 0x00, 0x44, 0x00, 7, 0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66]
            : [1, 1, 0x00, 0x04, 0x08, 4, .. Uid];
    }

    private byte[] Exchange(byte[] command)
    {
        if (_typeBSelected && command.Length == 7 && command[2] == 0x00 && command[3] == 0x36)
            return [0x00, .. TypeBPhysicalId, 0x90, 0x00];

        if (NtagMode)
        {
            if (!_selected)
                return Refuse();
            if (command[2] == 0x1B && command.Length == 7)
            {
                if (NtagPassword is not null && !command.AsSpan(3, 4).SequenceEqual(NtagPassword))
                    return Refuse();
                _ntagAuthed = true;
                return [0x00, 0x00, 0x00];
            }

            if (NtagPassword is not null && !_ntagAuthed)
                return Refuse();

            if (command[2] == 0x30)
            {
                var start = command[3] * 4;
                var buf = new byte[16];
                if (start < NtagMemory.Length)
                    NtagMemory.AsSpan(start, Math.Min(16, NtagMemory.Length - start)).CopyTo(buf);
                return [0x00, .. buf];
            }

            if (command[2] == 0xA2 && command.Length == 8)
            {
                var offset = command[3] * 4;
                if (offset + 4 > NtagMemory.Length)
                    return Refuse();
                command.AsSpan(4, 4).CopyTo(NtagMemory.AsSpan(offset, 4));
                return [0x00];
            }

            return Refuse();
        }
        var block = command[3];
        var trailer = Card.AsSpan((block / 4 * 4 + 3) * 16, 16).ToArray();
        var condition = ((trailer[7] >> 7) << 2) | (((trailer[8] >> 3) & 1) << 1) | (trailer[8] >> 7);
        var keyBReadable = condition is 0 or 1 or 2;
        if (command[2] is 0x60 or 0x61)
        {
            var keyB = command[2] == 0x61;
            var expected = trailer.AsSpan(keyB ? 10 : 0, 6);
            if (!_selected || !command.AsSpan(4, 6).SequenceEqual(expected))
                return Refuse();
            _sector = block / 4;
            _keyB = keyB;
            return [0];
        }

        if (!_selected || _sector != block / 4 || (_keyB && keyBReadable) || RemoveAfterReads-- <= 0)
            return Refuse();

        if (command[2] == 0xA0)
        {
            if (block == 0 && !AllowNormalBlock0Write)
                return Refuse();
            if (command.Length != 20)
                return Refuse();
            command.AsSpan(4, 16).CopyTo(Card.AsSpan(block * 16, 16));
            return [0];
        }

        if (command[2] is 0xC0 or 0xC1 or 0xC2 && command.Length >= 8)
        {
            int cur = BitConverter.ToInt32(Card, block * 16);
            int delta = BitConverter.ToInt32(command, 4);
            _valueBuffer = command[2] switch
            {
                0xC0 => cur - delta,
                0xC1 => cur + delta,
                _ => cur,
            };
            return [0];
        }

        if (command[2] == 0xB0)
        {
            var span = Card.AsSpan(block * 16, 16);
            BitConverter.TryWriteBytes(span[..4], _valueBuffer);
            BitConverter.TryWriteBytes(span.Slice(4, 4), ~_valueBuffer);
            BitConverter.TryWriteBytes(span.Slice(8, 4), _valueBuffer);
            return [0];
        }

        if (command[2] != 0x30)
            return Refuse();

        var data = Card.AsSpan(block * 16, 16).ToArray();
        if (block % 4 == 3)
        {
            data.AsSpan(0, 6).Clear();
            if (!keyBReadable)
                data.AsSpan(10, 6).Clear();
        }

        return [0, .. data];
    }

    private byte[] ReadRegister(byte[] command)
    {
        if (command.Length < 3)
            return [];
        var addr = (ushort)((command[1] << 8) | command[2]);
        return addr == 0x633C ? [_rxLastBits] : [0];
    }

    private byte[] WriteRegisters(byte[] command)
    {
        for (var i = 1; i + 2 < command.Length; i += 3)
        {
            var addr = (ushort)((command[i] << 8) | command[i + 1]);
            var val = command[i + 2];
            switch (addr)
            {
                case 0x6302:
                    _autoCrc = (val & 0x80) != 0;
                    break;
                case 0x630D:
                    _autoParity = (val & 0x10) == 0;
                    break;
                case 0x633D:
                    _reg633d = val;
                    break;
            }
        }

        return [];
    }

    private byte[] CommunicateThru(byte[] command)
    {
        if (!_autoParity)
            RawTransceiveCount++;
        var payload = command.AsSpan(1);
        if (NtagMode && payload.Length >= 1 && payload[0] == 0x60)
            return [0x00, 0x00, 0x04, 0x04, 0x02, 0x01, 0x00, 0x0F, 0x03];
        if (NtagMode && payload.Length >= 2 && payload[0] == 0x3C && payload[1] == 0x00)
            return [0x00, .. Enumerable.Range(1, 32).Select(i => (byte)i)];
        if (payload.Length == 4 && payload[0] == 0x50 && payload[1] == 0x00)
        {
            _gen1aUnlocked = false;
            _gen1aStep = 1;
            _pendingGen1aWriteBlock = -1;
            _awaitingAr = false;
            _cryptoAuthed = false;
            return [0x01];
        }

        if (!_autoCrc && _autoParity && !_awaitingAr && !_cryptoAuthed
            && payload.Length == 4 && payload[0] is 0x60 or 0x61 or 0x64 or 0x65 or 0x80 or 0x81)
        {
            if (payload[0] is 0x80 or 0x81 && !SupportsGdm)
                return [0x01];

            ulong key48;
            if (payload[0] is 0x64 or 0x65)
            {
                if (Fm11rf08sBackdoorKey is not { } backdoor)
                    return [0x01];
                key48 = backdoor;
            }
            else if (payload[0] is 0x80 or 0x81)
            {
                key48 = SectorKey48(payload[1] / 4, payload[0] == 0x80);
            }
            else
            {
                key48 = SectorKey48(payload[1] / 4, payload[0] == 0x61);
            }

            var nt = NextNonce(weakOnly: true);
            var uid32 = ((uint)Uid[0] << 24) | ((uint)Uid[1] << 16) | ((uint)Uid[2] << 8) | Uid[3];
            _pcs = new Crypto1State(key48);
            Crypto1.Crypto1Word(ref _pcs, nt ^ uid32, false);
            _lastNt = nt;
            _awaitingAr = true;
            _rxLastBits = 0;
            return [0x00, (byte)(nt >> 24), (byte)(nt >> 16), (byte)(nt >> 8), (byte)nt];
        }

        if (!_autoParity && _awaitingAr && payload.Length == 9)
        {
            Span<byte> rx = stackalloc byte[8];
            Span<byte> rxPar = stackalloc byte[8];
            Pn532.UnwrapFrame(payload, 72, rx, rxPar);

            for (var i = 0; i < 4; i++)
                _ = Crypto1.Crypto1Byte(ref _pcs, rx[i], true);

            uint arPlain = 0;
            for (var i = 4; i < 8; i++)
                arPlain = (arPlain << 8) | (byte)(Crypto1.Crypto1Byte(ref _pcs, 0, false) ^ rx[i]);

            if (arPlain != Crypto1.PrngSuccessor(_lastNt, 64))
                return [0x14];

            var atPlain = Crypto1.PrngSuccessor(_lastNt, 96);
            Span<byte> atEnc = stackalloc byte[4];
            Span<byte> atPar = stackalloc byte[4];
            for (var i = 0; i < 4; i++)
            {
                var plainByte = (byte)(atPlain >> (24 - i * 8));
                atEnc[i] = (byte)(Crypto1.Crypto1Byte(ref _pcs, 0, false) ^ plainByte);
                atPar[i] = (byte)(Crypto1.Filter(_pcs.Odd) ^ Crypto1.OddParity8(plainByte));
            }

            Span<byte> outFrame = stackalloc byte[5];
            Pn532.WrapFrame(atEnc, 32, atPar, outFrame);
            _rxLastBits = 4;
            _lastNt = atPlain;
            _awaitingAr = false;
            _cryptoAuthed = true;
            return [0x00, .. outFrame];
        }

        if (!_autoParity && _cryptoAuthed && _pendingGdmWriteBlock >= 0 && payload.Length == 21)
        {
            Span<byte> rx = stackalloc byte[18];
            Span<byte> rxPar = stackalloc byte[18];
            Pn532.UnwrapFrame(payload, 144, rx, rxPar);
            for (var i = 0; i < 16; i++)
                Card[_pendingGdmWriteBlock * 16 + i] = (byte)(Crypto1.Crypto1Byte(ref _pcs, 0, false) ^ rx[i]);
            _ = Crypto1.Crypto1Byte(ref _pcs, 0, false);
            _ = Crypto1.Crypto1Byte(ref _pcs, 0, false);
            _pendingGdmWriteBlock = -1;
            _rxLastBits = 4;
            return [0x00, 0x0A];
        }

        if (!_autoParity && _cryptoAuthed && payload.Length == 5)
        {
            Span<byte> rx = stackalloc byte[4];
            Span<byte> rxPar = stackalloc byte[4];
            Pn532.UnwrapFrame(payload, 36, rx, rxPar);

            Span<byte> authPlain = stackalloc byte[4];
            for (var i = 0; i < 4; i++)
                authPlain[i] = (byte)(Crypto1.Crypto1Byte(ref _pcs, 0, false) ^ rx[i]);

            if (authPlain[0] == 0xA8)
            {
                _pendingGdmWriteBlock = authPlain[1];
                _rxLastBits = 4;
                return [0x00, 0x0A];
            }

            if (authPlain[0] == 0x30)
            {
                Span<byte> blockWithCrc = stackalloc byte[18];
                Card.AsSpan(authPlain[1] * 16, 16).CopyTo(blockWithCrc);
                Pn532.AppendCrcA(blockWithCrc, 16);

                Span<byte> enc = stackalloc byte[18];
                Span<byte> par = stackalloc byte[18];
                for (var i = 0; i < 18; i++)
                {
                    enc[i] = (byte)(Crypto1.Crypto1Byte(ref _pcs, 0, false) ^ blockWithCrc[i]);
                    par[i] = (byte)(Crypto1.Filter(_pcs.Odd) ^ Crypto1.OddParity8(blockWithCrc[i]));
                }

                Span<byte> outBlock = stackalloc byte[21];
                Pn532.WrapFrame(enc, 144, par, outBlock);
                _rxLastBits = 2;
                return [0x00, .. outBlock];
            }

            if (authPlain[0] is not (0x60 or 0x61))
                return [0x14];

            var ntNew = StaticNonceMode
                ? (_staticNestedCounter++ % 2 == 0 ? 0x01020304u : Crypto1.PrngSuccessor(0x01020304u, 16))
                : WeakPrng
                    ? Crypto1.PrngSuccessor(_lastNt, NestedDistance)
                    : MakeNonWeakNonce(_lastNt);
            var key48 = SectorKey48(authPlain[1] / 4, authPlain[0] == 0x61);
            var uid32 = ((uint)Uid[0] << 24) | ((uint)Uid[1] << 16) | ((uint)Uid[2] << 8) | Uid[3];
            _pcs = new Crypto1State(key48);

            Span<byte> ntEnc = stackalloc byte[4];
            Span<byte> ntPar = stackalloc byte[4];
            for (var i = 0; i < 4; i++)
            {
                var ntByte = (byte)(ntNew >> (24 - i * 8));
                var uidByte = (byte)(uid32 >> (24 - i * 8));
                ntEnc[i] = (byte)(Crypto1.Crypto1Byte(ref _pcs, (byte)(ntByte ^ uidByte), false) ^ ntByte);
                ntPar[i] = (byte)(Crypto1.Filter(_pcs.Odd) ^ Crypto1.OddParity8(ntByte));
            }

            Span<byte> outFrame = stackalloc byte[5];
            Pn532.WrapFrame(ntEnc, 32, ntPar, outFrame);
            _rxLastBits = 4;
            _lastNt = ntNew;
            _awaitingAr = true;
            _cryptoAuthed = false;
            return [0x00, .. outFrame];
        }

        if (SupportsFuid && _gen1aStep == 1 && _reg633d == 0x07 && payload.Length == 1 && payload[0] == 0x20)
        {
            _gen1aStep = 2;
            return [0x00, 0x0A];
        }

        if (SupportsFuid && _gen1aStep == 2 && _reg633d == 0x00 && payload.Length == 1 && payload[0] == 0x23)
        {
            _gen1aStep = 0;
            return [0x00, 0x0A];
        }

        if (!SupportsGen1a)
            return [0x01];

        if (_gen1aStep == 1 && _reg633d == 0x07 && payload.Length == 1 && payload[0] == 0x40)
        {
            _gen1aStep = 2;
            return [0x00, 0x0A];
        }

        if (_gen1aStep == 2 && _reg633d == 0x00 && payload.Length == 1 && payload[0] == 0x43)
        {
            _gen1aStep = 0;
            _gen1aUnlocked = true;
            return [0x00, 0x0A];
        }

        if (!_gen1aUnlocked)
            return [0x01];

        if (SupportsUfuidLock && payload is [0xE1, 0x00, 0xE1, 0xEE])
            return [0x00];

        if (SupportsUfuidLock && payload.Length == 18 && payload[0] == 0x85)
            return [0x00];

        if (_pendingGen1aWriteBlock >= 0 && payload.Length == 16)
        {
            payload.CopyTo(Card.AsSpan(_pendingGen1aWriteBlock * 16, 16));
            _pendingGen1aWriteBlock = -1;
            return [0x00, 0x0A];
        }

        if (payload.Length == 2 && payload[0] == 0xA0)
        {
            _pendingGen1aWriteBlock = payload[1];
            return [0x00, 0x0A];
        }

        if (payload.Length == 2 && payload[0] == 0x30)
        {
            var block = payload[1];
            return [0x00, .. Card.AsSpan(block * 16, 16)];
        }

        return [0x01];
    }

    private int _valueBuffer;
    private readonly byte[] _targetRx = [0x00, 0xA4, 0x04, 0x00];
    public byte[]? LastTargetTx { get; private set; }

    private byte[] HandleTgInitAsTarget(byte[] command) =>
        command.Length >= 38 ? [0x08, 0x04, 0x00, .. Uid[..3]] : [0x01];

    private byte[] HandleTgGetData() => [0x00, .. _targetRx];

    private byte[] HandleTgSetData(byte[] command)
    {
        LastTargetTx = command[1..];
        return [0x00];
    }

    private ulong SectorKey48(int sector, bool keyB)
    {
        var offset = (sector * 4 + 3) * 16 + (keyB ? 10 : 0);
        ulong key = 0;
        for (var i = 0; i < 6; i++)
            key = (key << 8) | Card[offset + i];
        return key;
    }

    private uint NextNonce(bool weakOnly)
    {
        if (StaticNonceMode)
            return 0x01020304u;
        _ntSeed = (_ntSeed * 1103515245u + 12345u) & 0xFFFF;
        var hi = (ushort)(_ntSeed == 0 ? 1 : _ntSeed);
        var nt = Crypto1.PrngSuccessor(hi, 16);
        return weakOnly ? nt : MakeNonWeakNonce(nt);
    }

    private static uint MakeNonWeakNonce(uint nt)
    {
        var candidate = nt ^ 0x0001u;
        return NestedAttack.ValidatePrngNonce(candidate) ? candidate ^ 0x0002u : candidate;
    }

    private byte[] Refuse()
    {
        _selected = false;
        return [0x14];
    }
}

/// <summary>Chameleon GP text commands and XMODEM with eight slots.</summary>
internal sealed class FakeChameleon : FakeStream
{
    private enum Mode { Text, Upload, Download }

    private readonly MemoryStream _upload = new();
    private Mode _mode;
    private int _packet;
    private byte[] _downloadSource = [];

    public int Slot { get; private set; } = 1;
    public byte[][] Slots { get; } = Enumerable.Range(0, 8).Select(_ => new byte[1024]).ToArray();
    public byte[] DetectionData { get; set; } = [];
    public List<string> Commands { get; } = [];

    /// <summary>Flips a stored byte so that verification fails.</summary>
    public bool CorruptStore { get; set; }

    protected override void Receive(byte[] data)
    {
        switch (_mode)
        {
            case Mode.Upload when data[0] == 0x01:
                _upload.Write(data, 3, 128);
                Reply((byte)0x06);
                break;
            case Mode.Upload when data[0] == 0x04:
                _upload.ToArray().AsSpan(0, 1024).CopyTo(Slots[Slot - 1]);
                if (CorruptStore)
                    Slots[Slot - 1][20] ^= 1;
                _mode = Mode.Text;
                Reply((byte)0x06);
                break;
            case Mode.Download:
                // NAK starts or repeats, ACK advances.
                if (data[0] == 0x06)
                    _packet++;
                SendPacket();
                break;
            default:
                Text(Encoding.ASCII.GetString(data).Trim());
                break;
        }
    }

    private void SendPacket()
    {
        var totalPackets = (_downloadSource.Length + 127) / 128;
        if (_packet > totalPackets)
        {
            _mode = Mode.Text;
        }
        else if (_packet == totalPackets)
        {
            Reply((byte)0x04);
        }
        else
        {
            var chunk = new byte[128];
            Array.Fill(chunk, (byte)0x1A);
            var offset = _packet * 128;
            var copy = Math.Min(128, _downloadSource.Length - offset);
            _downloadSource.AsSpan(offset, copy).CopyTo(chunk);
            Reply([0x01, (byte)(_packet + 1), (byte)~(_packet + 1), .. chunk, (byte)chunk.Sum(b => b)]);
        }
    }

    private void Text(string command)
    {
        Commands.Add(command);
        if (command.StartsWith("SETTING=", StringComparison.Ordinal))
            Slot = int.Parse(command[8..]);

        var value = command switch
        {
            "PCRPANDA?" => "ChameleonGP test",
            "SETTING?" => Slot.ToString(),
            "MEMSIZE?" => "1024",
            "GROUPS?" => "2",
            "RSSI?" => "-45 dBm",
            _ => null,
        };
        if (value is not null)
        {
            Reply("101:OK WITH TEXT");
            Reply(value);
            return;
        }

        if (command == "PCRDETECTION=0")
            DetectionData = [];

        Reply("100:OK");
        if (command == "PCRUPLOAD")
        {
            _mode = Mode.Upload;
            _upload.SetLength(0);
            Reply((byte)0x15);
        }
        else if (command == "DOWNLOAD")
        {
            _downloadSource = Slots[Slot - 1];
            _mode = Mode.Download;
            _packet = 0;
        }
        else if (command == "PCRDETECTION?")
        {
            _downloadSource = DetectionData;
            _mode = Mode.Download;
            _packet = 0;
        }
    }
}

/// <summary>Simulated ChameleonUltra binary LRC device.</summary>
internal sealed class FakeUltra : FakeStream
{
    public byte ActiveSlot { get; private set; }
    public byte ActiveGroup { get; private set; }
    public byte AnimationMode { get; private set; }
    public byte[] Mf1Block { get; } = new byte[16];
    public byte[] LfId { get; } = [0x11, 0x22, 0x33, 0x44, 0x55];
    public byte[] ChipId { get; } = [0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04];
    public Dictionary<(byte Slot, byte Sense), string> Nicknames { get; } = new();
    public Dictionary<(byte Button, bool LongPress), byte> ButtonConfigs { get; } = new();
    public bool SettingsSaved { get; private set; }
    public bool SettingsReset { get; private set; }
    public bool FdsWiped { get; private set; }
    public bool BootloaderEntered { get; private set; }

    protected override void Receive(byte[] data)
    {
        if (!PN532.Modules.Chameleon.UltraFrame.TryDecode(data, out var cmd, out _, out var payload))
            return;

        byte[] resp = cmd switch
        {
            PN532.Modules.Chameleon.UltraFrame.CmdGetAppVersion => [1, 4],
            PN532.Modules.Chameleon.UltraFrame.CmdGetDeviceChipId => ChipId,
            PN532.Modules.Chameleon.UltraFrame.CmdGetBatInfo => [0x0E, 0xD8, 85],
            PN532.Modules.Chameleon.UltraFrame.CmdGetActiveSlot => [ActiveSlot],
            PN532.Modules.Chameleon.UltraFrame.CmdSetActiveSlot => SetSlot(payload),
            PN532.Modules.Chameleon.UltraFrame.CmdGetActiveGroup => [ActiveGroup],
            PN532.Modules.Chameleon.UltraFrame.CmdSetActiveGroup => SetGroup(payload),
            PN532.Modules.Chameleon.UltraFrame.CmdGetSlotNickName => GetNickname(payload),
            PN532.Modules.Chameleon.UltraFrame.CmdSetSlotNickName => SetNickname(payload),
            PN532.Modules.Chameleon.UltraFrame.CmdDeleteSlotNickName => DeleteNickname(payload),
            PN532.Modules.Chameleon.UltraFrame.CmdGetAnimation => [AnimationMode],
            PN532.Modules.Chameleon.UltraFrame.CmdSetAnimation => SetAnim(payload),
            PN532.Modules.Chameleon.UltraFrame.CmdGetButtonPressConfig => [ButtonConfigs.GetValueOrDefault((payload[0], false))],
            PN532.Modules.Chameleon.UltraFrame.CmdSetButtonPressConfig => SetBtn(payload, false),
            PN532.Modules.Chameleon.UltraFrame.CmdGetButtonLongPressConfig => [ButtonConfigs.GetValueOrDefault((payload[0], true))],
            PN532.Modules.Chameleon.UltraFrame.CmdSetButtonLongPressConfig => SetBtn(payload, true),
            PN532.Modules.Chameleon.UltraFrame.CmdDeviceSaveSettings => MarkFlag(() => SettingsSaved = true),
            PN532.Modules.Chameleon.UltraFrame.CmdDeviceResetSettings => MarkFlag(() => SettingsReset = true),
            PN532.Modules.Chameleon.UltraFrame.CmdWipeFds => MarkFlag(() => FdsWiped = true),
            PN532.Modules.Chameleon.UltraFrame.CmdDeviceEnterBootloader => MarkFlag(() => BootloaderEntered = true),
            PN532.Modules.Chameleon.UltraFrame.CmdMf1ReadEmuBlockData => Mf1Block,
            PN532.Modules.Chameleon.UltraFrame.CmdMf1WriteEmuBlockData => WriteMf1(payload),
            PN532.Modules.Chameleon.UltraFrame.CmdLfGetEmuId => LfId,
            PN532.Modules.Chameleon.UltraFrame.CmdLfSetEmuId => WriteLf(payload),
            _ => [],
        };
        Reply(PN532.Modules.Chameleon.UltraFrame.Encode(cmd, 0, resp));
    }

    private byte[] SetSlot(byte[] payload)
    {
        ActiveSlot = payload[0];
        return [];
    }

    private byte[] SetGroup(byte[] payload)
    {
        ActiveGroup = payload[0];
        return [];
    }

    private byte[] GetNickname(byte[] payload) =>
        Nicknames.TryGetValue((payload[0], payload[1]), out var name)
            ? System.Text.Encoding.UTF8.GetBytes(name)
            : [];

    private byte[] SetNickname(byte[] payload)
    {
        Nicknames[(payload[0], payload[1])] = System.Text.Encoding.UTF8.GetString(payload[2..]);
        return [];
    }

    private byte[] DeleteNickname(byte[] payload)
    {
        Nicknames.Remove((payload[0], payload[1]));
        return [];
    }

    private byte[] SetAnim(byte[] payload)
    {
        AnimationMode = payload[0];
        return [];
    }

    private byte[] SetBtn(byte[] payload, bool longPress)
    {
        ButtonConfigs[(payload[0], longPress)] = payload[1];
        return [];
    }

    private static byte[] MarkFlag(Action mark)
    {
        mark();
        return [];
    }

    private byte[] WriteMf1(byte[] payload)
    {
        payload.AsSpan(1, 16).CopyTo(Mf1Block);
        return [];
    }

    private byte[] WriteLf(byte[] payload)
    {
        payload.AsSpan(0, 5).CopyTo(LfId);
        return [];
    }
}
