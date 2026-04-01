using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32.TaskScheduler;

namespace NCC_Backup_Orchestrator
{
    public partial class MainWindow : Window
    {
        private AppSettings _settings = new();
        private DirectLogger? _logger;
        private DispatcherTimer? _uiLogTimer;

        public MainWindow()
        {
            InitializeComponent();
            LoadDrives();        // Populate drive combobox FIRST
            LoadSettingsToUI();  // Then load settings (so combobox can select the saved drive)
            
            // Cannot await inside constructor, fire and forget async void pattern for UI init
            _ = InitializeLoggerAndTimerAsync();
            
            AppendToConsole("NCC Backup Orchestrator Initialized.");

            // First-run check: prompt cloud setup if rclone is not configured
            Loaded += MainWindow_Loaded;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            var rcloneManager = new RcloneManager(AppendToConsole);
            bool needsSetup = !rcloneManager.IsRcloneInstalled
                           || !rcloneManager.IsRcloneConfigured
                           || string.IsNullOrWhiteSpace(_settings.RcloneRemote)
                           || _settings.RcloneRemote == "GoogleWorkspace:";

            if (needsSetup)
            {
                string message = !rcloneManager.IsRcloneInstalled
                    ? "Rclone is not installed. Would you like to set up Google Drive cloud backup now?\n\nThis will download rclone and connect to your Google Drive account."
                    : "Google Drive has not been configured yet. Would you like to set it up now?";

                var result = MessageBox.Show(
                    message,
                    "Cloud Backup Setup Required",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (result == MessageBoxResult.Yes)
                {
                    btnConfigCloud_Click(sender, e);
                }
                else
                {
                    AppendToConsole("Cloud backup setup skipped. You can configure it later from the Disaster Recovery tab.");
                }
            }
        }

        private async System.Threading.Tasks.Task InitializeLoggerAndTimerAsync()
        {
            string logDir = string.IsNullOrWhiteSpace(_settings.LogDir) ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs") : _settings.LogDir;

            // Create temporary UI Action logger
            Action<string> startupLog = msg => Dispatcher.Invoke(() => ConsoleOutput.AppendText(msg + "\n"));

            bool isPrimary = false;
            try
            {
                isPrimary = await PreFlightValidator.LockAndSweepAsync(_settings, startupLog);
            }
            catch (Exception ex)
            {
                startupLog($"CRITICAL PRE-FLIGHT ERROR: {ex.Message}");
                // In a real app we might want to shut down or show a modal here if critical
            }

            if (isPrimary)
            {
                _logger = new DirectLogger(logDir);

                _uiLogTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(500)
                };
                _uiLogTimer.Tick += UiLogTimer_Tick;
                _uiLogTimer.Start();
            }
            else
            {
                // If not primary, we might want to disable some functionality or exit
                startupLog("Another instance is running or cleanup failed. This instance will operate in a limited capacity.");
                // Initialize logger anyway, but perhaps with a different mode or just for local logging
                _logger = new DirectLogger(logDir); 
                
                _uiLogTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(500)
                };
                _uiLogTimer.Tick += UiLogTimer_Tick;
                _uiLogTimer.Start();
            }
        }

        private void UiLogTimer_Tick(object? sender, EventArgs e)
        {
            // Check for auto-trigger file (written by --auto when GUI is already running)
            CheckAutoTrigger();

            // Refresh health panel every ~10 seconds (20 ticks × 500ms)
            _healthRefreshCounter++;
            if (_healthRefreshCounter >= 20)
            {
                _healthRefreshCounter = 0;
                RefreshHealthPanel();
            }

            bool addedNewLines = false;
            StringBuilder sb = new StringBuilder();

            // Pull all available messages from the concurrent queue
            while (_logger != null && _logger.TryDequeue(out string? message))
            {
                sb.AppendLine(message);
                addedNewLines = true;
            }

            if (addedNewLines)
            {
                ConsoleOutput.AppendText(sb.ToString());
                
                // Enforce max 1000 lines to prevent memory explosion/UI freezing
                if (ConsoleOutput.LineCount > 1000)
                {
                    int linesToRemove = ConsoleOutput.LineCount - 1000;
                    int charsToRemove = 0;
                    
                    for (int i = 0; i < linesToRemove; i++)
                    {
                        charsToRemove += ConsoleOutput.GetLineLength(i);
                    }
                    
                    if (charsToRemove > 0)
                    {
                        // Remove from the beginning (oldest logs)
                        ConsoleOutput.Text = ConsoleOutput.Text.Substring(charsToRemove);
                    }
                }
                
                ConsoleScrollViewer.ScrollToBottom();
            }
        }

        private void LoadDrives()
        {
            try
            {
                var drives = DriveInfo.GetDrives()
                                      .Where(d => d.IsReady)
                                      .Select(d => d.Name)
                                      .ToList();

                cmbStagingDrive.ItemsSource = drives;
                // Do NOT set SelectedIndex = 0 here — that always defaults to C:\
                // LoadSettingsToUI() will set the correct saved drive after this
            }
            catch (Exception ex)
            {
                AppendToConsole($"Error loading drives: {ex.Message}");
            }
        }

        private void LoadSettingsToUI()
        {
            _settings = SettingsManager.LoadSettings();

            // Setup Combobox to the saved staging drive
            if (cmbStagingDrive.Items != null && cmbStagingDrive.Items.Contains(_settings.StagingDrive))
            {
                cmbStagingDrive.SelectedItem = _settings.StagingDrive;
            }
            else if (cmbStagingDrive.Items != null && cmbStagingDrive.Items.Count > 0)
            {
                // Saved drive not found (disconnected?) — select last drive (usually not C:\)
                // but NEVER silently default to C:\
                cmbStagingDrive.SelectedIndex = cmbStagingDrive.Items.Count - 1;
            }

            txtRcloneRemote.Text = _settings.RcloneRemote;
            txtLogDir.Text = _settings.LogDir;
            txtBackupTime.Text = _settings.BackupTime;
            chkEnableThrottle.IsChecked = _settings.EnableThrottle;
            chkEnableAutomation.IsChecked = _settings.EnableAutomation;
            txtRetentionDays.Text = _settings.RetentionDays.ToString();
            
            txtSmtpServer.Text = _settings.SmtpServer;
            txtSmtpPort.Text = _settings.SmtpPort.ToString();
            txtSmtpUser.Text = _settings.SmtpUser;

            pwdSmtpPassword.Password = SettingsManager.DecryptSecret(_settings.EncryptedSmtpPassword);

            // Update status indicators
            UpdateCloudStatus();
            RefreshHealthPanel();
        }

        private void SaveSettingsFromUI()
        {
            // NEVER fall back to C:\ — that's the OS drive being backed up!
            string? selectedDrive = cmbStagingDrive.SelectedItem?.ToString();
            if (!string.IsNullOrEmpty(selectedDrive))
            {
                _settings.StagingDrive = selectedDrive;
            }
            // If nothing is selected, keep the existing saved value (don't overwrite with C:\)
            _settings.RcloneRemote = txtRcloneRemote.Text;
            _settings.LogDir = txtLogDir.Text;
            _settings.BackupTime = txtBackupTime.Text;
            _settings.EnableThrottle = chkEnableThrottle.IsChecked ?? false;
            _settings.EnableAutomation = chkEnableAutomation.IsChecked ?? false;
            
            if (int.TryParse(txtRetentionDays.Text, out int days))
                _settings.RetentionDays = days;

            _settings.SmtpServer = txtSmtpServer.Text;
            
            if (int.TryParse(txtSmtpPort.Text, out int port))
                _settings.SmtpPort = port;
                
            _settings.SmtpUser = txtSmtpUser.Text;

            // Encrypt passwords
            if (!string.IsNullOrEmpty(pwdSmtpPassword.Password))
                _settings.EncryptedSmtpPassword = SettingsManager.EncryptSecret(pwdSmtpPassword.Password);

            SettingsManager.SaveSettings(_settings);
            AppendToConsole("Settings saved successfully.");
        }

        private void UpdateTransferProgress(TransferProgress progress)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new System.Action(() => UpdateTransferProgress(progress)));
                return;
            }

            prgTransfer.Value = progress.Percent;
            txtProgressPercent.Text = $"{progress.Percent:0}%";
            txtProgressLabel.Text = progress.Status;
            txtProgressSpeed.Text = string.IsNullOrEmpty(progress.Speed) ? "" : progress.Speed;

            if (!string.IsNullOrEmpty(progress.Transferred) && !string.IsNullOrEmpty(progress.Speed))
            {
                txtProgressLabel.Text = $"{progress.Status}  [{progress.Transferred}]";
            }

            txtProgressETA.Text = progress.ETA;

            // Color the progress bar based on completion
            if (progress.Percent >= 100)
            {
                prgTransfer.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50)); // Green
                txtProgressLabel.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50));
            }
            else if (progress.Percent > 0)
            {
                prgTransfer.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x00, 0x7A, 0xCC)); // Blue
                txtProgressLabel.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xAA, 0xAA, 0xAA));
            }
            else
            {
                txtProgressLabel.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xAA, 0xAA, 0xAA));
            }
        }

        private int _healthRefreshCounter = 0;
        private bool _autoTriggerRunning = false;

        private async void CheckAutoTrigger()
        {
            if (_autoTriggerRunning || _currentBackupEngine != null) return;

            string triggerFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".auto_trigger");
            if (!File.Exists(triggerFile)) return;

            try
            {
                File.Delete(triggerFile);
                _autoTriggerRunning = true;

                AppendToConsole("[AUTO-TRIGGER] Scheduled backup signal received. Starting automated backup pipeline...");

                btnRunBackup.IsEnabled = false;
                btnRetryUpload.IsEnabled = false;

                _currentBackupEngine = new BackupEngine(_settings, AppendToConsole, UpdateTransferProgress);
                await _currentBackupEngine.RunBackupPipelineAsync();

                _currentBackupEngine = null;
                btnRunBackup.IsEnabled = true;
                btnRetryUpload.IsEnabled = true;
                AppendToConsole("[AUTO-TRIGGER] Automated backup pipeline finished.");
            }
            catch (Exception ex)
            {
                AppendToConsole($"[AUTO-TRIGGER ERROR] {ex.Message}");
                _currentBackupEngine = null;
                btnRunBackup.IsEnabled = true;
                btnRetryUpload.IsEnabled = true;
            }
            finally
            {
                _autoTriggerRunning = false;
            }
        }

        private void UpdateCloudStatus()
        {
            var rcloneManager = new RcloneManager(msg => { });
            if (rcloneManager.IsRcloneInstalled && rcloneManager.IsRcloneConfigured
                && !string.IsNullOrWhiteSpace(_settings.RcloneRemote))
            {
                txtCloudStatus.Text = $"Cloud: {_settings.RcloneRemote}";
                txtCloudStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50)); // Green
            }
            else if (rcloneManager.IsRcloneInstalled)
            {
                txtCloudStatus.Text = "Cloud: Not Configured";
                txtCloudStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xFF, 0xA5, 0x00)); // Orange
            }
            else
            {
                txtCloudStatus.Text = "Cloud: Not Connected";
                txtCloudStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xFF, 0x44, 0x44)); // Red
            }
        }

        private void RefreshHealthPanel()
        {
            try
            {
                // --- Last Backup ---
                string backupPath = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "WindowsImageBackup");
                if (Directory.Exists(backupPath))
                {
                    var backupDir = new DirectoryInfo(backupPath);
                    DateTime lastWrite = backupDir.LastWriteTime;
                    TimeSpan age = DateTime.Now - lastWrite;

                    txtLastBackup.Text = lastWrite.ToString("MMM dd, h:mm tt");

                    if (age.TotalHours < 26)
                    {
                        txtLastBackupAge.Text = $"{age.TotalHours:0}h ago";
                        txtLastBackupAge.Foreground = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50)); // Green
                        txtLastBackup.Foreground = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50));
                    }
                    else if (age.TotalDays < 3)
                    {
                        txtLastBackupAge.Text = $"{age.TotalDays:0.0} days ago";
                        txtLastBackupAge.Foreground = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(0xFF, 0xA5, 0x00)); // Orange
                        txtLastBackup.Foreground = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(0xFF, 0xA5, 0x00));
                    }
                    else
                    {
                        txtLastBackupAge.Text = $"{age.TotalDays:0} days ago — STALE";
                        txtLastBackupAge.Foreground = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(0xFF, 0x44, 0x44)); // Red
                        txtLastBackup.Foreground = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(0xFF, 0x44, 0x44));
                    }
                }
                else
                {
                    txtLastBackup.Text = "No backup found";
                    txtLastBackup.Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0xFF, 0x44, 0x44));
                    txtLastBackupAge.Text = "";
                }

                // --- Staging Drive Space ---
                UpdateDriveIndicator(_settings.StagingDrive, txtStagingSpace, prgStagingSpace);

                // --- OS Drive (C:) Space ---
                UpdateDriveIndicator(@"C:\", txtOsDriveSpace, prgOsDriveSpace);

                // --- Next Scheduled Backup ---
                if (_settings.EnableAutomation && TimeSpan.TryParse(_settings.BackupTime, out TimeSpan bt))
                {
                    DateTime next = DateTime.Today.Add(bt);
                    if (next < DateTime.Now) next = next.AddDays(1);
                    TimeSpan until = next - DateTime.Now;

                    if (until.TotalHours < 1)
                        txtNextBackup.Text = $"In {until.TotalMinutes:0}m";
                    else
                        txtNextBackup.Text = $"Today {next:h:mm tt}";

                    if (next.Date != DateTime.Today)
                        txtNextBackup.Text = $"{next:ddd h:mm tt}";
                }
                else
                {
                    txtNextBackup.Text = "Disabled";
                    txtNextBackup.Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x66, 0x66, 0x66));
                }
            }
            catch
            {
                // Health panel is cosmetic — never crash the app for it
            }
        }

        private void UpdateDriveIndicator(string drivePath, System.Windows.Controls.TextBlock label, System.Windows.Controls.ProgressBar bar)
        {
            try
            {
                string? root = Path.GetPathRoot(drivePath);
                if (string.IsNullOrEmpty(root)) return;

                var info = new DriveInfo(root);
                if (!info.IsReady) { label.Text = "Offline"; return; }

                double freeGb = (double)info.AvailableFreeSpace / (1024 * 1024 * 1024);
                double totalGb = (double)info.TotalSize / (1024 * 1024 * 1024);
                double usedPct = ((totalGb - freeGb) / totalGb) * 100;

                label.Text = $"{freeGb:0.0} GB free / {totalGb:0} GB";
                bar.Value = usedPct;

                // Color based on usage
                System.Windows.Media.Color barColor;
                if (usedPct > 90)
                    barColor = System.Windows.Media.Color.FromRgb(0xFF, 0x44, 0x44); // Red
                else if (usedPct > 75)
                    barColor = System.Windows.Media.Color.FromRgb(0xFF, 0xA5, 0x00); // Orange
                else
                    barColor = System.Windows.Media.Color.FromRgb(0x00, 0x7A, 0xCC); // Blue

                bar.Foreground = new System.Windows.Media.SolidColorBrush(barColor);
            }
            catch
            {
                label.Text = "N/A";
            }
        }

        public void AppendToConsole(string message)
        {
            // Instead of writing directly to the UI immediately, route to DirectLogger
            if (_logger != null)
            {
                _logger.Log(message);
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _uiLogTimer?.Stop();
            _logger?.Dispose();
            PreFlightValidator.ReleaseMutex();
            base.OnClosed(e);
        }

        private void btnSaveSettings_Click(object sender, RoutedEventArgs e)
        {
            // Warn if staging drive is C:\ — that's the OS drive being backed up
            string? selectedDrive = cmbStagingDrive.SelectedItem?.ToString();
            if (!string.IsNullOrEmpty(selectedDrive) && selectedDrive.StartsWith("C", StringComparison.OrdinalIgnoreCase))
            {
                var result = MessageBox.Show(
                    "WARNING: The Staging Drive is set to C:\\ (the OS drive being backed up).\n\n" +
                    "This is dangerous — if C:\\ fails, you lose both the server AND all backups.\n" +
                    "Backups should always target a SEPARATE physical drive.\n\n" +
                    "Save anyway?",
                    "Staging Drive Warning",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (result != MessageBoxResult.Yes) return;
            }

            SaveSettingsFromUI();
            ConfigureScheduledTasks();
            MessageBox.Show("Settings configuration has been saved securely.", "Settings Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void ConfigureScheduledTasks()
        {
            try
            {
                using (TaskService ts = new TaskService())
                {
                    string taskNameDaily = "NCC_Backup_Daily";
                    string taskNameBoot = "NCC_Backup_Boot";
                    string exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName
                        ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NCC_Backup_Orchestrator.exe");

                    // Clean up existing tasks first to overwrite or remove
                    ts.RootFolder.DeleteTask(taskNameDaily, false);
                    ts.RootFolder.DeleteTask(taskNameBoot, false);

                    if (_settings.EnableAutomation)
                    {
                        // Daily Task
                        TaskDefinition tdDaily = ts.NewTask();
                        tdDaily.RegistrationInfo.Description = "NCC Backup Orchestrator Daily GFS Execution";
                        tdDaily.Principal.RunLevel = TaskRunLevel.Highest;
                        tdDaily.Principal.LogonType = TaskLogonType.S4U; // Run whether user is logged on or not (no password required)

                        // UPS/Sleep overrides
                        tdDaily.Settings.DisallowStartIfOnBatteries = false;
                        tdDaily.Settings.StopIfGoingOnBatteries = false;
                        tdDaily.Settings.RunOnlyIfNetworkAvailable = false;
                        tdDaily.Settings.WakeToRun = true;

                        if (TimeSpan.TryParse(_settings.BackupTime, out TimeSpan backupTime))
                        {
                            DateTime start = DateTime.Today.Add(backupTime);
                            if (start < DateTime.Now) start = start.AddDays(1);
                            tdDaily.Triggers.Add(new DailyTrigger { StartBoundary = start });
                        }
                        else
                        {
                            // Default to 2 AM
                            tdDaily.Triggers.Add(new DailyTrigger { StartBoundary = DateTime.Today.AddHours(2) });
                        }
                        
                        tdDaily.Actions.Add(new ExecAction(exePath, "--auto", null));
                        ts.RootFolder.RegisterTaskDefinition(taskNameDaily, tdDaily);
                        
                        // Boot Task (System Startup)
                        TaskDefinition tdBoot = ts.NewTask();
                        tdBoot.RegistrationInfo.Description = "NCC Backup Orchestrator System Startup Execution";
                        tdBoot.Principal.RunLevel = TaskRunLevel.Highest;
                        tdBoot.Principal.LogonType = TaskLogonType.S4U; // Run whether user is logged on or not

                        // UPS/Sleep overrides
                        tdBoot.Settings.DisallowStartIfOnBatteries = false;
                        tdBoot.Settings.StopIfGoingOnBatteries = false;
                        tdBoot.Settings.RunOnlyIfNetworkAvailable = false;
                        tdBoot.Settings.WakeToRun = true;
                        
                        tdBoot.Triggers.Add(new BootTrigger { Delay = TimeSpan.FromMinutes(2) });
                        tdBoot.Actions.Add(new ExecAction(exePath, "--auto", null));
                        ts.RootFolder.RegisterTaskDefinition(taskNameBoot, tdBoot);
                        
                        AppendToConsole("[TASK SCHEDULER] Daily and Startup Automation triggers created successfully.");
                    }
                    else
                    {
                        AppendToConsole("[TASK SCHEDULER] Automation disabled. Background triggers removed.");
                    }
                }
            }
            catch (Exception ex)
            {
                AppendToConsole($"[TASK SCHEDULER ERROR] Failed to configure background tasks: {ex.Message}");
            }
        }

        private BackupEngine? _currentBackupEngine;

        private async void btnRunBackup_Click(object sender, RoutedEventArgs e)
        {
            if (_currentBackupEngine != null)
            {
                AppendToConsole("A backup pipeline is already running.");
                return;
            }

            AppendToConsole("Initiating Full Manual Backup...");
            SaveSettingsFromUI(); // Lock in settings

            btnRunBackup.IsEnabled = false;
            btnRetryUpload.IsEnabled = false;

            _currentBackupEngine = new BackupEngine(_settings, AppendToConsole, UpdateTransferProgress);

            // forceRun: true — manual button always runs, even if today's upload marker exists
            await _currentBackupEngine.RunBackupPipelineAsync(forceRun: true);

            _currentBackupEngine = null;
            btnRunBackup.IsEnabled = true;
            btnRetryUpload.IsEnabled = true;
        }

        private async void btnRetryUpload_Click(object sender, RoutedEventArgs e)
        {
            if (_currentBackupEngine != null)
            {
                AppendToConsole("A backup operation is already running.");
                return;
            }

            AppendToConsole("Retrying Cloud Upload (Staging Drive → Google Drive)...");
            SaveSettingsFromUI();

            btnRunBackup.IsEnabled = false;
            btnRetryUpload.IsEnabled = false;

            _currentBackupEngine = new BackupEngine(_settings, AppendToConsole, UpdateTransferProgress);

            try
            {
                await _currentBackupEngine.RunCloudSyncOnlyAsync();
                AppendToConsole("Cloud Upload retry completed.");
            }
            catch (Exception ex)
            {
                AppendToConsole($"Cloud Upload retry failed: {ex.Message}");
            }
            finally
            {
                _currentBackupEngine = null;
                btnRunBackup.IsEnabled = true;
                btnRetryUpload.IsEnabled = true;
            }
        }

        private void btnConfigCloud_Click(object sender, RoutedEventArgs e)
        {
            AppendToConsole("Launching Cloud Storage Configuration Wizard...");

            var setupWindow = new CloudSetupWindow();
            setupWindow.Owner = this;
            bool? result = setupWindow.ShowDialog();

            if (result == true && setupWindow.SetupSuccessful)
            {
                // Auto-populate the Rclone Remote field with the configured path
                txtRcloneRemote.Text = setupWindow.ConfiguredRemotePath ?? "";
                _settings.RcloneRemote = setupWindow.ConfiguredRemotePath ?? "";

                SaveSettingsFromUI();
                UpdateCloudStatus();
                AppendToConsole($"Cloud storage configured: {setupWindow.ConfiguredRemotePath}");
            }
            else
            {
                AppendToConsole("Cloud storage configuration was canceled or failed.");
            }
        }

        private void btnViewLog_Click(object sender, RoutedEventArgs e)
        {
            string logDir = string.IsNullOrWhiteSpace(_settings.LogDir)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs")
                : _settings.LogDir;

            if (Directory.Exists(logDir))
            {
                // Find the most recent log file
                var latestLog = new DirectoryInfo(logDir)
                    .GetFiles("BackupLog_*.txt")
                    .OrderByDescending(f => f.LastWriteTime)
                    .FirstOrDefault();

                if (latestLog != null)
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = latestLog.FullName,
                        UseShellExecute = true
                    });
                    AppendToConsole($"Opened: {latestLog.Name}");
                }
                else
                {
                    // Just open the log directory
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = logDir,
                        UseShellExecute = true
                    });
                    AppendToConsole("No log files found. Opened log directory.");
                }
            }
            else
            {
                AppendToConsole("Log directory does not exist yet. Run a backup first.");
            }
        }

        private void btnCancel_Click(object sender, RoutedEventArgs e)
        {
            if (_currentBackupEngine != null)
            {
                AppendToConsole("Abort signal sent to active backup engine.");
                _currentBackupEngine.CancelBackup();
            }
            else
            {
                AppendToConsole("No active operations to cancel.");
            }
        }
    }
}
