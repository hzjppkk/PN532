namespace PN532.Modules.Reader.Pipeline;

internal interface IReadPipelineStage
{
    string Name { get; }
    bool TryExecute(ReadPipelineContext context);
}
