using PN532.Contracts;
using PN532.Core.Cards;
using PN532.Desktop.Hosting;
using PN532.Modules.Chameleon;
using PN532.Modules.Reader;
using PN532.Platform.Serial;
using PN532.Presentation;

namespace PN532.Tests;

/// <summary>Protocol behaviour against simulated devices; not evidence about real hardware.</summary>
[TestClass]
public sealed class DeviceTests
{
    private static readonly byte[][] DefaultKeys = [FakePn532.Repeat(0xFF)];

    private static (IReaderService Reader, IChameleonService Chameleon) Services(ISerialPorts reader, ISerialPorts chameleon)
    {
        var host = new ModuleHost();
        host.Initialize([new ReaderModule(reader, leaveEmulation: true), new ChameleonModule(chameleon)], new HashSet<string>());
        return (host.GetService<IReaderService>()!, host.GetService<IChameleonService>()!);
    }

    private static async Task<CardReadResult> Read(FakePn532 device, params byte[][] keys)
    {
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);
        return await reader.ReadAsync(keys.Length == 0 ? DefaultKeys : keys, null, null, default);
    }

    [TestMethod]
    public async Task TransportConfigurationReadsCompletely()
    {
        var device = new FakePn532();
        var result = await Read(device);

        Assert.IsNull(result.Problem);
        Assert.IsEmpty(result.IncompleteSectors);
        CollectionAssert.AreEqual(device.Card, result.Image.ToBytes());
    }

    [TestMethod]
    public async Task UnprovenKeysAndRefusedSectorsStayUnknown()
    {
        var device = new FakePn532();
        // Access bits 78 77 88: key B is not readable.
        device.SetTrailer(1, FakePn532.Repeat(0xFF), [0x78, 0x77, 0x88, 0x00], FakePn532.Repeat(0xB1));
        device.SetTrailer(2, FakePn532.Repeat(0xA2), [0x78, 0x77, 0x88, 0x00], FakePn532.Repeat(0xB2));

        var result = await Read(device);
        var trailer = result.Image.GetBlock(7);
        Assert.AreEqual((byte)0xFF, trailer[0]);
        Assert.IsNull(trailer[10]);
        Assert.IsTrue(result.Image.GetBlock(8).All(b => b is null));
        CollectionAssert.AreEqual(new[] { 1, 2 }, result.IncompleteSectors.ToArray());
        // The refusals above must not spoil later sectors.
        Assert.IsTrue(result.Image.GetBlock(12).All(b => b.HasValue));

        result = await Read(device, FakePn532.Repeat(0xFF), FakePn532.Repeat(0xB1), FakePn532.Repeat(0xB2));
        Assert.AreEqual((byte)0xB1, result.Image.GetBlock(7)[10]);
        // Key B alone reads sector 2 but cannot prove key A.
        Assert.IsTrue(result.Image.GetBlock(8).All(b => b.HasValue));
        Assert.IsNull(result.Image.GetBlock(11)[0]);
        Assert.AreEqual((byte)0xB2, result.Image.GetBlock(11)[10]);
    }

    [TestMethod]
    public async Task RemovedCardGivesPartialResultAndKeepsSession()
    {
        var device = new FakePn532 { RemoveAfterReads = 6 };
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var result = await reader.ReadAsync(DefaultKeys, null, null, default);

        Assert.IsNotNull(result.Problem);
        Assert.IsTrue(result.Image.GetBlock(0).All(b => b.HasValue));
        Assert.IsTrue(result.Image.GetBlock(8).All(b => b is null));
        Assert.AreEqual("COM7", reader.Port);
    }

    [TestMethod]
    public async Task CancelKeepsTheSessionAndBadFramesCloseIt()
    {
        var device = new FakePn532();
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => reader.ReadAsync(DefaultKeys, null, null, new CancellationToken(canceled: true)));
        Assert.AreEqual("COM7", reader.Port);

        device.CorruptChecksum = true;
        await Assert.ThrowsAsync<DeviceException>(() => reader.DetectAsync(default));
        Assert.IsNull(reader.Port);
        Assert.IsFalse(device.Opened);
    }

    [TestMethod]
    public async Task PortIsHandedOverOnlyAfterRelease()
    {
        var (reader, chameleon) = Services(new FakePn532(), new FakeChameleon());
        await reader.ConnectAsync("COM7", default);

        await Assert.ThrowsExactlyAsync<DeviceException>(() => chameleon.ConnectAsync("COM7", default));
        await Assert.ThrowsExactlyAsync<DeviceException>(() => reader.ConnectAsync("COM7", default));
        Assert.AreEqual("COM7", reader.Port);

        reader.Disconnect();
        await chameleon.ConnectAsync("COM7", default);
        Assert.AreEqual("COM7", chameleon.Port);
    }

    [TestMethod]
    public async Task UploadIsStoredAndVerifiedByDownload()
    {
        var device = new FakeChameleon();
        var chameleon = Services(new FakePn532(), device).Chameleon;
        await chameleon.ConnectAsync("COM7", default);
        // Trailing 0x1A bytes equal the XMODEM padding and must survive.
        var data = Enumerable.Range(0, 1024).Select(i => i > 1000 ? (byte)0x1A : (byte)(i * 7)).ToArray();

        var result = await chameleon.UploadAsync(3, CardImage.FromBytes(data), null, default);

        Assert.IsTrue(result.Verified);
        CollectionAssert.AreEqual(data, device.Slots[2]);
        CollectionAssert.Contains(device.Commands, "STORE");
        CollectionAssert.AreEqual(data, (await chameleon.DownloadAsync(3, null, default)).ToBytes());

        device.CorruptStore = true;
        result = await chameleon.UploadAsync(3, CardImage.FromBytes(data), null, default);
        CollectionAssert.AreEqual(new[] { 1 }, result.MismatchedBlocks.ToArray());
    }

    [TestMethod]
    public async Task IncompleteImageIsRejectedBeforeTouchingTheSlot()
    {
        var device = new FakeChameleon();
        var chameleon = Services(new FakePn532(), device).Chameleon;
        await chameleon.ConnectAsync("COM7", default);
        var sent = device.Commands.Count;

        await Assert.ThrowsExactlyAsync<DeviceException>(
            () => chameleon.UploadAsync(1, CardImage.Unknown(CardLayout.Containing(15)!), null, default));

        Assert.AreEqual(sent, device.Commands.Count);
    }

    [TestMethod]
    public void KeyListIsValidatedAndDeduplicated()
    {
        var keys = ReaderViewModel.ParseKeys("# comment\r\nffffffffffff\nFFFFFFFFFFFF\r\n\r\nA0A1A2A3A4A5");
        Assert.AreEqual(2, keys.Count);
        Assert.ThrowsExactly<DeviceException>(() => ReaderViewModel.ParseKeys("FFFF"));
    }

    [TestMethod]
    public async Task NormalWriteUpdatesSectorAndTrailerThenVerifiesWithNewKeys()
    {
        var device = new FakePn532();
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var image = CardChecks.CreateBlankImage(CardLayout.Containing(15)!);
        var dataBlock = Enumerable.Repeat((byte)0x5A, 16).Select(b => (byte?)b).ToArray();
        var newTrailer = new byte?[]
        {
            0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5,
            0x78, 0x77, 0x88, 0x00,
            0xB0, 0xB1, 0xB2, 0xB3, 0xB4, 0xB5,
        };
        image = image.WithBlock(4, dataBlock).WithBlock(7, newTrailer);

        var options = new CardWriteOptions(WriteMode.Normal, WriteBlock0: false, WriteTrailers: true, SingleSector: 1);
        var result = await reader.WriteAsync(image, DefaultKeys, options, null, default);

        Assert.IsTrue(result.Succeeded, result.Problem);
        Assert.AreEqual(4, result.WrittenBlocks);
        Assert.IsTrue(device.Card.AsSpan(4 * 16, 16).SequenceEqual(Enumerable.Repeat((byte)0x5A, 16).ToArray()));
        Assert.AreEqual((byte)0xA0, device.Card[7 * 16]);
        Assert.AreEqual((byte)0xB5, device.Card[7 * 16 + 15]);
    }

    [TestMethod]
    public async Task InvalidBccOrAccessBitsAreRejectedBeforeWriting()
    {
        var device = new FakePn532 { SupportsGen1a = true };
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var badBcc = CardChecks.CreateBlankImage(CardLayout.Containing(15)!);
        var b0 = new byte?[] { 0x11, 0x22, 0x33, 0x44, 0x00, 0x08, 0x04, 0x00, 0, 0, 0, 0, 0, 0, 0, 0 };
        badBcc = badBcc.WithBlock(0, b0);
        await Assert.ThrowsExactlyAsync<DeviceException>(() => reader.WriteAsync(
            badBcc, DefaultKeys, new CardWriteOptions(WriteMode.Gen1aBackdoor, WriteBlock0: true), null, default));

        var badTrailer = CardChecks.CreateBlankImage(CardLayout.Containing(15)!);
        badTrailer = badTrailer.WithBlock(7, Enumerable.Repeat((byte?)0x00, 16).ToArray());
        await Assert.ThrowsExactlyAsync<DeviceException>(() => reader.WriteAsync(
            badTrailer, DefaultKeys, new CardWriteOptions(WriteMode.Normal, WriteTrailers: true, SingleSector: 1), null, default));
    }

    [TestMethod]
    public async Task Gen1aDetectWriteUidAndFormatWork()
    {
        var device = new FakePn532 { SupportsGen1a = false };
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        Assert.IsFalse(await reader.DetectGen1aAsync(default));

        device.SupportsGen1a = true;
        Assert.IsTrue(await reader.DetectGen1aAsync(default));

        var block0 = CardChecks.FixBlock0Bcc([0x12, 0x34, 0x56, 0x78, 0x00, 0x08, 0x04, 0x00, 1, 2, 3, 4, 5, 6, 7, 8]);
        var uidResult = await reader.WriteUidAsync(block0, DefaultKeys, WriteMode.Gen1aBackdoor, default);
        Assert.IsTrue(uidResult.Succeeded);
        CollectionAssert.AreEqual(block0, device.Card.AsSpan(0, 16).ToArray());

        var formatResult = await reader.FormatAsync(DefaultKeys, CardLayout.Containing(15), includeBlock0: false, null, default);
        Assert.IsTrue(formatResult.Succeeded);
        // Block 0 must remain intact when includeBlock0 is false, while block 4 is zeroed.
        CollectionAssert.AreEqual(block0, device.Card.AsSpan(0, 16).ToArray());
        Assert.IsTrue(device.Card.AsSpan(4 * 16, 16).ToArray().All(b => b == 0));
    }

    [TestMethod]
    public async Task SmartReadUsesGen1aBackdoorWithoutKeys()
    {
        var device = new FakePn532 { SupportsGen1a = true };
        device.SetTrailer(0, FakePn532.Repeat(0xA1), [0xFF, 0x07, 0x80, 0x69], FakePn532.Repeat(0xB1));
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var result = await reader.ReadSmartAsync([], null, ReadStrategy.Auto, null, default);
        Assert.AreEqual(CardEncryptionState.Gen1aBackdoor, result.EncryptionState);
        Assert.IsEmpty(result.IncompleteSectors);
        CollectionAssert.AreEqual(device.Card, result.Image.ToBytes());
    }

    [TestMethod]
    public async Task SmartReadFallsBackToKnownKeysAndClassifiesEncryption()
    {
        var device = new FakePn532 { SupportsGen1a = false };
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var complete = await reader.ReadSmartAsync(DefaultKeys, null, ReadStrategy.Auto, null, default);
        Assert.AreEqual(CardEncryptionState.Complete, complete.EncryptionState);

        device.SetTrailer(1, FakePn532.Repeat(0xA1), [0x78, 0x77, 0x88, 0x00], FakePn532.Repeat(0xB1));
        var half = await reader.ReadSmartAsync(DefaultKeys, null, ReadStrategy.Auto, null, default);
        Assert.AreEqual(CardEncryptionState.HalfEncrypted, half.EncryptionState);
        CollectionAssert.AreEqual(new[] { 1 }, half.IncompleteSectors.ToArray());

        var full = await reader.ReadSmartAsync([FakePn532.Repeat(0x99)], null, ReadStrategy.Auto, null, default);
        Assert.AreEqual(CardEncryptionState.FullyEncrypted, full.EncryptionState);
        Assert.AreEqual(16, full.IncompleteSectors.Count);
    }

    [TestMethod]
    public async Task NestedAttackRecoversUnknownSectorKeysOnHalfEncryptedCard()
    {
        var device = new FakePn532 { SupportsGen1a = false, WeakPrng = true, NestedDistance = 160 };
        device.SetTrailer(1, [0x11, 0x22, 0x33, 0x44, 0x55, 0x66], [0x78, 0x77, 0x88, 0x00], [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF]);
        device.SetTrailer(2, [0xDE, 0xAD, 0xBE, 0xEF, 0x12, 0x34], [0x78, 0x77, 0x88, 0x00], [0x65, 0x43, 0x21, 0x0F, 0xED, 0xCB]);

        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var result = await reader.ReadSmartAsync(DefaultKeys, null, ReadStrategy.AutoWithNested, null, default);
        Assert.AreEqual(CardEncryptionState.Complete, result.EncryptionState);
        Assert.IsEmpty(result.IncompleteSectors);
        CollectionAssert.AreEqual(device.Card, result.Image.ToBytes());
    }

    [TestMethod]
    public async Task NestedAttackDetectsHardenedPrngCard()
    {
        var device = new FakePn532 { SupportsGen1a = false, WeakPrng = false };
        device.SetTrailer(1, [0x11, 0x22, 0x33, 0x44, 0x55, 0x66], [0x78, 0x77, 0x88, 0x00], [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF]);

        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var result = await reader.ReadSmartAsync(DefaultKeys, null, ReadStrategy.AutoWithNested, null, default);
        Assert.AreEqual(CardEncryptionState.HardnestedRequired, result.EncryptionState);
    }

    [TestMethod]
    public async Task NtagReadWriteAndIso14443BIdWork()
    {
        var device = new FakePn532
        {
            NtagMode = true,
            NtagPassword = [0x12, 0x34, 0x56, 0x78],
            TypeBPupi = [0xAA, 0xBB, 0xCC, 0xDD],
        };
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var toWrite = new byte[180];
        toWrite[14] = 0x12;
        for (var i = 16; i < toWrite.Length; i++)
            toWrite[i] = (byte)(i & 0xFF);

        var pagesWritten = await reader.WriteNtagAsync(toWrite, [0x12, 0x34, 0x56, 0x78], null, default);
        Assert.AreEqual(41, pagesWritten);

        var ntag = await reader.ReadNtagAsync([0x12, 0x34, 0x56, 0x78], null, default);
        Assert.AreEqual("NTAG213", ntag.TypeName);
        CollectionAssert.AreEqual(toWrite, ntag.Data);

        var idB = await reader.ReadIso14443BIdAsync(default);
        Assert.IsNotNull(idB);
        Assert.AreEqual("AABBCCDD", idB.PupiText);
        Assert.AreEqual("0102030405060708", idB.PhysicalIdText);
    }

    [TestMethod]
    public async Task BaudRateSwitchesTo921600AndKeepsWorking()
    {
        var device = new FakePn532();
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);
        Assert.AreEqual(115200, reader.BaudRate);

        var fw = await reader.SetBaudRateAsync(921600, default);
        Assert.AreEqual(921600, reader.BaudRate);
        Assert.AreEqual(921600, device.OpenedBaudRate);
        Assert.AreEqual(921600, device.ChipBaudRate);
        StringAssert.Contains(fw, "PN532");

        var card = await reader.DetectAsync(default);
        Assert.IsNotNull(card);
        Assert.AreEqual("DEADBEEF", card.UidText);
    }

    [TestMethod]
    public async Task NestedAttackReusesRecoveredKeyAcrossSharedSectors()
    {
        var device = new FakePn532 { SupportsGen1a = false, WeakPrng = true, NestedDistance = 160 };
        byte[] sharedKey = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66];
        for (var sector = 1; sector <= 3; sector++)
            device.SetTrailer(sector, sharedKey, [0x78, 0x77, 0x88, 0x00], sharedKey);

        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var result = await reader.ReadSmartAsync(DefaultKeys, null, ReadStrategy.AutoWithNested, null, default);
        Assert.AreEqual(CardEncryptionState.Complete, result.EncryptionState);
        Assert.IsEmpty(result.IncompleteSectors);
        CollectionAssert.AreEqual(device.Card, result.Image.ToBytes());
        Assert.IsTrue(device.RawTransceiveCount <= 35, $"Expected <= 35 raw transceives with key reuse, actual: {device.RawTransceiveCount}");
    }

    [TestMethod]
    public void OfflineMfkey32RecoversKeyFromTwoAuthPairs()
    {
        const uint uid32 = 0xDEADBEEFu;
        const ulong expectedKey = 0xA0B1C2D3E4F5UL;

        static (uint Nt, uint NrEnc, uint ArEnc) MakeExchange(uint nt, uint nrPlain)
        {
            var pcs = new Crapto1Sharp.Crypto1State(expectedKey);
            Crapto1Sharp.Crypto1.Crypto1Word(ref pcs, nt ^ uid32, false);
            var nrEnc = nrPlain ^ Crapto1Sharp.Crypto1.Crypto1Word(ref pcs, nrPlain, false);
            var arEnc = Crapto1Sharp.Crypto1.PrngSuccessor(nt, 64) ^ Crapto1Sharp.Crypto1.Crypto1Word(ref pcs, 0, false);
            return (nt, nrEnc, arEnc);
        }

        var first = MakeExchange(0x11223344u, 0x55667788u);
        var second = MakeExchange(0x88776655u, 0x12345678u);

        var recovered = PN532.Modules.Reader.OfflineMfkey.RecoverKey32(
            uid32,
            first.Nt, first.NrEnc, first.ArEnc,
            second.Nt, second.NrEnc, second.ArEnc);

        Assert.AreEqual(expectedKey, recovered);
    }

    [TestMethod]
    public async Task SmartReadRecoversFullyEncryptedCardViaFm11rf08sBackdoor()
    {
        var device = new FakePn532
        {
            SupportsGen1a = false,
            WeakPrng = false,
            Fm11rf08sBackdoorKey = 0xA31667A8CEC1UL,
        };
        for (var sector = 0; sector < 16; sector++)
            device.SetTrailer(sector, [0x99, 0x88, 0x77, 0x66, 0x55, 0x44], [0x78, 0x77, 0x88, 0x00], [0x11, 0x22, 0x33, 0x44, 0x55, 0x66]);

        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var result = await reader.ReadSmartAsync(DefaultKeys, null, ReadStrategy.AutoWithNested, null, default);
        Assert.AreEqual(CardEncryptionState.Complete, result.EncryptionState);
        Assert.IsEmpty(result.IncompleteSectors);
        CollectionAssert.AreEqual(device.Card, result.Image.ToBytes());
    }

    [TestMethod]
    public void GdmDetectFuidUnlockAndUfuidLockWork()
    {
        var device = new FakePn532
        {
            SupportsGen1a = true,
            SupportsGdm = true,
            SupportsFuid = true,
            SupportsUfuidLock = true,
        };
        device.Open("COM7", 115200, false);
        var chip = new PN532.Modules.Reader.Pn532(device);
        chip.Initialize(false, default);

        Assert.IsFalse(chip.SupportsMcuFastCheck());
        Assert.IsNotNull(chip.SelectCard());
        Assert.IsTrue(chip.DetectGdm());
        Assert.IsTrue(chip.UnlockFuid());
        Assert.IsTrue(chip.LockUfuid());
    }

    [TestMethod]
    public async Task ChameleonDetectionRecoversKeyOffline()
    {
        const uint uid32 = 0xDEADBEEFu;
        const ulong expectedKey = 0xA0B1C2D3E4F5UL;

        static byte[] MakeRecord(byte block, byte authType, uint nt, uint nrPlain)
        {
            var pcs = new Crapto1Sharp.Crypto1State(expectedKey);
            Crapto1Sharp.Crypto1.Crypto1Word(ref pcs, nt ^ uid32, false);
            var nrEnc = nrPlain ^ Crapto1Sharp.Crypto1.Crypto1Word(ref pcs, nrPlain, false);
            var arEnc = Crapto1Sharp.Crypto1.PrngSuccessor(nt, 64) ^ Crapto1Sharp.Crypto1.Crypto1Word(ref pcs, 0, false);

            var frame = new byte[33];
            frame[5] = 1;
            frame[6] = 1;
            frame[7] = authType;
            frame[8] = block;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(9, 4), nt);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(17, 4), nrEnc);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(21, 4), arEnc);
            return frame;
        }

        var chameleonDevice = new FakeChameleon
        {
            DetectionData =
            [
                .. MakeRecord(4, 0x60, 0x11223344u, 0x55667788u),
                .. MakeRecord(4, 0x60, 0x88776655u, 0x12345678u),
            ],
        };

        var chameleon = Services(new FakePn532(), chameleonDevice).Chameleon;
        await chameleon.ConnectAsync("COM7", default);

        var result = await chameleon.ReadDetectionAndRecoverKeysAsync(uid32, null, default);
        Assert.AreEqual(2, result.RecordCount);
        Assert.AreEqual(1, result.RecoveredKeys.Count);
        Assert.AreEqual(1, result.RecoveredKeys[0].Sector);
        Assert.IsFalse(result.RecoveredKeys[0].IsKeyB);
        Assert.AreEqual("A0B1C2D3E4F5", result.RecoveredKeys[0].KeyHex);

        await chameleon.ClearDetectionAsync(default);
        Assert.IsEmpty(chameleonDevice.DetectionData);
    }

    [TestMethod]
    public void UltraFrameEncodeDecodeAndRejectBadLrc()
    {
        var frame = PN532.Modules.Chameleon.UltraFrame.Encode(
            PN532.Modules.Chameleon.UltraFrame.CmdSetActiveSlot,
            0,
            [0x03]);
        Assert.IsTrue(PN532.Modules.Chameleon.UltraFrame.TryDecode(frame, out var cmd, out var status, out var payload));
        Assert.AreEqual(PN532.Modules.Chameleon.UltraFrame.CmdSetActiveSlot, cmd);
        Assert.AreEqual((ushort)0, status);
        CollectionAssert.AreEqual(new byte[] { 0x03 }, payload);

        frame[^1] ^= 0x01;
        Assert.IsFalse(PN532.Modules.Chameleon.UltraFrame.TryDecode(frame, out _, out _, out _));
    }

    [TestMethod]
    public async Task LowFrequencyIdHidAndLowPowerWork()
    {
        var device = new FakePn532();
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var lfId = await reader.ReadLowFrequencyIdAsync(default);
        Assert.IsNotNull(lfId);
        Assert.AreEqual("0123456789", lfId.HexText);

        Assert.IsTrue(await reader.WriteLowFrequencyIdAsync(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, 0, default));
        CollectionAssert.AreEqual(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, device.LastLfIdWrite);

        var lfHid = await reader.ReadLowFrequencyHidAsync(default);
        Assert.IsNotNull(lfHid);
        Assert.AreEqual("1AAABBCC", lfHid.HexText);

        await reader.SetLowPowerModeAsync(default);
        Assert.AreEqual(1, device.PowerDownCount);
    }

    [TestMethod]
    public async Task ChameleonExtendedSettingsAndKeepAliveWork()
    {
        var chameleonDevice = new FakeChameleon();
        var chameleon = Services(new FakePn532(), chameleonDevice).Chameleon;
        await chameleon.ConnectAsync("COM7", default);

        Assert.AreEqual("2", await chameleon.QueryGroupAsync(default));
        await chameleon.SetGroupAsync(3, default);
        await chameleon.SetSakModeAsync(true, default);
        await chameleon.SetUidModeAsync(false, default);

        CollectionAssert.Contains(chameleonDevice.Commands, "GROUPS=3");
        CollectionAssert.Contains(chameleonDevice.Commands, "SAKMODE=1");
        CollectionAssert.Contains(chameleonDevice.Commands, "UIDMODE=0");

        var pn532 = new FakePn532();
        using var session = new PN532.Platform.Serial.DeviceSession<PN532.Modules.Reader.Pn532>(
            pn532, new PN532.Platform.Serial.PortRegistry(), "读卡器");
        await session.ConnectAsync("BLE:LongYan_V1.0 [001122334455]", 115200, false, (stream, token) =>
        {
            var chip = new PN532.Modules.Reader.Pn532(stream);
            return (chip, chip.Initialize(false, token));
        }, default);

        var basePings = pn532.PingCount;
        session.EnableKeepAlive(TimeSpan.FromMilliseconds(30), chip => chip.Ping());
        await Task.Delay(140);
        Assert.IsTrue(pn532.PingCount > basePings, "Keep-alive timer should ping while idle.");
        session.Disconnect();
        var afterDisconnect = pn532.PingCount;
        await Task.Delay(80);
        Assert.AreEqual(afterDisconnect, pn532.PingCount);
    }

    [TestMethod]
    public void GdmAuthAndWriteBlockWork()
    {
        var device = new FakePn532 { SupportsGdm = true };
        device.Open("COM7", 115200, false);
        var chip = new Pn532(device);
        chip.Initialize(false, default);

        var card = chip.SelectCard()!;
        var uid32 = ((uint)card.Uid[0] << 24) | ((uint)card.Uid[1] << 16) | ((uint)card.Uid[2] << 8) | card.Uid[3];
        Assert.IsTrue(chip.AuthenticateGdm(4, false, uid32, 0xFFFFFFFFFFFFUL, out var pcs));
        byte[] payload = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        Assert.IsTrue(chip.WriteBlockGdm(ref pcs, 4, payload));
        chip.RestoreNormalFraming();
        CollectionAssert.AreEqual(payload, device.Card.AsSpan(4 * 16, 16).ToArray());
    }

    [TestMethod]
    public async Task ChameleonGpExtendedCommandsAndRawTerminalWork()
    {
        var chameleonDevice = new FakeChameleon();
        var chameleon = Services(new FakePn532(), chameleonDevice).Chameleon;
        await chameleon.ConnectAsync("COM7", default);

        await chameleon.IdentifyAsync(default);
        await chameleon.ClearSlotAsync(2, default);
        await chameleon.ConfigureSlotAsync(2, "MF_CLASSIC_1K", "AABBCCDD", default);
        var rssi = await chameleon.QueryRssiAsync(default);
        Assert.AreEqual("-45 dBm", rssi);
        await chameleon.SetButtonAsync("RBUTTON", "CYCLE_SLOT", default);
        var raw = await chameleon.SendRawCommandAsync("RSSI?", default);
        StringAssert.Contains(raw, "-45 dBm");
        await chameleon.ResetAsync(default);

        CollectionAssert.Contains(chameleonDevice.Commands, "IDENTIFY");
        CollectionAssert.Contains(chameleonDevice.Commands, "CLEAR");
        CollectionAssert.Contains(chameleonDevice.Commands, "UID=AABBCCDD");
        CollectionAssert.Contains(chameleonDevice.Commands, "RBUTTON=CYCLE_SLOT");
        CollectionAssert.Contains(chameleonDevice.Commands, "RESET");
    }

    [TestMethod]
    public async Task UltraServiceConnectsAndReadsWritesSlotAndLfId()
    {
        var ultraDevice = new FakeUltra();
        var host = new ModuleHost();
        host.Initialize([new ChameleonModule(ultraDevice)], new HashSet<string>());
        var ultra = host.GetService<IUltraService>()!;

        var fw = await ultra.ConnectAsync("COM7", default);
        StringAssert.Contains(fw, "1.4");
        var bat = await ultra.GetBatteryAsync(default);
        Assert.AreEqual((byte)85, bat.Percent);

        await ultra.SetActiveSlotAsync(3, default);
        Assert.AreEqual(3, await ultra.GetActiveSlotAsync(default));

        byte[] blockData = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        await ultra.WriteMf1BlockAsync(4, blockData, default);
        CollectionAssert.AreEqual(blockData, await ultra.ReadMf1BlockAsync(4, default));

        byte[] lf = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE];
        await ultra.SetLfIdAsync(lf, default);
        CollectionAssert.AreEqual(lf, await ultra.GetLfIdAsync(default));
    }

    [TestMethod]
    public async Task StaticNestedRecoversKeyOnStaticNonceCard()
    {
        var device = new FakePn532 { SupportsGen1a = false, WeakPrng = false, StaticNonceMode = true };
        device.SetTrailer(1, [0x11, 0x22, 0x33, 0x44, 0x55, 0x66], [0x78, 0x77, 0x88, 0x00], [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF]);

        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var result = await reader.ReadSmartAsync(DefaultKeys, null, ReadStrategy.AutoWithNested, null, default);
        Assert.AreEqual(CardEncryptionState.Complete, result.EncryptionState);
        Assert.IsEmpty(result.IncompleteSectors);
        CollectionAssert.AreEqual(device.Card, result.Image.ToBytes());
    }

    [TestMethod]
    public async Task PrngDiagnoseClassifiesWeakStaticAndHardenedCards()
    {
        var weak = new FakePn532 { WeakPrng = true };
        var rWeak = Services(weak, new FakeChameleon()).Reader;
        await rWeak.ConnectAsync("COM7", default);
        Assert.AreEqual(PrngState.WeakPrng, (await rWeak.DiagnosePrngAsync(DefaultKeys, default)).State);

        var stat = new FakePn532 { WeakPrng = false, StaticNonceMode = true };
        var rStat = Services(stat, new FakeChameleon()).Reader;
        await rStat.ConnectAsync("COM7", default);
        Assert.AreEqual(PrngState.StaticNonce, (await rStat.DiagnosePrngAsync(DefaultKeys, default)).State);

        var hard = new FakePn532 { WeakPrng = false, StaticNonceMode = false };
        var rHard = Services(hard, new FakeChameleon()).Reader;
        await rHard.ConnectAsync("COM7", default);
        Assert.AreEqual(PrngState.HardenedPrng, (await rHard.DiagnosePrngAsync(DefaultKeys, default)).State);
    }

    [TestMethod]
    public void HardnestedCollectorGathersEncryptedNonces()
    {
        var device = new FakePn532 { WeakPrng = false };
        device.Open("COM7", 115200, false);
        var chip = new Pn532(device);
        chip.Initialize(false, default);
        var card = chip.SelectCard()!;
        var uid32 = ((uint)card.Uid[0] << 24) | ((uint)card.Uid[1] << 16) | ((uint)card.Uid[2] << 8) | card.Uid[3];

        var samples = HardnestedAttack.CollectNonces(chip, 0, false, 0xFFFFFFFFFFFFUL, 4, false, uid32, 3, default);
        Assert.AreEqual(3, samples.Count);
    }

    [TestMethod]
    public async Task UltraServiceExtendedCommandsWork()
    {
        var fake = new FakeUltra();
        var host = new ModuleHost();
        host.Initialize([new ChameleonModule(fake)], new HashSet<string>());
        var service = host.GetService<IUltraService>()!;
        _ = await service.ConnectAsync("COM9", default);

        CollectionAssert.AreEqual(fake.ChipId, await service.GetChipIdAsync(default));
        await service.SetActiveGroupAsync(2, default);
        Assert.AreEqual(2, await service.GetActiveGroupAsync(default));

        await service.SetSlotNicknameAsync(1, 0, "WorkCard", default);
        Assert.AreEqual("WorkCard", await service.GetSlotNicknameAsync(1, 0, default));
        await service.DeleteSlotNicknameAsync(1, 0, default);
        Assert.AreEqual(string.Empty, await service.GetSlotNicknameAsync(1, 0, default));

        await service.SetAnimationAsync(3, default);
        Assert.AreEqual((byte)3, await service.GetAnimationAsync(default));

        await service.SetButtonConfigAsync(0, false, 2, default);
        await service.SetButtonConfigAsync(0, true, 5, default);
        Assert.AreEqual((byte)2, await service.GetButtonConfigAsync(0, false, default));
        Assert.AreEqual((byte)5, await service.GetButtonConfigAsync(0, true, default));

        await service.SaveSettingsAsync(default);
        await service.ResetSettingsAsync(default);
        await service.WipeFdsAsync(default);
        await service.EnterBootloaderAsync(default);
        Assert.IsTrue(fake.SettingsSaved && fake.SettingsReset && fake.FdsWiped && fake.BootloaderEntered);
    }

    [TestMethod]
    public async Task NordicDfuTransfersInitAndFirmwareWithCrcVerification()
    {
        byte[] image = Enumerable.Range(0, 600).Select(i => (byte)(i * 7 + 3)).ToArray();
        var written = new List<byte>();
        uint offset = 0;

        Task<byte[]> Exchange(ReadOnlyMemory<byte> req, CancellationToken _)
        {
            var span = req.Span;
            switch (span[0])
            {
                case NordicDfuProtocol.OpSelectObject:
                    return Task.FromResult<byte[]>([NordicDfuProtocol.OpResponse, NordicDfuProtocol.OpSelectObject, NordicDfuProtocol.ResultSuccess,
                        0x00, 0x01, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0]);
                case NordicDfuProtocol.OpCreateObject:
                case NordicDfuProtocol.OpExecute:
                    return Task.FromResult<byte[]>([NordicDfuProtocol.OpResponse, span[0], NordicDfuProtocol.ResultSuccess]);
                case NordicDfuProtocol.OpWriteData:
                    written.AddRange(span[1..].ToArray());
                    offset += (uint)(span.Length - 1);
                    return Task.FromResult<byte[]>([]);
                case NordicDfuProtocol.OpCalcChecksum:
                {
                    uint crc = NordicDfuProtocol.ComputeCrc32(written.ToArray());
                    var resp = new byte[11];
                    resp[0] = NordicDfuProtocol.OpResponse;
                    resp[1] = NordicDfuProtocol.OpCalcChecksum;
                    resp[2] = NordicDfuProtocol.ResultSuccess;
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(3, 4), offset);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(7, 4), crc);
                    return Task.FromResult(resp);
                }
                default:
                    return Task.FromResult<byte[]>([]);
            }
        }

        await NordicDfuProtocol.TransferObjectAsync(NordicDfuProtocol.ObjectTypeData, image, Exchange, chunkSize: 128);
        CollectionAssert.AreEqual(image, written.ToArray());
        Assert.IsGreaterThan(0, NordicDfuProtocol.EncodeSlip([0xC0, 0xDB, 0x01]).Length);
    }

    [TestMethod]
    public async Task ValueBlockNativeCommandsIncrementDecrementAndTransferWork()
    {
        var device = new FakePn532();
        var valueBlock = PN532.Core.Cards.ValueBlock.Encode(100, 1);
        valueBlock.CopyTo(device.Card, 4 * 16);

        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);
        Assert.IsTrue(await reader.OperateValueBlockAsync(4, ValueBlockOp.Increment, 25, DefaultKeys[0], false, default));
        byte?[] incBlock = device.Card.AsSpan(4 * 16, 16).ToArray().Select(b => (byte?)b).ToArray();
        Assert.IsTrue(PN532.Core.Cards.ValueBlock.TryDecode(incBlock, out var incVal, out _) && incVal == 125);

        Assert.IsTrue(await reader.OperateValueBlockAsync(4, ValueBlockOp.Decrement, 40, DefaultKeys[0], false, default));
        byte?[] decBlock = device.Card.AsSpan(4 * 16, 16).ToArray().Select(b => (byte?)b).ToArray();
        Assert.IsTrue(PN532.Core.Cards.ValueBlock.TryDecode(decBlock, out var decVal, out _) && decVal == 85);
    }

    [TestMethod]
    public async Task NtagVersionSignatureAndPasswordConfigWork()
    {
        var device = new FakePn532 { NtagMode = true };
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        var info = await reader.GetNtagInfoAsync(default);
        Assert.IsNotNull(info);
        Assert.AreEqual(8, info.Version8.Length);
        Assert.AreEqual(32, info.Signature32.Length);

        byte[] pwd = [0x11, 0x22, 0x33, 0x44];
        byte[] pack = [0xAA, 0xBB];
        Assert.IsTrue(await reader.ConfigureNtagPasswordAsync(pwd, pack, 0x10, readProtect: true, default));
        CollectionAssert.AreEqual(pwd, device.NtagMemory.AsSpan(0x2B * 4, 4).ToArray());
        CollectionAssert.AreEqual(pack, device.NtagMemory.AsSpan(0x2C * 4, 2).ToArray());
        Assert.AreEqual(0x10, device.NtagMemory[0x29 * 4 + 3]);
        Assert.AreEqual(0x80, device.NtagMemory[0x2A * 4] & 0x80);
    }

    [TestMethod]
    public async Task GdmWriteModeWritesAndVerifiesSector()
    {
        var device = new FakePn532 { SupportsGdm = true };
        var reader = Services(device, new FakeChameleon()).Reader;
        await reader.ConnectAsync("COM7", default);

        byte[] custom = Enumerable.Repeat((byte)0x5A, 16).ToArray();
        var image = CardImage.FromBytes(device.Card).WithBlock(5, custom.Select(b => (byte?)b).ToArray());

        var res = await reader.WriteAsync(image, DefaultKeys, new CardWriteOptions(WriteMode.Gdm, SingleSector: 1), null, default);
        Assert.IsTrue(res.Succeeded);
        CollectionAssert.AreEqual(custom, device.Card.AsSpan(5 * 16, 16).ToArray());
    }

    [TestMethod]
    public void OfflineMfkey64RecoversKeyFromSingleBidirectionalAuth()
    {
        const ulong expectedKey = 0xA0A1A2A3A4A5UL;
        const uint uid32 = 0x11223344u;
        const uint nt = 0x12345678u;
        const uint nrPlain = 0x55667788u;

        var state = new Crapto1Sharp.Crypto1State(expectedKey);
        Crapto1Sharp.Crypto1.Crypto1Word(ref state, nt ^ uid32, false);
        uint nrEnc = nrPlain ^ Crapto1Sharp.Crypto1.Crypto1Word(ref state, nrPlain, false);
        uint arEnc = Crapto1Sharp.Crypto1.PrngSuccessor(nt, 64) ^ Crapto1Sharp.Crypto1.Crypto1Word(ref state, 0, false);
        uint atEnc = Crapto1Sharp.Crypto1.PrngSuccessor(nt, 96) ^ Crapto1Sharp.Crypto1.Crypto1Word(ref state, 0, false);

        var recovered = OfflineMfkey.RecoverKey64(uid32, nt, nrEnc, arEnc, atEnc);
        Assert.AreEqual(expectedKey, recovered);
    }

    [TestMethod]
    public void HardnestedSumPropertyAndBitFlipAnalysisWork()
    {
        const ulong targetKey = 0xFFFFFFFFFFFFUL;
        const uint uid32 = 0xAABBCCDDU;
        var samples = new List<HardnestedAttack.HardnestedSample>();
        Span<byte> enc = stackalloc byte[4];
        Span<byte> par = stackalloc byte[4];
        for (int s = 0; s < 4; s++)
        {
            uint ntPlain = 0x01020304u + (uint)s * 0x11111111u;
            var st = new Crapto1Sharp.Crypto1State(targetKey);
            for (int i = 0; i < 4; i++)
            {
                byte plain = (byte)(ntPlain >> ((3 - i) * 8));
                byte uidByte = (byte)(uid32 >> ((3 - i) * 8));
                var ks = Crapto1Sharp.Crypto1.Crypto1Byte(ref st, (byte)((plain ^ 0x55) ^ uidByte), true);
                byte encByte = (byte)(plain ^ ks);
                enc[i] = encByte;
                par[i] = (byte)(Crapto1Sharp.Crypto1.OddParity8(plain) ^ Crapto1Sharp.Crypto1.Filter(st.Odd));
            }
            uint ntEnc = ((uint)enc[0] << 24) | ((uint)enc[1] << 16) | ((uint)enc[2] << 8) | enc[3];
            samples.Add(new HardnestedAttack.HardnestedSample(ntEnc, par[0], par[1], par[2], par[3]));
        }

        // Verify sum property & bit-flip bias run cleanly and return bounded statistics.
        var sum = HardnestedAttack.ComputeParitySumProperty(samples);
        Assert.AreEqual(4, sum.TotalSamples);
        Assert.IsTrue(sum.Bias >= 0.0 && sum.Bias <= 1.0);
        double bias = HardnestedAttack.ComputeFirstByteBitFlipBias(samples);
        Assert.IsTrue(bias >= 0.0 && bias <= 1.0);
    }

    [TestMethod]
    public void Pn532TargetEmulationInitAndExchangeWork()
    {
        var device = new FakePn532();
        device.Open("COM7", 115200, false);
        var chip = new Pn532(device);
        chip.Initialize(false, default);

        var init = chip.InitAsTarget([0x04, 0x00], [0x11, 0x22, 0x33], 0x08);
        Assert.IsNotNull(init);
        var rx = chip.GetTargetData();
        CollectionAssert.AreEqual(new byte[] { 0x00, 0xA4, 0x04, 0x00 }, rx);
        Assert.IsTrue(chip.SetTargetData([0x90, 0x00]));
        CollectionAssert.AreEqual(new byte[] { 0x90, 0x00 }, device.LastTargetTx);
    }

    [TestMethod]
    public void CardProfileIdentifiesFamiliesLayoutsAndManufacturers()
    {
        var m1 = CardProfile.IdentifyIso14443A([0x04, 0x11, 0x22, 0x33], 0x08, 0x0004, MagicCardKind.Gen2Cuid);
        Assert.AreEqual(CardFamily.MifareClassic, m1.Family);
        Assert.AreEqual(16, m1.Layout?.SectorCount);
        Assert.AreEqual("NXP Semiconductors", m1.Manufacturer);
        Assert.AreEqual(MagicCardKind.Gen2Cuid, m1.MagicKind);
        Assert.IsTrue(m1.SupportsCrypto1);

        var ntag = CardProfile.IdentifyIso14443A([0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66], 0x00, 0x0044);
        Assert.AreEqual(CardFamily.NtagUltralight, ntag.Family);
        Assert.IsNull(ntag.Layout);
        Assert.IsFalse(ntag.SupportsCrypto1);

        var cpu = CardProfile.IdentifyIso14443A([0x1D, 0xAA, 0xBB, 0xCC], 0x20, 0x0344);
        Assert.AreEqual(CardFamily.Iso14443Cpu, cpu.Family);
        Assert.AreEqual("Fudan Microelectronics (复旦微)", cpu.Manufacturer);
    }

    [TestMethod]
    public void SmartReadPipelineRunsCustomStagesAndShortCircuits()
    {
        var device = new FakePn532();
        device.Open("COM7", 115200, false);
        var chip = new Pn532(device);
        chip.Initialize(false, default);
        var card = chip.SelectCard()!;
        var layout = card.Layout!;
        var expected = new CardReadResult(card, CardImage.Unknown(layout), [], null, CardEncryptionState.Complete);

        var trace = new List<string>();
        var stage1 = new DelegateStage("First", _ => { trace.Add("First"); return false; });
        var stage2 = new DelegateStage("Second", ctx => { trace.Add("Second"); ctx.Result = expected; return true; });
        var stage3 = new DelegateStage("Third", _ => { trace.Add("Third"); return true; });

        var pipeline = new PN532.Modules.Reader.Pipeline.SmartReadPipeline([stage1, stage2, stage3]);
        var ctx = new PN532.Modules.Reader.Pipeline.ReadPipelineContext(
            chip, card, layout, ReadStrategy.Auto, [FakePn532.Repeat(0xFF)], null, default);
        var actual = pipeline.Execute(ctx);

        Assert.AreSame(expected, actual);
        CollectionAssert.AreEqual(new[] { "First", "Second" }, trace);
    }

    private sealed class DelegateStage(string name, Func<PN532.Modules.Reader.Pipeline.ReadPipelineContext, bool> fn)
        : PN532.Modules.Reader.Pipeline.IReadPipelineStage
    {
        public string Name => name;
        public bool TryExecute(PN532.Modules.Reader.Pipeline.ReadPipelineContext context) => fn(context);
    }

    [TestMethod]
    public async Task WorkbenchOneClickCrackReadPopulatesHeroAndSectorSummaries()
    {
        var readerDevice = new FakePn532();
        var chameleonDevice = new FakeChameleon();
        var (reader, chameleon) = Services(readerDevice, chameleonDevice);
        var workspace = new DocumentWorkspace();
        var tempVault = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"pn532_vault_{Guid.NewGuid():N}");
        try
        {
            var vm = new WorkbenchViewModel(
                workspace,
                reader,
                chameleon,
                null,
                () => true,
                () => ["FFFFFFFFFFFF"],
                _ => { },
                () => [],
                tempVault);
            vm.SelectedPort = "COM7";

            await vm.OneClickCrackReadAsync();

            Assert.AreEqual(DeviceRole.Reader, vm.ActiveRole);
            Assert.AreEqual("DEADBEEF", vm.CardUidText);
            Assert.AreEqual(16, vm.SectorSummaries.Count);
            Assert.IsTrue(vm.SectorSummaries.All(s => s.IsComplete));
        }
        finally
        {
            if (System.IO.Directory.Exists(tempVault))
                System.IO.Directory.Delete(tempVault, true);
        }
    }

    [TestMethod]
    public async Task WorkbenchAutoSwitchesRoleBetweenReaderAndChameleonAndSavesVault()
    {
        var readerDevice = new FakePn532();
        var chameleonDevice = new FakeChameleon();
        var (reader, chameleon) = Services(readerDevice, chameleonDevice);
        var workspace = new DocumentWorkspace();
        var tempVault = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"pn532_vault_{Guid.NewGuid():N}");
        try
        {
            var vm = new WorkbenchViewModel(
                workspace,
                reader,
                chameleon,
                null,
                () => true,
                () => ["FFFFFFFFFFFF"],
                _ => { },
                () => [],
                tempVault);
            vm.SelectedPort = "COM7";

            await vm.OneClickCrackReadAsync();
            Assert.AreEqual(DeviceRole.Reader, vm.ActiveRole);

            await vm.SaveCurrentToSlotAsync(1);
            Assert.AreEqual(DeviceRole.Chameleon, vm.ActiveRole);

            vm.SaveCurrentToVault("GateCard");
            Assert.AreEqual(1, vm.LocalCards.Count);
            Assert.AreEqual("GateCard.mct", vm.LocalCards[0].Name);
        }
        finally
        {
            if (System.IO.Directory.Exists(tempVault))
                System.IO.Directory.Delete(tempVault, true);
        }
    }
}
