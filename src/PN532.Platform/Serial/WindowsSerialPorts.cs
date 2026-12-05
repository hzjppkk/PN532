using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace PN532.Platform.Serial;

/// <summary>Win32 serial ports, 8N1 without flow control. Avoids a package dependency for a handful of calls.</summary>
public sealed class WindowsSerialPorts : ISerialPorts
{
    public IReadOnlyList<string> PortNames()
    {
        if (!OperatingSystem.IsWindows())
            return [];
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        var names = new List<string>();
        foreach (var value in key?.GetValueNames() ?? [])
        {
            if (key!.GetValue(value) is string name)
                names.Add(name);
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    public ISerialStream Open(string port, int baudRate, bool controlLines) => new Stream(port, baudRate, controlLines);

    private sealed class Stream : ISerialStream
    {
        private readonly SafeFileHandle _handle;
        private int _timeout = -1;

        public Stream(string port, int baudRate, bool controlLines)
        {
            // GENERIC_READ | GENERIC_WRITE, OPEN_EXISTING; share mode 0 also keeps other processes off the port.
            _handle = CreateFile($@"\\.\{port}", 0xC0000000, 0, 0, 3, 0, 0);
            if (_handle.IsInvalid)
                throw Error($"无法打开 {port}");

            try
            {
                var dcb = new Dcb { Length = (uint)Marshal.SizeOf<Dcb>() };
                Check(GetCommState(_handle, ref dcb));
                dcb.BaudRate = (uint)baudRate;
                // fBinary, plus DTR_CONTROL_ENABLE (bit 4) and RTS_CONTROL_ENABLE (bit 12).
                dcb.Flags = 1u | (controlLines ? (1u << 4) | (1u << 12) : 0);
                dcb.ByteSize = 8;
                dcb.Parity = 0;
                dcb.StopBits = 0;
                Check(SetCommState(_handle, ref dcb));
                SetTimeout(100);
            }
            catch
            {
                _handle.Dispose();
                throw;
            }
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            var bytes = data.ToArray();
            Check(WriteFile(_handle, bytes, bytes.Length, out var written, 0));
            if (written != bytes.Length)
                throw new IOException("串口写入超时。");
        }

        public int Read(Span<byte> buffer, TimeSpan timeout)
        {
            SetTimeout(Math.Max(1, (int)timeout.TotalMilliseconds));
            var bytes = new byte[buffer.Length];
            Check(ReadFile(_handle, bytes, bytes.Length, out var read, 0));
            bytes.AsSpan(0, read).CopyTo(buffer);
            return read;
        }

        // PURGE_RXCLEAR
        public void DiscardInput() => Check(PurgeComm(_handle, 0x0008));

        public void Dispose() => _handle.Dispose();

        private void SetTimeout(int milliseconds)
        {
            if (milliseconds == _timeout)
                return;
            // MAXDWORD interval and multiplier: return with whatever is buffered, else wait up to the constant.
            var timeouts = new CommTimeouts
            {
                ReadInterval = uint.MaxValue,
                ReadMultiplier = uint.MaxValue,
                ReadConstant = (uint)milliseconds,
                WriteConstant = 6000,
            };
            Check(SetCommTimeouts(_handle, ref timeouts));
            _timeout = milliseconds;
        }

        private static void Check(bool ok)
        {
            if (!ok)
                throw Error("串口操作失败");
        }

        private static IOException Error(string text) =>
            new($"{text}：{new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint Length, BaudRate, Flags;
        public ushort Reserved, XonLimit, XoffLimit;
        public byte ByteSize, Parity, StopBits;
        public byte XonChar, XoffChar, ErrorChar, EofChar, EventChar;
        public ushort Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        public uint ReadInterval, ReadMultiplier, ReadConstant, WriteMultiplier, WriteConstant;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition,
        uint flags, nint template);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetCommState(SafeFileHandle handle, ref Dcb dcb);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetCommState(SafeFileHandle handle, ref Dcb dcb);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetCommTimeouts(SafeFileHandle handle, ref CommTimeouts timeouts);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool PurgeComm(SafeFileHandle handle, uint flags);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle handle, byte[] buffer, int count, out int read, nint overlapped);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, int count, out int written, nint overlapped);
}
