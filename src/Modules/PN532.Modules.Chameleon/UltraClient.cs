using System.Buffers.Binary;
using PN532.Contracts;
using PN532.Platform.Serial;

namespace PN532.Modules.Chameleon;

/// <summary>ChameleonUltra / SuperCard binary LRC client and service.</summary>
internal sealed class UltraClient(ISerialStream stream)
{
    private const int TimeoutMs = 1500;

    public byte[] Transact(ushort command, ReadOnlySpan<byte> payload = default)
    {
        stream.DiscardInput();
        stream.Write(UltraFrame.Encode(command, 0, payload));
        var deadline = Environment.TickCount64 + TimeoutMs;

        var header = new byte[9];
        for (var i = 0; i < header.Length; i++)
            header[i] = stream.ReadByte(deadline);

        if (header[0] != UltraFrame.Sof0 || header[1] != UltraFrame.Sof1)
            throw new LinkException("ChameleonUltra 帧头错误。");
        if (UltraFrame.ComputeLrc(header.AsSpan(2, 6)) != header[8])
            throw new LinkException("ChameleonUltra 帧头 LRC 校验失败。");

        var len = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6, 2));
        var full = new byte[10 + len];
        header.CopyTo(full, 0);
        for (var i = 0; i < len + 1; i++)
            full[9 + i] = stream.ReadByte(deadline);

        if (!UltraFrame.TryDecode(full, out var respCmd, out var status, out var respPayload) || respCmd != command)
            throw new LinkException("ChameleonUltra 响应校验失败。");
        if (status != 0 && status != 0x68)
            throw new DeviceException($"ChameleonUltra 返回错误状态：0x{status:X4}");
        return respPayload;
    }
}

internal sealed class UltraService(ISerialPorts ports, IPortOwnership ownership) : IUltraService
{
    private readonly DeviceSession<UltraClient> _session = new(ports, ownership, "ChameleonUltra");

    public string? Port => _session.Port;

    public IReadOnlyList<string> PortNames() => _session.PortNames();

    public Task<string> ConnectAsync(string port, CancellationToken cancel) =>
        _session.ConnectAsync(port, 115200, controlLines: false, (stream, token) =>
        {
            token.ThrowIfCancellationRequested();
            var client = new UltraClient(stream);
            var ver = client.Transact(UltraFrame.CmdGetAppVersion);
            var label = ver.Length >= 2 ? $"ChameleonUltra 固件 {ver[0]}.{ver[1]}" : "ChameleonUltra";
            return (client, label);
        }, cancel);

    public void Disconnect() => _session.Disconnect();

    public Task<UltraBatteryInfo> GetBatteryAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        var data = client.Transact(UltraFrame.CmdGetBatInfo);
        if (data.Length < 3)
            throw new LinkException("电量响应过短。");
        return new UltraBatteryInfo(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0, 2)), data[2]);
    });

    public Task<int> GetActiveSlotAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        var data = client.Transact(UltraFrame.CmdGetActiveSlot);
        return data.Length >= 1 ? data[0] + 1 : throw new LinkException("卡槽响应过短。");
    });

    public Task SetActiveSlotAsync(int slot, CancellationToken cancel) => _session.RunAsync(client =>
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slot, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(slot, 8);
        cancel.ThrowIfCancellationRequested();
        _ = client.Transact(UltraFrame.CmdSetActiveSlot, [(byte)(slot - 1)]);
        return true;
    });

    public Task<byte[]> ReadMf1BlockAsync(byte block, CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        var data = client.Transact(UltraFrame.CmdMf1ReadEmuBlockData, [block, 1]);
        return data.Length >= 16 ? data[..16] : throw new LinkException("MF1 模拟块响应过短。");
    });

    public Task WriteMf1BlockAsync(byte block, ReadOnlyMemory<byte> data16, CancellationToken cancel) => _session.RunAsync(client =>
    {
        if (data16.Length != 16)
            throw new DeviceException("块数据必须为 16 字节。");
        cancel.ThrowIfCancellationRequested();
        byte[] payload = [block, .. data16.Span];
        _ = client.Transact(UltraFrame.CmdMf1WriteEmuBlockData, payload);
        return true;
    });

    public Task<byte[]> GetLfIdAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        return client.Transact(UltraFrame.CmdLfGetEmuId);
    });

    public Task SetLfIdAsync(ReadOnlyMemory<byte> id5, CancellationToken cancel) => _session.RunAsync(client =>
    {
        if (id5.Length != 5)
            throw new DeviceException("EM410x ID 必须为 5 字节。");
        cancel.ThrowIfCancellationRequested();
        _ = client.Transact(UltraFrame.CmdLfSetEmuId, id5.Span);
        return true;
    });

    public Task<byte[]> GetChipIdAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        return client.Transact(UltraFrame.CmdGetDeviceChipId);
    });

    public Task<int> GetActiveGroupAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        var data = client.Transact(UltraFrame.CmdGetActiveGroup);
        return data.Length > 0 ? data[0] : 0;
    });

    public Task SetActiveGroupAsync(int group, CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        _ = client.Transact(UltraFrame.CmdSetActiveGroup, [(byte)group]);
        return true;
    });

    public Task<string> GetSlotNicknameAsync(int slot, int senseType, CancellationToken cancel) => _session.RunAsync(client =>
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slot, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(slot, 8);
        cancel.ThrowIfCancellationRequested();
        var data = client.Transact(UltraFrame.CmdGetSlotNickName, [(byte)(slot - 1), (byte)senseType]);
        return System.Text.Encoding.UTF8.GetString(data).TrimEnd('\0');
    });

    public Task SetSlotNicknameAsync(int slot, int senseType, string nickname, CancellationToken cancel) => _session.RunAsync(client =>
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slot, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(slot, 8);
        cancel.ThrowIfCancellationRequested();
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(nickname ?? string.Empty);
        byte[] payload = [(byte)(slot - 1), (byte)senseType, .. nameBytes];
        _ = client.Transact(UltraFrame.CmdSetSlotNickName, payload);
        return true;
    });

    public Task DeleteSlotNicknameAsync(int slot, int senseType, CancellationToken cancel) => _session.RunAsync(client =>
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slot, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(slot, 8);
        cancel.ThrowIfCancellationRequested();
        _ = client.Transact(UltraFrame.CmdDeleteSlotNickName, [(byte)(slot - 1), (byte)senseType]);
        return true;
    });

    public Task<byte> GetAnimationAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        var data = client.Transact(UltraFrame.CmdGetAnimation);
        return data.Length > 0 ? data[0] : (byte)0;
    });

    public Task SetAnimationAsync(byte mode, CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        _ = client.Transact(UltraFrame.CmdSetAnimation, [mode]);
        return true;
    });

    public Task<byte> GetButtonConfigAsync(int button, bool longPress, CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        var cmd = longPress ? UltraFrame.CmdGetButtonLongPressConfig : UltraFrame.CmdGetButtonPressConfig;
        var data = client.Transact(cmd, [(byte)button]);
        return data.Length > 0 ? data[0] : (byte)0;
    });

    public Task SetButtonConfigAsync(int button, bool longPress, byte action, CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        var cmd = longPress ? UltraFrame.CmdSetButtonLongPressConfig : UltraFrame.CmdSetButtonPressConfig;
        _ = client.Transact(cmd, [(byte)button, action]);
        return true;
    });

    public Task SaveSettingsAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        _ = client.Transact(UltraFrame.CmdDeviceSaveSettings);
        return true;
    });

    public Task ResetSettingsAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        _ = client.Transact(UltraFrame.CmdDeviceResetSettings);
        return true;
    });

    public Task WipeFdsAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        _ = client.Transact(UltraFrame.CmdWipeFds);
        return true;
    });

    public Task EnterBootloaderAsync(CancellationToken cancel) => _session.RunAsync(client =>
    {
        cancel.ThrowIfCancellationRequested();
        _ = client.Transact(UltraFrame.CmdDeviceEnterBootloader);
        return true;
    });

    public void Dispose() => _session.Dispose();
}
