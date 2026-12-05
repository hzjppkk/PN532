namespace PN532.Core.Cards;

/// <summary>ISO14443A card type and manufacturer identification helpers.</summary>
public static class CardInfo
{
    public static string DescribeCard(IReadOnlyList<byte> uid, byte sak, ushort atqa)
    {
        var profile = CardProfile.IdentifyIso14443A(uid, sak, atqa);
        return $"{profile.TypeName} · {profile.Manufacturer}";
    }

    public static string FormatInspectionReport(
        IReadOnlyList<byte> uid,
        byte sak,
        ushort atqa,
        CardLayout? layout,
        bool isGen1a)
    {
        var uidText = Convert.ToHexString([.. uid]);
        var desc = DescribeCard(uid, sak, atqa);
        var magic = isGen1a ? "Gen1a 后门卡（UID 可免密读写）" : "非 Gen1a 后门卡";
        var cap = layout is not null ? $" · {layout.SectorCount} 扇区" : "";
        return $"UID {uidText} · {desc}{cap} · {magic}";
    }
}
