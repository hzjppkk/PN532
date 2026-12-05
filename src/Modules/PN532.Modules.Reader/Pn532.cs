using PN532.Platform.Serial;

namespace PN532.Modules.Reader;

/// <summary>PN532 host protocol over HSU (NXP UM0701-02), transport and framing core.</summary>
internal sealed partial class Pn532(ISerialStream stream)
{
    private const byte HostToDevice = 0xD4;
    private const byte DeviceToHost = 0xD5;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    /// <summary>Wakes the chip and configures it.</summary>
    /// <param name="leaveEmulation">
    /// First sends "SETTING=9", as the original program does for units with an emulation role.
    /// </param>
    public string Initialize(bool leaveEmulation, CancellationToken cancel)
    {
        if (leaveEmulation)
        {
            stream.Write("SETTING=9\r\n"u8);
            cancel.WaitHandle.WaitOne(300);
        }

        cancel.ThrowIfCancellationRequested();

        // HSU wake-up preamble, then SAMConfiguration (normal mode).
        stream.DiscardInput();
        stream.Write([0x55, 0x55, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        Command([0x14, 0x01]);

        var version = Command([0x02]);
        if (version.Length < 4)
            throw new LinkException("固件版本响应过短。");

        // RFConfiguration MaxRetries: bounded passive activation so an empty field answers instead of blocking.
        Command([0x32, 0x05, 0xFF, 0x01, 0x02]);
        return $"PN5{version[0]:X2} 固件 {version[1]}.{version[2]}";
    }

    public void SetSerialBaudRate(int baudRate)
    {
        byte brCode = baudRate switch
        {
            115200 => 0x04,
            230400 => 0x05,
            460800 => 0x06,
            921600 => 0x07,
            _ => throw new ArgumentOutOfRangeException(nameof(baudRate), $"不支持的波特率：{baudRate}"),
        };
        Command([0x10, brCode]);
        // UM0701-02 §7.2.7: PN532 waits for host ACK at the old baud rate before switching.
        stream.Write([0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00]);
    }

    public void Ping() => _ = Command([0x02]);

    public void SetRfField(bool enabled) => _ = Command([0x32, 0x01, (byte)(enabled ? 0x01 : 0x00)]);

    public void PowerDown() => _ = Command([0x16, 0xFF, 0x00]);

    public void SetLowPowerMode()
    {
        SetRfField(false);
        PowerDown();
    }

    public byte ReadRegister(ushort address)
    {
        var reply = Command([0x06, (byte)(address >> 8), (byte)address]);
        return reply.Length >= 1 ? reply[0] : throw new LinkException("读寄存器响应过短。");
    }

    public void WriteRegisters(ReadOnlySpan<(ushort Address, byte Value)> registers)
    {
        var command = new byte[1 + registers.Length * 3];
        command[0] = 0x08;
        for (var i = 0; i < registers.Length; i++)
        {
            command[1 + i * 3] = (byte)(registers[i].Address >> 8);
            command[2 + i * 3] = (byte)registers[i].Address;
            command[3 + i * 3] = registers[i].Value;
        }

        _ = Command(command);
    }

    public void SetAutoCrc(bool enable)
    {
        var val = (byte)(enable ? 0x80 : 0x00);
        WriteRegisters([(0x6302, val), (0x6303, val)]);
    }

    public void SetAutoParity(bool enable) =>
        WriteRegisters([(0x630D, (byte)(enable ? 0x00 : 0x10))]);

    public void RestoreNormalFraming() =>
        WriteRegisters([(0x633D, 0x00), (0x630D, 0x00), (0x6302, 0x80), (0x6303, 0x80)]);

    /// <summary>ISO14443A CRC_A (init 0x6363) appended little-endian at buffer[dataLength..dataLength+2].</summary>
    public static void AppendCrcA(Span<byte> buffer, int dataLength)
    {
        uint crc = 0x6363;
        for (var i = 0; i < dataLength; i++)
        {
            var bt = buffer[i] ^ (byte)(crc & 0xFF);
            bt ^= (byte)(bt << 4);
            crc = (crc >> 8) ^ ((uint)bt << 8) ^ ((uint)bt << 3) ^ ((uint)bt >> 4);
        }

        buffer[dataLength] = (byte)(crc & 0xFF);
        buffer[dataLength + 1] = (byte)((crc >> 8) & 0xFF);
    }

    /// <summary>Packs data bytes + per-byte parity bits into a PN532 raw bit frame (libnfc pn53x_wrap_frame).</summary>
    public static int WrapFrame(ReadOnlySpan<byte> tx, int txBits, ReadOnlySpan<byte> txParity, Span<byte> frame)
    {
        if (txBits <= 0)
            return 0;
        if (txBits < 9)
        {
            frame[0] = tx[0];
            return txBits;
        }

        var frameBits = txBits + (txBits / 8);
        var bitsLeft = txBits;
        var dataPos = 0;
        var framePos = 0;

        while (true)
        {
            byte btFrame = 0;
            for (var bitPos = 0; bitPos < 8; bitPos++)
            {
                var btData = Mirror(tx[dataPos]);
                btFrame |= (byte)(btData >> bitPos);
                frame[framePos] = Mirror(btFrame);
                btFrame = (byte)(btData << (8 - bitPos));
                btFrame |= (byte)((txParity[dataPos] & 0x01) << (7 - bitPos));
                framePos++;
                frame[framePos] = Mirror(btFrame);
                dataPos++;
                if (bitsLeft < 9)
                    return frameBits;
                bitsLeft -= 8;
            }

            framePos++;
        }
    }

    /// <summary>Unpacks a PN532 raw bit frame into data bytes + per-byte parity bits (libnfc pn53x_unwrap_frame).</summary>
    public static int UnwrapFrame(ReadOnlySpan<byte> frame, int frameBits, Span<byte> rx, Span<byte> rxParity)
    {
        if (frameBits <= 0)
            return 0;
        if (frameBits < 9)
        {
            rx[0] = frame[0];
            return frameBits;
        }

        var rxBits = frameBits - (frameBits / 9);
        var bitsLeft = frameBits;
        var dataPos = 0;
        var frameOffset = 0;

        while (true)
        {
            for (var bitPos = 0; bitPos < 8; bitPos++)
            {
                var btFrame = Mirror(frame[frameOffset + dataPos]);
                var btData = (byte)(btFrame << bitPos);
                btFrame = Mirror(frame[frameOffset + dataPos + 1]);
                btData |= (byte)(btFrame >> (8 - bitPos));
                rx[dataPos] = Mirror(btData);
                if (!rxParity.IsEmpty)
                    rxParity[dataPos] = (byte)((btFrame >> (7 - bitPos)) & 0x01);
                dataPos++;
                if (bitsLeft <= 9)
                    return rxBits;
                bitsLeft -= 9;
            }

            frameOffset++;
        }
    }

    public int TransceiveRawBits(ReadOnlySpan<byte> tx, int txBits, ReadOnlySpan<byte> txParity,
        Span<byte> rx, Span<byte> rxParity)
    {
        Span<byte> frame = stackalloc byte[64];
        var frameBits = WrapFrame(tx, txBits, txParity, frame);
        var txLastBits = (byte)(frameBits % 8);
        var frameBytes = (frameBits / 8) + (txLastBits == 0 ? 0 : 1);

        WriteRegisters([(0x633D, txLastBits)]);
        var reply = InCommunicateThru(frame[..frameBytes]);
        if (!Succeeded(reply))
            return -1;

        var rxLastBits = (byte)(ReadRegister(0x633C) & 0x07);
        var payloadBytes = reply.Length - 1;
        if (payloadBytes <= 0)
            return 0;

        var rxFrameBits = ((payloadBytes - (rxLastBits == 0 ? 0 : 1)) * 8) + rxLastBits;
        return UnwrapFrame(reply.AsSpan(1), rxFrameBits, rx, rxParity);
    }

    private static byte Mirror(byte b)
    {
        b = (byte)(((b & 0xF0) >> 4) | ((b & 0x0F) << 4));
        b = (byte)(((b & 0xCC) >> 2) | ((b & 0x33) << 2));
        b = (byte)(((b & 0xAA) >> 1) | ((b & 0x55) << 1));
        return b;
    }

    /// <summary>Raw RF exchange via InCommunicateThru (0x42); first byte of reply is the PN532 status.</summary>
    public byte[] InCommunicateThru(ReadOnlySpan<byte> data)
    {
        byte[] command = [0x42, .. data];
        return Command(command);
    }

    private static bool Succeeded(byte[] reply) =>
        reply.Length > 0 ? (reply[0] & 0x3F) == 0 : throw new LinkException("缺少状态字节。");

    /// <summary>Sends a command and returns the response data after the response code.</summary>
    private byte[] Command(ReadOnlySpan<byte> command)
    {
        stream.DiscardInput();
        stream.Write(BuildFrame(command));
        var deadline = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;

        if (ReadFrame(deadline) is not null)
            throw new LinkException("设备未返回 ACK。");
        var body = ReadFrame(deadline) ?? throw new LinkException("设备返回了重复的 ACK。");
        if (body.Length < 2 || body[0] != DeviceToHost || body[1] != command[0] + 1)
            throw new LinkException("设备响应与命令不符。");
        return body[2..];
    }

    private static byte[] BuildFrame(ReadOnlySpan<byte> command)
    {
        var length = command.Length + 1;
        var sum = HostToDevice;
        foreach (var b in command)
            sum += b;
        return [0x00, 0x00, 0xFF, (byte)length, (byte)-length, HostToDevice, .. command, (byte)-sum, 0x00];
    }

    /// <summary>Returns the frame body (TFI onwards), or null for an ACK frame.</summary>
    private byte[]? ReadFrame(long deadline)
    {
        // Skip preamble and noise up to the start code 00 FF.
        var previous = (byte)0xFF;
        while (true)
        {
            var next = stream.ReadByte(deadline);
            if (previous == 0x00 && next == 0xFF)
                break;
            previous = next;
        }

        var length = stream.ReadByte(deadline);
        var check = stream.ReadByte(deadline);
        // The postamble of an ACK is left in the buffer; the next start-code search skips it.
        if (length == 0x00 && check == 0xFF)
            return null;
        if ((byte)(length + check) != 0 || length == 0)
            throw new LinkException("帧长度校验失败。");

        var body = new byte[length];
        var sum = (byte)0;
        for (var i = 0; i < length; i++)
            sum += body[i] = stream.ReadByte(deadline);
        sum += stream.ReadByte(deadline);
        return sum == 0 ? body : throw new LinkException("帧数据校验失败。");
    }
}
