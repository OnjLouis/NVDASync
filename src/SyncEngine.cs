using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace NvdaAddonSync
{
    internal enum SyncComponentKind
    {
        Directory,
        File,
        OtherConfigFiles,
        OtherConfigFolders
    }

    internal sealed class SyncComponent
    {
        public string Id { get; private set; }
        public string Name { get; private set; }
        public string RelativePath { get; private set; }
        public SyncComponentKind Kind { get; private set; }

        private SyncComponent(string id, string name, string relativePath, SyncComponentKind kind)
        {
            Id = id;
            Name = name;
            RelativePath = relativePath;
            Kind = kind;
        }

        public static readonly SyncComponent Addons = new SyncComponent("addons", "Add-ons", "addons", SyncComponentKind.Directory);
        public static readonly SyncComponent InputGestures = new SyncComponent("inputGestures", "Input gestures", "gestures.ini", SyncComponentKind.File);
        public static readonly SyncComponent NvdaIni = new SyncComponent("nvdaIni", "NVDA.ini", "nvda.ini", SyncComponentKind.File);
        public static readonly SyncComponent SpeechDictionaries = new SyncComponent("speechDictionaries", "Speech dictionaries", "speechDicts", SyncComponentKind.Directory);
        public static readonly SyncComponent ConfigProfiles = new SyncComponent("configProfiles", "Configuration profiles", "profiles", SyncComponentKind.Directory);
        public static readonly SyncComponent OtherConfigFiles = new SyncComponent("otherConfigFiles", "Other root configuration files", "", SyncComponentKind.OtherConfigFiles);
        public static readonly SyncComponent OtherConfigFolders = new SyncComponent("otherConfigFolders", "Other root configuration folders", "", SyncComponentKind.OtherConfigFolders);

        public static List<SyncComponent> All
        {
            get
            {
                return new List<SyncComponent>
                {
                    Addons,
                    InputGestures,
                    NvdaIni,
                    SpeechDictionaries,
                    ConfigProfiles,
                    OtherConfigFiles,
                    OtherConfigFolders
                };
            }
        }

        public static List<SyncComponent> FromSettings(AppSettings settings)
        {
            var components = new List<SyncComponent>();
            if (settings.SyncAddons) components.Add(Addons);
            if (settings.SyncInputGestures) components.Add(InputGestures);
            if (settings.SyncNvdaIni) components.Add(NvdaIni);
            if (settings.SyncSpeechDictionaries) components.Add(SpeechDictionaries);
            if (settings.SyncConfigProfiles) components.Add(ConfigProfiles);
            if (settings.SyncOtherConfigFiles) components.Add(OtherConfigFiles);
            if (settings.SyncOtherConfigFolders) components.Add(OtherConfigFolders);
            if (components.Count == 0)
            {
                components.Add(Addons);
            }
            return components;
        }

        public static SyncComponent FromId(string id)
        {
            foreach (var component in All)
            {
                if (string.Equals(component.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return component;
                }
            }
            throw new InvalidOperationException("Unknown component: " + id);
        }

        public override string ToString()
        {
            return Name;
        }
    }

    internal sealed class SyncOptions
    {
        public bool DeleteStaleItems { get; set; }
        public bool ExcludePythonCache { get; set; }
        public bool ExcludeLogFiles { get; set; }
        public List<SyncComponent> Components { get; set; }
        public string AddonMode { get; set; }
        public CancellationToken CancellationToken { get; set; }
    }

    internal sealed class AutomaticSyncChange
    {
        public string FullPath { get; private set; }
        public bool IncludeDirectoryContents { get; private set; }

        public AutomaticSyncChange(string fullPath, bool includeDirectoryContents)
        {
            FullPath = fullPath ?? string.Empty;
            IncludeDirectoryContents = includeDirectoryContents;
        }
    }

    internal sealed class SyncResult
    {
        public List<AutomaticSyncChange> DeferredAddonChanges { get; private set; }

        public SyncResult()
        {
            DeferredAddonChanges = new List<AutomaticSyncChange>();
        }

        public int ComponentsSynced { get; set; }
        public int ComponentsDeferred { get; set; }
        public int FilesCopied { get; set; }
        public int FilesSkipped { get; set; }
        public int ItemsDeleted { get; set; }
        public int ItemsIgnored { get; set; }
        public int UnavailableTargets { get; set; }
        public int Errors { get; set; }
    }

    internal sealed class NvdaAddonTransactionStatus
    {
        public bool IsPending { get; private set; }
        public string Reason { get; private set; }

        private NvdaAddonTransactionStatus(bool isPending, string reason)
        {
            IsPending = isPending;
            Reason = reason ?? string.Empty;
        }

        public static NvdaAddonTransactionStatus Clear()
        {
            return new NvdaAddonTransactionStatus(false, string.Empty);
        }

        public static NvdaAddonTransactionStatus Pending(string reason)
        {
            return new NvdaAddonTransactionStatus(true, reason);
        }
    }

    internal static class NvdaAddonTransactionGuard
    {
        private const string PendingInstallSuffix = ".pendingInstall";
        private const string DeleteSuffix = ".delete";
        private const int MaximumStateFileBytes = 1024 * 1024;
        private const int MaximumReportedEvidenceItems = 20;
        private const int MaximumReportedStateValues = 10;
        private const int MaximumReportedStateValueCharacters = 160;

        public static NvdaAddonTransactionStatus Inspect(string configFolder)
        {
            if (string.IsNullOrWhiteSpace(configFolder))
            {
                return NvdaAddonTransactionStatus.Pending("the NVDA configuration folder is not available");
            }

            var evidence = new List<string>();
            var evidenceCount = 0;
            try
            {
                var addonsFolder = Path.Combine(configFolder, SyncComponent.Addons.RelativePath);
                if (Directory.Exists(addonsFolder))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(addonsFolder, "*", SearchOption.TopDirectoryOnly))
                    {
                        if (IsTransientAddonPath(entry))
                        {
                            var entryName = Path.GetFileName(entry);
                            AddEvidence(
                                evidence,
                                ref evidenceCount,
                                "staged path \"" + entry + "\" (add-on \"" + GetAddonName(entryName) + "\")");
                        }
                    }
                }

                var stateFile = Path.Combine(configFolder, "addonsState.json");
                if (!File.Exists(stateFile))
                {
                    return CreateStatus(configFolder, evidence, evidenceCount);
                }

                var stateInfo = new FileInfo(stateFile);
                if (stateInfo.Length > MaximumStateFileBytes)
                {
                    return NvdaAddonTransactionStatus.Pending(
                        "NVDA add-on transaction state could not be verified in " + configFolder
                        + ": \"" + stateFile + "\" exceeds the safety limit of " + DisplaySize.Format(MaximumStateFileBytes));
                }

                string json;
                using (var stream = new FileStream(stateFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    json = reader.ReadToEnd();
                }

                var values = new JavaScriptSerializer().DeserializeObject(json) as IDictionary<string, object>;
                if (values == null)
                {
                    return NvdaAddonTransactionStatus.Pending(
                        "NVDA add-on transaction state could not be verified in " + configFolder
                        + ": \"" + stateFile + "\" does not contain a JSON object");
                }
                foreach (var entry in values)
                {
                    if (IsPendingInstallOrRemoveKey(entry.Key) && HasValues(entry.Value))
                    {
                        AddEvidence(
                            evidence,
                            ref evidenceCount,
                            "\"" + stateFile + "\" key \"" + entry.Key + "\": " + DescribeStateValue(entry.Value));
                    }
                }
                return CreateStatus(configFolder, evidence, evidenceCount);
            }
            catch (Exception ex)
            {
                AddEvidence(
                    evidence,
                    ref evidenceCount,
                    "transaction state could not be fully read: " + ex.GetType().Name + ": " + LimitStateText(ex.Message));
                return CreateStatus(configFolder, evidence, evidenceCount);
            }
        }

        private static NvdaAddonTransactionStatus CreateStatus(string configFolder, List<string> evidence, int evidenceCount)
        {
            if (evidenceCount == 0)
            {
                return NvdaAddonTransactionStatus.Clear();
            }
            var reason = "NVDA add-on work is pending in " + configFolder + ": " + string.Join("; ", evidence.ToArray());
            if (evidenceCount > evidence.Count)
            {
                reason += "; plus " + (evidenceCount - evidence.Count) + " more item(s)";
            }
            return NvdaAddonTransactionStatus.Pending(reason);
        }

        private static void AddEvidence(List<string> evidence, ref int evidenceCount, string item)
        {
            evidenceCount++;
            if (evidence.Count < MaximumReportedEvidenceItems)
            {
                evidence.Add(item);
            }
        }

        private static string GetAddonName(string entryName)
        {
            foreach (var suffix in new[] { PendingInstallSuffix, DeleteSuffix })
            {
                if (entryName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return entryName.Substring(0, entryName.Length - suffix.Length);
                }
            }
            return entryName;
        }

        private static string DescribeStateValue(object value)
        {
            var values = new List<string>();
            CollectStateValues(value, values);
            if (values.Count == 0)
            {
                return "a non-empty value whose add-on name could not be read";
            }
            var result = string.Join(", ", values.ToArray());
            if (CountStateValues(value) > values.Count)
            {
                result += ", plus more";
            }
            return result;
        }

        private static void CollectStateValues(object value, List<string> values)
        {
            if (value == null || values.Count >= MaximumReportedStateValues)
            {
                return;
            }
            var text = value as string;
            if (text != null)
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    values.Add("\"" + LimitStateText(text) + "\"");
                }
                return;
            }
            var dictionary = value as IDictionary;
            if (dictionary != null)
            {
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (values.Count >= MaximumReportedStateValues)
                    {
                        break;
                    }
                    values.Add("\"" + LimitStateText(Convert.ToString(entry.Key)) + "\"");
                }
                return;
            }
            var enumerable = value as IEnumerable;
            if (enumerable != null)
            {
                foreach (var item in enumerable)
                {
                    CollectStateValues(item, values);
                    if (values.Count >= MaximumReportedStateValues)
                    {
                        break;
                    }
                }
                return;
            }
            values.Add("\"" + LimitStateText(Convert.ToString(value)) + "\"");
        }

        private static string LimitStateText(string value)
        {
            var text = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            return text.Length <= MaximumReportedStateValueCharacters
                ? text
                : text.Substring(0, MaximumReportedStateValueCharacters) + "...";
        }

        private static int CountStateValues(object value)
        {
            var collection = value as ICollection;
            return collection == null ? 1 : collection.Count;
        }

        public static bool IsTransientAddonPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }
            foreach (var segment in path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.EndsWith(PendingInstallSuffix, StringComparison.OrdinalIgnoreCase)
                    || segment.EndsWith(DeleteSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsPendingInstallOrRemoveKey(string key)
        {
            var normalized = new StringBuilder();
            foreach (var character in key ?? string.Empty)
            {
                if (char.IsLetterOrDigit(character))
                {
                    normalized.Append(char.ToLowerInvariant(character));
                }
            }
            var value = normalized.ToString();
            return value.StartsWith("pending", StringComparison.Ordinal)
                && (value.Contains("install") || value.Contains("remove"));
        }

        private static bool HasValues(object value)
        {
            if (value == null)
            {
                return false;
            }
            var text = value as string;
            if (text != null)
            {
                return !string.IsNullOrWhiteSpace(text);
            }
            var collection = value as ICollection;
            if (collection != null)
            {
                return collection.Count > 0;
            }
            var enumerable = value as IEnumerable;
            if (enumerable != null)
            {
                var enumerator = enumerable.GetEnumerator();
                try
                {
                    return enumerator.MoveNext();
                }
                finally
                {
                    var disposable = enumerator as IDisposable;
                    if (disposable != null)
                    {
                        disposable.Dispose();
                    }
                }
            }
            return false;
        }
    }

    internal sealed class SyncEngine
    {
        private static readonly HashSet<string> ReservedRootConfigFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "gestures.ini",
            "inputGestures.ini",
            "nvda.ini",
            "profileTriggers.ini",
            "addonsState.json",
            "addonsState.pickle",
            "addonsState.pickle.bak",
            "orpheusNativeWebUpdate.json",
            "orpheusClassicWebUpdate.json"
        };

        private static readonly HashSet<string> ReservedRootConfigDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "addons",
            "profiles",
            "speechDicts"
        };

        private static readonly HashSet<string> MachineLocalRootDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Backup",
            "Backups",
            "addonStore",
            "addonUpdates",
            "updates"
        };

        public event Action<string> Message;

        public SyncResult Sync(string primaryFolder, IEnumerable<string> secondaryFolders, SyncOptions options)
        {
            if (options == null)
            {
                options = new SyncOptions();
            }
            if (options.Components == null || options.Components.Count == 0)
            {
                options.Components = new List<SyncComponent> { SyncComponent.Addons };
            }
            options.AddonMode = AddonSyncMode.Normalize(options.AddonMode);

            var result = new SyncResult();
            primaryFolder = ResolveNvdaConfigDirectory(primaryFolder, "Primary folder", true);

            foreach (var secondary in secondaryFolders)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(secondary))
                {
                    continue;
                }
                try
                {
                    var target = ResolveNvdaConfigDirectory(secondary, "Secondary folder", false);
                    ValidateFolderPair(primaryFolder, target);
                    if (!IsTargetAvailable(target))
                    {
                        result.UnavailableTargets++;
                        Log("Skipped unavailable secondary folder " + target);
                        continue;
                    }
                    Directory.CreateDirectory(target);
                    Log("Syncing to " + target);
                    foreach (var component in options.Components)
                    {
                        options.CancellationToken.ThrowIfCancellationRequested();
                        SyncComponentToTarget(primaryFolder, target, component, result, options);
                    }
                }
                catch (DirectoryNotFoundException ex)
                {
                    result.UnavailableTargets++;
                    Log("Skipped unavailable secondary folder: " + ex.Message);
                }
                catch (OperationCanceledException)
                {
                    Log("Sync cancelled.");
                    break;
                }
                catch (Exception ex)
                {
                    result.Errors++;
                    Log("Error: " + ex.Message);
                }
            }

            return result;
        }

        public SyncResult SyncChanged(string primaryFolder, IEnumerable<string> secondaryFolders, SyncOptions options, IEnumerable<AutomaticSyncChange> changes)
        {
            if (options == null)
            {
                options = new SyncOptions();
            }
            if (options.Components == null)
            {
                options.Components = new List<SyncComponent>();
            }
            options.AddonMode = AddonSyncMode.Normalize(options.AddonMode);

            var result = new SyncResult();
            primaryFolder = ResolveNvdaConfigDirectory(primaryFolder, "Primary folder", true);
            var relevantChanges = NormalizeAutomaticChanges(primaryFolder, changes, options);
            if (relevantChanges.Count == 0)
            {
                return result;
            }

            foreach (var secondary in secondaryFolders)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(secondary))
                {
                    continue;
                }
                try
                {
                    var target = ResolveNvdaConfigDirectory(secondary, "Secondary folder", false);
                    ValidateFolderPair(primaryFolder, target);
                    if (!IsTargetAvailable(target))
                    {
                        result.UnavailableTargets++;
                        Log("Skipped unavailable secondary folder " + target);
                        continue;
                    }
                    Directory.CreateDirectory(target);
                    SyncChangedToTarget(primaryFolder, target, relevantChanges, result, options);
                }
                catch (DirectoryNotFoundException ex)
                {
                    result.UnavailableTargets++;
                    Log("Skipped unavailable secondary folder: " + ex.Message);
                }
                catch (OperationCanceledException)
                {
                    Log("Sync cancelled.");
                    break;
                }
                catch (Exception ex)
                {
                    result.Errors++;
                    Log("Error: " + ex.Message);
                }
            }
            return result;
        }

        public static bool IsAutomaticChangeRelevant(string primaryFolder, string changedPath, SyncOptions options)
        {
            if (options == null || options.Components == null || options.Components.Count == 0)
            {
                return false;
            }
            string normalizedPrimary;
            string normalizedPath;
            try
            {
                normalizedPrimary = Path.GetFullPath(primaryFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                normalizedPath = Path.GetFullPath(changedPath);
            }
            catch
            {
                return false;
            }
            if (!IsSameOrChild(normalizedPrimary, normalizedPath)
                || string.Equals(normalizedPrimary, normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (ShouldIgnore(normalizedPath, options)
                || NvdaAddonTransactionGuard.IsTransientAddonPath(normalizedPath))
            {
                return false;
            }
            foreach (var component in GetAutomaticComponents(normalizedPrimary, normalizedPath))
            {
                if (options.Components.Contains(component)
                    && (component != SyncComponent.Addons || options.AddonMode != AddonSyncMode.None))
                {
                    return true;
                }
            }
            return false;
        }

        private void SyncChangedToTarget(string primaryFolder, string targetFolder, List<AutomaticSyncChange> changes, SyncResult result, SyncOptions options)
        {
            var touchedComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasAddonChanges = false;
            foreach (var change in changes)
            {
                if (GetEnabledAutomaticComponents(primaryFolder, change.FullPath, options).Contains(SyncComponent.Addons))
                {
                    hasAddonChanges = true;
                    break;
                }
            }
            if (hasAddonChanges)
            {
                var primaryState = NvdaAddonTransactionGuard.Inspect(primaryFolder);
                var targetState = NvdaAddonTransactionGuard.Inspect(targetFolder);
                if (primaryState.IsPending || targetState.IsPending)
                {
                    result.ComponentsDeferred++;
                    foreach (var change in changes)
                    {
                        if (GetEnabledAutomaticComponents(primaryFolder, change.FullPath, options).Contains(SyncComponent.Addons))
                        {
                            result.DeferredAddonChanges.Add(change);
                        }
                    }
                    if (primaryState.IsPending)
                    {
                        Log("Deferred Add-ons from the primary folder: " + primaryState.Reason + ".");
                    }
                    if (targetState.IsPending)
                    {
                        Log("Deferred Add-ons for the secondary folder " + targetFolder + ": " + targetState.Reason + ".");
                    }
                    hasAddonChanges = false;
                }
            }

            foreach (var change in changes)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                var components = GetEnabledAutomaticComponents(primaryFolder, change.FullPath, options);
                if (components.Count == 0)
                {
                    continue;
                }
                if (components.Contains(SyncComponent.Addons) && !hasAddonChanges)
                {
                    continue;
                }
                if (IsAddonStatePath(primaryFolder, change.FullPath)
                    || NvdaAddonTransactionGuard.IsTransientAddonPath(change.FullPath))
                {
                    continue;
                }

                var relativePath = GetRelativePath(primaryFolder, change.FullPath);
                var targetPath = Path.Combine(targetFolder, relativePath);
                var component = SelectAutomaticComponentForTarget(primaryFolder, components, change.FullPath, targetPath);
                if (component == null)
                {
                    continue;
                }
                if (component == SyncComponent.Addons
                    && options.AddonMode == AddonSyncMode.ExistingOnly
                    && !TargetContainsChangedAddon(primaryFolder, targetFolder, change.FullPath))
                {
                    result.ItemsIgnored++;
                    continue;
                }

                if (File.Exists(change.FullPath))
                {
                    CopyOneFile(primaryFolder, change.FullPath, targetPath, result, options.CancellationToken);
                    touchedComponents.Add(component.Id);
                    continue;
                }
                if (Directory.Exists(change.FullPath))
                {
                    if (!change.IncludeDirectoryContents)
                    {
                        continue;
                    }
                    Directory.CreateDirectory(targetPath);
                    var preserveUpdater = IsOrpheusDataFolder(relativePath);
                    CopyChangedFiles(change.FullPath, targetPath, result, options, component == SyncComponent.Addons, preserveUpdater);
                    if (options.DeleteStaleItems)
                    {
                        DeleteStaleEntries(change.FullPath, targetPath, result, options, component == SyncComponent.Addons, preserveUpdater);
                    }
                    touchedComponents.Add(component.Id);
                    continue;
                }
                if (!options.DeleteStaleItems || MissingVoiceStore(primaryFolder, relativePath))
                {
                    continue;
                }
                if (File.Exists(targetPath))
                {
                    DeleteFile(targetFolder, targetPath, result);
                    touchedComponents.Add(component.Id);
                }
                else if (Directory.Exists(targetPath))
                {
                    RemoveStaleFolder(targetFolder, relativePath, change.FullPath, result, options);
                    touchedComponents.Add(component.Id);
                }
            }
            result.ComponentsSynced += touchedComponents.Count;
        }

        private static List<AutomaticSyncChange> NormalizeAutomaticChanges(string primaryFolder, IEnumerable<AutomaticSyncChange> changes, SyncOptions options)
        {
            var byPath = new Dictionary<string, AutomaticSyncChange>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in changes ?? new AutomaticSyncChange[0])
            {
                if (change == null || !IsAutomaticChangeRelevant(primaryFolder, change.FullPath, options))
                {
                    continue;
                }
                var fullPath = Path.GetFullPath(change.FullPath);
                AutomaticSyncChange existing;
                if (!byPath.TryGetValue(fullPath, out existing) || (!existing.IncludeDirectoryContents && change.IncludeDirectoryContents))
                {
                    byPath[fullPath] = new AutomaticSyncChange(fullPath, change.IncludeDirectoryContents);
                }
            }
            var ordered = new List<AutomaticSyncChange>(byPath.Values);
            ordered.Sort((left, right) => left.FullPath.Length.CompareTo(right.FullPath.Length));
            var result = new List<AutomaticSyncChange>();
            foreach (var change in ordered)
            {
                var covered = false;
                foreach (var parent in result)
                {
                    if (parent.IncludeDirectoryContents && IsSameOrChild(parent.FullPath, change.FullPath))
                    {
                        covered = true;
                        break;
                    }
                }
                if (!covered)
                {
                    result.Add(change);
                }
            }
            return result;
        }

        private static List<SyncComponent> GetEnabledAutomaticComponents(string primaryFolder, string changedPath, SyncOptions options)
        {
            var result = new List<SyncComponent>();
            if (ShouldIgnore(changedPath, options))
            {
                return result;
            }
            foreach (var component in GetAutomaticComponents(primaryFolder, changedPath))
            {
                if (options.Components.Contains(component)
                    && (component != SyncComponent.Addons || options.AddonMode != AddonSyncMode.None))
                {
                    result.Add(component);
                }
            }
            return result;
        }

        private static List<SyncComponent> GetAutomaticComponents(string primaryFolder, string changedPath)
        {
            var components = new List<SyncComponent>();
            var relativePath = GetRelativePath(primaryFolder, changedPath);
            var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0]))
            {
                return components;
            }
            var rootName = parts[0];
            if (string.Equals(rootName, "addons", StringComparison.OrdinalIgnoreCase)
                || IsAddonStateFileName(rootName))
            {
                components.Add(SyncComponent.Addons);
                return components;
            }
            if (string.Equals(rootName, "profiles", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rootName, "profileTriggers.ini", StringComparison.OrdinalIgnoreCase))
            {
                components.Add(SyncComponent.ConfigProfiles);
                return components;
            }
            if (string.Equals(rootName, "speechDicts", StringComparison.OrdinalIgnoreCase))
            {
                components.Add(SyncComponent.SpeechDictionaries);
                return components;
            }
            if (string.Equals(rootName, "gestures.ini", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rootName, "inputGestures.ini", StringComparison.OrdinalIgnoreCase))
            {
                components.Add(SyncComponent.InputGestures);
                return components;
            }
            if (string.Equals(rootName, "nvda.ini", StringComparison.OrdinalIgnoreCase))
            {
                components.Add(SyncComponent.NvdaIni);
                return components;
            }
            if (ReservedRootConfigDirectories.Contains(rootName)
                || MachineLocalRootDirectories.Contains(rootName)
                || (parts.Length > 1 && IsOrpheusDataFolder(rootName) && IsUpdaterFolder(parts[1]))
                || ReservedRootConfigFiles.Contains(rootName))
            {
                return components;
            }
            if (parts.Length > 1 || Directory.Exists(changedPath))
            {
                components.Add(SyncComponent.OtherConfigFolders);
                return components;
            }
            if (File.Exists(changedPath))
            {
                components.Add(SyncComponent.OtherConfigFiles);
                return components;
            }
            components.Add(SyncComponent.OtherConfigFiles);
            components.Add(SyncComponent.OtherConfigFolders);
            return components;
        }

        private static SyncComponent SelectAutomaticComponentForTarget(string primaryFolder, List<SyncComponent> components, string sourcePath, string targetPath)
        {
            foreach (var component in components)
            {
                if (component != SyncComponent.OtherConfigFiles && component != SyncComponent.OtherConfigFolders)
                {
                    return component;
                }
            }
            var relativePath = GetRelativePath(primaryFolder, sourcePath);
            var ambiguousMissingRootPath = relativePath.IndexOf(Path.DirectorySeparatorChar) < 0
                && !File.Exists(sourcePath)
                && !Directory.Exists(sourcePath);
            if (components.Count == 1 && !ambiguousMissingRootPath)
            {
                return components[0];
            }
            if (File.Exists(sourcePath) || File.Exists(targetPath))
            {
                return components.Contains(SyncComponent.OtherConfigFiles) ? SyncComponent.OtherConfigFiles : null;
            }
            if (Directory.Exists(sourcePath) || Directory.Exists(targetPath))
            {
                return components.Contains(SyncComponent.OtherConfigFolders) ? SyncComponent.OtherConfigFolders : null;
            }
            return null;
        }

        private static bool TargetContainsChangedAddon(string primaryFolder, string targetFolder, string changedPath)
        {
            var relativePath = GetRelativePath(primaryFolder, changedPath);
            var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Length < 2)
            {
                return false;
            }
            return Directory.Exists(Path.Combine(primaryFolder, "addons", parts[1]))
                && Directory.Exists(Path.Combine(targetFolder, "addons", parts[1]));
        }

        private static bool IsAddonStatePath(string primaryFolder, string path)
        {
            var relativePath = GetRelativePath(primaryFolder, path);
            return relativePath.IndexOf(Path.DirectorySeparatorChar) < 0 && IsAddonStateFileName(relativePath);
        }

        private static bool IsAddonStateFileName(string name)
        {
            return string.Equals(name, "addonsState.json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "addonsState.pickle", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "addonsState.pickle.bak", StringComparison.OrdinalIgnoreCase);
        }

        private void SyncComponentToTarget(string primaryFolder, string targetFolder, SyncComponent component, SyncResult result, SyncOptions options)
        {
            if (component == SyncComponent.Addons)
            {
                var primaryState = NvdaAddonTransactionGuard.Inspect(primaryFolder);
                var targetState = NvdaAddonTransactionGuard.Inspect(targetFolder);
                if (primaryState.IsPending)
                {
                    Log("Deferred Add-ons from the primary folder: " + primaryState.Reason + ".");
                }
                if (targetState.IsPending)
                {
                    Log("Deferred Add-ons for the secondary folder " + targetFolder + ": " + targetState.Reason + ".");
                }
                if (primaryState.IsPending || targetState.IsPending)
                {
                    result.ComponentsDeferred++;
                    return;
                }
            }
            if (component.Kind == SyncComponentKind.OtherConfigFiles)
            {
                SyncOtherConfigFiles(primaryFolder, targetFolder, result, options);
                return;
            }
            if (component.Kind == SyncComponentKind.OtherConfigFolders)
            {
                SyncOtherConfigFolders(primaryFolder, targetFolder, result, options);
                return;
            }
            if (component == SyncComponent.Addons && AddonSyncMode.Normalize(options.AddonMode) == AddonSyncMode.ExistingOnly)
            {
                SyncExistingAddons(primaryFolder, targetFolder, result, options);
                return;
            }

            var source = Path.Combine(primaryFolder, component.RelativePath);
            var target = Path.Combine(targetFolder, component.RelativePath);
            if (component.Kind == SyncComponentKind.File)
            {
                if (!File.Exists(source))
                {
                    Log("Skipped missing " + component.Name + ".");
                    return;
                }
                CopyOneFile(primaryFolder, source, target, result, options.CancellationToken);
                result.ComponentsSynced++;
                return;
            }

            if (!Directory.Exists(source))
            {
                Log("Skipped missing " + component.Name + ".");
                return;
            }
            Directory.CreateDirectory(target);
            Log("Syncing " + component.Name + ".");
            var protectAddonTransactions = component == SyncComponent.Addons;
            CopyChangedFiles(source, target, result, options, protectAddonTransactions);
            if (options.DeleteStaleItems)
            {
                DeleteStaleEntries(source, target, result, options, protectAddonTransactions);
            }
            if (component == SyncComponent.ConfigProfiles)
            {
                SyncProfileTriggers(primaryFolder, targetFolder, result, options);
            }
            result.ComponentsSynced++;
        }

        private void SyncProfileTriggers(string primaryFolder, string targetFolder, SyncResult result, SyncOptions options)
        {
            var sourceFile = Path.Combine(primaryFolder, "profileTriggers.ini");
            var targetFile = Path.Combine(targetFolder, "profileTriggers.ini");
            if (File.Exists(sourceFile))
            {
                CopyOneFile(primaryFolder, sourceFile, targetFile, result, options.CancellationToken);
                return;
            }
            if (options.DeleteStaleItems && File.Exists(targetFile))
            {
                DeleteFile(targetFolder, targetFile, result);
            }
        }


        private void SyncExistingAddons(string primaryFolder, string targetFolder, SyncResult result, SyncOptions options)
        {
            var sourceAddons = Path.Combine(primaryFolder, SyncComponent.Addons.RelativePath);
            var targetAddons = Path.Combine(targetFolder, SyncComponent.Addons.RelativePath);
            if (!Directory.Exists(sourceAddons))
            {
                Log("Skipped missing Add-ons.");
                return;
            }
            if (!Directory.Exists(targetAddons))
            {
                Log("Skipped existing-only add-on sync because the target has no add-ons folder.");
                result.ComponentsSynced++;
                return;
            }

            Log("Updating existing add-ons only.");
            foreach (var targetAddon in Directory.EnumerateDirectories(targetAddons, "*", SearchOption.TopDirectoryOnly))
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                var addonName = Path.GetFileName(targetAddon);
                var sourceAddon = Path.Combine(sourceAddons, addonName);
                if (!Directory.Exists(sourceAddon))
                {
                    result.ItemsIgnored++;
                    Log("Left target-only add-on unchanged: " + addonName);
                    continue;
                }
                CopyChangedFiles(sourceAddon, targetAddon, result, options, false);
                if (options.DeleteStaleItems)
                {
                    DeleteStaleEntries(sourceAddon, targetAddon, result, options, false);
                }
            }
            result.ComponentsSynced++;
        }

        private void SyncOtherConfigFiles(string primaryFolder, string targetFolder, SyncResult result, SyncOptions options)
        {
            Log("Syncing other root configuration files.");
            foreach (var sourceFile in Directory.EnumerateFiles(primaryFolder, "*", SearchOption.TopDirectoryOnly))
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(sourceFile);
                if (ReservedRootConfigFiles.Contains(name) || ShouldIgnore(sourceFile, options))
                {
                    result.ItemsIgnored++;
                    continue;
                }
                CopyOneFile(primaryFolder, sourceFile, Path.Combine(targetFolder, name), result, options.CancellationToken);
            }
            if (options.DeleteStaleItems)
            {
                foreach (var targetFile in Directory.EnumerateFiles(targetFolder, "*", SearchOption.TopDirectoryOnly))
                {
                    options.CancellationToken.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(targetFile);
                    if (ReservedRootConfigFiles.Contains(name))
                    {
                        continue;
                    }
                    if (ShouldIgnore(targetFile, options))
                    {
                        DeleteFile(targetFolder, targetFile, result);
                        continue;
                    }
                    var sourceFile = Path.Combine(primaryFolder, name);
                    if (!File.Exists(sourceFile))
                    {
                        DeleteFile(targetFolder, targetFile, result);
                    }
                }
            }
            result.ComponentsSynced++;
        }

        private void SyncOtherConfigFolders(string primaryFolder, string targetFolder, SyncResult result, SyncOptions options)
        {
            Log("Syncing other root configuration folders.");
            foreach (var sourceDirectory in Directory.EnumerateDirectories(primaryFolder, "*", SearchOption.TopDirectoryOnly))
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(sourceDirectory);
                if (ReservedRootConfigDirectories.Contains(name) || MachineLocalRootDirectories.Contains(name))
                {
                    result.ItemsIgnored++;
                    continue;
                }
                var targetDirectory = Path.Combine(targetFolder, name);
                Directory.CreateDirectory(targetDirectory);
                var preserveUpdater = IsOrpheusDataFolder(name);
                CopyChangedFiles(sourceDirectory, targetDirectory, result, options, false, preserveUpdater);
                if (options.DeleteStaleItems)
                {
                    DeleteStaleEntries(sourceDirectory, targetDirectory, result, options, false, preserveUpdater);
                }
            }
            if (options.DeleteStaleItems)
            {
                foreach (var targetDirectory in Directory.EnumerateDirectories(targetFolder, "*", SearchOption.TopDirectoryOnly))
                {
                    options.CancellationToken.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(targetDirectory);
                    if (ReservedRootConfigDirectories.Contains(name) || MachineLocalRootDirectories.Contains(name))
                    {
                        continue;
                    }
                    var sourceDirectory = Path.Combine(primaryFolder, name);
                    if (!Directory.Exists(sourceDirectory) && !SynthCleanupService.IsVoiceStore(name))
                    {
                        RemoveStaleFolder(targetFolder, name, sourceDirectory, result, options);
                    }
                }
            }
            result.ComponentsSynced++;
        }

        private static bool IsTargetAvailable(string target)
        {
            var root = Path.GetPathRoot(target);
            if (!string.IsNullOrWhiteSpace(root) && !Directory.Exists(root))
            {
                return false;
            }
            var existing = target;
            while (!string.IsNullOrWhiteSpace(existing) && !Directory.Exists(existing))
            {
                existing = Path.GetDirectoryName(existing);
            }
            return !string.IsNullOrWhiteSpace(existing) && Directory.Exists(existing);
        }

        public static string NormalizeDirectory(string path, string label)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new InvalidOperationException(label + " is not set.");
            }
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim())).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public static string ResolveNvdaConfigDirectory(string path, string label, bool mustExist)
        {
            var normalized = NormalizeDirectory(path, label);
            if (IsKnownConfigChildDirectory(normalized))
            {
                var parent = Path.GetDirectoryName(normalized);
                if (mustExist && !Directory.Exists(parent))
                {
                    throw new DirectoryNotFoundException(label + " does not exist: " + parent);
                }
                return parent;
            }

            if (string.Equals(Path.GetFileName(normalized), "userConfig", StringComparison.OrdinalIgnoreCase)
                || LooksLikeConfigDirectory(normalized))
            {
                if (mustExist && !Directory.Exists(normalized))
                {
                    throw new DirectoryNotFoundException(label + " does not exist: " + normalized);
                }
                return normalized;
            }

            var userConfig = Path.Combine(normalized, "userConfig");
            if (Directory.Exists(userConfig) || File.Exists(Path.Combine(normalized, "nvda.exe")))
            {
                if (!mustExist || Directory.Exists(userConfig))
                {
                    return userConfig;
                }
            }

            var addons = Path.Combine(normalized, "addons");
            if (Directory.Exists(addons))
            {
                return normalized;
            }

            if (!Directory.Exists(normalized))
            {
                if (mustExist)
                {
                    throw new DirectoryNotFoundException(label + " does not exist: " + normalized);
                }
                return GuessConfigDirectoryForUnavailablePath(normalized);
            }

            var discovered = FindConfigDirectories(normalized);
            if (discovered.Count == 1)
            {
                return discovered[0];
            }
            if (discovered.Count > 1)
            {
                throw new InvalidOperationException(label + " contains more than one NVDA configuration folder. Choose the intended folder directly.");
            }

            if (mustExist)
            {
                throw new DirectoryNotFoundException(label + " is not an NVDA folder and no NVDA configuration folder was found under it: " + normalized);
            }
            return userConfig;
        }

        public static string ResolveAddonsDirectory(string path, string label, bool mustExist)
        {
            return Path.Combine(ResolveNvdaConfigDirectory(path, label, mustExist), "addons");
        }

        private static string GuessConfigDirectoryForUnavailablePath(string path)
        {
            if (IsKnownConfigChildDirectory(path))
            {
                return Path.GetDirectoryName(path);
            }
            if (string.Equals(Path.GetFileName(path), "userConfig", StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }
            return Path.Combine(path, "userConfig");
        }

        private static bool IsKnownConfigChildDirectory(string path)
        {
            var name = Path.GetFileName(path);
            return ReservedRootConfigDirectories.Contains(name);
        }

        private static bool LooksLikeConfigDirectory(string path)
        {
            return File.Exists(Path.Combine(path, "nvda.ini"))
                || File.Exists(Path.Combine(path, "gestures.ini"))
                || File.Exists(Path.Combine(path, "inputGestures.ini"))
                || Directory.Exists(Path.Combine(path, "addons"))
                || Directory.Exists(Path.Combine(path, "profiles"))
                || Directory.Exists(Path.Combine(path, "speechDicts"));
        }

        private static List<string> FindConfigDirectories(string root)
        {
            var matches = new List<string>();
            try
            {
                var userConfig = Path.Combine(root, "userConfig");
                if (LooksLikeConfigDirectory(userConfig))
                {
                    matches.Add(userConfig);
                }
                if (LooksLikeConfigDirectory(root))
                {
                    matches.Add(root);
                }
                foreach (var directory in Directory.EnumerateDirectories(root, "addons", SearchOption.AllDirectories))
                {
                    var parent = Path.GetDirectoryName(directory);
                    if (!string.IsNullOrWhiteSpace(parent) && !matches.Contains(parent))
                    {
                        matches.Add(parent);
                    }
                    if (matches.Count > 1)
                    {
                        break;
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (IOException)
            {
            }
            return matches;
        }

        private static void ValidateFolderPair(string primaryFolder, string secondaryFolder)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(primaryFolder, secondaryFolder))
            {
                throw new InvalidOperationException("Primary and secondary folders cannot be the same folder.");
            }
            if (IsSameOrChild(primaryFolder, secondaryFolder) || IsSameOrChild(secondaryFolder, primaryFolder))
            {
                throw new InvalidOperationException("Primary and secondary folders cannot contain each other.");
            }
        }

        private static bool IsSameOrChild(string parent, string possibleChild)
        {
            parent = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            possibleChild = possibleChild.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return possibleChild.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
        }

        // Moving a voice store out of one profile can also generate child deletion events.
        private static bool MissingVoiceStore(string primaryFolder, string relativePath)
        {
            var name = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            return SynthCleanupService.IsVoiceStore(name) && !Directory.Exists(Path.Combine(primaryFolder, name));
        }

        private static bool IsOrpheusDataFolder(string relativePath)
        {
            relativePath = relativePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(relativePath, "orpheusNative", StringComparison.OrdinalIgnoreCase)
                || string.Equals(relativePath, "orpheusClassic", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUpdaterFolder(string name)
        {
            return string.Equals(name, "webUpdater", StringComparison.OrdinalIgnoreCase);
        }

        private void RemoveStaleFolder(string targetFolder, string relativePath, string sourcePath, SyncResult result, SyncOptions options)
        {
            var targetPath = Path.Combine(targetFolder, relativePath);
            if (IsOrpheusDataFolder(relativePath) && Directory.Exists(Path.Combine(targetPath, "webUpdater")))
            {
                DeleteStaleEntries(sourcePath, targetPath, result, options, false, true);
                return;
            }
            DeleteDirectory(targetFolder, targetPath, result, true);
        }

        // Never enter a live transaction, even when a parent folder is reconciled or deleted.
        private static IEnumerable<string> EnumerateSyncPaths(string root, bool directories, bool preserveUpdater)
        {
            Func<string, string, SearchOption, IEnumerable<string>> enumerate = Directory.EnumerateFiles;
            if (directories)
            {
                enumerate = Directory.EnumerateDirectories;
            }
            if (!preserveUpdater)
            {
                foreach (var path in enumerate(root, "*", SearchOption.AllDirectories))
                {
                    yield return path;
                }
                yield break;
            }
            if (!directories)
            {
                foreach (var file in Directory.EnumerateFiles(root))
                {
                    yield return file;
                }
            }
            foreach (var child in Directory.EnumerateDirectories(root))
            {
                if (IsUpdaterFolder(Path.GetFileName(child)))
                {
                    continue;
                }
                if (directories)
                {
                    yield return child;
                }
                foreach (var path in enumerate(child, "*", SearchOption.AllDirectories))
                {
                    yield return path;
                }
            }
        }

        private void CopyChangedFiles(string primaryFolder, string targetFolder, SyncResult result, SyncOptions options, bool protectAddonTransactions, bool preserveUpdater = false)
        {
            foreach (var sourceFile in EnumerateSyncPaths(primaryFolder, false, preserveUpdater))
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                if (protectAddonTransactions && NvdaAddonTransactionGuard.IsTransientAddonPath(sourceFile))
                {
                    result.ItemsIgnored++;
                    continue;
                }
                if (ShouldIgnore(sourceFile, options))
                {
                    result.ItemsIgnored++;
                    continue;
                }
                var relativePath = GetRelativePath(primaryFolder, sourceFile);
                var targetFile = Path.Combine(targetFolder, relativePath);
                CopyOneFile(primaryFolder, sourceFile, targetFile, result, options.CancellationToken);
            }
        }

        private void CopyOneFile(string primaryFolder, string sourceFile, string targetFile, SyncResult result, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = GetRelativePath(primaryFolder, sourceFile);
            try
            {
                if (!NeedsCopy(sourceFile, targetFile))
                {
                    result.FilesSkipped++;
                    return;
                }
                var targetDirectory = Path.GetDirectoryName(targetFile);
                if (!Directory.Exists(targetDirectory))
                {
                    Directory.CreateDirectory(targetDirectory);
                }
                CopyFileAtomically(sourceFile, targetFile);
                result.FilesCopied++;
                Log("Copied " + relativePath);
            }
            catch (Exception ex)
            {
                result.Errors++;
                Log("Failed to copy " + relativePath + ": " + ex.Message);
            }
        }

        private void DeleteStaleEntries(string primaryFolder, string targetFolder, SyncResult result, SyncOptions options, bool protectAddonTransactions, bool preserveUpdater = false)
        {
            foreach (var targetFile in EnumerateSyncPaths(targetFolder, false, preserveUpdater))
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                if (protectAddonTransactions && NvdaAddonTransactionGuard.IsTransientAddonPath(targetFile))
                {
                    result.ItemsIgnored++;
                    continue;
                }
                if (ShouldIgnore(targetFile, options))
                {
                    DeleteFile(targetFolder, targetFile, result);
                    continue;
                }
                var relativePath = GetRelativePath(targetFolder, targetFile);
                var sourceFile = Path.Combine(primaryFolder, relativePath);
                if (File.Exists(sourceFile))
                {
                    continue;
                }
                DeleteFile(targetFolder, targetFile, result);
            }

            var directories = new List<string>(EnumerateSyncPaths(targetFolder, true, preserveUpdater));
            directories.Sort((a, b) => b.Length.CompareTo(a.Length));
            foreach (var targetDirectory in directories)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                if (protectAddonTransactions && NvdaAddonTransactionGuard.IsTransientAddonPath(targetDirectory))
                {
                    result.ItemsIgnored++;
                    continue;
                }
                if (ShouldIgnoreDirectory(targetDirectory, options))
                {
                    DeleteDirectory(targetFolder, targetDirectory, result, true);
                    continue;
                }
                var relativePath = GetRelativePath(targetFolder, targetDirectory);
                var sourceDirectory = Path.Combine(primaryFolder, relativePath);
                if (Directory.Exists(sourceDirectory))
                {
                    continue;
                }
                try
                {
                    if (Directory.GetFileSystemEntries(targetDirectory).Length == 0)
                    {
                        DeleteDirectory(targetFolder, targetDirectory, result, false);
                    }
                }
                catch (Exception ex)
                {
                    result.Errors++;
                    Log("Failed to delete folder " + relativePath + ": " + ex.Message);
                }
            }
        }

        private static bool ShouldIgnore(string path, SyncOptions options)
        {
            var name = Path.GetFileName(path);
            if (IsTransientTransferPath(path) || IsTransientAddonDownloadPath(path))
            {
                return true;
            }
            if (IsTransientBrowserProfileFile(path))
            {
                return true;
            }
            if (options.ExcludeLogFiles && string.Equals(Path.GetExtension(path), ".log", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (options.ExcludePythonCache)
            {
                if (string.Equals(name, "__pycache__", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (string.Equals(Path.GetExtension(path), ".pyc", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetExtension(path), ".pyo", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return ContainsPathSegment(path, "__pycache__");
            }
            return false;
        }

        private static bool ShouldIgnoreDirectory(string path, SyncOptions options)
        {
            return IsTransientTransferPath(path)
                || IsTransientAddonDownloadPath(path)
                || (options.ExcludePythonCache && ContainsPathSegment(path, "__pycache__"))
                || IsTransientBrowserProfileDirectory(path);
        }

        private static bool IsTransientTransferPath(string path)
        {
            var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var part in parts)
            {
                if (part.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                    || part.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
                    || part.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    || part.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsTransientAddonDownloadPath(string path)
        {
            var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            for (var index = 0; index + 1 < parts.Length; index++)
            {
                var child = parts[index + 1];
                if (string.Equals(parts[index], "samsungGalaxyVoices", StringComparison.OrdinalIgnoreCase))
                {
                    if (child.StartsWith("voice-", StringComparison.OrdinalIgnoreCase)
                        || (string.Equals(child, "voices", StringComparison.OrdinalIgnoreCase)
                            && ContainsSuffixAfter(parts, index + 2, ".old")))
                    {
                        return true;
                    }
                    continue;
                }

                if (!string.Equals(parts[index], "samsungTVVoices", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (child.StartsWith("firmware-", StringComparison.OrdinalIgnoreCase)
                    || child.StartsWith("runtime-", StringComparison.OrdinalIgnoreCase)
                    || IsSamsungTvFirmwareArchive(child)
                    || (string.Equals(child, "packs", StringComparison.OrdinalIgnoreCase)
                        && ContainsSuffixAfter(parts, index + 2, ".old")))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsSuffixAfter(string[] parts, int startIndex, string suffix)
        {
            for (var index = startIndex; index < parts.Length; index++)
            {
                if (parts[index].EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsSamsungTvFirmwareArchive(string name)
        {
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".zip.part", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return name.StartsWith("T-KTMDEUC-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("T-KTMAKUC-", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTransientBrowserProfileFile(string path)
        {
            if (!LooksLikeBrowserProfilePath(path))
            {
                return false;
            }

            if (ContainsAnyPathSegment(path, new[]
            {
                "Cache",
                "Cache_Data",
                "Code Cache",
                "DawnGraphiteCache",
                "DawnWebGPUCache",
                "GPUCache",
                "GrShaderCache",
                "ShaderCache",
                "Session Storage",
                "Sessions",
                "segmentation_platform",
                "Service Worker",
                "Site Characteristics Database"
            }))
            {
                return true;
            }

            var name = Path.GetFileName(path);
            if (string.Equals(name, "History", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Top Sites", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Cookies", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Safe Browsing Cookies", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Reporting and NEL", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "QuotaManager", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-journal", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetExtension(name), ".tmp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool IsTransientBrowserProfileDirectory(string path)
        {
            if (!LooksLikeBrowserProfilePath(path))
            {
                return false;
            }
            return ContainsAnyPathSegment(path, new[]
            {
                "Cache",
                "Cache_Data",
                "Code Cache",
                "DawnGraphiteCache",
                "DawnWebGPUCache",
                "GPUCache",
                "GrShaderCache",
                "ShaderCache",
                "Session Storage",
                "Sessions",
                "segmentation_platform",
                "Service Worker",
                "Site Characteristics Database"
            });
        }

        private static bool LooksLikeBrowserProfilePath(string path)
        {
            return ContainsAnyPathSegment(path, new[]
            {
                "chromeProfiles",
                "ChromeProfile",
                "Default",
                "Network",
                "WebStorage",
                "Safe Browsing Network",
                "GPUPersistentCache",
                "Safe Browsing Cookies"
            });
        }

        private static bool ContainsAnyPathSegment(string path, IEnumerable<string> segments)
        {
            foreach (var segment in segments)
            {
                if (ContainsPathSegment(path, segment))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsPathSegment(string path, string segment)
        {
            var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var part in parts)
            {
                if (string.Equals(part, segment, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private void DeleteFile(string targetFolder, string targetFile, SyncResult result)
        {
            var relativePath = GetRelativePath(targetFolder, targetFile);
            try
            {
                File.SetAttributes(targetFile, FileAttributes.Normal);
                File.Delete(targetFile);
                result.ItemsDeleted++;
                Log("Deleted stale file " + relativePath);
            }
            catch (Exception ex)
            {
                result.Errors++;
                Log("Failed to delete " + relativePath + ": " + ex.Message);
            }
        }

        private void DeleteDirectory(string targetFolder, string targetDirectory, SyncResult result, bool recursive)
        {
            var relativePath = GetRelativePath(targetFolder, targetDirectory);
            try
            {
                Directory.Delete(targetDirectory, recursive);
                result.ItemsDeleted++;
                Log("Deleted stale folder " + relativePath);
            }
            catch (Exception ex)
            {
                result.Errors++;
                Log("Failed to delete folder " + relativePath + ": " + ex.Message);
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
            if (!FilesHaveSameContent(sourceFile, targetFile))
            {
                return true;
            }
            TryNormalizeTargetMetadata(sourceFile, targetFile);
            return false;
        }

        private static void CopyFileAtomically(string sourceFile, string targetFile)
        {
            var tempFile = targetFile + ".nvdaSync.tmp";
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
            File.Copy(sourceFile, tempFile, true);
            File.SetLastWriteTimeUtc(tempFile, File.GetLastWriteTimeUtc(sourceFile));
            File.SetAttributes(tempFile, File.GetAttributes(sourceFile));
            if (File.Exists(targetFile))
            {
                File.SetAttributes(targetFile, FileAttributes.Normal);
                File.Replace(tempFile, targetFile, null);
            }
            else
            {
                File.Move(tempFile, targetFile);
            }
            TryNormalizeTargetMetadata(sourceFile, targetFile);
        }

        private static bool FilesHaveSameContent(string sourceFile, string targetFile)
        {
            const int BufferSize = 1024 * 64;
            var sourceBuffer = new byte[BufferSize];
            var targetBuffer = new byte[BufferSize];
            using (var source = File.OpenRead(sourceFile))
            using (var target = File.OpenRead(targetFile))
            {
                while (true)
                {
                    var sourceRead = source.Read(sourceBuffer, 0, sourceBuffer.Length);
                    var targetRead = target.Read(targetBuffer, 0, targetBuffer.Length);
                    if (sourceRead != targetRead)
                    {
                        return false;
                    }
                    if (sourceRead == 0)
                    {
                        return true;
                    }
                    for (var index = 0; index < sourceRead; index++)
                    {
                        if (sourceBuffer[index] != targetBuffer[index])
                        {
                            return false;
                        }
                    }
                }
            }
        }

        private static void TryNormalizeTargetMetadata(string sourceFile, string targetFile)
        {
            try
            {
                File.SetLastWriteTimeUtc(targetFile, File.GetLastWriteTimeUtc(sourceFile));
                File.SetAttributes(targetFile, File.GetAttributes(sourceFile));
            }
            catch
            {
            }
        }

        private static string GetRelativePath(string root, string path)
        {
            var rootUri = new Uri(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar);
            var pathUri = new Uri(path);
            var relative = Uri.UnescapeDataString(rootUri.MakeRelativeUri(pathUri).ToString());
            return relative.Replace('/', Path.DirectorySeparatorChar);
        }

        private void Log(string message)
        {
            var handler = Message;
            if (handler != null)
            {
                handler(DateTime.Now.ToString("HH:mm:ss") + " " + message);
            }
        }
    }
}
