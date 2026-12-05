namespace PN532.Core.Cards;

public enum CardFamily
{
    Unknown,
    MifareClassic,
    NtagUltralight,
    Iso14443B,
    Iso14443Cpu,
    LowFrequency125k,
}

public enum MagicCardKind
{
    None,
    Gen1aUid,
    Gen2Cuid,
    Fuid,
    Ufuid,
    Gdm,
    Fm11rf08sBackdoor,
}

/// <summary>Structured card classification combining protocol family, layout, manufacturer, and magic capability.</summary>
public sealed record CardProfile(
    CardFamily Family,
    string TypeName,
    string Manufacturer,
    CardLayout? Layout,
    MagicCardKind MagicKind = MagicCardKind.None,
    bool SupportsCrypto1 = false)
{
    public static CardProfile IdentifyIso14443A(
        IReadOnlyList<byte> uid,
        byte sak,
        ushort atqa,
        MagicCardKind magicKind = MagicCardKind.None)
    {
        var (family, typeName, layout, crypto1) = sak switch
        {
            0x09 => (CardFamily.MifareClassic, "MIFARE Mini (320B / 5 扇区)", CardLayout.Containing(4), true),
            0x08 => (CardFamily.MifareClassic, "MIFARE Classic 1K (1024B / 16 扇区)", CardLayout.Containing(15), true),
            0x88 => (CardFamily.MifareClassic, "Infineon MIFARE Classic 1K", CardLayout.Containing(15), true),
            0x18 => (CardFamily.MifareClassic, "MIFARE Classic 4K (4096B / 40 扇区)", CardLayout.Containing(39), true),
            0x00 when atqa == 0x0044 => (CardFamily.NtagUltralight, "MIFARE Ultralight / NTAG21x", (CardLayout?)null, false),
            0x00 => (CardFamily.NtagUltralight, "Type 2 Tag / Ultralight", (CardLayout?)null, false),
            0x10 or 0x11 => (CardFamily.MifareClassic, "MIFARE Plus (SL2)", (CardLayout?)null, true),
            0x20 when atqa == 0x0344 => (CardFamily.Iso14443Cpu, "MIFARE DESFire / Plus EV1", (CardLayout?)null, false),
            0x20 => (CardFamily.Iso14443Cpu, "ISO14443-4 (CPU / 模拟卡)", (CardLayout?)null, false),
            0x28 => (CardFamily.Iso14443Cpu, "JCOP / SmartMX", (CardLayout?)null, false),
            _ => (CardFamily.Unknown, $"未知卡型 (SAK {sak:X2}, ATQA {atqa:X4})", (CardLayout?)null, false),
        };

        var manufacturer = uid.Count > 0 ? DescribeManufacturer(uid[0], uid.Count) : "未知厂商";
        return new CardProfile(family, typeName, manufacturer, layout, magicKind, crypto1);
    }

    private static string DescribeManufacturer(byte uid0, int uidLength)
    {
        if (uidLength == 4 && uid0 == 0x08)
            return "随机 UID";
        return uid0 switch
        {
            0x02 => "STMicroelectronics",
            0x04 => "NXP Semiconductors",
            0x05 => "Infineon Technologies",
            0x07 => "Texas Instruments",
            0x08 => "Fujitsu / 随机 UID",
            0x16 => "EM Microelectronic",
            0x1D => "Fudan Microelectronics (复旦微)",
            _ => $"厂商代码 0x{uid0:X2}",
        };
    }
}
