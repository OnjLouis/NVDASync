# NVDA Sync

A small portable Windows utility for mirroring selected NVDA components from one primary NVDA folder to up to five secondary NVDA folders.

The intended use is to keep a main installed NVDA profile and one or more portable NVDA copies aligned without manually copying add-ons, gestures, dictionaries, profiles, or other configuration files every time.

## Behaviour

- One primary folder pushes to up to five secondary folders, with optional per-folder overrides.
- Settings are stored beside the app in `Settings\settings.json`.
- Keep the complete NVDA Sync folder in a location your Windows account can write to, such as `%LOCALAPPDATA%\Programs\NVDASync`, Documents, or a portable drive. Do not place this portable build under `Program Files`; normal use and signed updates do not require administrator privileges.
- Folder pickers accept an NVDA folder, portable NVDA folder, NVDA configuration folder, or known component folder.
- The primary folder is shown read-only and can be chosen with Browse or found with Detect.
- Supported components are add-ons, input gestures through `gestures.ini`, `nvda.ini`, speech dictionaries, configuration profiles with `profileTriggers.ini`, other root configuration files, other root configuration folders, and optional portable NVDA program-file updates.
- Add-ons are selected by default; add-on sync can copy all add-ons, update only add-ons already present in a secondary, or be disabled per target. Potentially machine-specific configuration is opt-in.
- Python cache files and log files are excluded by default.
- Transient Chrome/WebView-style cache and session files created by add-ons are skipped so locked browser-profile files do not create noisy sync failures. Incomplete `.part`, `.partial`, `.tmp`, and `.crdownload` files and the NVDA profile's top-level `updates` download folder are also excluded.
- Auto-sync watches the primary folder and mirrors only the changed files or renamed folders after the source settles. It ignores excluded logs, Python caches, browser caches, in-progress add-on voice downloads, and NVDA's local add-on-store data without scanning unrelated components or updating portable program files. If Windows reports that watcher events were lost during exceptional churn, the app performs one full configuration reconciliation. Add-on installation and removal transactions are deferred until NVDA completes them on restart, so temporary transaction folders are never mirrored or held open. Completed downloaded voices sync after their installer moves them into the final location. Deferred secondary folders retain their exact queued changes, and temporary copy failures use bounded exact-path retries rather than rescanning the profile.
- Unavailable removable-drive secondary folders are skipped without interrupting the user. Their return is checked at a configurable interval from 1 to 1440 minutes, defaulting to 60 minutes, and a sync runs only after a folder becomes available again.
- Manual sync is available from the main window or tray menu.
- Normal GUI launches are single-instance across NVDA Sync copies: same-folder launches show the running copy, and different-folder launches close the older copy before the new one starts.
- Folders, Add-ons, Options, and Help menus provide keyboard-first access to folder management, cleanup, add-on pack export, local add-on install, pending add-on work review, Preferences, updates, project links, contact, donate, and About.
- Under Folders, Clean up INI sections and voice data, review saved synthesizer settings and recognised Dengjen or Orpheus Reborn data folders separately. Nothing is preselected. NVDA Sync keeps the original INI and moves checked folders into recovery outside the profile.
- The `nvda.ini` cleanup tool lists top-level sections in a chosen NVDA data folder and can delete, copy, or move them into a configured secondary folder, keeping nested subsections with their parent. Scan for possible leftovers compares configured copies and explains matches and unavailable locations. It clears all checks and never assumes an unknown section can be removed.
- Restore individual synthesizer settings and voice folders from dated recovery folders with automatic sync off. Existing items are skipped and the backup stays intact. Older backups support individual voice folders only.
- Root folders named Backup or Backups stay local during configuration sync, stale cleanup and portable program updates. Nested add-on folders are unaffected.
- The `gestures.ini` cleanup tool uses the same workflow for input gesture sections, preserving raw gesture lines such as `None = kb:h` and comma-separated bindings.
- Both section cleanup tools include primary, secondary, and custom location choices, a dedicated list of sections checked for the pending operation, and a read-only preview for the selected section.
- Existing INI files are backed up before cleanup writes, and live NVDA profile edits warn before proceeding because NVDA can overwrite external edits from memory.
- Section cleanup logs requested section changes, NVDA close and reopen activity, backup creation, file sizes before and after edits, and line counts removed.
- The speech dictionary entry manager can sync one dictionary file, import a received `.dic` file into a chosen NVDA folder and inferred dictionary location, or delete, copy, and move selected dictionary entries between NVDA folders while preserving NVDA's dictionary format.
- Existing speech dictionaries are backed up before dictionary-entry writes, and live NVDA profile edits warn before proceeding for dictionary files too.
- Add-on pack export writes readable JSON metadata for installed add-ons from the primary folder.
- Local add-on install copies valid unpacked add-on folders and `.nvda-addon` archives into configured secondary folders only.
- Pending add-on work review explains the exact `addonsState.json` entries and transaction paths blocking synchronization. It can clear only removal entries proven stale, backs up the state file first, and preserves genuine or uncertain pending operations.
- Preferences applies changes live and contains sync component choices, stale deletion, Python cache exclusion, log-file exclusion, optional rolling file logging, auto-sync, an unavailable-folder retry interval, Windows startup, start-minimized behavior, update checks, optional status sounds, and optional global hotkeys for show/hide and automatic-sync control.
- Factory status sounds are embedded in the app and restored to `sounds` when needed. A matching WAV file in `Settings\sounds` overrides an individual factory sound without changing the others.
- Optional stale-item deletion makes selected secondary components match the primary exactly. Existing-add-ons-only mode updates matching add-ons without adding new ones or removing target-only add-ons.
- NVDA's add-on transaction state and temporary `.pendingInstall` or `.delete` paths are installation-local and are never copied between NVDA folders. A pending transaction defers only Add-ons while other selected components continue, and the log names the affected folder, add-ons, markers, and state entries.
- Folder validation prevents syncing a folder into itself or into a child/parent folder. Portable program-file updates compare before writing, create optional ZIP backups beside the portable folder, exclude user content from backups, refuse installed NVDA targets, and refuse portable copies that are currently running.
- Portable updates include systemConfig add-ons but skip their `.cache` folders, linked folders and restricted systemConfig folders on both sides. Skipped folders are logged and left out of program backups and stale-file cleanup.
- Command-line switches support closing, showing, syncing the running app, one-shot syncs, component selection, and cache handling.
- The main window shows a visible log for the current run. New messages preserve your reading position and selection, and background synchronization does not move keyboard focus into the log. Control+End moves to the latest entries. Rolling file logging to `Logs\NVDASync.log` is optional and off by default; Options > Save log saves the visible log to a chosen file.
- GitHub release update checks and self-updates use `https://github.com/OnjLouis/NVDASync`. Update packages are signed and rejected before extraction if the signature or advertised version is invalid.
- Automatic update checks default to startup for new users and can be set to never, startup, hourly, or daily, with optional silent install when a release ZIP is available.

## Keyboard

- `F1`: open the manual.
- `Shift+F1`: check for updates.
- `Ctrl+F1`: open the GitHub project page.
- `Ctrl+,`: open Preferences.
- User-assigned global hotkey: show or hide the main window from any application when enabled.
- User-assigned global hotkey: turn automatic synchronization on or off without disabling manual Sync now commands.
- `Alt+D`: detect the primary NVDA folder from likely user-profile locations.
- `Alt+A`: open the Add-ons menu.
- `Enter`: open properties for the selected secondary folder.
- `Delete`: remove the selected secondary folder when the secondary list has focus.
- `Escape`: hide to the notification area.

## Command line

- `--show`
- `--close`
- `--sync-running`
- `--startup-minimized`
- `--sync`
- `--primary <folder>`
- `--secondary <folder>`
- `--component <id>`
- `--all-components`
- `--export-addon-pack <file>`
- `--install-addons <folder>`
- `--delete-stale`
- `--no-delete-stale`
- `--exclude-python-cache`
- `--include-python-cache`
- `--exclude-log-files`
- `--include-log-files`
- `--save`
- `--apply-update`
- `--version`
- `--help`

## Build

Run:

```powershell
powershell -ExecutionPolicy Bypass -File .\Build.ps1
```

The portable app and the flat, backward-compatible `NVDASync.zip` updater package are written beneath the selected output folder. Release builds pass a private RSA key to `-SigningKeyPath`; the private key is never stored in the repository or package.
