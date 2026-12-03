using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace OpenMcdf;

/// <summary>
/// Reads CFB data types from a stream.
/// </summary>
internal sealed class CfbBinaryReader : BinaryReader
{
    readonly byte[] guidBuffer = new byte[16];
    readonly byte[] buffer = new byte[DirectoryEntry.NameFieldLength];
    readonly bool strict;

    public CfbBinaryReader(Stream input, bool strict = false)
        : base(input, Encoding.Unicode, true)
    {
        this.strict = strict;
    }

    public long Position
    {
        get => BaseStream.Position;
        set => BaseStream.Position = value;
    }

    void ReadExactly(byte[] buffer, int offset, int count) => BaseStream.ReadExactly(buffer, offset, count);

    public Guid ReadGuid()
    {
        BaseStream.ReadExactly(guidBuffer, 0, guidBuffer.Length);

        return new Guid(guidBuffer);
    }

    public Header ReadHeader()
    {
        try
        {
            return ReadHeaderCore();
        }
        catch (EndOfStreamException exception)
        {
            throw new FileFormatException("Header is truncated.", exception);
        }
    }

    Header ReadHeaderCore()
    {
        Header header = new();
        ReadExactly(buffer, 0, Header.Signature.Length);
        Span<byte> signature = buffer.AsSpan(0, Header.Signature.Length);
        if (!signature.SequenceEqual(Header.Signature))
            throw new FileFormatException("Invalid header signature.");
        header.CLSID = ReadGuid();
        if (strict && header.CLSID != Guid.Empty)
            throw new FileFormatException($"Invalid header CLSID: {header.CLSID}.");
        header.MinorVersion = ReadUInt16();
        header.MajorVersion = ReadUInt16();
        if (header.MajorVersion is not (ushort)Version.V3 and not (ushort)Version.V4)
            throw new FileFormatException($"Unsupported major version: {header.MajorVersion}.");
        else if (header.MinorVersion is not Header.ExpectedMinorVersion)
            Trace.WriteLine($"Unexpected minor version: {header.MinorVersion}.");
        ushort byteOrder = ReadUInt16();
        if (byteOrder != Header.LittleEndian)
            throw new FileFormatException($"Unsupported byte order: {byteOrder:X4}. Only little-endian is supported ({Header.LittleEndian:X4}).");
        header.SectorShift = ReadUInt16();
        header.MiniSectorShift = ReadUInt16();
        FillBuffer(6);
        header.DirectorySectorCount = ReadUInt32();
        header.FatSectorCount = ReadUInt32();
        header.FirstDirectorySectorId = ReadUInt32();
        ThrowHelper.ThrowIfStreamIdIsInvalidInPractice(header.FirstDirectorySectorId);
        header.TransactionSignatureNumber = ReadUInt32();
        uint miniStreamCutoffSize = ReadUInt32();
        if (miniStreamCutoffSize != Header.MiniStreamCutoffSize)
            throw new FileFormatException($"Mini stream cutoff size must be {Header.MiniStreamCutoffSize} bytes.");
        header.FirstMiniFatSectorId = ReadUInt32();
        ThrowHelper.ThrowIfStreamIdIsInvalidInPractice(header.FirstMiniFatSectorId);
        header.MiniFatSectorCount = ReadUInt32();
        header.FirstDifatSectorId = ReadUInt32();
        ThrowHelper.ThrowIfStreamIdIsInvalidInPractice(header.FirstDifatSectorId);
        header.DifatSectorCount = ReadUInt32();

        for (int i = 0; i < Header.DifatArrayLength; i++)
        {
            header.Difat[i] = ReadUInt32();
        }

        return header;
    }

    public StorageType ReadStorageType()
    {
        var type = (StorageType)ReadByte();
        if (type is not StorageType.Storage and not StorageType.Stream and not StorageType.Root and not StorageType.Unallocated)
            throw new FileFormatException($"Invalid storage type: {type}.");
        return type;
    }

    public NodeColor ReadColor()
    {
        var color = (NodeColor)ReadByte();
        if (color is not NodeColor.Black and not NodeColor.Red)
            throw new FileFormatException($"Invalid node color: {color}.");
        return color;
    }

    public DirectoryEntry ReadDirectoryEntry(Version version, uint sid, long maxStreamLength)
    {
        if (version is not Version.V3 and not Version.V4)
            throw new ArgumentException($"Unsupported version: {version}.", nameof(version));

        DirectoryEntry entry;
        try
        {
            ReadExactly(buffer, 0, DirectoryEntry.NameFieldLength);

            entry = new()
            {
                Id = sid,
                NameLength = ReadUInt16(),
                Type = ReadStorageType(),
                Color = ReadColor(),
                LeftSiblingId = ReadUInt32(),
                RightSiblingId = ReadUInt32(),
                ChildId = ReadUInt32(),
                CLSID = ReadGuid(),
                StateBits = ReadUInt32(),
                CreationTime = ReadUInt64(),
                ModifiedTime = ReadUInt64(),
                StartSectorId = ReadUInt32(),
            };

            if (version == Version.V3)
            {
                entry.StreamLength = ReadUInt32();
                ReadUInt32(); // Read unused 4 bytes
            }
            else if (version == Version.V4)
            {
                entry.StreamLength = ReadInt64();
            }
        }
        catch (EndOfStreamException exception)
        {
            throw new FileFormatException("Directory entry is truncated.", exception);
        }

        for (int i = 0; i < DirectoryEntry.MaxNameLength; i++)
            entry.Name[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(i * sizeof(char)));

        // Name length is clamped and validated when reading or creating new entries.
        if (strict)
        {
            if (entry.NameLength % 2 != 0)
                throw new FileFormatException($"Name length {entry.NameLength} is not a multiple of 2.");
            if (entry.NameLength > DirectoryEntry.NameFieldLength)
                throw new FileFormatException($"Name length {entry.NameLength} exceeds maximum value {DirectoryEntry.NameFieldLength}.");
            if (entry.NameLength > 0 && entry.Name[(entry.NameLength / sizeof(char)) - 1] != '\0')
                throw new FileFormatException("Name must be null-terminated.");
        }

        ThrowHelper.ThrowIfStreamIdIsInvalid(entry.LeftSiblingId);
        ThrowHelper.ThrowIfStreamIdIsInvalid(entry.RightSiblingId);
        ThrowHelper.ThrowIfStreamIdIsInvalid(entry.ChildId);

        if (strict)
        {
            if (entry.Type is StorageType.Stream or StorageType.Root && entry.CreationTime != 0)
                throw new FileFormatException("Creation time must be zero for streams and root.");

            if (entry.Type is StorageType.Stream && entry.ModifiedTime != 0)
                throw new FileFormatException("Modified time must be zero for streams.");
        }

        if (entry.Type is StorageType.Stream or StorageType.Root)
        {
            ThrowHelper.ThrowIfStreamIdIsInvalidInPractice(entry.StartSectorId);
        }
        else if (entry.Type is StorageType.Storage)
        {
            // Only 0 is valid for storage entries. However, NoStream and EndOfChain are used incorrectly in practice.
            if (strict && entry.StartSectorId is not 0 and not SectorType.EndOfChain and not StreamId.NoStream)
                throw new FileFormatException($"Invalid stream ID: {entry.StartSectorId:X8}.");
        }

        if (entry.Type is StorageType.Stream or StorageType.Root)
        {
            if (entry.StreamLength < 0L)
                throw new FileFormatException("Stream length is negative.");

            long maxStreamLengthForVersion = version == Version.V3 ? DirectoryEntry.MaxV3StreamLength : maxStreamLength;
            if (entry.StreamLength > maxStreamLengthForVersion)
                throw new FileFormatException($"Stream length {entry.StreamLength} exceeds maximum value {maxStreamLengthForVersion}.");
        }
        else if (entry.Type is StorageType.Storage && entry.StreamLength is not 0L && strict)
        {
            throw new FileFormatException("Stream length must be zero for storages.");
        }

        return entry;
    }
}
