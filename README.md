# File system on a single file

A C# application (console + Windows Forms GUI) that simulates a file system
stored inside one binary file (the *container*). All changes go straight to the container on disk; the
directory tree is never built in memory and written out in one go, and neither
the metadata nor whole files are ever loaded into memory. Everything is
processed one block at a time.

## Build

```bash
dotnet build
```

The solution has three projects (.NET 9):

| Project | Output | Role |
| --- | --- | --- |
| `src/FileSystem.Core` | library | the file system and its API (`VirtualFileSystem`) |
| `src/FileSystem` | `FileSystem.exe` | console front end |
| `src/FileSystem.Gui` | `FileSystemGui.exe` | graphical front end (Windows Forms) |

## Graphical interface

```text
src/FileSystem.Gui/bin/Debug/net9.0-windows/FileSystemGui.exe [container]
```

An Explorer-like window that works only through the `FileSystem.Core` API:

* **TreeView** with the folder hierarchy (loaded lazily, one folder at a time),
  **ListView** with the contents of the current folder (name, type, size).
* **Menu** (File / Edit / Go / Tools / Help), **toolbar**, context menus and a
  path box for typing a path such as `\Documents\Reports`.
* **StatusStrip** with the item count, the current operation and block usage.
* Commands map to the API: Copy In (`cpin`), Copy Out (`cpout`), New Folder
  (`md`), Delete (`rm` / `rd`), navigation (`cd`, `ls`), Check Integrity, Info.
* Drag files or whole folders from Windows Explorer into the list to copy them
  in; select folders and choose Copy Out to export them recursively.
* Long operations run in the background with a progress indicator; a recovery
  message is shown if the container was interrupted last time.

## Console usage

```text
FileSystem <container> format [blockSize]     create a new container (default block size 4096 B)
FileSystem <container> <command> [args...]    run one command
FileSystem <container>                        interactive shell (creates the container if missing)
```

| Command | Description |
| --- | --- |
| `cpin <external path> <name>` | copy an external file into the container |
| `cpout <name> <external path>` | copy a file from the container to the external file system |
| `ls [directory]` | list files (with sizes) and directories |
| `rm <name>` | delete a file |
| `md <name>` | create a directory in the current directory |
| `cd <name>` / `cd ..` / `cd \` | change the current directory |
| `rd <name>` | delete a directory with everything inside it |
| `info` | show block size and block usage |
| `check` | verify the checksums of all files in the current directory tree |

Names may also be paths, e.g. `FolderAAA\bbb.txt`, `..\x.txt` or `\FolderAAA`.
Arguments with spaces can be quoted: `cpin "C:\My files\a.txt" a.txt`.
The current directory lives only in memory, so `cd` is useful in the
interactive shell (`FileSystem c.fs`), where the prompt shows the current path.

Example:

```text
FileSystem c.fs format 4096
FileSystem c.fs cpin C:\aaa.txt bbb.txt
FileSystem c.fs md FolderAAA
FileSystem c.fs cpin C:\ccc.txt FolderAAA\ccc.txt
FileSystem c.fs ls
FileSystem c.fs cpout bbb.txt C:\ttt.txt
FileSystem c.fs rm bbb.txt
FileSystem c.fs rd FolderAAA
```

## Container layout

```text
[ header ×2 ][ hash buckets 16 KB ][ journal ][ group 0 ][ group 1 ] ...
group = [ descriptor block ][ K blocks ]      K = blockSize / 32
```

### 1. Files

* **Blocks.** All content is stored in fixed-size blocks (indexed organization),
  so deleted space is reused directly and no defragmentation is needed.
* **Descriptors.** Every block has a 32-byte descriptor (reference count, kind,
  next free block, CRC, content hash, next in hash chain, own checksum). Free
  blocks form a linked list through their descriptors, so allocation is O(1).
* **Growth.** When the free list is empty the container grows by one group,
  so files of any size can be stored.
* **Files.** A file is a chain of *index blocks*; each one holds the numbers of
  the data blocks of the file.

### 2. Directories

* A directory is a chain of directory blocks with fixed 128-byte entries
  (type, name up to 110 UTF-8 bytes, size, first block). The first block stores
  the parent directory, which `cd ..` reads. A subdirectory is an entry that
  points to the first block of another directory, so the hierarchy is a tree of
  such chains.
* `rd` first unlinks the entry from the parent, then frees the subtree with an
  explicit stack (no recursion).

### 3. Deduplication

* The block size N is chosen at `format` and never changes.
* Every data block is hashed with a hand-written 64-bit FNV-1a. An on-disk hash
  table (4096 buckets, with chains through the descriptors) finds blocks with
  the same hash. Candidates are compared byte by byte, so a collision can never
  merge different content.
* A block that is already stored (in any file) gets its reference count raised
  instead of being written again. `rm` lowers the count, and the block is freed
  (and removed from the hash table) only when the count reaches zero.

### 4. Resiliency

* **Checksums (CRC-32, hand-written).** Data blocks are written once and never
  modified, so their CRC lives in the descriptor. Directory and index blocks
  carry their CRC inside the block, so content and checksum are written
  together. Descriptors and both header copies have their own checksums.
  Checksums are updated on every write and verified on every read. A damaged
  block makes the current operation fail with an error (and `cpout` removes the
  partial output file).
* **Safe ordering.** New content is written completely before it is linked
  into a directory, and entries are unlinked before their blocks are freed.
  The tree reachable from the root is therefore always valid.
* **Journal.** The only metadata that is updated in place is directory blocks.
  Such an update first writes the new block image to a journal slot and flushes
  it, then writes in place. An interrupted write is replayed on the next start.
* **Dirty flag and recovery.** Each modifying command sets a *dirty* flag in the
  header (on disk) before it starts and clears it at the end. If the program is
  stopped in between (e.g. while copying a big file), the next start notices the
  flag and runs recovery:
  1. replay the journal;
  2. reset reference counts, free list and hash index;
  3. walk the tree from the root and count a reference for every reachable block
     (the marks are stored in the descriptors on disk);
  4. free every unreachable block (the half-copied file) and rebuild the hash index.

  The unfinished file is discarded; all other content stays usable. Recovery also
  runs immediately when a command fails with an error.
* **Testing aid.** Set `FS_SIMULATE_CRASH_AFTER_BLOCKS=N` to kill the process
  after N blocks of a `cpin`:

  ```bash
  FS_SIMULATE_CRASH_AFTER_BLOCKS=100 FileSystem c.fs cpin big.bin big.bin
  FileSystem c.fs ls      # recovers; big.bin is not there, the rest is intact
  ```

## Implementation rules

All helper types are implemented by hand: dynamic array / stack, command-line
tokenizer, path splitting, number parsing, UTF-8 encoding and decoding, and the
FNV-1a and CRC-32 hash functions. No LINQ, `string.Split`, `IndexOf`, `Regex`,
built-in collections or built-in hash functions are used (implicit usings are
disabled in the project).

## Source overview

| File | Purpose |
| --- | --- |
| `FileSystem/Program.cs` | console: command-line parsing, interactive shell |
| `FileSystem.Gui/MainForm.cs` | GUI: main window (TreeView, ListView, menus, StatusStrip) |
| `FileSystem.Core/VirtualFileSystem.cs` | API: cpin, cpout, ls, rm, md, cd, rd, check |
| `FileSystem.Core/Storage/Container.cs` | header, blocks, descriptors, free list, hash index, journal |
| `FileSystem.Core/Storage/FileStore.cs` | file content as index blocks + data blocks, deduplication |
| `FileSystem.Core/Storage/DirectoryStore.cs` | directory blocks and entries |
| `FileSystem.Core/Storage/Recovery.cs` | consistency recovery after an interrupted operation |
| `FileSystem.Core/Util/*` | own dynamic array, text, byte and hashing helpers |
