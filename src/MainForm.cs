using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NvdaAddonSync
{
    internal sealed class MainForm : Form
    {
        private const int MaxSecondaryFolders = 5;
        private const int PrimaryChangeSettleMilliseconds = 1500;
        private const int PendingAddonRetryMilliseconds = 3000;
        private const int PendingTargetAddonRetryMilliseconds = 30000;
        private const int MaximumAutomaticErrorRetries = 5;
        private const int ShowHideHotkeyId = 1;
        private const int ToggleSyncHotkeyId = 2;

        private readonly AppSettings settings;
        private readonly SyncEngine syncEngine;
        private readonly System.Windows.Forms.Timer syncDebounceTimer;
        private readonly System.Windows.Forms.Timer availabilityTimer;
        private readonly FileSystemWatcher watcher;
        private readonly NotifyIcon trayIcon;
        private readonly ListBox primaryListBox;
        private readonly ListBox secondaryListBox;
        private readonly LogTextBox logTextBox;
        private readonly Button syncButton;
        private readonly Button cancelButton;
        private readonly System.Windows.Forms.Timer updateCheckTimer;
        private readonly SoundService soundService;
        private readonly EventWaitHandle showEvent;
        private readonly EventWaitHandle closeEvent;
        private readonly EventWaitHandle syncEvent;
        private readonly List<Thread> commandThreads;
        private readonly HashSet<string> unavailableSecondaryFolders;
        private readonly Dictionary<string, bool> pendingAutomaticChanges;
        private readonly Dictionary<string, Dictionary<string, bool>> pendingAutomaticTargetChanges;
        private readonly HashSet<string> pendingAutomaticFullReconciliationTargets;
        private readonly Dictionary<string, int> automaticErrorRetryAttempts;
        private CancellationTokenSource syncCancellation;
        private bool loaded;
        private bool syncing;
        private bool automaticFullReconciliationQueued;
        private bool waitingForAddonTransaction;
        private bool lastStartupRegistrationSetting;
        private bool globalHotkeyRegistered;
        private bool toggleSyncHotkeyRegistered;
        private PreferencesForm openPreferencesDialog;
        private string currentStatus;
        private string configuredGlobalHotkey;
        private string configuredToggleSyncHotkey;
        private string watchedPrimaryFolder;
        private readonly bool forceStartMinimized;
        private static event Action<string> MainWindowLogMessage;

        public MainForm()
            : this(false)
        {
        }

        public MainForm(bool forceStartMinimized)
        {
            this.forceStartMinimized = forceStartMinimized;
            Text = Program.ProductName;
            MinimumSize = new Size(640, 420);
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            commandThreads = new List<Thread>();
            unavailableSecondaryFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pendingAutomaticChanges = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            pendingAutomaticTargetChanges = new Dictionary<string, Dictionary<string, bool>>(StringComparer.OrdinalIgnoreCase);
            pendingAutomaticFullReconciliationTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            automaticErrorRetryAttempts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            settings = AppSettings.Load();
            soundService = new SoundService(AppSettings.AppFolder, AppSettings.SettingsFolder);
            ApplyStartupRegistration(false);
            lastStartupRegistrationSetting = settings.RunAtStartup;
            syncEngine = new SyncEngine();
            syncEngine.Message += AddLog;
            AddonPackService.Message += AddLog;
            PortableNvdaUpdateService.Message += AddLog;
            MainWindowLogMessage += AddLog;

            syncDebounceTimer = new System.Windows.Forms.Timer();
            syncDebounceTimer.Interval = PrimaryChangeSettleMilliseconds;
            syncDebounceTimer.Tick += OnSyncDebounceTimerTick;

            availabilityTimer = new System.Windows.Forms.Timer();
            availabilityTimer.Tick += OnAvailabilityTimerTick;

            updateCheckTimer = new System.Windows.Forms.Timer();
            updateCheckTimer.Tick += OnUpdateCheckTimerTick;

            watcher = new FileSystemWatcher();
            watcher.IncludeSubdirectories = true;
            watcher.InternalBufferSize = 64 * 1024;
            watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size;
            watcher.Changed += OnPrimaryFolderChanged;
            watcher.Created += OnPrimaryFolderChanged;
            watcher.Deleted += OnPrimaryFolderChanged;
            watcher.Renamed += OnPrimaryFolderChanged;
            watcher.Error += OnPrimaryWatcherError;

            trayIcon = new NotifyIcon();
            currentStatus = "Starting";
            trayIcon.Text = BuildTrayText(currentStatus);
            trayIcon.Icon = SystemIcons.Application;
            trayIcon.Visible = true;
            trayIcon.Click += delegate { ShowMainWindow(); };
            trayIcon.DoubleClick += delegate { ShowMainWindow(); };
            trayIcon.ContextMenuStrip = BuildTrayMenu();

            showEvent = AppCommands.CreateEvent(AppCommand.Show);
            closeEvent = AppCommands.CreateEvent(AppCommand.Close);
            syncEvent = AppCommands.CreateEvent(AppCommand.Sync);
            StartCommandThread(showEvent, delegate { BeginInvoke(new Action(ShowMainWindow)); });
            StartCommandThread(closeEvent, delegate { BeginInvoke(new Action(Close)); });
            StartCommandThread(syncEvent, delegate { BeginInvoke(new Action(delegate { SyncNow("Command-line sync"); })); });

            var menu = BuildMenu();
            MainMenuStrip = menu;

            var root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.RowCount = 6;
            root.Padding = new Padding(10);
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 38));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 62));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);
            Controls.Add(menu);

            var primaryLabel = new Label();
            primaryLabel.AutoSize = true;
            primaryLabel.Text = "&Primary NVDA folder";
            root.Controls.Add(primaryLabel, 0, 0);

            var primaryPanel = new TableLayoutPanel();
            primaryPanel.Dock = DockStyle.Top;
            primaryPanel.ColumnCount = 3;
            primaryPanel.RowCount = 1;
            primaryPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            primaryPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            primaryPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            root.Controls.Add(primaryPanel, 0, 1);

            primaryListBox = new ListBox();
            primaryListBox.Dock = DockStyle.Fill;
            primaryListBox.Height = 44;
            primaryListBox.SelectionMode = SelectionMode.One;
            primaryListBox.AccessibleName = "Primary NVDA folder";
            primaryPanel.Controls.Add(primaryListBox, 0, 0);

            var browsePrimaryButton = new Button();
            browsePrimaryButton.Text = "&Browse...";
            browsePrimaryButton.AutoSize = true;
            browsePrimaryButton.Click += delegate { BrowseForPrimary(); };
            primaryPanel.Controls.Add(browsePrimaryButton, 1, 0);

            var detectPrimaryButton = new Button();
            detectPrimaryButton.Text = "&Detect...";
            detectPrimaryButton.AutoSize = true;
            detectPrimaryButton.Click += delegate { DetectPrimaryFolder(true); };
            primaryPanel.Controls.Add(detectPrimaryButton, 2, 0);

            var secondaryGroup = new GroupBox();
            secondaryGroup.Text = "Secondary NVDA folders";
            secondaryGroup.Dock = DockStyle.Fill;
            root.Controls.Add(secondaryGroup, 0, 2);

            secondaryListBox = new ListBox();
            secondaryListBox.Dock = DockStyle.Fill;
            secondaryListBox.SelectionMode = SelectionMode.One;
            secondaryListBox.ContextMenuStrip = BuildSecondaryContextMenu();
            secondaryListBox.DoubleClick += delegate { OpenSecondaryProperties(); };
            secondaryGroup.Controls.Add(secondaryListBox);

            var actionsPanel = new FlowLayoutPanel();
            actionsPanel.Dock = DockStyle.Top;
            actionsPanel.AutoSize = true;
            root.Controls.Add(actionsPanel, 0, 3);

            syncButton = new Button();
            syncButton.Text = "&Sync now";
            syncButton.AutoSize = true;
            syncButton.Click += delegate { FocusLog(); SyncNow("Manual sync"); };
            actionsPanel.Controls.Add(syncButton);

            cancelButton = new Button();
            cancelButton.Text = "&Cancel sync";
            cancelButton.AutoSize = true;
            cancelButton.Enabled = false;
            cancelButton.Click += delegate { CancelSync(); };
            actionsPanel.Controls.Add(cancelButton);

            var validateButton = new Button();
            validateButton.Text = "&Validate";
            validateButton.AutoSize = true;
            validateButton.Click += delegate { ValidateSettings(); FocusLog(); };
            actionsPanel.Controls.Add(validateButton);

            var hideButton = new Button();
            hideButton.Text = "Mi&nimise to tray";
            hideButton.AutoSize = true;
            hideButton.Click += delegate { Hide(); };
            actionsPanel.Controls.Add(hideButton);

            logTextBox = new LogTextBox();
            logTextBox.Dock = DockStyle.Fill;
            logTextBox.Multiline = true;
            logTextBox.ReadOnly = true;
            logTextBox.ScrollBars = ScrollBars.Vertical;
            logTextBox.AccessibleName = "NVDA Sync log";
            root.Controls.Add(logTextBox, 0, 4);

            var statusLabel = new Label();
            statusLabel.AutoSize = true;
            statusLabel.Text = "F1 opens the manual. Shift+F1 checks updates. Ctrl+F1 opens the project page. Ctrl+comma opens Preferences.";
            root.Controls.Add(statusLabel, 0, 5);

            LoadSettingsIntoControls();
            RestoreWindowBounds();
            loaded = true;
            DetectPrimaryFolder(false);
            ConfigureWatcher();
            ScheduleUpdateChecks();
            ConfigureGlobalHotkeys();
            AddLog("Ready.");

            Shown += OnShown;
            FormClosing += OnFormClosing;
            FormClosed += delegate { MainWindowLogMessage -= AddLog; };
            Resize += OnResize;
        }

        private MenuStrip BuildMenu()
        {
            var menu = new MenuStrip();

            var foldersMenu = new ToolStripMenuItem("&Folders");
            foldersMenu.DropDownItems.Add(new ToolStripMenuItem("Set &primary folder...", null, delegate { BrowseForPrimary(); }));
            foldersMenu.DropDownItems.Add(new ToolStripMenuItem("&Detect primary folder", null, delegate { DetectPrimaryFolder(true); }));
            foldersMenu.DropDownItems.Add(new ToolStripSeparator());
            foldersMenu.DropDownItems.Add(new ToolStripMenuItem("&Add secondary folder...", null, delegate { AddSecondary(); }));
            foldersMenu.DropDownItems.Add(new ToolStripMenuItem("&Edit selected secondary folder...", null, delegate { EditSecondary(); }));
            foldersMenu.DropDownItems.Add(new ToolStripMenuItem("Secondary &properties...", null, delegate { OpenSecondaryProperties(); }));
            var removeItem = new ToolStripMenuItem("&Remove selected secondary folder", null, delegate { RemoveSecondary(); });
            removeItem.ShortcutKeyDisplayString = "Del";
            foldersMenu.DropDownItems.Add(removeItem);
            foldersMenu.DropDownItems.Add(new ToolStripSeparator());
            foldersMenu.DropDownItems.Add(new ToolStripMenuItem("&Validate settings", null, delegate { ValidateSettings(); FocusLog(); }));
            foldersMenu.DropDownItems.Add(new ToolStripSeparator());
            var cleanupMenu = new ToolStripMenuItem("Clean up &INI sections and voice data");
            cleanupMenu.DropDownItems.Add(new ToolStripMenuItem("Clean up &synthesizers and voice data...", null, delegate { OpenSynthCleanup(); }));
            cleanupMenu.DropDownItems.Add(new ToolStripMenuItem("Clean up &nvda.ini sections...", null, delegate { OpenIniSectionManager(); }));
            cleanupMenu.DropDownItems.Add(new ToolStripMenuItem("Clean up &gesture sections...", null, delegate { OpenGestureSectionManager(); }));
            foldersMenu.DropDownItems.Add(cleanupMenu);
            foldersMenu.DropDownItems.Add(new ToolStripMenuItem("Manage speech dictionar&y entries...", null, delegate { OpenSpeechDictionaryManager(); }));

            var addonsMenu = new ToolStripMenuItem("&Add-ons");
            addonsMenu.DropDownItems.Add(new ToolStripMenuItem("&Export add-on pack...", null, delegate { ExportAddonPack(); }));
            addonsMenu.DropDownItems.Add(new ToolStripMenuItem("&Install local add-ons to secondary folders...", null, delegate { InstallLocalAddons(); }));
            addonsMenu.DropDownItems.Add(new ToolStripSeparator());
            addonsMenu.DropDownItems.Add(new ToolStripMenuItem("&Review pending add-on work...", null, delegate { OpenPendingAddonWork(); }));

            var optionsMenu = new ToolStripMenuItem("&Options");
            var preferencesItem = new ToolStripMenuItem("&Preferences...", null, delegate { OpenPreferences(); });
            preferencesItem.ShortcutKeys = Keys.Control | Keys.Oemcomma;
            optionsMenu.DropDownItems.Add(preferencesItem);
            optionsMenu.DropDownItems.Add(new ToolStripSeparator());
            optionsMenu.DropDownItems.Add(new ToolStripMenuItem("Save &log...", null, delegate { SaveLogAs(); }));
            optionsMenu.DropDownItems.Add(new ToolStripMenuItem("Mi&nimise to tray", null, delegate { Hide(); }));
            optionsMenu.DropDownItems.Add(new ToolStripSeparator());
            optionsMenu.DropDownItems.Add(new ToolStripMenuItem("E&xit", null, delegate { Close(); }));

            var helpMenu = new ToolStripMenuItem("&Help");
            var manualItem = new ToolStripMenuItem("&Manual", null, delegate { OpenManual(); });
            manualItem.ShortcutKeys = Keys.F1;
            helpMenu.DropDownItems.Add(manualItem);
            var updatesItem = new ToolStripMenuItem("Check for &updates...", null, delegate { CheckForUpdates(); });
            updatesItem.ShortcutKeys = Keys.Shift | Keys.F1;
            helpMenu.DropDownItems.Add(updatesItem);
            var projectItem = new ToolStripMenuItem("&Project page on GitHub", null, delegate { UpdateService.OpenProjectPage(); });
            projectItem.ShortcutKeys = Keys.Control | Keys.F1;
            helpMenu.DropDownItems.Add(projectItem);
            helpMenu.DropDownItems.Add(new ToolStripSeparator());
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("&Contact", null, delegate { UpdateService.OpenContactPage(); }));
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("&Donate", null, delegate { UpdateService.OpenDonatePage(); }));
            helpMenu.DropDownItems.Add(new ToolStripSeparator());
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("&About NVDA Sync", null, delegate { ShowAbout(); }));

            menu.Items.Add(foldersMenu);
            menu.Items.Add(addonsMenu);
            menu.Items.Add(optionsMenu);
            menu.Items.Add(helpMenu);
            return menu;
        }

        private ContextMenuStrip BuildSecondaryContextMenu()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Add secondary folder...", null, delegate { AddSecondary(); });
            menu.Items.Add("Edit selected secondary folder...", null, delegate { EditSecondary(); });
            menu.Items.Add("Properties...", null, delegate { OpenSecondaryProperties(); });
            menu.Items.Add("Remove selected secondary folder", null, delegate { RemoveSecondary(); });
            return menu;
        }

        private ContextMenuStrip BuildTrayMenu()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Show", null, delegate { ShowMainWindow(); });
            menu.Items.Add("Sync now", null, delegate { SyncNow("Tray sync"); });
            menu.Items.Add("Preferences...", null, delegate { ShowMainWindow(); OpenPreferences(); });
            menu.Items.Add("Check for updates...", null, delegate { CheckForUpdates(); });
            menu.Items.Add("Help", null, delegate { OpenManual(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { Close(); });
            return menu;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Hide();
                return true;
            }
            if (keyData == Keys.F1)
            {
                OpenManual();
                return true;
            }
            if (keyData == (Keys.Shift | Keys.F1))
            {
                CheckForUpdates();
                return true;
            }
            if (keyData == (Keys.Control | Keys.F1))
            {
                UpdateService.OpenProjectPage();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Oemcomma))
            {
                OpenPreferences();
                return true;
            }
            if (keyData == Keys.Enter && secondaryListBox.Focused)
            {
                OpenSecondaryProperties();
                return true;
            }
            if (keyData == Keys.Delete && secondaryListBox.Focused)
            {
                RemoveSecondary();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void StartCommandThread(EventWaitHandle waitHandle, Action action)
        {
            var thread = new Thread(delegate()
            {
                while (!IsDisposed)
                {
                    try
                    {
                        waitHandle.WaitOne();
                        if (IsDisposed)
                        {
                            break;
                        }
                        action();
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch
                    {
                    }
                }
            });
            thread.IsBackground = true;
            thread.Name = "Command listener";
            commandThreads.Add(thread);
            thread.Start();
        }

        private void OnShown(object sender, EventArgs e)
        {
            if (forceStartMinimized || settings.StartMinimized)
            {
                BeginInvoke(new Action(delegate { Hide(); }));
            }
        }

        private void OnResize(object sender, EventArgs e)
        {
            if (WindowState == FormWindowState.Minimized)
            {
                Hide();
                WindowState = FormWindowState.Normal;
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (RecoveryInProgress())
            {
                e.Cancel = true;
                return;
            }
            SaveSettingsFromControls();
            CancelSync();
            trayIcon.Visible = false;
            trayIcon.Dispose();
            watcher.Dispose();
            UnregisterGlobalHotkeys();
            soundService.Dispose();
            syncDebounceTimer.Dispose();
            availabilityTimer.Dispose();
            updateCheckTimer.Dispose();
            showEvent.Dispose();
            closeEvent.Dispose();
            syncEvent.Dispose();
        }

        private void LoadSettingsIntoControls()
        {
            SetPrimaryFolder(settings.PrimaryFolder ?? "");
            secondaryListBox.Items.Clear();
            foreach (var profile in settings.SecondaryFolderProfiles)
            {
                if (profile != null)
                {
                    profile.Normalize();
                    secondaryListBox.Items.Add(profile);
                }
            }
        }

        private void RestoreWindowBounds()
        {
            if (settings.WindowWidth > 0 && settings.WindowHeight > 0)
            {
                Width = settings.WindowWidth;
                Height = settings.WindowHeight;
            }
            if (settings.WindowLeft != 0 || settings.WindowTop != 0)
            {
                Left = settings.WindowLeft;
                Top = settings.WindowTop;
            }
            else
            {
                StartPosition = FormStartPosition.CenterScreen;
            }
        }

        private void SaveSettingsFromControls()
        {
            if (!loaded)
            {
                return;
            }
            settings.PrimaryFolder = GetPrimaryFolder();
            settings.SecondaryFolderProfiles = GetSecondaryProfiles();
            settings.SyncLegacySecondaryFolders();
            if (WindowState == FormWindowState.Normal)
            {
                settings.WindowLeft = Left;
                settings.WindowTop = Top;
                settings.WindowWidth = Width;
                settings.WindowHeight = Height;
            }
            settings.Save();
        }

        private List<SecondaryFolderProfile> GetSecondaryProfiles()
        {
            var profiles = new List<SecondaryFolderProfile>();
            foreach (var item in secondaryListBox.Items)
            {
                var profile = item as SecondaryFolderProfile;
                if (profile != null)
                {
                    profile.Normalize();
                    profiles.Add(profile);
                    continue;
                }
                profiles.Add(SecondaryFolderProfile.FromPath(Convert.ToString(item)));
            }
            return profiles;
        }

        private List<string> GetSecondaryFolders()
        {
            var folders = new List<string>();
            foreach (var profile in GetSecondaryProfiles())
            {
                folders.Add(profile.Path);
            }
            return folders;
        }

        private string GetPrimaryFolder()
        {
            if (primaryListBox.Items.Count == 0)
            {
                return string.Empty;
            }
            return Convert.ToString(primaryListBox.Items[0]).Trim();
        }

        private void SetPrimaryFolder(string folder)
        {
            primaryListBox.Items.Clear();
            var value = (folder ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(value))
            {
                primaryListBox.Items.Add(value);
                primaryListBox.SelectedIndex = 0;
            }
        }

        private void DetectPrimaryFolder(bool announceResult)
        {
            var current = GetPrimaryFolder();
            if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
            {
                if (announceResult)
                {
                    AddLog("Primary folder is already set to " + current);
                    FocusLog();
                }
                return;
            }

            var detected = FindLikelyNvdaConfigFolder();
            if (string.IsNullOrWhiteSpace(detected))
            {
                if (announceResult)
                {
                    AddLog("Could not detect an NVDA folder automatically. Use Browse to choose one.");
                    FocusLog();
                }
                return;
            }

            SetPrimaryFolder(detected);
            SaveSettingsFromControls();
            ConfigureWatcher();
            AddLog("Detected primary folder: " + detected);
            if (announceResult)
            {
                FocusLog();
            }
        }

        private static string FindLikelyNvdaConfigFolder()
        {
            var candidates = new List<string>();
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                candidates.Add(Path.Combine(appData, "nvda"));
            }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile) && Directory.Exists(userProfile))
            {
                candidates.AddRange(FindLikelyNvdaFoldersUnder(userProfile, 400));
            }

            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
                {
                    continue;
                }
                try
                {
                    return SyncEngine.ResolveNvdaConfigDirectory(candidate, "Detected NVDA folder", true);
                }
                catch
                {
                }
            }
            return string.Empty;
        }

        private static IEnumerable<string> FindLikelyNvdaFoldersUnder(string root, int maxDirectories)
        {
            var results = new List<string>();
            var queue = new Queue<Tuple<string, int>>();
            queue.Enqueue(Tuple.Create(root, 0));
            var visited = 0;

            while (queue.Count > 0 && visited < maxDirectories)
            {
                var item = queue.Dequeue();
                var folder = item.Item1;
                var depth = item.Item2;
                visited++;

                var name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.Equals(name, "nvda", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "userConfig", StringComparison.OrdinalIgnoreCase) ||
                    File.Exists(Path.Combine(folder, "nvda.ini")) ||
                    File.Exists(Path.Combine(folder, "nvda.exe")))
                {
                    results.Add(folder);
                }

                if (depth >= 4)
                {
                    continue;
                }

                string[] children;
                try
                {
                    children = Directory.GetDirectories(folder);
                }
                catch
                {
                    continue;
                }
                foreach (var child in children)
                {
                    var childName = Path.GetFileName(child);
                    if (string.Equals(childName, "node_modules", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(childName, ".git", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(childName, "__pycache__", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    queue.Enqueue(Tuple.Create(child, depth + 1));
                }
            }
            return results;
        }

        private void ConfigureWatcher()
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                availabilityTimer.Stop();
                if (!settings.AutoSync)
                {
                    syncDebounceTimer.Stop();
                    ClearPendingAutomaticWork();
                    waitingForAddonTransaction = false;
                    watchedPrimaryFolder = null;
                    RefreshUnavailableSecondaryFolders(true);
                    SetStatus("Automatic sync off");
                    return;
                }
                availabilityTimer.Interval = settings.UnavailableSecondaryRetryMinutes * 60 * 1000;
                RefreshUnavailableSecondaryFolders(true);
                availabilityTimer.Start();
                var primary = GetPrimaryFolder();
                if (Directory.Exists(primary))
                {
                    var changedWatchPath = !string.Equals(watchedPrimaryFolder, primary, StringComparison.OrdinalIgnoreCase);
                    if (changedWatchPath)
                    {
                        syncDebounceTimer.Stop();
                        ClearPendingAutomaticWork();
                        waitingForAddonTransaction = false;
                    }
                    watcher.Path = primary;
                    watcher.EnableRaisingEvents = true;
                    watchedPrimaryFolder = primary;
                    SetStatus("Watching");
                    if (changedWatchPath)
                    {
                        AddLog("Watching " + primary);
                    }
                }
            }
            catch (Exception ex)
            {
                AddLog("Watcher disabled: " + ex.Message);
            }
        }
        private void OnPrimaryFolderChanged(object sender, FileSystemEventArgs e)
        {
            var changes = new List<AutomaticSyncChange>();
            if (e.ChangeType != WatcherChangeTypes.Changed || !Directory.Exists(e.FullPath))
            {
                changes.Add(new AutomaticSyncChange(
                    e.FullPath,
                    (e.ChangeType == WatcherChangeTypes.Created || e.ChangeType == WatcherChangeTypes.Renamed)
                        && Directory.Exists(e.FullPath)));
            }
            var renamed = e as RenamedEventArgs;
            if (renamed != null)
            {
                changes.Add(new AutomaticSyncChange(renamed.OldFullPath, false));
            }
            if (changes.Count == 0)
            {
                return;
            }
            BeginInvoke(new Action(delegate
            {
                var queuedAny = false;
                foreach (var change in changes)
                {
                    if (!IsAutomaticChangeRelevantForAnyProfile(change.FullPath))
                    {
                        continue;
                    }
                    bool existingIncludeDirectoryContents;
                    pendingAutomaticChanges.TryGetValue(change.FullPath, out existingIncludeDirectoryContents);
                    pendingAutomaticChanges[change.FullPath] = existingIncludeDirectoryContents || change.IncludeDirectoryContents;
                    queuedAny = true;
                }
                if (!queuedAny)
                {
                    return;
                }
                ScheduleAutomaticSync(PrimaryChangeSettleMilliseconds);
            }));
        }

        private void OnPrimaryWatcherError(object sender, ErrorEventArgs e)
        {
            BeginInvoke(new Action(delegate
            {
                if (!automaticFullReconciliationQueued)
                {
                    AddLog("Primary-folder watcher lost change details: " + e.GetException().Message + ". Scheduling one full configuration reconciliation.");
                }
                automaticFullReconciliationQueued = true;
                ScheduleAutomaticSync(PrimaryChangeSettleMilliseconds);
            }));
        }

        private void OnSyncDebounceTimerTick(object sender, EventArgs e)
        {
            syncDebounceTimer.Stop();
            if (!settings.AutoSync)
            {
                ClearPendingAutomaticWork();
                return;
            }
            if (syncing)
            {
                return;
            }

            if (!HasPendingAutomaticWork())
            {
                return;
            }

            if (!automaticFullReconciliationQueued
                && pendingAutomaticFullReconciliationTargets.Count == 0
                && PendingAutomaticWorkIsAddonsOnly())
            {
                try
                {
                    var primary = SyncEngine.ResolveNvdaConfigDirectory(GetPrimaryFolder(), "Primary folder", true);
                    var transaction = NvdaAddonTransactionGuard.Inspect(primary);
                    if (transaction.IsPending)
                    {
                        if (!waitingForAddonTransaction)
                        {
                            AddLog("Automatic sync postponed: " + transaction.Reason + ". Restart NVDA to finish the add-on update.");
                        }
                        waitingForAddonTransaction = true;
                        SetStatus("Waiting for NVDA");
                        ScheduleAutomaticSync(PendingAddonRetryMilliseconds);
                        return;
                    }
                    if (waitingForAddonTransaction)
                    {
                        waitingForAddonTransaction = false;
                        AddLog("NVDA finished its pending add-on work. Waiting for the primary folder to settle.");
                        SetStatus("Watching");
                        ScheduleAutomaticSync(PrimaryChangeSettleMilliseconds);
                        return;
                    }
                }
                catch
                {
                    // SyncNow reports invalid primary-folder errors through the normal path.
                }
            }

            var changes = new List<AutomaticSyncChange>();
            foreach (var change in pendingAutomaticChanges)
            {
                changes.Add(new AutomaticSyncChange(change.Key, change.Value));
            }
            pendingAutomaticChanges.Clear();
            var targetChanges = TakePendingAutomaticTargetChanges();
            var fullReconciliation = automaticFullReconciliationQueued;
            automaticFullReconciliationQueued = false;
            var fullReconciliationTargets = new HashSet<string>(pendingAutomaticFullReconciliationTargets, StringComparer.OrdinalIgnoreCase);
            pendingAutomaticFullReconciliationTargets.Clear();
            var changeCount = changes.Count;
            foreach (var targetEntry in targetChanges)
            {
                changeCount += targetEntry.Value.Count;
            }
            var reason = fullReconciliation
                ? "Watcher overflow recovery"
                : "Primary changed: " + changeCount + (changeCount == 1 ? " path" : " paths");
            SyncNow(reason, true, changes, fullReconciliation, targetChanges, fullReconciliationTargets);
        }

        private bool IsAutomaticChangeRelevantForAnyProfile(string changedPath)
        {
            var primary = GetPrimaryFolder();
            foreach (var profile in GetSecondaryProfiles())
            {
                var policy = profile.Resolve(settings);
                if (SyncEngine.IsAutomaticChangeRelevant(primary, changedPath, CreateSyncOptions(policy, CancellationToken.None)))
                {
                    return true;
                }
            }
            return false;
        }

        private bool PendingAutomaticWorkIsAddonsOnly()
        {
            var primary = GetPrimaryFolder();
            var foundAddonChange = false;
            var changes = new List<AutomaticSyncChange>();
            foreach (var change in pendingAutomaticChanges)
            {
                changes.Add(new AutomaticSyncChange(change.Key, change.Value));
            }
            foreach (var targetEntry in pendingAutomaticTargetChanges)
            {
                foreach (var change in targetEntry.Value)
                {
                    changes.Add(new AutomaticSyncChange(change.Key, change.Value));
                }
            }
            foreach (var change in changes)
            {
                var isAddonChange = false;
                foreach (var profile in GetSecondaryProfiles())
                {
                    var policy = profile.Resolve(settings);
                    var addonOptions = CreateSyncOptions(policy, CancellationToken.None);
                    addonOptions.Components = new List<SyncComponent> { SyncComponent.Addons };
                    if (SyncEngine.IsAutomaticChangeRelevant(primary, change.FullPath, addonOptions))
                    {
                        isAddonChange = true;
                        break;
                    }
                }
                if (!isAddonChange)
                {
                    return false;
                }
                foundAddonChange = true;
            }
            return foundAddonChange;
        }

        private bool HasPendingAutomaticWork()
        {
            return pendingAutomaticChanges.Count > 0
                || pendingAutomaticTargetChanges.Count > 0
                || automaticFullReconciliationQueued
                || pendingAutomaticFullReconciliationTargets.Count > 0;
        }

        private void ClearPendingAutomaticWork()
        {
            pendingAutomaticChanges.Clear();
            pendingAutomaticTargetChanges.Clear();
            pendingAutomaticFullReconciliationTargets.Clear();
            automaticErrorRetryAttempts.Clear();
            automaticFullReconciliationQueued = false;
        }

        private Dictionary<string, List<AutomaticSyncChange>> TakePendingAutomaticTargetChanges()
        {
            var result = new Dictionary<string, List<AutomaticSyncChange>>(StringComparer.OrdinalIgnoreCase);
            foreach (var targetEntry in pendingAutomaticTargetChanges)
            {
                var changes = new List<AutomaticSyncChange>();
                foreach (var change in targetEntry.Value)
                {
                    changes.Add(new AutomaticSyncChange(change.Key, change.Value));
                }
                result[targetEntry.Key] = changes;
            }
            pendingAutomaticTargetChanges.Clear();
            return result;
        }

        private void QueueAutomaticRetryForTarget(string targetPath, IEnumerable<AutomaticSyncChange> changes, bool fullReconciliation)
        {
            Dictionary<string, bool> targetChanges;
            if (!pendingAutomaticTargetChanges.TryGetValue(targetPath, out targetChanges))
            {
                targetChanges = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                pendingAutomaticTargetChanges[targetPath] = targetChanges;
            }
            foreach (var change in changes ?? new AutomaticSyncChange[0])
            {
                bool includeDirectoryContents;
                targetChanges.TryGetValue(change.FullPath, out includeDirectoryContents);
                targetChanges[change.FullPath] = includeDirectoryContents || change.IncludeDirectoryContents;
            }
            if (fullReconciliation)
            {
                pendingAutomaticFullReconciliationTargets.Add(targetPath);
            }
        }

        private int QueueAutomaticRetries(IEnumerable<AutomaticTargetOutcome> outcomes)
        {
            var nextDelay = 0;
            foreach (var outcome in outcomes)
            {
                if (outcome.Result.ComponentsDeferred > 0)
                {
                    automaticErrorRetryAttempts.Remove(outcome.TargetPath);
                    // Other components already completed; retain them only if errors also need retrying.
                    var retryChanges = outcome.FullReconciliation || outcome.Result.Errors > 0
                        ? outcome.Changes
                        : outcome.Result.DeferredAddonChanges;
                    QueueAutomaticRetryForTarget(outcome.TargetPath, retryChanges, outcome.FullReconciliation);
                    nextDelay = EarlierRetry(nextDelay, PendingTargetAddonRetryMilliseconds);
                    AddLog("Automatic sync will retry " + outcome.TargetPath + " after its NVDA add-on update finishes.");
                    continue;
                }
                if (outcome.Result.Errors > 0)
                {
                    int attempt;
                    automaticErrorRetryAttempts.TryGetValue(outcome.TargetPath, out attempt);
                    attempt++;
                    if (attempt <= MaximumAutomaticErrorRetries)
                    {
                        automaticErrorRetryAttempts[outcome.TargetPath] = attempt;
                        QueueAutomaticRetryForTarget(outcome.TargetPath, outcome.Changes, outcome.FullReconciliation);
                        var delay = GetAutomaticErrorRetryDelay(attempt);
                        nextDelay = EarlierRetry(nextDelay, delay);
                        AddLog("Automatic sync will retry " + outcome.TargetPath + " in " + (delay / 1000) + " seconds (attempt " + attempt + " of " + MaximumAutomaticErrorRetries + ").");
                    }
                    else
                    {
                        automaticErrorRetryAttempts.Remove(outcome.TargetPath);
                        AddLog("Automatic retry stopped for " + outcome.TargetPath + " after " + MaximumAutomaticErrorRetries + " unsuccessful attempts. A later source change or manual sync can try again.");
                    }
                    continue;
                }
                automaticErrorRetryAttempts.Remove(outcome.TargetPath);
            }
            return nextDelay;
        }

        private static int EarlierRetry(int currentDelay, int candidateDelay)
        {
            return currentDelay == 0 ? candidateDelay : Math.Min(currentDelay, candidateDelay);
        }

        private static int GetAutomaticErrorRetryDelay(int attempt)
        {
            switch (attempt)
            {
                case 1: return 2000;
                case 2: return 4000;
                case 3: return 8000;
                case 4: return 16000;
                default: return 30000;
            }
        }

        private void ScheduleAutomaticSync(int intervalMilliseconds)
        {
            if (!settings.AutoSync)
            {
                return;
            }
            syncDebounceTimer.Stop();
            syncDebounceTimer.Interval = intervalMilliseconds;
            syncDebounceTimer.Start();
        }

        private void OnAvailabilityTimerTick(object sender, EventArgs e)
        {
            if (!settings.AutoSync || syncing)
            {
                return;
            }
            var currentlyUnavailable = GetUnavailableSecondaryFolders();
            var reconnected = false;
            foreach (var secondary in unavailableSecondaryFolders)
            {
                if (!currentlyUnavailable.Contains(secondary))
                {
                    reconnected = true;
                    break;
                }
            }
            UpdateUnavailableSecondaryFolders(currentlyUnavailable, true);
            if (reconnected)
            {
                SyncNow("Reconnected secondary folder available");
            }
        }

        private void ScheduleUpdateChecks()
        {
            updateCheckTimer.Stop();
            var frequency = AppSettings.NormalizeUpdateCheckFrequency(settings.UpdateCheckFrequency);
            if (string.Equals(frequency, "Never", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (string.Equals(frequency, "Startup", StringComparison.OrdinalIgnoreCase))
            {
                updateCheckTimer.Interval = 30000;
            }
            else if (string.Equals(frequency, "Hourly", StringComparison.OrdinalIgnoreCase))
            {
                updateCheckTimer.Interval = 60 * 60 * 1000;
            }
            else
            {
                updateCheckTimer.Interval = 24 * 60 * 60 * 1000;
            }
            updateCheckTimer.Start();
        }

        private void OnUpdateCheckTimerTick(object sender, EventArgs e)
        {
            var frequency = AppSettings.NormalizeUpdateCheckFrequency(settings.UpdateCheckFrequency);
            if (string.Equals(frequency, "Startup", StringComparison.OrdinalIgnoreCase))
            {
                updateCheckTimer.Stop();
            }
            CheckForUpdatesAutomatically();
        }

        private void CheckForUpdatesAutomatically()
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }
            BeginInvoke(new Action(delegate
            {
                if (IsDisposed)
                {
                    return;
                }
                UpdateService.CheckForUpdatesAutomatic(this, Program.Version, delegate { Close(); }, settings.InstallUpdatesSilently);
            }));
        }

        private HashSet<string> GetUnavailableSecondaryFolders()
        {
            var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var secondary in GetSecondaryFolders())
            {
                if (string.IsNullOrWhiteSpace(secondary))
                {
                    continue;
                }
                var root = Path.GetPathRoot(secondary);
                if (!string.IsNullOrWhiteSpace(root) && !Directory.Exists(root))
                {
                    unavailable.Add(secondary);
                    continue;
                }
                if (!Directory.Exists(secondary))
                {
                    var parent = Path.GetDirectoryName(secondary);
                    if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                    {
                        unavailable.Add(secondary);
                    }
                }
            }
            return unavailable;
        }

        private bool RefreshUnavailableSecondaryFolders(bool notify)
        {
            return UpdateUnavailableSecondaryFolders(GetUnavailableSecondaryFolders(), notify);
        }

        private bool UpdateUnavailableSecondaryFolders(HashSet<string> currentlyUnavailable, bool notify)
        {
            var newlyUnavailable = false;
            foreach (var secondary in currentlyUnavailable)
            {
                if (!unavailableSecondaryFolders.Contains(secondary))
                {
                    newlyUnavailable = true;
                    break;
                }
            }
            unavailableSecondaryFolders.Clear();
            unavailableSecondaryFolders.UnionWith(currentlyUnavailable);
            if (notify && newlyUnavailable)
            {
                soundService.SecondaryUnavailable(settings.PlayStatusSounds);
            }
            return newlyUnavailable;
        }

        private void BrowseForPrimary()
        {
            var selected = BrowseFolder(GetPrimaryFolder(), "Choose primary NVDA folder");
            if (selected != null)
            {
                SetPrimaryFolder(ResolveFolderForUi(selected, "Primary folder", true));
                SaveSettingsFromControls();
                ConfigureWatcher();
            }
        }

        private void AddSecondary()
        {
            if (secondaryListBox.Items.Count >= MaxSecondaryFolders)
            {
                MessageBox.Show(this, "You can add up to five secondary folders.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var selected = BrowseFolder("", "Choose secondary NVDA folder");
            if (selected != null)
            {
                secondaryListBox.Items.Add(SecondaryFolderProfile.FromPath(ResolveFolderForUi(selected, "Secondary folder", false)));
                SaveSettingsFromControls();
            }
        }

        private void EditSecondary()
        {
            if (secondaryListBox.SelectedIndex < 0)
            {
                return;
            }
            var current = Convert.ToString(secondaryListBox.SelectedItem);
            var selected = BrowseFolder(current, "Choose secondary NVDA folder");
            if (selected != null)
            {
                secondaryListBox.Items[secondaryListBox.SelectedIndex] = ResolveFolderForUi(selected, "Secondary folder", false);
                SaveSettingsFromControls();
            }
        }


        private void OpenSecondaryProperties()
        {
            if (secondaryListBox.SelectedIndex < 0)
            {
                return;
            }
            var profile = secondaryListBox.SelectedItem as SecondaryFolderProfile;
            if (profile == null)
            {
                profile = SecondaryFolderProfile.FromPath(Convert.ToString(secondaryListBox.SelectedItem));
                secondaryListBox.Items[secondaryListBox.SelectedIndex] = profile;
            }
            using (var dialog = new SecondaryFolderPropertiesForm(profile, settings))
            {
                dialog.ShowDialog(this);
            }
            profile.Normalize();
            var index = secondaryListBox.SelectedIndex;
            secondaryListBox.Items[index] = profile;
            secondaryListBox.SelectedIndex = index;
            SaveSettingsFromControls();
        }

        private void OpenSynthCleanup()
        {
            using (var dialog = new SynthCleanupForm(GetPrimaryFolder(), GetSecondaryFolders(), () => syncing, AddLog,
                () => settings.AutoSync))
            {
                dialog.ShowDialog(this);
            }
        }

        private void OpenIniSectionManager()
        {
            using (var dialog = new IniSectionManagerForm(settings, GetPrimaryFolder(), "nvda.ini", "NVDA.ini Section Cleanup"))
            {
                dialog.ShowDialog(this);
            }
        }

        private void OpenGestureSectionManager()
        {
            using (var dialog = new IniSectionManagerForm(settings, GetPrimaryFolder(), "gestures.ini", "Gestures.ini Section Cleanup"))
            {
                dialog.ShowDialog(this);
            }
        }

        private void OpenSpeechDictionaryManager()
        {
            using (var dialog = new SpeechDictionaryManagerForm(settings, GetPrimaryFolder()))
            {
                dialog.ShowDialog(this);
            }
        }

        private void OpenPendingAddonWork()
        {
            using (var dialog = new PendingAddonWorkForm(settings, GetPrimaryFolder()))
            {
                dialog.ShowDialog(this);
            }
        }

        private void ResolvePrimaryFolder()
        {
            var value = GetPrimaryFolder();
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }
            try
            {
                var resolved = SyncEngine.ResolveNvdaConfigDirectory(value, "Primary folder", true);
                if (!string.Equals(value, resolved, StringComparison.OrdinalIgnoreCase))
                {
                    SetPrimaryFolder(resolved);
                    AddLog("Resolved primary to " + resolved);
                }
            }
            catch (Exception ex)
            {
                AddLog("Could not resolve primary folder: " + ex.Message);
            }
        }

        private string ResolveFolderForUi(string selected, string label, bool mustExist)
        {
            try
            {
                var resolved = SyncEngine.ResolveNvdaConfigDirectory(selected, label, mustExist);
                if (!string.Equals(selected, resolved, StringComparison.OrdinalIgnoreCase))
                {
                    AddLog("Resolved " + label.ToLowerInvariant() + " to " + resolved);
                }
                return resolved;
            }
            catch (Exception ex)
            {
                AddLog("Could not resolve " + label.ToLowerInvariant() + ": " + ex.Message);
                return selected;
            }
        }

        private void RemoveSecondary()
        {
            if (secondaryListBox.SelectedIndex < 0)
            {
                return;
            }
            var index = secondaryListBox.SelectedIndex;
            secondaryListBox.Items.RemoveAt(index);
            if (secondaryListBox.Items.Count > 0)
            {
                secondaryListBox.SelectedIndex = Math.Min(index, secondaryListBox.Items.Count - 1);
            }
            SaveSettingsFromControls();
        }

        private string BrowseFolder(string initialPath, string description)
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = description;
                dialog.ShowNewFolderButton = true;
                if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
                {
                    dialog.SelectedPath = initialPath;
                }
                return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
            }
        }

        private void ValidateSettings()
        {
            logTextBox.Clear();
            try
            {
                SyncEngine.ResolveNvdaConfigDirectory(GetPrimaryFolder(), "Primary folder", true);
                var profiles = GetSecondaryProfiles();
                if (profiles.Count == 0)
                {
                    throw new InvalidOperationException("Add at least one secondary folder.");
                }
                var hasWork = false;
                var needsProgramSource = false;
                foreach (var profile in profiles)
                {
                    var policy = profile.Resolve(settings);
                    if (!policy.HasWork)
                    {
                        throw new InvalidOperationException("Choose at least one sync option for " + profile.Path + ".");
                    }
                    hasWork = true;
                    SyncEngine.ResolveNvdaConfigDirectory(policy.Path, "Secondary folder", false);
                    if (policy.SyncNvdaProgramFiles)
                    {
                        needsProgramSource = true;
                        PortableNvdaUpdateService.ResolvePortableRoot(policy.Path, false);
                    }
                }
                if (!hasWork)
                {
                    throw new InvalidOperationException("Choose at least one component or portable program-file update to sync.");
                }
                if (needsProgramSource)
                {
                    PortableNvdaUpdateService.DetectInstalledNvdaProgramFolder();
                }
                AddLog("Settings look usable.");
            }
            catch (Exception ex)
            {
                AddLog("Validation failed: " + ex.Message);
            }
        }
        private void FocusLog()
        {
            if (IsDisposed || !IsHandleCreated || !logTextBox.CanFocus || logTextBox.Focused)
            {
                return;
            }
            logTextBox.Focus();
            logTextBox.SelectionStart = logTextBox.TextLength;
            logTextBox.SelectionLength = 0;
        }

        private static bool RecoveryInProgress()
        {
            return Application.OpenForms.OfType<SynthRecoveryForm>().Any(form => form.IsRestoring);
        }

        private async void SyncNow(
            string reason,
            bool automaticRequest = false,
            List<AutomaticSyncChange> automaticChanges = null,
            bool fullConfigReconciliation = false,
            Dictionary<string, List<AutomaticSyncChange>> automaticTargetChanges = null,
            HashSet<string> fullConfigReconciliationTargets = null)
        {
            if (RecoveryInProgress())
            {
                AddLog("Finish restoring items before syncing.");
                return;
            }
            if (syncing)
            {
                AddLog("Sync already running.");
                if (!automaticRequest)
                {
                    FocusLog();
                }
                return;
            }
            syncing = true;
            syncButton.Enabled = false;
            cancelButton.Enabled = true;
            SetStatus("Syncing");
            AddLog(reason + ".");
            var syncStopwatch = Stopwatch.StartNew();
            ResolvePrimaryFolder();
            var primary = SyncEngine.ResolveNvdaConfigDirectory(GetPrimaryFolder(), "Primary folder", true);
            var policies = new List<SecondaryFolderPolicy>();
            foreach (var profile in GetSecondaryProfiles())
            {
                var policy = profile.Resolve(settings);
                policy.Path = SyncEngine.ResolveNvdaConfigDirectory(policy.Path, "Secondary folder", false);
                if (policy.HasWork)
                {
                    policies.Add(policy);
                }
            }
            if (policies.Count == 0)
            {
                AddLog("Choose at least one component or portable program-file update to sync.");
                FocusLog();
                syncing = false;
                syncButton.Enabled = true;
                cancelButton.Enabled = false;
                SetStatus("Ready");
                return;
            }
            var cancellation = new CancellationTokenSource();
            syncCancellation = cancellation;
            var automaticOutcomes = new List<AutomaticTargetOutcome>();
            var automaticRetryDelay = 0;
            var completedNormally = false;
            var completedWithUnavailableTarget = false;
            try
            {
                if (!automaticRequest)
                {
                    SaveSettingsFromControls();
                }
                soundService.SyncStarted(settings.PlayStatusSounds);
                var result = await Task.Factory.StartNew(
                    delegate
                    {
                        var total = new SyncResult();
                        foreach (var policy in policies)
                        {
                            cancellation.Token.ThrowIfCancellationRequested();
                            if (policy.Components != null && policy.Components.Count > 0)
                            {
                                var syncOptions = CreateSyncOptions(policy, cancellation.Token);
                                var policyChanges = MergeAutomaticChangesForTarget(automaticChanges, automaticTargetChanges, policy.Path);
                                var policyFullReconciliation = fullConfigReconciliation
                                    || (fullConfigReconciliationTargets != null && fullConfigReconciliationTargets.Contains(policy.Path));
                                if (automaticRequest && !policyFullReconciliation && policyChanges.Count == 0)
                                {
                                    continue;
                                }
                                var configResult = automaticRequest && !policyFullReconciliation
                                    ? syncEngine.SyncChanged(primary, new[] { policy.Path }, syncOptions, policyChanges)
                                    : syncEngine.Sync(primary, new[] { policy.Path }, syncOptions);
                                AddSyncResult(total, configResult);
                                if (automaticRequest)
                                {
                                    automaticOutcomes.Add(new AutomaticTargetOutcome(policy.Path, policyChanges, policyFullReconciliation, configResult));
                                }
                            }
                            if (!automaticRequest && policy.SyncNvdaProgramFiles)
                            {
                                var programResult = PortableNvdaUpdateService.UpdateTarget(PortableNvdaUpdateService.DetectInstalledNvdaProgramFolder(), policy.Path, policy.CreateProgramBackups, cancellation.Token);
                                total.ComponentsSynced += programResult.TargetsUpdated;
                                total.FilesCopied += programResult.FilesAdded + programResult.FilesReplaced;
                                total.FilesSkipped += programResult.FilesSkipped;
                                total.ItemsIgnored += programResult.PathsExcluded;
                                total.ItemsDeleted += programResult.FilesDeleted + programResult.DirectoriesDeleted;
                                total.UnavailableTargets += programResult.UnavailableTargets;
                                total.Errors += programResult.Errors;
                            }
                        }
                        return total;
                    },
                    cancellation.Token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                );
                AddLog(string.Format(
                    "Finished. Components {0}, deferred {1}, copied {2}, skipped {3}, ignored {4}, deleted {5}, unavailable {6}, errors {7}. Time taken {8}.",
                    result.ComponentsSynced,
                    result.ComponentsDeferred,
                    result.FilesCopied,
                    result.FilesSkipped,
                    result.ItemsIgnored,
                    result.ItemsDeleted,
                    result.UnavailableTargets,
                    result.Errors,
                    FormatDuration(syncStopwatch.Elapsed)
                ));
                if (result.ComponentsDeferred != 0)
                {
                    AddLog("Add-on sync was deferred; other selected components were still processed. Review the preceding Deferred Add-ons entry for the exact folder, marker, or state value. Restart the NVDA copy for the named folder to finish genuine pending work; if the same item remains, include this log in a support report.");
                }
                if (automaticRequest)
                {
                    automaticRetryDelay = QueueAutomaticRetries(automaticOutcomes);
                }
                if (result.Errors != 0)
                {
                    SetStatus("Finished with errors");
                }
                else if (result.ComponentsDeferred != 0)
                {
                    SetStatus("Waiting for NVDA");
                }
                else if (result.UnavailableTargets != 0)
                {
                    SetStatus("Waiting for drive");
                }
                else
                {
                    SetStatus("Ready");
                }
                completedNormally = true;
                completedWithUnavailableTarget = result.UnavailableTargets != 0;
            }
            catch (OperationCanceledException)
            {
                AddLog("Cancelled.");
                SetStatus("Cancelled");
            }
            catch (Exception ex)
            {
                AddLog("Sync failed: " + ex.Message);
                SetStatus("Sync failed");
            }
            finally
            {
                syncButton.Enabled = true;
                cancelButton.Enabled = false;
                if (syncCancellation == cancellation)
                {
                    syncCancellation = null;
                }
                cancellation.Dispose();
                syncing = false;
                var newlyUnavailable = RefreshUnavailableSecondaryFolders(false);
                if (completedNormally)
                {
                    if (completedWithUnavailableTarget && newlyUnavailable)
                    {
                        soundService.SecondaryUnavailable(settings.PlayStatusSounds);
                    }
                    else
                    {
                        soundService.SyncCompleted(settings.PlayStatusSounds);
                    }
                }
                if (HasPendingAutomaticWork() && settings.AutoSync)
                {
                    var hasNewAllTargetWork = pendingAutomaticChanges.Count > 0 || automaticFullReconciliationQueued;
                    ScheduleAutomaticSync(hasNewAllTargetWork || automaticRetryDelay == 0
                        ? PrimaryChangeSettleMilliseconds
                        : automaticRetryDelay);
                }
            }
        }

        private static List<AutomaticSyncChange> MergeAutomaticChangesForTarget(
            IEnumerable<AutomaticSyncChange> allTargetChanges,
            Dictionary<string, List<AutomaticSyncChange>> targetChanges,
            string targetPath)
        {
            var merged = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in allTargetChanges ?? new AutomaticSyncChange[0])
            {
                merged[change.FullPath] = change.IncludeDirectoryContents;
            }
            List<AutomaticSyncChange> targetSpecificChanges;
            if (targetChanges != null && targetChanges.TryGetValue(targetPath, out targetSpecificChanges))
            {
                foreach (var change in targetSpecificChanges)
                {
                    bool includeDirectoryContents;
                    merged.TryGetValue(change.FullPath, out includeDirectoryContents);
                    merged[change.FullPath] = includeDirectoryContents || change.IncludeDirectoryContents;
                }
            }
            var result = new List<AutomaticSyncChange>();
            foreach (var change in merged)
            {
                result.Add(new AutomaticSyncChange(change.Key, change.Value));
            }
            return result;
        }

        private sealed class AutomaticTargetOutcome
        {
            public string TargetPath { get; private set; }
            public List<AutomaticSyncChange> Changes { get; private set; }
            public bool FullReconciliation { get; private set; }
            public SyncResult Result { get; private set; }

            public AutomaticTargetOutcome(string targetPath, List<AutomaticSyncChange> changes, bool fullReconciliation, SyncResult result)
            {
                TargetPath = targetPath;
                Changes = changes;
                FullReconciliation = fullReconciliation;
                Result = result;
            }
        }

        private static SyncOptions CreateSyncOptions(SecondaryFolderPolicy policy, CancellationToken cancellationToken)
        {
            return new SyncOptions
            {
                DeleteStaleItems = policy.DeleteStaleItems,
                ExcludePythonCache = policy.ExcludePythonCache,
                ExcludeLogFiles = policy.ExcludeLogFiles,
                AddonMode = policy.AddonMode,
                Components = policy.Components,
                CancellationToken = cancellationToken
            };
        }

        private static void AddSyncResult(SyncResult total, SyncResult addition)
        {
            total.ComponentsSynced += addition.ComponentsSynced;
            total.ComponentsDeferred += addition.ComponentsDeferred;
            total.FilesCopied += addition.FilesCopied;
            total.FilesSkipped += addition.FilesSkipped;
            total.ItemsDeleted += addition.ItemsDeleted;
            total.ItemsIgnored += addition.ItemsIgnored;
            total.UnavailableTargets += addition.UnavailableTargets;
            total.Errors += addition.Errors;
        }

        private static string FormatDuration(TimeSpan duration)
        {
            if (duration.TotalHours >= 1)
            {
                return string.Format("{0:0}:{1:00}:{2:00}", Math.Floor(duration.TotalHours), duration.Minutes, duration.Seconds);
            }
            if (duration.TotalMinutes >= 1)
            {
                return string.Format("{0:0} min {1:00} sec", Math.Floor(duration.TotalMinutes), duration.Seconds);
            }
            return string.Format("{0:0.0} sec", duration.TotalSeconds);
        }
        private void CancelSync()
        {
            var cancellation = syncCancellation;
            if (cancellation != null && !cancellation.IsCancellationRequested)
            {
                AddLog("Cancelling current operation...");
                SetStatus("Cancelling");
                cancellation.Cancel();
            }
        }

        private void OpenPreferences()
        {
            var dialog = new PreferencesForm(settings, delegate
            {
                settings.Save();
                if (settings.RunAtStartup != lastStartupRegistrationSetting)
                {
                    ApplyStartupRegistration(true);
                    lastStartupRegistrationSetting = settings.RunAtStartup;
                }
                ConfigureWatcher();
                ScheduleUpdateChecks();
                ConfigureGlobalHotkeys();
            });
            openPreferencesDialog = dialog;
            try
            {
                dialog.ShowDialog(this);
            }
            finally
            {
                openPreferencesDialog = null;
                dialog.Dispose();
            }
        }

        private void AddLog(string message)
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action<string>(AddLog), message);
                }
                catch
                {
                }
                return;
            }
            logTextBox.AppendLogLine(message);
            if (settings.WriteLogFile)
            {
                AppendLogFile(message);
            }
        }

        private void SaveLogAs()
        {
            using (var dialog = new SaveFileDialog())
            {
                dialog.Title = "Save NVDA Sync log";
                dialog.Filter = "Text files (*.txt)|*.txt|Log files (*.log)|*.log|All files (*.*)|*.*";
                dialog.FileName = "NVDASync-log.txt";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                File.WriteAllText(dialog.FileName, logTextBox.Text);
                AddLog("Saved log to " + dialog.FileName);
                FocusLog();
            }
        }

        private void ExportAddonPack()
        {
            try
            {
                ResolvePrimaryFolder();
                var primary = SyncEngine.ResolveNvdaConfigDirectory(GetPrimaryFolder(), "Primary folder", true);
                using (var dialog = new SaveFileDialog())
                {
                    dialog.Title = "Export add-on pack";
                    dialog.Filter = "NVDA Sync add-on packs (*.json)|*.json|All files (*.*)|*.*";
                    dialog.FileName = "NVDASync-addon-pack.json";
                    if (dialog.ShowDialog(this) != DialogResult.OK)
                    {
                        return;
                    }
                    AddonPackService.ExportPackFile(primary, dialog.FileName);
                    AddLog("Add-on pack export complete.");
                    FocusLog();
                }
            }
            catch (Exception ex)
            {
                AddLog("Add-on pack export failed: " + ex.Message);
                FocusLog();
            }
        }

        private async void InstallLocalAddons()
        {
            if (RecoveryInProgress())
            {
                AddLog("Finish restoring items before installing add-ons.");
                return;
            }
            if (syncing)
            {
                AddLog("Sync already running.");
                FocusLog();
                return;
            }
            var secondaries = GetSecondaryFolders();
            if (secondaries.Count == 0)
            {
                AddLog("Add at least one secondary folder before installing local add-ons.");
                FocusLog();
                return;
            }
            var source = BrowseFolder("", "Choose folder containing NVDA add-ons");
            if (source == null)
            {
                return;
            }
            var confirmation = MessageBox.Show(
                this,
                "Install valid add-ons from:" + Environment.NewLine + source + Environment.NewLine + Environment.NewLine +
                "Targets: configured secondary folders only." + Environment.NewLine +
                "Existing add-ons with the same manifest name will be replaced.",
                "Install local add-ons",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question);
            if (confirmation != DialogResult.OK)
            {
                return;
            }

            syncing = true;
            syncButton.Enabled = false;
            cancelButton.Enabled = true;
            SetStatus("Installing add-ons");
            AddLog("Installing local add-ons.");
            var installStopwatch = Stopwatch.StartNew();
            var cancellation = new CancellationTokenSource();
            syncCancellation = cancellation;
            var excludePythonCache = settings.ExcludePythonCache;
            try
            {
                var result = await Task.Factory.StartNew(
                    delegate
                    {
                        return AddonPackService.InstallFromDirectory(source, secondaries, excludePythonCache, cancellation.Token);
                    },
                    cancellation.Token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                );
                AddLog(string.Format(
                    "Finished installing add-ons. Found {0}, installed {1}, skipped {2}, targets {3}, copied {4}, ignored {5}, unavailable {6}, errors {7}. Time taken {8}.",
                    result.AddonsFound,
                    result.AddonsInstalled,
                    result.AddonsSkipped,
                    result.TargetsUpdated,
                    result.FilesCopied,
                    result.ItemsIgnored,
                    result.UnavailableTargets,
                    result.Errors,
                    FormatDuration(installStopwatch.Elapsed)
                ));
                SetStatus(result.Errors == 0 ? "Ready" : "Finished with errors");
            }
            catch (OperationCanceledException)
            {
                AddLog("Add-on install cancelled.");
                SetStatus("Cancelled");
            }
            catch (Exception ex)
            {
                AddLog("Add-on install failed: " + ex.Message);
                SetStatus("Install failed");
            }
            finally
            {
                syncButton.Enabled = true;
                cancelButton.Enabled = false;
                if (syncCancellation == cancellation)
                {
                    syncCancellation = null;
                }
                cancellation.Dispose();
                syncing = false;
                FocusLog();
            }
        }

        private void CheckForUpdates()
        {
            UpdateService.CheckForUpdates(this, Program.Version, delegate { Close(); });
        }

        private void ApplyStartupRegistration(bool showErrors)
        {
            try
            {
                StartupRegistration.SetEnabled(settings.RunAtStartup);
            }
            catch (Exception ex)
            {
                if (showErrors)
                {
                    MessageBox.Show(this, "Could not update the Windows startup entry." + Environment.NewLine + Environment.NewLine + ex.Message, "NVDA Sync startup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        internal static void AppendLogFile(string message)
        {
            try
            {
                var logFolder = Path.Combine(AppSettings.AppFolder, "Logs");
                Directory.CreateDirectory(logFolder);
                var logPath = Path.Combine(logFolder, "NVDASync.log");
                RotateLogIfNeeded(logPath);
                File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd ") + message + Environment.NewLine);
            }
            catch
            {
            }
        }

        internal static void AppendMainLog(string message)
        {
            var handler = MainWindowLogMessage;
            if (handler != null)
            {
                handler(message);
                return;
            }
            var settings = AppSettings.Load();
            if (settings.WriteLogFile)
            {
                AppendLogFile(message);
            }
        }

        private static void RotateLogIfNeeded(string logPath)
        {
            try
            {
                if (!File.Exists(logPath))
                {
                    return;
                }
                var info = new FileInfo(logPath);
                if (info.Length < 1024 * 1024)
                {
                    return;
                }
                var oldPath = Path.Combine(Path.GetDirectoryName(logPath), "NVDASync.old.log");
                if (File.Exists(oldPath))
                {
                    File.Delete(oldPath);
                }
                File.Move(logPath, oldPath);
            }
            catch
            {
            }
        }

        private void SetStatus(string status)
        {
            currentStatus = status;
            if (trayIcon != null)
            {
                trayIcon.Text = BuildTrayText(status);
            }
        }

        private static string BuildTrayText(string status)
        {
            var text = Program.ProductName + ": " + status;
            return text.Length <= 63 ? text : text.Substring(0, 63);
        }

        private void ShowMainWindow()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void ToggleMainWindow()
        {
            if (Visible && WindowState != FormWindowState.Minimized)
            {
                Hide();
                return;
            }
            ShowMainWindow();
        }

        private void ConfigureGlobalHotkeys()
        {
            ConfigureGlobalHotkey(
                ShowHideHotkeyId,
                settings.EnableGlobalHotkey,
                settings.ShowHideHotkey,
                "Global show/hide hotkey",
                ref configuredGlobalHotkey,
                ref globalHotkeyRegistered);
            ConfigureGlobalHotkey(
                ToggleSyncHotkeyId,
                settings.EnableToggleSyncHotkey,
                settings.ToggleSyncHotkey,
                "Global toggle sync hotkey",
                ref configuredToggleSyncHotkey,
                ref toggleSyncHotkeyRegistered);
        }

        private void ConfigureGlobalHotkey(int id, bool enabled, string hotkey, string description, ref string configured, ref bool registered)
        {
            var requested = enabled ? (hotkey ?? string.Empty).Trim() : string.Empty;
            if (string.Equals(requested, configured, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (registered && IsHandleCreated)
            {
                GlobalHotkeyNativeMethods.UnregisterHotKey(Handle, id);
            }
            registered = false;
            configured = requested;
            if (requested.Length == 0)
            {
                return;
            }

            GlobalHotkeyDefinition definition;
            if (!GlobalHotkeyDefinition.TryParse(requested, out definition))
            {
                AddLog(description + " is invalid and was not registered: " + requested + ".");
                return;
            }
            registered = GlobalHotkeyNativeMethods.RegisterHotKey(
                Handle,
                id,
                definition.Modifiers | GlobalHotkeyModifiers.NoRepeat,
                definition.Key);
            AddLog(registered
                ? description + " registered: " + requested + "."
                : description + " is unavailable and was not registered: " + requested + ".");
        }

        private void UnregisterGlobalHotkeys()
        {
            if (IsHandleCreated)
            {
                if (globalHotkeyRegistered) GlobalHotkeyNativeMethods.UnregisterHotKey(Handle, ShowHideHotkeyId);
                if (toggleSyncHotkeyRegistered) GlobalHotkeyNativeMethods.UnregisterHotKey(Handle, ToggleSyncHotkeyId);
            }
            globalHotkeyRegistered = false;
            toggleSyncHotkeyRegistered = false;
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == GlobalHotkeyNativeMethods.HotkeyMessage && message.WParam.ToInt32() == ShowHideHotkeyId)
            {
                ToggleMainWindow();
                return;
            }
            if (message.Msg == GlobalHotkeyNativeMethods.HotkeyMessage && message.WParam.ToInt32() == ToggleSyncHotkeyId)
            {
                ToggleAutomaticSync();
                return;
            }
            base.WndProc(ref message);
        }

        private void ToggleAutomaticSync()
        {
            if (RecoveryInProgress())
            {
                AddLog("Finish restoring items before enabling automatic sync.");
                return;
            }
            settings.AutoSync = !settings.AutoSync;
            settings.Save();
            if (openPreferencesDialog != null && !openPreferencesDialog.IsDisposed)
            {
                openPreferencesDialog.SetAutoSyncChecked(settings.AutoSync);
            }
            ConfigureWatcher();
            AddLog("Automatic sync " + (settings.AutoSync ? "enabled" : "disabled") + " by global hotkey.");
        }

        private void OpenManual()
        {
            var manual = Path.Combine(AppSettings.AppFolder, "Manual.html");
            if (!File.Exists(manual))
            {
                MessageBox.Show(this, "Manual.html was not found beside the app.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            System.Diagnostics.Process.Start(manual);
        }

        private void ShowAbout()
        {
            MessageBox.Show(
                this,
                Program.ProductName + " " + Program.Version + Environment.NewLine +
                "Author: " + Program.Author + Environment.NewLine +
                "License: MIT" + Environment.NewLine +
                UpdateService.ProjectUrl,
                "About NVDA Sync",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
    }
}
