using System;
using System.Windows;
using System.Windows.Threading;

namespace NCC_Backup_Orchestrator
{
    public partial class CloudSetupWindow : Window
    {
        private RcloneManager _rcloneManager;

        /// <summary>
        /// After successful setup, this contains the full remote path (e.g., "GoogleDrive:ServerBackups")
        /// </summary>
        public string? ConfiguredRemotePath { get; private set; }
        public bool SetupSuccessful { get; private set; }

        public CloudSetupWindow()
        {
            InitializeComponent();
            _rcloneManager = new RcloneManager(LogToWindow);
        }

        private void LogToWindow(string message)
        {
            Dispatcher.Invoke(() =>
            {
                txtLog.AppendText(message + "\n");
                LogScrollViewer.ScrollToBottom();
            });
        }

        private void SetStatus(string status)
        {
            Dispatcher.Invoke(() => txtStatus.Text = status);
        }

        private void UpdateProgress(int percent, string statusText)
        {
            Dispatcher.Invoke(() =>
            {
                progressPanel.Visibility = System.Windows.Visibility.Visible;

                if (percent < 0)
                {
                    // Unknown total size — show indeterminate
                    progressBar.IsIndeterminate = true;
                    txtProgressPercent.Text = statusText;
                }
                else
                {
                    progressBar.IsIndeterminate = false;
                    progressBar.Value = percent;
                    txtProgressPercent.Text = $"{percent}%";
                }

                txtStatus.Text = statusText;
            });
        }

        private void HideProgress()
        {
            Dispatcher.Invoke(() => progressPanel.Visibility = System.Windows.Visibility.Collapsed);
        }

        private async void btnConnect_Click(object sender, RoutedEventArgs e)
        {
            string remoteName = txtRemoteName.Text.Trim();
            string driveFolder = txtDriveFolder.Text.Trim();

            if (string.IsNullOrWhiteSpace(remoteName))
            {
                MessageBox.Show("Please enter a Remote Name.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Sanitize remote name (letters, numbers, underscores only)
            foreach (char c in remoteName)
            {
                if (!char.IsLetterOrDigit(c) && c != '_')
                {
                    MessageBox.Show("Remote Name can only contain letters, numbers, and underscores.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            btnConnect.IsEnabled = false;
            btnTestConnection.IsEnabled = false;
            txtLog.Clear();

            try
            {
                // Step 1: Download rclone if needed
                if (!_rcloneManager.IsRcloneInstalled)
                {
                    SetStatus("Downloading rclone...");
                    bool downloaded = await _rcloneManager.DownloadRcloneAsync(UpdateProgress);
                    HideProgress();
                    if (!downloaded)
                    {
                        SetStatus("Failed to download rclone. Check your internet connection.");
                        btnConnect.IsEnabled = true;
                        return;
                    }
                }
                else
                {
                    LogToWindow("[SETUP] rclone.exe already present. Skipping download.");
                }

                // Step 2: Run OAuth authorization (this opens a browser)
                SetStatus("Waiting for Google authorization in your browser...");
                string? token = await _rcloneManager.AuthorizeGoogleDriveAsync();

                if (string.IsNullOrEmpty(token))
                {
                    SetStatus("Authorization failed or was canceled. Try again.");
                    btnConnect.IsEnabled = true;
                    return;
                }

                // Step 3: Create the config
                SetStatus("Creating rclone configuration...");
                _rcloneManager.CreateGoogleDriveConfig(remoteName, token, driveFolder);

                // Step 4: Build the remote path
                string fullRemote = string.IsNullOrWhiteSpace(driveFolder)
                    ? $"{remoteName}:"
                    : $"{remoteName}:{driveFolder}";

                // Step 5: Test connection
                SetStatus("Testing connection to Google Drive...");
                bool testOk = await _rcloneManager.TestConnectionAsync(fullRemote);

                if (testOk)
                {
                    SetStatus("Setup complete! Google Drive is connected and working.");
                    ConfiguredRemotePath = fullRemote;
                    SetupSuccessful = true;
                    btnTestConnection.IsEnabled = true;

                    MessageBox.Show(
                        $"Google Drive connected successfully!\n\nRemote: {fullRemote}\n\nThis will be saved to your backup settings automatically.",
                        "Setup Complete",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                else
                {
                    SetStatus("Connected but test failed. Click 'Test Connection' to retry.");
                    ConfiguredRemotePath = fullRemote;
                    btnTestConnection.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                SetStatus($"Error: {ex.Message}");
                LogToWindow($"[ERROR] {ex}");
            }
            finally
            {
                btnConnect.IsEnabled = true;
            }
        }

        private async void btnTestConnection_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(ConfiguredRemotePath))
            {
                MessageBox.Show("Please run the setup first by clicking 'Connect to Google Drive'.", "Not Configured", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            btnTestConnection.IsEnabled = false;
            SetStatus("Testing connection...");

            bool testOk = await _rcloneManager.TestConnectionAsync(ConfiguredRemotePath);

            if (testOk)
            {
                SetStatus("Connection test passed! Google Drive is accessible.");
                SetupSuccessful = true;
            }
            else
            {
                SetStatus("Connection test failed. You may need to re-authorize.");
            }

            btnTestConnection.IsEnabled = true;
        }

        private void btnClose_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = SetupSuccessful;
            Close();
        }
    }
}
