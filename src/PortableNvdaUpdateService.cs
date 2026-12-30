using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace NvdaAddonSync
{
    internal sealed class PortableNvdaUpdateResult
    {
        public int TargetsUpdated { get; set; }
        public int BackupsCreated { get; set; }
        public int FilesAdded { get; set; }
        public int FilesReplaced { get; set; }
        public int FilesSkipped { get; set; }
        public int FilesDeleted { get; set; }
        public int DirectoriesDeleted { get; set; }
        public int PathsExcluded { get; set; }
        public int UnavailableTargets { get; set; }
        public int Errors { get; set; }
    }

    internal static class PortableNvdaUpdateService
    {
        private static readonly HashSet<string> ProtectedRootFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "userConfig",
            "Settings",
            "Logs",
            "Backup",
            "Backups"
        };

        public static event Action<string> Message;

        public static string DetectInstalledNvdaProgramFolder()
        {
            var candidates = new List<string>();
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrWhiteSpace(programFiles)) candidates.Add(Path.Combine(programFiles, "NVDA"));
            if (!string.IsNullOrWhiteSpace(programFilesX86)) candidates.Add(Path.Combine(programFilesX86, "NVDA"));

            foreach (var candidate in candidates)
            {
                if (LooksLikeNvdaProgramFolder(candidate))
                {
                    return candidate;
                }
            }
            throw new DirectoryNotFoundException("Could not find an installed NVDA program folder under Program Files.");
        }

        public static PortableNvdaUpdateResult UpdateInstalledToTarget(string secondaryFolder, CancellationToken cancellationToken)
        {
            return UpdateTarget(DetectInstalledNvdaProgramFolder(), secondaryFolder, true, cancellationToken);
        }

        public static PortableNvdaUpdateResult UpdateTarget(string sourceProgramFolder, string secondaryFolder, CancellationToken cancellationToken)
        {
            return UpdateTarget(sourceProgramFolder, secondaryFolder, true, cancellationToken);
        }

        public static PortableNvdaUpdateResult UpdateTarget(string sourceProgramFolder, string secondaryFolder, bool createBackup, CancellationToken cancellationToken)
        {
            var result = new PortableNvdaUpdateResult();
            try
            {
                sourceProgramFolder = NormalizeProgramSource(sourceProgramFolder);
                var targetRoot = ResolvePortableRoot(secondaryFolder, false);
                if (!IsTargetAvailable(targetRoot))
                {
                    result.UnavailableTargets++;
                    Log("Skipped unavailable portable NVDA target " + targetRoot);
                    return result;
                }
                Directory.CreateDirectory(targetRoot);
                if (!LooksLikePortableNvdaRoot(targetRoot))
                {
                    throw new InvalidOperationException("Portable NVDA target must contain nvda.exe and userConfig: " + targetRoot);
                }
                if (IsProgramFilesPath(targetRoot))
                {
                    throw new InvalidOperationException("Program-file sync only updates portable copies, not installed NVDA under Program Files.");
                }
                if (IsSameOrChild(sourceProgramFolder, targetRoot) || IsSameOrChild(targetRoot, sourceProgramFolder))
                {
                    throw new InvalidOperationException("NVDA program source and portable target cannot contain each other.");
                }
                if (IsNvdaRunningFrom(targetRoot))
                {
                    throw new InvalidOperationException("Close the portable NVDA copy before updating its program files: " + targetRoot);
                }

                var plan = new ProgramUpdatePlan();
                ScanFolder(new DirectoryInfo(sourceProgramFolder), new DirectoryInfo(targetRoot),
                    string.Empty, plan, result, cancellationToken);
                if (plan.Copy.Count == 0 && plan.Delete.Count == 0)
                {
                    Log("No portable NVDA program changes found in the files checked in " + targetRoot);
                    return result;
                }

                Log("Updating portable NVDA program files in " + targetRoot);
                if (createBackup)
                {
                    var backupPath = CreateProgramBackup(targetRoot, plan, cancellationToken);
                    result.BackupsCreated++;
                    Log("Created program-file backup " + backupPath);
                }
                else
                {
                    Log("Program-file backup skipped by setting.");
                }

                CopyProgramFiles(sourceProgramFolder, targetRoot, plan, result, cancellationToken);
                DeleteStaleProgramFiles(targetRoot, plan, result, cancellationToken);
                DeleteEmptyProgramDirectories(targetRoot, plan, result, cancellationToken);
                result.TargetsUpdated++;
            }
            catch (DirectoryNotFoundException ex)
            {
                result.UnavailableTargets++;
                Log("Skipped unavailable portable NVDA target: " + ex.Message);
            }
            catch (OperationCanceledException)
            {
                Log("Portable NVDA program update cancelled.");
                throw;
            }
            catch (Exception ex)
            {
                result.Errors++;
                Log("Portable NVDA program update failed: " + ex.Message);
            }
            return result;
        }

        public static string ResolvePortableRoot(string path, bool mustExist)
        {
            var normalized = SyncEngine.NormalizeDirectory(path, "Portable NVDA target");
            if (LooksLikePortableNvdaRoot(normalized))
            {
                return normalized;
            }

            var config = SyncEngine.ResolveNvdaConfigDirectory(normalized, "Portable NVDA target", mustExist);
            if (string.Equals(Path.GetFileName(config), "userConfig", StringComparison.OrdinalIgnoreCase))
            {
                var parent = Path.GetDirectoryName(config);
                if (!string.IsNullOrWhiteSpace(parent) && (LooksLikePortableNvdaRoot(parent) || !mustExist))
                {
                    return parent;
                }
            }

            if (mustExist)
            {
                throw new DirectoryNotFoundException("Could not resolve a portable NVDA root from: " + path);
            }
            return normalized;
        }

        private static string NormalizeProgramSource(string sourceProgramFolder)
        {
            sourceProgramFolder = SyncEngine.NormalizeDirectory(sourceProgramFolder, "Installed NVDA program folder");
            if (!LooksLikeNvdaProgramFolder(sourceProgramFolder))
            {
                throw new DirectoryNotFoundException("Installed NVDA program folder does not contain nvda.exe: " + sourceProgramFolder);
            }
            return sourceProgramFolder;
        }

        private static bool LooksLikeNvdaProgramFolder(string folder)
        {
            return !string.IsNullOrWhiteSpace(folder) && File.Exists(Path.Combine(folder, "nvda.exe"));
        }

        private static bool LooksLikePortableNvdaRoot(string folder)
        {
            return LooksLikeNvdaProgramFolder(folder) && Directory.Exists(Path.Combine(folder, "userConfig"));
        }


        private sealed class ProgramUpdatePlan
        {
            public readonly List<string> Backup = new List<string>();
            public readonly List<string> Copy = new List<string>();
            public readonly List<string> Delete = new List<string>();
            public readonly List<string> ObsoleteFolders = new List<string>();
        }

        private static bool IsSystemConfig(string relative)
        {
            return relative.Equals("systemConfig", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith(@"systemConfig\", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAddonCache(string relative)
        {
            return relative.StartsWith(@"systemConfig\addons\", StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(relative).Equals(".cache", StringComparison.OrdinalIgnoreCase);
        }

        private static Dictionary<string, FileSystemInfo> ReadFolder(DirectoryInfo folder)
        {
            var entries = new Dictionary<string, FileSystemInfo>(StringComparer.OrdinalIgnoreCase);
            if (folder != null)
            {
                foreach (var entry in folder.GetFileSystemInfos())
                {
                    entries.Add(entry.Name, entry);
                }
            }
            return entries;
        }

        // Only a successful listing of both sides can prove that a portable file is stale.
        // A null folder means the parent was listed and this child did not exist.
        private static void ScanFolder(DirectoryInfo source, DirectoryInfo target, string relative,
            ProgramUpdatePlan plan, PortableNvdaUpdateResult result, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Dictionary<string, FileSystemInfo> installed;
            Dictionary<string, FileSystemInfo> portable;
            try
            {
                installed = ReadFolder(source);
                portable = ReadFolder(target);
            }
            catch (UnauthorizedAccessException)
            {
                if (!IsSystemConfig(relative)) throw;
                result.PathsExcluded++;
                Log("Skipped restricted program folder on both sides: " + relative);
                return;
            }

            var names = new HashSet<string>(installed.Keys, StringComparer.OrdinalIgnoreCase);
            names.UnionWith(portable.Keys);
            foreach (var name in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (relative.Length == 0 && ProtectedRootFolders.Contains(name)) continue;
                var path = Path.Combine(relative, name);
                FileSystemInfo left, right;
                installed.TryGetValue(name, out left);
                portable.TryGetValue(name, out right);
                if (left is DirectoryInfo || right is DirectoryInfo)
                {
                    if (IsAddonCache(path) || IsDirectoryLink(left) || IsDirectoryLink(right))
                    {
                        result.PathsExcluded++;
                        Log("Skipped program cache or linked folder on both sides: " + path);
                        continue;
                    }
                    if (left is FileInfo || right is FileInfo)
                        throw new IOException("A program file and folder have the same name: " + path);
                    ScanFolder((DirectoryInfo)left, (DirectoryInfo)right, path, plan, result, cancellationToken);
                    continue;
                }

                if (right != null) plan.Backup.Add(path);
                if (left == null) plan.Delete.Add(path);
                else if (right == null || NeedsCopy(left.FullName, right.FullName)) plan.Copy.Add(path);
                else result.FilesSkipped++;
            }
            if (source == null) plan.ObsoleteFolders.Add(relative);
        }

        private static bool IsDirectoryLink(FileSystemInfo entry)
        {
            return entry is DirectoryInfo && (entry.Attributes & FileAttributes.ReparsePoint) != 0;
        }

        private static string CreateProgramBackup(string targetRoot, ProgramUpdatePlan plan, CancellationToken cancellationToken)
        {
            var parent = Path.GetDirectoryName(targetRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(parent))
            {
                parent = targetRoot;
            }
            var folderName = Path.GetFileName(targetRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(folderName))
            {
                folderName = "nvda";
            }
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backupPath = Path.Combine(parent, folderName + stamp + ".zip");
            var attempt = 1;
            while (File.Exists(backupPath))
            {
                backupPath = Path.Combine(parent, folderName + stamp + "-" + attempt + ".zip");
                attempt++;
            }

            using (var archive = ZipFile.Open(backupPath, ZipArchiveMode.Create))
            {
                var manifest = "NVDA Sync portable program-file backup" + Environment.NewLine +
                    "Target: " + targetRoot + Environment.NewLine +
                    "Created: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine +
                    "Excluded: userConfig, Settings, Logs, Backups, add-on caches, linked folders and restricted systemConfig folders" + Environment.NewLine;
                var manifestEntry = archive.CreateEntry("NVDASync-backup-manifest.txt", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
                {
                    writer.Write(manifest);
                }

                foreach (var relative in plan.Backup)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    archive.CreateEntryFromFile(Path.Combine(targetRoot, relative), relative, CompressionLevel.Optimal);
                }
            }
            return backupPath;
        }

        private static void CopyProgramFiles(string sourceRoot, string targetRoot, ProgramUpdatePlan plan, PortableNvdaUpdateResult result, CancellationToken cancellationToken)
        {
            foreach (var relative in plan.Copy)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = Path.Combine(sourceRoot, relative);
                var targetFile = Path.Combine(targetRoot, relative);
                var existed = File.Exists(targetFile);
                Directory.CreateDirectory(Path.GetDirectoryName(targetFile));
                var tempPath = targetFile + ".nvda-sync.tmp";
                File.Copy(file, tempPath, true);
                if (File.Exists(targetFile))
                {
                    File.SetAttributes(targetFile, FileAttributes.Normal);
                    File.Delete(targetFile);
                }
                File.Move(tempPath, targetFile);
                File.SetLastWriteTimeUtc(targetFile, File.GetLastWriteTimeUtc(file));
                if (existed)
                {
                    result.FilesReplaced++;
                    Log("Replaced program file " + relative);
                }
                else
                {
                    result.FilesAdded++;
                    Log("Added program file " + relative);
                }
            }
        }

        private static void DeleteStaleProgramFiles(string targetRoot, ProgramUpdatePlan plan, PortableNvdaUpdateResult result, CancellationToken cancellationToken)
        {
            foreach (var relative in plan.Delete)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var targetFile = Path.Combine(targetRoot, relative);
                try
                {
                    File.SetAttributes(targetFile, FileAttributes.Normal);
                    File.Delete(targetFile);
                    result.FilesDeleted++;
                    Log("Deleted stale program file " + relative);
                }
                catch (Exception ex)
                {
                    result.Errors++;
                    Log("Failed to delete stale program file " + relative + ": " + ex.Message);
                }
            }
        }

        private static void DeleteEmptyProgramDirectories(string targetRoot, ProgramUpdatePlan plan, PortableNvdaUpdateResult result, CancellationToken cancellationToken)
        {
            foreach (var relative in plan.ObsoleteFolders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = Path.Combine(targetRoot, relative);
                try
                {
                    if (Directory.GetFileSystemEntries(directory).Length == 0)
                    {
                        Directory.Delete(directory);
                        result.DirectoriesDeleted++;
                    }
                }
                catch (Exception ex)
                {
                    result.Errors++;
                    Log("Failed to delete stale program folder " + relative + ": " + ex.Message);
                }
            }
        }

        private static bool NeedsCopy(string sourceFile, string targetFile)
        {
            if (!File.Exists(targetFile))
            {
                return true;
            }
            var sourceInfo = new FileInfo(sourceFile);
            var targetInfo = new FileInfo(targetFile);
            if (sourceInfo.Length != targetInfo.Length)
            {
                return true;
            }
            return !HashEquals(sourceFile, targetFile);
        }

        private static bool HashEquals(string left, string right)
        {
            using (var sha = SHA256.Create())
            using (var leftStream = File.OpenRead(left))
            using (var rightStream = File.OpenRead(right))
            {
                var leftHash = sha.ComputeHash(leftStream);
                var rightHash = sha.ComputeHash(rightStream);
                if (leftHash.Length != rightHash.Length)
                {
                    return false;
                }
                for (var i = 0; i < leftHash.Length; i++)
                {
                    if (leftHash[i] != rightHash[i])
                    {
                        return false;
                    }
                }
                return true;
            }
        }


        private static bool IsTargetAvailable(string target)
        {
            var root = Path.GetPathRoot(target);
            if (!string.IsNullOrWhiteSpace(root) && !Directory.Exists(root))
            {
                return false;
            }
            return Directory.Exists(target);
        }

        private static bool IsProgramFilesPath(string path)
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return IsSameOrChild(programFiles, path) || IsSameOrChild(programFilesX86, path);
        }

        private static bool IsNvdaRunningFrom(string targetRoot)
        {
            foreach (var process in Process.GetProcessesByName("nvda"))
            {
                try
                {
                    var fileName = process.MainModule.FileName;
                    if (!string.IsNullOrWhiteSpace(fileName) && IsSameOrChild(targetRoot, fileName))
                    {
                        return true;
                    }
                }
                catch
                {
                }
            }
            return false;
        }

        private static bool IsSameOrChild(string parent, string possibleChild)
        {
            if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(possibleChild))
            {
                return false;
            }
            parent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            possibleChild = Path.GetFullPath(possibleChild).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return possibleChild.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
        }


        private static void Log(string message)
        {
            var handler = Message;
            if (handler != null)
            {
                handler(DateTime.Now.ToString("HH:mm:ss") + " " + message);
            }
        }
    }
}
