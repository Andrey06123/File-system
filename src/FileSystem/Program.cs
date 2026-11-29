using System;
using System.IO;
using FileSystem.Storage;
using FileSystem.Util;

namespace FileSystem
{
    /// <summary>
    /// Console front end.
    ///
    ///   fs &lt;container&gt; format [blockSize]     create a new container
    ///   fs &lt;container&gt; &lt;command&gt; [args...]   run one command
    ///   fs &lt;container&gt;                      interactive shell
    /// </summary>
    internal static class Program
    {
        private const int DefaultBlockSize = 4096;

        private static int Main(string[] args)
        {
            if (args.Length == 0)
            {
                PrintUsage();
                return 1;
            }

            string containerPath = args[0];
            try
            {
                if (args.Length >= 2 && Text.AreEqual(Text.ToLowerAscii(args[1]), "format"))
                {
                    int blockSize = DefaultBlockSize;
                    if (args.Length >= 3 && !Text.TryParseInt(args[2], out blockSize))
                    {
                        throw new FsException("Invalid block size '" + args[2] + "'.");
                    }
                    using (VirtualFileSystem created = VirtualFileSystem.Format(containerPath, blockSize))
                    {
                        Console.WriteLine("Container '" + containerPath + "' created (block size " + blockSize + " B).");
                    }
                    return 0;
                }

                if (args.Length == 1 && !File.Exists(containerPath))
                {
                    // Starting the shell on a new container: create it with the default block size.
                    VirtualFileSystem.Format(containerPath, DefaultBlockSize).Dispose();
                    Console.WriteLine("Container '" + containerPath + "' did not exist and was created (block size "
                        + DefaultBlockSize + " B).");
                }

                using (VirtualFileSystem fs = VirtualFileSystem.Open(containerPath))
                {
                    if (fs.WasRecovered)
                    {
                        Console.WriteLine("The previous session was interrupted; the container was recovered"
                            + " and unfinished changes were discarded.");
                        if (fs.DamagedBlocksFound > 0)
                        {
                            Console.WriteLine("Warning: " + fs.DamagedBlocksFound
                                + " damaged metadata block(s) found. Run 'check' for details.");
                        }
                    }

                    if (args.Length == 1)
                    {
                        RunShell(fs);
                        return 0;
                    }

                    DynamicArray<string> command = new DynamicArray<string>();
                    for (int i = 1; i < args.Length; i++)
                    {
                        command.Add(args[i]);
                    }
                    return Execute(fs, command) ? 0 : 1;
                }
            }
            catch (FsException e)
            {
                Console.WriteLine("Error: " + e.Message);
                return 1;
            }
            catch (IOException e)
            {
                Console.WriteLine("I/O error: " + e.Message);
                return 1;
            }
            catch (UnauthorizedAccessException e)
            {
                Console.WriteLine("Access denied: " + e.Message);
                return 1;
            }
        }

        private static void RunShell(VirtualFileSystem fs)
        {
            Console.WriteLine("Type 'help' for the list of commands, 'exit' to quit.");
            while (true)
            {
                Console.Write(fs.CurrentPath + "> ");
                string line = Console.ReadLine();
                if (line == null)
                {
                    return;
                }

                DynamicArray<string> tokens;
                try
                {
                    tokens = Text.Tokenize(line);
                }
                catch (FsException e)
                {
                    Console.WriteLine("Error: " + e.Message);
                    continue;
                }
                if (tokens.Count == 0)
                {
                    continue;
                }

                string name = Text.ToLowerAscii(tokens[0]);
                if (Text.AreEqual(name, "exit") || Text.AreEqual(name, "quit"))
                {
                    return;
                }
                Execute(fs, tokens);
            }
        }

        /// <summary>Runs one command. Returns false if it failed.</summary>
        private static bool Execute(VirtualFileSystem fs, DynamicArray<string> tokens)
        {
            string command = Text.ToLowerAscii(tokens[0]);
            try
            {
                switch (command)
                {
                    case "cpin":
                        RequireArgs(tokens, 2, "cpin <external path> <name>");
                        fs.CopyIn(tokens[1], tokens[2]);
                        return true;

                    case "cpout":
                        RequireArgs(tokens, 2, "cpout <name> <external path>");
                        fs.CopyOut(tokens[1], tokens[2]);
                        return true;

                    case "rm":
                        RequireArgs(tokens, 1, "rm <name>");
                        fs.RemoveFile(tokens[1]);
                        return true;

                    case "ls":
                        if (tokens.Count > 2)
                        {
                            throw new FsException("Usage: ls [directory]");
                        }
                        PrintListing(fs, tokens.Count == 2 ? tokens[1] : null);
                        return true;

                    case "md":
                        RequireArgs(tokens, 1, "md <name>");
                        fs.MakeDirectory(tokens[1]);
                        return true;

                    case "cd":
                        if (tokens.Count == 1)
                        {
                            Console.WriteLine(fs.CurrentPath);
                            return true;
                        }
                        RequireArgs(tokens, 1, "cd <name> | cd .. | cd \\");
                        fs.ChangeDirectory(tokens[1]);
                        return true;

                    case "rd":
                        RequireArgs(tokens, 1, "rd <name>");
                        fs.RemoveDirectory(tokens[1]);
                        return true;

                    case "info":
                        RequireArgs(tokens, 0, "info");
                        Console.WriteLine("  Block size:     " + fs.BlockSize + " B");
                        Console.WriteLine("  Total blocks:   " + fs.TotalBlocks);
                        Console.WriteLine("  Used blocks:    " + (fs.TotalBlocks - fs.FreeBlocks));
                        Console.WriteLine("  Free blocks:    " + fs.FreeBlocks);
                        Console.WriteLine("  Container size: " + fs.ContainerSize + " B");
                        return true;

                    case "check":
                        RequireArgs(tokens, 0, "check");
                        int damaged = fs.Check((path, problem) => Console.WriteLine("  DAMAGED " + path + ": " + problem));
                        Console.WriteLine(damaged == 0 ? "  All checksums are valid." : "  " + damaged + " damaged item(s).");
                        return damaged == 0;

                    case "help":
                        PrintHelp();
                        return true;

                    default:
                        Console.WriteLine("Unknown command '" + tokens[0] + "'. Type 'help'.");
                        return false;
                }
            }
            catch (FsException e)
            {
                Console.WriteLine("Error: " + e.Message);
            }
            catch (IOException e)
            {
                Console.WriteLine("I/O error: " + e.Message);
            }
            catch (UnauthorizedAccessException e)
            {
                Console.WriteLine("Access denied: " + e.Message);
            }
            return false;
        }

        private static void PrintListing(VirtualFileSystem fs, string path)
        {
            int count = 0;
            fs.List(path, entry =>
            {
                string size = entry.Type == EntryType.Directory ? "<DIR>" : entry.Size + "B";
                Console.WriteLine("  " + Text.PadRight(entry.Name, 30) + " " + size);
                count++;
            });
            if (count == 0)
            {
                Console.WriteLine("  (empty)");
            }
        }

        private static void RequireArgs(DynamicArray<string> tokens, int count, string usage)
        {
            if (tokens.Count != count + 1)
            {
                throw new FsException("Usage: " + usage);
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  fs <container> format [blockSize]   create a new container (default block size "
                + DefaultBlockSize + ")");
            Console.WriteLine("  fs <container> <command> [args]     run a single command");
            Console.WriteLine("  fs <container>                      start an interactive shell");
            Console.WriteLine();
            PrintHelp();
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Commands:");
            Console.WriteLine("  cpin <external path> <name>   copy a file into the container");
            Console.WriteLine("  cpout <name> <external path>  copy a file out of the container");
            Console.WriteLine("  ls [directory]                list a directory (current by default)");
            Console.WriteLine("  rm <name>                     delete a file");
            Console.WriteLine("  md <name>                     create a directory");
            Console.WriteLine("  cd <name> | .. | \\            change the current directory");
            Console.WriteLine("  rd <name>                     delete a directory and everything in it");
            Console.WriteLine("Names may also be paths, e.g. FolderAAA\\bbb.txt or \\FolderAAA.");
            Console.WriteLine("  info                          show block usage of the container");
            Console.WriteLine("  check                         verify the checksums of all files in the current directory tree");
            Console.WriteLine("  help                          show this help");
            Console.WriteLine("  exit                          leave the shell");
        }
    }
}
