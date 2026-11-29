using System;
using System.IO;
using FileSystem.Util;

namespace FileSystem.Storage
{
    internal enum BlockKind : byte
    {
        Free = 0,
        Data = 1,
        Index = 2,
        Directory = 3,
    }

    /// <summary>Per-block bookkeeping record, stored on disk in the group's descriptor block.</summary>
    internal struct BlockDescriptor
    {
        public int RefCount;
        public BlockKind Kind;
        public int NextFree;
        public ulong Hash;      // content hash of a data block (deduplication)
        public int NextHash;    // next block in the same hash bucket
    }

    /// <summary>
    /// Low level access to the container file.
    ///
    /// Layout:
    ///   [ header (512 bytes) ][ hash buckets ][ group 0 ][ group 1 ] ...
    ///
    /// The hash buckets are an on-disk hash table of the data blocks: bucket i holds
    /// the first block whose content hash maps to i, and the chain continues through
    /// the NextHash field of the descriptors. It is used for deduplication.
    ///
    /// Each group is one descriptor block followed by K data blocks, where
    /// K = blockSize / DescriptorSize. Descriptor i of the group describes data block i.
    /// The container grows one group at a time, so files of any size fit, and
    /// the free blocks form a linked list through their descriptors (no bitmap in RAM).
    /// </summary>
    internal sealed class Container : IDisposable
    {
        public const int Null = -1;
        public const int MinBlockSize = 256;
        public const int MaxBlockSize = 1 << 20;
        public const int DescriptorSize = 32;

        private const uint Magic = 0x31435346; // "FSC1"
        private const int Version = 2;
        private const int HeaderSize = 512;
        private const int BucketCount = 4096;

        // Header field offsets.
        private const int HMagic = 0;
        private const int HVersion = 4;
        private const int HBlockSize = 8;
        private const int HBlocksPerGroup = 12;
        private const int HGroupCount = 16;
        private const int HFreeHead = 20;
        private const int HFreeCount = 24;
        private const int HRootDirectory = 28;
        private const int HDataStart = 32;

        // Descriptor field offsets.
        private const int DRefCount = 0;
        private const int DKind = 4;
        private const int DNextFree = 8;
        private const int DHash = 16;
        private const int DNextHash = 24;

        private readonly FileStream stream;
        private readonly byte[] header = new byte[HeaderSize];
        private readonly byte[] descriptor = new byte[DescriptorSize];
        private readonly byte[] bucket = new byte[4];

        private int blocksPerGroup;
        private int groupCount;
        private int freeHead;
        private int freeCount;
        private int rootDirectory;
        private long dataStart;

        private Container(FileStream stream)
        {
            this.stream = stream;
        }

        public int BlockSize { get; private set; }

        public int RootDirectory => rootDirectory;

        public int TotalBlocks => groupCount * blocksPerGroup;

        public int FreeBlocks => freeCount;

        public long FileLength => stream.Length;

        public static Container Create(string path, int blockSize)
        {
            if (blockSize < MinBlockSize || blockSize > MaxBlockSize || blockSize % DescriptorSize != 0)
            {
                throw new FsException("Block size must be a multiple of " + DescriptorSize + " between "
                    + MinBlockSize + " and " + MaxBlockSize + " bytes.");
            }

            FileStream stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            Container container = new Container(stream);
            container.BlockSize = blockSize;
            container.blocksPerGroup = blockSize / DescriptorSize;
            container.groupCount = 0;
            container.freeHead = Null;
            container.freeCount = 0;
            container.rootDirectory = Null;
            container.dataStart = HeaderSize + BucketCount * 4;
            stream.SetLength(container.dataStart);

            // All hash buckets start empty (-1).
            byte[] buckets = new byte[BucketCount * 4];
            for (int i = 0; i < buckets.Length; i++)
            {
                buckets[i] = 0xFF;
            }
            stream.Position = HeaderSize;
            stream.Write(buckets, 0, buckets.Length);

            container.WriteHeader();
            return container;
        }

        public static Container Open(string path)
        {
            FileStream stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Container container = new Container(stream);
            try
            {
                container.ReadHeader();
            }
            catch
            {
                stream.Dispose();
                throw;
            }
            return container;
        }

        public void SetRootDirectory(int block)
        {
            rootDirectory = block;
            WriteHeader();
        }

        // ---------------------------------------------------------------- blocks

        public void ReadBlock(int block, byte[] buffer)
        {
            stream.Position = BlockOffset(block);
            stream.ReadExactly(buffer, 0, BlockSize);
        }

        public void WriteBlock(int block, byte[] buffer)
        {
            stream.Position = BlockOffset(block);
            stream.Write(buffer, 0, BlockSize);
        }

        public BlockDescriptor ReadDescriptor(int block)
        {
            stream.Position = DescriptorOffset(block);
            stream.ReadExactly(descriptor, 0, DescriptorSize);
            BlockDescriptor d;
            d.RefCount = Bytes.ReadInt32(descriptor, DRefCount);
            d.Kind = (BlockKind)descriptor[DKind];
            d.NextFree = Bytes.ReadInt32(descriptor, DNextFree);
            d.Hash = Bytes.ReadUInt64(descriptor, DHash);
            d.NextHash = Bytes.ReadInt32(descriptor, DNextHash);
            return d;
        }

        public void WriteDescriptor(int block, BlockDescriptor d)
        {
            Bytes.Clear(descriptor, 0, DescriptorSize);
            Bytes.WriteInt32(descriptor, DRefCount, d.RefCount);
            descriptor[DKind] = (byte)d.Kind;
            Bytes.WriteInt32(descriptor, DNextFree, d.NextFree);
            Bytes.WriteUInt64(descriptor, DHash, d.Hash);
            Bytes.WriteInt32(descriptor, DNextHash, d.NextHash);
            stream.Position = DescriptorOffset(block);
            stream.Write(descriptor, 0, DescriptorSize);
        }

        /// <summary>Takes a block from the free list (growing the container if needed).</summary>
        public int Allocate(BlockKind kind)
        {
            if (freeHead == Null)
            {
                AddGroup();
            }

            int block = freeHead;
            BlockDescriptor d = ReadDescriptor(block);
            if (d.Kind != BlockKind.Free)
            {
                throw new FsException("Corrupted free list at block " + block + ".");
            }
            freeHead = d.NextFree;
            freeCount--;

            d.RefCount = 1;
            d.Kind = kind;
            d.NextFree = Null;
            d.Hash = 0;
            d.NextHash = Null;
            WriteDescriptor(block, d);
            WriteHeader();
            return block;
        }

        /// <summary>Adds one more reference to an existing (shared) block.</summary>
        public void AddReference(int block)
        {
            BlockDescriptor d = ReadDescriptor(block);
            d.RefCount++;
            WriteDescriptor(block, d);
        }

        // ---------------------------------------------------------------- deduplication index

        /// <summary>
        /// Looks for a data block whose content equals <paramref name="data"/>.
        /// Candidates are found by hash and then compared byte by byte, so hash
        /// collisions can never merge different blocks.
        /// </summary>
        public int FindDuplicate(ulong hash, byte[] data, byte[] scratch)
        {
            int block = ReadBucket(BucketOf(hash));
            while (block != Null)
            {
                BlockDescriptor d = ReadDescriptor(block);
                if (d.Kind == BlockKind.Data && d.Hash == hash)
                {
                    ReadBlock(block, scratch);
                    if (Bytes.AreEqual(scratch, 0, data, 0, BlockSize))
                    {
                        return block;
                    }
                }
                block = d.NextHash;
            }
            return Null;
        }

        /// <summary>Registers a freshly written data block in the hash index.</summary>
        public void RegisterData(int block, ulong hash)
        {
            int index = BucketOf(hash);
            BlockDescriptor d = ReadDescriptor(block);
            d.Hash = hash;
            d.NextHash = ReadBucket(index);
            WriteDescriptor(block, d);
            WriteBucket(index, block);
        }

        private void UnregisterData(int block, ulong hash, int nextHash)
        {
            int index = BucketOf(hash);
            int current = ReadBucket(index);
            if (current == block)
            {
                WriteBucket(index, nextHash);
                return;
            }
            while (current != Null)
            {
                BlockDescriptor d = ReadDescriptor(current);
                if (d.NextHash == block)
                {
                    d.NextHash = nextHash;
                    WriteDescriptor(current, d);
                    return;
                }
                current = d.NextHash;
            }
        }

        private static int BucketOf(ulong hash) => (int)(hash % BucketCount);

        private int ReadBucket(int index)
        {
            stream.Position = HeaderSize + (long)index * 4;
            stream.ReadExactly(bucket, 0, 4);
            return Bytes.ReadInt32(bucket, 0);
        }

        private void WriteBucket(int index, int block)
        {
            Bytes.WriteInt32(bucket, 0, block);
            stream.Position = HeaderSize + (long)index * 4;
            stream.Write(bucket, 0, 4);
        }

        /// <summary>Drops one reference to a block; frees it when nobody uses it anymore.</summary>
        public void Release(int block)
        {
            BlockDescriptor d = ReadDescriptor(block);
            if (d.Kind == BlockKind.Free)
            {
                return;
            }

            d.RefCount--;
            if (d.RefCount > 0)
            {
                WriteDescriptor(block, d);
                return;
            }

            if (d.Kind == BlockKind.Data)
            {
                UnregisterData(block, d.Hash, d.NextHash);
            }

            d.RefCount = 0;
            d.Kind = BlockKind.Free;
            d.NextFree = freeHead;
            d.Hash = 0;
            d.NextHash = Null;
            WriteDescriptor(block, d);
            freeHead = block;
            freeCount++;
            WriteHeader();
        }

        public void Flush()
        {
            stream.Flush(true);
        }

        public void Dispose()
        {
            stream.Flush(true);
            stream.Dispose();
        }

        // ---------------------------------------------------------------- internals

        private void AddGroup()
        {
            int group = groupCount;
            int firstBlock = group * blocksPerGroup;
            long groupStart = GroupOffset(group);

            // The new descriptor block links all new blocks into one chain
            // that ends with the old free list.
            byte[] descriptors = new byte[BlockSize];
            for (int i = 0; i < blocksPerGroup; i++)
            {
                int offset = i * DescriptorSize;
                Bytes.WriteInt32(descriptors, offset + DRefCount, 0);
                descriptors[offset + DKind] = (byte)BlockKind.Free;
                int next = i + 1 < blocksPerGroup ? firstBlock + i + 1 : freeHead;
                Bytes.WriteInt32(descriptors, offset + DNextFree, next);
                Bytes.WriteInt32(descriptors, offset + DNextHash, Null);
            }

            stream.SetLength(groupStart + (long)(blocksPerGroup + 1) * BlockSize);
            stream.Position = groupStart;
            stream.Write(descriptors, 0, BlockSize);

            groupCount++;
            freeHead = firstBlock;
            freeCount += blocksPerGroup;
            WriteHeader();
        }

        private long GroupOffset(int group) => dataStart + (long)group * (blocksPerGroup + 1) * BlockSize;

        private void CheckBlock(int block)
        {
            if (block < 0 || block >= TotalBlocks)
            {
                throw new FsException("Corrupted metadata: invalid block reference " + block + ".");
            }
        }

        private long BlockOffset(int block)
        {
            CheckBlock(block);
            int group = block / blocksPerGroup;
            int index = block % blocksPerGroup;
            return GroupOffset(group) + BlockSize + (long)index * BlockSize;
        }

        private long DescriptorOffset(int block)
        {
            CheckBlock(block);
            int group = block / blocksPerGroup;
            int index = block % blocksPerGroup;
            return GroupOffset(group) + (long)index * DescriptorSize;
        }

        private void WriteHeader()
        {
            Bytes.Clear(header, 0, HeaderSize);
            Bytes.WriteUInt32(header, HMagic, Magic);
            Bytes.WriteInt32(header, HVersion, Version);
            Bytes.WriteInt32(header, HBlockSize, BlockSize);
            Bytes.WriteInt32(header, HBlocksPerGroup, blocksPerGroup);
            Bytes.WriteInt32(header, HGroupCount, groupCount);
            Bytes.WriteInt32(header, HFreeHead, freeHead);
            Bytes.WriteInt32(header, HFreeCount, freeCount);
            Bytes.WriteInt32(header, HRootDirectory, rootDirectory);
            Bytes.WriteInt64(header, HDataStart, dataStart);
            stream.Position = 0;
            stream.Write(header, 0, HeaderSize);
        }

        private void ReadHeader()
        {
            if (stream.Length < HeaderSize)
            {
                throw new FsException("The file is not a valid container (too small).");
            }
            stream.Position = 0;
            stream.ReadExactly(header, 0, HeaderSize);

            if (Bytes.ReadUInt32(header, HMagic) != Magic)
            {
                throw new FsException("The file is not a valid container (bad signature).");
            }
            if (Bytes.ReadInt32(header, HVersion) != Version)
            {
                throw new FsException("Unsupported container version.");
            }

            BlockSize = Bytes.ReadInt32(header, HBlockSize);
            blocksPerGroup = Bytes.ReadInt32(header, HBlocksPerGroup);
            groupCount = Bytes.ReadInt32(header, HGroupCount);
            freeHead = Bytes.ReadInt32(header, HFreeHead);
            freeCount = Bytes.ReadInt32(header, HFreeCount);
            rootDirectory = Bytes.ReadInt32(header, HRootDirectory);
            dataStart = Bytes.ReadInt64(header, HDataStart);

            if (BlockSize < MinBlockSize || BlockSize > MaxBlockSize || blocksPerGroup != BlockSize / DescriptorSize
                || groupCount < 0 || dataStart != HeaderSize + BucketCount * 4)
            {
                throw new FsException("The container header is corrupted.");
            }
            if (stream.Length < GroupOffset(groupCount))
            {
                throw new FsException("The container file is truncated.");
            }
        }
    }
}
