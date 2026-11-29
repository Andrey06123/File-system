using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using FileSystem.Storage;
using FileSystem.Util;
using TextUtil = FileSystem.Util.Text;

namespace FileSystem.Gui
{
    /// <summary>
    /// Explorer-like window over the FileSystem.Core API: folder tree (TreeView),
    /// directory contents (ListView), menus, toolbar and status bar (StatusStrip).
    /// Every action calls the same API as the console commands (cpin, cpout, ls, rm, md, cd, rd).
    /// </summary>
    internal sealed class MainForm : Form
    {
        private const string FolderImage = "folder";
        private const string FileImage = "file";
        private const string ContainerImage = "container";
        private const string ContainerFilter = "Container files (*.fs)|*.fs|All files (*.*)|*.*";
        private static readonly string[] BlockSizes = { "256", "512", "1024", "2048", "4096", "8192", "16384", "65536" };

        private VirtualFileSystem fs;
        private string containerPath;
        private bool busy;
        private bool syncingTree;

        private readonly ImageList images = new ImageList();
        private readonly MenuStrip menu = new MenuStrip();
        private readonly ToolStrip toolbar = new ToolStrip();
        private readonly ToolStripTextBox address = new ToolStripTextBox();
        private readonly SplitContainer split = new SplitContainer();
        private readonly TreeView tree = new TreeView();
        private readonly ListView list = new ListView();
        private readonly StatusStrip status = new StatusStrip();
        private readonly ToolStripStatusLabel itemsLabel = new ToolStripStatusLabel();
        private readonly ToolStripStatusLabel messageLabel = new ToolStripStatusLabel();
        private readonly ToolStripProgressBar progress = new ToolStripProgressBar();
        private readonly ToolStripStatusLabel spaceLabel = new ToolStripStatusLabel();

        // Commands that need an open container / a selection.
        private ToolStripItem[] containerCommands;
        private ToolStripItem[] selectionCommands;
        private ToolStripMenuItem closeItem;

        public MainForm(string initialContainer)
        {
            Text = "File System Explorer";
            Size = new Size(960, 620);
            StartPosition = FormStartPosition.CenterScreen;
            BuildImages();
            BuildMenu();
            BuildToolbar();
            BuildViews();
            BuildStatus();

            Controls.Add(split);
            Controls.Add(toolbar);
            Controls.Add(menu);
            Controls.Add(status);
            MainMenuStrip = menu;

            UpdateCommands();
            if (initialContainer != null)
            {
                Shown += (s, e) => OpenContainer(initialContainer);
            }
        }

        // ================================================================== UI construction

        private void BuildImages()
        {
            images.ColorDepth = ColorDepth.Depth32Bit;
            images.ImageSize = new Size(16, 16);
            images.Images.Add(FolderImage, Icons.Folder());
            images.Images.Add(FileImage, Icons.File());
            images.Images.Add(ContainerImage, Icons.Container());
        }

        private void BuildMenu()
        {
            ToolStripMenuItem file = new ToolStripMenuItem("&File");
            ToolStripMenuItem newItem = Item("&New Container...", null, OnNewContainer, Keys.Control | Keys.N);
            ToolStripMenuItem openItem = Item("&Open Container...", null, OnOpenContainer, Keys.Control | Keys.O);
            closeItem = Item("&Close Container", null, (s, e) => CloseContainer(), Keys.None);
            file.DropDownItems.Add(newItem);
            file.DropDownItems.Add(openItem);
            file.DropDownItems.Add(closeItem);
            file.DropDownItems.Add(new ToolStripSeparator());
            file.DropDownItems.Add(Item("E&xit", null, (s, e) => Close(), Keys.Alt | Keys.F4));

            ToolStripMenuItem copyIn = Item("Copy &In (cpin)...", Icons.CopyIn(), OnCopyIn, Keys.Control | Keys.I);
            ToolStripMenuItem copyOut = Item("Copy &Out (cpout)...", Icons.CopyOut(), OnCopyOut, Keys.Control | Keys.E);
            ToolStripMenuItem newFolder = Item("New &Folder (md)...", Icons.NewFolder(), OnNewFolder, Keys.Control | Keys.Shift | Keys.N);
            ToolStripMenuItem delete = Item("&Delete (rm / rd)", Icons.Delete(), OnDelete, Keys.None);
            delete.ShortcutKeyDisplayString = "Del";
            ToolStripMenuItem refresh = Item("&Refresh", Icons.Refresh(), (s, e) => RefreshAll(), Keys.F5);
            // No menu shortcut: Ctrl+A must keep working in the path box (handled in the list instead).
            ToolStripMenuItem selectAll = Item("Select &All", null, (s, e) => SelectAll(), Keys.None);
            selectAll.ShortcutKeyDisplayString = "Ctrl+A";
            ToolStripMenuItem edit = new ToolStripMenuItem("&Edit");
            edit.DropDownItems.AddRange(new ToolStripItem[] { copyIn, copyOut, newFolder, delete, new ToolStripSeparator(), selectAll, refresh });

            ToolStripMenuItem up = Item("&Up (cd ..)", Icons.Up(), (s, e) => GoUp(), Keys.Alt | Keys.Up);
            ToolStripMenuItem root = Item("&Root (cd \\)", Icons.Container(), (s, e) => Navigate("\\"), Keys.Control | Keys.Home);
            ToolStripMenuItem go = new ToolStripMenuItem("&Go");
            go.DropDownItems.AddRange(new ToolStripItem[] { up, root });

            ToolStripMenuItem check = Item("&Check Integrity", null, OnCheck, Keys.None);
            ToolStripMenuItem info = Item("Container &Info", null, OnInfo, Keys.None);
            ToolStripMenuItem tools = new ToolStripMenuItem("&Tools");
            tools.DropDownItems.AddRange(new ToolStripItem[] { check, info });

            ToolStripMenuItem help = new ToolStripMenuItem("&Help");
            help.DropDownItems.Add(Item("&About", null, OnAbout, Keys.None));

            menu.Items.AddRange(new ToolStripItem[] { file, edit, go, tools, help });

            containerCommands = new ToolStripItem[] { closeItem, copyIn, newFolder, refresh, selectAll, up, root, check, info };
            selectionCommands = new ToolStripItem[] { copyOut, delete };
        }

        private void BuildToolbar()
        {
            ToolStripButton up = Button("Up", Icons.Up(), (s, e) => GoUp());
            ToolStripButton copyIn = Button("Copy In", Icons.CopyIn(), OnCopyIn);
            ToolStripButton copyOut = Button("Copy Out", Icons.CopyOut(), OnCopyOut);
            ToolStripButton newFolder = Button("New Folder", Icons.NewFolder(), OnNewFolder);
            ToolStripButton delete = Button("Delete", Icons.Delete(), OnDelete);
            ToolStripButton refresh = Button("Refresh", Icons.Refresh(), (s, e) => RefreshAll());

            address.AutoSize = false;
            address.Width = 320;
            address.ToolTipText = "Path inside the container (press Enter to go there)";
            address.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    Navigate(address.Text);
                }
            };
            ToolStripButton goButton = new ToolStripButton("Go", null, (s, e) => Navigate(address.Text));

            toolbar.GripStyle = ToolStripGripStyle.Hidden;
            toolbar.Items.AddRange(new ToolStripItem[]
            {
                up, new ToolStripSeparator(), copyIn, copyOut, newFolder, delete, new ToolStripSeparator(), refresh,
                new ToolStripSeparator(), new ToolStripLabel("Path:"), address, goButton,
            });

            containerCommands = Concat(containerCommands, new ToolStripItem[] { up, copyIn, newFolder, refresh, address, goButton });
            selectionCommands = Concat(selectionCommands, new ToolStripItem[] { copyOut, delete });
        }

        private void BuildViews()
        {
            split.Dock = DockStyle.Fill;
            split.FixedPanel = FixedPanel.Panel1;
            // The splitter can only be placed once the window has its real (DPI-scaled) size.
            Load += (s, e) => split.SplitterDistance = ClientSize.Width / 4;

            tree.Dock = DockStyle.Fill;
            tree.ImageList = images;
            tree.HideSelection = false;
            tree.BeforeExpand += OnTreeBeforeExpand;
            tree.AfterSelect += OnTreeAfterSelect;
            tree.NodeMouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Right)
                {
                    tree.SelectedNode = e.Node;
                }
            };
            tree.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Delete)
                {
                    DeleteTreeFolder();
                }
            };
            ContextMenuStrip treeMenu = new ContextMenuStrip();
            treeMenu.Items.Add("New Folder...", Icons.NewFolder(), OnNewFolder);
            treeMenu.Items.Add("Delete Folder", Icons.Delete(), (s, e) => DeleteTreeFolder());
            treeMenu.Items.Add("Refresh", Icons.Refresh(), (s, e) => RefreshAll());
            treeMenu.Opening += (s, e) => e.Cancel = fs == null || busy;
            tree.ContextMenuStrip = treeMenu;

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = true;
            list.HideSelection = false;
            list.SmallImageList = images;
            list.AllowDrop = true;
            list.Columns.Add("Name", 340);
            list.Columns.Add("Type", 110);
            list.Columns.Add("Size", 140, HorizontalAlignment.Right);
            list.ItemActivate += (s, e) => OpenSelected();
            list.SelectedIndexChanged += (s, e) => UpdateCommands();
            list.KeyDown += OnListKeyDown;
            list.DragEnter += OnListDragEnter;
            list.DragDrop += OnListDragDrop;

            ContextMenuStrip listMenu = new ContextMenuStrip();
            ToolStripItem open = listMenu.Items.Add("Open", null, (s, e) => OpenSelected());
            ToolStripItem copyOut = listMenu.Items.Add("Copy Out...", Icons.CopyOut(), OnCopyOut);
            ToolStripItem delete = listMenu.Items.Add("Delete", Icons.Delete(), OnDelete);
            listMenu.Items.Add(new ToolStripSeparator());
            listMenu.Items.Add("Copy In...", Icons.CopyIn(), OnCopyIn);
            listMenu.Items.Add("New Folder...", Icons.NewFolder(), OnNewFolder);
            listMenu.Items.Add("Refresh", Icons.Refresh(), (s, e) => RefreshAll());
            listMenu.Opening += (s, e) =>
            {
                e.Cancel = fs == null || busy;
                bool selected = list.SelectedItems.Count > 0;
                open.Enabled = list.SelectedItems.Count == 1;
                copyOut.Enabled = selected;
                delete.Enabled = selected;
            };
            list.ContextMenuStrip = listMenu;

            split.Panel1.Controls.Add(tree);
            split.Panel2.Controls.Add(list);
        }

        private void BuildStatus()
        {
            messageLabel.Spring = true;
            messageLabel.TextAlign = ContentAlignment.MiddleLeft;
            progress.Style = ProgressBarStyle.Marquee;
            progress.Visible = false;
            status.Items.AddRange(new ToolStripItem[] { itemsLabel, messageLabel, progress, spaceLabel });
        }

        private static ToolStripMenuItem Item(string text, Image image, EventHandler onClick, Keys keys)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(text, image, onClick);
            if (keys != Keys.None)
            {
                item.ShortcutKeys = keys;
            }
            return item;
        }

        private static ToolStripButton Button(string text, Image image, EventHandler onClick)
        {
            return new ToolStripButton(text, image, onClick) { DisplayStyle = ToolStripItemDisplayStyle.ImageAndText };
        }

        private static ToolStripItem[] Concat(ToolStripItem[] a, ToolStripItem[] b)
        {
            ToolStripItem[] result = new ToolStripItem[a.Length + b.Length];
            for (int i = 0; i < a.Length; i++)
            {
                result[i] = a[i];
            }
            for (int i = 0; i < b.Length; i++)
            {
                result[a.Length + i] = b[i];
            }
            return result;
        }

        // ================================================================== container

        private void OnNewContainer(object sender, EventArgs e)
        {
            using (SaveFileDialog dialog = new SaveFileDialog { Filter = ContainerFilter, Title = "Create container", FileName = "container.fs" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                string sizeText = PromptDialog.Ask(this, "Block size",
                    "Block size in bytes (cannot be changed later):", "4096", BlockSizes);
                if (sizeText == null)
                {
                    return;
                }
                if (!TextUtil.TryParseInt(sizeText, out int blockSize))
                {
                    ShowError("'" + sizeText + "' is not a valid number.");
                    return;
                }

                CloseContainer();
                try
                {
                    if (System.IO.File.Exists(dialog.FileName))
                    {
                        System.IO.File.Delete(dialog.FileName); // the dialog already asked to overwrite
                    }
                    VirtualFileSystem.Format(dialog.FileName, blockSize).Dispose();
                }
                catch (Exception ex) when (IsExpected(ex))
                {
                    ShowError(ex.Message);
                    return;
                }
                OpenContainer(dialog.FileName);
            }
        }

        private void OnOpenContainer(object sender, EventArgs e)
        {
            using (OpenFileDialog dialog = new OpenFileDialog { Filter = ContainerFilter, Title = "Open container" })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    OpenContainer(dialog.FileName);
                }
            }
        }

        private void OpenContainer(string path)
        {
            CloseContainer();
            try
            {
                fs = VirtualFileSystem.Open(path);
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                ShowError("Cannot open '" + path + "':\n" + ex.Message);
                return;
            }
            containerPath = path;
            Text = FileName(path) + " - File System Explorer";

            if (fs.WasRecovered)
            {
                string message = "The previous session was interrupted. The container was recovered and unfinished changes were discarded.";
                if (fs.DamagedBlocksFound > 0)
                {
                    message += "\n\n" + fs.DamagedBlocksFound + " damaged metadata block(s) were found. Use Tools > Check Integrity for details.";
                }
                MessageBox.Show(this, message, "Recovery", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            TreeNode root = new TreeNode(FileName(path)) { Tag = "\\", ImageKey = ContainerImage, SelectedImageKey = ContainerImage };
            tree.Nodes.Add(root);
            LoadChildren(root);
            root.Expand();
            Navigate("\\");
        }

        private void CloseContainer()
        {
            if (fs != null)
            {
                fs.Dispose();
                fs = null;
            }
            containerPath = null;
            tree.Nodes.Clear();
            list.Items.Clear();
            address.Text = "";
            Text = "File System Explorer";
            UpdateCommands();
            UpdateStatus();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy)
            {
                MessageBox.Show(this, "Please wait until the current operation finishes.", Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                e.Cancel = true;
                return;
            }
            CloseContainer();
            base.OnFormClosing(e);
        }

        // ================================================================== navigation (cd / ls)

        private void Navigate(string path)
        {
            if (fs == null || busy)
            {
                return;
            }
            try
            {
                fs.ChangeDirectory(path);
            }
            catch (FsException ex)
            {
                ShowError(ex.Message);
                address.Text = fs.CurrentPath;
                return;
            }
            LoadList();
            SelectTreeNode(fs.CurrentPath);
        }

        private void GoUp()
        {
            if (fs != null && !TextUtil.AreEqual(fs.CurrentPath, "\\"))
            {
                Navigate("..");
            }
        }

        /// <summary>Shows the current directory (ls): folders first, then files.</summary>
        private void LoadList()
        {
            DynamicArray<DirEntry> entries = new DynamicArray<DirEntry>();
            try
            {
                fs.List(null, entry => entries.Add(entry));
            }
            catch (FsException ex)
            {
                ShowError(ex.Message);
            }

            list.BeginUpdate();
            list.Items.Clear();
            int folders = 0;
            int files = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    DirEntry entry = entries[i];
                    bool isFolder = entry.Type == EntryType.Directory;
                    if (isFolder != (pass == 0))
                    {
                        continue;
                    }
                    ListViewItem item = new ListViewItem(entry.Name, isFolder ? FolderImage : FileImage) { Tag = entry };
                    item.SubItems.Add(isFolder ? "File folder" : "File");
                    item.SubItems.Add(isFolder ? "" : FormatBytes(entry.Size));
                    list.Items.Add(item);
                    if (isFolder)
                    {
                        folders++;
                    }
                    else
                    {
                        files++;
                    }
                }
            }
            list.EndUpdate();

            address.Text = fs.CurrentPath;
            itemsLabel.Text = (folders + files) + " item(s): " + folders + " folder(s), " + files + " file(s)";
            UpdateCommands();
            UpdateStatus();
        }

        private void OpenSelected()
        {
            if (list.SelectedItems.Count != 1)
            {
                return;
            }
            DirEntry entry = (DirEntry)list.SelectedItems[0].Tag;
            if (entry.Type == EntryType.Directory)
            {
                Navigate(entry.Name);
            }
            else
            {
                OnCopyOut(this, EventArgs.Empty);
            }
        }

        private void SelectAll()
        {
            foreach (ListViewItem item in list.Items)
            {
                item.Selected = true;
            }
        }

        private void RefreshAll()
        {
            if (fs == null || busy)
            {
                return;
            }
            TreeNode node = FindTreeNode(fs.CurrentPath);
            if (node != null)
            {
                bool expanded = node.IsExpanded;
                LoadChildren(node);
                if (expanded || node.Parent == null)
                {
                    node.Expand();
                }
            }
            LoadList();
            SelectTreeNode(fs.CurrentPath);
        }

        // ================================================================== tree

        /// <summary>Fills a tree node with its subfolders. Grand-children are loaded on expand.</summary>
        private void LoadChildren(TreeNode node)
        {
            string path = (string)node.Tag;
            DynamicArray<string> names = new DynamicArray<string>();
            try
            {
                fs.List(path, entry =>
                {
                    if (entry.Type == EntryType.Directory)
                    {
                        names.Add(entry.Name);
                    }
                });
            }
            catch (FsException ex)
            {
                messageLabel.Text = ex.Message;
            }

            tree.BeginUpdate();
            node.Nodes.Clear();
            for (int i = 0; i < names.Count; i++)
            {
                TreeNode child = new TreeNode(names[i])
                {
                    Tag = Combine(path, names[i]),
                    ImageKey = FolderImage,
                    SelectedImageKey = FolderImage,
                };
                child.Nodes.Add(new TreeNode()); // placeholder: real children are loaded on expand
                node.Nodes.Add(child);
            }
            tree.EndUpdate();
        }

        private static bool HasPlaceholder(TreeNode node) => node.Nodes.Count == 1 && node.Nodes[0].Tag == null;

        private void OnTreeBeforeExpand(object sender, TreeViewCancelEventArgs e)
        {
            if (fs != null && HasPlaceholder(e.Node))
            {
                LoadChildren(e.Node);
            }
        }

        private void OnTreeAfterSelect(object sender, TreeViewEventArgs e)
        {
            if (!syncingTree && e.Node != null && e.Node.Tag != null)
            {
                Navigate((string)e.Node.Tag);
            }
        }

        private TreeNode FindTreeNode(string path)
        {
            if (tree.Nodes.Count == 0)
            {
                return null;
            }
            TreeNode node = tree.Nodes[0];
            DynamicArray<string> parts = TextUtil.SplitPath(path);
            for (int i = 0; i < parts.Count; i++)
            {
                if (HasPlaceholder(node))
                {
                    LoadChildren(node);
                }
                TreeNode next = null;
                foreach (TreeNode child in node.Nodes)
                {
                    if (TextUtil.AreEqual(child.Text, parts[i]))
                    {
                        next = child;
                        break;
                    }
                }
                if (next == null)
                {
                    return node;
                }
                node.Expand();
                node = next;
            }
            return node;
        }

        private void SelectTreeNode(string path)
        {
            TreeNode node = FindTreeNode(path);
            if (node == null)
            {
                return;
            }
            syncingTree = true;
            tree.SelectedNode = node;
            node.EnsureVisible();
            syncingTree = false;
        }

        private void DeleteTreeFolder()
        {
            TreeNode node = tree.SelectedNode;
            if (fs == null || busy || node == null || node.Parent == null)
            {
                return;
            }
            // rd works on a child of the current directory, so go to the parent first.
            string name = node.Text;
            Navigate((string)node.Parent.Tag);
            foreach (ListViewItem item in list.Items)
            {
                item.Selected = TextUtil.AreEqual(item.Text, name) && ((DirEntry)item.Tag).Type == EntryType.Directory;
            }
            OnDelete(this, EventArgs.Empty);
        }

        // ================================================================== commands

        /// <summary>cpin: copies external files into the current directory.</summary>
        private async void OnCopyIn(object sender, EventArgs e)
        {
            if (fs == null || busy)
            {
                return;
            }
            using (OpenFileDialog dialog = new OpenFileDialog { Multiselect = true, Title = "Copy files into the container" })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    await Import(dialog.FileNames);
                }
            }
        }

        private void OnListDragEnter(object sender, DragEventArgs e)
        {
            e.Effect = fs != null && !busy && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        }

        private async void OnListDragDrop(object sender, DragEventArgs e)
        {
            if (fs != null && !busy && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                await Import(paths);
            }
        }

        /// <summary>Copies files (and, for drag &amp; drop, whole folders) into the current directory.</summary>
        private async Task Import(string[] externalPaths)
        {
            string target = fs.CurrentPath;
            DynamicArray<string> sources = new DynamicArray<string>();
            DynamicArray<bool> replace = new DynamicArray<bool>();
            DynamicArray<EntryType> replacedTypes = new DynamicArray<EntryType>();

            for (int i = 0; i < externalPaths.Length; i++)
            {
                string name = FileName(externalPaths[i]);
                ListViewItem existing = FindListItem(name);
                bool exists = existing != null;
                replacedTypes.Add(exists ? ((DirEntry)existing.Tag).Type : EntryType.Empty);
                if (exists)
                {
                    DialogResult answer = MessageBox.Show(this, "'" + name + "' already exists. Replace it?", "Copy In",
                        MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (answer == DialogResult.Cancel)
                    {
                        return;
                    }
                    if (answer == DialogResult.No)
                    {
                        replacedTypes.Pop();
                        continue;
                    }
                }
                sources.Add(externalPaths[i]);
                replace.Add(exists);
            }
            if (sources.Count == 0)
            {
                return;
            }

            await RunAsync("Copying into the container...", () =>
            {
                for (int i = 0; i < sources.Count; i++)
                {
                    string path = Combine(target, FileName(sources[i]));
                    if (replace[i])
                    {
                        Remove(path, replacedTypes[i]);
                    }
                    ImportPath(sources[i], path);
                }
            }, sources.Count + " item(s) copied in.");
        }

        private void ImportPath(string externalPath, string path)
        {
            if (Directory.Exists(externalPath))
            {
                fs.MakeDirectory(path);
                foreach (string file in Directory.GetFiles(externalPath))
                {
                    fs.CopyIn(file, Combine(path, FileName(file)));
                }
                foreach (string folder in Directory.GetDirectories(externalPath))
                {
                    ImportPath(folder, Combine(path, FileName(folder)));
                }
            }
            else
            {
                fs.CopyIn(externalPath, path);
            }
        }

        /// <summary>cpout: copies the selected files (and folders) to the external file system.</summary>
        private async void OnCopyOut(object sender, EventArgs e)
        {
            if (fs == null || busy || list.SelectedItems.Count == 0)
            {
                return;
            }

            string current = fs.CurrentPath;
            if (list.SelectedItems.Count == 1 && ((DirEntry)list.SelectedItems[0].Tag).Type == EntryType.File)
            {
                string name = list.SelectedItems[0].Text;
                using (SaveFileDialog dialog = new SaveFileDialog { FileName = name, Title = "Copy out of the container" })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK)
                    {
                        return;
                    }
                    string target = dialog.FileName;
                    await RunAsync("Copying out of the container...",
                        () => fs.CopyOut(Combine(current, name), target), "Copied to " + target);
                }
                return;
            }

            using (FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "Copy the selected items to:" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                string targetFolder = dialog.SelectedPath;
                DirEntry[] selected = SelectedEntries();
                await RunAsync("Copying out of the container...", () =>
                {
                    for (int i = 0; i < selected.Length; i++)
                    {
                        Export(Combine(current, selected[i].Name), selected[i].Type, JoinExternal(targetFolder, selected[i].Name));
                    }
                }, selected.Length + " item(s) copied to " + targetFolder);
            }
        }

        private void Export(string path, EntryType type, string externalPath)
        {
            if (type == EntryType.File)
            {
                fs.CopyOut(path, externalPath);
                return;
            }
            Directory.CreateDirectory(externalPath);
            DynamicArray<DirEntry> children = new DynamicArray<DirEntry>();
            fs.List(path, entry => children.Add(entry));
            for (int i = 0; i < children.Count; i++)
            {
                Export(Combine(path, children[i].Name), children[i].Type, JoinExternal(externalPath, children[i].Name));
            }
        }

        /// <summary>md: creates a folder in the current directory.</summary>
        private async void OnNewFolder(object sender, EventArgs e)
        {
            if (fs == null || busy)
            {
                return;
            }
            string name = PromptDialog.Ask(this, "New folder", "Folder name:", "New folder");
            if (name == null)
            {
                return;
            }
            string path = Combine(fs.CurrentPath, name);
            await RunAsync("Creating folder...", () => fs.MakeDirectory(path), "Folder '" + name + "' created.");
        }

        /// <summary>rm / rd: deletes the selected files and folders.</summary>
        private async void OnDelete(object sender, EventArgs e)
        {
            if (fs == null || busy || list.SelectedItems.Count == 0)
            {
                return;
            }
            DirEntry[] selected = SelectedEntries();
            string question = selected.Length == 1
                ? "Delete '" + selected[0].Name + "'?"
                : "Delete " + selected.Length + " items?";
            for (int i = 0; i < selected.Length; i++)
            {
                if (selected[i].Type == EntryType.Directory)
                {
                    question += "\n\nFolders are deleted together with everything inside them.";
                    break;
                }
            }
            if (MessageBox.Show(this, question, "Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                return;
            }

            string current = fs.CurrentPath;
            await RunAsync("Deleting...", () =>
            {
                for (int i = 0; i < selected.Length; i++)
                {
                    Remove(Combine(current, selected[i].Name), selected[i].Type);
                }
            }, selected.Length + " item(s) deleted.");
        }

        private void Remove(string path, EntryType type)
        {
            if (type == EntryType.Directory)
            {
                fs.RemoveDirectory(path);
            }
            else
            {
                fs.RemoveFile(path);
            }
        }

        private async void OnCheck(object sender, EventArgs e)
        {
            if (fs == null || busy)
            {
                return;
            }
            string current = fs.CurrentPath;
            DynamicArray<string> problems = new DynamicArray<string>();
            fs.ChangeDirectory("\\");
            bool ok = await RunAsync("Checking checksums...",
                () => fs.Check((path, problem) => problems.Add(path + ": " + problem)), null);
            Navigate(current);
            if (!ok)
            {
                return;
            }

            if (problems.Count == 0)
            {
                MessageBox.Show(this, "All checksums are valid.", "Check Integrity", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string message = problems.Count + " damaged item(s):\n";
            for (int i = 0; i < problems.Count && i < 20; i++)
            {
                message += "\n" + problems[i];
            }
            MessageBox.Show(this, message, "Check Integrity", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void OnInfo(object sender, EventArgs e)
        {
            if (fs == null)
            {
                return;
            }
            int used = fs.TotalBlocks - fs.FreeBlocks;
            string message = "Container: " + containerPath
                + "\n\nBlock size: " + FormatBytes(fs.BlockSize)
                + "\nTotal blocks: " + fs.TotalBlocks
                + "\nUsed blocks: " + used
                + "\nFree blocks: " + fs.FreeBlocks
                + "\nContainer size: " + FormatBytes(fs.ContainerSize);
            MessageBox.Show(this, message, "Container Info", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnAbout(object sender, EventArgs e)
        {
            MessageBox.Show(this,
                "File System Explorer\n\nGraphical interface for a file system stored in a single container file.\n"
                + "Supports folders, block deduplication and checksums with crash recovery.\n\n"
                + "Tip: drag files or folders from Windows Explorer into the list to copy them in.",
                "About", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete)
            {
                OnDelete(sender, e);
            }
            else if (e.KeyCode == Keys.Back)
            {
                GoUp();
            }
            else if (e.KeyCode == Keys.A && e.Control)
            {
                SelectAll();
                e.SuppressKeyPress = true;
            }
        }

        // ================================================================== running operations

        /// <summary>
        /// Runs a container operation in the background so the window stays responsive.
        /// The UI is disabled meanwhile (the container is used by one operation at a time).
        /// </summary>
        private async Task<bool> RunAsync(string statusText, Action work, string doneText)
        {
            busy = true;
            menu.Enabled = false;
            toolbar.Enabled = false;
            split.Enabled = false;
            UseWaitCursor = true;
            progress.Visible = true;
            messageLabel.Text = statusText;

            bool succeeded = false;
            string error = null;
            try
            {
                await Task.Run(work);
                succeeded = true;
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                error = ex.Message;
            }
            finally
            {
                busy = false;
                menu.Enabled = true;
                toolbar.Enabled = true;
                split.Enabled = true;
                UseWaitCursor = false;
                progress.Visible = false;
            }

            messageLabel.Text = succeeded ? doneText ?? "" : "Error: " + error;
            if (fs != null)
            {
                RefreshAll();
            }
            if (!succeeded)
            {
                ShowError(error);
            }
            return succeeded;
        }

        // ================================================================== helpers

        private void UpdateCommands()
        {
            bool open = fs != null;
            bool selection = open && list.SelectedItems.Count > 0;
            for (int i = 0; i < containerCommands.Length; i++)
            {
                containerCommands[i].Enabled = open;
            }
            for (int i = 0; i < selectionCommands.Length; i++)
            {
                selectionCommands[i].Enabled = selection;
            }
        }

        private void UpdateStatus()
        {
            if (fs == null)
            {
                itemsLabel.Text = "No container open";
                spaceLabel.Text = "";
                return;
            }
            int used = fs.TotalBlocks - fs.FreeBlocks;
            spaceLabel.Text = "Block " + FormatBytes(fs.BlockSize) + "  |  " + used + " / " + fs.TotalBlocks
                + " blocks used  |  container " + FormatBytes(fs.ContainerSize);
        }

        private DirEntry[] SelectedEntries()
        {
            DirEntry[] result = new DirEntry[list.SelectedItems.Count];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = (DirEntry)list.SelectedItems[i].Tag;
            }
            return result;
        }

        private ListViewItem FindListItem(string name)
        {
            foreach (ListViewItem item in list.Items)
            {
                if (TextUtil.AreEqual(item.Text, name))
                {
                    return item;
                }
            }
            return null;
        }

        private void ShowError(string message)
        {
            MessageBox.Show(this, message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private static bool IsExpected(Exception ex) => ex is FsException || ex is IOException || ex is UnauthorizedAccessException;

        /// <summary>Joins a container directory path and a name ("\" + "a" = "\a", "\a" + "b" = "\a\b").</summary>
        private static string Combine(string directory, string name)
        {
            return directory.Length > 0 && TextUtil.IsPathSeparator(directory[directory.Length - 1])
                ? directory + name
                : directory + "\\" + name;
        }

        private static string JoinExternal(string directory, string name) => Combine(directory, name);

        /// <summary>Last component of a path (own implementation instead of Path.GetFileName).</summary>
        private static string FileName(string path)
        {
            int end = path.Length;
            while (end > 0 && TextUtil.IsPathSeparator(path[end - 1]))
            {
                end--;
            }
            int start = end;
            while (start > 0 && !TextUtil.IsPathSeparator(path[start - 1]))
            {
                start--;
            }
            return TextUtil.Substring(path, start, end - start);
        }

        /// <summary>Formats a byte count with thousands separators, e.g. "3 000 000 B".</summary>
        private static string FormatBytes(long bytes)
        {
            string digits = bytes.ToString();
            char[] chars = new char[digits.Length + digits.Length / 3 + 2];
            int length = 0;
            for (int i = 0; i < digits.Length; i++)
            {
                if (i > 0 && (digits.Length - i) % 3 == 0)
                {
                    chars[length++] = ' ';
                }
                chars[length++] = digits[i];
            }
            chars[length++] = ' ';
            chars[length++] = 'B';
            return new string(chars, 0, length);
        }
    }
}
