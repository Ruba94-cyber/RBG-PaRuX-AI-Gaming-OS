namespace PaRuX.Server.Knowledge;

/// <summary>Keeps one retrieval generation borrowed for the complete public operation, not just one slice.</summary>
internal static class MultilingualRetrievalBatch
{
    internal static IReadOnlyList<T> Run<T>(int count, int sliceSize, Func<bool> tryBorrow, Func<bool> ensureLoaded,
        Func<int, int, T[]> processSlice, Action release)
    {
        if (count == 0) return Array.Empty<T>();
        var output = new T[count];
        if (!tryBorrow()) return output;
        try
        {
            if (!ensureLoaded()) return output;
            for (int start = 0; start < count;)
            {
                int size = Math.Min(sliceSize, count - start);
                T[] slice = processSlice(start, size);
                if (slice.Length == size) Array.Copy(slice, 0, output, start, size);
                start += size;
            }
            return output;
        }
        finally { release(); }
    }
}
