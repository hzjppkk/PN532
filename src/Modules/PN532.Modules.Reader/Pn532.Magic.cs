using Crapto1Sharp;
using PN532.Platform.Serial;

namespace PN532.Modules.Reader;

internal sealed partial class Pn532
{
    public static ReadOnlySpan<ulong> Fm11rf08sBackdoorKeys =>
        [0xA396EFA4E24FUL, 0xA31667A8CEC1UL, 0x518B3354E760UL];

    /// <summary>Runs the Gen1a magic backdoor sequence (HALT, 7-bit 0x40, 8-bit 0x43) and restores CRC.</summary>
    public bool UnlockGen1a() => UnlockMagic7Bit8Bit(0x40, 0x43);

    public bool UnlockFuid() => UnlockMagic7Bit8Bit(0x20, 0x23);

    private bool UnlockMagic7Bit8Bit(byte cmd7, byte cmd8)
    {
        WriteRegisters([(0x6302, 0x00), (0x6303, 0x00), (0x633D, 0x00)]);
        var restored = false;
        try
        {
            // HALT has no card response by ISO14443A spec; ignore RF timeout status.
            _ = InCommunicateThru([0x50, 0x00, 0x57, 0xCD]);

            WriteRegisters([(0x633D, 0x07)]);
            var r1 = InCommunicateThru([cmd7]);
            if (!Succeeded(r1) || r1.Length < 2 || r1[1] != 0x0A)
                return false;

            WriteRegisters([(0x633D, 0x00)]);
            var r2 = InCommunicateThru([cmd8]);
            if (!Succeeded(r2) || r2.Length < 2 || r2[1] != 0x0A)
                return false;

            WriteRegisters([(0x6302, 0x80), (0x6303, 0x80)]);
            restored = true;
            return true;
        }
        finally
        {
            if (!restored)
                WriteRegisters([(0x633D, 0x00), (0x6302, 0x80), (0x6303, 0x80)]);
        }
    }

    public bool WriteBlockGen1a(int block, ReadOnlySpan<byte> data)
    {
        if (data.Length != 16)
            throw new ArgumentException("Block data must be 16 bytes.", nameof(data));
        var cmdReply = InCommunicateThru([0xA0, (byte)block]);
        if (!Succeeded(cmdReply) || cmdReply.Length < 2 || cmdReply[1] != 0x0A)
            return false;
        var dataReply = InCommunicateThru(data);
        return Succeeded(dataReply) && dataReply.Length >= 2 && dataReply[1] == 0x0A;
    }

    public byte[]? ReadBlockGen1a(int block)
    {
        var reply = InCommunicateThru([0x30, (byte)block]);
        if (!Succeeded(reply))
            return null;
        return reply.Length == 17 ? reply[1..] : throw new LinkException("读块响应长度错误。");
    }

    public bool DetectGdm()
    {
        SetAutoCrc(false);
        try
        {
            Span<byte> cmd = [0x80, 0x00, 0, 0];
            AppendCrcA(cmd, 2);
            var reply = InCommunicateThru(cmd);
            return reply.Length >= 5 && (reply[0] & 0x3F) == 0;
        }
        finally
        {
            RestoreNormalFraming();
        }
    }

    public bool LockUfuid()
    {
        if (!UnlockGen1a())
            return false;

        SetAutoCrc(false);
        try
        {
            var step1 = InCommunicateThru([0xE1, 0x00, 0xE1, 0xEE]);
            if (!Succeeded(step1))
                return false;

            var step2 = InCommunicateThru([0x85, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x08, 0x18, 0x47]);
            return Succeeded(step2);
        }
        finally
        {
            RestoreNormalFraming();
        }
    }

    public ulong? DetectFm11rf08s(uint uid32)
    {
        foreach (var key in Fm11rf08sBackdoorKeys)
        {
            if (SelectCard() is null)
                return null;
            if (AuthenticateFm11rf08s(0, false, uid32, key, out _))
            {
                RestoreNormalFraming();
                return key;
            }
        }

        return null;
    }

    public bool AuthenticateFm11rf08s(int block, bool keyB, uint uid32, ulong backdoorKey48, out Crypto1State pcs) =>
        AuthenticateCrypto1Core((byte)(keyB ? 0x64 : 0x65), block, uid32, backdoorKey48, out pcs);

    public bool AuthenticateGdm(int block, bool keyB, uint uid32, ulong key48, out Crypto1State pcs) =>
        AuthenticateCrypto1Core((byte)(keyB ? 0x80 : 0x81), block, uid32, key48, out pcs);

    public bool WriteBlockGdm(ref Crypto1State pcs, int block, ReadOnlySpan<byte> data16)
    {
        if (data16.Length != 16)
            throw new ArgumentException("Block data must be 16 bytes.", nameof(data16));

        Span<byte> cmd = [0xA8, (byte)block, 0, 0];
        AppendCrcA(cmd, 2);
        if (!SendEncryptedCommandAndExpectAck(ref pcs, cmd))
            return false;

        Span<byte> dataFrame = stackalloc byte[18];
        data16.CopyTo(dataFrame);
        AppendCrcA(dataFrame, 16);
        return SendEncryptedCommandAndExpectAck(ref pcs, dataFrame);
    }
}
