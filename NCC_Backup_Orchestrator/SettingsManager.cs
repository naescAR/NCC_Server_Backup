using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NCC_Backup_Orchestrator
{
    public class AppSettings
    {
        public string StagingDrive { get; set; } = @"S:\";
        public string RcloneRemote { get; set; } = "GoogleWorkspace:";
        public string LogDir { get; set; } = @"C:\NCC_Backup\Logs";
        public string BackupTime { get; set; } = "02:00";
        public bool EnableThrottle { get; set; } = false;
        public bool EnableAutomation { get; set; } = true;
        public int RetentionDays { get; set; } = 30;
        
        // SMTP Configs
        public string SmtpServer { get; set; } = "smtp.gmail.com";
        public int SmtpPort { get; set; } = 587;
        public string SmtpUser { get; set; } = "";
        
        // Encrypted fields (stored in base64 after DPAPI encryption)
        public string EncryptedRclonePassword { get; set; } = "";
        public string EncryptedSmtpPassword { get; set; } = "";
    }

    public static class SettingsManager
    {
        private static readonly string SettingsFilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json");
        
        // Hardcoded, unique byte[] optionalEntropy (salt) to prevent generic DPAPI dumps
        private static readonly byte[] Entropy = new byte[] { 0x4E, 0x43, 0x43, 0x5F, 0x42, 0x61, 0x63, 0x6B, 0x75, 0x70, 0x5F, 0x53, 0x61, 0x6C, 0x74, 0x31, 0x2A, 0x98, 0x74 }; 

        public static AppSettings LoadSettings()
        {
            if (!File.Exists(SettingsFilePath))
            {
                return new AppSettings();
            }

            try
            {
                string json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                return settings ?? new AppSettings();
            }
            catch (Exception ex)
            {
                LogEvent($"Failed to load settings: {ex.Message}", EventLogEntryType.Error);
                return new AppSettings();
            }
        }

        public static void SaveSettings(AppSettings settings)
        {
            try
            {
                var options = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(settings, options);
                File.WriteAllText(SettingsFilePath, json);
            }
            catch (Exception ex)
            {
                LogEvent($"Failed to save settings: {ex.Message}", EventLogEntryType.Error);
            }
        }

        public static string EncryptSecret(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
                return "";

            try
            {
                byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
#pragma warning disable CA1416 // Validate platform compatibility
                byte[] encryptedBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.LocalMachine);
#pragma warning restore CA1416 // Validate platform compatibility
                return Convert.ToBase64String(encryptedBytes);
            }
            catch (CryptographicException ex)
            {
                LogEvent($"Encryption failed: {ex.Message}", EventLogEntryType.Error);
                return "";
            }
        }

        public static string DecryptSecret(string encryptedBase64)
        {
            if (string.IsNullOrEmpty(encryptedBase64))
                return "";

            try
            {
                byte[] encryptedBytes = Convert.FromBase64String(encryptedBase64);
#pragma warning disable CA1416 // Validate platform compatibility
                byte[] plainBytes = ProtectedData.Unprotect(encryptedBytes, Entropy, DataProtectionScope.LocalMachine);
#pragma warning restore CA1416 // Validate platform compatibility
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch (CryptographicException ex)
            {
                // Upgrade failsafe: Decryption failed (keys wiped after OS upgrade), return empty string and log warning
                LogEvent($"Decryption failed (keys may have been wiped after OS upgrade): {ex.Message}", EventLogEntryType.Warning);
                return "";
            }
            catch (Exception ex)
            {
                LogEvent($"Decryption error: {ex.Message}", EventLogEntryType.Error);
                return "";
            }
        }

        private static void LogEvent(string message, EventLogEntryType type)
        {
            try
            {
                string source = "NCC Backup";
                string log = "Application";

                if (!EventLog.SourceExists(source))
                {
                    EventLog.CreateEventSource(source, log);
                }

                EventLog.WriteEntry(source, message, type);
            }
            catch
            {
                // Fallback if EventLog fails, do nothing to prevent crashing
            }
        }
    }
}
