using System;
using System.Diagnostics;
using System.IO;
using FileSystem.Util;

namespace FileSystem.Storage
{
    /// <summary>
    /// Stores file contents as a chain of index blocks.
    ///
    /// Index block layout:
    ///   [0]   int next index block (or -1)
    ///   [4]   int number of used entries
    ///   [8]   uint CRC-32 of the block
    ///   [12]  int data block numbers...
    ///
    /// The file is read and written in portions of one block, so neither the
    /// content nor the index is ever loaded into memory as a whole.
    /// </summary>
    internal sealed class FileStore
    {
        internal const int INext = 0;
        internal const int ICount = 4;
        internal const int IEntries = 12;

        /// <summary>
        /// Testing aid: if this environment variable is set to N, the process is killed
        /// after N data blocks of a cpin have been written (simulates a crash / power loss).
        /// </summary>
        private const string CrashVariable = "FS_SIMULATE_CRASH_AFTER_BLOCKS";

        private readonly Container container;
        private readonly int blockSize;
        private readonly int indexCapacity;
        private readonly byte[] scratch;
        private readonly int crashAfterBlocks;

        public FileStore(Container container)
        {
            this.container = container;
            blockSize = container.BlockSize;
            indexCapacity = IndexCapacity(blockSize);
            scratch = new byte[blockSize];
            crashAfterBlocks = Text.TryParseInt(Environment.GetEnvironmentVariable(CrashVariable), out int n) ? n : -1;
        }

        internal static int IndexCapacity(int blockSize) => (blockSize - IEntries) / 4;

        /// <summary>
        /// Copies the whole source stream into the container. Returns the first index block.
        /// The new blocks are not reachable from any directory until the caller links them,
        /// so an interruption leaves only unreachable blocks that recovery frees.
        /// </summary>
        public int Write(Stream source, out long size)
        {
            byte[] data = new byte[blockSize];
            byte[] index = new byte[blockSize];

            int first = container.Allocate(BlockKind.Index);
            int current = first;
            InitIndex(index);
            size = 0;
            int written = 0;

            while (true)
            {
                int read = ReadChunk(source, data);
                if (read == 0)
                {
                    break;
                }
                if (read < blockSize)
                {
                    Bytes.Clear(data, read, blockSize - read);
                }

                int dataBlock = StoreDataBlock(data);

                int count = Bytes.ReadInt32(index, ICount);
                if (count == indexCapacity)
                {
                    int next = container.Allocate(BlockKind.Index);
                    Bytes.WriteInt32(index, INext, next);
                    container.WriteMetaBlock(current, index, false);
                    current = next;
                    InitIndex(index);
                    count = 0;
                }
                Bytes.WriteInt32(index, IEntries + count * 4, dataBlock);
                Bytes.WriteInt32(index, ICount, count + 1);

                size += read;
                written++;
                if (written == crashAfterBlocks)
                {
                    container.Flush();
                    Console.WriteLine("[simulated crash after " + written + " blocks]");
                    Process.GetCurrentProcess().Kill();
                }
                if (read < blockSize)
                {
                    break;
                }
            }

            container.WriteMetaBlock(current, index, false);
            return first;
        }

        /// <summary>Copies a stored file to the target stream, verifying every block.</summary>
        public void Read(int firstIndex, long size, Stream target)
        {
            byte[] data = new byte[blockSize];
            byte[] index = new byte[blockSize];
            long remaining = size;
            int current = firstIndex;

            while (current != Container.Null)
            {
                container.ReadMetaBlock(current, index);
                int count = ReadCount(index, current);
                for (int i = 0; i < count; i++)
                {
                    int dataBlock = Bytes.ReadInt32(index, IEntries + i * 4);
                    container.ReadDataBlock(dataBlock, data);
                    int length = remaining < blockSize ? (int)remaining : blockSize;
                    target.Write(data, 0, length);
                    remaining -= length;
                }
                current = Bytes.ReadInt32(index, INext);
            }

            if (remaining != 0)
            {
                throw new FsException("Corrupted file: content is shorter than its recorded size.");
            }
        }

        /// <summary>Checks every block of a stored file without copying it.</summary>
        public void Verify(int firstIndex)
        {
            byte[] index = new byte[blockSize];
            int current = firstIndex;
            while (current != Container.Null)
            {
                container.ReadMetaBlock(current, index);
                int count = ReadCount(index, current);
                for (int i = 0; i < count; i++)
                {
                    container.ReadDataBlock(Bytes.ReadInt32(index, IEntries + i * 4), scratch);
                }
                current = Bytes.ReadInt32(index, INext);
            }
        }

        /// <summary>Releases all blocks of a stored file.</summary>
        public void Delete(int firstIndex)
        {
            byte[] index = new byte[blockSize];
            int current = firstIndex;
            while (current != Container.Null)
            {
                container.ReadMetaBlock(current, index);
                int count = ReadCount(index, current);
                int next = Bytes.ReadInt32(index, INext);
                for (int i = 0; i < count; i++)
                {
                    container.Release(Bytes.ReadInt32(index, IEntries + i * 4));
                }
                container.Release(current);
                current = next;
            }
        }

        /// <summary>
        /// Stores one block of content. If an identical block already exists anywhere in the
        /// container (in any file), it is shared instead of being written again.
        /// </summary>
        private int StoreDataBlock(byte[] data)
        {
            ulong hash = Hashing.Fnv1a64(data, 0, blockSize);
            int existing = container.FindDuplicate(hash, data, scratch);
            if (existing != Container.Null)
            {
                container.AddReference(existing);
                return existing;
            }

            int block = container.Allocate(BlockKind.Data);
            container.WriteDataBlock(block, data);
            container.RegisterData(block, hash, Hashing.Crc32(data, 0, blockSize));
            return block;
        }

        private int ReadCount(byte[] index, int block)
        {
            int count = Bytes.ReadInt32(index, ICount);
            if (count < 0 || count > indexCapacity)
            {
                throw new FsException("Corrupted index block " + block + ".");
            }
            return count;
        }

        private static void InitIndex(byte[] index)
        {
            Bytes.Clear(index, 0, index.Length);
            Bytes.WriteInt32(index, INext, Container.Null);
            Bytes.WriteInt32(index, ICount, 0);
        }

        /// <summary>Fills the buffer as much as possible (a stream may return fewer bytes than asked).</summary>
        private static int ReadChunk(Stream source, byte[] buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = source.Read(buffer, total, buffer.Length - total);
                if (read == 0)
                {
                    break;
                }
                total += read;
            }
            return total;
        }
    }
}
