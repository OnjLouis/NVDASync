using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace NvdaAddonSync
{
    internal sealed class SynthCleanupItem
    {
        public string Name;
        public string Driver;
        public bool IsFolder;
        public long Bytes;
        public int FileCount;
        public string Snapshot;
        public int Start;
        public int Length;
        public bool ShowSettingsLabel;

        public override string ToString()
        {
            return IsFolder
                ? string.Format("{0}, voice folder, {1}, {2:N0} {3}", Name, DisplaySize.Format(Bytes), FileCount, FileCount == 1 ? "file" : "files")
                : ShowSettingsLabel ? Name + ", settings" : Name;
        }
    }

    internal static partial class SynthCleanupService
    {
        private static readonly Dictionary<string, string> Stores = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "dengjen", "dengjen_neural_voices" },
            { "orpheusReborn", "orpheusReborn" }
        };
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex Header = new Regex(@"^(\[+)\s*([^\[\]]+?)\s*(\]+)\s*(?:#.*)?$");
        private static readonly Regex DriverName = new Regex(@"^\s*name\s*(?::\s*str\s*)?=\s*['""]([\w.-]+)['""]");
        private static readonly Regex Identifier = new Regex(@"^[\w.-]+$");

        public static bool IsVoiceStore(string name)
        {
            return Stores.ContainsKey(name);
        }

        public static string RecoveryRoot(string folder)
        {
            var parent = Path.GetDirectoryName(folder);
            if (string.IsNullOrEmpty(parent))
            {
                throw new InvalidOperationException("Choose an NVDA configuration folder below the drive root.");
            }
            if (string.Equals(Path.GetFileName(folder), "userConfig", StringComparison.OrdinalIgnoreCase))
            {
                parent = Path.Combine(parent, "Backups");
            }
            return Path.Combine(parent, "NVDA Sync Recovery", Path.GetFileName(folder));
        }

        private static void CheckPath(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Cleanup cannot follow a link or junction: " + path);
            }
        }

        private static bool HasDirectory(string path)
        {
            try
            {
                CheckPath(path);
                if (!Directory.Exists(path))
                {
                    throw new IOException("Expected a directory: " + path);
                }
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static void InspectDrivers(string parent, HashSet<string> keep)
        {
            var drivers = Path.Combine(parent, "synthDrivers");
            if (!HasDirectory(drivers))
            {
                return;
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(drivers))
            {
                CheckPath(entry);
                var directory = Directory.Exists(entry);
                keep.Add(directory ? Path.GetFileName(entry) : Path.GetFileNameWithoutExtension(entry).Split('.')[0]);
                var module = directory ? Path.Combine(entry, "__init__.py") : entry;
                if (!module.EndsWith(".py", StringComparison.OrdinalIgnoreCase) || !File.Exists(module))
                {
                    continue;
                }
                CheckPath(module);
                foreach (var line in File.ReadLines(module))
                {
                    var match = DriverName.Match(line);
                    if (match.Success)
                    {
                        keep.Add(match.Groups[1].Value);
                    }
                }
            }
        }

        // Record exact character spans, including nested voice settings, without reformatting the INI.
        private static int InspectIni(string text, HashSet<string> keep, List<SynthCleanupItem> items)
        {
            var speech = false;
            var insertAt = -1;
            var depth = 0;
            SynthCleanupItem current = null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match line in Regex.Matches(text, @"[^\r\n]+(?:\r\n?|\n|$)"))
            {
                var value = line.Value.TrimStart('\uFEFF').Trim();
                if (value.Length == 0 || value.StartsWith("#") || value.StartsWith(";"))
                {
                    continue;
                }
                // ConfigObj also quotes single-line JSON with triple quotes.
                var separator = value.IndexOf('=');
                if (separator >= 0)
                {
                    var data = value.Substring(separator + 1).TrimStart();
                    if (data.StartsWith("\"\"\"", StringComparison.Ordinal) || data.StartsWith("'''", StringComparison.Ordinal))
                    {
                        var end = data.IndexOf(data.Substring(0, 3), 3, StringComparison.Ordinal);
                        if (end < 0 || end + 3 != data.Length)
                        {
                            throw new InvalidOperationException("Cannot safely parse multiline INI values.");
                        }
                    }
                }
                if (value.StartsWith("["))
                {
                    var match = Header.Match(value);
                    var level = match.Groups[1].Length;
                    if (!match.Success || level != match.Groups[3].Length || level > depth + 1)
                    {
                        throw new InvalidOperationException("Cannot safely read an INI section heading.");
                    }
                    depth = level;
                    var name = match.Groups[2].Value.Trim('\'', '"');
                    if (depth <= 2)
                    {
                        current = null;
                    }
                    if (depth == 1)
                    {
                        if (speech) insertAt = line.Index;
                        speech = name.Equals("speech", StringComparison.OrdinalIgnoreCase);
                        if (speech && insertAt >= 0)
                            throw new InvalidOperationException("Repeated speech section.");
                    }
                    else if (speech && depth == 2 && items != null)
                    {
                        if (!names.Add(name))
                        {
                            throw new InvalidOperationException("Repeated speech section: " + name);
                        }
                        if (Identifier.IsMatch(name))
                        {
                            current = new SynthCleanupItem { Name = name, Driver = name, Start = line.Index };
                            items.Add(current);
                        }
                    }
                }
                else if (speech && depth == 1)
                {
                    var pair = value.Split(new[] { '=' }, 2);
                    if (pair.Length == 2 && pair[0].Trim().Trim('\'', '"').Equals("synth", StringComparison.OrdinalIgnoreCase))
                    {
                        keep.Add(pair[1].Split('#')[0].Trim().Trim('\'', '"'));
                    }
                }
                if (current != null)
                {
                    current.Length = line.Index + line.Length - current.Start;
                }
            }
            if (items != null)
            {
                foreach (var item in items)
                {
                    item.Snapshot = text.Substring(item.Start, item.Length);
                }
            }
            return speech ? text.Length : insertAt;
        }

        private static void InspectStore(DirectoryInfo directory, SynthCleanupItem item, StringBuilder snapshot)
        {
            foreach (var entry in directory.GetFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                CheckPath(entry.FullName);
                snapshot.AppendLine(entry.FullName).AppendLine(entry.LastWriteTimeUtc.Ticks.ToString());
                var file = entry as FileInfo;
                if (file == null)
                {
                    InspectStore((DirectoryInfo)entry, item, snapshot);
                    continue;
                }
                snapshot.AppendLine(file.Length.ToString());
                item.Bytes += file.Length;
                item.FileCount++;
            }
        }

        public static List<SynthCleanupItem> Scan(string folder)
        {
            string text;
            return Scan(folder, out text);
        }

        private static List<SynthCleanupItem> Scan(string folder, out string text)
        {
            for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            {
                CheckPath(dir.FullName);
            }
            var ini = Path.Combine(folder, "nvda.ini");
            var addons = Path.Combine(folder, "addons");
            CheckPath(ini);
            CheckPath(addons);
            var status = NvdaAddonTransactionGuard.Inspect(folder);
            if (status.IsPending)
            {
                throw new InvalidOperationException("Finish pending add-on work first. " + status.Reason);
            }
            var keep = new HashSet<string>(new[] {
                "auto", "__many__", "espeak", "oneCore", "silence", "sapi4", "sapi5", "sapi4_32", "sapi5_32"
            }, StringComparer.OrdinalIgnoreCase);
            InspectDrivers(folder, keep);
            foreach (var addon in Directory.EnumerateDirectories(addons))
            {
                CheckPath(addon);
                keep.Add(Path.GetFileName(addon));
                var manifest = Path.Combine(addon, "manifest.ini");
                if (File.Exists(manifest))
                {
                    CheckPath(manifest);
                    foreach (var line in File.ReadLines(manifest))
                    {
                        if (line.TrimStart().StartsWith("["))
                        {
                            break;
                        }
                        var pair = line.Split(new[] { '=' }, 2);
                        if (pair.Length == 2 && pair[0].Trim().Equals("name", StringComparison.OrdinalIgnoreCase))
                        {
                            keep.Add(pair[1].Split('#')[0].Trim().Trim('\'', '"'));
                            break;
                        }
                    }
                }
                InspectDrivers(addon, keep);
            }
            var profiles = Path.Combine(folder, "profiles");
            if (HasDirectory(profiles))
            {
                foreach (var profile in Directory.EnumerateFiles(profiles, "*.ini"))
                {
                    CheckPath(profile);
                    InspectIni(Utf8.GetString(File.ReadAllBytes(profile)), keep, null);
                }
            }
            var items = new List<SynthCleanupItem>();
            text = Utf8.GetString(File.ReadAllBytes(ini));
            InspectIni(text, keep, items);
            foreach (var store in Stores)
            {
                if (keep.Contains(store.Key) || keep.Contains(store.Value))
                {
                    keep.Add(store.Value);
                    continue;
                }
                var path = Path.Combine(folder, store.Key);
                if (!HasDirectory(path) || !HasDirectory(Path.Combine(path, "voices")))
                {
                    continue;
                }
                var item = new SynthCleanupItem { Name = store.Key, Driver = store.Value, IsFolder = true };
                var snapshot = new StringBuilder();
                InspectStore(new DirectoryInfo(path), item, snapshot);
                item.Snapshot = snapshot.ToString();
                items.Add(item);
            }
            items.RemoveAll(item => keep.Contains(item.Driver));
            return items;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateDirectory(string path, IntPtr securityAttributes);

        private static string CreateRecoveryDirectory(string root)
        {
            const int errorAlreadyExists = 183;
            const int errorFileExists = 80;
            Directory.CreateDirectory(root);
            var date = DateTime.Today.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
            for (var number = 1; ; number++)
            {
                var path = Path.Combine(root, number == 1 ? date : date + " (" + number + ")");
                // Reserve a new folder atomically. Directory.CreateDirectory would reuse an existing backup.
                if (CreateDirectory(path, IntPtr.Zero))
                {
                    return path;
                }
                var error = Marshal.GetLastWin32Error();
                if (error != errorAlreadyExists && error != errorFileExists)
                {
                    throw new IOException("Cannot create recovery folder " + path + ". " + new Win32Exception(error).Message);
                }
            }
        }

        public static string Apply(string folder, List<SynthCleanupItem> selected)
        {
            string text;
            var available = Scan(folder, out text);
            var changes = available.Where(item => selected.Any(old => old.IsFolder == item.IsFolder &&
                old.Name == item.Name && old.Snapshot == item.Snapshot)).ToList();
            if (changes.Count == 0 || changes.Count != selected.Count)
            {
                throw new InvalidOperationException("The selection has changed. Refresh and review it again.");
            }
            var recovery = RecoveryRoot(folder);
            for (var dir = new DirectoryInfo(recovery); dir != null; dir = dir.Parent)
            {
                HasDirectory(dir.FullName);
            }
            recovery = CreateRecoveryDirectory(recovery);
            var ini = Path.Combine(folder, "nvda.ini");
            var temporary = Path.Combine(recovery, "replacement.tmp");
            var moved = new Stack<string>();
            try
            {
                var updated = text;
                foreach (var item in changes.Where(i => !i.IsFolder).OrderByDescending(i => i.Start))
                {
                    updated = updated.Remove(item.Start, item.Snapshot.Length);
                }
                if (updated != text)
                {
                    File.WriteAllText(temporary, updated, Utf8);
                    WriteRecoveryList(recovery, text, changes);
                }
                foreach (var item in changes.Where(i => i.IsFolder))
                {
                    Directory.Move(Path.Combine(folder, item.Name), Path.Combine(recovery, item.Name));
                    moved.Push(item.Name);
                }
                if (updated != text)
                {
                    if (Utf8.GetString(File.ReadAllBytes(ini)) != text)
                    {
                        throw new IOException("NVDA settings changed during cleanup.");
                    }
                    File.Replace(temporary, ini, Path.Combine(recovery, "nvda.ini"));
                }
                return recovery;
            }
            catch (Exception ex)
            {
                var errors = new List<string> { ex.Message };
                foreach (var name in moved)
                {
                    try { Directory.Move(Path.Combine(recovery, name), Path.Combine(folder, name)); }
                    catch (IOException error) { errors.Add(error.Message); }
                    catch (UnauthorizedAccessException error) { errors.Add(error.Message); }
                }
                try
                {
                    File.Delete(temporary);
                    if (!File.Exists(Path.Combine(recovery, "nvda.ini")))
                        File.Delete(Path.Combine(recovery, RecoveryList));
                    if (errors.Count == 1 && !Directory.EnumerateFileSystemEntries(recovery).Any())
                    {
                        Directory.Delete(recovery);
                    }
                }
                catch (IOException error) { errors.Add(error.Message); }
                catch (UnauthorizedAccessException error) { errors.Add(error.Message); }
                if (errors.Count == 1 && !Directory.Exists(recovery))
                {
                    throw;
                }
                throw new IOException(string.Join(Environment.NewLine, errors) + Environment.NewLine + "Check recovery: " + recovery, ex);
            }
        }
    }
}
