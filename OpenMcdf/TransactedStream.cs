namespace OpenMcdf;

/// <summary>
/// Stores modifications to a CFB stream that can be committed or reverted.
/// </summary>
internal sealed class TransactedStream : Stream
{
    readonly RootContextSite rootContextSite;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Non-dispose ownership")]
    readonly Stream originalStream;
    readonly Dictionary<uint, long> dirtySectorPositions = new();
    readonly byte[] buffer;
    long length;

    RootContext Context => rootContextSite.Context;

    public TransactedStream(RootContextSite rootContextSite, Stream originalStream, Stream overlayStream)
    {
        this.rootContextSite = rootContextSite;
        this.originalStream = originalStream;
        OverlayStream = overlayStream;
        buffer = new byte[Context.SectorSize];
        length = originalStream.Length;
    }

    protected override void Dispose(bool disposing)
    {
        // Original stream might be owned by the caller
        OverlayStream.Dispose();

        base.Dispose(disposing);
    }

    public Stream OverlayStream { get; }

    /// <summary>
    /// Gets a value indicating whether there are modifications that have not been committed or reverted.
    /// </summary>
    public bool IsDirty => dirtySectorPositions.Count > 0;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => true;

    public override long Length => length;

    public override long Position
    {
        get => originalStream.Position;
        set => originalStream.Position = value;
    }

    public override void Flush() => OverlayStream.Flush();

    uint GetFatChainIndexAndSectorOffset(long offset, out long sectorOffset) => (uint)Math.DivRem(offset, Context.SectorSize, out sectorOffset);

    public override int Read(byte[] buffer, int offset, int count)
    {
        ThrowHelper.ThrowIfStreamArgumentsAreInvalid(buffer, offset, count);

        if (count == 0)
            return 0;

        int totalRead = 0;
        do
        {
            long currentPosition = originalStream.Position;
            if (currentPosition >= length)
                break;

            uint sectorId = GetFatChainIndexAndSectorOffset(currentPosition, out long sectorOffset);
            int remainingFromSector = Context.SectorSize - (int)sectorOffset;
            int localCount = (int)Math.Min(Math.Min(count - totalRead, remainingFromSector), length - currentPosition);

            int read;
            if (dirtySectorPositions.TryGetValue(sectorId, out long overlayPosition))
            {
                OverlayStream.Position = overlayPosition + sectorOffset;
                read = OverlayStream.Read(buffer, offset + totalRead, localCount);
                originalStream.Seek(read, SeekOrigin.Current);
            }
            else if (currentPosition < originalStream.Length)
            {
                read = originalStream.Read(buffer, offset + totalRead, localCount);
            }
            else
            {
                // Unwritten gap sector between originalStream.Length and a dirty sector beyond it
                Array.Clear(buffer, offset + totalRead, localCount);
                originalStream.Position = currentPosition + localCount;
                read = localCount;
            }

            if (read == 0)
                break;

            totalRead += read;
        } while (totalRead < count);

        return totalRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (origin == SeekOrigin.End)
            return originalStream.Seek(length + offset, SeekOrigin.Begin);

        return originalStream.Seek(offset, origin);
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    void CopyExistingSectorToOverlay(long sectorStart, long overlayPosition)
    {
        originalStream.Position = sectorStart;
        int existingLength = (int)Math.Min(buffer.Length, originalStream.Length - sectorStart);
        originalStream.ReadExactly(buffer, 0, existingLength);
        if (existingLength < buffer.Length)
            Array.Clear(buffer, existingLength, buffer.Length - existingLength);

        OverlayStream.Position = overlayPosition;
        OverlayStream.Write(buffer, 0, buffer.Length);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ThrowHelper.ThrowIfStreamArgumentsAreInvalid(buffer, offset, count);

        int totalWritten = 0;
        while (totalWritten < count)
        {
            uint sectorId = GetFatChainIndexAndSectorOffset(originalStream.Position, out long sectorOffset);
            int remainingFromSector = Context.SectorSize - (int)sectorOffset;
            int localCount = Math.Min(count - totalWritten, remainingFromSector);

            bool added = false;
            if (!dirtySectorPositions.TryGetValue(sectorId, out long overlayPosition))
            {
                overlayPosition = OverlayStream.Length;
                dirtySectorPositions.Add(sectorId, overlayPosition);
                added = true;
            }

            long originalPosition = originalStream.Position;
            long sectorStart = originalPosition - sectorOffset;
            if (added && localCount != Context.SectorSize && sectorStart < originalStream.Length)
                CopyExistingSectorToOverlay(sectorStart, overlayPosition);

            OverlayStream.Position = overlayPosition + sectorOffset;
            OverlayStream.Write(buffer, offset + totalWritten, localCount);
            if (OverlayStream.Length < overlayPosition + Context.SectorSize)
                OverlayStream.SetLength(overlayPosition + Context.SectorSize);
            originalStream.Position = originalPosition + localCount;
            long sectorEnd = sectorStart + Context.SectorSize;
            if (length < sectorEnd)
                length = sectorEnd;
            totalWritten += localCount;
        }
    }

    public void Commit(long? targetLength = null)
    {
        foreach (KeyValuePair<uint, long> entry in dirtySectorPositions)
        {
            long position = (long)entry.Key * Context.SectorSize;
            if (targetLength.HasValue && position >= targetLength.Value)
                continue;

            OverlayStream.Position = entry.Value;
            OverlayStream.ReadExactly(buffer, 0, buffer.Length);

            originalStream.Position = position;
            originalStream.Write(buffer, 0, buffer.Length);
        }

        if (targetLength.HasValue && originalStream.Length != targetLength.Value)
            originalStream.SetLength(targetLength.Value);

        originalStream.Flush();
        dirtySectorPositions.Clear();
        OverlayStream.SetLength(0);
        length = originalStream.Length;
    }

    public void Revert()
    {
        dirtySectorPositions.Clear();
        OverlayStream.SetLength(0);
        length = originalStream.Length;
    }

#if !NETSTANDARD2_0 && !NETFRAMEWORK

    public override int ReadByte() => this.ReadByteCore();

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
            return 0;

        int totalRead = 0;
        do
        {
            long currentPosition = originalStream.Position;
            if (currentPosition >= length)
                break;

            uint sectorId = (uint)Math.DivRem(currentPosition, Context.SectorSize, out long sectorOffset);
            int remainingFromSector = Context.SectorSize - (int)sectorOffset;
            int localCount = (int)Math.Min(Math.Min(buffer.Length - totalRead, remainingFromSector), length - currentPosition);

            Span<byte> slice = buffer.Slice(totalRead, localCount);
            int read;
            if (dirtySectorPositions.TryGetValue(sectorId, out long overlayPosition))
            {
                OverlayStream.Position = overlayPosition + sectorOffset;
                read = OverlayStream.Read(slice);
                originalStream.Seek(read, SeekOrigin.Current);
            }
            else if (currentPosition < originalStream.Length)
            {
                read = originalStream.Read(slice);
            }
            else
            {
                slice.Clear();
                originalStream.Position = currentPosition + localCount;
                read = localCount;
            }

            if (read == 0)
                break;

            totalRead += read;
        } while (totalRead < buffer.Length);

        return totalRead;
    }

    public override void WriteByte(byte value) => this.WriteByteCore(value);

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        int totalWritten = 0;
        while (totalWritten < buffer.Length)
        {
            uint sectorId = (uint)Math.DivRem(originalStream.Position, Context.SectorSize, out long sectorOffset);
            int remainingFromSector = Context.SectorSize - (int)sectorOffset;
            int localCount = Math.Min(buffer.Length - totalWritten, remainingFromSector);

            bool added = false;
            if (!dirtySectorPositions.TryGetValue(sectorId, out long overlayPosition))
            {
                overlayPosition = OverlayStream.Length;
                dirtySectorPositions.Add(sectorId, overlayPosition);
                added = true;
            }

            long originalPosition = originalStream.Position;
            long sectorStart = originalPosition - sectorOffset;
            if (added && localCount != Context.SectorSize && sectorStart < originalStream.Length)
                CopyExistingSectorToOverlay(sectorStart, overlayPosition);

            OverlayStream.Position = overlayPosition + sectorOffset;
            OverlayStream.Write(buffer.Slice(totalWritten, localCount));
            if (OverlayStream.Length < overlayPosition + Context.SectorSize)
                OverlayStream.SetLength(overlayPosition + Context.SectorSize);
            originalStream.Position = originalPosition + localCount;
            long sectorEnd = sectorStart + Context.SectorSize;
            if (length < sectorEnd)
                length = sectorEnd;
            totalWritten += localCount;
        }
    }

#endif
}
