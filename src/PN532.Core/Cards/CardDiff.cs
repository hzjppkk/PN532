namespace PN532.Core.Cards;

public sealed record BlockDiff(int Sector, int Block, byte?[] Left, byte?[] Right);

/// <summary>Compares two card images block-by-block across their common block range.</summary>
public static class CardDiff
{
    public static IReadOnlyList<BlockDiff> Compare(CardImage left, CardImage right)
    {
        var commonBlocks = Math.Min(left.Layout.BlockCount, right.Layout.BlockCount);
        var diffs = new List<BlockDiff>();
        for (var block = 0; block < commonBlocks; block++)
        {
            var a = left.GetBlock(block);
            var b = right.GetBlock(block);
            if (!a.AsSpan().SequenceEqual(b))
                diffs.Add(new BlockDiff(CardLayout.SectorOfBlock(block), block, a, b));
        }

        return diffs;
    }
}
