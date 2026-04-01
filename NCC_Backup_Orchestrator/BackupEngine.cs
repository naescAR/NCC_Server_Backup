using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NCC_Backup_Orchestrator
{
    public class TransferProgress
    {
        public double Percent { get; set; }
        public string Transferred { get; set; } = "";
        public string Speed { get; set; } = "";
        public string ETA { get; set; } = "";
        public string Status { get; set; } = "Idle";
    }

    public class BackupEngine
    {
        private readonly AppSettings _settings;
        private readonly Action<string> _logAction;
        private Action<TransferProgress>? _progressAction;
        private CancellationTokenSource? _cts;

        // Overall pipeline progress scaling
        // Full pipeline: Step1=0-45%, Step2=45-55%, Step3=55-95%, Step4/5=95-100%
        // Cloud-only: Step3=0-95%, Step4/5=95-100%
        private double _phaseStart = 0;
        private double _phaseEnd = 100;

        public BackupEngine(AppSettings settings, Action<string> logAction, Action<TransferProgress>? progressAction = null)
        {
            _settings = settings;
            _logAction = logAction;
            _progressAction = progressAction;
        }

        private void SetPhase(double overallStart, double overallEnd)
        {
            _phaseStart = overallStart;
            _phaseEnd = overallEnd;
        }

        private double ScaleToOverall(double stepPercent)
        {
            return _phaseStart + (stepPercent / 100.0) * (_phaseEnd - _phaseStart);
        }

        public async Task RunBackupPipelineAsync(bool forceRun = false)
        {
            _logAction("Initializing Backup Engine Pipeline...");
            ReportProgress("Initializing...", 0);

            // Impose 12-hour global timeout
            _cts = new CancellationTokenSource(TimeSpan.FromHours(12));
            var token = _cts.Token;

            try
            {
                // Register token cancellation callback strictly mapped to kill any lingering processes manually spawned during execution
                using (token.Register(KillChildProcesses))
                {
                    bool alreadyUploaded = Step0_CheckAlreadyUploadedToday();

                    if (alreadyUploaded && !forceRun)
                    {
                        _logAction("- STEP 0: Today's backup has already been uploaded to the cloud. BYPASSING pipeline.");
                        _logAction("Pipeline skipped — nothing to do.");
                        ReportProgress("Already complete for today.", 100);
                        return;
                    }

                    if (alreadyUploaded && forceRun)
                    {
                        _logAction("- STEP 0: Today's backup was already uploaded, but FORCE RUN requested. Proceeding with full pipeline.");
                    }

                    _logAction("- STEP 0: No completed upload detected for today. Proceeding with full pipeline.");

                    // Check for incomplete upload from a previous run (crash/reboot/network loss)
                    string? pendingMarker = ReadPendingUploadMarker();
                    if (pendingMarker != null)
                    {
                        _logAction("[RECOVERY] Found incomplete upload from previous run.");
                        _logAction("[RECOVERY] Will complete the upload after today's backup (rclone copy skips already-uploaded files).");
                        ClearPendingUploadMarker();
                    }

                    // Pre-Step 1: Free space on staging drive
                    await Step0_PreBackupCleanupAsync(token);

                    // Step 1 (Local Backup VSS) → Overall 0-50%
                    SetPhase(0, 50);
                    bool isStep1Success = false;
                    string? step1Error = null;
                    try
                    {
                        await Step1_ExecuteSystemStateBackupAsync(token);
                        isStep1Success = true;
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        // Check if this is a space issue — don't retry, it won't help
                        bool isSpaceError = ex.Message.Contains("exit code: -3") || ex.Message.Contains("not enough free space", StringComparison.OrdinalIgnoreCase);

                        if (isSpaceError)
                        {
                            _logAction($"[STEP 1 FAILED] Not enough free space on staging drive for backup.");
                            _logAction("[STEP 1] Skipping retry — space issues are not transient. Will still attempt cloud upload of existing backup data.");
                            step1Error = "Local backup failed: not enough free space on staging drive. Consider a larger staging drive.";
                        }
                        else
                        {
                            _logAction($"[STEP 1 RETRY] First attempt failed: {ex.Message}");
                            _logAction("[STEP 1 RETRY] Waiting 60s for VSS to stabilize, then retrying...");
                            await Task.Delay(60000, token);
                            ReportProgress("Retrying backup...", 0);
                            try
                            {
                                await Step1_ExecuteSystemStateBackupAsync(token);
                                isStep1Success = true;
                            }
                            catch (Exception retryEx) when (!token.IsCancellationRequested)
                            {
                                _logAction($"[STEP 1 FAILED] Retry also failed: {retryEx.Message}");
                                step1Error = $"Local backup failed after retry: {retryEx.Message}";
                            }
                        }
                    }

                    // Step 2: Log rotation only (no more spool/robocopy)
                    Step2_ExecuteLogRotation();

                    // Step 3 Cloud Upload → Overall 50-95%
                    // IMPORTANT: Run even if Step 1 failed — there may be existing backup data
                    // on S:\ from a previous day that was never uploaded (e.g., internet was down)
                    SetPhase(50, 95);
                    bool isStep3Success = false;
                    string sourceDir = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "WindowsImageBackup");
                    bool hasBackupData = Directory.Exists(sourceDir);

                    if (!isStep1Success && !hasBackupData)
                    {
                        _logAction("[STEP 3] Skipped — no local backup data exists to upload.");
                    }
                    else
                    {
                        if (!isStep1Success)
                        {
                            _logAction("[STEP 3] Local backup failed, but existing backup data found on staging drive. Attempting cloud upload of existing data...");
                        }

                        try
                        {
                            await Step3_ExecuteCloudUploadAsync(token);
                            isStep3Success = true;
                        }
                        catch (Exception ex)
                        {
                            _logAction($"[STEP 3 ERROR] Cloud upload failed: {ex.Message}. Skipping to Finalize...");
                        }
                    }

                    // Step 4 GFS Cloud Retention → Overall 95-98%
                    SetPhase(95, 98);
                    if (isStep3Success)
                    {
                        try
                        {
                            await Step4_ExecuteSmartGfsRetentionAsync(token);
                        }
                        catch (Exception ex)
                        {
                            _logAction($"[STEP 4 ERROR] GFS Retention failed: {ex.Message}");
                        }
                    }

                    // Step 5 (Finalize / Notifications) → Overall 98-100%
                    SetPhase(98, 100);
                    _logAction("[STEP 5] Finalize & Email Notification...");
                    ReportProgress("Sending notification...", 0);
                    string? logFile = null;
                    try
                    {
                        string logDir = string.IsNullOrWhiteSpace(_settings.LogDir) ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs") : _settings.LogDir;
                        if (Directory.Exists(logDir))
                            logFile = Directory.GetFiles(logDir, "BackupLog_*.txt").OrderByDescending(f => f).FirstOrDefault();
                    }
                    catch { }

                    // Determine overall status and error message for email
                    bool overallSuccess = isStep1Success && isStep3Success;
                    string? errorMsg = null;
                    if (!isStep1Success && !isStep3Success)
                        errorMsg = $"Both local backup and cloud upload failed. Local: {step1Error ?? "unknown error"}";
                    else if (!isStep1Success)
                        errorMsg = $"WARNING: {step1Error ?? "Local backup failed"} — but cloud upload of existing data succeeded.";
                    else if (!isStep3Success)
                        errorMsg = "Cloud upload failed — local backup is intact on staging drive.";

                    await EmailNotifier.SendBackupReportAsync(_settings, logFile, overallSuccess, errorMsg);

                    ReportProgress(overallSuccess ? "Backup complete!" : "Completed with errors", 100);
                    _logAction(overallSuccess ? "Backup Pipeline Completed Successfully." : $"Backup Pipeline Completed With Errors: {errorMsg}");
                }
            }
            catch (OperationCanceledException)
            {
                ReportProgress("Canceled", 0);
                _logAction("WARNING: Backup Pipeline was CANCELED or timed out (12-hour cap reached).");
                string? cancelLogFile = GetLatestLogFile();
                await EmailNotifier.SendBackupReportAsync(_settings, cancelLogFile, false, "Backup operation was manually canceled or hit the 12-hour engine timeout.");
            }
            catch (Exception ex)
            {
                _logAction($"CRITICAL PIPELINE ERROR: {ex.Message}");
                string? errorLogFile = GetLatestLogFile();
                await EmailNotifier.SendBackupReportAsync(_settings, errorLogFile, false, ex.Message);
            }
            finally
            {
                // Step 5 Post-Flight VSS Sweeper
                _logAction("[STEP 5] Engaging Post-Flight VSS Sweeper to destroy orphaned local shadow copies...");
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "vssadmin",
                        Arguments = "delete shadows /all /quiet",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };

                    using (var process = Process.Start(psi))
                    {
                        process?.WaitForExit();
                    }
                    _logAction("[STEP 5] VSS Sweeper complete. Shadow copies destroyed.");
                }
                catch (Exception ex)
                {
                    _logAction($"[STEP 5 ERROR] Failed to execute VSS Sweeper: {ex.Message}");
                }

                _cts?.Dispose();
                _cts = null;
            }
        }

        public async Task RunCloudSyncOnlyAsync()
        {
            _logAction("Initializing Cloud-Only Sync Pipeline (skipping local backup)...");
            ReportProgress("Starting cloud upload...", 0);

            _cts = new CancellationTokenSource(TimeSpan.FromHours(12));
            var token = _cts.Token;

            try
            {
                using (token.Register(KillChildProcesses))
                {
                    // Step 3 Cloud Upload → Overall 0-95%
                    // rclone copy naturally resumes — skips files already on the remote
                    SetPhase(0, 95);
                    await Step3_ExecuteCloudUploadAsync(token);

                    // Step 4 GFS Cloud Retention → Overall 95-100%
                    SetPhase(95, 100);
                    try
                    {
                        await Step4_ExecuteSmartGfsRetentionAsync(token);
                    }
                    catch (Exception ex)
                    {
                        _logAction($"[STEP 4 ERROR] GFS Retention failed: {ex.Message}");
                    }

                    ReportProgress("Cloud upload complete!", 100);
                    _logAction("Cloud-Only Upload Pipeline completed successfully.");
                }
            }
            catch (OperationCanceledException)
            {
                _logAction("WARNING: Cloud upload was CANCELED or timed out.");
            }
            catch (Exception ex)
            {
                _logAction($"CLOUD UPLOAD ERROR: {ex.Message}");
                throw;
            }
            finally
            {
                _cts.Dispose();
                _cts = null;
            }
        }

        public void CancelBackup()
        {
            if (_cts != null && !_cts.IsCancellationRequested)
            {
                _logAction("Abort requested by User. Canceling operations and triggering process sweeps...");
                _cts.Cancel();
            }
            else
            {
                _logAction("No active backup operation to cancel.");
            }
        }

        private bool Step0_CheckAlreadyUploadedToday()
        {
            try
            {
                string markerDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "markers");
                string todayMarker = Path.Combine(markerDir, $".uploaded_{DateTime.Now:yyyy-MM-dd}");
                return File.Exists(todayMarker);
            }
            catch (Exception ex)
            {
                _logAction($"Error checking upload markers: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Pre-backup cleanup: free space on staging drive by removing old wbadmin versions
        /// and cleaning up leftover directories (old Spool folder, rclone cache).
        /// Since cloud has GFS retention, we only need 1 local version.
        /// </summary>
        private async Task Step0_PreBackupCleanupAsync(CancellationToken token)
        {
            _logAction("[PRE-BACKUP] Running staging drive cleanup to maximize free space...");

            // 1. Delete old Spool directory if it exists (leftover from before spool was eliminated)
            string spoolDir = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "Spool");
            if (Directory.Exists(spoolDir))
            {
                try
                {
                    _logAction($"[PRE-BACKUP] Removing old Spool directory: {spoolDir}");
                    Directory.Delete(spoolDir, true);
                    _logAction("[PRE-BACKUP] Old Spool directory deleted.");
                }
                catch (Exception ex)
                {
                    _logAction($"[PRE-BACKUP WARNING] Could not delete old Spool directory: {ex.Message}");
                }
            }

            // 2. Clean rclone cache directory
            string cacheDir = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "NCC_Cache");
            if (Directory.Exists(cacheDir))
            {
                try
                {
                    _logAction($"[PRE-BACKUP] Cleaning rclone cache: {cacheDir}");
                    Directory.Delete(cacheDir, true);
                    _logAction("[PRE-BACKUP] Rclone cache cleared.");
                }
                catch (Exception ex)
                {
                    _logAction($"[PRE-BACKUP WARNING] Could not clear rclone cache: {ex.Message}");
                }
            }

            // 3. Tell wbadmin to keep only the latest backup version (free space for new incremental)
            // Cloud GFS handles long-term retention, so 1 local version is sufficient
            bool wbadminCleanupOk = await TryWbadminCleanupAsync(token);

            // 4. If wbadmin cleanup failed (Catastrophic failure / corrupt catalog), auto-recover
            if (!wbadminCleanupOk)
            {
                await AutoRecoverCorruptCatalogAsync(token);
            }

            // 4b. Manual pruning of old backup subfolders
            // After a catalog reset, wbadmin delete backup -keepVersions:1 returns "No backup found"
            // even though WindowsImageBackup still has data. This leaves multiple "Backup YYYY-MM-DD HHMMSS"
            // subfolders, and rclone uploads ALL of them — doubling or tripling upload size.
            // Fix: scan for multiple backup subfolders and delete all but the most recent.
            await PruneOldBackupSubfoldersAsync(token);

            // 5. Check free space — if still critically low, force-clean as last resort
            double freeGbAfterCleanup = GetStagingDriveFreeGb();
            double minimumFreeGb = 25.0; // wbadmin -allCritical needs headroom for VHD diff writes

            if (freeGbAfterCleanup < minimumFreeGb)
            {
                _logAction($"[PRE-BACKUP] WARNING: Only {freeGbAfterCleanup:F1} GB free — below {minimumFreeGb:F0} GB minimum for reliable backup.");
                _logAction("[PRE-BACKUP] Force-cleaning WindowsImageBackup to reclaim space. Cloud GFS has your retention history.");
                await ForceCleanStagingDriveAsync(token);
            }

            // 6. Report final free space
            double finalFreeGb = GetStagingDriveFreeGb();
            if (finalFreeGb >= 0)
                _logAction($"[PRE-BACKUP] Staging drive has {finalFreeGb:F1} GB free after cleanup.");
        }

        /// <summary>
        /// Attempts wbadmin delete backup -keepVersions:1. Returns true if succeeded or only 1 version exists.
        /// Returns false if wbadmin reported "Catastrophic failure" or other hard errors.
        /// </summary>
        private async Task<bool> TryWbadminCleanupAsync(CancellationToken token)
        {
            try
            {
                _logAction("[PRE-BACKUP] Pruning old local backup versions (keeping latest 1)...");
                var outputBuilder = new StringBuilder();
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c wbadmin delete backup -backupTarget:{_settings.StagingDrive.TrimEnd('\\')} -keepVersions:1 -quiet",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var process = new Process { StartInfo = psi })
                {
                    process.OutputDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                        {
                            _logAction($"[wbadmin cleanup] {e.Data}");
                            outputBuilder.AppendLine(e.Data);
                        }
                    };
                    process.ErrorDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                        {
                            _logAction($"[wbadmin cleanup] {e.Data}");
                            outputBuilder.AppendLine(e.Data);
                        }
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    await process.WaitForExitAsync(token);

                    string fullOutput = outputBuilder.ToString();
                    bool hasCatastrophic = fullOutput.Contains("Catastrophic failure", StringComparison.OrdinalIgnoreCase);
                    bool hasDeleteFailed = fullOutput.Contains("The delete operation failed", StringComparison.OrdinalIgnoreCase);

                    if (process.ExitCode == 0 && !hasCatastrophic)
                    {
                        _logAction("[PRE-BACKUP] Old backup versions pruned successfully.");
                        return true;
                    }

                    if (hasCatastrophic || hasDeleteFailed)
                    {
                        _logAction("[PRE-BACKUP] wbadmin cleanup FAILED with catalog corruption (Catastrophic failure).");
                        return false;
                    }

                    // Non-zero exit but not catastrophic — could be "no backups to delete"
                    _logAction($"[PRE-BACKUP] Backup pruning returned exit code {process.ExitCode} (may be OK if only 1 version exists).");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logAction($"[PRE-BACKUP WARNING] Could not prune old backup versions: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Manually prunes old backup subfolders from WindowsImageBackup, keeping only the most recent.
        /// wbadmin stores backups as: WindowsImageBackup\SERVER\Backup YYYY-MM-DD HHMMSS\
        /// After a catalog reset, wbadmin can't manage these via keepVersions — so we clean up manually.
        /// This prevents rclone from uploading multiple backup versions (e.g., 143 GB instead of 37 GB).
        /// </summary>
        private async Task PruneOldBackupSubfoldersAsync(CancellationToken token)
        {
            try
            {
                string wibPath = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "WindowsImageBackup");
                if (!Directory.Exists(wibPath)) return;

                // Find the server name folder (e.g., WindowsImageBackup\WIN-55RVHBG7PES\)
                var serverDirs = Directory.GetDirectories(wibPath);
                if (serverDirs.Length == 0) return;

                foreach (string serverDir in serverDirs)
                {
                    // Find all "Backup YYYY-MM-DD HHMMSS" subfolders
                    var backupDirs = Directory.GetDirectories(serverDir)
                        .Where(d => Path.GetFileName(d).StartsWith("Backup ", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(d => Path.GetFileName(d)) // Lexicographic sort = newest first (date format sorts correctly)
                        .ToList();

                    if (backupDirs.Count <= 1)
                    {
                        _logAction($"[PRE-BACKUP] Local backup versions: {backupDirs.Count} — no old versions to prune.");
                        continue;
                    }

                    _logAction($"[PRE-BACKUP] Found {backupDirs.Count} backup versions in {Path.GetFileName(serverDir)}. Keeping newest, removing {backupDirs.Count - 1} old version(s)...");
                    _logAction($"[PRE-BACKUP] Keeping: {Path.GetFileName(backupDirs[0])}");

                    // Delete all but the newest
                    for (int i = 1; i < backupDirs.Count; i++)
                    {
                        string oldDir = backupDirs[i];
                        string dirName = Path.GetFileName(oldDir);
                        try
                        {
                            long sizeBytes = 0;
                            try { sizeBytes = GetDirectorySize(new DirectoryInfo(oldDir)); } catch { }
                            double sizeGb = sizeBytes / (1024.0 * 1024 * 1024);
                            _logAction($"[PRE-BACKUP] Removing old backup: {dirName} ({sizeGb:F1} GB)...");

                            // Use rd /s /q for speed and reliability
                            var psi = new ProcessStartInfo
                            {
                                FileName = "cmd.exe",
                                Arguments = $"/c rd /s /q \"{oldDir}\"",
                                UseShellExecute = false,
                                RedirectStandardOutput = true,
                                RedirectStandardError = true,
                                CreateNoWindow = true,
                                WindowStyle = ProcessWindowStyle.Hidden
                            };

                            using (var process = new Process { StartInfo = psi })
                            {
                                process.Start();
                                await process.WaitForExitAsync(token);
                            }

                            if (!Directory.Exists(oldDir))
                            {
                                _logAction($"[PRE-BACKUP] Removed: {dirName}");
                            }
                            else
                            {
                                // Fallback
                                _logAction($"[PRE-BACKUP] rd /s /q didn't fully remove {dirName}. Trying Directory.Delete...");
                                try { Directory.Delete(oldDir, true); } catch { }
                                _logAction(Directory.Exists(oldDir)
                                    ? $"[PRE-BACKUP WARNING] Could not fully remove {dirName} — may need wbengine stopped."
                                    : $"[PRE-BACKUP] Removed: {dirName}");
                            }
                        }
                        catch (Exception ex)
                        {
                            _logAction($"[PRE-BACKUP WARNING] Failed to remove {dirName}: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logAction($"[PRE-BACKUP WARNING] Manual backup folder pruning failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Recovers from a corrupted wbadmin backup catalog by resetting the catalog
        /// and removing stale backup metadata. This allows wbadmin to start fresh.
        /// </summary>
        private async Task AutoRecoverCorruptCatalogAsync(CancellationToken token)
        {
            _logAction("[AUTO-RECOVERY] ═══════════════════════════════════════════════════════════");
            _logAction("[AUTO-RECOVERY] Corrupt wbadmin catalog detected. Starting automated recovery...");
            _logAction("[AUTO-RECOVERY] Cloud GFS retention holds your backup history — local data is expendable.");
            _logAction("[AUTO-RECOVERY] ═══════════════════════════════════════════════════════════");

            // Step A: Stop the Windows Backup Engine service FIRST to release file locks on VHDs
            // If wbengine is running, it holds locks on the VHD files in WindowsImageBackup
            // and any deletion attempt will hang or fail silently
            try
            {
                _logAction("[AUTO-RECOVERY] Step 1/4: Stopping Windows Backup Engine service (release file locks)...");
                var stopPsi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c net stop wbengine /y 2>&1",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var process = new Process { StartInfo = stopPsi })
                {
                    process.OutputDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[AUTO-RECOVERY] {e.Data}"); };
                    process.Start();
                    process.BeginOutputReadLine();
                    await process.WaitForExitAsync(token);
                }
                // Give the service a moment to fully release file handles
                await Task.Delay(3000, token);
                _logAction("[AUTO-RECOVERY] Backup engine service stopped.");
            }
            catch (Exception ex)
            {
                _logAction($"[AUTO-RECOVERY] Service stop note: {ex.Message} (will attempt cleanup anyway)");
            }

            // Step B: Reset the wbadmin backup catalog
            try
            {
                _logAction("[AUTO-RECOVERY] Step 2/4: Resetting wbadmin backup catalog...");
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c wbadmin delete catalog -quiet",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var process = new Process { StartInfo = psi })
                {
                    process.OutputDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[AUTO-RECOVERY] {e.Data}"); };
                    process.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[AUTO-RECOVERY] {e.Data}"); };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    await process.WaitForExitAsync(token);

                    _logAction($"[AUTO-RECOVERY] Catalog reset completed (exit code: {process.ExitCode}).");
                }
            }
            catch (Exception ex)
            {
                _logAction($"[AUTO-RECOVERY] Catalog reset encountered error: {ex.Message}");
            }

            // Step C: Remove stale WindowsImageBackup folder on staging drive
            // Now that wbengine is stopped and catalog is cleared, files should be unlocked
            string wibPath = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "WindowsImageBackup");
            if (Directory.Exists(wibPath))
            {
                try
                {
                    // Calculate size for logging
                    long folderSizeBytes = 0;
                    try { folderSizeBytes = GetDirectorySize(new DirectoryInfo(wibPath)); } catch { }
                    double folderSizeGb = folderSizeBytes / (1024.0 * 1024 * 1024);
                    _logAction($"[AUTO-RECOVERY] Step 3/4: Removing stale backup data ({folderSizeGb:F1} GB) from {wibPath}...");
                    _logAction("[AUTO-RECOVERY] This may take several minutes for large backup sets. Please wait...");

                    // Use cmd /c rd /s /q — fast, reliable, no file locks since wbengine is stopped
                    var psi = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/c rd /s /q \"{wibPath}\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };

                    using (var process = new Process { StartInfo = psi })
                    {
                        process.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[AUTO-RECOVERY] {e.Data}"); };
                        process.Start();
                        process.BeginErrorReadLine();
                        await process.WaitForExitAsync(token);
                    }

                    // Verify deletion
                    if (!Directory.Exists(wibPath))
                    {
                        _logAction("[AUTO-RECOVERY] Stale backup data removed successfully.");
                    }
                    else
                    {
                        _logAction("[AUTO-RECOVERY] rd /s /q did not fully remove directory. Trying Directory.Delete...");
                        try { Directory.Delete(wibPath, true); } catch { }

                        if (Directory.Exists(wibPath))
                        {
                            _logAction("[AUTO-RECOVERY] WARNING: Some files remain (may be locked). Will attempt force-clean later.");
                        }
                        else
                        {
                            _logAction("[AUTO-RECOVERY] Directory.Delete succeeded.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logAction($"[AUTO-RECOVERY] Could not fully remove {wibPath}: {ex.Message}");
                    _logAction("[AUTO-RECOVERY] Falling back to file-by-file deletion...");
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(wibPath, "*", SearchOption.AllDirectories))
                        {
                            try { File.Delete(file); } catch { }
                        }
                        try { Directory.Delete(wibPath, true); } catch { }
                    }
                    catch { }
                }
            }
            else
            {
                _logAction("[AUTO-RECOVERY] Step 3/4: No WindowsImageBackup directory found — already clean.");
            }

            // Step D: Restart the Windows Backup Engine service for the fresh backup
            try
            {
                _logAction("[AUTO-RECOVERY] Step 4/4: Restarting Windows Backup Engine service...");
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c net start wbengine 2>&1",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var process = new Process { StartInfo = psi })
                {
                    process.OutputDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[AUTO-RECOVERY] {e.Data}"); };
                    process.Start();
                    process.BeginOutputReadLine();
                    await process.WaitForExitAsync(token);
                }
                _logAction("[AUTO-RECOVERY] Backup engine service restarted.");
            }
            catch (Exception ex)
            {
                _logAction($"[AUTO-RECOVERY] Service restart note: {ex.Message} (non-critical — wbadmin will start it on demand)");
            }

            _logAction("[AUTO-RECOVERY] ═══════════════════════════════════════════════════════════");
            _logAction("[AUTO-RECOVERY] Recovery complete. Next backup will be a fresh full backup.");
            _logAction("[AUTO-RECOVERY] This is expected — wbadmin -allCritical will create a new baseline.");
            _logAction("[AUTO-RECOVERY] ═══════════════════════════════════════════════════════════");
        }

        /// <summary>
        /// Last-resort cleanup: forcibly removes WindowsImageBackup when staging drive is critically low.
        /// Only called when free space is below the minimum threshold AFTER catalog recovery was attempted.
        /// </summary>
        private async Task ForceCleanStagingDriveAsync(CancellationToken token)
        {
            string wibPath = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "WindowsImageBackup");

            if (!Directory.Exists(wibPath))
            {
                _logAction("[FORCE-CLEAN] No WindowsImageBackup directory to clean.");
                return;
            }

            try
            {
                _logAction($"[FORCE-CLEAN] Deleting {wibPath} to reclaim space for fresh backup...");

                // Try wbadmin delete first (cleanest method)
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c wbadmin delete backup -backupTarget:{_settings.StagingDrive.TrimEnd('\\')} -keepVersions:0 -quiet",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var process = new Process { StartInfo = psi })
                {
                    process.Start();
                    await process.WaitForExitAsync(token);
                }

                // If directory still exists, brute-force delete it
                if (Directory.Exists(wibPath))
                {
                    _logAction("[FORCE-CLEAN] wbadmin could not clean up — using direct filesystem deletion...");
                    Directory.Delete(wibPath, true);
                }

                _logAction("[FORCE-CLEAN] Staging drive cleaned. Fresh full backup will be created.");
            }
            catch (Exception ex)
            {
                _logAction($"[FORCE-CLEAN] Error during cleanup: {ex.Message}");
                _logAction("[FORCE-CLEAN] Attempting file-by-file cleanup...");

                // Last resort: delete files individually (some may be locked by wbengine)
                try
                {
                    foreach (var file in Directory.EnumerateFiles(wibPath, "*", SearchOption.AllDirectories))
                    {
                        try { File.Delete(file); } catch { }
                    }
                    // Try removing empty directory tree
                    try { Directory.Delete(wibPath, true); } catch { }
                    _logAction("[FORCE-CLEAN] File-by-file cleanup completed (some files may remain if locked).");
                }
                catch (Exception innerEx)
                {
                    _logAction($"[FORCE-CLEAN] File-by-file cleanup error: {innerEx.Message}");
                }
            }
        }

        /// <summary>Returns free GB on the staging drive, or -1 on error.</summary>
        private double GetStagingDriveFreeGb()
        {
            try
            {
                string? root = Path.GetPathRoot(_settings.StagingDrive);
                if (!string.IsNullOrEmpty(root))
                {
                    var driveInfo = new DriveInfo(root!);
                    return (double)driveInfo.AvailableFreeSpace / (1024 * 1024 * 1024);
                }
            }
            catch { }
            return -1;
        }

        private void WriteUploadMarker()
        {
            try
            {
                string markerDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "markers");
                Directory.CreateDirectory(markerDir);

                // Clean up old markers (keep last 7 days)
                foreach (var file in Directory.GetFiles(markerDir, ".uploaded_*"))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if (fi.CreationTime < DateTime.Now.AddDays(-7))
                            fi.Delete();
                    }
                    catch { }
                }

                string todayMarker = Path.Combine(markerDir, $".uploaded_{DateTime.Now:yyyy-MM-dd}");
                File.WriteAllText(todayMarker, DateTime.Now.ToString("o"));
                _logAction("[MARKER] Upload completion marker written for today.");
            }
            catch (Exception ex)
            {
                _logAction($"[MARKER WARNING] Failed to write upload marker: {ex.Message}");
            }
        }

        // --- Pending Upload Marker System ---
        // Tracks incomplete uploads so they can be resumed after crash/reboot/network loss.
        // Written BEFORE rclone starts, cleared AFTER rclone succeeds.

        private static string PendingMarkerPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "markers", ".pending_upload");

        private void WritePendingUploadMarker(string remoteFolderName)
        {
            try
            {
                string markerDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "markers");
                Directory.CreateDirectory(markerDir);
                File.WriteAllText(PendingMarkerPath, remoteFolderName);
                _logAction($"[MARKER] Pending upload marker written: {remoteFolderName}");
            }
            catch (Exception ex)
            {
                _logAction($"[MARKER WARNING] Failed to write pending upload marker: {ex.Message}");
            }
        }

        private void ClearPendingUploadMarker()
        {
            try
            {
                if (File.Exists(PendingMarkerPath))
                {
                    File.Delete(PendingMarkerPath);
                    _logAction("[MARKER] Pending upload marker cleared (upload verified complete).");
                }
            }
            catch (Exception ex)
            {
                _logAction($"[MARKER WARNING] Failed to clear pending upload marker: {ex.Message}");
            }
        }

        private string? ReadPendingUploadMarker()
        {
            try
            {
                if (File.Exists(PendingMarkerPath))
                {
                    string folderName = File.ReadAllText(PendingMarkerPath).Trim();
                    if (!string.IsNullOrWhiteSpace(folderName))
                        return folderName;
                }
            }
            catch { }
            return null;
        }

        private void KillChildProcesses()
        {
            _logAction("Cancellation token fired: Executing aggressive Process tree kill ('robocopy', 'rclone', 'wbadmin')...");

            // Silently execute wbadmin stop job -quiet to halt block level VSS writers
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "wbadmin",
                    Arguments = "stop job -quiet",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var process = Process.Start(psi))
                {
                    process?.WaitForExit();
                }
            }
            catch { /* Ignore missing or failure */ }

            string[] targets = { "rclone", "robocopy", "7z" }; // Included 7z ahead of time for compression
            
            try
            {
                var processes = Process.GetProcesses();
                foreach (var p in processes)
                {
                    if (targets.Any(t => p.ProcessName.Equals(t, StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            _logAction($"Killing {p.ProcessName} (PID: {p.Id})...");
                            p.Kill(); // In .NET Core/.NET 5+, parameterless Kill() kills the entire tree if possible, though Kill(true) is strictly .NET 6+
                        }
                        catch (Exception ex)
                        {
                            _logAction($"Failed to kill {p.ProcessName}: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logAction($"Error scanning for active processes during cancellation: {ex.Message}");
            }
        }

        private async Task Step1_ExecuteSystemStateBackupAsync(CancellationToken token)
        {
            ReportProgress("Full Server Backup running...", 0);
            _logAction($"[STEP 1] Initializing Full Server Backup (All Critical Volumes) to {_settings.StagingDrive}...");
            _logAction("[STEP 1] Mode: -allCritical (bare-metal recovery capable, automatic incremental after first full)");

            // -allCritical: backs up ALL volumes needed to restore the server from scratch
            //   Includes: OS drive, EFI partition, system state, boot files, all critical volumes
            //   First run = full backup, subsequent runs = automatic block-level incremental
            //   This gives enterprise-grade disaster recovery with minimal daily transfer sizes
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c wbadmin start backup -backupTarget:{_settings.StagingDrive.TrimEnd('\\')} -allCritical -quiet",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using (var process = new Process { StartInfo = psi })
            {
                // Hook up live log streaming to the UI Console
                process.OutputDataReceived += (s, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    _logAction($"[wbadmin] {e.Data}");

                    // Parse "Overall progress: XX%." for progress bar
                    var match = Regex.Match(e.Data, @"Overall progress:\s*(\d+)%");
                    if (match.Success)
                    {
                        double pct = double.Parse(match.Groups[1].Value);
                        ReportProgress($"Full Server Backup ({pct:0}%)", pct);
                    }
                    else if (e.Data.Contains("Found (") && e.Data.Contains(") files"))
                    {
                        ReportProgress("Scanning files...", 0);
                    }
                    else if (e.Data.Contains("Creating a shadow copy"))
                    {
                        ReportProgress("Creating VSS shadow copy...", 0);
                    }
                };
                process.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[wbadmin ERROR] {e.Data}"); };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                await process.WaitForExitAsync(token);

                if (process.ExitCode != 0)
                {
                    if (token.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("wbadmin was terminated due to cancellation.");
                    }
                    throw new Exception($"wbadmin full server backup failed with exit code: {process.ExitCode}.");
                }
            }

            _logAction("[STEP 1] Full Server Backup completed successfully.");
        }

        private void Step2_ExecuteLogRotation()
        {
            _logAction("[STEP 2] Executing Log Rotation...");
            try
            {
                if (Directory.Exists(_settings.LogDir))
                {
                    var logDi = new DirectoryInfo(_settings.LogDir);
                    var oldLogs = logDi.GetFiles("BackupLog_*.txt").Where(f => f.CreationTime < DateTime.Now.AddDays(-30));

                    int deletedLogs = 0;
                    foreach (var oldLog in oldLogs)
                    {
                        try
                        {
                            oldLog.Delete();
                            deletedLogs++;
                        }
                        catch (IOException)
                        {
                            // Gracefully skip files locked by another process (like the active DirectLogger)
                        }
                        catch (Exception ex)
                        {
                            _logAction($"[CLEANUP ERROR] Unknown error deleting log {oldLog.Name}: {ex.Message}");
                        }
                    }

                    if (deletedLogs > 0)
                    {
                        _logAction($"[STEP 2] Deleted {deletedLogs} log files older than 30 days.");
                    }
                    else
                    {
                        _logAction("[STEP 2] Log rotation complete (no old logs found).");
                    }
                }
            }
            catch (Exception ex)
            {
                _logAction($"[STEP 2 ERROR] Failed to execute Log Rotation logic: {ex.Message}");
            }
        }

        private async Task Step3_ExecuteCloudUploadAsync(CancellationToken token)
        {
            _logAction("[STEP 3] Initializing Cloud Upload (Staging Drive → Google Drive)...");

            string rcloneConfPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rclone.conf");
            string rcloneConfBakPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rclone.conf.bak");
            string rcloneExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rclone.exe");

            if (!File.Exists(rcloneExe))
            {
                throw new FileNotFoundException("rclone.exe not found in application directory.");
            }

            // Internet connectivity check — wait up to 5 minutes for network
            _logAction("[STEP 3] Verifying internet connectivity...");
            bool connected = false;
            for (int attempt = 1; attempt <= 10; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using (var ping = new System.Net.NetworkInformation.Ping())
                    {
                        var reply = ping.Send("8.8.8.8", 3000);
                        if (reply.Status == System.Net.NetworkInformation.IPStatus.Success)
                        {
                            connected = true;
                            break;
                        }
                    }
                }
                catch { }

                if (attempt < 10)
                {
                    _logAction($"[STEP 3] No internet (attempt {attempt}/10). Retrying in 30s...");
                    await Task.Delay(30000, token);
                }
            }

            if (!connected)
            {
                throw new IOException("No internet connectivity after 5 minutes of retrying. Cloud upload aborted. Will retry on next run.");
            }
            _logAction("[STEP 3] Internet connectivity confirmed.");

            // Source is the WindowsImageBackup folder on the staging drive
            string sourceDir = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "WindowsImageBackup");
            if (!Directory.Exists(sourceDir))
            {
                throw new DirectoryNotFoundException($"No backup found at {sourceDir}. Run a full backup first.");
            }

            // Upload to a FIXED remote path (not date-stamped).
            // rclone copy only uploads NEW/CHANGED files — existing files on the remote are skipped.
            // This means Day 1 is a full upload, but subsequent days only upload the new backup subfolder.
            // wbadmin already creates date-stamped subfolders (e.g., "Backup 2026-03-19 125552")
            // so each day's backup is in its own subfolder and won't overwrite previous ones.
            string remoteTarget = _settings.RcloneRemote;

            // Write pending marker BEFORE upload starts so we can resume if interrupted
            WritePendingUploadMarker("incremental");

            _logAction($"[STEP 3] Source: {sourceDir}");
            _logAction($"[STEP 3] Destination: {remoteTarget}");
            _logAction("[STEP 3] Incremental mode — rclone copy will skip already-uploaded files (only new backup data transfers).");

            if (File.Exists(rcloneConfPath))
            {
                _logAction("Backing up rclone.conf to .bak before upload...");
                File.Copy(rcloneConfPath, rcloneConfBakPath, true);
            }

            var psi = new ProcessStartInfo
            {
                FileName = rcloneExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            // Decrypt rclone config password from DPAPI — scoped tightly, goes out of scope after assignment
            psi.EnvironmentVariables["RCLONE_CONFIG_PASS"] = SettingsManager.DecryptSecret(_settings.EncryptedRclonePassword) ?? string.Empty;

            string bandwidthArgs = _settings.EnableThrottle ? "--bwlimit 8.5M" : "";
            string cacheDir = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "NCC_Cache");
            psi.Arguments = $"copy \"{sourceDir}\" \"{remoteTarget}\" " +
                            $"--config \"{rcloneConfPath}\" " +
                            $"--cache-dir \"{cacheDir}\" " +
                            $"--exclude \"System Volume Information/**\" --exclude \"$RECYCLE.BIN/**\" " +
                            $"--exclude \"SPPMetadataCache/**\" " +
                            $"--retries 3 --low-level-retries 10 --contimeout 60s --tpslimit 8 " +
                            $"--stats 5s --stats-one-line -v {bandwidthArgs}";

            ReportProgress("Uploading to Google Drive...", 0);

            using (var process = new Process { StartInfo = psi })
            {
                process.OutputDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[rclone] {e.Data}"); };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;

                    // Parse stats-one-line output for progress
                    if (e.Data.Contains("Transferred:") && e.Data.Contains("%"))
                    {
                        ParseRcloneProgress(e.Data);
                    }
                    else if (e.Data.Contains("ERROR"))
                    {
                        _logAction($"[rclone ERROR] {e.Data}");
                    }
                    else if (!e.Data.Contains("Transferred:") && !e.Data.Contains("Elapsed time:") && !e.Data.Contains("Checks:"))
                    {
                        _logAction($"[rclone] {e.Data}");
                    }
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                await process.WaitForExitAsync(token);

                if (process.ExitCode != 0)
                {
                    if (token.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("Rclone upload was terminated due to cancellation.");
                    }
                    throw new Exception($"Rclone copy failed with exit code: {process.ExitCode}.");
                }
            }

            // Post-upload verification: rclone size check to confirm data landed
            _logAction("[STEP 3] Verifying upload integrity (rclone size check)...");
            ReportProgress("Verifying cloud upload...", 95);
            try
            {
                var verifyPsi = new ProcessStartInfo
                {
                    FileName = rcloneExe,
                    Arguments = $"size \"{remoteTarget}\" --config \"{rcloneConfPath}\" --json",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                // Re-decrypt password for verification step
                string verifyPass = SettingsManager.DecryptSecret(_settings.EncryptedRclonePassword) ?? string.Empty;
                verifyPsi.EnvironmentVariables["RCLONE_CONFIG_PASS"] = verifyPass;

                using (var verifyProc = new Process { StartInfo = verifyPsi })
                {
                    var verifyOutput = new StringBuilder();
                    verifyProc.OutputDataReceived += (s, e) => { if (e.Data != null) verifyOutput.AppendLine(e.Data); };
                    verifyProc.ErrorDataReceived += (s, e) => { }; // Suppress stderr for size check

                    verifyProc.Start();
                    verifyProc.BeginOutputReadLine();
                    verifyProc.BeginErrorReadLine();
                    await verifyProc.WaitForExitAsync(token);

                    if (verifyProc.ExitCode == 0)
                    {
                        string sizeJson = verifyOutput.ToString();
                        // Parse JSON: {"count":123,"bytes":456789}
                        var countMatch = Regex.Match(sizeJson, @"""count""\s*:\s*(\d+)");
                        var bytesMatch = Regex.Match(sizeJson, @"""bytes""\s*:\s*(\d+)");

                        if (countMatch.Success && bytesMatch.Success)
                        {
                            long fileCount = long.Parse(countMatch.Groups[1].Value);
                            double sizeGb = long.Parse(bytesMatch.Groups[1].Value) / (1024.0 * 1024 * 1024);
                            _logAction($"[STEP 3] Cloud verification passed: {fileCount:N0} files, {sizeGb:F2} GB on remote.");
                        }
                    }
                    else
                    {
                        _logAction("[STEP 3 WARNING] Cloud size verification returned non-zero. Upload may still be valid.");
                    }
                }
            }
            catch (Exception ex)
            {
                _logAction($"[STEP 3 WARNING] Verification check failed (non-fatal): {ex.Message}");
            }

            // Upload succeeded — clear pending marker and mark today as complete
            ClearPendingUploadMarker();
            WriteUploadMarker();

            ReportProgress("Cloud upload complete!", 100);
            _logAction("[STEP 3] Cloud Upload completed successfully.");
        }

        private void ParseRcloneProgress(string line)
        {
            try
            {
                // rclone --stats-one-line output format:
                // "Transferred:   1.234 GiB / 14.520 GiB, 8%, 25.000 MiB/s, ETA 8m30s"
                // or sometimes: "Transferred:        0 B / 0 B, -, 0 B/s, ETA -"
                var progress = new TransferProgress { Status = "Uploading to Google Drive..." };

                // Extract percentage and scale to overall pipeline position
                var percentMatch = Regex.Match(line, @"(\d+)%");
                if (percentMatch.Success)
                {
                    double stepPct = double.Parse(percentMatch.Groups[1].Value);
                    progress.Percent = Math.Round(ScaleToOverall(stepPct), 1);
                }

                // Extract transferred amounts (e.g., "1.234 GiB / 14.520 GiB")
                var transferMatch = Regex.Match(line, @"Transferred:\s+(.+?),\s*\d+%");
                if (transferMatch.Success)
                {
                    progress.Transferred = transferMatch.Groups[1].Value.Trim();
                }

                // Extract speed (e.g., "25.000 MiB/s")
                var speedMatch = Regex.Match(line, @"(\d+\.?\d*\s*[KMGT]?i?B/s)");
                if (speedMatch.Success)
                {
                    progress.Speed = speedMatch.Groups[1].Value;
                }

                // Extract ETA (e.g., "ETA 8m30s" or "ETA 1h2m3s")
                var etaMatch = Regex.Match(line, @"ETA\s+(\S+)");
                if (etaMatch.Success && etaMatch.Groups[1].Value != "-")
                {
                    progress.ETA = "ETA: " + etaMatch.Groups[1].Value;
                }

                _progressAction?.Invoke(progress);
            }
            catch
            {
                // Silently ignore parse failures - progress is cosmetic
            }
        }

        private void ReportProgress(string status, double stepPercent)
        {
            double overall = (stepPercent >= 100) && (_phaseEnd >= 100) ? 100 : ScaleToOverall(stepPercent);
            _progressAction?.Invoke(new TransferProgress
            {
                Status = status,
                Percent = Math.Round(overall, 1),
                Speed = "",
                ETA = "",
                Transferred = ""
            });
        }

        private async Task Step4_ExecuteSmartGfsRetentionAsync(CancellationToken token)
        {
            _logAction("[STEP 4] Executing Smart GFS Cloud Retention Algorithm...");

            string rcloneExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rclone.exe");
            string rcloneConfPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rclone.conf");

            string targetRemote = _settings.RcloneRemote;

            // First, discover the server name folder inside WindowsImageBackup on the remote
            // Structure: GoogleDrive:ServerBackups/WIN-SERVERNAME/Backup 2026-03-19 125552/
            string? serverName = null;
            try
            {
                // Try to find server name from local backup first
                string localBackupPath = Path.Combine(_settings.StagingDrive.TrimEnd('\\'), "WindowsImageBackup");
                if (Directory.Exists(localBackupPath))
                {
                    var serverDirs = Directory.GetDirectories(localBackupPath);
                    if (serverDirs.Length > 0)
                    {
                        serverName = Path.GetFileName(serverDirs[0]);
                    }
                }
            }
            catch { }

            if (string.IsNullOrEmpty(serverName))
            {
                _logAction("[STEP 4 WARNING] Cannot determine server name from local backups. GFS retention skipped.");
                return;
            }

            // List backup subfolders inside the server name folder on the remote
            // e.g., GoogleDrive:ServerBackups/WIN-55RVHBG7PES/
            string backupListRemote = targetRemote;
            if (!backupListRemote.EndsWith("/") && !backupListRemote.EndsWith(":")) backupListRemote += "/";
            backupListRemote += serverName;

            var psi = new ProcessStartInfo
            {
                FileName = rcloneExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            psi.EnvironmentVariables["RCLONE_CONFIG_PASS"] = SettingsManager.DecryptSecret(_settings.EncryptedRclonePassword) ?? string.Empty;
            psi.Arguments = $"lsf \"{backupListRemote}\" --dirs-only --config \"{rcloneConfPath}\"";

            var outputBuilder = new StringBuilder();
            using (var process = new Process { StartInfo = psi })
            {
                process.OutputDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) outputBuilder.AppendLine(e.Data); };
                process.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[rclone lsf ERROR] {e.Data}"); };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                await process.WaitForExitAsync(token);

                if (process.ExitCode != 0)
                {
                    _logAction($"[STEP 4 WARNING] rclone lsf failed with exit code: {process.ExitCode}. GFS retention skipped.");
                    return;
                }
            }

            // Parse output — wbadmin folders are named "Backup YYYY-MM-DD HHMMSS"
            var lines = outputBuilder.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var parsedDates = new System.Collections.Generic.Dictionary<string, DateTime>();

            foreach (var line in lines)
            {
                string folderName = line.TrimEnd('/');

                // Match wbadmin format: "Backup 2026-03-19 125552"
                var wbMatch = Regex.Match(folderName, @"^Backup (\d{4}-\d{2}-\d{2} \d{6})$");
                if (wbMatch.Success)
                {
                    if (DateTime.TryParseExact(wbMatch.Groups[1].Value, "yyyy-MM-dd HHmmss",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out DateTime parsedDate))
                    {
                        parsedDates[folderName] = parsedDate;
                        continue;
                    }
                }

                // Also support old custom format for backwards compatibility
                string[] oldFormats = { "yyyy-MM-dd_HHmmss", "yyyy-MM-dd_HH-mm-ss" };
                if (DateTime.TryParseExact(folderName, oldFormats,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out DateTime oldDate))
                {
                    parsedDates[folderName] = oldDate;
                    continue;
                }

                // Skip non-backup folders (Catalog, Logs, SPPMetadataCache, etc.)
                if (folderName != "Catalog" && folderName != "Logs" && folderName != "SPPMetadataCache")
                {
                    _logAction($"[GFS] Ignoring non-backup folder: {folderName}");
                }
            }

            // GFS Math
            DateTime now = DateTime.Now;
            var deletionList = new System.Collections.Generic.List<string>();
            var keepList = new System.Collections.Generic.List<string>();

            // 0-30 days (Keep all)
            var tier1 = parsedDates.Where(x => (now - x.Value).TotalDays <= 30).ToList();
            keepList.AddRange(tier1.Select(x => x.Key));

            // 31-365 days (Group by Year/Month, keep oldest in month)
            var tier2 = parsedDates.Where(x => (now - x.Value).TotalDays > 30 && (now - x.Value).TotalDays <= 365).ToList();
            var groupedByMonth = tier2.GroupBy(x => new { x.Value.Year, x.Value.Month });
            foreach (var group in groupedByMonth)
            {
                var oldest = group.OrderBy(x => x.Value).First();
                keepList.Add(oldest.Key);
                deletionList.AddRange(group.Where(x => x.Key != oldest.Key).Select(x => x.Key));
            }

            // >365 days (Group by Year/Half-Year, keep oldest)
            var tier3 = parsedDates.Where(x => (now - x.Value).TotalDays > 365).ToList();
            var groupedByHalfYear = tier3.GroupBy(x => new { x.Value.Year, Half = x.Value.Month <= 6 ? 1 : 2 });
            foreach (var group in groupedByHalfYear)
            {
                var oldest = group.OrderBy(x => x.Value).First();
                keepList.Add(oldest.Key);
                deletionList.AddRange(group.Where(x => x.Key != oldest.Key).Select(x => x.Key));
            }

            if (deletionList.Count == 0)
            {
                _logAction("[STEP 4] GFS Math completed. No archives require purging (Retention aligned).");
                return;
            }

            _logAction($"[STEP 4] GFS math identified {deletionList.Count} cloud targets for deletion. Proceeding with throttling rules...");

            // Execute rclone purge with API delays
            foreach (var target in deletionList)
            {
                token.ThrowIfCancellationRequested();

                // Purge path is inside the server name folder
                // e.g., GoogleDrive:ServerBackups/WIN-55RVHBG7PES/Backup 2026-03-17 191432
                string completeTargetPath = backupListRemote;
                if (!completeTargetPath.EndsWith("/")) completeTargetPath += "/";
                completeTargetPath += target;

                _logAction($"[GFS PURGE] Scrubbing expired archive: {target}...");

                var purgePsi = new ProcessStartInfo
                {
                    FileName = rcloneExe,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                purgePsi.EnvironmentVariables["RCLONE_CONFIG_PASS"] = SettingsManager.DecryptSecret(_settings.EncryptedRclonePassword) ?? string.Empty;
                purgePsi.Arguments = $"purge \"{completeTargetPath}\" --config \"{rcloneConfPath}\" --tpslimit 8";

                using (var proc = new Process { StartInfo = purgePsi })
                {
                    proc.OutputDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[rclone purge] {e.Data}"); };
                    proc.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logAction($"[rclone purge ERROR] {e.Data}"); };

                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    await proc.WaitForExitAsync(token);

                    if (proc.ExitCode != 0)
                    {
                        _logAction($"[GFS PURGE ERROR] Failed to purge {target}. Exit Code: {proc.ExitCode}");
                    }
                }

                // API BAN FIX: Critical Google/OneDrive throttle bypass
                _logAction($"[API BAN AVOIDANCE] Sleeping 2000ms before next purge...");
                await Task.Delay(2000, token);
            }

            _logAction("[STEP 4] Cloud GFS Retention protocol completed successfully.");
        }

        private string? GetLatestLogFile()
        {
            try
            {
                string logDir = string.IsNullOrWhiteSpace(_settings.LogDir)
                    ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs")
                    : _settings.LogDir;
                if (Directory.Exists(logDir))
                    return Directory.GetFiles(logDir, "BackupLog_*.txt").OrderByDescending(f => f).FirstOrDefault();
            }
            catch { }
            return null;
        }

        private static long GetDirectorySize(DirectoryInfo d)
        {
            long size = 0;
            try
            {
                // Add file sizes.
                FileInfo[] fis = d.GetFiles();
                foreach (FileInfo fi in fis)
                {
                    size += fi.Length;
                }
                
                // Add subdirectory sizes.
                DirectoryInfo[] dis = d.GetDirectories();
                foreach (DirectoryInfo di in dis)
                {
                    size += GetDirectorySize(di);
                }
            }
            catch
            {
                // Ignore access denied errors during size calculation
            }
            return size;
        }
    }
}
