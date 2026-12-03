namespace OpenMcdf.Tests;

[TestClass]
public sealed class TransactedStreamTests
{
    const int SectorSize = 512;

    static TransactedStream CreateStream(RootStorage root, byte[] original)
    {
        MemoryStream originalStream = new(original.Length + SectorSize * 4);
        originalStream.Write(original, 0, original.Length);
        originalStream.Position = 0;
        return new TransactedStream(root.ContextSite, originalStream, new MemoryStream());
    }

    [TestMethod]
    public void PositionAndSetLength()
    {
        using var root = RootStorage.CreateInMemory();
        using TransactedStream stream = CreateStream(root, new byte[SectorSize * 2]);
        stream.Position = 100;
        Assert.AreEqual(100, stream.Position);
        Assert.ThrowsExactly<NotSupportedException>(() => stream.SetLength(0));
    }

    [TestMethod]
    public void WriteByteAndReadByte()
    {
        using var root = RootStorage.CreateInMemory();
        using TransactedStream stream = CreateStream(root, new byte[SectorSize * 2]);
        stream.Position = 10;
        stream.WriteByte(0x42);
        stream.Position = 10;
        Assert.AreEqual(0x42, stream.ReadByte());
    }

    [TestMethod]
    public void WritePartialSectorCopiesExistingData()
    {
        using var root = RootStorage.CreateInMemory();
        byte[] original = TestData.CreateByteArray(SectorSize * 2);
        using TransactedStream stream = CreateStream(root, original);

        // Partial write within an existing sector keeps the rest of the sector
        stream.Position = 100;
        byte[] buffer = [1, 2, 3, 4];
        stream.Write(buffer, 0, buffer.Length);

        stream.Position = 98;
        byte[] actual = new byte[8];
        Assert.AreEqual(actual.Length, stream.Read(actual, 0, actual.Length));
        CollectionAssert.AreEqual(new byte[] { 98, 99, 1, 2, 3, 4, 104, 105 }, actual);
    }

    [TestMethod]
    public void WritePartialSectorBeyondOriginalLength()
    {
        using var root = RootStorage.CreateInMemory();
        using TransactedStream stream = CreateStream(root, new byte[SectorSize]);

        // Nothing to copy since the original stream ends before the sector
        stream.Position = SectorSize * 3 + 10;
        byte[] buffer = [1, 2, 3, 4];
        stream.Write(buffer, 0, buffer.Length);
        Assert.AreEqual(SectorSize * 4, stream.Length);
        Assert.AreEqual(SectorSize, stream.OverlayStream.Length);

        stream.Position = SectorSize * 3 + 10;
        byte[] actual = new byte[4];
        Assert.AreEqual(actual.Length, stream.Read(actual, 0, actual.Length));
        CollectionAssert.AreEqual(buffer, actual);

#if !NETFRAMEWORK
        // The span overload
        stream.Position = SectorSize * 5 + 10;
        stream.Write(buffer.AsSpan());
        Assert.AreEqual(SectorSize * 6, stream.Length);
        stream.Position = SectorSize * 5 + 10;
        Assert.AreEqual(actual.Length, stream.Read(actual.AsSpan()));
        CollectionAssert.AreEqual(buffer, actual);
#endif
    }

    [TestMethod]
    public void ReadAcrossGapAndSectorBoundaries()
    {
        using var root = RootStorage.CreateInMemory();
        byte[] original = TestData.CreateByteArray(SectorSize);
        using TransactedStream stream = CreateStream(root, original);

        // Write a dirty sector past an unwritten gap (sectors 1 and 2)
        stream.Position = SectorSize * 3 + 4;
        byte[] tail = [0xDE, 0xAD, 0xBE, 0xEF];
        stream.Write(tail, 0, tail.Length);

        byte[] expected = new byte[SectorSize * 4];
        Array.Copy(original, 0, expected, 0, original.Length);
        Array.Copy(tail, 0, expected, SectorSize * 3 + 4, tail.Length);

        stream.Position = 0;
        byte[] actualArray = new byte[expected.Length];
        Assert.AreEqual(expected.Length, stream.Read(actualArray, 0, actualArray.Length));
        CollectionAssert.AreEqual(expected, actualArray);

#if !NETFRAMEWORK
        stream.Position = 0;
        byte[] actualSpan = new byte[expected.Length];
        Assert.AreEqual(expected.Length, stream.Read(actualSpan.AsSpan()));
        CollectionAssert.AreEqual(expected, actualSpan);
#endif
    }

    [TestMethod]
    public void WritePartialTrailingSectorPreservesExistingBytes()
    {
        using var root = RootStorage.CreateInMemory();
        byte[] original = TestData.CreateByteArray(SectorSize + 100);
        using TransactedStream stream = CreateStream(root, original);

        stream.Position = SectorSize + 200;
        byte[] patch = [1, 2, 3, 4];
        stream.Write(patch, 0, patch.Length);

        stream.Position = SectorSize;
        byte[] sector = new byte[SectorSize];
        Assert.AreEqual(SectorSize, stream.Read(sector, 0, sector.Length));

        byte[] expected = new byte[SectorSize];
        Array.Copy(original, SectorSize, expected, 0, 100);
        Array.Copy(patch, 0, expected, 200, patch.Length);
        CollectionAssert.AreEqual(expected, sector);
    }

    [TestMethod]
    public void CommitResetsOverlayAndTrimsBaseStream()
    {
        using MemoryStream baseStream = new();
        using (var root = RootStorage.Create(baseStream, Version.V3, StorageModeFlags.LeaveOpen | StorageModeFlags.Transacted))
        {
            using (CfbStream s = root.CreateStream("Big"))
                s.Write(TestData.CreateByteArray(64 * 1024), 0, 64 * 1024);

            root.Commit();
            long sizeWithBig = baseStream.Length;
            Assert.IsGreaterThan(64 * 1024, sizeWithBig);
            Assert.IsFalse(root.Context.HasUncommittedChanges);

            root.Delete("Big");
            root.Commit();

            Assert.IsLessThan(sizeWithBig, baseStream.Length);
            Assert.IsFalse(root.Context.HasUncommittedChanges);
            Assert.IsTrue(root.Validate());
        }
    }

    [TestMethod]
    public void CommitAndRevertResetOverlayLength()
    {
        using var root = RootStorage.CreateInMemory();
        using TransactedStream stream = CreateStream(root, new byte[SectorSize * 2]);

        stream.Position = 0;
        stream.Write([1, 2, 3], 0, 3);
        Assert.AreEqual(SectorSize, stream.OverlayStream.Length);
        stream.Revert();
        Assert.AreEqual(0, stream.OverlayStream.Length);
        Assert.AreEqual(SectorSize * 2, stream.Length);

        for (int i = 0; i < 3; i++)
        {
            stream.Position = 0;
            stream.Write([(byte)(i + 1)], 0, 1);
            Assert.AreEqual(SectorSize, stream.OverlayStream.Length);
            stream.Commit();
            Assert.AreEqual(0, stream.OverlayStream.Length);
        }
    }

    [TestMethod]
    public void WriteWholeSectorAcrossSectors()
    {
        using var root = RootStorage.CreateInMemory();
        byte[] original = TestData.CreateByteArray(SectorSize * 2);
        using TransactedStream stream = CreateStream(root, original);
        byte[] buffer = new byte[SectorSize + 20];
        buffer.AsSpan().Fill((byte)0xAA);
        stream.Write(buffer, 0, buffer.Length);
        stream.Position = 0;
        byte[] actual = new byte[buffer.Length];
        Assert.AreEqual(actual.Length, stream.Read(actual, 0, actual.Length));
        CollectionAssert.AreEqual(buffer, actual);
    }

    [TestMethod]
    public void CommitAndRevert()
    {
        using var root = RootStorage.CreateInMemory();
        using TransactedStream stream = CreateStream(root, new byte[SectorSize * 2]);
        stream.Position = 0;
        stream.Write([1, 2, 3], 0, 3);
        stream.Revert();
        stream.Position = 0;
        Assert.AreEqual(0, stream.ReadByte());

        stream.Position = 0;
        stream.Write([1, 2, 3], 0, 3);
        stream.Commit();
        stream.Flush();
        stream.Position = 0;
        Assert.AreEqual(1, stream.ReadByte());
    }
}
