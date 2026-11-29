using System.Drawing;
using System.Windows.Forms;

namespace FileSystem.Gui
{
    /// <summary>A small dialog that asks for one value (free text, optionally with suggestions).</summary>
    internal sealed class PromptDialog : Form
    {
        private readonly Control input;

        private PromptDialog(string title, string label, string value, string[] suggestions)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(360, 120);

            Label caption = new Label { Text = label, Location = new Point(12, 12), AutoSize = true };

            if (suggestions == null)
            {
                input = new TextBox { Text = value };
            }
            else
            {
                ComboBox combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown };
                combo.Items.AddRange(suggestions);
                combo.Text = value;
                input = combo;
            }
            input.Location = new Point(12, 36);
            input.Width = 336;

            Button ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(192, 80), Width = 75 };
            Button cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(273, 80), Width = 75 };
            AcceptButton = ok;
            CancelButton = cancel;

            Controls.Add(caption);
            Controls.Add(input);
            Controls.Add(ok);
            Controls.Add(cancel);
        }

        /// <summary>Shows the dialog; returns null if it was cancelled.</summary>
        public static string Ask(IWin32Window owner, string title, string label, string value, string[] suggestions = null)
        {
            using (PromptDialog dialog = new PromptDialog(title, label, value, suggestions))
            {
                return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.input.Text : null;
            }
        }
    }
}
