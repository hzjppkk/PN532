using System.Buffers.Binary;
using Crapto1Sharp;
using PN532.Contracts;

namespace PN532.Modules.Reader;

/// <summary>Diagnoses MIFARE Classic PRNG behavior (weak, static nonce, or hardened) from consecutive nonces.</summary>
internal static class PrngCheck
{
    public static PrngReport Diagnose(Pn532 chip, CardTarget card, IReadOnlyList<byte[]> keys, CancellationToken cancel)
    {
        var uid32 = NestedAttack.ReadBeUInt32(card.Uid.TakeLast(4).ToArray());
        var found = FindKnownKey(chip, card, keys, cancel);
        if (found is not var (knownBlock, knownKeyB, knownKey48))
            return new PrngReport(PrngState.Unknown, null, "未命中已知密钥，无法采样 PRNG 随机数（需要已知至少一个扇区密钥）");

        var nonces = CollectPlainNonces(chip, knownBlock, knownKeyB, cancel);
        if (nonces.Count >= 2 && nonces.Distinct().Count() == 1)
            return new PrngReport(PrngState.StaticNonce, 0, $"检测到静态随机数卡（固定 Nt = {nonces[0]:X8}），可用 StaticNested 离线破解");

        if (chip.SelectCard() is null)
            throw new DeviceException("卡片已移开，诊断中止。");

        var measured = NestedAttack.MeasureDistance(chip, knownBlock, knownKeyB, knownKey48, uid32, cancel: cancel);
        if (measured is var (distance, spread))
            return new PrngReport(PrngState.WeakPrng, distance, $"弱 PRNG（可预测随机数，中位距离 {distance} ± {spread}），支持 Nested 离线破解");

        return new PrngReport(PrngState.HardenedPrng, null, "强化型 PRNG（不可预测随机数），Nested 无效，需使用 Hardnested 采集求解");
    }

    internal static List<uint> CollectPlainNonces(Pn532 chip, int block, bool keyB, CancellationToken cancel, int count = 4)
    {
        var nonces = new List<uint>(count);
        Span<byte> cmd = [(byte)(keyB ? 0x61 : 0x60), (byte)block, 0, 0];
        Pn532.AppendCrcA(cmd, 2);

        for (var i = 0; i < count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            if (chip.SelectCard() is null)
                break;

            chip.SetAutoParity(true);
            chip.SetAutoCrc(false);
            try
            {
                var reply = chip.InCommunicateThru(cmd);
                if (reply.Length >= 5 && (reply[0] & 0x3F) == 0)
                    nonces.Add(BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(1, 4)));
            }
            finally
            {
                chip.RestoreNormalFraming();
            }
        }

        return nonces;
    }

    private static (int Block, bool KeyB, ulong Key48)? FindKnownKey(
        Pn532 chip,
        CardTarget card,
        IReadOnlyList<byte[]> keys,
        CancellationToken cancel)
    {
        var sectorCount = card.Layout?.SectorCount ?? 16;
        for (var sector = 0; sector < sectorCount; sector++)
        {
            var block = PN532.Core.Cards.CardLayout.FirstBlock(sector);
            foreach (var key in keys)
            {
                cancel.ThrowIfCancellationRequested();
                if (chip.SelectCard() is null)
                    return null;
                if (chip.Authenticate(block, false, key, card))
                    return (block, false, KeyToUInt64(key));
                if (chip.SelectCard() is null)
                    return null;
                if (chip.Authenticate(block, true, key, card))
                    return (block, true, KeyToUInt64(key));
            }
        }

        return null;
    }

    private static ulong KeyToUInt64(ReadOnlySpan<byte> key)
    {
        ulong value = 0;
        for (var i = 0; i < 6; i++)
            value = (value << 8) | key[i];
        return value;
    }
}
