using System.Collections;

namespace OpenMcdf;

/// <summary>
/// Enumerates the <see cref="MiniSector"/>s from the FAT chain for the mini FAT.
/// </summary>
internal sealed class MiniFatEnumerator : ContextBase, IEnumerator<FatEntry>
{
    private bool started = false;
    private uint index = uint.MaxValue;
    private uint value = uint.MaxValue;

    public MiniFatEnumerator(RootContextSite rootContextSite)
        : base(rootContextSite)
    {
    }

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    public MiniSector CurrentSector
    {
        get
        {
            ThrowHelper.ThrowIfEnumerationNotStarted(started);
            return new(value, Context.MiniSectorSize);
        }
    }

    /// <inheritdoc/>
    public FatEntry Current
    {
        get
        {
            ThrowHelper.ThrowIfEnumerationNotStarted(started);
            return new(index, value);
        }
    }

    /// <inheritdoc/>
    object IEnumerator.Current => Current;

    /// <inheritdoc/>
    public bool MoveNext()
    {
        if (!started)
        {
            started = true;
            return MoveTo(0);
        }

        if (index >= SectorType.Maximum)
            return false;

        uint next = index + 1;
        return MoveTo(next);
    }

    public bool MoveTo(uint index)
    {
        ThrowHelper.ThrowIfSectorIdIsInvalid(index);

        started = true;
        if (this.index == index)
            return true;

        if (Context.MiniFat.TryGetValue(index, out value))
        {
            this.index = index;
            return true;
        }

        this.index = uint.MaxValue;
        return false;
    }

    public bool MoveNextFreeEntry(uint maxIndex = SectorType.Maximum)
    {
        while (MoveNext() && index <= maxIndex)
        {
            if (value == SectorType.Free)
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public void Reset()
    {
        started = false;
        index = uint.MaxValue;
        value = uint.MaxValue;
    }
}
