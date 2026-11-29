using System;
using FileSystem.Util;

namespace FileSystem.Storage
{
    /// <summary>
    /// Brings the container back to a consistent state after an interrupted operation.
    ///
    /// Invariants that make this possible:
    ///   * new content (data / index / directory blocks) is written completely
    ///     before it is linked into a directory;
    ///   * an entry is unlinked from its directory before its blocks are freed;
    ///   * in-place updates of directory blocks go through the journal.
    /// So after a crash the tree reachable from the root is always valid, and the only
    /// possible damage is in the allocation state (reference counts, free list, hash index).
    ///
    /// Recovery therefore:
    ///   1. replays the journal (finishes an interrupted directory block update);
    ///   2. clears reference counts, the free list and the hash index;
    ///   3. walks the tree from the root and counts a reference for every block it reaches
    ///      (the marks are stored in the descriptors on disk, not in memory);
    ///   4. frees every block that was not reached (e.g. blocks of a half-copied file)
    ///      and rebuilds the hash index of the data blocks.
    /// </summary>
    internal sealed class Recovery
    {
        private readonly Container container;
        private readonly byte[] buffer;
        private readonly int entriesPerBlock;
        private readonly int indexCapacity;

        public Recovery(Container container)
        {
            this.container = container;
            buffer = new byte[container.BlockSize];
            entriesPerBlock = (container.BlockSize - DirectoryStore.BEntries) / DirectoryStore.EntrySize;
            indexCapacity = FileStore.IndexCapacity(container.BlockSize);
        }

        /// <summary>Number of metadata blocks that could not be read during the last run.</summary>
        public int DamagedBlocks { get; private set; }

        public void Run()
        {
            DamagedBlocks = 0;
            container.ReplayJournal();
            container.ResetAllocationState();

            DynamicArray<int> pending = new DynamicArray<int>();
            container.Mark(container.RootDirectory, BlockKind.Directory);
            pending.Push(container.RootDirectory);

            while (pending.Count > 0)
            {
                int block = pending.Pop();
                while (block != Container.Null)
                {
                    if (!container.TryReadMetaBlock(block, buffer))
                    {
                        // Genuinely damaged block: keep it (accessing it reports the error),
                        // but its pointers cannot be trusted, so nothing behind it is followed.
                        DamagedBlocks++;
                        break;
                    }

                    // Collect the children first; buffer is reused while marking files.
                    int next = Bytes.ReadInt32(buffer, DirectoryStore.BNext);
                    DynamicArray<int> files = new DynamicArray<int>();
                    for (int slot = 0; slot < entriesPerBlock; slot++)
                    {
                        int offset = DirectoryStore.BEntries + slot * DirectoryStore.EntrySize;
                        EntryType type = (EntryType)buffer[offset + DirectoryStore.EType];
                        int start = Bytes.ReadInt32(buffer, offset + DirectoryStore.EStart);
                        if (type == EntryType.File)
                        {
                            files.Add(start);
                        }
                        else if (type == EntryType.Directory && container.Mark(start, BlockKind.Directory) == 0)
                        {
                            pending.Push(start);
                        }
                    }
                    for (int i = 0; i < files.Count; i++)
                    {
                        MarkFile(files[i]);
                    }

                    if (next != Container.Null && container.Mark(next, BlockKind.Directory) != 0)
                    {
                        break; // invalid or already visited: never loop forever
                    }
                    block = next;
                }
            }

            container.Sweep();
            container.EndOperation();
        }

        private void MarkFile(int first)
        {
            if (container.Mark(first, BlockKind.Index) != 0)
            {
                return;
            }
            int block = first;
            while (block != Container.Null)
            {
                if (!container.TryReadMetaBlock(block, buffer))
                {
                    DamagedBlocks++;
                    return;
                }
                int count = Bytes.ReadInt32(buffer, FileStore.ICount);
                if (count < 0 || count > indexCapacity)
                {
                    DamagedBlocks++;
                    return;
                }
                for (int i = 0; i < count; i++)
                {
                    container.Mark(Bytes.ReadInt32(buffer, FileStore.IEntries + i * 4), BlockKind.Data);
                }
                int next = Bytes.ReadInt32(buffer, FileStore.INext);
                if (next != Container.Null && container.Mark(next, BlockKind.Index) != 0)
                {
                    return;
                }
                block = next;
            }
        }
    }
}
