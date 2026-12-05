using Crapto1Sharp;
using PN532.Core.Cards;

namespace PN532.Modules.Reader;

/// <summary>Offline Mfkey32 key recovery from two reader authentication traces.</summary>
internal static class OfflineMfkey
{
    public static ulong? RecoverKey32(uint uid32, DetectionRecord first, DetectionRecord second) =>
        RecoverKey32(uid32, first.Nt, first.NrEnc, first.ArEnc, second.Nt, second.NrEnc, second.ArEnc);

    public static ulong? RecoverKey32(
        uint uid32,
        uint nt0,
        uint nr0Enc,
        uint ar0Enc,
        uint nt1,
        uint nr1Enc,
        uint ar1Enc)
    {
        var ks2 = ar0Enc ^ Crypto1.PrngSuccessor(nt0, 64);
        var expectedAr1Plain = Crypto1.PrngSuccessor(nt1, 64);

        foreach (var state in Crapto1.LfsrRecovery32(ks2, 0))
        {
            var rolled = state;
            Crapto1.LfsrRollbackWord(ref rolled, 0, false);
            Crapto1.LfsrRollbackWord(ref rolled, nr0Enc, true);
            Crapto1.LfsrRollbackWord(ref rolled, nt0 ^ uid32, false);
            var candidate = rolled.Lfsr;

            var check = new Crypto1State(candidate);
            Crypto1.Crypto1Word(ref check, nt1 ^ uid32, false);
            Crypto1.Crypto1Word(ref check, nr1Enc, true);
            var ar1EncCheck = expectedAr1Plain ^ Crypto1.Crypto1Word(ref check, 0, false);
            if (ar1EncCheck == ar1Enc)
                return candidate;
        }

        return null;
    }

    /// <summary>Recovers a 48-bit Crypto1 key from a single bidirectional authentication trace (nt, nr_enc, ar_enc, at_enc).</summary>
    public static ulong? RecoverKey64(uint uid32, uint nt, uint nrEnc, uint arEnc, uint atEnc)
    {
        var expectedArPlain = Crypto1.PrngSuccessor(nt, 64);
        var expectedAtPlain = Crypto1.PrngSuccessor(nt, 96);
        var ks2 = arEnc ^ expectedArPlain;
        var ks3 = atEnc ^ expectedAtPlain;

        foreach (var state in Crapto1.LfsrRecovery64(ks2, ks3))
        {
            for (var zeroRollbacks = 0; zeroRollbacks <= 2; zeroRollbacks++)
            {
                var rolled = state;
                for (var i = 0; i < zeroRollbacks; i++)
                    Crapto1.LfsrRollbackWord(ref rolled, 0, false);
                Crapto1.LfsrRollbackWord(ref rolled, nrEnc, true);
                Crapto1.LfsrRollbackWord(ref rolled, nt ^ uid32, false);
                var candidate = rolled.Lfsr;

                var check = new Crypto1State(candidate);
                Crypto1.Crypto1Word(ref check, nt ^ uid32, false);
                Crypto1.Crypto1Word(ref check, nrEnc, true);
                var arCheck = expectedArPlain ^ Crypto1.Crypto1Word(ref check, 0, false);
                var atCheck = expectedAtPlain ^ Crypto1.Crypto1Word(ref check, 0, false);
                if (arCheck == arEnc && atCheck == atEnc)
                    return candidate;
            }
        }

        return null;
    }
}
