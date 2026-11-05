namespace DataSynx.Core.Chunking;

/// <summary>A chunk produced by <see cref="StreamChunker"/>.</summary>
/// <param name="Offset">Offset of the chunk within the input.</param>
/// <param name="Data">
/// The chunk's bytes. Only valid until the enumerator advances: copy or fully process it before
/// requesting the next chunk.
/// </param>
public readonly record struct ContentChunk(long Offset, ReadOnlyMemory<byte> Data)
{
    /// <summary>Chunk length in bytes.</summary>
    public int Length => Data.Length;
}
