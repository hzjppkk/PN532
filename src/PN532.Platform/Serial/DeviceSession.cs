using PN532.Contracts;

namespace PN532.Platform.Serial;

/// <summary>
/// One role's hold on a port: ownership, the open stream and one-operation-at-a-time execution off the caller's thread.
/// </summary>
public sealed class DeviceSession<TClient>(ISerialPorts ports, IPortOwnership ownership, string owner) : IDisposable
    where TClient : class
{
    private readonly Lock _gate = new();
    private IDisposable? _lease;
    private ISerialStream? _stream;
    private TClient? _client;
    private bool _busy;
    private bool _closeRequested;
    private Timer? _keepAlive;

    public string? Port { get; private set; }

    public IReadOnlyList<string> PortNames() => ports.PortNames();

    /// <param name="handshake">Verifies the device role; throwing releases the port.</param>
    public Task<string> ConnectAsync(string port, int baudRate, bool controlLines,
        Func<ISerialStream, CancellationToken, (TClient Client, string Description)> handshake, CancellationToken cancel)
    {
        Begin();
        return Task.Run(() =>
        {
            // Checked before the try block: a rejected second connect must not close the live session.
            var connected = Port;
            if (connected is not null)
            {
                End();
                throw new DeviceException($"已连接 {connected}，请先断开。");
            }

            try
            {
                _lease = ownership.TryAcquire(port, owner, out var holder)
                    ?? throw new DeviceException($"{port} 正被“{holder}”使用，请先在该功能中断开。");
                _stream = ports.Open(port, baudRate, controlLines);
                var (client, description) = handshake(_stream, cancel);
                _client = client;
                Port = port;
                return description;
            }
            catch (Exception ex)
            {
                Close();
                throw Translate(ex);
            }
            finally
            {
                End();
            }
        });
    }

    /// <summary>
    /// A plain <see cref="DeviceException"/> leaves the link intact. Any other failure closes the session because the
    /// device state is then unknown; so does cancellation unless <paramref name="cancelKeepsSession"/>.
    /// </summary>
    public Task<T> RunAsync<T>(Func<TClient, T> operation, bool cancelKeepsSession = false)
    {
        Begin();
        return Task.Run(() =>
        {
            try
            {
                return operation(_client ?? throw new DeviceException("设备未连接。"));
            }
            catch (Exception ex)
            {
                var keep = ex is OperationCanceledException ? cancelKeepsSession : ex.GetType() == typeof(DeviceException);
                if (!keep)
                    Close();
                throw Translate(ex);
            }
            finally
            {
                End();
            }
        });
    }

    public void EnableKeepAlive(TimeSpan interval, Action<TClient> ping)
    {
        lock (_gate)
        {
            if (_client is null)
                return;
            _keepAlive?.Dispose();
            _keepAlive = new Timer(_ =>
            {
                TClient? client;
                lock (_gate)
                {
                    if (_busy || _client is null || _closeRequested)
                        return;
                    _busy = true;
                    client = _client;
                }

                try
                {
                    ping(client);
                }
                catch
                {
                    // Keep-alive failure does not crash the background timer; the next user operation surfaces link loss.
                }
                finally
                {
                    End();
                }
            }, null, interval, interval);
        }
    }

    /// <summary>While an operation runs, the port is released when that operation returns.</summary>
    public void Disconnect()
    {
        lock (_gate)
        {
            if (_busy)
                _closeRequested = true;
            else
                Close();
        }
    }

    public void Dispose() => Disconnect();

    private static Exception Translate(Exception ex) =>
        ex is IOException or TimeoutException or UnauthorizedAccessException ? new LinkException(ex.Message) : ex;

    private void Begin()
    {
        lock (_gate)
        {
            if (_busy)
                throw new DeviceException("上一项设备操作尚未结束。");
            _busy = true;
        }
    }

    private void End()
    {
        lock (_gate)
        {
            _busy = false;
            if (_closeRequested)
                Close();
            _closeRequested = false;
        }
    }

    private void Close()
    {
        _keepAlive?.Dispose();
        _keepAlive = null;
        _client = null;
        Port = null;
        _stream?.Dispose();
        _stream = null;
        _lease?.Dispose();
        _lease = null;
    }
}

/// <summary>The link itself is unreliable (no or malformed response); the session is closed.</summary>
public sealed class LinkException(string message) : DeviceException(message);

public static class SerialStreamExtensions
{
    /// <param name="deadline">In <see cref="Environment.TickCount64"/> milliseconds.</param>
    public static byte ReadByte(this ISerialStream stream, long deadline, CancellationToken cancel = default)
    {
        Span<byte> one = stackalloc byte[1];
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var left = deadline - Environment.TickCount64;
            if (left <= 0)
                throw new LinkException("设备响应超时。");
            // Short slices keep cancellation responsive during long waits.
            if (stream.Read(one, TimeSpan.FromMilliseconds(Math.Min(left, 100))) == 1)
                return one[0];
        }
    }
}
