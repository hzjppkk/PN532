using System.Buffers.Binary;

namespace PN532.Modules.Chameleon;

/// <summary>Nordic Secure DFU serial/BLE packet framing and SLIP encoding helpers.</summary>
public static class NordicDfuProtocol
{
    public const byte OpCreateObject = 0x01;
    public const byte OpSetPrn = 0x02;
    public const byte OpCalcChecksum = 0x03;
    public const byte OpExecute = 0x04;
    public const byte OpSelectObject = 0x06;
    public const byte OpWriteData = 0x08;
    public const byte OpResponse = 0x60;
    public const byte ResultSuccess = 0x01;

    public const byte ObjectTypeCommand = 0x01;
    public const byte ObjectTypeData = 0x02;

    private const byte SlipEnd = 0xC0;
    private const byte SlipEsc = 0xDB;
    private const byte SlipEscEnd = 0xDC;
    private const byte SlipEscEsc = 0xDD;

    public static byte[] BuildSelect(byte objectType) => [OpSelectObject, objectType];

    public static byte[] BuildCreate(byte objectType, uint size)
    {
        var frame = new byte[6];
        frame[0] = OpCreateObject;
        frame[1] = objectType;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(2, 4), size);
        return frame;
    }

    public static byte[] BuildSetPrn(ushort prn)
    {
        var frame = new byte[3];
        frame[0] = OpSetPrn;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(1, 2), prn);
        return frame;
    }

    public static byte[] BuildCalcChecksum() => [OpCalcChecksum];

    public static byte[] BuildExecute() => [OpExecute];

    public static byte[] BuildWriteChunk(ReadOnlySpan<byte> payload)
    {
        var frame = new byte[1 + payload.Length];
        frame[0] = OpWriteData;
        payload.CopyTo(frame.AsSpan(1));
        return frame;
    }

    public static bool TryParseResponse(ReadOnlySpan<byte> frame, byte expectedOpcode, out byte resultCode, out ReadOnlySpan<byte> payload)
    {
        resultCode = 0;
        payload = default;
        if (frame.Length < 3 || frame[0] != OpResponse || frame[1] != expectedOpcode)
        {
            return false;
        }

        resultCode = frame[2];
        payload = frame[3..];
        return true;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data, uint seed = 0)
    {
        uint crc = ~seed;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }

    public static byte[] EncodeSlip(ReadOnlySpan<byte> packet)
    {
        var output = new List<byte>(packet.Length + 8);
        foreach (byte b in packet)
        {
            switch (b)
            {
                case SlipEnd:
                    output.Add(SlipEsc);
                    output.Add(SlipEscEnd);
                    break;
                case SlipEsc:
                    output.Add(SlipEsc);
                    output.Add(SlipEscEsc);
                    break;
                default:
                    output.Add(b);
                    break;
            }
        }
        output.Add(SlipEnd);
        return [.. output];
    }

    public static async Task TransferObjectAsync(
        byte objectType,
        ReadOnlyMemory<byte> image,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task<byte[]>> exchangeAsync,
        int chunkSize = 256,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(chunkSize, 0);

        byte[] selectResp = await exchangeAsync(BuildSelect(objectType), ct).ConfigureAwait(false);
        if (!TryParseResponse(selectResp, OpSelectObject, out byte selectResult, out ReadOnlySpan<byte> selectPayload) ||
            selectResult != ResultSuccess || selectPayload.Length < 12)
        {
            throw new InvalidOperationException("Nordic DFU select object failed.");
        }

        int maxSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(selectPayload[..4]);
        if (maxSize <= 0)
        {
            maxSize = image.Length;
        }

        int offset = 0;
        uint runningCrc = 0;
        while (offset < image.Length)
        {
            int partLen = Math.Min(maxSize, image.Length - offset);
            ReadOnlyMemory<byte> part = image.Slice(offset, partLen);

            byte[] createResp = await exchangeAsync(BuildCreate(objectType, (uint)partLen), ct).ConfigureAwait(false);
            if (!TryParseResponse(createResp, OpCreateObject, out byte createResult, out _) || createResult != ResultSuccess)
            {
                throw new InvalidOperationException($"Nordic DFU create object failed at offset {offset}.");
            }

            int partOffset = 0;
            while (partOffset < partLen)
            {
                int sliceLen = Math.Min(chunkSize, partLen - partOffset);
                _ = await exchangeAsync(BuildWriteChunk(part.Span.Slice(partOffset, sliceLen)), ct).ConfigureAwait(false);
                partOffset += sliceLen;
            }

            runningCrc = ComputeCrc32(part.Span, runningCrc);
            offset += partLen;

            byte[] crcResp = await exchangeAsync(BuildCalcChecksum(), ct).ConfigureAwait(false);
            if (!TryParseResponse(crcResp, OpCalcChecksum, out byte crcResult, out ReadOnlySpan<byte> crcPayload) ||
                crcResult != ResultSuccess || crcPayload.Length < 8)
            {
                throw new InvalidOperationException("Nordic DFU checksum query failed.");
            }

            uint deviceOffset = BinaryPrimitives.ReadUInt32LittleEndian(crcPayload[..4]);
            uint deviceCrc = BinaryPrimitives.ReadUInt32LittleEndian(crcPayload.Slice(4, 4));
            if (deviceOffset != (uint)offset || deviceCrc != runningCrc)
            {
                throw new InvalidOperationException(
                    $"Nordic DFU checksum mismatch at offset {offset}: expected 0x{runningCrc:X8}, got 0x{deviceCrc:X8} (offset {deviceOffset}).");
            }

            byte[] execResp = await exchangeAsync(BuildExecute(), ct).ConfigureAwait(false);
            if (!TryParseResponse(execResp, OpExecute, out byte execResult, out _) || execResult != ResultSuccess)
            {
                throw new InvalidOperationException($"Nordic DFU execute failed at offset {offset}.");
            }
        }
    }
}
