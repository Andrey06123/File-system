namespace FileSystem.Util
{
    /// <summary>Little-endian encoding of numbers into byte buffers.</summary>
    internal static class Bytes
    {
        public static int ReadInt32(byte[] buffer, int offset)
        {
            return buffer[offset]
                | (buffer[offset + 1] << 8)
                | (buffer[offset + 2] << 16)
                | (buffer[offset + 3] << 24);
        }

        public static void WriteInt32(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        public static uint ReadUInt32(byte[] buffer, int offset) => (uint)ReadInt32(buffer, offset);

        public static void WriteUInt32(byte[] buffer, int offset, uint value) => WriteInt32(buffer, offset, (int)value);

        public static long ReadInt64(byte[] buffer, int offset)
        {
            long low = (uint)ReadInt32(buffer, offset);
            long high = (uint)ReadInt32(buffer, offset + 4);
            return low | (high << 32);
        }

        public static void WriteInt64(byte[] buffer, int offset, long value)
        {
            WriteInt32(buffer, offset, (int)value);
            WriteInt32(buffer, offset + 4, (int)(value >> 32));
        }

        public static ulong ReadUInt64(byte[] buffer, int offset) => (ulong)ReadInt64(buffer, offset);

        public static void WriteUInt64(byte[] buffer, int offset, ulong value) => WriteInt64(buffer, offset, (long)value);

        public static void Clear(byte[] buffer, int offset, int length)
        {
            for (int i = 0; i < length; i++)
            {
                buffer[offset + i] = 0;
            }
        }

        public static void Copy(byte[] source, int sourceOffset, byte[] target, int targetOffset, int length)
        {
            for (int i = 0; i < length; i++)
            {
                target[targetOffset + i] = source[sourceOffset + i];
            }
        }

        public static bool AreEqual(byte[] a, int aOffset, byte[] b, int bOffset, int length)
        {
            for (int i = 0; i < length; i++)
            {
                if (a[aOffset + i] != b[bOffset + i])
                {
                    return false;
                }
            }
            return true;
        }
    }
}
