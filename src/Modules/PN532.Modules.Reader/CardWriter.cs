using PN532.Contracts;
using PN532.Core.Cards;

namespace PN532.Modules.Reader;

/// <summary>Safe MIFARE Classic writer: validates BCC/access bits up front, writes data before trailers, and verifies by reading back.</summary>
internal sealed class CardWriter(Pn532 chip, CardTarget card, IReadOnlyList<byte[]> keys, CancellationToken cancel)
{
    private readonly List<byte[]> _order = [.. keys];
    private bool _selected = true;

    public CardWriteResult Write(CardImage image, CardWriteOptions options, IProgress<DeviceProgress>? progress)
    {
        var layout = image.Layout;
        var sectors = ResolveSectors(layout, options.SingleSector);
        ValidateBeforeWrite(image, sectors, options);

        var plan = BuildPlan(image, sectors, options);
        if (plan.Count == 0)
            return new CardWriteResult(card, 0, [], [], null);

        return options.Mode switch
        {
            WriteMode.Gen1aBackdoor => WriteGen1a(plan, options.VerifyAfterWrite, progress),
            WriteMode.Gdm => WriteGdm(plan, options.VerifyAfterWrite, progress),
            _ => WriteNormal(plan, options.VerifyAfterWrite, progress),
        };
    }

    private CardWriteResult WriteGdm(List<(int Sector, int Block, byte[] Data, bool IsTrailer)> plan,
        bool verify, IProgress<DeviceProgress>? progress)
    {
        var uid32 = NestedAttack.ReadBeUInt32(card.Uid.TakeLast(4).ToArray());
        var total = verify ? plan.Count * 2 : plan.Count;
        var done = 0;
        var written = 0;
        var failed = new List<int>();
        var mismatched = new List<int>();

        foreach (var item in plan)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report(new(done++, total, $"GDM 写入块 {item.Block}"));
            if (!EnsureSelected())
            {
                failed.Add(item.Block);
                continue;
            }
            var firstBlock = CardLayout.FirstBlock(item.Sector);
            var keyA = FindKey(firstBlock, false);
            var key = keyA ?? FindKey(firstBlock, true);
            if (key is null)
            {
                failed.Add(item.Block);
                continue;
            }
            var isKeyB = keyA is null;
            var key48 = ToKey48(key);
            bool ok;
            try
            {
                ok = chip.AuthenticateGdm(firstBlock, isKeyB, uid32, key48, out var pcs)
                    && chip.WriteBlockGdm(ref pcs, item.Block, item.Data);
            }
            finally
            {
                chip.RestoreNormalFraming();
            }

            if (!ok)
            {
                _selected = false;
                failed.Add(item.Block);
                continue;
            }

            written++;
            if (verify)
            {
                progress?.Report(new(done++, total, $"GDM 校验块 {item.Block}"));
                _selected = false;
                var actual = ReadWithRetry(item.Block, key, isKeyB);
                if (actual is null || !BlockMatches(actual, item.Data, item.IsTrailer, allowMaskedKeys: true))
                    mismatched.Add(item.Block);
            }
        }

        return new CardWriteResult(card, written, failed, mismatched, null);
    }

    public CardWriteResult WriteBlock0(ReadOnlySpan<byte> block0, WriteMode mode)
    {
        if (block0.Length != CardLayout.BlockSize)
            throw new DeviceException("块 0 长度必须为 16 字节。");
        if (card.Uid.Count == 4 && CardChecks.ComputeBcc(block0[..4]) != block0[4])
            throw new DeviceException("块 0 的 BCC 校验无效，已阻止写入以防锁卡。");

        var expected = block0.ToArray();
        if (mode == WriteMode.Gen1aBackdoor)
        {
            if (!chip.UnlockGen1a())
                throw new DeviceException("卡片不支持 Gen1a 后门解锁。");
            if (!chip.WriteBlockGen1a(0, expected))
                return new CardWriteResult(card, 0, [0], [], "Gen1a 后门写入块 0 失败。");
            var actual = chip.ReadBlockGen1a(0);
            var mismatched = actual is null || !actual.SequenceEqual(expected) ? new[] { 0 } : Array.Empty<int>();
            return new CardWriteResult(card, 1, [], mismatched, null);
        }

        if (mode == WriteMode.Gdm)
        {
            var gdmKeyA = FindKey(0, false);
            var gdmKey = gdmKeyA ?? FindKey(0, true);
            if (gdmKey is null)
                return new CardWriteResult(card, 0, [0], [], "扇区 0 认证失败。");
            var gdmKeyB = gdmKeyA is null;
            var uid32 = NestedAttack.ReadBeUInt32(card.Uid.TakeLast(4).ToArray());
            var key48 = ToKey48(gdmKey);
            bool gdmOk;
            try
            {
                gdmOk = EnsureSelected()
                    && chip.AuthenticateGdm(0, gdmKeyB, uid32, key48, out var pcs)
                    && chip.WriteBlockGdm(ref pcs, 0, expected);
            }
            finally
            {
                chip.RestoreNormalFraming();
            }

            if (!gdmOk)
            {
                _selected = false;
                return new CardWriteResult(card, 0, [0], [], "GDM 写入块 0 失败。");
            }
            _selected = false;
            var gdmReadBack = ReadWithRetry(0, gdmKey, gdmKeyB);
            var gdmMismatch = gdmReadBack is null || !gdmReadBack.SequenceEqual(expected) ? new[] { 0 } : Array.Empty<int>();
            return new CardWriteResult(card, 1, [], gdmMismatch, null);
        }

        var keyA = FindKey(0, false);
        var sectorKey = keyA is not null
            ? (Key: keyA, IsKeyB: false)
            : FindKey(0, true) is { } keyB
                ? (Key: keyB, IsKeyB: true)
                : ((byte[] Key, bool IsKeyB)?)null;
        if (sectorKey is not { } active)
            return new CardWriteResult(card, 0, [0], [], "扇区 0 认证失败。");

        if (!chip.WriteBlock(0, expected))
        {
            _selected = false;
            return new CardWriteResult(card, 0, [0], [], "普通写入块 0 被卡片拒绝（普通卡块 0 只读，CUID/GDM 卡请确认卡型）。");
        }

        var readBack = ReadWithRetry(0, active.Key, active.IsKeyB);
        var mismatch = readBack is null || !readBack.SequenceEqual(expected) ? new[] { 0 } : Array.Empty<int>();
        return new CardWriteResult(card, 1, [], mismatch, null);
    }

    private (byte[] Key, bool IsKeyB)? Authenticate(int block, bool keyB, byte[] key)
    {
        if (EnsureSelected() && chip.Authenticate(block, keyB, key, card))
        {
            _selected = true;
            return (key, keyB);
        }

        _selected = false;
        return null;
    }

    private bool EnsureSelected()
    {
        cancel.ThrowIfCancellationRequested();
        if (_selected)
            return true;
        var again = chip.SelectCard() ?? throw new DeviceException("卡片已移开，写入中止。");
        if (!again.Uid.SequenceEqual(card.Uid))
            throw new DeviceException("检测到另一张卡片，写入中止。");
        _selected = true;
        return true;
    }

    private byte[]? ReadWithRetry(int block, byte[] key, bool isKeyB)
    {
        if (!_selected && (!EnsureSelected() || !chip.Authenticate(block, isKeyB, key, card)))
        {
            _selected = false;
            return null;
        }

        var data = chip.ReadBlock(block);
        _selected = data is not null;
        return data;
    }

    private CardWriteResult WriteGen1a(List<(int Sector, int Block, byte[] Data, bool IsTrailer)> plan,
        bool verify, IProgress<DeviceProgress>? progress)
    {
        if (!chip.UnlockGen1a())
            throw new DeviceException("卡片不支持 Gen1a 后门解锁。");

        var total = verify ? plan.Count * 2 : plan.Count;
        var done = 0;
        var written = 0;
        var failed = new List<int>();
        var succeededItems = new List<(int Sector, int Block, byte[] Data, bool IsTrailer)>();

        foreach (var item in plan)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report(new(done++, total, $"Gen1a 写入块 {item.Block}"));
            if (chip.WriteBlockGen1a(item.Block, item.Data))
            {
                written++;
                succeededItems.Add(item);
            }
            else
            {
                failed.Add(item.Block);
            }
        }

        var mismatched = new List<int>();
        if (verify && succeededItems.Count > 0)
        {
            foreach (var item in succeededItems)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report(new(done++, total, $"Gen1a 校验块 {item.Block}"));
                var actual = chip.ReadBlockGen1a(item.Block);
                if (actual is null || !BlockMatches(actual, item.Data, item.IsTrailer, allowMaskedKeys: true))
                    mismatched.Add(item.Block);
            }
        }

        return new CardWriteResult(card, written, failed, mismatched, null);
    }

    private static ulong ToKey48(byte[] k) =>
        ((ulong)k[0] << 40) | ((ulong)k[1] << 32) | ((ulong)k[2] << 24) | ((ulong)k[3] << 16) | ((ulong)k[4] << 8) | k[5];

    private CardWriteResult WriteNormal(List<(int Sector, int Block, byte[] Data, bool IsTrailer)> plan,
        bool verify, IProgress<DeviceProgress>? progress)
    {
        var total = verify ? plan.Count * 2 : plan.Count;
        var done = 0;
        var written = 0;
        var failed = new List<int>();
        var mismatched = new List<int>();
        string? problem = null;

        foreach (var group in plan.GroupBy(p => p.Sector))
        {
            var sector = group.Key;
            var firstBlock = CardLayout.FirstBlock(sector);
            var sectorWritten = new List<(int Block, byte[] Data, bool IsTrailer)>();
            byte[]? newTrailer = null;

            (byte[] Key, bool IsKeyB)? activeAuth = null;
            try
            {
                foreach (var item in group)
                {
                    cancel.ThrowIfCancellationRequested();
                    progress?.Report(new(done++, total, $"写入扇区 {sector} 块 {item.Block}"));

                    var ok = false;
                    // Try Key A then Key B; if the active key only has read permission, fall back to the other key type.
                    foreach (var preferKeyB in activeAuth is { IsKeyB: true } ? new[] { true, false } : [false, true])
                    {
                        var candidate = activeAuth is { IsKeyB: var curB } && curB == preferKeyB
                            ? activeAuth.Value.Key
                            : FindKey(firstBlock, preferKeyB);

                        if (candidate is null)
                            continue;

                        if (!EnsureSelected() || !chip.Authenticate(firstBlock, preferKeyB, candidate, card))
                        {
                            _selected = false;
                            continue;
                        }

                        activeAuth = (candidate, preferKeyB);
                        _selected = true;
                        PromoteKey(candidate);

                        if (chip.WriteBlock(item.Block, item.Data))
                        {
                            ok = true;
                            break;
                        }

                        _selected = false;
                        activeAuth = null;
                    }

                    if (ok)
                    {
                        written++;
                        sectorWritten.Add((item.Block, item.Data, item.IsTrailer));
                        if (item.IsTrailer)
                            newTrailer = item.Data;
                    }
                    else
                    {
                        failed.Add(item.Block);
                    }
                }

                if (verify && sectorWritten.Count > 0)
                {
                    var verifyKeys = BuildVerifyKeys(newTrailer);
                    (byte[] Key, bool IsKeyB)? verifyAuth = null;

                    foreach (var item in sectorWritten)
                    {
                        cancel.ThrowIfCancellationRequested();
                        progress?.Report(new(done++, total, $"校验扇区 {sector} 块 {item.Block}"));

                        byte[]? actual = null;
                        if (verifyAuth is { } va && EnsureSelected() && chip.Authenticate(firstBlock, va.IsKeyB, va.Key, card))
                        {
                            actual = chip.ReadBlock(item.Block);
                            _selected = actual is not null;
                        }
                        else
                        {
                            _selected = false;
                            foreach (var (key, isKeyB) in verifyKeys)
                            {
                                if (EnsureSelected() && chip.Authenticate(firstBlock, isKeyB, key, card))
                                {
                                    verifyAuth = (key, isKeyB);
                                    actual = chip.ReadBlock(item.Block);
                                    _selected = actual is not null;
                                    if (actual is not null)
                                        break;
                                }
                                else
                                {
                                    _selected = false;
                                }
                            }
                        }

                        if (actual is null || !BlockMatches(actual, item.Data, item.IsTrailer, allowMaskedKeys: true))
                            mismatched.Add(item.Block);
                    }
                }
            }
            catch (DeviceException ex)
            {
                problem = ex.Message;
                break;
            }
        }

        return new CardWriteResult(card, written, failed, mismatched, problem);
    }

    private byte[]? FindKey(int block, bool keyB)
    {
        foreach (var candidate in _order)
        {
            if (EnsureSelected() && chip.Authenticate(block, keyB, candidate, card))
            {
                _selected = true;
                return candidate;
            }

            _selected = false;
        }

        return null;
    }

    private void PromoteKey(byte[] key)
    {
        _order.Remove(key);
        _order.Insert(0, key);
    }

    private List<(byte[] Key, bool IsKeyB)> BuildVerifyKeys(byte[]? newTrailer)
    {
        var list = new List<(byte[], bool)>();
        if (newTrailer is not null)
        {
            list.Add((newTrailer[..6], false));
            list.Add((newTrailer[10..16], true));
        }

        foreach (var k in _order)
        {
            list.Add((k, false));
            list.Add((k, true));
        }

        return list;
    }

    private static bool BlockMatches(byte[] actual, byte[] expected, bool isTrailer, bool allowMaskedKeys)
    {
        if (!isTrailer || !allowMaskedKeys)
            return actual.SequenceEqual(expected);

        // Card reads never expose Key A (returns 00..00), and Key B is only readable under specific access conditions.
        if (!actual.AsSpan(6, 4).SequenceEqual(expected.AsSpan(6, 4)))
            return false;

        return !KeyBReadable(expected) || actual.AsSpan(10, 6).SequenceEqual(expected.AsSpan(10, 6));
    }

    private static bool KeyBReadable(byte[] trailer)
    {
        if (!CardChecks.AccessBitsValid(trailer[6], trailer[7], trailer[8]))
            return false;
        var condition = ((trailer[7] >> 7) << 2) | (((trailer[8] >> 3) & 1) << 1) | (trailer[8] >> 7);
        return condition is 0b000 or 0b010 or 0b001;
    }

    private static int[] ResolveSectors(CardLayout layout, int? singleSector)
    {
        if (!singleSector.HasValue)
            return Enumerable.Range(0, layout.SectorCount).ToArray();
        if (singleSector.Value < 0 || singleSector.Value >= layout.SectorCount)
            throw new DeviceException($"扇区号 {singleSector.Value} 超出卡片范围（0..{layout.SectorCount - 1}）。");
        return [singleSector.Value];
    }

    private void ValidateBeforeWrite(CardImage image, int[] sectors, CardWriteOptions options)
    {
        if (options.WriteBlock0 && sectors.Contains(0))
        {
            var b0 = image.GetBlock(0);
            if (b0.Any(b => !b.HasValue))
                throw new DeviceException("块 0 含未知字节，已阻止写入。");
            var raw0 = Array.ConvertAll(b0, b => b!.Value);
            if (card.Uid.Count == 4 && CardChecks.ComputeBcc(raw0.AsSpan(0, 4)) != raw0[4])
                throw new DeviceException("块 0 的 BCC 校验无效，已阻止写入以防锁卡。");
        }

        if (options.WriteTrailers)
        {
            foreach (var sector in sectors)
            {
                var trailer = image.GetBlock(CardLayout.TrailerBlock(sector));
                if (trailer.Any(b => !b.HasValue))
                    continue;
                if (!CardChecks.AccessBitsValid(trailer[6]!.Value, trailer[7]!.Value, trailer[8]!.Value))
                    throw new DeviceException($"扇区 {sector} 控制位无效，已阻止写入以防锁死扇区。");
            }
        }
    }

    private static List<(int Sector, int Block, byte[] Data, bool IsTrailer)> BuildPlan(
        CardImage image, int[] sectors, CardWriteOptions options)
    {
        var plan = new List<(int, int, byte[], bool)>();
        foreach (var sector in sectors)
        {
            var first = CardLayout.FirstBlock(sector);
            var count = CardLayout.BlocksInSector(sector);
            var trailerBlock = first + count - 1;

            // Write data blocks first, then trailer block last so key/access changes take effect at the end.
            for (var block = first; block < trailerBlock; block++)
            {
                if (block == 0 && !options.WriteBlock0)
                    continue;
                var data = image.GetBlock(block);
                if (data.All(b => b.HasValue))
                    plan.Add((sector, block, Array.ConvertAll(data, b => b!.Value), false));
            }

            if (options.WriteTrailers)
            {
                var trailer = image.GetBlock(trailerBlock);
                if (trailer.All(b => b.HasValue))
                    plan.Add((sector, trailerBlock, Array.ConvertAll(trailer, b => b!.Value), true));
            }
        }

        return plan;
    }
}
