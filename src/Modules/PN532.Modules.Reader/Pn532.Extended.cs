using PN532.Platform.Serial;

namespace PN532.Modules.Reader;

internal sealed partial class Pn532
{
    public byte[]? ReadNtagPages(byte startPage) => ReadBlock(startPage);

    public bool WriteNtagPage(byte page, ReadOnlySpan<byte> page4)
    {
        if (page4.Length != 4)
            throw new ArgumentException("NTAG page write must be 4 bytes.", nameof(page4));
        byte[] command = [0x40, 0x01, 0xA2, page, page4[0], page4[1], page4[2], page4[3]];
        return Succeeded(Command(command));
    }

    public bool AuthenticateNtag(ReadOnlySpan<byte> password4)
    {
        if (password4.Length != 4)
            throw new ArgumentException("NTAG password must be 4 bytes.", nameof(password4));
        byte[] command = [0x40, 0x01, 0x1B, password4[0], password4[1], password4[2], password4[3]];
        return Succeeded(Command(command));
    }

    public byte[]? GetNtagVersion()
    {
        var reply = InCommunicateThru([0x60]);
        return Succeeded(reply) && reply.Length >= 9 ? reply[1..9] : null;
    }

    public byte[]? ReadNtagSignature()
    {
        var reply = InCommunicateThru([0x3C, 0x00]);
        return Succeeded(reply) && reply.Length >= 33 ? reply[1..33] : null;
    }

    public bool ConfigureNtagPassword(ReadOnlySpan<byte> password4, ReadOnlySpan<byte> pack2, byte auth0, bool readProtect)
    {
        if (password4.Length != 4 || pack2.Length != 2)
            return false;
        var version = GetNtagVersion();
        // NTAG213: storage byte 0x0F -> cfg0 page 0x29; NTAG215: 0x11 -> 0x83; NTAG216: 0x13 -> 0xE3.
        byte cfg0 = version is { Length: >= 7 } ? version[6] switch
        {
            0x0F => (byte)0x29,
            0x11 => (byte)0x83,
            0x13 => (byte)0xE3,
            _ => (byte)0x29,
        } : (byte)0x29;

        byte cfg1 = (byte)(cfg0 + 1);
        byte pwdPage = (byte)(cfg0 + 2);
        byte packPage = (byte)(cfg0 + 3);

        var curCfg0 = ReadNtagPages(cfg0);
        var curCfg1 = ReadNtagPages(cfg1);
        if (curCfg0 is null || curCfg1 is null || curCfg0.Length < 4 || curCfg1.Length < 4)
            return false;

        byte[] newCfg0 = [curCfg0[0], curCfg0[1], curCfg0[2], auth0];
        byte[] newCfg1 = [(byte)(readProtect ? (curCfg1[0] | 0x80) : (curCfg1[0] & 0x7F)), curCfg1[1], curCfg1[2], curCfg1[3]];

        return WriteNtagPage(pwdPage, password4)
            && WriteNtagPage(packPage, [pack2[0], pack2[1], 0x00, 0x00])
            && WriteNtagPage(cfg1, newCfg1)
            && WriteNtagPage(cfg0, newCfg0);
    }

    public byte[]? SelectIso14443B()
    {
        var reply = Command([0x4A, 0x01, 0x03, 0x00]);
        if (reply.Length < 1 || reply[0] == 0)
            return null;
        if (reply.Length < 7)
            throw new LinkException("ISO14443B 寻卡响应过短。");
        return reply[3..7];
    }

    public byte[]? ReadIso14443BPhysicalId()
    {
        var reply = Command([0x40, 0x01, 0x00, 0x36, 0x00, 0x00, 0x08]);
        if (!Succeeded(reply) || reply.Length < 9)
            return null;
        return reply[1..9];
    }

    public byte[]? ReadLowFrequencyId()
    {
        var reply = Command([0xAC, 0x00, 0x00, 0x00, 0x00]);
        return reply.Length >= 4 && reply.Any(b => b != 0) ? reply : null;
    }

    public bool WriteLowFrequencyId(ReadOnlySpan<byte> id4, byte mode = 0)
    {
        if (id4.Length != 4)
            throw new ArgumentException("125K ID must be 4 bytes.", nameof(id4));
        var reply = Command([0xB2, id4[0], id4[1], id4[2], id4[3], mode]);
        return reply.Length > 0;
    }

    public byte[]? ReadLowFrequencyHid()
    {
        var reply = Command([0xAD, 0x00, 0x00, 0x00, 0x00]);
        return reply.Length >= 2 && reply[0] >= 26 ? reply : null;
    }

    public bool WriteLowFrequencyHid(ReadOnlySpan<byte> payload)
    {
        byte[] cmd = [0xAB, 0x00, .. payload];
        var reply = Command(cmd);
        return reply.Length > 0;
    }

    public bool SupportsMcuFastCheck()
    {
        try
        {
            var reply = Command([0xA5, 0x5A, 0xA5, 0x11]);
            return reply is [0x5A, 0xA5, 0x5A, 0xA5, 0x5A, 0xA5, 0x11 or 0x22 or 0x33, 0x11, ..];
        }
        catch (LinkException)
        {
            // Standard PN532 rejects proprietary MCU handshake with syntax error 0x7F.
            return false;
        }
    }

    public byte[] McuLoadKeys(byte batchIndex, IReadOnlyList<byte[]> keys)
    {
        var buf = new byte[244];
        buf[0] = 0xC0;
        buf[1] = batchIndex;
        var offset = 2;
        foreach (var key in keys)
        {
            if (key.Length != 6 || offset + 6 > 242)
                break;
            key.CopyTo(buf.AsSpan(offset));
            offset += 6;
        }

        AppendCrcA(buf, 242);
        return Command(buf);
    }

    public byte[] McuFastCheckKeys(ReadOnlySpan<byte> uid4, byte block, ushort keyCount, ReadOnlySpan<byte> flags)
    {
        var buf = new byte[1 + uid4.Length + 3 + flags.Length + 2];
        buf[0] = 0xC1;
        uid4.CopyTo(buf.AsSpan(1));
        var pos = 1 + uid4.Length;
        buf[pos++] = block;
        buf[pos++] = (byte)(keyCount >> 8);
        buf[pos++] = (byte)(keyCount & 0xFF);
        flags.CopyTo(buf.AsSpan(pos));
        pos += flags.Length;
        AppendCrcA(buf, pos);
        return Command(buf);
    }

    /// <summary>PN532 TgInitAsTarget (0x8C) for passive ISO14443-A 106kbps card emulation.</summary>
    public byte[]? InitAsTarget(ReadOnlySpan<byte> atqa2, ReadOnlySpan<byte> uid3, byte sak)
    {
        if (atqa2.Length != 2 || uid3.Length != 3)
            throw new ArgumentException("ATQA must be 2 bytes and UID suffix must be 3 bytes.");

        byte[] cmd =
        [
            0x8C,
            0x05,                   // Mode: PICC only + Passive only
            atqa2[0], atqa2[1],     // SENS_RES
            uid3[0], uid3[1], uid3[2], // NFCID1t
            sak,                    // SEL_RES
            // FeliCa 18 bytes (zeroed for ISO14443-A)
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            // NFCID3t 10 bytes (zeroed)
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0x00,                   // General bytes length
            0x00,                   // Historical bytes length
        ];
        var reply = Command(cmd);
        return reply.Length >= 1 ? reply : null;
    }

    public byte[]? GetTargetData()
    {
        var reply = Command([0x86]);
        return Succeeded(reply) ? reply[1..] : null;
    }

    public bool SetTargetData(ReadOnlySpan<byte> data)
    {
        byte[] cmd = [0x8E, .. data];
        var reply = Command(cmd);
        return Succeeded(reply);
    }
}
