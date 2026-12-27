using System.Windows.Forms;

namespace NvdaAddonSync
{
    internal static class ReviewSelection
    {
        public static void FocusOnSelectAll(CheckedListBox list, Control target)
        {
            list.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyData == (Keys.Control | Keys.A))
                {
                    e.SuppressKeyPress = true;
                    target.Focus();
                }
            };
        }

        public static CheckBox CreateSelectAll(CheckedListBox list, string label)
        {
            var all = new CheckBox { AutoSize = true, Text = label, Enabled = false };
            FocusOnSelectAll(list, all);
            var updating = false;
            all.Click += delegate
            {
                var check = all.Checked;
                updating = true;
                list.BeginUpdate();
                try
                {
                    for (var index = 0; index < list.Items.Count; index++)
                    {
                        list.SetItemChecked(index, check);
                    }
                }
                finally
                {
                    list.EndUpdate();
                    updating = false;
                    all.Checked = list.Items.Count > 0 && list.CheckedItems.Count == list.Items.Count;
                }
            };
            list.ItemCheck += delegate(object sender, ItemCheckEventArgs e)
            {
                // CheckedItems still reflects the old state during ItemCheck.
                if (!updating && e.NewValue != e.CurrentValue)
                {
                    all.Checked = e.NewValue == CheckState.Checked && list.CheckedItems.Count + 1 == list.Items.Count;
                }
            };
            return all;
        }
    }
}
