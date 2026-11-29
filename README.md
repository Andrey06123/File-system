# File system on a single file

A C# console application that simulates a file system stored inside one binary
file (the *container*). All changes go straight to the container on disk; the
directory tree is never built in memory and written out in one go.

Work in progress — see the commit history for the implementation steps.
