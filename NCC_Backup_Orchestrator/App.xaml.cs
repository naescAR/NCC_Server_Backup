using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using System.Windows;

namespace NCC_Backup_Orchestrator
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // Bypass legacy OS TLS registries
            System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12 | System.Net.SecurityProtocolType.Tls13;
            
            // Set EventLog exception handler
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            
            // Explicitly set CurrentDirectory
            Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;
            
            try { 
                if (!EventLog.SourceExists("NCC Backup")) EventLog.CreateEventSource("NCC Backup", "Application");
                EventLog.WriteEntry("NCC Backup", "Args: [" + string.Join("][", e.Args) + "]", EventLogEntryType.Information); 
            } catch { }

            // Headless Execution
            if (Environment.CommandLine.Contains("--auto", StringComparison.OrdinalIgnoreCase))
            {
                var settings = SettingsManager.LoadSettings();
                string logDir = string.IsNullOrWhiteSpace(settings.LogDir) ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs") : settings.LogDir;
                
                var logger = new DirectLogger(logDir);
                Action<string> logAction = msg => logger.Log(msg);
                
                try
                {
                    Task.Run(async () =>
                    {
                        bool isPrimary = await PreFlightValidator.LockAndSweepAsync(settings, logAction);
                        if (isPrimary)
                        {
                            var engine = new BackupEngine(settings, logAction);
                            await engine.RunBackupPipelineAsync();
                        }
                        else
                        {
                            // GUI instance is running and holding the mutex.
                            // Signal it to start the backup by writing a trigger file.
                            logAction("Another instance (GUI) is running. Writing auto-trigger file to signal backup start...");
                            string triggerFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".auto_trigger");
                            File.WriteAllText(triggerFile, DateTime.Now.ToString("o"));
                            logAction("Auto-trigger file written. The GUI instance will pick it up and start the backup.");
                        }
                    }).Wait();
                }
                catch (Exception ex)
                {
                    logAction($"FATAL HEADLESS ERROR: {ex.InnerException?.Message ?? ex.Message}");
                    try { EventLog.WriteEntry("NCC Backup", $"Headless backup crashed: {ex}", EventLogEntryType.Error); } catch { }
                }
                finally
                {
                    PreFlightValidator.ReleaseMutex();
                    logger.Dispose();
                }

                Environment.Exit(0);
                return; // Prevent UI loading
            }
            
            base.OnStartup(e);
        }

        [SupportedOSPlatform("windows")]
        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                Exception ex = (Exception)e.ExceptionObject;
                string source = "NCC Backup";
                string log = "Application";

                if (!EventLog.SourceExists(source))
                {
                    EventLog.CreateEventSource(source, log);
                }

                EventLog.WriteEntry(source, $"Fatal Error: {ex.Message}\n{ex.StackTrace}", EventLogEntryType.Error);
            }
            catch
            {
                // Fallback if EventLog fails
            }
        }
    }
}
