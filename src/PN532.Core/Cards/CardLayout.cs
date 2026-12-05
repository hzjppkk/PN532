namespace PN532.Core.Cards;

/// <summary>MIFARE Classic geometry: 16-byte blocks, 4 per sector below sector 32 and 16 from there on.</summary>
public sealed record CardLayout
{
    public const int BlockSize = 16;

    // 17 and 18 sectors are vendor extensions used by the original program (docs/findings.md section 3).
    private static readonly int[] SupportedSectorCounts = [5, 16, 17, 18, 32, 40];

    private CardLayout(int sectorCount) => SectorCount = sectorCount;

    public int SectorCount { get; }
    public int BlockCount => FirstBlock(SectorCount);
    public int ByteLength => BlockCount * BlockSize;

    public static IEnumerable<CardLayout> Supported => SupportedSectorCounts.Select(n => new CardLayout(n));

    public static CardLayout? FromByteLength(long length) => Supported.FirstOrDefault(l => l.ByteLength == length);

    /// <summary>Smallest supported layout that contains the sector, or null beyond 4K.</summary>
    public static CardLayout? Containing(int sector) =>
        sector < 0 ? null : Supported.FirstOrDefault(l => sector < l.SectorCount);

    public static int FirstBlock(int sector) => sector <= 32 ? sector * 4 : 128 + (sector - 32) * 16;

    public static int BlocksInSector(int sector) => sector < 32 ? 4 : 16;

    public static int SectorOfBlock(int block) => block < 128 ? block / 4 : 32 + (block - 128) / 16;

    public static int TrailerBlock(int sector) => FirstBlock(sector) + BlocksInSector(sector) - 1;
}
