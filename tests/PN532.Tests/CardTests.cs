using System.IO;
using System.Text;
using PN532.Core.Cards;
using PN532.Platform;

namespace PN532.Tests;

[TestClass]
public sealed class CardTests
{
    private static byte[] Sample(int length) => Enumerable.Range(0, length).Select(i => (byte)(i * 7 + i / 256)).ToArray();

    [TestMethod]
    [DataRow(320, 5)]
    [DataRow(1024, 16)]
    [DataRow(1088, 17)]
    [DataRow(1152, 18)]
    [DataRow(2048, 32)]
    [DataRow(4096, 40)]
    public void EveryLayoutRoundTripsInEveryFormat(int length, int sectors)
    {
        var data = Sample(length);
        foreach (var format in Enum.GetValues<CardFileFormat>())
        {
            var image = CardFormats.Decode(CardFormats.Encode(CardImage.FromBytes(data), format), format);
            Assert.AreEqual(sectors, image.Layout.SectorCount, format.ToString());
            CollectionAssert.AreEqual(data, image.ToBytes(), format.ToString());
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1023)]
    [DataRow(1025)]
    public void UnsupportedLengthIsRejectedInsteadOfTruncated(int length) =>
        Assert.ThrowsExactly<CardFormatException>(() => CardImage.FromBytes(new byte[length]));

    [TestMethod]
    public void PartialMctKeepsUnknownBytesDistinctFromZero()
    {
        var text = "+Sector: 1\r\n00000000000000000000000000000000\r\n--------------------------------\r\n"
            + "aabbccddeeff00112233445566778899\r\n------------FF078069------------\r\n";
        var image = CardFormats.Decode(Encoding.ASCII.GetBytes(text), CardFileFormat.Mct);

        Assert.AreEqual(16, image.Layout.SectorCount);
        Assert.IsNull(image[0]);
        Assert.AreEqual((byte)0, image[4 * 16]);
        Assert.IsNull(image[5 * 16]);

        var again = CardFormats.Decode(CardFormats.Encode(image, CardFileFormat.Mct), CardFileFormat.Mct);
        Assert.IsTrue(image.ContentEquals(again));
        Assert.ThrowsExactly<CardFormatException>(() => CardFormats.Encode(image, CardFileFormat.Binary));
        Assert.ThrowsExactly<CardFormatException>(() => CardFormats.Encode(image, CardFileFormat.Eml));
    }

    [TestMethod]
    [DataRow("+Sector: 0\n00000000000000000000000000000000")]
    [DataRow("+Sector: 40\n00000000000000000000000000000000")]
    [DataRow("+Sector: -1\n00000000000000000000000000000000")]
    [DataRow("+Other\n00000000000000000000000000000000")]
    [DataRow("A-000000000000000000000000000000")]
    public void MalformedMctIsRejected(string text) =>
        Assert.ThrowsExactly<CardFormatException>(() => CardFormats.Decode(Encoding.ASCII.GetBytes(text), CardFileFormat.Mct));

    [TestMethod]
    public void AccessBitsFollowTheInvertedCopyRule()
    {
        Assert.IsTrue(CardChecks.AccessBitsValid(0xFF, 0x07, 0x80));
        Assert.IsTrue(CardChecks.AccessBitsValid(0x78, 0x77, 0x88));
        Assert.IsFalse(CardChecks.AccessBitsValid(0xFF, 0x07, 0x81));
        Assert.IsFalse(CardChecks.AccessBitsValid(0x00, 0x00, 0x00));
        Assert.IsFalse(CardChecks.Run(CardImage.Unknown(CardLayout.Containing(15)!)).Any());
    }

    [TestMethod]
    public void EditingLeavesTakenSnapshotUntouchedAndSupportsUndo()
    {
        var document = CardDocument.FromImage(CardImage.FromBytes(new byte[1024]));
        var snapshot = document.Image;

        document.SetBlock(1, BlockText.Parse("00112233445566778899AABBCCDDEEFF"));
        Assert.AreEqual((byte)0, snapshot[17]);
        Assert.AreEqual((byte)0x11, document.Image[17]);

        document.Undo();
        Assert.IsTrue(document.Image.ContentEquals(snapshot));
        document.Redo();
        Assert.AreEqual((byte)0x11, document.Image[17]);
    }

    [TestMethod]
    public void FailedSaveKeepsExistingFileAndModifiedState()
    {
        var directory = Directory.CreateTempSubdirectory("pn532-测试 ");
        try
        {
            var path = Path.Combine(directory.FullName, "card.mfd");
            File.WriteAllBytes(path, new byte[1024]);
            var document = CardDocument.Open(path);
            Assert.IsFalse(document.IsModified);

            document.SetBlock(0, new byte?[16]);
            Assert.ThrowsExactly<CardFormatException>(() => document.Save(path));
            Assert.IsTrue(document.IsModified);
            CollectionAssert.AreEqual(new byte[1024], File.ReadAllBytes(path));

            document.Save(Path.Combine(directory.FullName, "card.mct"));
            Assert.IsFalse(document.IsModified);
            Assert.AreEqual(2, directory.GetFiles().Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void BccBlankAndDiffWorkAsExpected()
    {
        byte[] uid = [0xDE, 0xAD, 0xBE, 0xEF];
        Assert.AreEqual((byte)(0xDE ^ 0xAD ^ 0xBE ^ 0xEF), CardChecks.ComputeBcc(uid));

        var fixedB0 = CardChecks.FixBlock0Bcc([0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.AreEqual(CardChecks.ComputeBcc(uid), fixedB0[4]);

        var blank = CardChecks.CreateBlankImage(CardLayout.Containing(15)!);
        Assert.IsEmpty(CardChecks.Run(blank).ToArray());

        var modified = blank.WithBlock(4, Enumerable.Repeat((byte?)0x11, 16).ToArray());
        var diffs = CardDiff.Compare(blank, modified);
        Assert.AreEqual(1, diffs.Count);
        Assert.AreEqual(1, diffs[0].Sector);
        Assert.AreEqual(4, diffs[0].Block);
    }

    [TestMethod]
    public void KeyStorePersistsDeduplicatedKeysAndExtractsFromImage()
    {
        var dir = Directory.CreateTempSubdirectory("pn532-keys");
        try
        {
            var store = new KeyStore(Path.Combine(dir.FullName, "keys.txt"));
            Assert.IsTrue(store.Load().Contains("FFFFFFFFFFFF"));

            var merged = store.MergeAndSave(["a0a1a2a3a4a5", "A0A1A2A3A4A5", "bad", "112233445566"]);
            CollectionAssert.Contains(merged.ToArray(), "112233445566");
            Assert.AreEqual(1, merged.Count(k => k == "A0A1A2A3A4A5"));

            var image = CardChecks.CreateBlankImage(CardLayout.Containing(15)!);
            var extracted = KeyStore.ExtractKeys(image);
            CollectionAssert.AreEqual(new[] { "FFFFFFFFFFFF" }, extracted.ToArray());

            var dictPath = Path.Combine(dir.FullName, "extra.dic");
            File.WriteAllLines(dictPath, ["# header", "// comment", "aabbccddeeff", "112233445566", "invalid", "223344556677", "334455667788"]);
            var (allKeys, addedCount) = store.ImportFile(dictPath);
            Assert.AreEqual(2, addedCount);
            CollectionAssert.Contains(allKeys.ToArray(), "223344556677");
            CollectionAssert.Contains(allKeys.ToArray(), "334455667788");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void AccessBitsEncodeDecodeRoundTrips()
    {
        CollectionAssert.AreEqual(AccessBits.TransportDefault, AccessBits.Encode(0, 0, 0, 1));
        CollectionAssert.AreEqual(AccessBits.ReadKeyAWriteKeyB, AccessBits.Encode(4, 4, 4, 3));

        for (byte c0 = 0; c0 <= 7; c0++)
        {
            for (byte c3 = 0; c3 <= 7; c3++)
            {
                var encoded = AccessBits.Encode(c0, 2, 5, c3);
                Assert.IsTrue(CardChecks.AccessBitsValid(encoded[0], encoded[1], encoded[2]));
                Assert.IsTrue(AccessBits.TryDecode(encoded[0], encoded[1], encoded[2], out var info));
                Assert.IsNotNull(info);
                Assert.AreEqual(c0, info.C0);
                Assert.AreEqual((byte)2, info.C1);
                Assert.AreEqual((byte)5, info.C2);
                Assert.AreEqual(c3, info.C3);
            }
        }

        Assert.IsFalse(AccessBits.TryDecode(0x00, 0x00, 0x00, out _));
    }

    [TestMethod]
    public void ValueBlockEncodeDecodeAndRejectCorrupt()
    {
        foreach (var value in new[] { 0, 12345, -500 })
        {
            var encoded = ValueBlock.Encode(value, 0x04);
            var nullable = Array.ConvertAll(encoded, b => (byte?)b);
            Assert.IsTrue(ValueBlock.TryDecode(nullable, out var decoded, out var addr));
            Assert.AreEqual(value, decoded);
            Assert.AreEqual((byte)0x04, addr);

            nullable[5] = (byte)(nullable[5]!.Value ^ 0x01);
            Assert.IsFalse(ValueBlock.TryDecode(nullable, out _, out _));
        }
    }

    [TestMethod]
    public void CardInfoDescribesCommonTypesAndManufacturers()
    {
        var desc = CardInfo.DescribeCard([0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66], 0x00, 0x0044);
        StringAssert.Contains(desc, "NTAG21x");
        StringAssert.Contains(desc, "NXP");

        var report = CardInfo.FormatInspectionReport([0xDE, 0xAD, 0xBE, 0xEF], 0x08, 0x0004, CardLayout.Containing(15), isGen1a: true);
        StringAssert.Contains(report, "DEADBEEF");
        StringAssert.Contains(report, "Gen1a 后门卡");
    }

    [TestMethod]
    public void KeyStoreLoadsEmbeddedCommunityKeys()
    {
        var keys = KeyStore.LoadCommunityKeys();
        Assert.AreEqual(677, keys.Count);
        Assert.IsTrue(keys.All(k => k.Length == 12 && k.All(char.IsAsciiHexDigit)));
        CollectionAssert.Contains(keys.ToArray(), "FFFFFFFFFFFF");
    }

    [TestMethod]
    public void DetectionRecordParses33ByteGen3NtFrame()
    {
        Assert.IsFalse(DetectionRecord.TryParse(new byte[32], out _));

        byte[] frame =
        [
            0x00, 0x00,
            0x01, 0x00, 0x00, 0x01, 0x01,
            0x60, 0x04,
            0x11, 0x22, 0x33, 0x44,
            0x01, 0x02, 0x03, 0x04,
            0xAA, 0xBB, 0xCC, 0xDD,
            0x55, 0x66, 0x77, 0x88,
            0x00, 0x00, 0x00, 0x01,
            0x00, 0x00, 0x00, 0x02,
        ];

        Assert.IsTrue(DetectionRecord.TryParse(frame, out var record));
        Assert.IsTrue(record.IsGdm);
        Assert.IsFalse(record.IsReadBlock0);
        Assert.IsTrue(record.IsDetectDone);
        Assert.IsTrue(record.IsNestedValid);
        Assert.AreEqual((byte)0x60, record.AuthType);
        Assert.AreEqual((byte)0x04, record.BlockNumber);
        Assert.AreEqual(0x11223344u, record.Nt);
        Assert.AreEqual(0xAABBCCDDu, record.NrEnc);
        Assert.AreEqual(0x55667788u, record.ArEnc);
    }

    [TestMethod]
    [DataRow(4)]
    [DataRow(15)]
    [DataRow(39)]
    public void JsonDumpRoundTripsAllSupportedLayouts(int lastSector)
    {
        var layout = CardLayout.Containing(lastSector)!;
        var raw = new byte[layout.ByteLength];
        for (var i = 0; i < raw.Length; i++)
            raw[i] = (byte)((i * 37) & 0xFF);
        var original = CardImage.FromBytes(raw);

        var encoded = CardFormats.Encode(original, CardFileFormat.Json);
        var decoded = CardFormats.Decode(encoded, CardFileFormat.Json);
        CollectionAssert.AreEqual(raw, decoded.ToBytes());
    }
}
