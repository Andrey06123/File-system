namespace FileSystem.Util
{
    /// <summary>Hash functions implemented by hand (no built-in hashing is used).</summary>
    internal static class Hashing
    {
        private const ulong FnvOffsetBasis = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        /// <summary>64-bit FNV-1a hash, used to find duplicate blocks.</summary>
        public static ulong Fnv1a64(byte[] data, int offset, int length)
        {
            ulong hash = FnvOffsetBasis;
            for (int i = 0; i < length; i++)
            {
                hash ^= data[offset + i];
                hash *= FnvPrime;
            }
            return hash;
        }
    }
}
