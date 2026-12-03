namespace OpenMcdf;

/// <summary>
/// Provides a <see cref="Stream"/> for reading a <see cref="DirectoryEntry"/> from the mini FAT stream.
/// </summary>
internal sealed class MiniFatStream : Stream
{
    readonly RootContextSite rootContextSite;
    readonly uint directoryEntryId;
    readonly MiniFatChainEnumerator miniChain;
    uint startSectorId;
    long length;
    long position;
    bool isDisposed;
    bool isDirectoryEntryDirty;

    internal MiniFatStream(RootContextSite rootContextSite, DirectoryEntry directoryEntry)
        : this(rootContextSite, directoryEntry.Id, directoryEntry.StartSectorId, directoryEntry.StreamLength)
    {
    }

    internal MiniFatStream(RootContextSite rootContextSite, uint directoryEntryId, uint startSectorId, long length)
    {
        this.rootContextSite = rootContextSite;
        this.directoryEntryId = directoryEntryId;
        this.startSectorId = startSectorId;
        this.length = length;
        miniChain = new(rootContextSite, startSectorId);
    }

    RootContext Context => rootContextSite.Context;

    long MaxStreamLength => Context.MaxStreamLength;

    internal long ChainCapacity => ((Length + Context.MiniSectorSize - 1) / Context.MiniSectorSize) * Context.MiniSectorSize;

    public override bool CanRead => !isDisposed;

    public override bool CanSeek => !isDisposed;

    public override bool CanWrite => !isDisposed && Context.CanWrite;

    public override long Length => length;

    public override long Position
    {
        get => position;
        set => Seek(value, SeekOrigin.Begin);
    }

    protected override void Dispose(bool disposing)
    {
        if (!isDisposed)
        {
            try
            {
                Flush();
            }
            finally
            {
                miniChain.Dispose();
                isDisposed = true;
            }
        }

        base.Dispose(disposing);
    }

    public override void Flush()
    {
        this.ThrowIfDisposed(isDisposed);

        if (isDirectoryEntryDirty)
        {
            Context.DirectoryEntries.UpdateDirectoryEntry(directoryEntryId, startSectorId, length);
            isDirectoryEntryDirty = false;
        }

        Context.MiniStream.Flush();
    }

    internal void Discard()
    {
        try
        {
            SetLength(0);
        }
        finally
        {
            isDirectoryEntryDirty = false;
            Dispose();
        }
    }

    internal FatStream SwitchToFatStream(long length) => SwitchToFatStream(length, length);

    internal FatStream SwitchToFatStream(long length, long zeroFillEnd)
    {
        long originalLength = this.length;
        long originalPosition = Position;

        FatStream fatStream = new(rootContextSite, directoryEntryId, StreamId.NoStream, 0);

        try
        {
            fatStream.SetLength(length, 0);

            Position = 0;
            CopyTo(fatStream);

            long zeroEnd = Math.Min(length, zeroFillEnd);
            if (zeroEnd > originalLength)
                fatStream.ZeroFill(originalLength, zeroEnd);

            fatStream.Position = originalPosition;

            SetLength(0);
            isDirectoryEntryDirty = false; // Ownership of the directory entry is transferred to the new fat stream

            return fatStream;
        }
        catch
        {
            Position = originalPosition;
            fatStream.Discard();

            throw;
        }
    }

    uint GetMiniFatChainIndexAndSectorOffset(long offset, out long sectorOffset) => (uint)Math.DivRem(offset, Context.MiniSectorSize, out sectorOffset);

    public override int Read(byte[] buffer, int offset, int count)
    {
        this.ThrowIfDisposed(isDisposed);

        if (count == 0)
            return 0;

        int maxCount = (int)Math.Min(Math.Max(Length - position, 0), int.MaxValue);
        if (maxCount == 0)
            return 0;

        uint chainIndex = GetMiniFatChainIndexAndSectorOffset(position, out long sectorOffset);
        if (!miniChain.MoveTo(chainIndex))
            throw new FileFormatException($"The mini FAT chain was shorter than the stream length.");

        FatStream miniStream = Context.MiniStream;
        int realCount = Math.Min(count, maxCount);
        int readCount = 0;
        while (true)
        {
            MiniSector miniSector = miniChain.CurrentSector;
            int remaining = realCount - readCount;
            long readLength = Math.Min(remaining, miniSector.Length - sectorOffset);
            miniStream.Position = miniSector.Position + sectorOffset;
            int localOffset = offset + readCount;
            int read = miniStream.Read(buffer, localOffset, (int)readLength);
            if (read == 0)
                return readCount;
            position += read;
            readCount += read;
            if (readCount >= realCount)
                return readCount;

            // The base stream may read less than requested, so only move to the next sector once this one is read
            sectorOffset += read;
            if (sectorOffset < miniSector.Length)
                continue;

            sectorOffset = 0;
            if (!miniChain.MoveNext())
                throw new FileFormatException($"The mini FAT chain was shorter than the stream length.");
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        this.ThrowIfDisposed(isDisposed);

        long newPosition = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentException("Invalid seek origin", nameof(origin)),
        };

        if (newPosition < 0)
            ThrowHelper.ThrowSeekBeforeOrigin();
        ThrowHelper.ThrowIfSeekBeyondMaximumLength(newPosition, MaxStreamLength, nameof(offset));
        position = newPosition;
        return newPosition;
    }

    public override void SetLength(long value) => SetLength(value, value);

    internal void SetLength(long value, long zeroFillEnd)
    {
        if (value >= Header.MiniStreamCutoffSize)
            throw new ArgumentOutOfRangeException(nameof(value));

        this.ThrowIfDisposed(isDisposed);

        long originalLength = length;
        uint requiredChainLength = (uint)((value + Context.MiniSectorSize - 1) / Context.MiniSectorSize);
        if (value > ChainCapacity)
            startSectorId = miniChain.Extend(requiredChainLength);
        else if (value <= ChainCapacity - Context.MiniSectorSize)
            startSectorId = miniChain.Shrink(requiredChainLength);

        length = value;
        isDirectoryEntryDirty = true;

        long zeroEnd = Math.Min(value, zeroFillEnd);
        if (zeroEnd > originalLength)
            ZeroFill(originalLength, zeroEnd);
    }

    internal void ZeroFill(long startOffset, long endOffset)
    {
        if (endOffset <= startOffset)
            return;

        uint chainIndex = GetMiniFatChainIndexAndSectorOffset(startOffset, out long sectorOffset);
        if (!miniChain.MoveTo(chainIndex))
            throw new FileFormatException($"The mini FAT chain was shorter than the stream length.");

        byte[] zeroData = SectorDataCache.GetZeroSectorData(Context.MiniSectorSize);
        FatStream miniStream = Context.MiniStream;
        long remaining = endOffset - startOffset;
        while (true)
        {
            MiniSector miniSector = miniChain.CurrentSector;
            int writeLength = (int)Math.Min(remaining, miniSector.Length - sectorOffset);
            miniStream.Seek(miniSector.Position + sectorOffset, SeekOrigin.Begin);
            miniStream.Write(zeroData, 0, writeLength);
            remaining -= writeLength;
            if (remaining <= 0)
                return;

            sectorOffset = 0;
            if (!miniChain.MoveNext())
                throw new FileFormatException($"The mini FAT chain was shorter than the stream length.");
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        this.ThrowIfDisposed(isDisposed);

        if (count == 0)
            return;

        if (position + count > ChainCapacity)
            SetLength(position + count, position);

        uint chainIndex = GetMiniFatChainIndexAndSectorOffset(position, out long sectorOffset);
        if (!miniChain.MoveTo(chainIndex))
            throw new FileFormatException($"Failed to move to mini FAT chain index: {chainIndex}.");

        FatStream miniStream = Context.MiniStream;
        int writeCount = 0;
        do
        {
            MiniSector miniSector = miniChain.CurrentSector;
            long basePosition = miniSector.Position + sectorOffset;
            miniStream.Seek(basePosition, SeekOrigin.Begin);
            int remaining = count - writeCount;
            int localOffset = offset + writeCount;
            long writeLength = Math.Min(remaining, Context.MiniSectorSize - sectorOffset);
            miniStream.Write(buffer, localOffset, (int)writeLength);
            position += writeLength;
            writeCount += (int)writeLength;
            if (position > Length)
            {
                length = position;
                isDirectoryEntryDirty = true;
            }
            sectorOffset = 0;
            if (writeCount >= count)
                return;
        } while (miniChain.MoveNext());

        // Should be impossible since the chain length was validated
        throw new InvalidOperationException($"The end of mini FAT chain was reached.");
    }

#if !NETSTANDARD2_0 && !NETFRAMEWORK

    public override int ReadByte() => this.ReadByteCore();

    public override int Read(Span<byte> buffer)
    {
        this.ThrowIfDisposed(isDisposed);

        if (buffer.Length == 0)
            return 0;

        int maxCount = (int)Math.Min(Math.Max(Length - position, 0), int.MaxValue);
        if (maxCount == 0)
            return 0;

        uint chainIndex = GetMiniFatChainIndexAndSectorOffset(position, out long sectorOffset);
        if (!miniChain.MoveTo(chainIndex))
            throw new FileFormatException($"The mini FAT chain was shorter than the stream length.");

        FatStream miniStream = Context.MiniStream;
        int realCount = Math.Min(buffer.Length, maxCount);
        int readCount = 0;
        while (true)
        {
            MiniSector miniSector = miniChain.CurrentSector;
            int remaining = realCount - readCount;
            long readLength = Math.Min(remaining, miniSector.Length - sectorOffset);
            miniStream.Position = miniSector.Position + sectorOffset;
            int localOffset = readCount;
            Span<byte> slice = buffer.Slice(localOffset, (int)readLength);
            int read = miniStream.Read(slice);
            if (read == 0)
                return readCount;
            position += read;
            readCount += read;
            if (readCount >= realCount)
                return readCount;

            // The base stream may read less than requested, so only move to the next sector once this one is read
            sectorOffset += read;
            if (sectorOffset < miniSector.Length)
                continue;

            sectorOffset = 0;
            if (!miniChain.MoveNext())
                throw new FileFormatException($"The mini FAT chain was shorter than the stream length.");
        }
    }

    public override void WriteByte(byte value) => this.WriteByteCore(value);

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        this.ThrowIfDisposed(isDisposed);

        if (buffer.Length == 0)
            return;

        if (position + buffer.Length > ChainCapacity)
            SetLength(position + buffer.Length, position);

        uint chainIndex = GetMiniFatChainIndexAndSectorOffset(position, out long sectorOffset);
        if (!miniChain.MoveTo(chainIndex))
            throw new FileFormatException($"Failed to move to mini FAT chain index: {chainIndex}.");

        FatStream miniStream = Context.MiniStream;
        int writeCount = 0;
        do
        {
            MiniSector miniSector = miniChain.CurrentSector;
            long basePosition = miniSector.Position + sectorOffset;
            miniStream.Seek(basePosition, SeekOrigin.Begin);
            int remaining = buffer.Length - writeCount;
            int localOffset = writeCount;
            long writeLength = Math.Min(remaining, Context.MiniSectorSize - sectorOffset);
            ReadOnlySpan<byte> slice = buffer.Slice(localOffset, (int)writeLength);
            miniStream.Write(slice);
            position += writeLength;
            writeCount += (int)writeLength;
            if (position > Length)
            {
                length = position;
                isDirectoryEntryDirty = true;
            }
            sectorOffset = 0;
            if (writeCount >= buffer.Length)
                return;
        } while (miniChain.MoveNext());

        // Should be impossible since the chain length was validated
        throw new InvalidOperationException($"The end of mini FAT chain was reached.");
    }

#endif
}
