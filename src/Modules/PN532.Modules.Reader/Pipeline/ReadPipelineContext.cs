using PN532.Contracts;
using PN532.Core.Cards;

namespace PN532.Modules.Reader.Pipeline;

internal sealed class ReadPipelineContext(
    Pn532 chip,
    CardTarget card,
    CardLayout layout,
    ReadStrategy strategy,
    List<byte[]> keys,
    IProgress<DeviceProgress>? progress,
    CancellationToken cancel)
{
    public Pn532 Chip { get; } = chip;
    public CardTarget Card { get; set; } = card;
    public CardLayout Layout { get; } = layout;
    public ReadStrategy Strategy { get; } = strategy;
    public List<byte[]> Keys { get; } = keys;
    public IProgress<DeviceProgress>? Progress { get; } = progress;
    public CancellationToken Cancel { get; } = cancel;

    public CardReadResult? Result { get; set; }
    public CardReadResult? PreNestedResult { get; set; }
    public bool NeedsStaticNestedCheck { get; set; }
}
