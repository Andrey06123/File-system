using System;

namespace FileSystem
{
    /// <summary>An error that is reported to the user (bad command, missing file, corruption...).</summary>
    internal class FsException : Exception
    {
        public FsException(string message) : base(message)
        {
        }
    }
}
