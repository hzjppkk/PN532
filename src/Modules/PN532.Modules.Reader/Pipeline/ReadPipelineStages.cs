using PN532.Contracts;

namespace PN532.Modules.Reader.Pipeline;

internal sealed class Gen1aBackdoorStage : IReadPipelineStage
{
    public string Name => "Gen1aBackdoor";

    public bool TryExecute(ReadPipelineContext context)
    {
        if (context.Strategy == ReadStrategy.Gen1aBackdoorOnly)
        {
            context.Result = CardReader.ReadGen1a(
                context.Chip, context.Card, context.Layout, alreadyUnlocked: false, context.Progress, context.Cancel);
            return true;
        }

        if (context.Strategy is not (ReadStrategy.Auto or ReadStrategy.AutoWithNested))
            return false;

        if (context.Chip.UnlockGen1a())
        {
            context.Result = CardReader.ReadGen1a(
                context.Chip, context.Card, context.Layout, alreadyUnlocked: true, context.Progress, context.Cancel);
            return true;
        }

        // UnlockGen1a sends HALT; re-select the card before falling back to normal authentication.
        context.Card = context.Chip.SelectCard() ?? throw new DeviceException("卡片已移开，读取中止。");
        return false;
    }
}

internal sealed class KnownKeysStage : IReadPipelineStage
{
    public string Name => "KnownKeys";

    public bool TryExecute(ReadPipelineContext context)
    {
        if (context.Keys.Count == 0 || context.Keys.Any(k => k.Length != 6))
            throw new DeviceException("需要至少一个 6 字节密钥。");

        var result = new CardReader(context.Chip, context.Card, context.Keys, context.Cancel)
            .Read(context.Layout, context.Progress);
        context.Result = result;

        return result.Problem is not null
            || result.EncryptionState == CardEncryptionState.Complete
            || context.Strategy == ReadStrategy.KnownKeysOnly;
    }
}

internal sealed class Fm11rf08sBackdoorStage : IReadPipelineStage
{
    public string Name => "Fm11rf08sBackdoor";

    public bool TryExecute(ReadPipelineContext context)
    {
        if (context.Strategy is not (ReadStrategy.Auto or ReadStrategy.AutoWithNested)
            || context.Result is not { Problem: null } current
            || current.EncryptionState is not (CardEncryptionState.HalfEncrypted or CardEncryptionState.FullyEncrypted))
        {
            return false;
        }

        var uid = context.Card.Uid;
        var uid32 = ((uint)uid[^4] << 24) | ((uint)uid[^3] << 16) | ((uint)uid[^2] << 8) | uid[^1];
        if (context.Chip.DetectFm11rf08s(uid32) is not { } backdoorKey)
            return false;

        context.Result = CardReader.ReadFm11rf08sBackdoor(
            context.Chip, context.Card, context.Layout, backdoorKey, context.Progress, context.Cancel);
        return true;
    }
}

internal sealed class NestedStage : IReadPipelineStage
{
    public string Name => "Nested";

    public bool TryExecute(ReadPipelineContext context)
    {
        if (context.Strategy != ReadStrategy.AutoWithNested
            || context.Result is not { Problem: null, EncryptionState: CardEncryptionState.HalfEncrypted } current)
        {
            return false;
        }

        context.PreNestedResult = current;
        var nested = NestedAttack.Run(context.Chip, current, context.Keys, context.Progress, context.Cancel);
        context.Result = nested;
        if (nested.EncryptionState == CardEncryptionState.HardnestedRequired)
        {
            context.NeedsStaticNestedCheck = true;
            return false;
        }

        return true;
    }
}

internal sealed class StaticNestedStage : IReadPipelineStage
{
    public string Name => "StaticNested";

    public bool TryExecute(ReadPipelineContext context)
    {
        if (!context.NeedsStaticNestedCheck)
            return false;

        var diag = PrngCheck.Diagnose(context.Chip, context.Card, context.Keys, context.Cancel);
        if (diag.State == PrngState.StaticNonce)
        {
            context.Result = StaticNestedAttack.Run(
                context.Chip,
                context.PreNestedResult ?? context.Result!,
                context.Keys,
                context.Progress,
                context.Cancel);
        }

        return true;
    }
}

internal sealed class DarksideStage : IReadPipelineStage
{
    public string Name => "Darkside";

    public bool TryExecute(ReadPipelineContext context)
    {
        if (context.Strategy != ReadStrategy.AutoWithNested
            || context.Result is not { Problem: null, EncryptionState: CardEncryptionState.FullyEncrypted })
        {
            return false;
        }

        var firstKey = DarksideAttack.RecoverFirstKey(
            context.Chip, context.Card, 0, false, context.Progress, context.Cancel);
        if (firstKey is null)
            return true;

        context.Keys.Insert(0, firstKey);
        var partial = new CardReader(context.Chip, context.Card, context.Keys, context.Cancel)
            .Read(context.Layout, context.Progress);
        context.Result = partial.EncryptionState == CardEncryptionState.HalfEncrypted && partial.Problem is null
            ? NestedAttack.Run(context.Chip, partial, context.Keys, context.Progress, context.Cancel)
            : partial;
        return true;
    }
}
