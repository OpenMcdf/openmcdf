using System.Diagnostics;

namespace OpenMcdf;

/// <summary>
/// Provides a <inheritdoc cref="Stream"/> for a stream object in a compound file./>.
/// </summary>
internal sealed class FatStream : Stream
{
    readonly RootContextSite rootContextSite;
    readonly uint directoryEntryId;
    readonly FatChainEnumerator chain;
    uint startSectorId;
    long length;
    long position;
    bool isDirectoryEntryDirty;
    bool isDisposed;

    private RootContext Context => rootContextSite.Context;

    private long MaxStreamLength => Context.MaxStreamLength;

    internal FatStream(RootContextSite rootContextSite, DirectoryEntry directoryEntry)
        : this(rootContextSite, directoryEntry.Id, directoryEntry.StartSectorId, directoryEntry.StreamLength)
    {
    }

    internal FatStream(RootContextSite rootContextSite, uint directoryEntryId, uint startSectorId, long length)
    {
        this.rootContextSite = rootContextSite;
        this.directoryEntryId = directoryEntryId;
        this.startSectorId = startSectorId;
        this.length = length;
        chain = new(rootContextSite, startSectorId);
    }

    internal long ChainCapacity => ((Length + Context.SectorSize - 1) / Context.SectorSize) * Context.SectorSize;

    /// <inheritdoc/>
    public override bool CanRead => !isDisposed;

    /// <inheritdoc/>
    public override bool CanSeek => !isDisposed;

    /// <inheritdoc/>
    public override bool CanWrite => !isDisposed && Context.CanWrite;

    /// <inheritdoc/>
    public override long Length => length;

    /// <inheritdoc/>
    public override long Position
    {
        get => position;
        set => Seek(value, SeekOrigin.Begin);
    }

    /// <inheritdoc/>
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
                chain.Dispose();
                isDisposed = true;
            }
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    public override void Flush()
    {
        this.ThrowIfDisposed(isDisposed);

        if (isDirectoryEntryDirty)
        {
            Context.DirectoryEntries.UpdateDirectoryEntry(directoryEntryId, startSectorId, length);
            isDirectoryEntryDirty = false;
        }

        if (CanWrite)
            Context.Writer.Flush();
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

    internal MiniFatStream SwitchToMiniFatStream(long length)
    {
        long originalLength = this.length;
        long originalPosition = Position;

        MiniFatStream miniFatStream = new(rootContextSite, directoryEntryId, StreamId.NoStream, 0);

        try
        {
            miniFatStream.SetLength(length, 0);

            this.length = length;
            Position = 0;
            CopyTo(miniFatStream);
            miniFatStream.Position = originalPosition;

            this.length = originalLength;
            SetLength(0);
            isDirectoryEntryDirty = false; // Ownership of the directory entry is transferred to the mini FAT stream.

            return miniFatStream;
        }
        catch
        {
            this.length = originalLength;
            Position = originalPosition;
            miniFatStream.Discard();

            throw;
        }
    }

    uint GetFatChainIndexAndSectorOffset(long offset, out long sectorOffset) => (uint)Math.DivRem(offset, Context.SectorSize, out sectorOffset);

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        this.ThrowIfDisposed(isDisposed);

        if (count == 0)
            return 0;

        int maxCount = (int)Math.Min(Math.Max(Length - position, 0), int.MaxValue);
        if (maxCount == 0)
            return 0;

        uint chainIndex = GetFatChainIndexAndSectorOffset(position, out long sectorOffset);
        if (!chain.MoveTo(chainIndex))
            throw new FileFormatException($"The FAT chain was shorter than the stream length.");

        int realCount = Math.Min(count, maxCount);
        int readCount = 0;
        while (true)
        {
            Sector sector = chain.CurrentSector;
            int remaining = realCount - readCount;
            long readLength = Math.Min(remaining, sector.Length - sectorOffset);
            Context.Reader.Position = sector.Position + sectorOffset;
            int localOffset = offset + readCount;
            int read = Context.Reader.Read(buffer, localOffset, (int)readLength);
            if (read == 0)
                return readCount;
            position += read;
            readCount += read;
            if (readCount >= realCount)
                return readCount;

            // The base stream may read less than requested, so only move to the next sector once this one is read
            sectorOffset += read;
            if (sectorOffset < sector.Length)
                continue;

            sectorOffset = 0;
            if (!chain.MoveNext())
                throw new FileFormatException($"The FAT chain was shorter than the stream length.");
        }
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin)
    {
        this.ThrowIfDisposed(isDisposed);

        long newPosition = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentException("Invalid seek origin.", nameof(origin)),
        };

        if (newPosition < 0)
            ThrowHelper.ThrowSeekBeforeOrigin();
        ThrowHelper.ThrowIfSeekBeyondMaximumLength(newPosition, MaxStreamLength, nameof(offset));
        position = newPosition;
        return newPosition;
    }

    /// <inheritdoc/>
    public override void SetLength(long value) => SetLength(value, value);

    internal void SetLength(long value, long zeroFillEnd)
    {
        this.ThrowIfDisposed(isDisposed);

        long originalLength = length;
        uint requiredChainLength = (uint)((value + Context.SectorSize - 1) / Context.SectorSize);
        if (value > ChainCapacity)
            startSectorId = chain.Extend(requiredChainLength);
        else if (value <= ChainCapacity - Context.SectorSize)
            startSectorId = chain.Shrink(requiredChainLength);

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

        uint chainIndex = GetFatChainIndexAndSectorOffset(startOffset, out long sectorOffset);
        if (!chain.MoveTo(chainIndex))
            throw new FileFormatException($"The FAT chain was shorter than the stream length.");

        byte[] zeroData = SectorDataCache.GetZeroSectorData(Context.SectorSize);
        CfbBinaryWriter writer = Context.Writer;
        long remaining = endOffset - startOffset;
        while (true)
        {
            Sector sector = chain.CurrentSector;
            int writeLength = (int)Math.Min(remaining, sector.Length - sectorOffset);
            writer.Position = sector.Position + sectorOffset;
            writer.Write(zeroData, 0, writeLength);
            Context.ExtendStreamLength(sector.EndPosition);
            remaining -= writeLength;
            if (remaining <= 0)
                return;

            sectorOffset = 0;
            if (!chain.MoveNext())
                throw new FileFormatException($"The FAT chain was shorter than the stream length.");
        }
    }

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count)
    {
        this.ThrowIfDisposed(isDisposed);

        if (count == 0)
            return;

        uint chainIndex = GetFatChainIndexAndSectorOffset(position, out long sectorOffset);

        CfbBinaryWriter writer = Context.Writer;
        int writeCount = 0;
        uint lastIndex = 0;
        do
        {
            // Extending resets the chain enumerator, so move to the index again
            while (!chain.MoveTo(chainIndex))
            {
                lastIndex = chain.ExtendFrom(lastIndex);
                if (SectorType.IsFreeOrEndOfChain(startSectorId))
                {
                    startSectorId = lastIndex;
                    isDirectoryEntryDirty = true;
                }
            }

            Sector sector = chain.CurrentSector;
            writer.Position = sector.Position + sectorOffset;
            int remaining = count - writeCount;
            int localOffset = offset + writeCount;
            long writeLength = Math.Min(remaining, sector.Length - sectorOffset);
            writer.Write(buffer, localOffset, (int)writeLength);
            Context.ExtendStreamLength(sector.EndPosition);
            Debug.Assert(Context.Length >= Context.Stream.Length);
            position += writeLength;
            writeCount += (int)writeLength;
            sectorOffset = 0;
            chainIndex++;
        } while (writeCount < count);

        if (position > Length)
        {
            length = position;
            isDirectoryEntryDirty = true;
        }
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

        uint chainIndex = GetFatChainIndexAndSectorOffset(position, out long sectorOffset);
        if (!chain.MoveTo(chainIndex))
            throw new FileFormatException($"The FAT chain was shorter than the stream length.");

        int realCount = Math.Min(buffer.Length, maxCount);
        int readCount = 0;
        while (true)
        {
            Sector sector = chain.CurrentSector;
            int remaining = realCount - readCount;
            long readLength = Math.Min(remaining, sector.Length - sectorOffset);
            Context.Reader.Position = sector.Position + sectorOffset;
            int localOffset = readCount;
            Span<byte> slice = buffer.Slice(localOffset, (int)readLength);
            int read = Context.Reader.Read(slice);
            if (read == 0)
                return readCount;
            position += read;
            readCount += read;
            if (readCount >= realCount)
                return readCount;

            // The base stream may read less than requested, so only move to the next sector once this one is read
            sectorOffset += read;
            if (sectorOffset < sector.Length)
                continue;

            sectorOffset = 0;
            if (!chain.MoveNext())
                throw new FileFormatException($"The FAT chain was shorter than the stream length.");
        }
    }

    public override void WriteByte(byte value) => this.WriteByteCore(value);

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        this.ThrowIfDisposed(isDisposed);

        if (buffer.Length == 0)
            return;

        uint chainIndex = GetFatChainIndexAndSectorOffset(position, out long sectorOffset);

        CfbBinaryWriter writer = Context.Writer;
        int writeCount = 0;
        uint lastIndex = 0;
        do
        {
            // Extending resets the chain enumerator, so move to the index again
            while (!chain.MoveTo(chainIndex))
            {
                lastIndex = chain.ExtendFrom(lastIndex);
                if (SectorType.IsFreeOrEndOfChain(startSectorId))
                {
                    startSectorId = lastIndex;
                    isDirectoryEntryDirty = true;
                }
            }

            Sector sector = chain.CurrentSector;
            writer.Position = sector.Position + sectorOffset;
            int remaining = buffer.Length - writeCount;
            int localOffset = writeCount;
            long writeLength = Math.Min(remaining, sector.Length - sectorOffset);
            ReadOnlySpan<byte> slice = buffer.Slice(localOffset, (int)writeLength);
            writer.Write(slice);
            Context.ExtendStreamLength(sector.EndPosition);
            position += writeLength;
            writeCount += (int)writeLength;
            sectorOffset = 0;
            chainIndex++;
        } while (writeCount < buffer.Length);

        if (position > Length)
        {
            length = position;
            isDirectoryEntryDirty = true;
        }
    }

#endif
}
