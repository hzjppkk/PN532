using PN532.Contracts;

namespace PN532.Modules.Reader.Pipeline;

internal sealed class SmartReadPipeline(IReadOnlyList<IReadPipelineStage> stages)
{
    public static SmartReadPipeline Default { get; } = new(
    [
        new Gen1aBackdoorStage(),
        new KnownKeysStage(),
        new Fm11rf08sBackdoorStage(),
        new NestedStage(),
        new StaticNestedStage(),
        new DarksideStage(),
    ]);

    public CardReadResult Execute(ReadPipelineContext context)
    {
        foreach (var stage in stages)
        {
            context.Cancel.ThrowIfCancellationRequested();
            if (stage.TryExecute(context) && context.Result is not null)
                return context.Result;
        }

        return context.Result ?? throw new InvalidOperationException("Read pipeline produced no result.");
    }
}
