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
        public uint Crc;        // checksum of a data block (resiliency)
        public ulong Hash;      // content hash of a data block (deduplication)
        public int NextHash;    // next block in the same hash bucket
    }

    /// <summary>
    /// Low level access to the container file.
    ///
    /// Layout:
    ///   [ header (512 bytes) ][ hash buckets ][ journal ][ group 0 ][ group 1 ] ...
    ///
    /// * Header: two copies (offset 0 and 256), each protected by a CRC. It carries a
    ///   "dirty" flag that is set while an operation is running.
    /// * Hash buckets: an on-disk hash table of the data blocks. Bucket i holds the first
    ///   block whose content hash maps to i; the chain continues through the NextHash
    ///   field of the descriptors. Used for deduplication.
    /// * Journal: one block image + record, used to make in-place updates of
    ///   directory blocks safe against interrupted writes.
    /// * Groups: one descriptor block followed by K data blocks (K = blockSize / 32).
    ///   The container grows one group at a time, and free blocks form a linked list
    ///   through their descriptors (no bitmap in memory).
    ///
    /// Checksums: data blocks are written once and never changed, their CRC-32 lives in
    /// the descriptor. Metadata blocks (directory / index) carry their CRC-32 inside the
    /// block at offset <see cref="MetaCrcOffset"/>, so content and checksum are written together.
    /// Each descriptor also carries a checksum of its own fields.
    /// </summary>
    internal sealed class Container : IDisposable
    {
        public const int Null = -1;
        public const int MinBlockSize = 256;
        public const int MaxBlockSize = 1 << 20;
        public const int DescriptorSize = 32;
        public const int MetaCrcOffset = 8;

        private const uint Magic = 0x31435346; // "FSC1"
        private const int Version = 3;
        private const int HeaderSize = 512;
        private const int HeaderCopySize = 128;
        private const int SecondHeaderOffset = 256;
        private const int BucketCount = 4096;
        private const int BucketsOffset = HeaderSize;
        private const int JournalOffset = BucketsOffset + BucketCount * 4;
        private const int JournalRecordSize = 16;
        private const int JournalValid = 0x4A524E4C; // "JRNL"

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
        private const int HDirty = 40;
        private const int HCrc = HeaderCopySize - 4;

        // Descriptor field offsets.
        private const int DRefCount = 0;
        private const int DKind = 4;
        private const int DNextFree = 8;
        private const int DCrc = 12;
        private const int DHash = 16;
        private const int DNextHash = 24;
        private const int DChecksum = 28;

        private readonly FileStream stream;
        private readonly byte[] header = new byte[HeaderCopySize];
        private readonly byte[] descriptor = new byte[DescriptorSize];
        private readonly byte[] small = new byte[JournalRecordSize];

        private int blocksPerGroup;
        private int groupCount;
        private int freeHead;
        private int freeCount;
        private int rootDirectory;
        private long dataStart;
        private bool dirty;

        private Container(FileStream stream)
        {
            this.stream = stream;
        }

        public int BlockSize { get; private set; }

        public int RootDirectory => rootDirectory;

        public int TotalBlocks => groupCount * blocksPerGroup;

        public int FreeBlocks => freeCount;

        public long FileLength => stream.Length;

        /// <summary>True if the last session was interrupted in the middle of an operation.</summary>
        public bool IsDirty => dirty;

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
            container.dataStart = JournalOffset + JournalRecordSize + blockSize;
            stream.SetLength(container.dataStart);
            container.ClearBuckets();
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

        // ---------------------------------------------------------------- operations

        /// <summary>Marks the container as "operation in progress" (persisted before any change).</summary>
        public void BeginOperation()
        {
            dirty = true;
            WriteHeader();
            stream.Flush(true);
        }

        /// <summary>Marks the container as consistent again.</summary>
        public void EndOperation()
        {
            stream.Flush(true);
            dirty = false;
            WriteHeader();
            stream.Flush(true);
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

        // ---------------------------------------------------------------- data blocks

        /// <summary>Reads a data block and verifies its checksum.</summary>
        public void ReadDataBlock(int block, byte[] buffer)
        {
            ReadRaw(block, buffer);
            BlockDescriptor d = ReadDescriptor(block);
            if (d.Kind != BlockKind.Data || Hashing.Crc32(buffer, 0, BlockSize) != d.Crc)
            {
                throw new FsException("Block " + block + " is damaged (checksum mismatch).");
            }
        }

        /// <summary>Writes the content of a freshly allocated data block (registered later).</summary>
        public void WriteDataBlock(int block, byte[] buffer)
        {
            WriteRaw(block, buffer);
        }

        // ---------------------------------------------------------------- metadata blocks

        /// <summary>Reads a directory / index block and verifies the checksum stored inside it.</summary>
        public void ReadMetaBlock(int block, byte[] buffer)
        {
            if (!TryReadMetaBlock(block, buffer))
            {
                throw new FsException("Metadata block " + block + " is damaged (checksum mismatch).");
            }
        }

        public bool TryReadMetaBlock(int block, byte[] buffer)
        {
            ReadRaw(block, buffer);
            uint stored = Bytes.ReadUInt32(buffer, MetaCrcOffset);
            return stored == MetaChecksum(buffer);
        }

        /// <summary>
        /// Writes a directory / index block with a fresh checksum. Blocks that are already
        /// reachable from the tree are updated through the journal, so an interrupted
        /// write can be repaired; new (not yet linked) blocks are written directly.
        /// </summary>
        public void WriteMetaBlock(int block, byte[] buffer, bool inPlaceUpdate)
        {
            Bytes.WriteUInt32(buffer, MetaCrcOffset, MetaChecksum(buffer));
            if (!inPlaceUpdate)
            {
                WriteRaw(block, buffer);
                return;
            }

            // 1. Journal the new image and make it durable.
            stream.Position = JournalOffset + JournalRecordSize;
            stream.Write(buffer, 0, BlockSize);
            Bytes.WriteInt32(small, 0, JournalValid);
            Bytes.WriteInt32(small, 4, block);
            Bytes.WriteUInt32(small, 8, Hashing.Crc32(buffer, 0, BlockSize));
            Bytes.WriteInt32(small, 12, 0);
            stream.Position = JournalOffset;
            stream.Write(small, 0, JournalRecordSize);
            stream.Flush(true);

            // 2. Write in place.
            WriteRaw(block, buffer);
            stream.Flush(true);

            // 3. Retire the journal record.
            Bytes.Clear(small, 0, JournalRecordSize);
            stream.Position = JournalOffset;
            stream.Write(small, 0, JournalRecordSize);
        }

        private uint MetaChecksum(byte[] buffer)
        {
            uint saved = Bytes.ReadUInt32(buffer, MetaCrcOffset);
            Bytes.WriteUInt32(buffer, MetaCrcOffset, 0);
            uint crc = Hashing.Crc32(buffer, 0, BlockSize);
            Bytes.WriteUInt32(buffer, MetaCrcOffset, saved);
            return crc;
        }

        // ---------------------------------------------------------------- descriptors

        public BlockDescriptor ReadDescriptor(int block)
        {
            stream.Position = DescriptorOffset(block);
            stream.ReadExactly(descriptor, 0, DescriptorSize);
            if (Bytes.ReadUInt32(descriptor, DChecksum) != Hashing.Crc32(descriptor, 0, DChecksum))
            {
                throw new FsException("Descriptor of block " + block + " is damaged (checksum mismatch).");
            }
            BlockDescriptor d;
            d.RefCount = Bytes.ReadInt32(descriptor, DRefCount);
            d.Kind = (BlockKind)descriptor[DKind];
            d.NextFree = Bytes.ReadInt32(descriptor, DNextFree);
            d.Crc = Bytes.ReadUInt32(descriptor, DCrc);
            d.Hash = Bytes.ReadUInt64(descriptor, DHash);
            d.NextHash = Bytes.ReadInt32(descriptor, DNextHash);
            return d;
        }

        public void WriteDescriptor(int block, BlockDescriptor d)
        {
            EncodeDescriptor(descriptor, 0, d);
            stream.Position = DescriptorOffset(block);
            stream.Write(descriptor, 0, DescriptorSize);
        }

        private static void EncodeDescriptor(byte[] buffer, int offset, BlockDescriptor d)
        {
            Bytes.Clear(buffer, offset, DescriptorSize);
            Bytes.WriteInt32(buffer, offset + DRefCount, d.RefCount);
            buffer[offset + DKind] = (byte)d.Kind;
            Bytes.WriteInt32(buffer, offset + DNextFree, d.NextFree);
            Bytes.WriteUInt32(buffer, offset + DCrc, d.Crc);
            Bytes.WriteUInt64(buffer, offset + DHash, d.Hash);
            Bytes.WriteInt32(buffer, offset + DNextHash, d.NextHash);
            Bytes.WriteUInt32(buffer, offset + DChecksum, Hashing.Crc32(buffer, offset, DChecksum));
        }

        // ---------------------------------------------------------------- allocation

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
            d.Crc = 0;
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
            d.Crc = 0;
            d.Hash = 0;
            d.NextHash = Null;
            WriteDescriptor(block, d);
            freeHead = block;
            freeCount++;
            WriteHeader();
        }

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
                BlockDescriptor d;
                d.RefCount = 0;
                d.Kind = BlockKind.Free;
                d.NextFree = i + 1 < blocksPerGroup ? firstBlock + i + 1 : freeHead;
                d.Crc = 0;
                d.Hash = 0;
                d.NextHash = Null;
                EncodeDescriptor(descriptors, i * DescriptorSize, d);
            }

            stream.SetLength(groupStart + (long)(blocksPerGroup + 1) * BlockSize);
            stream.Position = groupStart;
            stream.Write(descriptors, 0, BlockSize);

            groupCount++;
            freeHead = firstBlock;
            freeCount += blocksPerGroup;
            WriteHeader();
        }

        // ---------------------------------------------------------------- deduplication index

        /// <summary>
        /// Looks for a data block whose content equals <paramref name="data"/>.
        /// Candidates are found by hash and then compared byte by byte, so hash
        /// collisions can never merge different blocks. Damaged candidates are skipped.
        /// </summary>
        public int FindDuplicate(ulong hash, byte[] data, byte[] scratch)
        {
            int block = ReadBucket(BucketOf(hash));
            while (block != Null && IsValidBlock(block))
            {
                BlockDescriptor d = ReadDescriptor(block);
                if (d.Kind == BlockKind.Data && d.Hash == hash)
                {
                    ReadRaw(block, scratch);
                    if (Bytes.AreEqual(scratch, 0, data, 0, BlockSize)
                        && Hashing.Crc32(scratch, 0, BlockSize) == d.Crc)
                    {
                        return block;
                    }
                }
                block = d.NextHash;
            }
            return Null;
        }

        /// <summary>Records hash and checksum of a freshly written data block and indexes it.</summary>
        public void RegisterData(int block, ulong hash, uint crc)
        {
            int index = BucketOf(hash);
            BlockDescriptor d = ReadDescriptor(block);
            d.Hash = hash;
            d.Crc = crc;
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
            while (current != Null && IsValidBlock(current))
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
            stream.Position = BucketsOffset + (long)index * 4;
            stream.ReadExactly(small, 0, 4);
            return Bytes.ReadInt32(small, 0);
        }

        private void WriteBucket(int index, int block)
        {
            Bytes.WriteInt32(small, 0, block);
            stream.Position = BucketsOffset + (long)index * 4;
            stream.Write(small, 0, 4);
        }

        private void ClearBuckets()
        {
            byte[] buckets = new byte[BucketCount * 4];
            for (int i = 0; i < buckets.Length; i++)
            {
                buckets[i] = 0xFF;
            }
            stream.Position = BucketsOffset;
            stream.Write(buckets, 0, buckets.Length);
        }

        // ---------------------------------------------------------------- recovery support

        /// <summary>Re-applies a journaled directory update that may have been interrupted.</summary>
        public bool ReplayJournal()
        {
            stream.Position = JournalOffset;
            stream.ReadExactly(small, 0, JournalRecordSize);
            if (Bytes.ReadInt32(small, 0) != JournalValid)
            {
                return false;
            }
            int block = Bytes.ReadInt32(small, 4);
            uint crc = Bytes.ReadUInt32(small, 8);

            byte[] image = new byte[BlockSize];
            stream.Position = JournalOffset + JournalRecordSize;
            stream.ReadExactly(image, 0, BlockSize);

            bool replayed = false;
            // A damaged journal means the in-place write never started: nothing to repair.
            if (IsValidBlock(block) && Hashing.Crc32(image, 0, BlockSize) == crc)
            {
                WriteRaw(block, image);
                replayed = true;
            }
            Bytes.Clear(small, 0, JournalRecordSize);
            stream.Position = JournalOffset;
            stream.Write(small, 0, JournalRecordSize);
            stream.Flush(true);
            return replayed;
        }

        /// <summary>Recovery pass 1: forget all reference counts, free list and hash chains.</summary>
        public void ResetAllocationState()
        {
            for (int block = 0; block < TotalBlocks; block++)
            {
                BlockDescriptor d = ReadDescriptorForRecovery(block);
                d.RefCount = 0;
                d.NextFree = Null;
                d.NextHash = Null;
                WriteDescriptor(block, d);
            }
            ClearBuckets();
        }

        /// <summary>
        /// Recovery pass 2: counts one reference to a block reachable from the root.
        /// Returns the previous reference count, or -1 if the block number is invalid.
        /// </summary>
        public int Mark(int block, BlockKind kind)
        {
            if (!IsValidBlock(block))
            {
                return -1;
            }
            BlockDescriptor d = ReadDescriptorForRecovery(block);
            int previous = d.RefCount;
            if (previous == 0)
            {
                d.Kind = kind;
            }
            d.RefCount = previous + 1;
            WriteDescriptor(block, d);
            return previous;
        }

        /// <summary>Recovery pass 3: unreferenced blocks become free, data blocks are re-indexed.</summary>
        public void Sweep()
        {
            freeHead = Null;
            freeCount = 0;
            for (int block = TotalBlocks - 1; block >= 0; block--)
            {
                BlockDescriptor d = ReadDescriptorForRecovery(block);
                if (d.RefCount == 0)
                {
                    d.Kind = BlockKind.Free;
                    d.NextFree = freeHead;
                    d.Crc = 0;
                    d.Hash = 0;
                    freeHead = block;
                    freeCount++;
                }
                else if (d.Kind == BlockKind.Data)
                {
                    int index = BucketOf(d.Hash);
                    d.NextHash = ReadBucket(index);
                    WriteBucket(index, block);
                }
                WriteDescriptor(block, d);
            }
            WriteHeader();
        }

        private BlockDescriptor ReadDescriptorForRecovery(int block)
        {
            try
            {
                return ReadDescriptor(block);
            }
            catch (FsException)
            {
                // A damaged descriptor is rebuilt from scratch; a data block behind it
                // will then fail its checksum check, which is reported on access.
                BlockDescriptor d;
                d.RefCount = 0;
                d.Kind = BlockKind.Free;
                d.NextFree = Null;
                d.Crc = 0;
                d.Hash = 0;
                d.NextHash = Null;
                return d;
            }
        }

        // ---------------------------------------------------------------- internals

        public bool IsValidBlock(int block) => block >= 0 && block < TotalBlocks;

        private void ReadRaw(int block, byte[] buffer)
        {
            stream.Position = BlockOffset(block);
            stream.ReadExactly(buffer, 0, BlockSize);
        }

        private void WriteRaw(int block, byte[] buffer)
        {
            stream.Position = BlockOffset(block);
            stream.Write(buffer, 0, BlockSize);
        }

        private long GroupOffset(int group) => dataStart + (long)group * (blocksPerGroup + 1) * BlockSize;

        private void CheckBlock(int block)
        {
            if (!IsValidBlock(block))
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

        /// <summary>Writes both header copies (each with its own checksum).</summary>
        private void WriteHeader()
        {
            Bytes.Clear(header, 0, HeaderCopySize);
            Bytes.WriteUInt32(header, HMagic, Magic);
            Bytes.WriteInt32(header, HVersion, Version);
            Bytes.WriteInt32(header, HBlockSize, BlockSize);
            Bytes.WriteInt32(header, HBlocksPerGroup, blocksPerGroup);
            Bytes.WriteInt32(header, HGroupCount, groupCount);
            Bytes.WriteInt32(header, HFreeHead, freeHead);
            Bytes.WriteInt32(header, HFreeCount, freeCount);
            Bytes.WriteInt32(header, HRootDirectory, rootDirectory);
            Bytes.WriteInt64(header, HDataStart, dataStart);
            Bytes.WriteInt32(header, HDirty, dirty ? 1 : 0);
            Bytes.WriteUInt32(header, HCrc, Hashing.Crc32(header, 0, HCrc));
            stream.Position = 0;
            stream.Write(header, 0, HeaderCopySize);
            stream.Position = SecondHeaderOffset;
            stream.Write(header, 0, HeaderCopySize);
        }

        private bool TryReadHeaderCopy(long offset)
        {
            stream.Position = offset;
            stream.ReadExactly(header, 0, HeaderCopySize);
            return Bytes.ReadUInt32(header, HMagic) == Magic
                && Bytes.ReadUInt32(header, HCrc) == Hashing.Crc32(header, 0, HCrc);
        }

        private void ReadHeader()
        {
            if (stream.Length < HeaderSize)
            {
                throw new FsException("The file is not a valid container (too small).");
            }

            bool firstValid = TryReadHeaderCopy(0);
            if (!firstValid && !TryReadHeaderCopy(SecondHeaderOffset))
            {
                throw new FsException("The container header is damaged or the file is not a container.");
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
            dirty = Bytes.ReadInt32(header, HDirty) != 0;

            if (BlockSize < MinBlockSize || BlockSize > MaxBlockSize || blocksPerGroup != BlockSize / DescriptorSize
                || groupCount < 0 || dataStart != JournalOffset + JournalRecordSize + BlockSize)
            {
                throw new FsException("The container header is corrupted.");
            }
            if (stream.Length < GroupOffset(groupCount))
            {
                throw new FsException("The container file is truncated.");
            }
            if (!firstValid)
            {
                // Repair the damaged primary copy from the backup; recovery will check the rest.
                dirty = true;
                WriteHeader();
            }
        }
    }
}
