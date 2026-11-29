using System;
using System.IO;
using FileSystem.Storage;
using FileSystem.Util;

namespace FileSystem
{
    /// <summary>
    /// The public API of the file system (used by the console front end).
    /// Every operation is applied directly to the container on disk.
    /// Only the current directory (the path from the root) is kept in memory.
    /// </summary>
    internal sealed class VirtualFileSystem : IDisposable
    {
        private readonly Container container;
        private readonly FileStore files;
        private readonly DirectoryStore directories;

        // Current directory: block numbers and names from the root down.
        // pathBlocks[0] is the root, pathNames[i] is the name of pathBlocks[i + 1].
        private DynamicArray<int> pathBlocks = new DynamicArray<int>();
        private DynamicArray<string> pathNames = new DynamicArray<string>();

        private VirtualFileSystem(Container container)
        {
            this.container = container;
            files = new FileStore(container);
            directories = new DirectoryStore(container);
            pathBlocks.Add(container.RootDirectory);
        }

        public int BlockSize => container.BlockSize;

        public int TotalBlocks => container.TotalBlocks;

        public int FreeBlocks => container.FreeBlocks;

        public long ContainerSize => container.FileLength;

        private int CurrentDirectory => pathBlocks.Peek();

        /// <summary>The current directory as a path, e.g. "\FolderAAA\sub".</summary>
        public string CurrentPath
        {
            get
            {
                if (pathNames.Count == 0)
                {
                    return "\\";
                }
                string path = "";
                for (int i = 0; i < pathNames.Count; i++)
                {
                    path = path + "\\" + pathNames[i];
                }
                return path;
            }
        }

        public static VirtualFileSystem Format(string path, int blockSize)
        {
            if (File.Exists(path))
            {
                throw new FsException("File '" + path + "' already exists.");
            }
            Container container = Container.Create(path, blockSize);
            int root = new DirectoryStore(container).Create(Container.Null);
            container.SetRootDirectory(root);
            container.Flush();
            return new VirtualFileSystem(container);
        }

        public static VirtualFileSystem Open(string path)
        {
            if (!File.Exists(path))
            {
                throw new FsException("Container '" + path + "' does not exist.");
            }
            Container container = Container.Open(path);
            bool recovered = false;
            int damaged = 0;
            try
            {
                if (container.IsDirty)
                {
                    // The previous session stopped in the middle of an operation.
                    Recovery recovery = new Recovery(container);
                    recovery.Run();
                    recovered = true;
                    damaged = recovery.DamagedBlocks;
                }
            }
            catch
            {
                container.Dispose();
                throw;
            }
            VirtualFileSystem fs = new VirtualFileSystem(container);
            fs.WasRecovered = recovered;
            fs.DamagedBlocksFound = damaged;
            return fs;
        }

        /// <summary>True if the container was repaired after an interrupted operation when it was opened.</summary>
        public bool WasRecovered { get; private set; }

        public int DamagedBlocksFound { get; private set; }

        /// <summary>
        /// Runs a modifying operation. The container is flagged as "in progress" on disk
        /// first; if the program stops before the flag is cleared, the next Open recovers.
        /// If the operation fails with an error, recovery runs right away, so blocks
        /// that were already allocated are not lost.
        /// </summary>
        private void Mutate(Action operation)
        {
            container.BeginOperation();
            bool succeeded = false;
            try
            {
                operation();
                succeeded = true;
            }
            finally
            {
                if (succeeded)
                {
                    container.EndOperation();
                }
                else
                {
                    try
                    {
                        new Recovery(container).Run();
                    }
                    catch (Exception)
                    {
                        // The dirty flag stays set; the next Open tries again.
                    }
                }
            }
        }

        /// <summary>check: verifies the checksums of every file under the current directory.</summary>
        public int Check(Action<string, string> reportDamaged)
        {
            int damaged = 0;
            DynamicArray<int> pending = new DynamicArray<int>();
            DynamicArray<string> paths = new DynamicArray<string>();
            pending.Push(CurrentDirectory);
            paths.Push(pathNames.Count == 0 ? "" : CurrentPath);

            while (pending.Count > 0)
            {
                int directory = pending.Pop();
                string prefix = paths.Pop();
                try
                {
                    DirectoryStore.DirectoryCursor cursor = directories.OpenCursor(directory);
                    while (cursor.MoveNext())
                    {
                        DirEntry entry = cursor.Current;
                        string path = prefix + "\\" + entry.Name;
                        if (entry.Type == EntryType.Directory)
                        {
                            pending.Push(entry.Start);
                            paths.Push(path);
                            continue;
                        }
                        try
                        {
                            files.Verify(entry.Start);
                        }
                        catch (FsException e)
                        {
                            damaged++;
                            reportDamaged(path, e.Message);
                        }
                    }
                }
                catch (FsException e)
                {
                    damaged++;
                    reportDamaged(prefix + "\\", e.Message);
                }
            }
            return damaged;
        }

        // ================================================================ files

        /// <summary>cpin: copies an external file into the container.</summary>
        public void CopyIn(string externalPath, string path)
        {
            int directory = Locate(path, out string name);
            ValidateName(name);
            if (!File.Exists(externalPath))
            {
                throw new FsException("External file '" + externalPath + "' does not exist.");
            }
            if (directories.Find(directory, name, out _))
            {
                throw new FsException("'" + name + "' already exists.");
            }

            using (FileStream source = new FileStream(externalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Mutate(() =>
                {
                    // Content first, directory entry last: until the entry exists,
                    // the new file is invisible and an interruption cannot harm anything.
                    int first = files.Write(source, out long size);
                    directories.Add(directory, EntryType.File, name, size, first);
                });
            }
        }

        /// <summary>cpout: copies a file from the container to the external file system.</summary>
        public void CopyOut(string path, string externalPath)
        {
            DirEntry entry = FindEntry(path, EntryType.File);
            bool completed = false;
            try
            {
                using (FileStream target = new FileStream(externalPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    files.Read(entry.Start, entry.Size, target);
                }
                completed = true;
            }
            finally
            {
                if (!completed && File.Exists(externalPath))
                {
                    File.Delete(externalPath);
                }
            }
        }

        /// <summary>rm: deletes a file.</summary>
        public void RemoveFile(string path)
        {
            DirEntry entry = FindEntry(path, EntryType.File);
            Mutate(() =>
            {
                // Unlink first, then free the blocks.
                directories.Remove(entry);
                files.Delete(entry.Start);
            });
        }

        /// <summary>ls: visits the entries of a directory (current by default) one by one.</summary>
        public void List(string path, Action<DirEntry> visit)
        {
            int directory = path == null ? CurrentDirectory : ResolveDirectory(path);
            DirectoryStore.DirectoryCursor cursor = directories.OpenCursor(directory);
            while (cursor.MoveNext())
            {
                visit(cursor.Current);
            }
        }

        // ========================================================== directories

        /// <summary>md: creates a directory.</summary>
        public void MakeDirectory(string path)
        {
            int parent = Locate(path, out string name);
            ValidateName(name);
            if (directories.Find(parent, name, out _))
            {
                throw new FsException("'" + name + "' already exists.");
            }
            Mutate(() =>
            {
                int block = directories.Create(parent);
                directories.Add(parent, EntryType.Directory, name, 0, block);
            });
        }

        /// <summary>cd: changes the current directory ("..", "\", "name" or a path like "a\b").</summary>
        public void ChangeDirectory(string path)
        {
            DynamicArray<int> blocks = CopyOf(pathBlocks);
            DynamicArray<string> names = CopyOf(pathNames);
            Walk(path, blocks, names);
            pathBlocks = blocks;
            pathNames = names;
        }

        /// <summary>rd: deletes a directory together with everything inside it.</summary>
        public void RemoveDirectory(string path)
        {
            DirEntry entry = FindEntry(path, EntryType.Directory);
            for (int i = 0; i < pathBlocks.Count; i++)
            {
                if (pathBlocks[i] == entry.Start)
                {
                    throw new FsException("Cannot remove the current directory or one of its parents.");
                }
            }

            Mutate(() =>
            {
                // Unlink from the parent first: from this moment the subtree is unreachable.
                directories.Remove(entry);

                // Then free the subtree with an explicit stack (no recursion, one block in memory per level).
                DynamicArray<int> pending = new DynamicArray<int>();
                pending.Push(entry.Start);
                while (pending.Count > 0)
                {
                    int directory = pending.Pop();
                    DirectoryStore.DirectoryCursor cursor = directories.OpenCursor(directory);
                    while (cursor.MoveNext())
                    {
                        DirEntry child = cursor.Current;
                        if (child.Type == EntryType.File)
                        {
                            files.Delete(child.Start);
                        }
                        else if (child.Type == EntryType.Directory)
                        {
                            pending.Push(child.Start);
                        }
                    }
                    directories.FreeBlocks(directory);
                }
            });
        }

        public void Dispose()
        {
            container.Dispose();
        }

        // ============================================================== helpers

        /// <summary>
        /// Applies a path to the given root-to-directory stacks. A leading "\" starts from the root.
        /// </summary>
        private void Walk(string path, DynamicArray<int> blocks, DynamicArray<string> names)
        {
            if (path.Length > 0 && Text.IsPathSeparator(path[0]))
            {
                while (blocks.Count > 1)
                {
                    blocks.Pop();
                    names.Pop();
                }
            }

            DynamicArray<string> parts = Text.SplitPath(path);
            for (int i = 0; i < parts.Count; i++)
            {
                string part = parts[i];
                if (Text.AreEqual(part, "."))
                {
                    continue;
                }
                if (Text.AreEqual(part, ".."))
                {
                    // The parent is read from the metadata of the directory itself.
                    int parent = directories.GetParent(blocks.Peek());
                    if (parent == Container.Null)
                    {
                        throw new FsException("Already at the root directory.");
                    }
                    blocks.Pop();
                    names.Pop();
                    continue;
                }
                if (!directories.Find(blocks.Peek(), part, out DirEntry entry) || entry.Type != EntryType.Directory)
                {
                    throw new FsException("Directory '" + part + "' not found.");
                }
                blocks.Push(entry.Start);
                names.Push(entry.Name);
            }
        }

        private int ResolveDirectory(string path)
        {
            DynamicArray<int> blocks = CopyOf(pathBlocks);
            DynamicArray<string> names = CopyOf(pathNames);
            Walk(path, blocks, names);
            return blocks.Peek();
        }

        /// <summary>Splits "a\b\name" into the directory "a\b" (resolved) and the last name.</summary>
        private int Locate(string path, out string name)
        {
            int end = path.Length;
            while (end > 0 && Text.IsPathSeparator(path[end - 1]))
            {
                end--;
            }
            int start = end;
            while (start > 0 && !Text.IsPathSeparator(path[start - 1]))
            {
                start--;
            }
            name = Text.Substring(path, start, end - start);
            if (start == 0)
            {
                return CurrentDirectory;
            }
            return ResolveDirectory(Text.Substring(path, 0, start));
        }

        private DirEntry FindEntry(string path, EntryType type)
        {
            int directory = Locate(path, out string name);
            if (!directories.Find(directory, name, out DirEntry entry) || entry.Type != type)
            {
                string kind = type == EntryType.File ? "File" : "Directory";
                throw new FsException(kind + " '" + path + "' not found.");
            }
            return entry;
        }

        private static DynamicArray<T> CopyOf<T>(DynamicArray<T> source)
        {
            DynamicArray<T> copy = new DynamicArray<T>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                copy.Add(source[i]);
            }
            return copy;
        }

        private static void ValidateName(string name)
        {
            if (name.Length == 0 || Text.AreEqual(name, ".") || Text.AreEqual(name, ".."))
            {
                throw new FsException("Invalid name '" + name + "'.");
            }
            if (Text.Contains(name, '\\') || Text.Contains(name, '/'))
            {
                throw new FsException("Names cannot contain '\\' or '/'.");
            }
            if (Text.ToUtf8(name).Length > DirectoryStore.MaxNameBytes)
            {
                throw new FsException("Name is too long (max " + DirectoryStore.MaxNameBytes + " bytes).");
            }
        }
    }
}
