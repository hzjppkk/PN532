using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using PN532.Platform.Serial;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace PN532.Desktop.Hosting;

/// <summary>Combines Win32 COM serial ports with Windows native BLE GATT serial (LongYan / PCR532 / ChameleonUltra).</summary>
public sealed class WindowsBlePorts : ISerialPorts
{
    private static readonly Guid UartServiceUuid = new("0000FF00-0000-1000-8000-00805F9B34FB");
    private static readonly Guid UartNotifyUuid = new("0000FF01-0000-1000-8000-00805F9B34FB");
    private static readonly Guid UartWriteUuid = new("0000FF02-0000-1000-8000-00805F9B34FB");

    private static readonly Guid NusServiceUuid = new("6E400001-B5A3-F393-E0A9-E50E24DCCA9E");
    private static readonly Guid NusWriteUuid = new("6E400002-B5A3-F393-E0A9-E50E24DCCA9E");
    private static readonly Guid NusNotifyUuid = new("6E400003-B5A3-F393-E0A9-E50E24DCCA9E");

    private static readonly string[] KnownNamePrefixes = ["LongYan", "PCR532", "Chameleon", "Ghostyu", "SuperCard"];

    private readonly WindowsSerialPorts _serial = new();

    public IReadOnlyList<string> PortNames()
    {
        var list = new List<string>(_serial.PortNames());
        if (!OperatingSystem.IsWindows())
            return list;

        var discovered = new Dictionary<ulong, string>();
        try
        {
            var watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active,
            };
            watcher.Received += (_, args) =>
            {
                var name = args.Advertisement.LocalName;
                var matchesService = args.Advertisement.ServiceUuids.Any(u => u == UartServiceUuid || u == NusServiceUuid);
                var matchesName = KnownNamePrefixes.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));
                if (!matchesService && !matchesName)
                    return;

                var label = string.IsNullOrWhiteSpace(name) ? "BLE-NFC" : name.Trim();
                lock (discovered)
                    discovered[args.BluetoothAddress] = label;
            };
            watcher.Start();
            Thread.Sleep(1000);
            watcher.Stop();
        }
        catch
        {
            // Bluetooth adapter may be off or unavailable; fall back to paired enumeration / COM ports.
        }

        try
        {
            var paired = DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true))
                .AsTask().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            foreach (var info in paired)
            {
                if (!KnownNamePrefixes.Any(p => info.Name.Contains(p, StringComparison.OrdinalIgnoreCase)))
                    continue;
                using var dev = BluetoothLEDevice.FromIdAsync(info.Id)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                if (dev is not null)
                    discovered.TryAdd(dev.BluetoothAddress, info.Name.Trim());
            }
        }
        catch
        {
        }

        foreach (var (addr, label) in discovered.OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase))
            list.Add($"BLE:{label} [{addr:X12}]");

        return list;
    }

    public ISerialStream Open(string port, int baudRate, bool controlLines)
    {
        if (!port.StartsWith("BLE:", StringComparison.Ordinal))
            return _serial.Open(port, baudRate, controlLines);

        var openBracket = port.LastIndexOf('[');
        var closeBracket = port.LastIndexOf(']');
        if (openBracket < 0 || closeBracket <= openBracket + 1
            || !ulong.TryParse(port.AsSpan(openBracket + 1, closeBracket - openBracket - 1),
                NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address))
            throw new IOException($"无效的蓝牙端口标识：{port}");

        return new BleStream(address);
    }

    private sealed class BleStream : ISerialStream
    {
        private readonly BluetoothLEDevice _device;
        private readonly GattDeviceService _service;
        private readonly GattCharacteristic _writeChar;
        private readonly GattCharacteristic _notifyChar;
        private readonly Queue<byte> _rxQueue = new();
        private readonly ManualResetEventSlim _rxReady = new(false);
        private readonly object _lock = new();

        public BleStream(ulong bluetoothAddress)
        {
            _device = BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress).AsTask().GetAwaiter().GetResult()
                ?? throw new IOException($"无法连接蓝牙设备 {bluetoothAddress:X12}。");

            try
            {
                (_service, _writeChar, _notifyChar) = ResolveUartPair(_device);
                _notifyChar.ValueChanged += OnValueChanged;
                var status = _notifyChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask().GetAwaiter().GetResult();
                if (status != GattCommunicationStatus.Success)
                    throw new IOException($"启用蓝牙通知失败：{status}");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            var option = _writeChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;

            // Default BLE ATT payload ceiling of 20 bytes guarantees compatibility across all adapters.
            const int chunkSize = 20;
            for (var offset = 0; offset < data.Length; offset += chunkSize)
            {
                var slice = data.Slice(offset, Math.Min(chunkSize, data.Length - offset)).ToArray();
                var status = _writeChar.WriteValueAsync(slice.AsBuffer(), option).AsTask().GetAwaiter().GetResult();
                if (status != GattCommunicationStatus.Success)
                    throw new IOException($"蓝牙写入失败：{status}");
            }
        }

        public int Read(Span<byte> buffer, TimeSpan timeout)
        {
            if (buffer.Length == 0)
                return 0;

            lock (_lock)
            {
                if (_rxQueue.Count > 0)
                    return DrainLocked(buffer);
                _rxReady.Reset();
            }

            if (!_rxReady.Wait(timeout))
                return 0;

            lock (_lock)
                return DrainLocked(buffer);
        }

        public void DiscardInput()
        {
            lock (_lock)
            {
                _rxQueue.Clear();
                _rxReady.Reset();
            }
        }

        public void Dispose()
        {
            _notifyChar?.ValueChanged -= OnValueChanged;
            _service?.Dispose();
            _device.Dispose();
            _rxReady.Dispose();
        }

        private int DrainLocked(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, _rxQueue.Count);
            for (var i = 0; i < count; i++)
                buffer[i] = _rxQueue.Dequeue();
            if (_rxQueue.Count == 0)
                _rxReady.Reset();
            return count;
        }

        private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            var bytes = args.CharacteristicValue.ToArray();
            if (bytes.Length == 0)
                return;

            lock (_lock)
            {
                foreach (var b in bytes)
                    _rxQueue.Enqueue(b);
                _rxReady.Set();
            }
        }

        private static (GattDeviceService Service, GattCharacteristic Write, GattCharacteristic Notify) ResolveUartPair(
            BluetoothLEDevice device)
        {
            var services = device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask().GetAwaiter().GetResult();
            if (services.Status != GattCommunicationStatus.Success)
                throw new IOException($"枚举蓝牙 GATT 服务失败：{services.Status}");

            foreach (var (svcUuid, writeUuid, notifyUuid) in new[]
            {
                (UartServiceUuid, UartWriteUuid, UartNotifyUuid),
                (NusServiceUuid, NusWriteUuid, NusNotifyUuid),
            })
            {
                var service = services.Services.FirstOrDefault(s => s.Uuid == svcUuid);
                if (service is null)
                    continue;

                var chars = service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask().GetAwaiter().GetResult();
                if (chars.Status != GattCommunicationStatus.Success)
                    continue;

                var write = chars.Characteristics.FirstOrDefault(c => c.Uuid == writeUuid);
                var notify = chars.Characteristics.FirstOrDefault(c => c.Uuid == notifyUuid);
                if (write is not null && notify is not null)
                    return (service, write, notify);

                service.Dispose();
            }

            throw new IOException("未找到支持的 BLE 串口服务（0000FF00 或 6E400001）。");
        }
    }
}
