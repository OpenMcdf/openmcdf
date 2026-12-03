using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace OpenMcdf;

internal enum SiblingType
{
    Left,
    Right,
}

/// <summary>
/// Encapsulates getting and adding <see cref="DirectoryEntry"/> objects.
/// </summary>
internal sealed class DirectoryEntries : ContextBase, IDisposable
{
    internal const int MaxCachedFreeIds = 4096;

    private readonly FatChainEnumerator fatChainEnumerator;
    private uint nextUnscannedId;
    private uint freshStartId;
    private uint freshEndId;
    private Stack<uint>? freeIdStack;
    private HashSet<uint>? freeIdSet;
    private byte[]? scanSectorBuffer;

    public DirectoryEntries(RootContextSite rootContextSite, bool create)
        : base(rootContextSite)
    {
        fatChainEnumerator = new FatChainEnumerator(ContextSite, Context.Header.FirstDirectorySectorId);

        if (create)
        {
            DirectoryEntry rootEntry = CreateOrRecycleDirectoryEntry();
            rootEntry.RecycleRoot();
            Write(rootEntry);
        }
        else
        {
            DirectoryEntry rootEntry = GetRootEntry();

            // MS-CFB states the root storage object must be black, but the Windows Structured Storage implementation is red
#if false
            if (Context.IsStrict && rootEntry.Color is not NodeColor.Black)
                throw new FileFormatException("Root child is not black.");
#endif
        }
    }

    public void Dispose()
    {
        fatChainEnumerator.Dispose();
    }

    /// <summary>
    /// Gets the <see cref="DirectoryEntry"/> for the specified stream ID.
    /// </summary>
    public DirectoryEntry GetDirectoryEntry(uint streamId)
    {
        ThrowHelper.ThrowIfDirectoryEntryStreamIdIsInvalid(streamId);

        DirectoryEntry? entry = TryGetDirectoryEntryCore(streamId);
        if (entry is null)
            ThrowHelper.ThrowDirectoryEntryNotFound(streamId);
        return entry;
    }

    /// <summary>
    /// Gets the <see cref="DirectoryEntry"/> for the root storage.
    /// </summary>
    public DirectoryEntry GetRootEntry() => GetDirectoryEntry(StreamId.Root);

    public bool TryGetDirectoryEntry(uint streamId, bool throwIfNotFound, [MaybeNullWhen(false)] out DirectoryEntry entry)
    {
        if (streamId == StreamId.NoStream)
        {
            entry = null;
            return false;
        }

        ThrowHelper.ThrowIfDirectoryEntryStreamIdIsInvalid(streamId);

        entry = TryGetDirectoryEntryCore(streamId);
        if (entry is null && throwIfNotFound)
            ThrowHelper.ThrowDirectoryEntryNotFound(streamId);
        return entry is not null;
    }

    DirectoryEntry? TryGetDirectoryEntryCore(uint streamId)
    {
        uint chainIndex = GetChainIndexAndEntryIndex(streamId, out long entryIndex);
        if (!fatChainEnumerator.MoveTo(chainIndex))
        {
            return null;
        }

        CfbBinaryReader reader = Context.Reader;
        reader.Position = fatChainEnumerator.CurrentSector.Position + (entryIndex * DirectoryEntry.Length);
        return reader.ReadDirectoryEntry(Context.Version, streamId, Context.MaxStreamLength);
    }

    public DirectoryEntry? TryGetSibling(DirectoryEntry entry, SiblingType siblingType, IDirectoryTreeValidator validator)
    {
        uint siblingId = entry.GetSiblingId(siblingType);
        if (!TryGetDirectoryEntry(siblingId, true, out DirectoryEntry? sibling))
            return null;

        validator.Validate(entry, sibling, siblingType);
        return sibling;
    }

    public DirectoryEntry GetSibling(DirectoryEntry entry, SiblingType siblingType, IDirectoryTreeValidator validator)
    {
        uint siblingId = entry.GetSiblingId(siblingType);
        DirectoryEntry sibling = GetDirectoryEntry(siblingId);
        validator.Validate(entry, sibling, siblingType);
        return sibling;
    }

    private uint GetChainIndexAndEntryIndex(uint streamId, out long entryIndex) => (uint)Math.DivRem(streamId, Context.DirectoryEntriesPerSector, out entryIndex);

    public DirectoryEntry CreateOrRecycleDirectoryEntry()
    {
        if (TryPeekFreeId(out uint streamId) || ScanForUnallocatedEntry(out streamId))
            return new DirectoryEntry { Id = streamId };

        if (nextUnscannedId > StreamId.Maximum)
            throw new InvalidOperationException("Failed to add or recycle directory entry.");

        uint baseId = nextUnscannedId;
        int entriesPerSector = Context.DirectoryEntriesPerSector;

        CfbBinaryWriter writer = Context.Writer;
        uint id = fatChainEnumerator.Extend();
        Header header = Context.Header;
        if (header.FirstDirectorySectorId == SectorType.EndOfChain)
            header.FirstDirectorySectorId = id;
        if (Context.Version == Version.V4)
            header.DirectorySectorCount++;

        Sector sector = new(id, Context.SectorSize);
        writer.Position = sector.Position;
        writer.Write(SectorDataCache.GetUnallocatedDirectorySectorData(Context.SectorSize));

        Debug.Assert(baseId == (ulong)(fatChainEnumerator.GetLength() - 1) * (uint)entriesPerSector);

        ulong endId = (ulong)baseId + (uint)entriesPerSector;
        freshStartId = baseId;
        freshEndId = endId > StreamId.Maximum ? StreamId.Maximum + 1 : (uint)endId;
        nextUnscannedId = freshEndId;

        return new DirectoryEntry { Id = baseId };
    }

    private bool TryPeekFreeId(out uint streamId)
    {
        if (freeIdStack is not null && freeIdSet is not null)
        {
            while (freeIdStack.Count > 0)
            {
                uint candidate = freeIdStack.Peek();
                if (freeIdSet.Contains(candidate))
                {
                    streamId = candidate;
                    return true;
                }

                freeIdStack.Pop();
            }
        }

        if (freshStartId < freshEndId)
        {
            streamId = freshStartId;
            return true;
        }

        streamId = StreamId.NoStream;
        return false;
    }

    private bool ScanForUnallocatedEntry(out uint streamId)
    {
        int entriesPerSector = Context.DirectoryEntriesPerSector;
        Stream stream = Context.Stream;

        while (nextUnscannedId <= StreamId.Maximum)
        {
            uint chainIndex = GetChainIndexAndEntryIndex(nextUnscannedId, out long startEntryIndex);
            if (!fatChainEnumerator.MoveTo(chainIndex))
            {
                streamId = StreamId.NoStream;
                return false;
            }

            byte[] buffer = scanSectorBuffer ??= new byte[Context.SectorSize];
            stream.Position = fatChainEnumerator.CurrentSector.Position;
            try
            {
                stream.ReadExactly(buffer, 0, buffer.Length);
            }
            catch (EndOfStreamException exception)
            {
                throw new FileFormatException("Directory entry is truncated.", exception);
            }

            ulong sectorBaseId = (ulong)chainIndex * (uint)entriesPerSector;
            int validEndIndex = entriesPerSector;
            int lastAllocated = (int)startEntryIndex - 1;
            int unallocatedCount = 0;

            for (int i = (int)startEntryIndex; i < entriesPerSector; i++)
            {
                ulong candidateId = sectorBaseId + (uint)i;
                if (candidateId > StreamId.Maximum)
                {
                    validEndIndex = i;
                    break;
                }

                StorageType type = (StorageType)buffer[(i * DirectoryEntry.Length) + DirectoryEntry.TypeFieldOffset];
                if (type is StorageType.Unallocated)
                {
                    unallocatedCount++;
                }
                else if (type is StorageType.Storage or StorageType.Stream or StorageType.Root)
                {
                    lastAllocated = i;
                }
                else
                {
                    throw new FileFormatException($"Invalid storage type: {type}.");
                }
            }

            ulong nextSectorBaseId = sectorBaseId + (uint)entriesPerSector;
            nextUnscannedId = nextSectorBaseId > StreamId.Maximum ? StreamId.Maximum + 1 : (uint)nextSectorBaseId;

            if (unallocatedCount > 0)
            {
                int tailStart = lastAllocated + 1;
                if (unallocatedCount == validEndIndex - tailStart)
                {
                    freshStartId = (uint)(sectorBaseId + (uint)tailStart);
                    freshEndId = (uint)(sectorBaseId + (uint)validEndIndex);
                }
                else
                {
                    for (int i = validEndIndex - 1; i >= startEntryIndex; i--)
                    {
                        StorageType type = (StorageType)buffer[(i * DirectoryEntry.Length) + DirectoryEntry.TypeFieldOffset];
                        if (type is StorageType.Unallocated)
                            AddFreeId((uint)(sectorBaseId + (uint)i));
                    }
                }

                return TryPeekFreeId(out streamId);
            }
        }

        streamId = StreamId.NoStream;
        return false;
    }

    private void UpdateFreeTracking(uint id, StorageType type)
    {
        if (type is StorageType.Unallocated)
            MarkUnallocated(id);
        else
            MarkAllocated(id);
    }

    private void MarkAllocated(uint id)
    {
        if (id >= freshStartId && id < freshEndId)
        {
            if (id == freshStartId)
            {
                freshStartId++;
            }
            else
            {
                uint start = freshStartId;
                uint end = freshEndId;
                freshStartId = 0;
                freshEndId = 0;
                for (uint i = end; i > start; i--)
                {
                    uint candidate = i - 1;
                    if (candidate != id)
                        AddFreeId(candidate);
                }
            }

            return;
        }

        if (freeIdSet is not null && freeIdSet.Remove(id))
        {
            if (freeIdStack is { Count: > 0 } && freeIdStack.Peek() == id)
                freeIdStack.Pop();
        }
    }

    private void MarkUnallocated(uint id)
    {
        if (id >= nextUnscannedId)
            return;

        if (id >= freshStartId && id < freshEndId)
            return;

        AddFreeId(id);
    }

    private void AddFreeId(uint id)
    {
        freeIdSet ??= new HashSet<uint>();
        if (freeIdSet.Contains(id))
            return;

        freeIdStack ??= new Stack<uint>();
        if (freeIdStack.Count < MaxCachedFreeIds)
        {
            freeIdSet.Add(id);
            freeIdStack.Push(id);
            return;
        }

        // Cache is full: pull back the scan frontier so this slot will be rediscovered on scan
        if (id < nextUnscannedId)
        {
            nextUnscannedId = id;
            if (freshStartId >= nextUnscannedId)
            {
                freshStartId = 0;
                freshEndId = 0;
            }
            else if (freshEndId > nextUnscannedId)
            {
                freshEndId = nextUnscannedId;
            }
        }
    }

    public void Write(DirectoryEntry entry)
    {
        uint chainIndex = GetChainIndexAndEntryIndex(entry.Id, out long entryIndex);
        if (!fatChainEnumerator.MoveTo(chainIndex))
            throw new FileFormatException($"Directory entry {entry.Id} was not found.");

        CfbBinaryWriter writer = Context.Writer;
        writer.Position = fatChainEnumerator.CurrentSector.Position + (entryIndex * DirectoryEntry.Length);
        writer.Write(entry);
        UpdateFreeTracking(entry.Id, entry.Type);
    }

    /// <summary>
    /// Updates the start sector and length of a stream, keeping the other fields of its <see cref="DirectoryEntry"/>,
    /// since adding or removing entries changes them.
    /// </summary>
    public void UpdateDirectoryEntry(uint streamId, uint startSectorId, long length)
    {
        DirectoryEntry entry = GetDirectoryEntry(streamId);
        entry.StartSectorId = startSectorId;
        entry.StreamLength = length;
        Write(entry);
    }

    [ExcludeFromCodeCoverage]
    public IEnumerable<DirectoryEntry> Enumerate()
    {
        using DirectoryEntryEnumerator enumerator = new(this);
        while (enumerator.MoveNext())
        {
            yield return enumerator.Current;
        }
    }

#if NET10_0_OR_GREATER
    [ExcludeFromCodeCoverage]
    public Dictionary<StorageType, int> GetStorageTypeCounts() => Enumerate()
        .CountBy(e => e.Type)
        .ToDictionary();
#endif

    [ExcludeFromCodeCoverage]
    public void Validate()
    {
        DirectoryTree tree = new(ContextSite, StreamId.Root);
        tree.Validate();
    }

    [ExcludeFromCodeCoverage]
    public void WriteTrace(TextWriter writer)
    {
        DirectoryTree tree = new(ContextSite, StreamId.Root);
        tree.WriteTrace(writer);
    }
}
