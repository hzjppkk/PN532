using PN532.Core.Cards;

namespace PN532.Contracts;

/// <summary>Exclusive ownership of physical ports across modules.</summary>
public interface IPortOwnership
{
    /// <summary>Null when the port is held; <paramref name="holder"/> then names the owner. Dispose to release.</summary>
    IDisposable? TryAcquire(string port, string owner, out string? holder);
}

/// <summary>A device operation failed; the message is meant for the user.</summary>
public class DeviceException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Progress in completed units of a known total.</summary>
public readonly record struct DeviceProgress(int Done, int Total, string Stage);

/// <summary>A selected ISO14443A card.</summary>
public sealed record CardTarget(IReadOnlyList<byte> Uid, byte Sak, ushort Atqa)
{
    public string UidText => Convert.ToHexString([.. Uid]);

    /// <summary>MIFARE Classic geometry implied by SAK, or null for other card types. 17/18 sectors cannot be detected.</summary>
    public CardLayout? Layout => Sak switch
    {
        0x09 => CardLayout.Containing(4),
        0x08 or 0x88 => CardLayout.Containing(15),
        0x18 => CardLayout.Containing(39),
        _ => null,
    };
}

public enum ReadStrategy
{
    Auto,
    AutoWithNested,
    KnownKeysOnly,
    Gen1aBackdoorOnly,
}

public enum CardEncryptionState
{
    Complete,
    Gen1aBackdoor,
    HalfEncrypted,
    HardnestedRequired,
    FullyEncrypted,
}

/// <param name="Image">Bytes that were not read or not proven stay unknown.</param>
/// <param name="IncompleteSectors">Sectors with at least one unknown byte.</param>
/// <param name="Problem">Why the read stopped early, or null when every sector was attempted.</param>
public sealed record CardReadResult(
    CardTarget Target,
    CardImage Image,
    IReadOnlyList<int> IncompleteSectors,
    string? Problem,
    CardEncryptionState EncryptionState = CardEncryptionState.Complete);

public enum WriteMode
{
    Normal,
    Gen1aBackdoor,
    Gdm,
}

public enum ValueBlockOp : byte
{
    Decrement = 0xC0,
    Increment = 0xC1,
    Restore = 0xC2,
}

public sealed record NtagInfo(byte[] Version8, byte[] Signature32);

public sealed record CardWriteOptions(
    WriteMode Mode,
    bool WriteBlock0 = false,
    bool WriteTrailers = false,
    int? SingleSector = null,
    bool VerifyAfterWrite = true);

public sealed record NtagImage(CardTarget Target, string TypeName, byte[] Data);

public sealed record Iso14443BInfo(byte[] Pupi, byte[] PhysicalId)
{
    public string PupiText => Convert.ToHexString(Pupi);
    public string PhysicalIdText => Convert.ToHexString(PhysicalId);
}

public sealed record CardWriteResult(
    CardTarget Target,
    int WrittenBlocks,
    IReadOnlyList<int> FailedBlocks,
    IReadOnlyList<int> MismatchedBlocks,
    string? Problem)
{
    public bool Succeeded => Problem is null && FailedBlocks.Count == 0 && MismatchedBlocks.Count == 0;
}

/// <summary>Reader role of the device. One operation at a time.</summary>
public interface IReaderService : IDisposable
{
    IReadOnlyList<string> PortNames();

    /// <summary>Connected port, or null.</summary>
    string? Port { get; }

    /// <returns>Firmware description.</returns>
    Task<string> ConnectAsync(string port, CancellationToken cancel);

    void Disconnect();

    /// <summary>Null when no card is in the field.</summary>
    Task<CardTarget?> DetectAsync(CancellationToken cancel);

    Task<bool> DetectGen1aAsync(CancellationToken cancel);

    /// <param name="keys">6-byte candidate keys, tried as both A and B.</param>
    /// <param name="layout">Overrides the layout implied by SAK.</param>
    Task<CardReadResult> ReadAsync(IReadOnlyList<byte[]> keys, CardLayout? layout, IProgress<DeviceProgress>? progress,
        CancellationToken cancel);

    Task<CardReadResult> ReadSmartAsync(IReadOnlyList<byte[]> keys, CardLayout? layout, ReadStrategy strategy,
        IProgress<DeviceProgress>? progress, CancellationToken cancel);

    Task<CardWriteResult> WriteAsync(CardImage image, IReadOnlyList<byte[]> keys, CardWriteOptions options,
        IProgress<DeviceProgress>? progress, CancellationToken cancel);

    Task<CardWriteResult> FormatAsync(IReadOnlyList<byte[]> keys, CardLayout? layout, bool includeBlock0,
        IProgress<DeviceProgress>? progress, CancellationToken cancel);

    Task<CardWriteResult> WriteUidAsync(ReadOnlyMemory<byte> block0, IReadOnlyList<byte[]> keys, WriteMode mode,
        CancellationToken cancel);

    Task<NtagImage> ReadNtagAsync(byte[]? password4, IProgress<DeviceProgress>? progress, CancellationToken cancel);

    Task<int> WriteNtagAsync(ReadOnlyMemory<byte> data, byte[]? password4, IProgress<DeviceProgress>? progress,
        CancellationToken cancel);

    Task<Iso14443BInfo?> ReadIso14443BIdAsync(CancellationToken cancel);

    int BaudRate { get; }

    Task<string> SetBaudRateAsync(int baudRate, CancellationToken cancel);

    Task<LowFrequencyCard?> ReadLowFrequencyIdAsync(CancellationToken cancel);

    Task<bool> WriteLowFrequencyIdAsync(ReadOnlyMemory<byte> id4, byte mode, CancellationToken cancel);

    Task<LowFrequencyCard?> ReadLowFrequencyHidAsync(CancellationToken cancel);

    Task SetLowPowerModeAsync(CancellationToken cancel);

    Task<bool> DetectGdmAsync(CancellationToken cancel);

    Task<bool> UnlockFuidAsync(CancellationToken cancel);

    Task<bool> LockUfuidAsync(CancellationToken cancel);

    Task<bool> WriteLowFrequencyHidAsync(ReadOnlyMemory<byte> payload, CancellationToken cancel);

    Task<PrngReport> DiagnosePrngAsync(IReadOnlyList<byte[]> keys, CancellationToken cancel);

    Task<bool> OperateValueBlockAsync(int block, ValueBlockOp op, int amount, byte[] key6, bool isKeyB, CancellationToken cancel);

    Task<NtagInfo?> GetNtagInfoAsync(CancellationToken cancel);

    Task<bool> ConfigureNtagPasswordAsync(byte[] password4, byte[] pack2, byte auth0, bool readProtect, CancellationToken cancel);
}

public enum PrngState
{
    Unknown,
    WeakPrng,
    StaticNonce,
    HardenedPrng,
}

public sealed record PrngReport(PrngState State, int? MedianDistance, string Summary);

public sealed record LowFrequencyCard(string Kind, byte[] RawBytes)
{
    public string HexText => Convert.ToHexString(RawBytes);
}

public sealed record SlotInfo(int Slot, string Uid, string Config, int MemorySize);

/// <param name="MismatchedBlocks">Blocks that differ in the data downloaded after the upload.</param>
public sealed record UploadResult(IReadOnlyList<int> MismatchedBlocks)
{
    public bool Verified => MismatchedBlocks.Count == 0;
}

/// <summary>Chameleon GP emulation role of the device. One operation at a time.</summary>
public interface IChameleonService : IDisposable
{
    /// <summary>Slots are numbered 1..SlotCount.</summary>
    int SlotCount { get; }

    IReadOnlyList<string> PortNames();

    string? Port { get; }

    /// <returns>Firmware description.</returns>
    Task<string> ConnectAsync(string port, CancellationToken cancel);

    void Disconnect();

    /// <summary>Selects the slot (it becomes the active one) and queries it.</summary>
    Task<SlotInfo> QuerySlotAsync(int slot, CancellationToken cancel);

    /// <summary>Overwrites the slot, stores it and verifies by downloading. Requires a complete 1K or 4K image.</summary>
    Task<UploadResult> UploadAsync(int slot, CardImage image, IProgress<DeviceProgress>? progress, CancellationToken cancel);

    Task<CardImage> DownloadAsync(int slot, IProgress<DeviceProgress>? progress, CancellationToken cancel);

    Task<ChameleonDetectionResult> ReadDetectionAndRecoverKeysAsync(
        uint uid32,
        IProgress<DeviceProgress>? progress,
        CancellationToken cancel);

    Task ClearDetectionAsync(CancellationToken cancel);

    Task<string> QueryGroupAsync(CancellationToken cancel);

    Task SetGroupAsync(int group, CancellationToken cancel);

    Task SetSakModeAsync(bool enabled, CancellationToken cancel);

    Task SetUidModeAsync(bool enabled, CancellationToken cancel);

    Task IdentifyAsync(CancellationToken cancel);

    Task ClearSlotAsync(int slot, CancellationToken cancel);

    Task ConfigureSlotAsync(int slot, string config, string? uidHex, CancellationToken cancel);

    Task ResetAsync(CancellationToken cancel);

    Task<string> QueryRssiAsync(CancellationToken cancel);

    Task SetButtonAsync(string buttonName, string action, CancellationToken cancel);

    Task<string> SendRawCommandAsync(string command, CancellationToken cancel);
}

public sealed record UltraBatteryInfo(ushort VoltageMv, byte Percent);

/// <summary>ChameleonUltra / SuperCard binary LRC protocol service.</summary>
public interface IUltraService : IDisposable
{
    IReadOnlyList<string> PortNames();
    string? Port { get; }
    Task<string> ConnectAsync(string port, CancellationToken cancel);
    void Disconnect();
    Task<UltraBatteryInfo> GetBatteryAsync(CancellationToken cancel);
    Task<int> GetActiveSlotAsync(CancellationToken cancel);
    Task SetActiveSlotAsync(int slot, CancellationToken cancel);
    Task<byte[]> ReadMf1BlockAsync(byte block, CancellationToken cancel);
    Task WriteMf1BlockAsync(byte block, ReadOnlyMemory<byte> data16, CancellationToken cancel);
    Task<byte[]> GetLfIdAsync(CancellationToken cancel);
    Task SetLfIdAsync(ReadOnlyMemory<byte> id5, CancellationToken cancel);
    Task<byte[]> GetChipIdAsync(CancellationToken cancel);
    Task<int> GetActiveGroupAsync(CancellationToken cancel);
    Task SetActiveGroupAsync(int group, CancellationToken cancel);
    Task<string> GetSlotNicknameAsync(int slot, int senseType, CancellationToken cancel);
    Task SetSlotNicknameAsync(int slot, int senseType, string nickname, CancellationToken cancel);
    Task DeleteSlotNicknameAsync(int slot, int senseType, CancellationToken cancel);
    Task<byte> GetAnimationAsync(CancellationToken cancel);
    Task SetAnimationAsync(byte mode, CancellationToken cancel);
    Task<byte> GetButtonConfigAsync(int button, bool longPress, CancellationToken cancel);
    Task SetButtonConfigAsync(int button, bool longPress, byte action, CancellationToken cancel);
    Task SaveSettingsAsync(CancellationToken cancel);
    Task ResetSettingsAsync(CancellationToken cancel);
    Task WipeFdsAsync(CancellationToken cancel);
    Task EnterBootloaderAsync(CancellationToken cancel);
}

public sealed record RecoveredKey(int Sector, bool IsKeyB, string KeyHex);

public sealed record ChameleonDetectionResult(int RecordCount, IReadOnlyList<RecoveredKey> RecoveredKeys);
