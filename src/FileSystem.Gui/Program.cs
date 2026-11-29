using System;
using System.Windows.Forms;

namespace FileSystem.Gui
{
    internal static class Program
    {
        /// <summary>Usage: FileSystemGui [container]</summary>
        [STAThread]
        private static void Main(string[] args)
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm(args.Length > 0 ? args[0] : null));
        }
    }
}
