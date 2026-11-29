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
    }

    /// <summary>
    /// Low level access to the container file.
    ///
    /// Layout:
    ///   [ header (512 bytes) ][ group 0 ][ group 1 ] ...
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
        private const int Version = 1;
        private const int HeaderSize = 512;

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

        private readonly FileStream stream;
        private readonly byte[] header = new byte[HeaderSize];
        private readonly byte[] descriptor = new byte[DescriptorSize];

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
            container.dataStart = HeaderSize;
            stream.SetLength(HeaderSize);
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
            return d;
        }

        public void WriteDescriptor(int block, BlockDescriptor d)
        {
            Bytes.Clear(descriptor, 0, DescriptorSize);
            Bytes.WriteInt32(descriptor, DRefCount, d.RefCount);
            descriptor[DKind] = (byte)d.Kind;
            Bytes.WriteInt32(descriptor, DNextFree, d.NextFree);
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
            WriteDescriptor(block, d);
            WriteHeader();
            return block;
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

            d.RefCount = 0;
            d.Kind = BlockKind.Free;
            d.NextFree = freeHead;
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
                || groupCount < 0 || dataStart < HeaderSize)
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
