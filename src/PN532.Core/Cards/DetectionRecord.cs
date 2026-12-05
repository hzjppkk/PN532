using System.Buffers.Binary;

namespace PN532.Core.Cards;

/// <summary>33-byte Chameleon / gen3nt reader authentication trace frame.</summary>
public readonly record struct DetectionRecord(
    byte AuthType,
    byte BlockNumber,
    uint Nt,
    uint NtParity,
    uint NrEnc,
    uint ArEnc,
    uint NrEncParity,
    uint ArEncParity,
    bool IsGdm,
    bool IsReadBlock0,
    bool IsOutSector16,
    bool IsDetectDone,
    bool IsNestedValid)
{
    public const int FrameLength = 33;

    public static bool TryParse(ReadOnlySpan<byte> frame, out DetectionRecord record)
    {
        if (frame.Length < FrameLength)
        {
            record = default;
            return false;
        }

        record = new DetectionRecord(
            AuthType: frame[7],
            BlockNumber: frame[8],
            Nt: BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(9, 4)),
            NtParity: BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(13, 4)),
            NrEnc: BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(17, 4)),
            ArEnc: BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(21, 4)),
            NrEncParity: BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(25, 4)),
            ArEncParity: BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(29, 4)),
            IsGdm: frame[2] != 0,
            IsReadBlock0: frame[3] != 0,
            IsOutSector16: frame[4] != 0,
            IsDetectDone: frame[5] != 0,
            IsNestedValid: frame[6] != 0);
        return true;
    }
}
