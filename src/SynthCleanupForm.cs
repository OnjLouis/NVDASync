using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace NvdaAddonSync
{
    internal sealed class SynthCleanupForm : Form
    {
        private readonly List<string> locations = new List<string>();
        private readonly ComboBox location = new ComboBox();
        private readonly CheckedListBox choices = new CheckedListBox();
        private readonly CheckBox selectAll;
        private readonly TextBox details = new TextBox();
        private readonly Button remove = new Button();
        private readonly Button recovery = new Button();
        private readonly Button restore = new Button();
        private readonly Func<bool> autoSync;
        private readonly Func<bool> syncBusy;
        private readonly Action<string> log;
        private string folder;

        public SynthCleanupForm(string primary, IEnumerable<string> secondaries, Func<bool> syncBusy, Action<string> log,
            Func<bool> autoSync = null)
        {
            this.syncBusy = syncBusy;
            this.autoSync = autoSync ?? (() => false);
            this.log = log;
            Text = "Clean up synthesizers and voice data";
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MinimumSize = new Size(640, 430);
            Size = new Size(850, 590);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10), ColumnCount = 1, RowCount = 7 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (var row = 0; row < layout.RowCount; row++)
            {
                layout.RowStyles.Add(row == 3 || row == 5
                    ? new RowStyle(SizeType.Percent, row == 3 ? 58 : 42)
                    : new RowStyle(SizeType.AutoSize));
            }
            Controls.Add(layout);
            layout.Controls.Add(new Label { Text = "NVDA &location", AutoSize = true, TabIndex = 0 });
            location.DropDownStyle = ComboBoxStyle.DropDownList;
            location.AccessibleName = "NVDA location";
            location.Dock = DockStyle.Top;
            location.TabIndex = 1;
            locations.Add(primary);
            location.Items.Add("Primary - " + primary);
            foreach (var path in secondaries)
            {
                locations.Add(path);
                location.Items.Add("Secondary - " + path);
            }
            location.SelectedIndex = 0;
            location.SelectedIndexChanged += delegate { RefreshChoices(); };
            layout.Controls.Add(location);

            layout.Controls.Add(new Label { Text = "&Items to review (Space toggles one, Ctrl+A then Space toggles all)", AutoSize = true, TabIndex = 2 });
            selectAll = ReviewSelection.CreateSelectAll(choices, "Select &all");
            choices.Dock = DockStyle.Fill;
            choices.IntegralHeight = false;
            choices.TabIndex = 3;
            choices.AccessibleName = "Items to review";
            choices.CheckOnClick = true;
            choices.SelectedIndexChanged += delegate { ShowDetails(); };
            choices.ItemCheck += delegate(object sender, ItemCheckEventArgs e)
            {
                remove.Enabled = e.NewValue == CheckState.Checked || choices.CheckedItems.Count > 1;
            };
            layout.Controls.Add(choices);
            layout.Controls.Add(new Label { Text = "&Details", AutoSize = true, TabIndex = 4 });
            details.Multiline = true;
            details.ReadOnly = true;
            details.ScrollBars = ScrollBars.Vertical;
            details.Dock = DockStyle.Fill;
            details.AccessibleName = "Details";
            details.TabIndex = 5;
            layout.Controls.Add(details);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, TabIndex = 6 };
            buttons.Controls.Add(selectAll);
            var refresh = new Button { Text = "&Refresh", AutoSize = true };
            refresh.Click += delegate { RefreshChoices(); FocusResults(); };
            buttons.Controls.Add(refresh);
            remove.Text = "&Move checked items to recovery...";
            remove.AutoSize = true;
            remove.Enabled = false;
            remove.Click += delegate { MoveChecked(); };
            buttons.Controls.Add(remove);
            restore.Text = "Res&tore items...";
            restore.AutoSize = true;
            restore.Enabled = false;
            restore.Click += delegate
            {
                using (var dialog = new SynthRecoveryForm(folder, syncBusy, this.autoSync, log))
                    dialog.ShowDialog(this);
                RefreshChoices();
                restore.Focus();
            };
            buttons.Controls.Add(restore);
            recovery.Text = "&Open recovery folder";
            recovery.AutoSize = true;
            recovery.Click += delegate { OpenRecovery(); };
            buttons.Controls.Add(recovery);
            var close = new Button { Text = "&Close", AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(close);
            CancelButton = close;
            layout.Controls.Add(buttons);
            HelpRequested += delegate(object sender, HelpEventArgs e)
            {
                e.Handled = true;
                var help = location.Focused ? "Select a primary or secondary NVDA folder. Changing the location clears your checks."
                    : restore.Focused ? "Pause automatic sync first. Choose a dated backup and check the settings or voice folders to restore. Existing items are never replaced."
                    : recovery.Focused ? "Open the dated backups in Explorer. Use Restore items for individual settings or voice folders."
                    : remove.Focused ? "Press Tab at the confirmation to review the selected items. Changing live settings also needs permission to restart NVDA."
                    : "Space toggles one item. Ctrl+A from the list focuses Select all. Press Space there or use Alt+A to check or clear all settings and voice folders in this location. Alt+I returns to the list. Review each item before moving it.";
                MessageBox.Show(this, help, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            Shown += delegate { RefreshChoices(); FocusResults(); };
        }

        private void FocusResults()
        {
            if (choices.Items.Count > 0)
            {
                choices.Focus();
            }
            else
            {
                details.Focus();
            }
        }

        private void RefreshChoices()
        {
            choices.Items.Clear();
            selectAll.Enabled = false;
            selectAll.Checked = false;
            remove.Enabled = false;
            recovery.Enabled = false;
            restore.Enabled = false;
            folder = null;
            try
            {
                folder = SyncEngine.ResolveNvdaConfigDirectory(locations[location.SelectedIndex], "NVDA folder", true);
                recovery.Enabled = Directory.Exists(SynthCleanupService.RecoveryRoot(folder));
                restore.Enabled = recovery.Enabled;
                var items = SynthCleanupService.Scan(folder);
                foreach (var item in items.OrderByDescending(i => i.IsFolder).ThenBy(i => i.Name))
                {
                    choices.Items.Add(item, false);
                }
                if (choices.Items.Count == 0)
                {
                    details.Text = "No unused synthesizer settings or recognised voice folders found.";
                    return;
                }
                selectAll.Enabled = true;
                choices.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                details.Text = "Unable to scan this location. " + ex.Message;
            }
        }

        private void ShowDetails()
        {
            var item = choices.SelectedItem as SynthCleanupItem;
            if (item == null)
            {
                return;
            }
            var description = item.IsFolder
                ? Path.Combine(folder, item.Name) + Environment.NewLine +
                    "Moves the entire folder, including custom voices, dictionaries and other files. Disk space is still used until you delete the recovery copy."
                : Path.Combine(folder, "nvda.ini") + " [speech] [[" + item.Name + "]]" + Environment.NewLine +
                    "Removes this section and its nested voice settings. Voice files stay in place unless separately checked.";
            details.Text = "No matching driver found for " + item.Driver + ". Check that you no longer use it." + Environment.NewLine +
                description + Environment.NewLine + "Recovery folder: " + SynthCleanupService.RecoveryRoot(folder);
        }

        private void OpenRecovery()
        {
            try
            {
                Process.Start(new ProcessStartInfo(SynthCleanupService.RecoveryRoot(folder)) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void MoveChecked()
        {
            var selected = choices.CheckedItems.Cast<SynthCleanupItem>().ToList();
            if (selected.Count == 0)
            {
                return;
            }
            using (var confirmation = new SynthCleanupDialog(selected))
            {
                if (confirmation.ShowDialog(this) != DialogResult.Yes)
                {
                    FocusResults();
                    return;
                }
            }
            try
            {
                CheckSync();
                var editIni = selected.Any(item => !item.IsFolder);
                var closed = editIni ? LiveNvdaGuard.PrepareForWrites(this, new[] { Path.Combine(folder, "nvda.ini") }, "nvda.ini", log) : new List<string>();
                if (closed == null)
                {
                    FocusResults();
                    return;
                }
                string path;
                try
                {
                    CheckSync();
                    path = SynthCleanupService.Apply(folder, selected);
                }
                finally
                {
                    LiveNvdaGuard.Relaunch(closed, log);
                }
                log("Synthesizer cleanup for " + folder + ". Recovery: " + path);
                RefreshChoices();
                using (var complete = new SynthCleanupDialog(path))
                {
                    complete.ShowDialog(this);
                }
            }
            catch (Exception ex)
            {
                log("Synthesizer cleanup failed: " + ex.Message);
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            FocusResults();
        }

        private void CheckSync()
        {
            if (syncBusy())
            {
                throw new InvalidOperationException("Please wait for synchronization to finish and try again.");
            }
        }
    }

    internal sealed class SynthCleanupDialog : Form
    {
        public SynthCleanupDialog(IEnumerable<SynthCleanupItem> selected)
            : this(true, () => string.Join(Environment.NewLine, selected))
        {
        }

        public SynthCleanupDialog(string recoveryPath)
            : this(false, () => recoveryPath)
        {
        }

        private SynthCleanupDialog(bool confirm, Func<string> reviewText)
        {
            Text = confirm ? "Move the selected items to recovery?" : "Cleanup complete";
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            MinimumSize = new Size(420, 175);
            Size = new Size(560, confirm ? 300 : 185);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10), ColumnCount = 2, RowCount = 3 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);

            var dismiss = new Button
            {
                Text = confirm ? "&No" : "OK", DialogResult = confirm ? DialogResult.No : DialogResult.OK,
                AutoSize = true, TabIndex = 0
            };
            var hint = new Label
            {
                Text = confirm ? "Press Tab to review the selected items." : "Press Tab to read or copy the recovery folder path.",
                AutoSize = true, TabIndex = 3
            };
            var review = new TextBox
            {
                AccessibleName = confirm ? "Selected items" : "Recovery folder", ReadOnly = true, Multiline = true, TabIndex = 1,
                Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, WordWrap = false
            };
            // Keep detailed text out of the initial dialog announcement.
            review.Enter += delegate
            {
                if (review.TextLength == 0)
                {
                    review.Text = reviewText();
                    review.Select(0, 0);
                }
            };
            layout.Controls.Add(hint, 0, 0);
            layout.SetColumnSpan(hint, 2);
            layout.Controls.Add(review, 0, 1);
            layout.SetColumnSpan(review, 2);
            if (confirm)
            {
                var yes = new Button { Text = "&Yes", DialogResult = DialogResult.Yes, AutoSize = true, TabIndex = 2, Anchor = AnchorStyles.Right };
                layout.Controls.Add(yes, 0, 2);
            }
            layout.Controls.Add(dismiss, 1, 2);
            AcceptButton = CancelButton = dismiss;
            ActiveControl = dismiss;
        }
    }
}
