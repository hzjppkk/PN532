using System.Buffers.Binary;
using Crapto1Sharp;
using PN532.Contracts;
using PN532.Platform.Serial;

namespace PN532.Modules.Reader;

internal sealed partial class Pn532
{
    public CardTarget? SelectCard()
    {
        // InListPassiveTarget: one target, 106 kbps type A.
        var reply = Command([0x4A, 0x01, 0x00]);
        if (reply.Length < 1 || reply[0] == 0)
            return null;
        if (reply.Length < 6 || reply.Length < 6 + reply[5] || reply[5] < 4)
            throw new LinkException("寻卡响应格式错误。");
        return new CardTarget(reply[6..(6 + reply[5])], reply[4], (ushort)((reply[2] << 8) | reply[3]));
    }

    /// <summary>False when the card refuses; it is then halted and must be selected again.</summary>
    public bool Authenticate(int block, bool keyB, ReadOnlySpan<byte> key, CardTarget card)
    {
        // MIFARE authentication uses the last four UID bytes.
        byte[] command = [0x40, 0x01, (byte)(keyB ? 0x61 : 0x60), (byte)block, .. key, .. card.Uid.TakeLast(4)];
        return Succeeded(Command(command));
    }

    /// <summary>Null when the card refuses; it is then halted.</summary>
    public byte[]? ReadBlock(int block)
    {
        var reply = Command([0x40, 0x01, 0x30, (byte)block]);
        if (!Succeeded(reply))
            return null;
        return reply.Length == 17 ? reply[1..] : throw new LinkException("读块响应长度错误。");
    }

    /// <summary>False when the card refuses; it is then halted.</summary>
    public bool WriteBlock(int block, ReadOnlySpan<byte> data)
    {
        if (data.Length != 16)
            throw new ArgumentException("Block data must be 16 bytes.", nameof(data));
        byte[] command = [0x40, 0x01, 0xA0, (byte)block, .. data];
        return Succeeded(Command(command));
    }

    /// <summary>Executes MIFARE Classic native Value Block operation (0xC0 Dec, 0xC1 Inc, 0xC2 Restore) followed by Transfer (0xB0).</summary>
    public bool ValueBlockOperation(int block, byte opcode, int amount)
    {
        if (opcode is not (0xC0 or 0xC1 or 0xC2))
            throw new ArgumentOutOfRangeException(nameof(opcode), "ValueBlock opcode must be 0xC0, 0xC1, or 0xC2.");

        byte[] opPayload =
        [
            0x40, 0x01, opcode, (byte)block,
            (byte)(amount & 0xFF),
            (byte)((amount >> 8) & 0xFF),
            (byte)((amount >> 16) & 0xFF),
            (byte)((amount >> 24) & 0xFF),
        ];
        var opReply = Command(opPayload);
        if (!Succeeded(opReply))
            return false;

        var transferReply = Command([0x40, 0x01, 0xB0, (byte)block]);
        return Succeeded(transferReply);
    }

    public byte[]? ReadBlockCrypto1(ref Crypto1State pcs, int block)
    {
        Span<byte> cmd = [0x30, (byte)block, 0, 0];
        AppendCrcA(cmd, 2);

        Span<byte> cmdEnc = stackalloc byte[4];
        Span<byte> cmdPar = stackalloc byte[4];
        for (var i = 0; i < 4; i++)
        {
            cmdEnc[i] = (byte)(Crypto1.Crypto1Byte(ref pcs, 0x00, false) ^ cmd[i]);
            cmdPar[i] = (byte)(Crypto1.Filter(pcs.Odd) ^ Crypto1.OddParity8(cmd[i]));
        }

        Span<byte> rx = stackalloc byte[20];
        Span<byte> rxPar = stackalloc byte[20];
        var bits = TransceiveRawBits(cmdEnc, 32, cmdPar, rx, rxPar);
        if (bits != 144)
            return null;

        Span<byte> plain = stackalloc byte[18];
        for (var i = 0; i < 18; i++)
            plain[i] = (byte)(Crypto1.Crypto1Byte(ref pcs, 0x00, false) ^ rx[i]);

        Span<byte> crcCheck = stackalloc byte[18];
        plain[..16].CopyTo(crcCheck);
        AppendCrcA(crcCheck, 16);
        if (crcCheck[16] != plain[16] || crcCheck[17] != plain[17])
            return null;

        return plain[..16].ToArray();
    }

    private bool SendEncryptedCommandAndExpectAck(ref Crypto1State pcs, ReadOnlySpan<byte> plain)
    {
        Span<byte> enc = stackalloc byte[plain.Length];
        Span<byte> par = stackalloc byte[plain.Length];
        for (var i = 0; i < plain.Length; i++)
        {
            enc[i] = (byte)(Crypto1.Crypto1Byte(ref pcs, 0x00, false) ^ plain[i]);
            par[i] = (byte)(Crypto1.Filter(pcs.Odd) ^ Crypto1.OddParity8(plain[i]));
        }

        Span<byte> rx = stackalloc byte[8];
        Span<byte> rxPar = stackalloc byte[8];
        var bits = TransceiveRawBits(enc, plain.Length * 8, par, rx, rxPar);
        return bits == 4 && (rx[0] & 0x0F) == 0x0A;
    }

    private bool AuthenticateCrypto1Core(byte authCmd, int block, uint uid32, ulong key48, out Crypto1State pcs)
    {
        pcs = default;
        SetAutoParity(true);
        SetAutoCrc(false);
        Span<byte> cmd = [authCmd, (byte)block, 0, 0];
        AppendCrcA(cmd, 2);

        var ntReply = InCommunicateThru(cmd);
        if (ntReply.Length < 5 || (ntReply[0] & 0x3F) != 0)
        {
            RestoreNormalFraming();
            return false;
        }

        var nt = BinaryPrimitives.ReadUInt32BigEndian(ntReply.AsSpan(1, 4));
        pcs = new Crypto1State(key48);
        Crypto1.Crypto1Word(ref pcs, nt ^ uid32, false);

        Span<byte> arEnc = stackalloc byte[8];
        Span<byte> arEncPar = stackalloc byte[8];
        for (var i = 0; i < 4; i++)
        {
            arEnc[i] = Crypto1.Crypto1Byte(ref pcs, 0x00, false);
            arEncPar[i] = (byte)(Crypto1.Filter(pcs.Odd) ^ 1);
        }

        var nr = nt;
        nr = Crypto1.PrngSuccessor(nr, 32);
        for (var i = 4; i < 8; i++)
        {
            nr = Crypto1.PrngSuccessor(nr, 8);
            var plain = (byte)(nr & 0xFF);
            arEnc[i] = (byte)(Crypto1.Crypto1Byte(ref pcs, 0x00, false) ^ plain);
            arEncPar[i] = (byte)(Crypto1.Filter(pcs.Odd) ^ Crypto1.OddParity8(plain));
        }

        Span<byte> rx = stackalloc byte[16];
        Span<byte> rxPar = stackalloc byte[16];
        SetAutoParity(false);
        var bits = TransceiveRawBits(arEnc, 64, arEncPar, rx, rxPar);
        if (bits != 32)
        {
            RestoreNormalFraming();
            return false;
        }

        var expectedAt = Crypto1.PrngSuccessor(nr, 32);
        var actualAt = Crypto1.Crypto1Word(ref pcs, 0x00, false) ^ BinaryPrimitives.ReadUInt32BigEndian(rx);
        if (actualAt != expectedAt)
        {
            RestoreNormalFraming();
            return false;
        }

        return true;
    }
}
