using PN532.Contracts;
using PN532.Core.Cards;

namespace PN532.Modules.Reader;

/// <summary>Known-key MIFARE Classic read. Only bytes the card returned or a key proved are marked known.</summary>
internal sealed class CardReader(Pn532 chip, CardTarget card, IReadOnlyList<byte[]> keys, CancellationToken cancel)
{
    private sealed class CardLostException(string message) : Exception(message);

    private readonly List<byte[]> _order = [.. keys];

    // False after any refusal: the card is halted until selected again.
    private bool _selected = true;

    public CardReadResult Read(CardLayout layout, IProgress<DeviceProgress>? progress) =>
        ReadCore(CardImage.Unknown(layout), Enumerable.Range(0, layout.SectorCount).ToArray(), progress);

    public CardReadResult ReadSectors(CardImage existing, IReadOnlyList<int> sectors, IProgress<DeviceProgress>? progress) =>
        ReadCore(existing, sectors, progress);

    private CardReadResult ReadCore(CardImage seed, IReadOnlyList<int> sectors, IProgress<DeviceProgress>? progress)
    {
        var image = seed;
        string? problem = null;
        for (var idx = 0; idx < sectors.Count && problem is null; idx++)
        {
            var sector = sectors[idx];
            progress?.Report(new(idx, sectors.Count, $"读取扇区 {sector}"));
            var blocks = new byte[]?[CardLayout.BlocksInSector(sector)];
            byte[]? keyA = null, keyB = null;
            try
            {
                keyA = Pass(sector, false, blocks);

                // Key B is still needed for unread blocks, or when the trailer does not reveal it.
                if (blocks.Any(b => b is null) || !KeyBReadable(blocks[^1]))
                    keyB = Pass(sector, true, blocks);
            }
            catch (CardLostException ex)
            {
                problem = ex.Message;
            }

            image = Store(image, sector, blocks, keyA, keyB);
        }

        var incomplete = Enumerable.Range(0, image.Layout.SectorCount).Where(s => !SectorKnown(image, s)).ToList();
        var state = incomplete.Count == 0
            ? CardEncryptionState.Complete
            : incomplete.Count == image.Layout.SectorCount
                ? CardEncryptionState.FullyEncrypted
                : CardEncryptionState.HalfEncrypted;
        return new CardReadResult(card, image, incomplete, problem, state);
    }

    public static CardReadResult ReadGen1a(
        Pn532 chip,
        CardTarget card,
        CardLayout layout,
        bool alreadyUnlocked,
        IProgress<DeviceProgress>? progress,
        CancellationToken cancel)
    {
        if (!alreadyUnlocked && !chip.UnlockGen1a())
            throw new DeviceException("卡片不支持 Gen1a 后门解锁。");

        var image = CardImage.Unknown(layout);
        string? problem = null;
        for (var block = 0; block < layout.BlockCount; block++)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report(new(block, layout.BlockCount, $"Gen1a 后门读取块 {block}"));
            var raw = chip.ReadBlockGen1a(block);
            if (raw is null)
            {
                problem = $"读取块 {block} 失败。";
                break;
            }

            var nullable = new byte?[CardLayout.BlockSize];
            for (var i = 0; i < CardLayout.BlockSize; i++)
                nullable[i] = raw[i];
            image = image.WithBlock(block, nullable);
        }

        var incomplete = Enumerable.Range(0, layout.SectorCount).Where(s => !SectorKnown(image, s)).ToList();
        var state = incomplete.Count == 0 ? CardEncryptionState.Gen1aBackdoor : CardEncryptionState.HalfEncrypted;
        return new CardReadResult(card, image, incomplete, problem, state);
    }

    public static CardReadResult ReadFm11rf08sBackdoor(
        Pn532 chip,
        CardTarget card,
        CardLayout layout,
        ulong backdoorKey48,
        IProgress<DeviceProgress>? progress,
        CancellationToken cancel)
    {
        var uidBytes = card.Uid;
        var uid32 = ((uint)uidBytes[^4] << 24) | ((uint)uidBytes[^3] << 16) | ((uint)uidBytes[^2] << 8) | uidBytes[^1];
        var image = CardImage.Unknown(layout);
        string? problem = null;

        try
        {
            for (var sector = 0; sector < layout.SectorCount && problem is null; sector++)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report(new(sector, layout.SectorCount, $"FM11RF08S 后门读取扇区 {sector}"));
                if (chip.SelectCard() is null)
                {
                    problem = "卡片已移开，读取中止。";
                    break;
                }

                var first = CardLayout.FirstBlock(sector);
                if (!chip.AuthenticateFm11rf08s(first, false, uid32, backdoorKey48, out var pcs))
                {
                    problem = $"扇区 {sector} FM11RF08S 后门认证失败。";
                    break;
                }

                var count = CardLayout.BlocksInSector(sector);
                for (var i = 0; i < count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    var raw = chip.ReadBlockCrypto1(ref pcs, first + i);
                    if (raw is null)
                    {
                        problem = $"读取块 {first + i} 失败。";
                        break;
                    }

                    var nullable = new byte?[CardLayout.BlockSize];
                    for (var b = 0; b < CardLayout.BlockSize; b++)
                        nullable[b] = raw[b];
                    image = image.WithBlock(first + i, nullable);
                }
            }
        }
        finally
        {
            chip.RestoreNormalFraming();
        }

        var incomplete = Enumerable.Range(0, layout.SectorCount).Where(s => !SectorKnown(image, s)).ToList();
        var state = incomplete.Count == 0 ? CardEncryptionState.Complete : CardEncryptionState.HalfEncrypted;
        return new CardReadResult(card, image, incomplete, problem, state);
    }

    /// <summary>Authenticates with one key type and reads the missing blocks; returns the key that authenticated.</summary>
    private byte[]? Pass(int sector, bool useKeyB, byte[]?[] blocks)
    {
        var first = CardLayout.FirstBlock(sector);
        var key = _order.Count >= 16
            ? TryMcuFastFindKey(first, useKeyB, _order) ?? _order.FirstOrDefault(candidate => Authenticate(first, useKeyB, candidate))
            : _order.FirstOrDefault(candidate => Authenticate(first, useKeyB, candidate));
        if (key is null)
            return null;

        // Keys are usually shared between sectors, so try the last good one first.
        _order.Remove(key);
        _order.Insert(0, key);

        for (var i = 0; i < blocks.Length; i++)
        {
            if (blocks[i] is not null || (!_selected && !Authenticate(first, useKeyB, key)))
                continue;
            cancel.ThrowIfCancellationRequested();
            blocks[i] = chip.ReadBlock(first + i);
            _selected = blocks[i] is not null;
        }

        return key;
    }

    private bool Authenticate(int block, bool keyB, byte[] key)
    {
        cancel.ThrowIfCancellationRequested();
        if (!_selected)
        {
            var again = chip.SelectCard() ?? throw new CardLostException("卡片已移开，读取中止。");
            if (!again.Uid.SequenceEqual(card.Uid))
                throw new CardLostException("检测到另一张卡片，读取中止。");
        }

        return _selected = chip.Authenticate(block, keyB, key, card);
    }

    // Trailer access conditions 000, 010 and 001 expose key B as data.
    internal static bool KeyBReadable(byte[]? trailer)
    {
        if (trailer is null || !CardChecks.AccessBitsValid(trailer[6], trailer[7], trailer[8]))
            return false;
        var condition = ((trailer[7] >> 7) << 2) | (((trailer[8] >> 3) & 1) << 1) | (trailer[8] >> 7);
        return condition is 0b000 or 0b010 or 0b001;
    }

    private static CardImage Store(CardImage image, int sector, byte[]?[] blocks, byte[]? keyA, byte[]? keyB)
    {
        for (var i = 0; i < blocks.Length; i++)
        {
            var bytes = new byte?[CardLayout.BlockSize];
            var read = blocks[i];
            if (read is not null)
            {
                for (var n = 0; n < bytes.Length; n++)
                    bytes[n] = read[n];
            }

            if (i == blocks.Length - 1)
            {
                // The card returns zeros in place of key A, and of key B unless it is readable.
                var keyBRead = KeyBReadable(read);
                for (var n = 0; n < 6; n++)
                {
                    bytes[n] = keyA?[n];
                    bytes[10 + n] = keyBRead ? read![10 + n] : keyB?[n];
                }
            }

            image = image.WithBlock(CardLayout.FirstBlock(sector) + i, bytes);
        }

        return image;
    }

    /// <summary>Uses PCR532 MCU batch key check when supported by hardware; returns null otherwise.</summary>
    internal byte[]? TryMcuFastFindKey(int block, bool keyB, IReadOnlyList<byte[]> keys)
    {
        if (keys.Count == 0 || card.Uid.Count < 4 || !chip.SupportsMcuFastCheck())
            return null;

        const int batchSize = 40;
        var uid4 = card.Uid.TakeLast(4).ToArray();
        for (var offset = 0; offset < keys.Count; offset += batchSize)
        {
            cancel.ThrowIfCancellationRequested();
            var slice = keys.Skip(offset).Take(batchSize).ToList();
            _ = chip.McuLoadKeys(0, slice);
            var reply = chip.McuFastCheckKeys(uid4, (byte)block, (ushort)slice.Count, [(byte)(keyB ? 0x61 : 0x60)]);
            if (reply.Length >= 7 && reply[0] == 0x00)
                return reply[1..7];
        }

        return null;
    }

    private static bool SectorKnown(CardImage image, int sector) =>
        Enumerable.Range(CardLayout.FirstBlock(sector), CardLayout.BlocksInSector(sector))
            .All(block => image.GetBlock(block).All(b => b.HasValue));
}
