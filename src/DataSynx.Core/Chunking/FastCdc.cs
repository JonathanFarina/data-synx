using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DataSynx.Core.Chunking;

/// <summary>
/// FastCDC content-defined chunking with normalised chunking (Xia et al., USENIX ATC 2016; TPDS 2020).
/// </summary>
public static class FastCdc
{
    /// <summary>
    /// Returns the length of the next chunk at the start of <paramref name="data"/>.
    /// </summary>
    /// <param name="data">
    /// Bytes from the current position. Must contain at least <see cref="ChunkerParameters.MaxSize"/>
    /// bytes unless the end of the input has been reached, otherwise boundaries depend on buffering.
    /// </param>
    /// <param name="parameters">Chunking parameters.</param>
    /// <returns>Chunk length: 0 only when <paramref name="data"/> is empty.</returns>
    public static int FindCutPoint(ReadOnlySpan<byte> data, ChunkerParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var length = data.Length;
        if (length <= parameters.MinSize)
        {
            return length;
        }

        if (length > parameters.MaxSize)
        {
            length = parameters.MaxSize;
        }

        var barrier = Math.Min(parameters.AverageSize, length);
        var maskSmall = parameters.MaskSmall;
        var maskLarge = parameters.MaskLarge;
        ref var gear = ref MemoryMarshal.GetReference(GearTable.Values);
        ref var bytes = ref MemoryMarshal.GetReference(data);

        ulong fp = 0;
        var i = parameters.MinSize; // cut-point skipping: nothing below min can be a boundary

        for (; i < barrier; i++)
        {
            fp = (fp << 1) + Unsafe.Add(ref gear, Unsafe.Add(ref bytes, i));
            if ((fp & maskSmall) == 0)
            {
                return i + 1;
            }
        }

        for (; i < length; i++)
        {
            fp = (fp << 1) + Unsafe.Add(ref gear, Unsafe.Add(ref bytes, i));
            if ((fp & maskLarge) == 0)
            {
                return i + 1;
            }
        }

        return length;
    }
}
