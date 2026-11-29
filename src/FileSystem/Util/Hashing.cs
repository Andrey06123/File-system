namespace FileSystem.Util
{
    /// <summary>Hash functions implemented by hand (no built-in hashing is used).</summary>
    internal static class Hashing
    {
        private const ulong FnvOffsetBasis = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;
        private const uint CrcPolynomial = 0xEDB88320; // reversed IEEE 802.3 polynomial

        private static readonly uint[] CrcTable = BuildCrcTable();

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

        /// <summary>Standard CRC-32 (IEEE), used to detect damaged blocks.</summary>
        public static uint Crc32(byte[] data, int offset, int length)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < length; i++)
            {
                crc = CrcTable[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFF;
        }

        private static uint[] BuildCrcTable()
        {
            uint[] table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? CrcPolynomial ^ (c >> 1) : c >> 1;
                }
                table[n] = c;
            }
            return table;
        }
    }
}
