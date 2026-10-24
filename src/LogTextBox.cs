using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace NvdaAddonSync
{
    internal sealed class LogTextBox : TextBox
    {
        private const int EmGetFirstVisibleLine = 0x00CE;
        private const int EmLineScroll = 0x00B6;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        public void AppendLogLine(string message)
        {
            var selectionStart = SelectionStart;
            var selectionLength = SelectionLength;
            var firstLine = IsHandleCreated
                ? SendMessage(Handle, EmGetFirstVisibleLine, IntPtr.Zero, IntPtr.Zero).ToInt32()
                : 0;
            var lastVisibleCharacter = GetCharIndexFromPosition(new Point(Math.Max(0, ClientSize.Width - 1), Math.Max(0, ClientSize.Height - 1)));
            var followTail = !Focused && selectionStart == TextLength && selectionLength == 0
                && GetLineFromCharIndex(lastVisibleCharacter) >= GetLineFromCharIndex(TextLength);

            AppendText(message + Environment.NewLine);
            if (followTail)
            {
                return;
            }

            // Native AppendText moves both the caret and viewport, even in read-only edits.
            Select(selectionStart, selectionLength);
            var currentFirstLine = SendMessage(Handle, EmGetFirstVisibleLine, IntPtr.Zero, IntPtr.Zero).ToInt32();
            SendMessage(Handle, EmLineScroll, IntPtr.Zero, new IntPtr(firstLine - currentFirstLine));
        }
    }
}
