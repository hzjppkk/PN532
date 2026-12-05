namespace PN532.Platform.Serial;

/// <summary>Raw byte access to an opened serial port.</summary>
public interface ISerialStream : IDisposable
{
    void Write(ReadOnlySpan<byte> data);

    /// <summary>Returns as soon as any byte arrives; 0 means the timeout elapsed.</summary>
    int Read(Span<byte> buffer, TimeSpan timeout);

    void DiscardInput();
}

public interface ISerialPorts
{
    IReadOnlyList<string> PortNames();

    /// <param name="controlLines">Asserts DTR and RTS.</param>
    ISerialStream Open(string port, int baudRate, bool controlLines);
}
