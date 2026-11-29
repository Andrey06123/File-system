using System.IO;
using FileSystem.Util;

namespace FileSystem.Storage
{
    /// <summary>
    /// Stores file contents as a chain of index blocks.
    ///
    /// Index block layout:
    ///   [0]  int next index block (or -1)
    ///   [4]  int number of used entries
    ///   [8]  int data block numbers...
    ///
    /// The file is read and written in portions of one block, so neither the
    /// content nor the index is ever loaded into memory as a whole.
    /// </summary>
    internal sealed class FileStore
    {
        private const int INext = 0;
        private const int ICount = 4;
        private const int IEntries = 8;

        private readonly Container container;
        private readonly int blockSize;
        private readonly int indexCapacity;
        private readonly byte[] scratch;

        public FileStore(Container container)
        {
            this.container = container;
            blockSize = container.BlockSize;
            indexCapacity = (blockSize - IEntries) / 4;
            scratch = new byte[blockSize];
        }

        /// <summary>Copies the whole source stream into the container. Returns the first index block.</summary>
        public int Write(Stream source, out long size)
        {
            byte[] data = new byte[blockSize];
            byte[] index = new byte[blockSize];

            int first = container.Allocate(BlockKind.Index);
            int current = first;
            InitIndex(index);
            size = 0;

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
                    container.WriteBlock(current, index);
                    current = next;
                    InitIndex(index);
                    count = 0;
                }
                Bytes.WriteInt32(index, IEntries + count * 4, dataBlock);
                Bytes.WriteInt32(index, ICount, count + 1);

                size += read;
                if (read < blockSize)
                {
                    break;
                }
            }

            container.WriteBlock(current, index);
            return first;
        }

        /// <summary>Copies a stored file to the target stream.</summary>
        public void Read(int firstIndex, long size, Stream target)
        {
            byte[] data = new byte[blockSize];
            byte[] index = new byte[blockSize];
            long remaining = size;
            int current = firstIndex;

            while (current != Container.Null)
            {
                container.ReadBlock(current, index);
                int count = Bytes.ReadInt32(index, ICount);
                if (count < 0 || count > indexCapacity)
                {
                    throw new FsException("Corrupted index block " + current + ".");
                }
                for (int i = 0; i < count; i++)
                {
                    int dataBlock = Bytes.ReadInt32(index, IEntries + i * 4);
                    container.ReadBlock(dataBlock, data);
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

        /// <summary>Releases all blocks of a stored file.</summary>
        public void Delete(int firstIndex)
        {
            byte[] index = new byte[blockSize];
            int current = firstIndex;
            while (current != Container.Null)
            {
                container.ReadBlock(current, index);
                int count = Bytes.ReadInt32(index, ICount);
                int next = Bytes.ReadInt32(index, INext);
                if (count < 0 || count > indexCapacity)
                {
                    count = 0;
                }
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
            container.WriteBlock(block, data);
            container.RegisterData(block, hash);
            return block;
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
