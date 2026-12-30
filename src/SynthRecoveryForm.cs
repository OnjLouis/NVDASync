using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NvdaAddonSync
{
    internal sealed class SynthRecoveryForm : Form
    {
        private readonly ComboBox dates = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "Recovery date" };
        private readonly CheckedListBox items = new CheckedListBox { Dock = DockStyle.Fill, IntegralHeight = false,
            CheckOnClick = true, AccessibleName = "Items to restore" };
        private readonly TextBox details = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
            ScrollBars = ScrollBars.Vertical, AccessibleName = "Recovery details" };
        private readonly Button restore = new Button { Text = "&Restore checked items...", AutoSize = true, Enabled = false };
        private readonly string folder;
        private readonly Func<bool> syncBusy, autoSync;
        private readonly Action<string> log;
        private bool restoring;
        internal bool IsRestoring { get { return restoring; } }

        public SynthRecoveryForm(string folder, Func<bool> syncBusy, Func<bool> autoSync, Action<string> log)
        {
            this.folder = folder;
            this.syncBusy = syncBusy;
            this.autoSync = autoSync;
            this.log = log;
            Text = "Restore synthesizer settings and voices";
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MinimumSize = new Size(600, 400);
            Size = new Size(740, 500);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10), ColumnCount = 1 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (var i = 0; i < 7; i++)
                layout.RowStyles.Add(i == 3 || i == 5 ? new RowStyle(SizeType.Percent, 50) : new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);
            layout.Controls.Add(new Label { Text = "Recovery &date", AutoSize = true });
            layout.Controls.Add(dates);
            layout.Controls.Add(new Label { Text = "&Items to restore", AutoSize = true });
            layout.Controls.Add(items);
            layout.Controls.Add(new Label { Text = "D&etails", AutoSize = true });
            layout.Controls.Add(details);
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            buttons.Controls.Add(restore);
            var close = new Button { Text = "&Close", AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(close);
            layout.Controls.Add(buttons);
            CancelButton = close;
            dates.SelectedIndexChanged += delegate { LoadItems(); };
            items.ItemCheck += delegate(object sender, ItemCheckEventArgs e)
            {
                restore.Enabled = e.NewValue == CheckState.Checked || items.CheckedItems.Count > 1;
            };
            restore.Click += RestoreChecked;
            FormClosing += delegate(object sender, FormClosingEventArgs e) { if (restoring) e.Cancel = true; };
            HelpRequested += delegate(object sender, HelpEventArgs e)
            {
                e.Handled = true;
                MessageBox.Show(this, "Choose a recovery date. Press Space to check each item to restore. " +
                    "Turn off automatic sync first. Existing settings and folders are skipped. " +
                    "The original backup stays in place. A later sync can replace changes on a secondary copy.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            Shown += delegate
            {
                try
                {
                    foreach (var path in SynthCleanupService.RecoveryDates(folder))
                        dates.Items.Add(Path.GetFileName(path));
                    if (dates.Items.Count > 0)
                    {
                        dates.SelectedIndex = 0;
                        dates.Focus();
                    }
                    else details.Text = "No recovery folders found.";
                }
                catch (Exception ex) { details.Text = ex.Message; }
                if (dates.Items.Count == 0) details.Focus();
            };
        }

        private string SelectedBackup
        {
            get { return Path.Combine(SynthCleanupService.RecoveryRoot(folder), (string)dates.SelectedItem); }
        }

        private void LoadItems()
        {
            items.Items.Clear();
            restore.Enabled = false;
            try
            {
                foreach (var item in SynthCleanupService.RecoveryItems(folder, SelectedBackup))
                    items.Items.Add(item, false);
                details.Text = "Restore to " + folder + Environment.NewLine +
                    "Existing items are skipped. The backup is kept. Pause automatic sync before restoring.";
                if (File.Exists(Path.Combine(SelectedBackup, "nvda.ini")) &&
                    !File.Exists(Path.Combine(SelectedBackup, SynthCleanupService.RecoveryList)))
                    details.AppendText(Environment.NewLine + "This older backup does not identify removed settings. Only voice folders can be restored here.");
                if (items.Items.Count == 0) details.AppendText(Environment.NewLine + "No individual items available.");
                else items.SelectedIndex = 0;
                details.Select(0, 0);
            }
            catch (Exception ex) { details.Text = ex.Message; }
        }

        private void CheckSync()
        {
            if (syncBusy() || autoSync())
                throw new InvalidOperationException("Turn off automatic sync and wait for any current sync to finish before restoring.");
        }

        private async void RestoreChecked(object sender, EventArgs e)
        {
            var selected = items.CheckedItems.Cast<SynthCleanupItem>().ToList();
            if (restoring || selected.Count == 0) return;
            try
            {
                CheckSync();
                var backup = SelectedBackup;
                var prompt = "Restore to " + folder + "?" + Environment.NewLine +
                    string.Join(Environment.NewLine, selected) + Environment.NewLine +
                    "Existing items will be skipped. A later sync may replace changes in a secondary copy.";
                if (MessageBox.Show(this, prompt, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                CheckSync();
                var changeSettings = selected.Any(i => !i.IsFolder);
                var closed = changeSettings
                    ? LiveNvdaGuard.PrepareForWrites(this, new[] { Path.Combine(folder, "nvda.ini") }, "nvda.ini", log)
                    : null;
                if (changeSettings && closed == null) return;
                string result;
                try
                {
                    CheckSync();
                    restoring = true;
                    details.Text = "Restoring selected items. Please wait.";
                    details.Focus();
                    dates.Enabled = items.Enabled = restore.Enabled = false;
                    result = await Task.Run(() => SynthCleanupService.Restore(folder, backup, selected));
                }
                finally
                {
                    if (closed != null) LiveNvdaGuard.Relaunch(closed, log);
                    restoring = false;
                    dates.Enabled = items.Enabled = true;
                    restore.Enabled = items.CheckedItems.Count > 0;
                }
                log("Restore to " + folder + ": " + result);
                LoadItems();
                details.Text = result;
                details.Select(0, 0);
                details.Focus();
            }
            catch (Exception ex)
            {
                log("Recovery failed: " + ex.Message);
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
