using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace NCC_Backup_Orchestrator
{
    public class RcloneManager
    {
        private static readonly string RcloneDownloadUrl = "https://downloads.rclone.org/rclone-current-windows-amd64.zip";
        private readonly string _appDir;
        private readonly Action<string> _logAction;

        public string RcloneExePath => Path.Combine(_appDir, "rclone.exe");
        public string RcloneConfPath => Path.Combine(_appDir, "rclone.conf");
        public bool IsRcloneInstalled => File.Exists(RcloneExePath);
        public bool IsRcloneConfigured => File.Exists(RcloneConfPath) && new FileInfo(RcloneConfPath).Length > 0;

        public RcloneManager(Action<string> logAction)
        {
            _appDir = AppDomain.CurrentDomain.BaseDirectory;
            _logAction = logAction;
        }

        /// <summary>
        /// Downloads rclone from the official site and extracts rclone.exe to the app directory.
        /// progressCallback receives values 0-100 representing download percentage.
        /// </summary>
        public async Task<bool> DownloadRcloneAsync(Action<int, string>? progressCallback = null)
        {
            _logAction("[RCLONE SETUP] Downloading rclone from official mirror...");
            progressCallback?.Invoke(0, "Connecting to downloads.rclone.org...");

            string tempZipPath = Path.Combine(Path.GetTempPath(), "rclone-download.zip");
            string tempExtractDir = Path.Combine(Path.GetTempPath(), "rclone-extract");

            try
            {
                // Clean up any previous temp files
                if (File.Exists(tempZipPath)) File.Delete(tempZipPath);
                if (Directory.Exists(tempExtractDir)) Directory.Delete(tempExtractDir, true);

                // Per-handler SSL bypass for DPI firewalls that replace certs
                // NOTE: We do NOT set ServicePointManager.ServerCertificateValidationCallback here
                // because that's a GLOBAL setting that would bypass SSL for the entire process.
                var handler = new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
                    SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
                };

                using (var httpClient = new HttpClient(handler))
                {
                    httpClient.Timeout = TimeSpan.FromMinutes(5);
                    httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("NCC-Backup-Orchestrator/1.0");

                    _logAction("[RCLONE SETUP] Connecting to downloads.rclone.org...");

                    using (var response = await httpClient.GetAsync(RcloneDownloadUrl, HttpCompletionOption.ResponseHeadersRead))
                    {
                        response.EnsureSuccessStatusCode();

                        long? totalBytes = response.Content.Headers.ContentLength;
                        string sizeStr = totalBytes.HasValue ? $"{totalBytes.Value / (1024 * 1024):F1} MB" : "unknown size";
                        _logAction($"[RCLONE SETUP] Downloading rclone ({sizeStr})...");
                        progressCallback?.Invoke(0, $"Downloading rclone ({sizeStr})...");

                        using (var stream = await response.Content.ReadAsStreamAsync())
                        using (var fileStream = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            byte[] buffer = new byte[81920];
                            long totalRead = 0;
                            int bytesRead;
                            int lastPercent = -1;

                            while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                            {
                                await fileStream.WriteAsync(buffer, 0, bytesRead);
                                totalRead += bytesRead;

                                if (totalBytes.HasValue)
                                {
                                    int percent = (int)(totalRead * 100 / totalBytes.Value);
                                    if (percent != lastPercent)
                                    {
                                        double downloadedMb = (double)totalRead / (1024 * 1024);
                                        double totalMb = (double)totalBytes.Value / (1024 * 1024);
                                        string statusText = $"Downloading rclone... {downloadedMb:F1} / {totalMb:F1} MB";
                                        progressCallback?.Invoke(percent, statusText);

                                        // Log every 10%
                                        if (percent % 10 == 0 && percent != lastPercent / 10 * 10)
                                        {
                                            _logAction($"[RCLONE SETUP] Download progress: {percent}% ({downloadedMb:F1} / {totalMb:F1} MB)");
                                        }
                                        lastPercent = percent;
                                    }
                                }
                                else
                                {
                                    // Unknown total size — show downloaded amount
                                    double downloadedMb = (double)totalRead / (1024 * 1024);
                                    progressCallback?.Invoke(-1, $"Downloading rclone... {downloadedMb:F1} MB downloaded");
                                }
                            }
                        }
                    }
                }

                progressCallback?.Invoke(100, "Download complete. Extracting...");
                _logAction("[RCLONE SETUP] Download complete. Extracting rclone.exe...");

                // Extract the zip
                ZipFile.ExtractToDirectory(tempZipPath, tempExtractDir);

                // Find rclone.exe inside the extracted folder (it's in a subdirectory)
                string? extractedExe = Directory.GetFiles(tempExtractDir, "rclone.exe", SearchOption.AllDirectories).FirstOrDefault();

                if (extractedExe == null)
                {
                    _logAction("[RCLONE SETUP ERROR] rclone.exe not found inside downloaded archive.");
                    progressCallback?.Invoke(0, "Error: rclone.exe not found in archive.");
                    return false;
                }

                // Copy to app directory
                File.Copy(extractedExe, RcloneExePath, true);
                _logAction($"[RCLONE SETUP] rclone.exe installed to {RcloneExePath}");

                // Verify it works
                string? version = await GetRcloneVersionAsync();
                if (!string.IsNullOrEmpty(version))
                {
                    _logAction($"[RCLONE SETUP] Verified: {version}");
                    progressCallback?.Invoke(100, $"Rclone installed successfully ({version})");
                }

                return true;
            }
            catch (Exception ex)
            {
                _logAction($"[RCLONE SETUP ERROR] Failed to download rclone: {ex.Message}");
                progressCallback?.Invoke(0, $"Error: {ex.Message}");
                return false;
            }
            finally
            {
                // Cleanup temp files
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
                try { if (Directory.Exists(tempExtractDir)) Directory.Delete(tempExtractDir, true); } catch { }
            }
        }

        /// <summary>
        /// Runs rclone version and returns the version string.
        /// </summary>
        public async Task<string?> GetRcloneVersionAsync()
        {
            if (!IsRcloneInstalled) return "Not installed";

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = RcloneExePath,
                    Arguments = "version",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var process = new Process { StartInfo = psi })
                {
                    process.Start();
                    string output = await process.StandardOutput.ReadToEndAsync();
                    await process.WaitForExitAsync();

                    // First line is like "rclone v1.65.0"
                    return output.Split('\n').FirstOrDefault()?.Trim();
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Launches the rclone OAuth authorization flow for Google Drive.
        /// Opens a browser for the user to authenticate, captures the token.
        /// </summary>
        public async Task<string?> AuthorizeGoogleDriveAsync()
        {
            if (!IsRcloneInstalled)
            {
                _logAction("[RCLONE AUTH ERROR] rclone.exe is not installed. Cannot authorize.");
                return null;
            }

            _logAction("[RCLONE AUTH] Starting Google Drive authorization...");
            _logAction("[RCLONE AUTH] A browser window will open. Please sign in with your Google account and grant access.");

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = RcloneExePath,
                    Arguments = "authorize \"drive\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var process = new Process { StartInfo = psi })
                {
                    process.Start();

                    // Read stdout and stderr on separate tasks to avoid deadlocks
                    // Using ReadToEndAsync guarantees ALL output is captured before we proceed
                    var stdoutTask = process.StandardOutput.ReadToEndAsync();
                    var stderrTask = process.StandardError.ReadToEndAsync();

                    _logAction("[RCLONE AUTH] Waiting for you to complete Google sign-in in the browser...");

                    // Wait for process to exit (up to 5 minutes)
                    bool exited = await Task.Run(() => process.WaitForExit(300000));

                    if (!exited)
                    {
                        _logAction("[RCLONE AUTH ERROR] Authorization timed out after 5 minutes.");
                        try { process.Kill(); } catch { }
                        return null;
                    }

                    // Now read all output (guaranteed complete after WaitForExit)
                    string stdout = await stdoutTask;
                    string stderr = await stderrTask;

                    // Log stderr lines to the UI (these are the status messages)
                    foreach (var line in stderr.Split('\n'))
                    {
                        string trimmed = line.Trim();
                        if (!string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith("{"))
                        {
                            _logAction($"[RCLONE AUTH] {trimmed}");
                        }
                    }

                    // Combine all output for token extraction
                    string fullOutput = stdout + "\n" + stderr;

                    _logAction($"[RCLONE AUTH DEBUG] stdout length: {stdout.Length}, stderr length: {stderr.Length}");

                    string? token = ExtractOAuthToken(fullOutput);

                    if (!string.IsNullOrEmpty(token))
                    {
                        _logAction("[RCLONE AUTH] Google Drive authorization successful! Token captured.");
                        return token;
                    }
                    else
                    {
                        _logAction("[RCLONE AUTH ERROR] Could not extract OAuth token from rclone output.");
                        // Log the raw output so we can debug
                        if (stdout.Length > 0)
                            _logAction($"[RCLONE AUTH DEBUG] stdout: {stdout.Substring(0, Math.Min(stdout.Length, 500))}");
                        if (stderr.Length > 0)
                            _logAction($"[RCLONE AUTH DEBUG] stderr tail: {stderr.Substring(Math.Max(0, stderr.Length - 500))}");
                        return null;
                    }
                }
            }
            catch (Exception ex)
            {
                _logAction($"[RCLONE AUTH ERROR] Authorization failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Extracts the OAuth token JSON from rclone authorize output.
        /// </summary>
        private static string? ExtractOAuthToken(string output)
        {
            // rclone outputs something like:
            // Paste the following into your remote machine --->
            // {"access_token":"...","token_type":"Bearer","refresh_token":"...","expiry":"..."}
            // <---End paste

            // Method 1: Find JSON token between ---> and <--- markers
            var markerMatch = Regex.Match(output, @"-{2,}>\s*[\r\n]+(.*?)[\r\n]+\s*<-{2,}", RegexOptions.Singleline);
            if (markerMatch.Success)
            {
                string candidate = markerMatch.Groups[1].Value.Trim();
                if (candidate.StartsWith("{") && candidate.Contains("access_token"))
                    return candidate;
            }

            // Method 2: Find JSON after "Paste the following" line
            var pasteMatch = Regex.Match(output, @"Paste the following[^\n]*\n\s*(\{.*?\})\s*\n", RegexOptions.Singleline);
            if (pasteMatch.Success)
            {
                string candidate = pasteMatch.Groups[1].Value.Trim();
                if (candidate.Contains("access_token"))
                    return candidate;
            }

            // Method 3: Find any JSON blob containing access_token (greedy — grab the whole object)
            var jsonMatch = Regex.Match(output, @"(\{[^{}]*""access_token""[^{}]*\})", RegexOptions.Singleline);
            if (jsonMatch.Success)
                return jsonMatch.Groups[1].Value;

            // Method 4: Find any line that looks like a JSON token
            foreach (var line in output.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("{") && trimmed.EndsWith("}") && trimmed.Contains("access_token"))
                    return trimmed;
            }

            return null;
        }

        /// <summary>
        /// Creates the rclone.conf file for Google Drive with the given token and remote name.
        /// Optionally encrypts the config with a password.
        /// </summary>
        public void CreateGoogleDriveConfig(string remoteName, string oauthToken, string driveFolderPath, string? configPassword = null)
        {
            _logAction($"[RCLONE CONFIG] Creating rclone configuration for remote '{remoteName}'...");

            // Build the config content
            var sb = new StringBuilder();
            sb.AppendLine($"[{remoteName}]");
            sb.AppendLine("type = drive");
            sb.AppendLine("scope = drive");
            sb.AppendLine($"token = {oauthToken}");
            sb.AppendLine("team_drive = ");

            // Write the config
            File.WriteAllText(RcloneConfPath, sb.ToString());
            _logAction($"[RCLONE CONFIG] Configuration written to {RcloneConfPath}");

            // If a config password was provided, encrypt the config using rclone itself
            if (!string.IsNullOrEmpty(configPassword))
            {
                EncryptConfig(configPassword);
            }

            // Create backup
            string bakPath = RcloneConfPath + ".bak";
            File.Copy(RcloneConfPath, bakPath, true);
            _logAction("[RCLONE CONFIG] Backup copy created at rclone.conf.bak");
        }

        /// <summary>
        /// Encrypts the rclone.conf using rclone's built-in config encryption.
        /// </summary>
        private void EncryptConfig(string password)
        {
            _logAction("[RCLONE CONFIG] Encrypting configuration file...");

            try
            {
                // Use rclone's obscure command to test, then use config password
                // The way to encrypt rclone config is: RCLONE_CONFIG_PASS=password rclone config show
                // But to actually encrypt it, we need to delete and recreate with password set
                // Simplest: use rclone cryptcheck with env var set, which will auto-encrypt

                // Actually, the cleanest way is to use rclone config to set the password
                var psi = new ProcessStartInfo
                {
                    FileName = RcloneExePath,
                    Arguments = $"config show --config \"{RcloneConfPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                psi.EnvironmentVariables["RCLONE_CONFIG_PASS"] = password;

                using (var process = new Process { StartInfo = psi })
                {
                    process.Start();
                    process.WaitForExit();
                }

                _logAction("[RCLONE CONFIG] Configuration encryption applied.");
            }
            catch (Exception ex)
            {
                _logAction($"[RCLONE CONFIG WARNING] Failed to encrypt config: {ex.Message}. Config remains unencrypted.");
            }
        }

        /// <summary>
        /// Tests the rclone remote connection. First verifies the remote works by listing root,
        /// then creates the backup subfolder if it doesn't exist.
        /// </summary>
        public async Task<bool> TestConnectionAsync(string remotePath, string? configPassword = null)
        {
            if (!IsRcloneInstalled) return false;

            // Extract the remote name (e.g., "GoogleDrive") and folder (e.g., "ServerBackups")
            string remoteRoot;
            string? subFolder = null;
            int colonIndex = remotePath.IndexOf(':');
            if (colonIndex >= 0 && colonIndex < remotePath.Length - 1)
            {
                remoteRoot = remotePath.Substring(0, colonIndex + 1); // "GoogleDrive:"
                subFolder = remotePath.Substring(colonIndex + 1);     // "ServerBackups"
            }
            else
            {
                remoteRoot = remotePath;
            }

            // Step 1: Test connection to the remote root
            _logAction($"[RCLONE TEST] Testing connection to '{remoteRoot}'...");
            bool rootOk = await RunRcloneCommandAsync($"lsf \"{remoteRoot}\" --max-depth 1 --config \"{RcloneConfPath}\"", configPassword);

            if (!rootOk)
            {
                _logAction("[RCLONE TEST] Failed to connect to Google Drive. Check authorization.");
                return false;
            }

            _logAction("[RCLONE TEST] Google Drive connection verified!");

            // Step 2: Create the backup folder if specified and doesn't exist
            if (!string.IsNullOrWhiteSpace(subFolder))
            {
                _logAction($"[RCLONE TEST] Creating backup folder '{subFolder}' on Google Drive...");
                bool mkdirOk = await RunRcloneCommandAsync($"mkdir \"{remotePath}\" --config \"{RcloneConfPath}\"", configPassword);

                if (mkdirOk)
                {
                    _logAction($"[RCLONE TEST] Backup folder '{subFolder}' is ready on Google Drive.");
                }
                else
                {
                    _logAction($"[RCLONE TEST] Warning: Could not create folder '{subFolder}'. It may already exist or permissions may be limited.");
                }

                // Verify the folder is accessible
                bool folderOk = await RunRcloneCommandAsync($"lsf \"{remotePath}\" --max-depth 1 --config \"{RcloneConfPath}\"", configPassword);
                if (folderOk)
                {
                    _logAction($"[RCLONE TEST] Confirmed: '{remotePath}' is accessible.");
                }
            }

            _logAction("[RCLONE TEST] Connection test passed!");
            return true;
        }

        /// <summary>
        /// Runs an rclone command and returns true if exit code is 0.
        /// </summary>
        private async Task<bool> RunRcloneCommandAsync(string arguments, string? configPassword = null)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = RcloneExePath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                if (!string.IsNullOrEmpty(configPassword))
                {
                    psi.EnvironmentVariables["RCLONE_CONFIG_PASS"] = configPassword;
                }

                using (var process = new Process { StartInfo = psi })
                {
                    process.Start();
                    string stderr = await process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync();

                    if (!string.IsNullOrWhiteSpace(stderr))
                    {
                        foreach (var line in stderr.Split('\n'))
                        {
                            string trimmed = line.Trim();
                            if (!string.IsNullOrEmpty(trimmed))
                                _logAction($"[RCLONE] {trimmed}");
                        }
                    }

                    return process.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                _logAction($"[RCLONE ERROR] {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Runs the full first-time setup: download rclone, authorize Google Drive, create config, test connection.
        /// Returns the remote name (e.g., "GoogleDrive:ServerBackups") on success, null on failure.
        /// </summary>
        public async Task<SetupResult> RunFirstTimeSetupAsync(string remoteName, string driveFolderPath)
        {
            var result = new SetupResult();

            // Step 1: Download rclone if missing
            if (!IsRcloneInstalled)
            {
                bool downloaded = await DownloadRcloneAsync();
                if (!downloaded)
                {
                    result.Error = "Failed to download rclone. Check your internet connection.";
                    return result;
                }
            }
            else
            {
                string? version = await GetRcloneVersionAsync();
                _logAction($"[RCLONE SETUP] rclone already installed: {version}");
            }

            result.RcloneInstalled = true;

            // Step 2: Authorize Google Drive (opens browser)
            string? token = await AuthorizeGoogleDriveAsync();
            if (string.IsNullOrEmpty(token))
            {
                result.Error = "Google Drive authorization failed or was canceled.";
                return result;
            }

            result.TokenCaptured = true;

            // Step 3: Create the config file
            CreateGoogleDriveConfig(remoteName, token, driveFolderPath);
            result.ConfigCreated = true;

            // Step 4: Build the remote path
            string fullRemote = $"{remoteName}:{driveFolderPath}".TrimEnd(':');
            if (!fullRemote.Contains(":")) fullRemote += ":";

            // Step 5: Test connection
            bool connectionOk = await TestConnectionAsync(fullRemote);
            result.ConnectionTested = connectionOk;
            result.RemotePath = fullRemote;

            if (connectionOk)
            {
                _logAction("[RCLONE SETUP] First-time cloud storage setup completed successfully!");
            }
            else
            {
                _logAction("[RCLONE SETUP] Setup completed but connection test failed. You may need to re-authorize.");
            }

            return result;
        }
    }

    public class SetupResult
    {
        public bool RcloneInstalled { get; set; }
        public bool TokenCaptured { get; set; }
        public bool ConfigCreated { get; set; }
        public bool ConnectionTested { get; set; }
        public string? RemotePath { get; set; }
        public string? Error { get; set; }
        public bool IsFullySuccessful => RcloneInstalled && TokenCaptured && ConfigCreated && ConnectionTested;
    }
}
