using System;
using System.IO;
using FileSystem.Storage;
using FileSystem.Util;

namespace FileSystem
{
    /// <summary>
    /// The public API of the file system (used by the console front end).
    /// Every operation is applied directly to the container on disk.
    /// </summary>
    internal sealed class VirtualFileSystem : IDisposable
    {
        private readonly Container container;
        private readonly FileStore files;
        private readonly DirectoryStore directories;
        private int currentDirectory;

        private VirtualFileSystem(Container container)
        {
            this.container = container;
            files = new FileStore(container);
            directories = new DirectoryStore(container);
            currentDirectory = container.RootDirectory;
        }

        public int BlockSize => container.BlockSize;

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
            return new VirtualFileSystem(Container.Open(path));
        }

        /// <summary>cpin: copies an external file into the current directory.</summary>
        public void CopyIn(string externalPath, string name)
        {
            ValidateName(name);
            if (!File.Exists(externalPath))
            {
                throw new FsException("External file '" + externalPath + "' does not exist.");
            }
            if (directories.Find(currentDirectory, name, out _))
            {
                throw new FsException("'" + name + "' already exists.");
            }

            using (FileStream source = new FileStream(externalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int first = files.Write(source, out long size);
                directories.Add(currentDirectory, EntryType.File, name, size, first);
            }
            container.Flush();
        }

        /// <summary>cpout: copies a file from the current directory to the external file system.</summary>
        public void CopyOut(string name, string externalPath)
        {
            DirEntry entry = FindFile(name);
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

        /// <summary>rm: deletes a file from the current directory.</summary>
        public void RemoveFile(string name)
        {
            DirEntry entry = FindFile(name);
            // Unlink first, then free the blocks.
            directories.Remove(entry);
            files.Delete(entry.Start);
            container.Flush();
        }

        /// <summary>ls: visits the entries of the current directory one by one.</summary>
        public void List(Action<DirEntry> visit)
        {
            DirectoryStore.DirectoryCursor cursor = directories.OpenCursor(currentDirectory);
            while (cursor.MoveNext())
            {
                visit(cursor.Current);
            }
        }

        public void Dispose()
        {
            container.Dispose();
        }

        private DirEntry FindFile(string name)
        {
            if (!directories.Find(currentDirectory, name, out DirEntry entry) || entry.Type != EntryType.File)
            {
                throw new FsException("File '" + name + "' not found.");
            }
            return entry;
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
