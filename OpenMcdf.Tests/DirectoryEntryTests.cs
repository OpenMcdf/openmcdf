namespace OpenMcdf.Tests;

[TestClass]
public sealed class DirectoryEntryTests
{
    [TestMethod]
    [DataRow("", "", 0)]
    [DataRow("", "longer", -1)]
    [DataRow("longer", "", 1)]
    [DataRow("a", "a", 0)]
    [DataRow("a", "b", -1)]
    [DataRow("b", "a", 1)]
    public void EnumerateEntryInfos(string nameX, string nameY, int expectedCompare)
    {
        DirectoryEntry entryX = new()
        {
            NameString = nameX,
        };

        DirectoryEntry entryY = new()
        {
            NameString = nameY,
        };

        int actualCompare = DirectoryEntryComparer.Default.Compare(entryX, entryY);
        Assert.AreEqual(expectedCompare, actualCompare);
    }

    [TestMethod]
    public void Compare_Nulls()
    {
        DirectoryEntry entry = new() { NameString = "a" };
        DirectoryEntry? missingX = null;
        DirectoryEntry? missingY = null;
        Assert.AreEqual(0, DirectoryEntryComparer.Default.Compare(missingX, missingY));
        Assert.AreEqual(-1, DirectoryEntryComparer.Default.Compare(missingX, entry));
        Assert.AreEqual(1, DirectoryEntryComparer.Default.Compare(entry, missingY));
    }

    [TestMethod]
    public void ColorChar()
    {
        Assert.AreEqual('R', new DirectoryEntry { Color = NodeColor.Red }.ColorChar);
        Assert.AreEqual('B', new DirectoryEntry { Color = NodeColor.Black }.ColorChar);
        Assert.AreEqual('?', new DirectoryEntry { Color = (NodeColor)5 }.ColorChar);
    }

    [TestMethod]
    public void EntryType()
    {
        Assert.AreEqual(OpenMcdf.EntryType.Stream, new DirectoryEntry { Type = StorageType.Stream }.EntryType);
        Assert.AreEqual(OpenMcdf.EntryType.Storage, new DirectoryEntry { Type = StorageType.Storage }.EntryType);
        Assert.AreEqual(OpenMcdf.EntryType.Storage, new DirectoryEntry { Type = StorageType.Root }.EntryType);
        Assert.ThrowsExactly<FileFormatException>(() => _ = new DirectoryEntry().EntryType);
    }

    [TestMethod]
    public void EqualsAndHashCode()
    {
        DirectoryEntry a = new() { Id = 1, NameString = "a" };
        DirectoryEntry b = new() { Id = 1, NameString = "a" };
        Assert.IsTrue(a.Equals((object)b));
        Assert.AreEqual(a.GetHashCode(), b.GetHashCode());
        Assert.IsFalse(a.Equals((object?)null));
        Assert.IsFalse(a.Equals("a"));

        b.StreamLength = 1;
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "b" };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 2, NameString = "a" };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", Type = StorageType.Stream };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", Color = NodeColor.Black };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", LeftSiblingId = 1 };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", RightSiblingId = 1 };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", ChildId = 1 };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", CLSID = Guid.NewGuid() };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", StateBits = 1 };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", CreationTime = 1 };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", ModifiedTime = 1 };
        Assert.IsFalse(a.Equals(b));
        b = new() { Id = 1, NameString = "a", StartSectorId = 1 };
        Assert.IsFalse(a.Equals(b));
    }

    [TestMethod]
    [DataRow(0, "")]
    [DataRow(1, "")]
    [DataRow(2, "")]
    [DataRow(3, "")]
    [DataRow(4, "0")]
    [DataRow(5, "0")]
    [DataRow(64, "0123456789012345678901234567890")]
    [DataRow(65, "0123456789012345678901234567890")]
    [DataRow(66, "0123456789012345678901234567890")]
    public void ClampedNameLength(int nameLength, string expectedName)
    {
        DirectoryEntry entry = new()
        {
            NameString = "0123456789012345678901234567890",
        };
        entry.Name[31] = 'x';
        entry.NameLength = (ushort)nameLength;

        Assert.AreEqual(expectedName, entry.NameString);
        Assert.AreEqual(expectedName.Length, entry.NameCharSpan.Length);
        Assert.AreEqual(0, DirectoryEntryComparer.Default.Compare(new DirectoryEntry { NameString = expectedName }, entry));
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(66)]
    public void NonStrictMalformedNameLengthCanBeOpenedAfterEnumeration(int nameLength)
    {
        using MemoryStream stream = new();
        using (var rootStorage = RootStorage.Create(stream, Version.V3, StorageModeFlags.LeaveOpen))
        {
            using CfbStream childStream = rootStorage.CreateStream("0123456789012345678901234567890");
            childStream.WriteByte(0x42);
        }

        using (var rootStorage = RootStorage.Open(stream, StorageModeFlags.LeaveOpen))
        {
            DirectoryEntry entry = rootStorage.Context.DirectoryEntries.GetDirectoryEntry(1);
            entry.Name[31] = 'x';
            entry.NameLength = (ushort)nameLength;
            rootStorage.Context.DirectoryEntries.Write(entry);
        }

        using (var rootStorage = RootStorage.Open(stream, StorageModeFlags.LeaveOpen))
        {
            EntryInfo entryInfo = rootStorage.EnumerateEntries().Single();
            Assert.IsTrue(rootStorage.ContainsEntry(entryInfo.Name));
            using CfbStream childStream = rootStorage.OpenStream(entryInfo.Name);
            Assert.AreEqual(0x42, childStream.ReadByte());
        }
    }

    [TestMethod]
    [DataRow(Version.V3)]
    [DataRow(Version.V4)]
    public void AllocateAndRecycle_ReusesDeletedSlotsWithoutGrowingDirectoryChain(Version version)
    {
        using MemoryStream stream = new();
        using var root = RootStorage.Create(stream, version, StorageModeFlags.LeaveOpen);

        int entriesPerSector = root.Context.DirectoryEntriesPerSector;
        int totalEntries = (entriesPerSector * 4) - 1; // Fill 4 directory sectors completely (including root)
        for (int i = 0; i < totalEntries; i++)
        {
            using CfbStream child = root.CreateStream($"S{i:D4}");
            child.WriteByte((byte)(i & 0xFF));
        }

        int directoryEntryCountBeforeDelete = root.Context.DirectoryEntries.Enumerate().Count();
        Assert.AreEqual(entriesPerSector * 4, directoryEntryCountBeforeDelete);

        // Delete scattered entries across all sectors
        for (int i = 0; i < totalEntries; i += 2)
            root.Delete($"S{i:D4}");

        // Recreate the same number of entries; all should reuse recycled slots
        for (int i = 0; i < totalEntries; i += 2)
        {
            using CfbStream child = root.CreateStream($"R{i:D4}");
            child.WriteByte((byte)((i + 1) & 0xFF));
        }

        int directoryEntryCountAfterRecycle = root.Context.DirectoryEntries.Enumerate().Count();
        Assert.AreEqual(directoryEntryCountBeforeDelete, directoryEntryCountAfterRecycle);
        Assert.IsTrue(root.Validate());
    }

    [TestMethod]
    [DataRow(Version.V3)]
    [DataRow(Version.V4)]
    public void Reopen_ScansAndReusesScatteredAndTrailingUnallocatedSlots(Version version)
    {
        using MemoryStream stream = new();
        int entriesPerSector;
        int initialCount;
        int deletedCount = 0;

        using (var root = RootStorage.Create(stream, version, StorageModeFlags.LeaveOpen))
        {
            entriesPerSector = root.Context.DirectoryEntriesPerSector;

            // Leave 2 trailing unallocated slots in the last sector
            initialCount = (entriesPerSector * 3) - 3;
            for (int i = 0; i < initialCount; i++)
            {
                using CfbStream child = root.CreateStream($"S{i:D4}");
            }

            // Create scattered holes in earlier sectors
            for (int i = 0; i < initialCount; i += 3)
            {
                root.Delete($"S{i:D4}");
                deletedCount++;
            }
        }

        // Reopen and allocate exactly deletedCount + 2 entries (should fit in existing 3 sectors)
        using (var root = RootStorage.Open(stream, StorageModeFlags.LeaveOpen | StorageModeFlags.StrictValidation))
        {
            int slotsAvailable = deletedCount + 2;
            for (int i = 0; i < slotsAvailable; i++)
            {
                using CfbStream child = root.CreateStream($"N{i:D4}");
                child.WriteByte((byte)(i & 0xFF));
            }

            Assert.AreEqual(entriesPerSector * 3, root.Context.DirectoryEntries.Enumerate().Count());

            // One more entry should extend by exactly one sector
            using (CfbStream overflow = root.CreateStream("Overflow"))
                overflow.WriteByte(0x7F);

            Assert.AreEqual(entriesPerSector * 4, root.Context.DirectoryEntries.Enumerate().Count());
            Assert.IsTrue(root.Validate());
        }
    }

    [TestMethod]
    [DataRow(Version.V3)]
    [DataRow(Version.V4)]
    public void DuplicateNameFailure_DoesNotLeakDirectorySlots(Version version)
    {
        using MemoryStream stream = new();
        using var root = RootStorage.Create(stream, version, StorageModeFlags.LeaveOpen);

        int entriesPerSector = root.Context.DirectoryEntriesPerSector;
        int fullSectorStreams = entriesPerSector - 1;
        for (int i = 0; i < fullSectorStreams; i++)
        {
            using CfbStream child = root.CreateStream($"S{i}");
        }

        // Repeatedly attempt duplicate creates across a full sector boundary
        for (int i = 0; i < entriesPerSector * 2; i++)
            Assert.ThrowsExactly<IOException>(() => root.CreateStream("S0"));

        // Creating a full second sector of valid streams should only require 2 sectors total
        for (int i = 0; i < entriesPerSector; i++)
        {
            using CfbStream child = root.CreateStream($"T{i}");
        }

        Assert.AreEqual(entriesPerSector * 2, root.Context.DirectoryEntries.Enumerate().Count());
        Assert.IsTrue(root.Validate());
    }

    [TestMethod]
    public void CreateOrRecycleDirectoryEntry_WithoutWrite_ReturnsSameSlot()
    {
        using MemoryStream stream = new();
        using var root = RootStorage.Create(stream, Version.V4, StorageModeFlags.LeaveOpen);
        DirectoryEntries entries = root.Context.DirectoryEntries;

        DirectoryEntry first = entries.CreateOrRecycleDirectoryEntry();
        DirectoryEntry second = entries.CreateOrRecycleDirectoryEntry();

        Assert.AreEqual(first.Id, second.Id);
    }

    [TestMethod]
    public void DirectWriteInFreshRangeAndDuplicateUnallocatedWrite_KeepsAllocatorConsistent()
    {
        using MemoryStream stream = new();
        using var root = RootStorage.Create(stream, Version.V4, StorageModeFlags.LeaveOpen);
        DirectoryEntries entries = root.Context.DirectoryEntries;

        // Fresh range is 1..31; directly write entry 10 as allocated
        DirectoryEntry middle = new() { Id = 10 };
        middle.Recycle(StorageType.Stream, "Direct");
        entries.Write(middle);

        // Repeatedly write entry 10 back as unallocated (duplicate free)
        middle.Recycle();
        entries.Write(middle);
        entries.Write(middle);

        // Allocate all 31 remaining slots in sector 0 and ensure all IDs are unique in 1..31
        HashSet<uint> allocatedIds = [];
        for (int i = 0; i < 31; i++)
        {
            DirectoryEntry allocated = entries.CreateOrRecycleDirectoryEntry();
            Assert.IsTrue(allocatedIds.Add(allocated.Id), $"Duplicate ID allocated: {allocated.Id}");
            allocated.Recycle(StorageType.Stream, $"E{i}");
            entries.Write(allocated);
        }

        Assert.HasCount(31, allocatedIds);
        Assert.AreEqual(1U, allocatedIds.Min());
        Assert.AreEqual(31U, allocatedIds.Max());
    }

    [TestMethod]
    public void FreeCacheOverflow_RecyclesAllDeletedSlotsWithoutGrowingDirectoryChain()
    {
        using MemoryStream stream = new();
        using var root = RootStorage.Create(stream, Version.V4, StorageModeFlags.LeaveOpen);

        const int storageCount = 32;
        const int streamsPerStorage = (DirectoryEntries.MaxCachedFreeIds / storageCount) + 4; // 4224 streams > MaxCachedFreeIds (4096)

        for (int s = 0; s < storageCount; s++)
        {
            Storage storage = root.CreateStorage($"S{s:D2}");
            for (int i = 0; i < streamsPerStorage; i++)
            {
                using CfbStream child = storage.CreateStream($"E{i:D3}");
            }
        }

        int directoryCapacityBeforeDelete = root.Context.DirectoryEntries.Enumerate().Count();

        // Delete all child streams, overflowing the bounded free-ID cache
        for (int s = 0; s < storageCount; s++)
        {
            Storage storage = root.OpenStorage($"S{s:D2}");
            for (int i = 0; i < streamsPerStorage; i++)
                storage.Delete($"E{i:D3}");
        }

        // Recreate the exact same number of streams; every freed slot must be reused
        for (int s = 0; s < storageCount; s++)
        {
            Storage storage = root.OpenStorage($"S{s:D2}");
            for (int i = 0; i < streamsPerStorage; i++)
            {
                using CfbStream child = storage.CreateStream($"R{i:D3}");
            }
        }

        int directoryCapacityAfterRecreate = root.Context.DirectoryEntries.Enumerate().Count();
        Assert.AreEqual(directoryCapacityBeforeDelete, directoryCapacityAfterRecreate);
        Assert.IsTrue(root.Validate());
    }

    [TestMethod]
    public void ScanForUnallocatedEntry_InvalidStorageType_ThrowsFileFormatException()
    {
        using MemoryStream stream = new();
        long corruptTypeOffset;

        using (var root = RootStorage.Create(stream, Version.V3, StorageModeFlags.LeaveOpen))
        {
            using CfbStream child = root.CreateStream("A");
            uint firstDirSector = root.Context.Header.FirstDirectorySectorId;
            Sector sector = new(firstDirSector, root.Context.SectorSize);
            corruptTypeOffset = sector.Position + DirectoryEntry.Length + DirectoryEntry.TypeFieldOffset;
        }

        stream.Position = corruptTypeOffset;
        stream.WriteByte(99);

        using (var root = RootStorage.Open(stream, StorageModeFlags.LeaveOpen))
        {
            Assert.ThrowsExactly<FileFormatException>(() => root.CreateStream("B"));
        }
    }

    [TestMethod]
    public void TransactedRevert_ResetsDirectoryAllocationState()
    {
        using MemoryStream stream = new();
        using var root = RootStorage.Create(stream, Version.V3, StorageModeFlags.LeaveOpen | StorageModeFlags.Transacted);

        using (CfbStream committed = root.CreateStream("Committed"))
            committed.WriteByte(1);
        root.Commit();

        // Mutate directory entries heavily, then revert
        for (int i = 0; i < 16; i++)
        {
            using CfbStream temp = root.CreateStream($"Temp{i}");
        }

        root.Delete("Committed");
        root.Revert();

        Assert.IsTrue(root.ContainsEntry("Committed"));
        for (int i = 0; i < 16; i++)
        {
            using CfbStream afterRevert = root.CreateStream($"After{i}");
            afterRevert.WriteByte((byte)i);
        }

        root.Commit();
        Assert.IsTrue(root.Validate());
    }
}
