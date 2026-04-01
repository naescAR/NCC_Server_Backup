using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;

using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace NCC_Backup_Orchestrator
{
    public static class PreFlightValidator
    {
        private static Mutex? _globalMutex;

        // Returns true if this is the primary instance (acquired mutex), false if monitor instance
        public static async Task<bool> LockAndSweepAsync(AppSettings settings, Action<string> logAction)
        {
            logAction("Running Pre-Flight Concurrency Check...");
            
            bool createdNew;
            _globalMutex = new Mutex(true, "Global\\NCC_Backup_Orchestrator_Mutex", out createdNew);

            if (!createdNew)
            {
                try
                {
                    // Attempt to acquire mutex if it wasn't created new
                    if (!_globalMutex.WaitOne(TimeSpan.Zero, false))
                    {
                        logAction("Mutex locked by another application instance. Entering Monitor Mode.");
                        return false;
                    }
                }
                catch (AbandonedMutexException)
                {
                    logAction("Recovered an abandoned Mutex (previous instance encountered power loss or crashed). Concurrency granted.");
                }
            }

            // At this point, we are the primary instance. Run the Ghost Sweeper and Environment Checks
            RunGhostSweeper(logAction);
            
            await EnvironmentChecks(logAction);
            HardwareChecks(settings.StagingDrive, logAction);
            Provisioning(settings, logAction);

            return true;
        }

        private static void Provisioning(AppSettings settings, Action<string> logAction)
        {
            logAction("Running Configuration & ACL Provisioning...");

            // 1. Config Auto-Heal (.conf.bak)
            string rcloneConfPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rclone.conf");
            string rcloneConfBakPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rclone.conf.bak");
            
            bool confMissingOrEmpty = !File.Exists(rcloneConfPath) || new FileInfo(rcloneConfPath).Length == 0;
            if (confMissingOrEmpty && File.Exists(rcloneConfBakPath))
            {
                logAction("Warning: rclone.conf is missing or empty. Auto-healing from .bak file...");
                File.Copy(rcloneConfBakPath, rcloneConfPath, true);
                logAction("rclone.conf restored successfully.");
            }

            // 1.5. Wbadmin SSB Override
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\wbengine\SystemStateBackup"))
                {
                    if (key != null)
                    {
                        key.SetValue("AllowSSBToAnyVolume", 1, Microsoft.Win32.RegistryValueKind.DWord);
                        logAction("Enabled SSB to Any Volume registry override.");
                    }
                }
            }
            catch (Exception ex)
            {
                logAction($"Warning: Could not set AllowSSBToAnyVolume registry key. Same-drive backups may fail. ({ex.Message})");
            }

            // 2. Directory Provisioning and ACL Lockdown
            string logDir = string.IsNullOrWhiteSpace(settings.LogDir) ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs") : settings.LogDir;
            EnsureRestrictedDirectory(logDir, "Logs", logAction);

            // 3. Staging Drive free space check
            try
            {
                string? driveLetter = Path.GetPathRoot(settings.StagingDrive);
                if (!string.IsNullOrEmpty(driveLetter))
                {
                    var stagingInfo = new DriveInfo(driveLetter!);
                    double freeGb = (double)stagingInfo.AvailableFreeSpace / (1024 * 1024 * 1024);
                    double totalGb = (double)stagingInfo.TotalSize / (1024 * 1024 * 1024);
                    logAction($"Staging Drive {driveLetter} has {freeGb:F1} GB free of {totalGb:F0} GB total.");

                    if (freeGb < 20)
                    {
                        logAction($"WARNING: Staging Drive {driveLetter} has less than 20 GB free. Backup may fail if insufficient space for incremental data.");
                    }
                }
            }
            catch (Exception ex)
            {
                logAction($"Warning: Could not check staging drive space: {ex.Message}");
            }
            
            logAction("Provisioning tests complete.");
        }

        private static void EnsureRestrictedDirectory(string path, string dirName, Action<string> logAction)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
                logAction($"Created {dirName} directory at: {path}");
            }

            try
            {
                var dirInfo = new DirectoryInfo(path);
                
#pragma warning disable CA1416 // Validate platform compatibility
                var dirSecurity = dirInfo.GetAccessControl();

                // Strip inheritance (true = protect from inheritance, false = remove existing inherited rules)
                dirSecurity.SetAccessRuleProtection(true, false);

                // Add System
                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                dirSecurity.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));

                // Add Administrators
                var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                dirSecurity.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));

                dirInfo.SetAccessControl(dirSecurity);
#pragma warning restore CA1416
                
                logAction($"Applied Anti-Exfiltration ACLs to {dirName} directory successfully.");
            }
            catch (Exception ex)
            {
                logAction($"Failed to apply ACLs to {dirName} directory: {ex.Message}");
            }
        }

        private static void HardwareChecks(string stagingDrivePath, Action<string> logAction)
        {
            logAction("Performing Hardware and Volume Validations...");

            // 1. STAGING DRIVE FORMAT & READY CHECK
            if (string.IsNullOrWhiteSpace(stagingDrivePath))
            {
                throw new ArgumentException("Staging Drive path is missing or invalid.");
            }

            string driveLetter = Path.GetPathRoot(stagingDrivePath) ?? stagingDrivePath;
            var stagingDriveInfo = new DriveInfo(driveLetter);

            if (!stagingDriveInfo.IsReady)
            {
                throw new IOException($"Target Staging Drive {driveLetter} is disconnected or not ready. Halting backup.");
            }

            if (!stagingDriveInfo.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase) &&
                !stagingDriveInfo.DriveFormat.Equals("ReFS", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException($"Target Staging Drive {driveLetter} is formatted as {stagingDriveInfo.DriveFormat}. Windows Server Block Level Backups require NTFS or ReFS.");
            }

            // 2. DIRTY BIT CHECK (FSUTIL)
            logAction($"Checking {driveLetter} filesystem integrity (dirty bit)...");
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c fsutil dirty query {driveLetter.TrimEnd('\\')}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using (var process = Process.Start(psi)!)
            {
                string output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();

                if (output.Contains("is dirty", StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException($"Staging Drive {driveLetter} is flagged as DIRTY. Corruption risk detected. Aborting backup. Please run 'chkdsk {driveLetter.TrimEnd('\\')} /f /r' to repair.");
                }
            }
            logAction($"Staging Drive {driveLetter} filesystem is clean.");

            // 3. VSS C: DRIVE SPACE CHECK (15GB Minimum)
            var cDriveInfo = new DriveInfo("C:\\");
            long freeSpaceBytes = cDriveInfo.AvailableFreeSpace;
            long fifteenGbBytes = 15L * 1024 * 1024 * 1024;
            
            if (freeSpaceBytes < fifteenGbBytes)
            {
                double freeSpaceGb = (double)freeSpaceBytes / (1024 * 1024 * 1024);
                throw new IOException($"CRITICAL VSS FAILURE RISK: C:\\ drive only has {freeSpaceGb:F2}GB free. System state snapshots require a minimum of 15GB free shadow copy space during operation.");
            }
            
            logAction("Hardware checks passed successfully.");
        }

        private static async Task EnvironmentChecks(Action<string> logAction)
        {
            logAction("Performing System Environment Validations...");

            // 1. BOOT STORM
            long uptimeMs = Environment.TickCount64;
            long tenMinsMs = 600000;
            if (uptimeMs < tenMinsMs)
            {
                logAction($"System uptime is only {uptimeMs / 1000}s. Delaying initialization for 5 minutes to allow DNS/VSS to stabilize.");
                await Task.Delay(TimeSpan.FromMinutes(5));
                logAction("Boot Storm stabilization complete. Resuming boot sequence.");
            }

            // 2. CMOS DRIFT
            if (DateTime.Now.Year < 2024)
            {
                throw new InvalidOperationException("CMOS Clock incorrect. Halting to prevent GFS retention drift.");
            }

            // 3. OS FEATURE
            string wbadminPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wbadmin.exe");
            if (!File.Exists(wbadminPath))
            {
                throw new FileNotFoundException("Windows Server Backup is not installed. Please run: Install-WindowsFeature -Name Windows-Server-Backup");
            }

            // 4. RCLONE PRESENCE CHECK
            string rclonePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rclone.exe");
            if (File.Exists(rclonePath))
            {
                logAction("Rclone binary detected in application directory.");
            }
            else
            {
                logAction("Notice: rclone.exe not found. Cloud setup wizard will download it automatically when needed.");
            }
            
            logAction("Environment checks passed.");
        }

        private static void RunGhostSweeper(Action<string> logAction)
        {
            logAction("Initiating Ghost Sweeper...");

            try
            {
                // Silently execute wbadmin stop job -quiet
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
                
                logAction("Executed 'wbadmin stop job -quiet' to unlock Windows Server Backup engine.");
            }
            catch (Exception ex)
            {
                // Ignore silent failures if wbadmin is missing or fails
                logAction($"Error executing wbadmin: {ex.Message}");
            }

            // Scan and Kill orphaned rclone and robocopy processes
            try
            {
                var processes = Process.GetProcesses();
                foreach (var p in processes)
                {
                    try
                    {
                        if (p.ProcessName.Equals("rclone", StringComparison.OrdinalIgnoreCase) ||
                            p.ProcessName.Equals("robocopy", StringComparison.OrdinalIgnoreCase))
                        {
                            logAction($"Ghost Sweeper detected orphaned '{p.ProcessName}' (PID: {p.Id}). Executing .Kill().");
                            p.Kill();
                        }
                    }
                    catch (Exception ex)
                    {
                        logAction($"Failed to kill {p.ProcessName} (PID: {p.Id}): {ex.Message}");
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                logAction($"Error scanning processes: {ex.Message}");
            }
            
            logAction("Ghost Sweeper completed.");
        }

        public static void ReleaseMutex()
        {
            if (_globalMutex != null)
            {
                try
                {
                    _globalMutex.ReleaseMutex();
                }
                catch
                {
                    // Ignore if not owned
                }
                finally
                {
                    _globalMutex.Dispose();
                    _globalMutex = null;
                }
            }
        }
    }
}
