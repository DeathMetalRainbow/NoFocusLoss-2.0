using Microsoft.Win32;
using SharpestInjector;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Serialization;

namespace NoFocusLossGUI
{
    public partial class MainWindow : Window
    {
        private const string StartupRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupRegistryValue = "NoFocusLoss";
        private const int MaximumActivityEntries = 500;

        private readonly string _baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
        private readonly string _settingsDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NoFocusLoss");
        private string SettingsFilePath { get { return Path.Combine(_settingsDirectory, "settings.xml"); } }

        private UserSettings _settings = new UserSettings();
        private DispatcherTimer _refreshTimer;
        private System.Windows.Forms.NotifyIcon _trayIcon;
        private bool _loadingSettings;
        private bool _refreshInProgress;
        private bool _closing;
        private readonly Dictionary<int, DateTime> _autoInjectAttempts = new Dictionary<int, DateTime>();
        private PeFile _dll32;
        private PeFile _dll64;
        private TaskCompletionSource<bool> _modalTcs;

        public ObservableCollection<ProcessRow> ProcessRows { get; private set; }
        public ObservableCollection<ApplicationProfile> Profiles { get; private set; }
        public ObservableCollection<ActivityLogEntry> ActivityEntries { get; private set; }

        public MainWindow()
        {
            InitializeComponent();

            ProcessRows = new ObservableCollection<ProcessRow>();
            Profiles = new ObservableCollection<ApplicationProfile>();
            ActivityEntries = new ObservableCollection<ActivityLogEntry>();
            DataContext = this;

            _refreshTimer = new DispatcherTimer();
            _refreshTimer.Interval = TimeSpan.FromSeconds(5);
            _refreshTimer.Tick += RefreshTimer_Tick;
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            LoadSettings();
            ApplySettingsToControls();
            LoadCollectionsFromSettings();
            SettingsPathText.Text = "Settings and local history: " + _settingsDirectory;
            CreateTrayIcon();
            ConfigureRefreshTimer();
            await RefreshProcessesAsync(true);
        }

        private void LoadSettings()
        {
            try
            {
                _settings = SettingsStore.Load(SettingsFilePath) ?? new UserSettings();
            }
            catch (Exception ex)
            {
                _settings = new UserSettings();
                FooterStatus.Text = "Could not load settings: " + ex.Message;
            }
        }

        private void ApplySettingsToControls()
        {
            _loadingSettings = true;
            ConfirmBeforeInjectCheckBox.IsChecked = _settings.ConfirmBeforeInject;
            KeepHistoryCheckBox.IsChecked = _settings.KeepActivityHistory;
            MinimizeToTrayCheckBox.IsChecked = _settings.MinimizeToTray;
            StartWithWindowsCheckBox.IsChecked = _settings.StartWithWindows;
            AutoRefreshCheckBox.IsChecked = _settings.AutoRefresh;
            _loadingSettings = false;
        }

        private void LoadCollectionsFromSettings()
        {
            Profiles.Clear();
            foreach (ApplicationProfile profile in _settings.Profiles ?? new List<ApplicationProfile>())
            {
                if (profile != null && !String.IsNullOrWhiteSpace(profile.ExecutablePath))
                    Profiles.Add(profile);
            }

            ActivityEntries.Clear();
            if (_settings.KeepActivityHistory && _settings.Activity != null)
            {
                foreach (ActivityLogEntry entry in _settings.Activity.OrderByDescending(x => x.Timestamp).Take(MaximumActivityEntries))
                    ActivityEntries.Add(entry);
            }
        }

        private void SaveSettings()
        {
            _settings.Profiles = Profiles.ToList();
            _settings.KeepActivityHistory = KeepHistoryCheckBox.IsChecked == true;
            _settings.ConfirmBeforeInject = ConfirmBeforeInjectCheckBox.IsChecked == true;
            _settings.MinimizeToTray = MinimizeToTrayCheckBox.IsChecked == true;
            _settings.StartWithWindows = StartWithWindowsCheckBox.IsChecked == true;
            _settings.AutoRefresh = AutoRefreshCheckBox.IsChecked == true;
            _settings.Activity = _settings.KeepActivityHistory
                ? ActivityEntries.Take(MaximumActivityEntries).ToList()
                : new List<ActivityLogEntry>();

            try
            {
                SettingsStore.Save(SettingsFilePath, _settings);
            }
            catch (Exception ex)
            {
                FooterStatus.Text = "Could not save settings: " + ex.Message;
            }
        }

        private void CreateTrayIcon()
        {
            if (_trayIcon != null)
                return;

            _trayIcon = new System.Windows.Forms.NotifyIcon();
            try
            {
                var resourceInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Resources/app.ico"));
                if (resourceInfo != null)
                {
                    using (Stream iconStream = resourceInfo.Stream)
                    {
                        _trayIcon.Icon = new System.Drawing.Icon(iconStream);
                    }
                }
                else
                {
                    _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName)
                        ?? System.Drawing.SystemIcons.Application;
                }
            }
            catch
            {
                _trayIcon.Icon = System.Drawing.SystemIcons.Application;
            }

            _trayIcon.Text = "NoFocusLoss 2.0";
            _trayIcon.Visible = false;
            _trayIcon.DoubleClick += delegate { RestoreFromTray(); };

            var menu = new System.Windows.Forms.ContextMenuStrip();
            var openItem = new System.Windows.Forms.ToolStripMenuItem("Open NoFocusLoss");
            openItem.Click += delegate { RestoreFromTray(); };
            var refreshItem = new System.Windows.Forms.ToolStripMenuItem("Refresh process list");
            refreshItem.Click += async delegate { RestoreFromTray(); await RefreshProcessesAsync(true); };
            var exitItem = new System.Windows.Forms.ToolStripMenuItem("Exit");
            exitItem.Click += delegate { _closing = true; Close(); };
            menu.Items.Add(openItem);
            menu.Items.Add(refreshItem);
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(exitItem);
            _trayIcon.ContextMenuStrip = menu;
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            if (_trayIcon != null)
                _trayIcon.Visible = false;
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Minimized && _settings.MinimizeToTray && _trayIcon != null)
            {
                Hide();
                _trayIcon.Visible = true;
                _trayIcon.ShowBalloonTip(1200, "NoFocusLoss", "The utility is still running in the system tray.", System.Windows.Forms.ToolTipIcon.Info);
            }
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            _closing = true;
            if (_modalTcs != null)
                _modalTcs.TrySetResult(false);
            SaveSettings();
            if (_refreshTimer != null)
                _refreshTimer.Stop();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
        }

        private void ConfigureRefreshTimer()
        {
            bool hasAutomaticProfiles = Profiles.Any(x => x.AutoInject);
            if (_settings.AutoRefresh || hasAutomaticProfiles)
            {
                if (!_refreshTimer.IsEnabled)
                    _refreshTimer.Start();
            }
            else
            {
                _refreshTimer.Stop();
            }
        }

        private async void RefreshTimer_Tick(object sender, EventArgs e)
        {
            await RefreshProcessesAsync(true);
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshProcessesAsync(true);
        }

        private async Task RefreshProcessesAsync(bool allowAutoInjection)
        {
            if (_refreshInProgress || _closing)
                return;

            _refreshInProgress = true;
            RefreshButton.IsEnabled = false;
            HeaderStatus.Text = "Scanning…";
            FooterStatus.Text = "Scanning visible processes…";

            int? previouslySelectedId = (ProcessesGrid.SelectedItem as ProcessRow)?.ProcessId;

            try
            {
                List<ProcessRow> found = await Task.Run(() => ScanVisibleProcesses());
                ProcessRows.Clear();
                foreach (ProcessRow row in found)
                    ProcessRows.Add(row);

                ProcessCountText.Text = ProcessRows.Count + (ProcessRows.Count == 1 ? " visible process" : " visible processes");
                SessionCount.Text = ProcessRows.Count(x => x.IsInjected) + (ProcessRows.Count(x => x.IsInjected) == 1 ? " session" : " sessions");

                if (previouslySelectedId.HasValue)
                    ProcessesGrid.SelectedItem = ProcessRows.FirstOrDefault(x => x.ProcessId == previouslySelectedId.Value);

                UpdateSelectedProcessPanel();
                HeaderStatus.Text = "Ready";
                FooterStatus.Text = "Process list updated at " + DateTime.Now.ToString("HH:mm:ss");

                if (allowAutoInjection)
                {
                    await ApplyAutomaticProfilesAsync();
                    int activeSessions = ProcessRows.Count(x => x.IsInjected);
                    SessionCount.Text = activeSessions + (activeSessions == 1 ? " session" : " sessions");
                }
            }
            catch (Exception ex)
            {
                HeaderStatus.Text = "Scan error";
                FooterStatus.Text = "Process scan failed: " + ex.Message;
            }
            finally
            {
                RefreshButton.IsEnabled = true;
                _refreshInProgress = false;
            }
        }

        private List<ProcessRow> ScanVisibleProcesses()
        {
            var rows = new List<ProcessRow>();
            var iconCache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
            int ownProcessId = Process.GetCurrentProcess().Id;

            foreach (Process process in Process.GetProcesses())
            {
                try
                {
                    if (process.Id == ownProcessId)
                        continue;

                    string processName = process.ProcessName;
                    if (process.MainWindowHandle == IntPtr.Zero)
                        continue;

                    ProcessInfo info = Injector.GetProcessInfo(process);
                    if (info == null || info.Modules == null || info.Modules.Count == 0)
                        continue;

                    ModuleInfo mainModule = info.Modules.Values.FirstOrDefault(m =>
                        String.Equals(Path.GetFileName(m.Path), processName + ".exe", StringComparison.OrdinalIgnoreCase));
                    string executablePath = mainModule != null ? mainModule.Path : null;
                    if (String.IsNullOrWhiteSpace(executablePath))
                        executablePath = info.Modules.Values.Select(m => m.Path).FirstOrDefault();

                    string fileName = String.IsNullOrWhiteSpace(executablePath)
                        ? processName + ".exe"
                        : Path.GetFileName(executablePath);

                    info.FileName = fileName;
                    bool injected = info.Modules.Values.Any(m =>
                    {
                        string moduleName = Path.GetFileName(m.Path);
                        return String.Equals(moduleName, "NoFocusLoss.dll", StringComparison.OrdinalIgnoreCase)
                            || String.Equals(moduleName, "NoFocusLoss64.dll", StringComparison.OrdinalIgnoreCase);
                    });

                    ImageSource appIcon;
                    string iconKey = executablePath ?? String.Empty;
                    if (!iconCache.TryGetValue(iconKey, out appIcon))
                    {
                        appIcon = ExtractProcessIcon(executablePath);
                        iconCache[iconKey] = appIcon;
                    }

                    rows.Add(new ProcessRow
                    {
                        ProcessId = process.Id,
                        ProcessName = processName,
                        ExecutablePath = executablePath ?? String.Empty,
                        FileName = fileName,
                        WindowTitle = info.WindowTitle ?? String.Empty,
                        AppIcon = appIcon,
                        Is64Bit = info.Is64Bit,
                        IsInjected = injected,
                        NativeInfo = info
                    });
                }
                catch
                {
                    // Access-denied, exited and protected processes are skipped individually.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return rows.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static ImageSource ExtractProcessIcon(string executablePath)
        {
            try
            {
                if (!String.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath))
                {
                    using (System.Drawing.Icon icon = System.Drawing.Icon.ExtractAssociatedIcon(executablePath))
                    {
                        if (icon != null)
                        {
                            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                                icon.Handle,
                                Int32Rect.Empty,
                                BitmapSizeOptions.FromEmptyOptions());
                            source.Freeze();
                            return source;
                        }
                    }
                }
            }
            catch
            {
                // Ignore access errors and fall back to default system icon.
            }

            try
            {
                using (System.Drawing.Icon fallback = (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone())
                {
                    BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                        fallback.Handle,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                    return source;
                }
            }
            catch
            {
                return null;
            }
        }

        private async Task ApplyAutomaticProfilesAsync()
        {
            List<ProcessRow> candidates = ProcessRows.Where(x => !x.IsInjected && HasAutomaticProfile(x)).ToList();
            foreach (ProcessRow row in candidates)
            {
                DateTime lastAttempt;
                if (_autoInjectAttempts.TryGetValue(row.ProcessId, out lastAttempt)
                    && DateTime.UtcNow - lastAttempt < TimeSpan.FromSeconds(60))
                    continue;

                _autoInjectAttempts[row.ProcessId] = DateTime.UtcNow;
                await InjectProcessAsync(row, true);
            }
        }

        private bool HasAutomaticProfile(ProcessRow row)
        {
            if (String.IsNullOrWhiteSpace(row.ExecutablePath))
                return false;

            foreach (ApplicationProfile profile in Profiles)
            {
                if (!profile.AutoInject || String.IsNullOrWhiteSpace(profile.ExecutablePath))
                    continue;
                try
                {
                    if (String.Equals(Path.GetFullPath(profile.ExecutablePath), Path.GetFullPath(row.ExecutablePath), StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch
                {
                    // Ignore malformed or obsolete profile paths.
                }
            }
            return false;
        }

        private async void ActionButton_Click(object sender, RoutedEventArgs e)
        {
            ProcessRow selected = ProcessesGrid.SelectedItem as ProcessRow;
            if (selected == null)
                return;

            if (selected.IsInjected)
                await UnloadProcessAsync(selected);
            else
                await InjectProcessAsync(selected, false);
        }

        private async Task InjectProcessAsync(ProcessRow row, bool automatic)
        {
            if (row == null || row.NativeInfo == null)
                return;

            if (!automatic && _settings.ConfirmBeforeInject)
            {
                string message = "Inject NoFocusLoss into " + row.DisplayName + "?\n\n"
                    + "Process: " + row.FileName + " (PID " + row.ProcessId + ")\n\n"
                    + "DLL injection can crash or hang the target application. Do not use with multiplayer or anti-cheat protected games.";
                if (!await ShowConfirmDialogAsync("Confirm DLL injection", message, "Inject DLL", "Cancel", DialogTone.Warning))
                {
                    AddActivity(row.DisplayName, row.ProcessId, "Injection", "Cancelled", "User cancelled the operation.");
                    return;
                }
            }

            ActionButton.IsEnabled = false;
            HeaderStatus.Text = automatic ? "Auto-injecting…" : "Injecting…";
            FooterStatus.Text = "Injecting into " + row.FileName + "…";

            try
            {
                PeFile dll = GetDllForArchitecture(row.Is64Bit);
                IntPtr result = await Task.Run(() => Injector.Inject(row.NativeInfo, dll));
                if (result == IntPtr.Zero)
                {
                    AddActivity(row.DisplayName, row.ProcessId, automatic ? "Automatic injection" : "Injection", "Failed", "The injector returned a null module handle. The target may deny access or reject the DLL.");
                    HeaderStatus.Text = "Injection failed";
                    FooterStatus.Text = "Injection failed for " + row.FileName + ".";
                }
                else
                {
                    row.IsInjected = true;
                    AddActivity(row.DisplayName, row.ProcessId, automatic ? "Automatic injection" : "Injection", "Success", "NoFocusLoss DLL loaded.");
                    HeaderStatus.Text = "Injected";
                    FooterStatus.Text = "NoFocusLoss loaded into " + row.FileName + ".";
                }
            }
            catch (Exception ex)
            {
                AddActivity(row.DisplayName, row.ProcessId, automatic ? "Automatic injection" : "Injection", "Error", ex.Message);
                HeaderStatus.Text = "Injection error";
                FooterStatus.Text = ex.Message;
                if (!automatic)
                    await ShowInfoDialogAsync("Injection failed", "The DLL could not be injected.\n\n" + ex.Message, DialogTone.Error);
            }
            finally
            {
                ActionButton.IsEnabled = ProcessesGrid.SelectedItem is ProcessRow;
                UpdateSelectedProcessPanel();
                SaveSettings();
            }
        }

        private async Task UnloadProcessAsync(ProcessRow row)
        {
            if (row == null || row.NativeInfo == null)
                return;

            if (!await ShowConfirmDialogAsync("Confirm unload", "Unload NoFocusLoss from " + row.DisplayName + "?", "Unload DLL", "Cancel", DialogTone.Danger))
                return;

            ActionButton.IsEnabled = false;
            HeaderStatus.Text = "Unloading…";
            FooterStatus.Text = "Unloading from " + row.FileName + "…";

            try
            {
                PeFile dll = GetDllForArchitecture(row.Is64Bit);
                bool success = await Task.Run(() => Injector.Unload(row.NativeInfo, dll));
                if (success)
                {
                    row.IsInjected = false;
                    AddActivity(row.DisplayName, row.ProcessId, "Unload", "Success", "NoFocusLoss DLL unloaded.");
                    HeaderStatus.Text = "Unloaded";
                    FooterStatus.Text = "NoFocusLoss unloaded from " + row.FileName + ".";
                }
                else
                {
                    AddActivity(row.DisplayName, row.ProcessId, "Unload", "Failed", "The injector could not unload the DLL.");
                    HeaderStatus.Text = "Unload failed";
                    FooterStatus.Text = "Could not unload NoFocusLoss from " + row.FileName + ".";
                }
            }
            catch (Exception ex)
            {
                AddActivity(row.DisplayName, row.ProcessId, "Unload", "Error", ex.Message);
                HeaderStatus.Text = "Unload error";
                FooterStatus.Text = ex.Message;
                await ShowInfoDialogAsync("Unload failed", "The DLL could not be unloaded.\n\n" + ex.Message, DialogTone.Error);
            }
            finally
            {
                ActionButton.IsEnabled = ProcessesGrid.SelectedItem is ProcessRow;
                UpdateSelectedProcessPanel();
                SaveSettings();
            }
        }

        private PeFile GetDllForArchitecture(bool is64Bit)
        {
            if (is64Bit)
            {
                string path = Path.Combine(_baseDirectory, "NoFocusLoss64.dll");
                if (!File.Exists(path))
                    throw new FileNotFoundException("The 64-bit NoFocusLoss DLL was not found beside the application.", path);
                if (_dll64 == null)
                    _dll64 = PeFile.Parse(path);
                return _dll64;
            }
            else
            {
                string path = Path.Combine(_baseDirectory, "NoFocusLoss.dll");
                if (!File.Exists(path))
                    throw new FileNotFoundException("The 32-bit NoFocusLoss DLL was not found beside the application.", path);
                if (_dll32 == null)
                    _dll32 = PeFile.Parse(path);
                return _dll32;
            }
        }

        private void ProcessesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateSelectedProcessPanel();
        }

        private void UpdateSelectedProcessPanel()
        {
            ProcessRow row = ProcessesGrid.SelectedItem as ProcessRow;
            if (row == null)
            {
                SelectedProcessText.Text = "Select an application from the list.";
                SelectedProcessDetails.Text = String.Empty;
                ActionButton.Content = "Inject DLL";
                ActionButton.Style = (Style)FindResource("PrimaryButton");
                ActionButton.IsEnabled = false;
                return;
            }

            SelectedProcessText.Text = row.DisplayName;
            SelectedProcessDetails.Text = row.FileName + "  |  PID " + row.ProcessId + "  |  " + row.Architecture;
            ActionButton.Content = row.IsInjected ? "Unload DLL" : "Inject DLL";
            ActionButton.Style = (Style)FindResource(row.IsInjected ? "DangerButton" : "PrimaryButton");
            ActionButton.IsEnabled = true;
        }

        private void AddActivity(string application, int processId, string action, string result, string details)
        {
            var entry = new ActivityLogEntry
            {
                Timestamp = DateTime.Now,
                TimeText = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Application = application,
                ProcessId = processId,
                Action = action,
                Result = result,
                Details = details
            };
            ActivityEntries.Insert(0, entry);
            while (ActivityEntries.Count > MaximumActivityEntries)
                ActivityEntries.RemoveAt(ActivityEntries.Count - 1);
            SaveSettings();
        }

        private async void AddProfileButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select an application executable",
                Filter = "Applications (*.exe)|*.exe",
                CheckFileExists = true,
                Multiselect = false
            };

            if (dialog.ShowDialog(this) != true)
                return;

            string path = Path.GetFullPath(dialog.FileName);
            if (Profiles.Any(x => String.Equals(x.ExecutablePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                await ShowInfoDialogAsync("Profile already exists", "This application is already in your profiles.", DialogTone.Info);
                return;
            }

            Profiles.Add(new ApplicationProfile
            {
                DisplayName = Path.GetFileNameWithoutExtension(path),
                ExecutablePath = path,
                AutoInject = false
            });
            SaveSettings();
            ConfigureRefreshTimer();
            FooterStatus.Text = "Application profile added: " + Path.GetFileName(path);
        }

        private void RemoveProfileButton_Click(object sender, RoutedEventArgs e)
        {
            ApplicationProfile selected = ProfilesGrid.SelectedItem as ApplicationProfile;
            if (selected == null)
                return;

            Profiles.Remove(selected);
            SaveSettings();
            ConfigureRefreshTimer();
            FooterStatus.Text = "Application profile removed.";
        }

        private async void ProfileAutoInject_Click(object sender, RoutedEventArgs e)
        {
            CheckBox checkBox = sender as CheckBox;
            ApplicationProfile profile = checkBox == null ? null : checkBox.DataContext as ApplicationProfile;
            if (profile == null)
                return;

            if (checkBox.IsChecked == true)
            {
                bool confirmed = await ShowConfirmDialogAsync(
                    "Enable automatic injection",
                    "Automatically inject NoFocusLoss whenever this executable is detected?\n\n"
                    + "This skips the normal per-injection confirmation. Use this only for a game you have already tested and trust.",
                    "Enable",
                    "Cancel",
                    DialogTone.Warning);
                if (!confirmed)
                {
                    profile.AutoInject = false;
                    checkBox.IsChecked = false;
                }
                else
                {
                    profile.AutoInject = true;
                }
            }
            else
            {
                profile.AutoInject = false;
            }

            SaveSettings();
            ConfigureRefreshTimer();
        }

        private async void ExportActivityButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export activity history",
                Filter = "CSV file (*.csv)|*.csv",
                FileName = "NoFocusLoss-activity.csv",
                AddExtension = true,
                DefaultExt = ".csv"
            };

            if (dialog.ShowDialog(this) != true)
                return;

            try
            {
                var builder = new StringBuilder();
                builder.AppendLine("Time,Application,ProcessId,Action,Result,Details");
                foreach (ActivityLogEntry item in ActivityEntries)
                {
                    builder.AppendLine(String.Join(",", new[]
                    {
                        Csv(item.TimeText), Csv(item.Application), Csv(item.ProcessId.ToString()),
                        Csv(item.Action), Csv(item.Result), Csv(item.Details)
                    }));
                }
                File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
                FooterStatus.Text = "Activity exported to " + dialog.FileName;
            }
            catch (Exception ex)
            {
                await ShowInfoDialogAsync("Export failed", "Could not export the activity history.\n\n" + ex.Message, DialogTone.Error);
            }
        }

        private static string Csv(string value)
        {
            string safe = value ?? String.Empty;
            return "\"" + safe.Replace("\"", "\"\"") + "\"";
        }

        private async void ClearActivityButton_Click(object sender, RoutedEventArgs e)
        {
            if (ActivityEntries.Count == 0)
                return;
            if (!await ShowConfirmDialogAsync("Clear activity history", "Clear all locally stored activity entries?", "Clear history", "Cancel", DialogTone.Danger))
                return;

            ActivityEntries.Clear();
            SaveSettings();
            FooterStatus.Text = "Activity history cleared.";
        }

        private void SettingsCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings)
                return;

            _settings.ConfirmBeforeInject = ConfirmBeforeInjectCheckBox.IsChecked == true;
            _settings.KeepActivityHistory = KeepHistoryCheckBox.IsChecked == true;
            _settings.MinimizeToTray = MinimizeToTrayCheckBox.IsChecked == true;
            _settings.StartWithWindows = StartWithWindowsCheckBox.IsChecked == true;
            _settings.AutoRefresh = AutoRefreshCheckBox.IsChecked == true;

            try
            {
                SetStartupRegistration(_settings.StartWithWindows);
            }
            catch (Exception ex)
            {
                _loadingSettings = true;
                StartWithWindowsCheckBox.IsChecked = false;
                _loadingSettings = false;
                _settings.StartWithWindows = false;
                FooterStatus.Text = "Could not update Windows startup: " + ex.Message;
            }

            SaveSettings();
            ConfigureRefreshTimer();
        }

        private void SetStartupRegistration(bool enabled)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(StartupRegistryPath))
            {
                if (key == null)
                    throw new InvalidOperationException("The Windows startup registry key could not be opened.");

                if (enabled)
                {
                    string executable = Process.GetCurrentProcess().MainModule.FileName;
                    key.SetValue(StartupRegistryValue, "\"" + executable + "\"");
                }
                else if (key.GetValue(StartupRegistryValue) != null)
                {
                    key.DeleteValue(StartupRegistryValue, false);
                }
            }
        }

        private enum DialogTone
        {
            Info,
            Warning,
            Danger,
            Error
        }

        private Task<bool> ShowConfirmDialogAsync(string title, string message, string primaryText, string secondaryText, DialogTone tone)
        {
            return ShowModalInternalAsync(title, message, primaryText, secondaryText, tone);
        }

        private Task<bool> ShowInfoDialogAsync(string title, string message, DialogTone tone)
        {
            return ShowModalInternalAsync(title, message, "OK", null, tone);
        }

        private Task<bool> ShowModalInternalAsync(string title, string message, string primaryText, string secondaryText, DialogTone tone)
        {
            if (_modalTcs != null)
                _modalTcs.TrySetResult(false);

            ModalTitleText.Text = title;
            ModalMessageText.Text = message;
            ModalPrimaryButton.Content = primaryText;

            if (String.IsNullOrEmpty(secondaryText))
            {
                ModalSecondaryButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                ModalSecondaryButton.Content = secondaryText;
                ModalSecondaryButton.Visibility = Visibility.Visible;
            }

            switch (tone)
            {
                case DialogTone.Warning:
                    ModalIconBadge.Background = new SolidColorBrush(Color.FromRgb(0x3B, 0x2E, 0x17));
                    ModalIconText.Foreground = new SolidColorBrush(Color.FromRgb(0xF7, 0xC8, 0x5C));
                    ModalIconText.Text = "⚠";
                    ModalPrimaryButton.Style = (Style)FindResource("PrimaryButton");
                    break;
                case DialogTone.Danger:
                case DialogTone.Error:
                    ModalIconBadge.Background = new SolidColorBrush(Color.FromRgb(0x3F, 0x1D, 0x24));
                    ModalIconText.Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0x74, 0x80));
                    ModalIconText.Text = tone == DialogTone.Error ? "✕" : "⚠";
                    ModalPrimaryButton.Style = (Style)FindResource("DangerButton");
                    break;
                default:
                    ModalIconBadge.Background = new SolidColorBrush(Color.FromRgb(0x18, 0x33, 0x52));
                    ModalIconText.Foreground = new SolidColorBrush(Color.FromRgb(0x6C, 0xB4, 0xFF));
                    ModalIconText.Text = "ⓘ";
                    ModalPrimaryButton.Style = (Style)FindResource("PrimaryButton");
                    break;
            }

            _modalTcs = new TaskCompletionSource<bool>();
            ModalOverlay.Visibility = Visibility.Visible;
            ModalPrimaryButton.Focus();
            return _modalTcs.Task;
        }

        private void CompleteModal(bool result)
        {
            ModalOverlay.Visibility = Visibility.Collapsed;
            TaskCompletionSource<bool> tcs = _modalTcs;
            _modalTcs = null;
            if (tcs != null)
                tcs.TrySetResult(result);
        }

        private void ModalPrimaryButton_Click(object sender, RoutedEventArgs e)
        {
            CompleteModal(true);
        }

        private void ModalSecondaryButton_Click(object sender, RoutedEventArgs e)
        {
            CompleteModal(false);
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (ModalOverlay.Visibility != Visibility.Visible)
                return;

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CompleteModal(false);
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CompleteModal(true);
            }
        }

        private void NavOverview_Click(object sender, RoutedEventArgs e) { SetPage("Overview"); }
        private void NavApplications_Click(object sender, RoutedEventArgs e) { SetPage("Applications"); }
        private void NavActivity_Click(object sender, RoutedEventArgs e) { SetPage("Activity"); }
        private void NavSettings_Click(object sender, RoutedEventArgs e) { SetPage("Settings"); }
        private void NavAbout_Click(object sender, RoutedEventArgs e) { SetPage("About"); }

        private void SetPage(string page)
        {
            OverviewPage.Visibility = page == "Overview" ? Visibility.Visible : Visibility.Collapsed;
            ApplicationsPage.Visibility = page == "Applications" ? Visibility.Visible : Visibility.Collapsed;
            ActivityPage.Visibility = page == "Activity" ? Visibility.Visible : Visibility.Collapsed;
            SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
            AboutPage.Visibility = page == "About" ? Visibility.Visible : Visibility.Collapsed;

            NavOverview.Tag = page == "Overview" ? "Selected" : null;
            NavApplications.Tag = page == "Applications" ? "Selected" : null;
            NavActivity.Tag = page == "Activity" ? "Selected" : null;
            NavSettings.Tag = page == "Settings" ? "Selected" : null;
            NavAbout.Tag = page == "About" ? "Selected" : null;

            switch (page)
            {
                case "Applications":
                    PageTitle.Text = "Applications";
                    PageSubtitle.Text = "Save game profiles and choose which applications may be handled automatically.";
                    break;
                case "Activity":
                    PageTitle.Text = "Activity log";
                    PageSubtitle.Text = "Review local injection, unload and diagnostic events.";
                    break;
                case "Settings":
                    PageTitle.Text = "Settings";
                    PageSubtitle.Text = "Control startup, confirmations, process refresh and local history.";
                    break;
                case "About":
                    PageTitle.Text = "About";
                    PageSubtitle.Text = "Version information and safety notes.";
                    break;
                default:
                    PageTitle.Text = "Overview";
                    PageSubtitle.Text = "Manage applications that need to keep running when unfocused.";
                    break;
            }
        }
    }

    public class ProcessRow : INotifyPropertyChanged
    {
        private bool _isInjected;

        public int ProcessId { get; set; }
        public string ProcessName { get; set; }
        public string FileName { get; set; }
        public string ExecutablePath { get; set; }
        public string WindowTitle { get; set; }
        public ImageSource AppIcon { get; set; }
        public bool Is64Bit { get; set; }
        public ProcessInfo NativeInfo { get; set; }

        public bool IsInjected
        {
            get { return _isInjected; }
            set
            {
                if (_isInjected == value)
                    return;
                _isInjected = value;
                OnPropertyChanged("IsInjected");
                OnPropertyChanged("StatusText");
                OnPropertyChanged("StatusDotBrush");
                OnPropertyChanged("StatusTextBrush");
            }
        }

        public string DisplayName { get { return String.IsNullOrWhiteSpace(WindowTitle) ? FileName : WindowTitle; } }
        public string Architecture { get { return Is64Bit ? "64-bit" : "32-bit"; } }
        public string StatusText { get { return IsInjected ? "Injected" : "Not active"; } }
        public System.Windows.Media.Brush StatusDotBrush { get { return IsInjected ? System.Windows.Media.Brushes.LimeGreen : System.Windows.Media.Brushes.Gray; } }
        public System.Windows.Media.Brush StatusTextBrush { get { return IsInjected ? System.Windows.Media.Brushes.LightGreen : System.Windows.Media.Brushes.LightGray; } }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged(string propertyName)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null)
                handler(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    public class ApplicationProfile
    {
        public string DisplayName { get; set; }
        public string ExecutablePath { get; set; }
        public bool AutoInject { get; set; }
    }

    public class ActivityLogEntry
    {
        public DateTime Timestamp { get; set; }
        public string TimeText { get; set; }
        public string Application { get; set; }
        public int ProcessId { get; set; }
        public string Action { get; set; }
        public string Result { get; set; }
        public string Details { get; set; }
    }

    public class UserSettings
    {
        public bool ConfirmBeforeInject { get; set; }
        public bool KeepActivityHistory { get; set; }
        public bool MinimizeToTray { get; set; }
        public bool StartWithWindows { get; set; }
        public bool AutoRefresh { get; set; }
        public List<ApplicationProfile> Profiles { get; set; }
        public List<ActivityLogEntry> Activity { get; set; }

        public UserSettings()
        {
            ConfirmBeforeInject = true;
            KeepActivityHistory = true;
            MinimizeToTray = false;
            StartWithWindows = false;
            AutoRefresh = false;
            Profiles = new List<ApplicationProfile>();
            Activity = new List<ActivityLogEntry>();
        }
    }

    internal static class SettingsStore
    {
        public static UserSettings Load(string path)
        {
            if (!File.Exists(path))
                return new UserSettings();

            var serializer = new XmlSerializer(typeof(UserSettings));
            using (FileStream stream = File.OpenRead(path))
                return (UserSettings)serializer.Deserialize(stream);
        }

        public static void Save(string path, UserSettings settings)
        {
            string directory = Path.GetDirectoryName(path);
            if (!Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            string temporaryPath = path + ".tmp";
            var serializer = new XmlSerializer(typeof(UserSettings));
            using (FileStream stream = File.Create(temporaryPath))
                serializer.Serialize(stream, settings);

            if (File.Exists(path))
                File.Copy(temporaryPath, path, true);
            else
                File.Move(temporaryPath, path);

            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}
