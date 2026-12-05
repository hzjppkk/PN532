using System.Text;
using PN532.Contracts;
using PN532.Platform.Serial;

namespace PN532.Modules.Chameleon;

/// <summary>Text commands and XMODEM (checksum) transfers of the PCR532 "Chameleon GP" firmware.</summary>
internal sealed class ChameleonLink(ISerialStream stream)
{
    private const byte Soh = 0x01, Eot = 0x04, Ack = 0x06, Nak = 0x15, Can = 0x18, Padding = 0x1A;
    private const int PacketSize = 128, Retries = 10;

    // The original allows 12 s for PCR-prefixed commands and 4 s otherwise.
    private const int CommandTimeout = 4000, VendorTimeout = 12000;

    /// <summary>Token of the operation in progress.</summary>
    public CancellationToken Cancel { get; set; }

    /// <summary>Sends a command and checks the "nnn:TEXT" status line.</summary>
    public void Command(string command)
    {
        Cancel.ThrowIfCancellationRequested();
        stream.DiscardInput();
        stream.Write(Encoding.ASCII.GetBytes(command + "\r\n"));
        var status = ReadLine(Deadline(command));
        if (status.Length < 4 || status[3] != ':' || !int.TryParse(status.AsSpan(0, 3), out var code))
            throw new LinkException($"{command} 的响应无法识别：{status}");
        // 1xx is success; otherwise the device refused and stays usable.
        if (code >= 200)
            throw new DeviceException($"设备拒绝命令 {command}：{status}");
    }

    public string Query(string command)
    {
        Command(command);
        return ReadLine(Deadline(command));
    }

    public string QueryRaw(string command)
    {
        Cancel.ThrowIfCancellationRequested();
        stream.DiscardInput();
        stream.Write(Encoding.ASCII.GetBytes(command.Trim() + "\r\n"));
        var first = ReadLine(Deadline(command));
        if (first.StartsWith("101:", StringComparison.Ordinal))
            return first + Environment.NewLine + ReadLine(Deadline(command));
        return first;
    }

    public void Send(ReadOnlySpan<byte> data, Action<int, int>? progress)
    {
        // The receiver starts the transfer with NAK.
        var deadline = Environment.TickCount64 + VendorTimeout;
        while (stream.ReadByte(deadline, Cancel) != Nak)
        {
        }

        var total = (data.Length + PacketSize - 1) / PacketSize;
        var packet = new byte[PacketSize + 4];
        for (var index = 0; index < total; index++)
        {
            var offset = index * PacketSize;
            packet[0] = Soh;
            packet[1] = (byte)(index + 1);
            packet[2] = (byte)~packet[1];
            packet.AsSpan(3, PacketSize).Fill(Padding);
            data.Slice(offset, Math.Min(PacketSize, data.Length - offset)).CopyTo(packet.AsSpan(3));
            packet[^1] = Checksum(packet.AsSpan(3, PacketSize));
            SendUntilAcknowledged(packet);
            progress?.Invoke(index + 1, total);
        }

        SendUntilAcknowledged([Eot]);
    }

    /// <summary>Returns whole packets, padding included; the caller truncates to the known size.</summary>
    public byte[] Receive(int expectedLength, Action<int, int>? progress) =>
        ReceiveCore(expectedLength, progress);

    /// <summary>Receives variable-length XMODEM payload until EOT (capped at 64 KiB).</summary>
    public byte[] ReceiveVariable(Action<int>? progress) =>
        ReceiveCore(null, progress is null ? null : (done, _) => progress(done));

    private byte[] ReceiveCore(int? expectedLength, Action<int, int>? progress)
    {
        const int maxVariableBytes = 65536;
        var total = expectedLength is { } len ? (len + PacketSize - 1) / PacketSize : 0;
        var maxBytes = expectedLength is not null ? total * PacketSize : maxVariableBytes;
        var received = new MemoryStream();
        var sequence = (byte)1;
        var errors = 0;
        stream.Write([Nak]);
        while (true)
        {
            var head = stream.ReadByte(Environment.TickCount64 + CommandTimeout, Cancel);
            if (head == Eot)
            {
                stream.Write([Ack]);
                break;
            }

            if (head != Soh)
                throw new LinkException(head == Can ? "设备取消了传输。" : "XMODEM 包头错误。");

            // Sequence, its complement, data, checksum.
            var deadline = Environment.TickCount64 + CommandTimeout;
            var packet = new byte[PacketSize + 3];
            for (var i = 0; i < packet.Length; i++)
                packet[i] = stream.ReadByte(deadline, Cancel);

            var data = packet.AsSpan(2, PacketSize);
            if (packet[1] != (byte)~packet[0] || Checksum(data) != packet[^1])
            {
                if (++errors > Retries)
                    throw new LinkException("XMODEM 校验错误次数过多。");
                stream.Write([Nak]);
                continue;
            }

            if (packet[0] == sequence)
            {
                if (received.Length >= maxBytes)
                    throw new LinkException("设备发送的数据超过卡槽容量。");
                received.Write(data);
                sequence++;
                progress?.Invoke((int)(received.Length / PacketSize), total);
            }
            else if (packet[0] != (byte)(sequence - 1))
            {
                // Anything but a repeat of the previous packet means blocks were lost.
                throw new LinkException("XMODEM 包序号错误。");
            }

            stream.Write([Ack]);
        }

        return expectedLength is { } expected && received.Length < expected
            ? throw new LinkException($"只收到 {received.Length} 字节，应为 {expected}。")
            : received.ToArray();
    }

    private void SendUntilAcknowledged(ReadOnlySpan<byte> packet)
    {
        for (var attempt = 0; attempt < Retries; attempt++)
        {
            stream.Write(packet);
            var reply = stream.ReadByte(Environment.TickCount64 + CommandTimeout, Cancel);
            if (reply == Ack)
                return;
            if (reply == Can)
                throw new LinkException("设备取消了传输。");
        }

        throw new LinkException("XMODEM 重传次数过多。");
    }

    private static byte Checksum(ReadOnlySpan<byte> data)
    {
        var sum = (byte)0;
        foreach (var b in data)
            sum += b;
        return sum;
    }

    private static long Deadline(string command) =>
        Environment.TickCount64 + (command.StartsWith("PCR", StringComparison.Ordinal) ? VendorTimeout : CommandTimeout);

    private string ReadLine(long deadline)
    {
        var line = new StringBuilder();
        while (true)
        {
            var next = (char)stream.ReadByte(deadline, Cancel);
            if (next == '\n' && line.Length > 0)
                return line.ToString();
            if (next is not ('\r' or '\n'))
                line.Append(next);
            if (line.Length > 512)
                throw new LinkException("响应行过长。");
        }
    }
}
