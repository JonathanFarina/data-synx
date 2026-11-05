using System.Buffers;
using System.Runtime.CompilerServices;

namespace DataSynx.Core.Chunking;

/// <summary>
/// Splits a stream into content-defined chunks with bounded memory: one buffer of twice the maximum
/// chunk size, whatever the input size (GUARDRAILS G4.1).
/// </summary>
public static class StreamChunker
{
    /// <summary>Streams the content-defined chunks of <paramref name="input"/>.</summary>
    /// <param name="input">Readable stream; read to the end, not disposed.</param>
    /// <param name="parameters">Chunking parameters; defaults to <see cref="ChunkerParameters.Default"/>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>Chunks in order. Each chunk's data is valid only until the next is requested.</returns>
    public static async IAsyncEnumerable<ContentChunk> ChunkAsync(
        Stream input,
        ChunkerParameters? parameters = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var p = parameters ?? ChunkerParameters.Default;
        var buffer = ArrayPool<byte>.Shared.Rent(p.MaxSize * 2);
        try
        {
            var start = 0;   // first unconsumed byte in buffer
            var end = 0;     // one past the last valid byte
            var eof = false;
            long offset = 0;

            while (true)
            {
                // Ensure at least MaxSize bytes are available unless the input is exhausted.
                if (!eof && end - start < p.MaxSize)
                {
                    if (start > 0)
                    {
                        Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                        end -= start;
                        start = 0;
                    }

                    while (!eof && end < buffer.Length)
                    {
                        var read = await input.ReadAsync(buffer.AsMemory(end, buffer.Length - end), cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            eof = true;
                        }
                        else
                        {
                            end += read;
                        }
                    }
                }

                var available = end - start;
                if (available == 0)
                {
                    yield break;
                }

                var cut = FastCdc.FindCutPoint(buffer.AsSpan(start, available), p);
                yield return new ContentChunk(offset, buffer.AsMemory(start, cut));
                start += cut;
                offset += cut;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Returns the chunk boundaries (lengths) of an in-memory buffer.</summary>
    /// <param name="data">The complete input.</param>
    /// <param name="parameters">Chunking parameters; defaults to <see cref="ChunkerParameters.Default"/>.</param>
    /// <returns>Chunk lengths in order; they sum to <c>data.Length</c>.</returns>
    public static IReadOnlyList<int> ChunkLengths(ReadOnlySpan<byte> data, ChunkerParameters? parameters = null)
    {
        var p = parameters ?? ChunkerParameters.Default;
        var lengths = new List<int>();
        while (!data.IsEmpty)
        {
            var cut = FastCdc.FindCutPoint(data, p);
            lengths.Add(cut);
            data = data[cut..];
        }

        return lengths;
    }
}
