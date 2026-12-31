using Microsoft.Win32;
using SharpestInjector;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
        private const double MinZoom = 0.80;
        private const double MaxZoom = 1.50;
        private const double ZoomStep = 0.05;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly string _baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
        private readonly string _settingsDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NoFocusLoss");
        private string SettingsFilePath { get { return Path.Combine(_settingsDirectory, "settings.xml"); } }

        private UserSettings _settings = new UserSettings();
        private DispatcherTimer _refreshTimer;
        private System.Windows.Forms.NotifyIcon _trayIcon;
        private bool _loadingSettings;
        private bool _updatingDetailToggle;
        private bool _refreshInProgress;
        private bool _closing;
        private bool _forceExit;
        private bool _trayBalloonShown;
        private bool _closePromptOpen;
        private double _uiZoom = 1.0;
        private string _lastStatusMessage = "Ready";
        private readonly Dictionary<int, DateTime> _autoInjectAttempts = new Dictionary<int, DateTime>();
        private List<ProcessRow> _allProcesses = new List<ProcessRow>();
        private PeFile _dll32;
        private PeFile _dll64;
        private TaskCompletionSource<ModalChoice> _modalTcs;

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

            if (System.Windows.Application.Current != null)
                System.Windows.Application.Current.SessionEnding += delegate { _forceExit = true; };
        }

        private void Window_SourceInitialized(object sender, EventArgs e)
        {
            EnableDarkTitleBar();
        }

        private void EnableDarkTitleBar()
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero)
                    return;

                int useDarkMode = 1;
                // DWMWA_USE_IMMERSIVE_DARK_MODE (20 on Win10 20H1+ / Win11, 19 on older Win10)
                if (DwmSetWindowAttribute(hwnd, 20, ref useDarkMode, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, 19, ref useDarkMode, sizeof(int));
            }
            catch
            {
                // Non-fatal on older Windows builds.
            }
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            LoadSettings();
            ApplySettingsToControls();
            LoadCollectionsFromSettings();
            ApplyUiZoom(_settings.UiZoom, false);
            SettingsPathText.Text = "Settings & history folder: " + _settingsDirectory;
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
                SetFooterStatus("Could not load settings: " + ex.Message);
            }
        }

        private void ApplySettingsToControls()
        {
            _loadingSettings = true;
            ConfirmBeforeInjectCheckBox.IsChecked = _settings.ConfirmBeforeInject;
            KeepHistoryCheckBox.IsChecked = _settings.KeepActivityHistory;
            MinimizeToTrayCheckBox.IsChecked = _settings.MinimizeToTray;
            CloseToTrayCheckBox.IsChecked = _settings.CloseToTray;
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
            if (sender == CloseToTrayCheckBox)
            {
                _settings.CloseToTray = CloseToTrayCheckBox.IsChecked == true;
                _settings.CloseActionPrompted = true;
            }
            _settings.CloseToTray = CloseToTrayCheckBox.IsChecked == true;
            _settings.StartWithWindows = StartWithWindowsCheckBox.IsChecked == true;
            _settings.AutoRefresh = AutoRefreshCheckBox.IsChecked == true;
            _settings.UiZoom = _uiZoom;
            _settings.Activity = _settings.KeepActivityHistory
                ? ActivityEntries.Take(MaximumActivityEntries).ToList()
                : new List<ActivityLogEntry>();

            try
            {
                SettingsStore.Save(SettingsFilePath, _settings);
            }
            catch (Exception ex)
            {
                SetFooterStatus("Could not save settings: " + ex.Message);
            }
        }

        private void SetFooterStatus(string statusMessage)
        {
            if (!String.IsNullOrWhiteSpace(statusMessage))
                _lastStatusMessage = statusMessage;

            int activeCount = _allProcesses.Count(x => x.IsInjected);
            FooterStatus.Text = activeCount + " active · " + _lastStatusMessage;
        }

        private void ApplyUiZoom(double targetZoom, bool persist)
        {
            double clamped = Math.Round(Math.Max(MinZoom, Math.Min(MaxZoom, targetZoom)), 2);
            if (clamped <= 0)
                clamped = 1.0;

            _uiZoom = clamped;
            if (UiZoomTransform != null)
            {
                UiZoomTransform.ScaleX = _uiZoom;
                UiZoomTransform.ScaleY = _uiZoom;
            }
            if (ZoomStatusText != null)
                ZoomStatusText.Text = Math.Round(_uiZoom * 100).ToString("0") + "%";

            if (persist)
                SaveSettings();
        }

        private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
                return;

            e.Handled = true;
            double delta = e.Delta > 0 ? ZoomStep : -ZoomStep;
            ApplyUiZoom(_uiZoom + delta, true);
        }

        private void ZoomStatusText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            ApplyUiZoom(1.0, true);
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

            _trayIcon.Text = "NoFocusLoss";
            _trayIcon.Visible = false;
            _trayIcon.DoubleClick += delegate { RestoreFromTray(); };

            var menu = new System.Windows.Forms.ContextMenuStrip();
            var openItem = new System.Windows.Forms.ToolStripMenuItem("Open NoFocusLoss");
            openItem.Click += delegate { RestoreFromTray(); };
            var refreshItem = new System.Windows.Forms.ToolStripMenuItem("Refresh process list");
            refreshItem.Click += async delegate { RestoreFromTray(); await RefreshProcessesAsync(true); };
            var exitItem = new System.Windows.Forms.ToolStripMenuItem("Exit");
            exitItem.Click += delegate { _forceExit = true; _closing = true; Close(); };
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

        private void HideToTray()
        {
            if (_trayIcon == null)
                CreateTrayIcon();

            Hide();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = true;
                if (!_trayBalloonShown)
                {
                    _trayBalloonShown = true;
                    _trayIcon.ShowBalloonTip(1200, "NoFocusLoss", "Still running in the system tray.", System.Windows.Forms.ToolTipIcon.Info);
                }
            }
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Minimized && _settings.MinimizeToTray)
                HideToTray();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (!_forceExit)
            {
                if (!_settings.CloseActionPrompted)
                {
                    e.Cancel = true;
                    if (!_closePromptOpen)
                        PromptFirstCloseActionAsync();
                    return;
                }

                if (_settings.CloseToTray)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
            }

            _closing = true;
            if (_modalTcs != null)
                _modalTcs.TrySetResult(ModalChoice.Cancel);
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

        private async void PromptFirstCloseActionAsync()
        {
            _closePromptOpen = true;
            try
            {
                ModalChoice choice = await ShowModalChoiceAsync(
                    "Minimize to system tray?",
                    "Do you want clicking Close (X) to minimize NoFocusLoss to the system tray, or exit the app completely?\n\nYou can change this anytime in Settings.",
                    "Minimize to tray",
                    "Exit app",
                    DialogTone.Info);

                if (choice == ModalChoice.Cancel)
                    return;

                bool minimizeOnClose = (choice == ModalChoice.Primary);
                _settings.CloseActionPrompted = true;
                _settings.CloseToTray = minimizeOnClose;

                _loadingSettings = true;
                CloseToTrayCheckBox.IsChecked = minimizeOnClose;
                _loadingSettings = false;

                SaveSettings();

                if (minimizeOnClose)
                {
                    HideToTray();
                }
                else
                {
                    _forceExit = true;
                    Close();
                }
            }
            finally
            {
                _closePromptOpen = false;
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

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            SearchPlaceholder.Visibility = String.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            ApplyProcessFilter((ProcessesList.SelectedItem as ProcessRow)?.ProcessId);
        }

        private void ApplyProcessFilter(int? preferredSelectedId)
        {
            string query = (SearchBox.Text ?? String.Empty).Trim();
            IEnumerable<ProcessRow> filtered = _allProcesses;
            if (!String.IsNullOrEmpty(query))
            {
                filtered = _allProcesses.Where(x =>
                    (x.DisplayName != null && x.DisplayName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (x.FileName != null && x.FileName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
            }

            ProcessRows.Clear();
            foreach (ProcessRow row in filtered)
                ProcessRows.Add(row);

            if (preferredSelectedId.HasValue)
            {
                ProcessRow match = ProcessRows.FirstOrDefault(x => x.ProcessId == preferredSelectedId.Value);
                if (match != null)
                    ProcessesList.SelectedItem = match;
            }

            if (ProcessesList.SelectedItem == null && ProcessRows.Count > 0)
                ProcessesList.SelectedIndex = 0;

            UpdateSelectedProcessPanel();
        }

        private async Task RefreshProcessesAsync(bool allowAutoInjection)
        {
            if (_refreshInProgress || _closing)
                return;

            _refreshInProgress = true;
            RefreshButton.IsEnabled = false;
            SetFooterStatus("Scanning processes...");

            int? previouslySelectedId = (ProcessesList.SelectedItem as ProcessRow)?.ProcessId;

            try
            {
                _allProcesses = await Task.Run(() => ScanVisibleProcesses());
                ApplyProcessFilter(previouslySelectedId);
                SetFooterStatus("Ready");

                if (allowAutoInjection)
                {
                    await ApplyAutomaticProfilesAsync();
                    SetFooterStatus("Ready");
                }
            }
            catch (Exception ex)
            {
                SetFooterStatus("Scan failed: " + ex.Message);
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

            return rows
                .OrderByDescending(x => x.IsInjected)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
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
            List<ProcessRow> candidates = _allProcesses.Where(x => !x.IsInjected && HasAutomaticProfile(x)).ToList();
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

        private ApplicationProfile FindProfileForProcess(ProcessRow row)
        {
            if (row == null || String.IsNullOrWhiteSpace(row.ExecutablePath))
                return null;

            string rowFullPath;
            try { rowFullPath = Path.GetFullPath(row.ExecutablePath); }
            catch { return null; }

            foreach (ApplicationProfile profile in Profiles)
            {
                if (String.IsNullOrWhiteSpace(profile.ExecutablePath))
                    continue;
                try
                {
                    if (String.Equals(Path.GetFullPath(profile.ExecutablePath), rowFullPath, StringComparison.OrdinalIgnoreCase))
                        return profile;
                }
                catch
                {
                    // Ignore malformed profile paths.
                }
            }
            return null;
        }

        private bool HasAutomaticProfile(ProcessRow row)
        {
            ApplicationProfile profile = FindProfileForProcess(row);
            return profile != null && profile.AutoInject;
        }

        private async void ActionButton_Click(object sender, RoutedEventArgs e)
        {
            ProcessRow selected = ProcessesList.SelectedItem as ProcessRow;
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
            SetFooterStatus((automatic ? "Auto-injecting into " : "Injecting into ") + row.FileName + "...");

            try
            {
                PeFile dll = GetDllForArchitecture(row.Is64Bit);
                IntPtr result = await Task.Run(() => Injector.Inject(row.NativeInfo, dll));
                if (result == IntPtr.Zero)
                {
                    AddActivity(row.DisplayName, row.ProcessId, automatic ? "Automatic injection" : "Injection", "Failed", "The injector returned a null module handle. The target may deny access or reject the DLL.");
                    SetFooterStatus("Injection failed for " + row.FileName);
                }
                else
                {
                    row.IsInjected = true;
                    AddActivity(row.DisplayName, row.ProcessId, automatic ? "Automatic injection" : "Injection", "Success", "NoFocusLoss DLL loaded.");
                    SetFooterStatus("Loaded into " + row.FileName);
                }
            }
            catch (Exception ex)
            {
                AddActivity(row.DisplayName, row.ProcessId, automatic ? "Automatic injection" : "Injection", "Error", ex.Message);
                SetFooterStatus("Error: " + ex.Message);
                if (!automatic)
                    await ShowInfoDialogAsync("Injection failed", "The DLL could not be injected.\n\n" + ex.Message, DialogTone.Error);
            }
            finally
            {
                UpdateSelectedProcessPanel();
                SetFooterStatus(null);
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
            SetFooterStatus("Unloading from " + row.FileName + "...");

            try
            {
                PeFile dll = GetDllForArchitecture(row.Is64Bit);
                bool success = await Task.Run(() => Injector.Unload(row.NativeInfo, dll));
                if (success)
                {
                    row.IsInjected = false;
                    AddActivity(row.DisplayName, row.ProcessId, "Unload", "Success", "NoFocusLoss DLL unloaded.");
                    SetFooterStatus("Unloaded from " + row.FileName);
                }
                else
                {
                    AddActivity(row.DisplayName, row.ProcessId, "Unload", "Failed", "The injector could not unload the DLL.");
                    SetFooterStatus("Could not unload from " + row.FileName);
                }
            }
            catch (Exception ex)
            {
                AddActivity(row.DisplayName, row.ProcessId, "Unload", "Error", ex.Message);
                SetFooterStatus("Error: " + ex.Message);
                await ShowInfoDialogAsync("Unload failed", "The DLL could not be unloaded.\n\n" + ex.Message, DialogTone.Error);
            }
            finally
            {
                UpdateSelectedProcessPanel();
                SetFooterStatus(null);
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

        private void ProcessesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateSelectedProcessPanel();
        }

        private void UpdateSelectedProcessPanel()
        {
            ProcessRow row = ProcessesList.SelectedItem as ProcessRow;
            if (row == null)
            {
                EmptyDetailsPanel.Visibility = Visibility.Visible;
                SelectedDetailsPanel.Visibility = Visibility.Collapsed;
                return;
            }

            EmptyDetailsPanel.Visibility = Visibility.Collapsed;
            SelectedDetailsPanel.Visibility = Visibility.Visible;

            DetailAppIcon.Source = row.AppIcon;
            DetailDisplayName.Text = row.DisplayName;
            DetailExecutable.Text = row.FileName;
            DetailPid.Text = row.ProcessId + "  (" + row.Architecture + ")";
            DetailPath.Text = String.IsNullOrWhiteSpace(row.ExecutablePath) ? "Unavailable" : row.ExecutablePath;
            DetailStatusText.Text = row.StatusText;
            DetailStatusDot.Fill = row.StatusDotBrush;

            _updatingDetailToggle = true;
            DetailAutoInjectToggle.IsEnabled = !String.IsNullOrWhiteSpace(row.ExecutablePath);
            DetailAutoInjectToggle.IsChecked = HasAutomaticProfile(row);
            _updatingDetailToggle = false;

            ActionButton.Content = row.IsInjected ? "Unload DLL" : "Inject DLL";
            ActionButton.Style = (Style)FindResource(row.IsInjected ? "DangerButton" : "PrimaryButton");
            ActionButton.IsEnabled = true;
        }

        private async void DetailAutoInjectToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingDetailToggle)
                return;

            ProcessRow row = ProcessesList.SelectedItem as ProcessRow;
            if (row == null || String.IsNullOrWhiteSpace(row.ExecutablePath))
                return;

            bool wantsAutoInject = DetailAutoInjectToggle.IsChecked == true;
            if (wantsAutoInject)
            {
                bool confirmed = await ShowConfirmDialogAsync(
                    "Enable automatic injection",
                    "Automatically inject NoFocusLoss whenever " + row.FileName + " is detected?\n\n"
                    + "This skips the manual confirmation prompt. Use only for single-player games you have already tested.",
                    "Enable",
                    "Cancel",
                    DialogTone.Warning);
                if (!confirmed)
                {
                    _updatingDetailToggle = true;
                    DetailAutoInjectToggle.IsChecked = false;
                    _updatingDetailToggle = false;
                    return;
                }
            }

            ApplicationProfile profile = FindProfileForProcess(row);
            if (profile == null && wantsAutoInject)
            {
                string fullPath;
                try { fullPath = Path.GetFullPath(row.ExecutablePath); }
                catch { fullPath = row.ExecutablePath; }

                profile = new ApplicationProfile
                {
                    DisplayName = Path.GetFileNameWithoutExtension(fullPath),
                    ExecutablePath = fullPath,
                    AutoInject = true
                };
                Profiles.Add(profile);
            }
            else if (profile != null)
            {
                profile.AutoInject = wantsAutoInject;
            }

            ProfilesGrid.Items.Refresh();
            SaveSettings();
            ConfigureRefreshTimer();
            SetFooterStatus(wantsAutoInject ? "Auto-inject enabled for " + row.FileName : "Auto-inject disabled for " + row.FileName);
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
            UpdateSelectedProcessPanel();
            SetFooterStatus("Profile added: " + Path.GetFileName(path));
        }

        private void RemoveProfileButton_Click(object sender, RoutedEventArgs e)
        {
            ApplicationProfile selected = ProfilesGrid.SelectedItem as ApplicationProfile;
            if (selected == null)
                return;

            Profiles.Remove(selected);
            SaveSettings();
            ConfigureRefreshTimer();
            UpdateSelectedProcessPanel();
            SetFooterStatus("Profile removed");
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
            UpdateSelectedProcessPanel();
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
                SetFooterStatus("Activity exported");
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
            SetFooterStatus("Activity history cleared");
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
                SetFooterStatus("Could not update Windows startup: " + ex.Message);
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

        private enum ModalChoice
        {
            Primary,
            Secondary,
            Cancel
        }

        private async Task<bool> ShowConfirmDialogAsync(string title, string message, string primaryText, string secondaryText, DialogTone tone)
        {
            ModalChoice choice = await ShowModalChoiceAsync(title, message, primaryText, secondaryText, tone);
            return choice == ModalChoice.Primary;
        }

        private async Task ShowInfoDialogAsync(string title, string message, DialogTone tone)
        {
            await ShowModalChoiceAsync(title, message, "OK", null, tone);
        }

        private Task<ModalChoice> ShowModalChoiceAsync(string title, string message, string primaryText, string secondaryText, DialogTone tone)
        {
            if (_modalTcs != null)
                _modalTcs.TrySetResult(ModalChoice.Cancel);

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
                    ModalIconBadge.Background = new SolidColorBrush(Color.FromRgb(0x3D, 0x31, 0x18));
                    ModalIconText.Foreground = new SolidColorBrush(Color.FromRgb(0xF7, 0xC8, 0x5C));
                    ModalIconText.Text = "⚠";
                    ModalPrimaryButton.Style = (Style)FindResource("PrimaryButton");
                    break;
                case DialogTone.Danger:
                case DialogTone.Error:
                    ModalIconBadge.Background = new SolidColorBrush(Color.FromRgb(0x42, 0x22, 0x26));
                    ModalIconText.Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0x7A, 0x84));
                    ModalIconText.Text = tone == DialogTone.Error ? "✕" : "⚠";
                    ModalPrimaryButton.Style = (Style)FindResource("DangerButton");
                    break;
                default:
                    ModalIconBadge.Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x36, 0x4D));
                    ModalIconText.Foreground = new SolidColorBrush(Color.FromRgb(0x4C, 0xC2, 0xFF));
                    ModalIconText.Text = "ⓘ";
                    ModalPrimaryButton.Style = (Style)FindResource("PrimaryButton");
                    break;
            }

            _modalTcs = new TaskCompletionSource<ModalChoice>();
            ModalOverlay.Visibility = Visibility.Visible;
            ModalPrimaryButton.Focus();
            return _modalTcs.Task;
        }

        private void CompleteModal(ModalChoice result)
        {
            ModalOverlay.Visibility = Visibility.Collapsed;
            TaskCompletionSource<ModalChoice> tcs = _modalTcs;
            _modalTcs = null;
            if (tcs != null)
                tcs.TrySetResult(result);
        }

        private void ModalPrimaryButton_Click(object sender, RoutedEventArgs e)
        {
            CompleteModal(ModalChoice.Primary);
        }

        private void ModalSecondaryButton_Click(object sender, RoutedEventArgs e)
        {
            CompleteModal(ModalChoice.Secondary);
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (ModalOverlay.Visibility == Visibility.Visible)
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    CompleteModal(ModalChoice.Cancel);
                }
                else if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    CompleteModal(ModalChoice.Primary);
                }
                return;
            }

            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (e.Key == Key.D0 || e.Key == Key.NumPad0)
                {
                    e.Handled = true;
                    ApplyUiZoom(1.0, true);
                }
                else if (e.Key == Key.OemPlus || e.Key == Key.Add)
                {
                    e.Handled = true;
                    ApplyUiZoom(_uiZoom + ZoomStep, true);
                }
                else if (e.Key == Key.OemMinus || e.Key == Key.Subtract)
                {
                    e.Handled = true;
                    ApplyUiZoom(_uiZoom - ZoomStep, true);
                }
                else if (e.Key == Key.F && ProcessesPage.Visibility == Visibility.Visible)
                {
                    e.Handled = true;
                    SearchBox.Focus();
                }
            }
            else if (e.Key == Key.Escape && SearchBox.IsFocused && !String.IsNullOrEmpty(SearchBox.Text))
            {
                e.Handled = true;
                SearchBox.Clear();
            }
        }

        private void NavProcesses_Click(object sender, RoutedEventArgs e) { SetPage("Processes"); }
        private void NavProfiles_Click(object sender, RoutedEventArgs e) { SetPage("Profiles"); }
        private void NavActivity_Click(object sender, RoutedEventArgs e) { SetPage("Activity"); }
        private void NavSettings_Click(object sender, RoutedEventArgs e) { SetPage("Settings"); }

        private void SetPage(string page)
        {
            ProcessesPage.Visibility = page == "Processes" ? Visibility.Visible : Visibility.Collapsed;
            ProfilesPage.Visibility = page == "Profiles" ? Visibility.Visible : Visibility.Collapsed;
            ActivityPage.Visibility = page == "Activity" ? Visibility.Visible : Visibility.Collapsed;
            SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;

            NavProcesses.Tag = page == "Processes" ? "Selected" : null;
            NavProfiles.Tag = page == "Profiles" ? "Selected" : null;
            NavActivity.Tag = page == "Activity" ? "Selected" : null;
            NavSettings.Tag = page == "Settings" ? "Selected" : null;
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
                OnPropertyChanged("ActiveBadgeVisibility");
            }
        }

        public string DisplayName { get { return String.IsNullOrWhiteSpace(WindowTitle) ? FileName : WindowTitle; } }
        public string Architecture { get { return Is64Bit ? "64-bit" : "32-bit"; } }
        public string StatusText { get { return IsInjected ? "Injected" : "Not active"; } }
        public Brush StatusDotBrush { get { return IsInjected ? new SolidColorBrush(Color.FromRgb(0x6C, 0xCB, 0x5F)) : new SolidColorBrush(Color.FromRgb(0x78, 0x78, 0x78)); } }
        public Visibility ActiveBadgeVisibility { get { return IsInjected ? Visibility.Visible : Visibility.Collapsed; } }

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
        public bool CloseToTray { get; set; }
        public bool CloseActionPrompted { get; set; }
        public bool StartWithWindows { get; set; }
        public bool AutoRefresh { get; set; }
        public double UiZoom { get; set; }
        public List<ApplicationProfile> Profiles { get; set; }
        public List<ActivityLogEntry> Activity { get; set; }

        public UserSettings()
        {
            ConfirmBeforeInject = true;
            KeepActivityHistory = true;
            MinimizeToTray = false;
            CloseToTray = false;
            CloseActionPrompted = false;
            StartWithWindows = false;
            AutoRefresh = false;
            UiZoom = 1.0;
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
