using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace NvdaAddonSync
{
    internal static partial class SynthCleanupService
    {
        internal const string RecoveryList = "removed-settings.txt";

        private static string Digest(string text)
        {
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Utf8.GetBytes(text)));
        }

        private static void WriteRecoveryList(string recovery, string original, List<SynthCleanupItem> changes)
        {
            // The full INI also contains unrelated settings. Record only the removed sections.
            var lines = new List<string> { Digest(original) };
            lines.AddRange(changes.Where(item => !item.IsFolder).Select(item => item.Name));
            File.WriteAllLines(Path.Combine(recovery, RecoveryList), lines, Utf8);
        }

        public static List<string> RecoveryDates(string folder)
        {
            var root = RecoveryRoot(folder);
            for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
                HasDirectory(dir.FullName);
            if (!HasDirectory(root)) return new List<string>();
            return new DirectoryInfo(root).GetDirectories()
                .Where(dir => (dir.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(dir => dir.CreationTimeUtc).Select(dir => dir.FullName).ToList();
        }

        public static List<SynthCleanupItem> RecoveryItems(string folder, string recovery)
        {
            if (!RecoveryDates(folder).Contains(recovery, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a recovery folder for this NVDA location.");
            var items = new List<SynthCleanupItem>();
            var list = Path.Combine(recovery, RecoveryList);
            if (File.Exists(list))
            {
                var ini = Path.Combine(recovery, "nvda.ini");
                CheckPath(list);
                CheckPath(ini);
                var original = Utf8.GetString(File.ReadAllBytes(ini));
                var names = File.ReadAllLines(list, Utf8);
                if (names.Length < 2 || names[0] != Digest(original))
                    throw new IOException("The saved settings do not match the recovery record.");
                var sections = new List<SynthCleanupItem>();
                InspectIni(original, new HashSet<string>(), sections);
                items.AddRange(sections.Where(item => names.Skip(1).Contains(item.Name)));
                foreach (var item in items) item.ShowSettingsLabel = true;
                if (items.Count != names.Length - 1)
                    throw new IOException("The recovery record contains missing or repeated settings.");
            }
            foreach (var store in Stores)
            {
                var path = Path.Combine(recovery, store.Key);
                if (!HasDirectory(path) || !HasDirectory(Path.Combine(path, "voices"))) continue;
                var item = new SynthCleanupItem { Name = store.Key, Driver = store.Value, IsFolder = true };
                var snapshot = new StringBuilder();
                InspectStore(new DirectoryInfo(path), item, snapshot);
                item.Snapshot = snapshot.ToString();
                items.Add(item);
            }
            return items;
        }

        private static void CopyStore(DirectoryInfo source, string destination)
        {
            CheckPath(source.FullName);
            Directory.CreateDirectory(destination);
            foreach (var entry in source.GetFileSystemInfos())
            {
                CheckPath(entry.FullName);
                var target = Path.Combine(destination, entry.Name);
                if (entry is DirectoryInfo)
                    CopyStore((DirectoryInfo)entry, target);
                else
                    File.Copy(entry.FullName, target, false);
            }
        }

        private static string InsertSettings(string text, List<SynthCleanupItem> settings, List<string> report)
        {
            var existing = new List<SynthCleanupItem>();
            var position = InspectIni(text, new HashSet<string>(), existing);
            var lines = new StringBuilder();
            var newline = text.Contains("\r\n") ? "\r\n" : "\n";
            foreach (var item in settings)
            {
                if (existing.Any(i => i.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    report.Add(item.Name + ": settings already exist. Skipped.");
                    continue;
                }
                lines.Append(item.Snapshot);
                if (!item.Snapshot.EndsWith("\n") && !item.Snapshot.EndsWith("\r"))
                    lines.Append(newline);
                report.Add(item.Name + ": settings restored.");
            }
            if (lines.Length == 0) return text;
            if (position < 0)
            {
                position = text.Length;
                lines.Insert(0, "[speech]" + newline);
            }
            if (position > 0 && text[position - 1] != '\n' && text[position - 1] != '\r' && text[position - 1] != '\uFEFF')
                lines.Insert(0, newline);
            return text.Insert(position, lines.ToString());
        }

        public static string Restore(string folder, string recovery, List<SynthCleanupItem> selected)
        {
            var available = RecoveryItems(folder, recovery);
            var changes = available.Where(item => selected.Any(old => old.IsFolder == item.IsFolder &&
                old.Name == item.Name && old.Snapshot == item.Snapshot)).ToList();
            if (changes.Count == 0 || changes.Count != selected.Count)
                throw new InvalidOperationException("The recovery selection changed. Review it again.");
            var status = NvdaAddonTransactionGuard.Inspect(folder);
            if (status.IsPending) throw new InvalidOperationException("Finish pending add-on work first. " + status.Reason);
            var report = new List<string>();
            var ini = Path.Combine(folder, "nvda.ini");
            CheckPath(ini);
            var text = Utf8.GetString(File.ReadAllBytes(ini));
            var settings = changes.Where(i => !i.IsFolder).ToList();
            var updated = settings.Count == 0 ? text : InsertSettings(text, settings, report);
            var stores = new List<string>();
            foreach (var item in changes.Where(i => i.IsFolder))
            {
                var target = Path.Combine(folder, item.Name);
                if (Directory.Exists(target) || File.Exists(target))
                    report.Add(item.Name + ": destination already exists. Skipped.");
                else
                    stores.Add(item.Name);
            }
            if (stores.Count == 0 && text == updated) return string.Join(Environment.NewLine, report);

            // Stage on the same volume, outside the watched configuration, and commit the INI last.
            var stage = Path.Combine(recovery, "restore-" + Guid.NewGuid().ToString("N"));
            if (!CreateDirectory(stage, IntPtr.Zero)) throw new IOException("Could not reserve " + stage);
            var moved = new Stack<string>();
            try
            {
                foreach (var name in stores)
                    CopyStore(new DirectoryInfo(Path.Combine(recovery, name)), Path.Combine(stage, name));
                var temporary = Path.Combine(stage, "nvda.ini");
                if (text != updated) File.WriteAllText(temporary, updated, Utf8);
                foreach (var name in stores)
                {
                    Directory.Move(Path.Combine(stage, name), Path.Combine(folder, name));
                    moved.Push(name);
                    report.Add(name + ": voice folder restored.");
                }
                if (text != updated)
                {
                    if (Utf8.GetString(File.ReadAllBytes(ini)) != text)
                        throw new IOException("NVDA settings changed during restoration.");
                    File.Replace(temporary, ini, Path.Combine(stage, "before-restore.ini"));
                    report.Add("Previous settings saved in " + stage);
                }
            }
            catch (Exception ex)
            {
                foreach (var name in moved)
                    Directory.Move(Path.Combine(folder, name), Path.Combine(stage, name));
                throw new IOException(ex.Message + " Original recovery items are still in " + recovery, ex);
            }
            if (text == updated)
            {
                try { Directory.Delete(stage); }
                catch (IOException) { report.Add("Empty temporary folder retained: " + stage); }
                catch (UnauthorizedAccessException) { report.Add("Empty temporary folder retained: " + stage); }
            }
            return string.Join(Environment.NewLine, report);
        }
    }
}
