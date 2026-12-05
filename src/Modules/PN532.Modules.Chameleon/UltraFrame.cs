using System.Buffers.Binary;

namespace PN532.Modules.Chameleon;

/// <summary>ChameleonUltra binary frame codec (SOF 0x11 0xEF, LRC2 header check, LRC3 body check).</summary>
internal static class UltraFrame
{
    public const byte Sof0 = 0x11;
    public const byte Sof1 = 0xEF;

    public const ushort CmdGetAppVersion = 1000;
    public const ushort CmdSetActiveSlot = 1003;
    public const ushort CmdMf1SetActiveSlotTagType = 1004;
    public const ushort CmdSetSlotDefaultData = 1005;
    public const ushort CmdSetSlotEnable = 1006;
    public const ushort CmdSetSlotNickName = 1007;
    public const ushort CmdGetSlotNickName = 1008;
    public const ushort CmdMf1SlotTagSave = 1009;
    public const ushort CmdDeviceEnterBootloader = 1010;
    public const ushort CmdGetDeviceChipId = 1011;
    public const ushort CmdGetDeviceAddress = 1012;
    public const ushort CmdDeviceSaveSettings = 1013;
    public const ushort CmdDeviceResetSettings = 1014;
    public const ushort CmdSetAnimation = 1015;
    public const ushort CmdGetAnimation = 1016;
    public const ushort CmdGetActiveSlot = 1018;
    public const ushort CmdGetSlotInformation = 1019;
    public const ushort CmdWipeFds = 1020;
    public const ushort CmdDeleteSlotNickName = 1021;
    public const ushort CmdGetEnableSlots = 1023;
    public const ushort CmdGetBatInfo = 1025;
    public const ushort CmdGetButtonPressConfig = 1026;
    public const ushort CmdSetButtonPressConfig = 1027;
    public const ushort CmdGetButtonLongPressConfig = 1028;
    public const ushort CmdSetButtonLongPressConfig = 1029;
    public const ushort CmdGetDeviceSettings = 1034;
    public const ushort CmdSetActiveGroup = 1038;
    public const ushort CmdGetActiveGroup = 1039;
    public const ushort CmdMf1WriteEmuBlockData = 4000;
    public const ushort CmdMf1ReadEmuBlockData = 4008;
    public const ushort CmdLfSetEmuId = 5000;
    public const ushort CmdLfGetEmuId = 5001;
    public const ushort CmdEm410xSetEmuFreq = 5002;
    public const ushort CmdEm410xGetEmuFreq = 5003;

    public static byte ComputeLrc(ReadOnlySpan<byte> data)
    {
        var sum = 0;
        foreach (var b in data)
            sum += b;
        return (byte)((~sum + 1) & 0xFF);
    }

    public static byte[] Encode(ushort command, ushort status = 0, ReadOnlySpan<byte> payload = default)
    {
        var frame = new byte[10 + payload.Length];
        frame[0] = Sof0;
        frame[1] = Sof1;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), command);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), status);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(6, 2), (ushort)payload.Length);
        frame[8] = ComputeLrc(frame.AsSpan(2, 6));
        payload.CopyTo(frame.AsSpan(9));
        frame[^1] = ComputeLrc(frame.AsSpan(0, frame.Length - 1));
        return frame;
    }

    public static bool TryDecode(ReadOnlySpan<byte> frame, out ushort command, out ushort status, out byte[] payload)
    {
        command = 0;
        status = 0;
        payload = [];
        if (frame.Length < 10 || frame[0] != Sof0 || frame[1] != Sof1)
            return false;

        if (ComputeLrc(frame.Slice(2, 6)) != frame[8])
            return false;

        var length = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(6, 2));
        if (frame.Length != 10 + length)
            return false;

        if (ComputeLrc(frame[..^1]) != frame[^1])
            return false;

        command = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(2, 2));
        status = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(4, 2));
        payload = frame.Slice(9, length).ToArray();
        return true;
    }
}
