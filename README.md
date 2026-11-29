# File system on a single file

A C# console application that simulates a file system stored inside one binary
file (the *container*). All changes go straight to the container on disk; the
directory tree is never built in memory and written out in one go.

## Build

```
dotnet build
```

The executable is `src/FileSystem/bin/Debug/net9.0/fs.exe`.

## Usage

```
fs <container> format [blockSize]     create a new container (default block size 4096 B)
fs <container> <command> [args...]    run one command
fs <container>                        interactive shell
```

| Command | Description |
|---|---|
| `cpin <external path> <name>` | copy an external file into the container |
| `cpout <name> <external path>` | copy a file from the container to the external file system |
| `ls [directory]` | list files (with sizes) and directories |
| `rm <name>` | delete a file |
| `md <name>` | create a directory in the current directory |
| `cd <name>` / `cd ..` / `cd \` | change the current directory |
| `rd <name>` | delete a directory with everything inside it |

Names may also be paths, e.g. `FolderAAA\bbb.txt`, `..\x.txt` or `\FolderAAA`.
The current directory lives only in memory, so `cd` is useful in the
interactive shell (`fs c.fs`), where the prompt shows the current path.

Example:

```
fs c.fs format 4096
fs c.fs cpin C:\aaa.txt bbb.txt
fs c.fs ls
fs c.fs cpout bbb.txt C:\ttt.txt
fs c.fs rm bbb.txt
```

## Container layout

```
[ header 512 B ][ group 0 ][ group 1 ] ...
group = [ descriptor block ][ K data blocks ]      K = blockSize / 32
```

* **Blocks.** All content is stored in fixed-size blocks (indexed organization),
  so deleted space is reused directly and no defragmentation is needed.
* **Descriptors.** Every block has a 32-byte descriptor (reference count, kind,
  next free block). Free blocks form a linked list through their descriptors,
  so allocation is O(1) and nothing is loaded into memory as a whole.
* **Growth.** When the free list is empty the container grows by one group.
* **Files.** A file is a chain of *index blocks*; each one holds the numbers of
  the data blocks of the file. Files of any size can be stored.
* **Directories.** A directory is a chain of directory blocks with fixed
  128-byte entries (type, name up to 110 UTF-8 bytes, size, first block).
  The first block stores the parent directory, which `cd ..` uses. A
  subdirectory is an entry that points to the first block of another
  directory, so the hierarchy is a tree of such chains.
* **Removing directories.** `rd` first unlinks the entry from the parent, then
  frees the subtree with an explicit stack (no recursion).

All helper types (dynamic array, stack, text processing, UTF-8 encoding) are
implemented by hand; no LINQ, `string.Split`, `IndexOf`, `Regex` or built-in
collections are used.
