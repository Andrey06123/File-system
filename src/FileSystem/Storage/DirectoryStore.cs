using FileSystem.Util;

namespace FileSystem.Storage
{
    internal enum EntryType : byte
    {
        Empty = 0,
        File = 1,
        Directory = 2,
    }

    /// <summary>One record of a directory, plus where it lives on disk.</summary>
    internal struct DirEntry
    {
        public EntryType Type;
        public string Name;
        public long Size;
        public int Start;
        public int Block;
        public int Slot;
    }

    /// <summary>
    /// A directory is a linked list of directory blocks (an array in a stream inside each block).
    ///
    /// Directory block layout:
    ///   [0]   int next directory block (or -1)
    ///   [4]   int parent directory (first block only, -1 for the root)
    ///   [8]   uint CRC-32 of the block
    ///   [12]  reserved
    ///   [16]  entries, 128 bytes each:
    ///           [0]   byte type (0 = free slot, 1 = file, 2 = directory)
    ///           [1]   byte name length in bytes
    ///           [2]   name, UTF-8, up to 110 bytes
    ///           [112] long size in bytes
    ///           [120] int first block (index block of a file / first block of a directory)
    ///           [124] reserved
    /// Only one block is held in memory at a time.
    /// </summary>
    internal sealed class DirectoryStore
    {
        public const int MaxNameBytes = 110;

        internal const int BNext = 0;
        private const int BParent = 4;
        internal const int BEntries = 16;
        internal const int EntrySize = 128;

        internal const int EType = 0;
        private const int ENameLength = 1;
        private const int EName = 2;
        private const int ESize = 112;
        internal const int EStart = 120;

        private readonly Container container;
        private readonly int blockSize;
        private readonly int entriesPerBlock;

        public DirectoryStore(Container container)
        {
            this.container = container;
            blockSize = container.BlockSize;
            entriesPerBlock = (blockSize - BEntries) / EntrySize;
        }

        /// <summary>Creates an empty directory and returns its first block.</summary>
        public int Create(int parent)
        {
            int block = container.Allocate(BlockKind.Directory);
            byte[] buffer = NewDirectoryBlock(parent);
            container.WriteMetaBlock(block, buffer, false);
            return block;
        }

        public bool Find(int directory, string name, out DirEntry entry)
        {
            byte[] nameBytes = Text.ToUtf8(name);
            byte[] buffer = new byte[blockSize];
            int block = directory;
            while (block != Container.Null)
            {
                container.ReadMetaBlock(block, buffer);
                for (int slot = 0; slot < entriesPerBlock; slot++)
                {
                    int offset = BEntries + slot * EntrySize;
                    if (buffer[offset + EType] != (byte)EntryType.Empty
                        && buffer[offset + ENameLength] == nameBytes.Length
                        && Bytes.AreEqual(buffer, offset + EName, nameBytes, 0, nameBytes.Length))
                    {
                        entry = DecodeEntry(buffer, block, slot);
                        return true;
                    }
                }
                block = Bytes.ReadInt32(buffer, BNext);
            }
            entry = default(DirEntry);
            return false;
        }

        /// <summary>Writes a new entry in the first free slot, adding a directory block if all are full.</summary>
        public void Add(int directory, EntryType type, string name, long size, int start)
        {
            byte[] nameBytes = Text.ToUtf8(name);
            byte[] buffer = new byte[blockSize];
            int block = directory;
            int last = directory;
            while (block != Container.Null)
            {
                container.ReadMetaBlock(block, buffer);
                for (int slot = 0; slot < entriesPerBlock; slot++)
                {
                    if (buffer[BEntries + slot * EntrySize + EType] == (byte)EntryType.Empty)
                    {
                        EncodeEntry(buffer, slot, type, nameBytes, size, start);
                        container.WriteMetaBlock(block, buffer, true);
                        return;
                    }
                }
                last = block;
                block = Bytes.ReadInt32(buffer, BNext);
            }

            // No free slot: prepare the new block completely, then link it.
            int newBlock = container.Allocate(BlockKind.Directory);
            byte[] fresh = NewDirectoryBlock(Container.Null);
            EncodeEntry(fresh, 0, type, nameBytes, size, start);
            container.WriteMetaBlock(newBlock, fresh, false);

            container.ReadMetaBlock(last, buffer);
            Bytes.WriteInt32(buffer, BNext, newBlock);
            container.WriteMetaBlock(last, buffer, true);
        }

        public void Remove(DirEntry entry)
        {
            byte[] buffer = new byte[blockSize];
            container.ReadMetaBlock(entry.Block, buffer);
            Bytes.Clear(buffer, BEntries + entry.Slot * EntrySize, EntrySize);
            container.WriteMetaBlock(entry.Block, buffer, true);
        }

        /// <summary>Returns the parent directory stored in the first block (-1 for the root).</summary>
        public int GetParent(int directory)
        {
            byte[] buffer = new byte[blockSize];
            container.ReadMetaBlock(directory, buffer);
            return Bytes.ReadInt32(buffer, BParent);
        }

        /// <summary>Releases all blocks of a directory (its entries must already be handled).</summary>
        public void FreeBlocks(int directory)
        {
            byte[] buffer = new byte[blockSize];
            int block = directory;
            while (block != Container.Null)
            {
                container.ReadMetaBlock(block, buffer);
                int next = Bytes.ReadInt32(buffer, BNext);
                container.Release(block);
                block = next;
            }
        }

        public DirectoryCursor OpenCursor(int directory) => new DirectoryCursor(this, directory);

        // --------------------------------------------------------------- helpers

        private byte[] NewDirectoryBlock(int parent)
        {
            byte[] buffer = new byte[blockSize];
            Bytes.WriteInt32(buffer, BNext, Container.Null);
            Bytes.WriteInt32(buffer, BParent, parent);
            return buffer;
        }

        private static void EncodeEntry(byte[] buffer, int slot, EntryType type, byte[] name, long size, int start)
        {
            int offset = BEntries + slot * EntrySize;
            Bytes.Clear(buffer, offset, EntrySize);
            buffer[offset + EType] = (byte)type;
            buffer[offset + ENameLength] = (byte)name.Length;
            Bytes.Copy(name, 0, buffer, offset + EName, name.Length);
            Bytes.WriteInt64(buffer, offset + ESize, size);
            Bytes.WriteInt32(buffer, offset + EStart, start);
        }

        private static DirEntry DecodeEntry(byte[] buffer, int block, int slot)
        {
            int offset = BEntries + slot * EntrySize;
            int nameLength = buffer[offset + ENameLength];
            if (nameLength > MaxNameBytes)
            {
                nameLength = MaxNameBytes;
            }
            DirEntry entry;
            entry.Type = (EntryType)buffer[offset + EType];
            entry.Name = Text.FromUtf8(buffer, offset + EName, nameLength);
            entry.Size = Bytes.ReadInt64(buffer, offset + ESize);
            entry.Start = Bytes.ReadInt32(buffer, offset + EStart);
            entry.Block = block;
            entry.Slot = slot;
            return entry;
        }

        /// <summary>Walks a directory entry by entry, keeping only one block in memory.</summary>
        internal sealed class DirectoryCursor
        {
            private readonly DirectoryStore owner;
            private readonly byte[] buffer;
            private int block;
            private int nextBlock;
            private int slot;
            private bool loaded;

            public DirectoryCursor(DirectoryStore owner, int directory)
            {
                this.owner = owner;
                buffer = new byte[owner.blockSize];
                nextBlock = directory;
                slot = owner.entriesPerBlock;
            }

            public DirEntry Current { get; private set; }

            public bool MoveNext()
            {
                while (true)
                {
                    slot++;
                    if (!loaded || slot >= owner.entriesPerBlock)
                    {
                        if (nextBlock == Container.Null)
                        {
                            return false;
                        }
                        block = nextBlock;
                        owner.container.ReadMetaBlock(block, buffer);
                        nextBlock = Bytes.ReadInt32(buffer, BNext);
                        loaded = true;
                        slot = 0;
                    }
                    if (buffer[BEntries + slot * EntrySize + EType] != (byte)EntryType.Empty)
                    {
                        Current = DecodeEntry(buffer, block, slot);
                        return true;
                    }
                }
            }
        }
    }
}
