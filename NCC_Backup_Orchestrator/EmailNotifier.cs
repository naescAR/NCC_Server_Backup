using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using MimeKit;

namespace NCC_Backup_Orchestrator
{
    public static class EmailNotifier
    {
        public static async Task SendBackupReportAsync(AppSettings settings, string? logFilePath, bool isSuccess, string? errorMessage = null)
        {
            if (string.IsNullOrWhiteSpace(settings.SmtpServer) || string.IsNullOrWhiteSpace(settings.SmtpUser))
            {
                LogEvent("SMTP configuration is incomplete. Skipping email notification.", EventLogEntryType.Warning);
                return;
            }

            try
            {
                var message = new MimeMessage();
                message.From.Add(new MailboxAddress("NCC Backup Orchestrator", settings.SmtpUser));
                message.To.Add(new MailboxAddress("IT Admin", settings.SmtpUser)); // Sending to self/admin

                string status = isSuccess ? "SUCCESS" : "FAILURE";
                string machineName = Environment.MachineName;
                message.Subject = $"[{status}] NCC Server Backup ({machineName}) - {DateTime.Now:yyyy-MM-dd}";

                var builder = new BodyBuilder
                {
                    HtmlBody = GenerateHtmlBody(logFilePath, isSuccess, errorMessage, machineName)
                };

                message.Body = builder.ToMessageBody();

                using (var client = new SmtpClient())
                {
                    // Accept self-signed certs (scoped to this SMTP client only — for DPI firewalls that replace certs)
                    client.ServerCertificateValidationCallback = (s, c, h, e) => true;

                    // Connect and authenticate
                    await client.ConnectAsync(settings.SmtpServer, settings.SmtpPort, MailKit.Security.SecureSocketOptions.Auto);

                    string smtpPass = SettingsManager.DecryptSecret(settings.EncryptedSmtpPassword);
                    if (!string.IsNullOrEmpty(smtpPass))
                    {
                        await client.AuthenticateAsync(settings.SmtpUser, smtpPass);
                    }

                    await client.SendAsync(message);
                    await client.DisconnectAsync(true);
                }

                LogEvent("Backup alert email dispatched successfully.", EventLogEntryType.Information);
            }
            catch (Exception ex)
            {
                LogEvent($"Failed to send SMTP email: {ex.Message}", EventLogEntryType.Error);
            }
        }

        private static string GenerateHtmlBody(string? logFilePath, bool isSuccess, string? errorMsg, string machineName)
        {
            string duration = "Unknown";
            string dataTransferred = "Unknown";
            string logSnippet = "";

            if (File.Exists(logFilePath))
            {
                try
                {
                    // Read only the last 100 lines for efficiency
                    var allLines = File.ReadAllLines(logFilePath);
                    var last100 = allLines.Skip(Math.Max(0, allLines.Length - 100)).ToArray();

                    // Rclone stat parsing
                    var transferMatch = last100.Reverse().FirstOrDefault(l => l.Contains("Transferred:") && l.Contains("Byte"));
                    if (transferMatch != null)
                    {
                        var match = Regex.Match(transferMatch, @"Transferred:\s+(.*)$");
                        if (match.Success) dataTransferred = match.Groups[1].Value.Trim();
                    }

                    var durationMatch = last100.Reverse().FirstOrDefault(l => l.Contains("Elapsed time:"));
                    if (durationMatch != null)
                    {
                        var match = Regex.Match(durationMatch, @"Elapsed time:\s+(.*)$");
                        if (match.Success) duration = match.Groups[1].Value.Trim();
                    }

                    logSnippet = string.Join("<br/>", last100.Select(System.Net.WebUtility.HtmlEncode));
                }
                catch
                {
                    logSnippet = "Failed to parse log file.";
                }
            }

            string color = isSuccess ? "#28a745" : "#dc3545";
            string statusText = isSuccess ? "COMPLETED SUCCESSFULLY" : "FAILED";

            string html = $@"
            <html>
            <body style='font-family: Arial, sans-serif; background-color: #f4f4f4; padding: 20px;'>
                <div style='max-width: 600px; margin: auto; background: white; padding: 20px; border-radius: 8px; box-shadow: 0 0 10px rgba(0,0,0,0.1); border-top: 5px solid {color};'>
                    <h2 style='color: #333;'>NCC Backup Orchestrator Report</h2>
                    <p><strong>Server:</strong> {machineName}</p>
                    <p><strong>Status:</strong> <span style='color: {color}; font-weight: bold;'>{statusText}</span></p>
                    <p><strong>Date:</strong> {DateTime.Now:f}</p>
                    <hr style='border: 0; border-top: 1px solid #eee; margin: 20px 0;'/>
                    <h3 style='color: #555;'>Metrics</h3>
                    <ul style='list-style-type: none; padding-left: 0;'>
                        <li style='margin-bottom: 10px;'>📊 <strong>Data Transferred:</strong> {dataTransferred}</li>
                        <li style='margin-bottom: 10px;'>⏱️ <strong>Elapsed Time:</strong> {duration}</li>
                    </ul>";

            if (!isSuccess && !string.IsNullOrEmpty(errorMsg))
            {
                html += $@"
                    <div style='background-color: #f8dbdf; border-left: 4px solid #dc3545; padding: 10px; margin-top: 20px;'>
                        <h4 style='margin-top: 0; color: #dc3545;'>Critical Error Hook</h4>
                        <p style='margin-bottom: 0; font-family: monospace;'>{System.Net.WebUtility.HtmlEncode(errorMsg)}</p>
                    </div>";
            }

            html += $@"
                    <h3 style='color: #555; margin-top: 30px;'>Log Snapshot (Last 100 Lines)</h3>
                    <div style='background: #1e1e1e; color: #00ff00; padding: 15px; border-radius: 4px; font-family: Consolas, monospace; font-size: 12px; max-height: 400px; overflow-y: auto;'>
                        {logSnippet}
                    </div>
                    <p style='font-size: 12px; color: #999; margin-top: 20px; text-align: center;'>Automated message sent by NCC Disaster Recovery Framework.</p>
                </div>
            </body>
            </html>";

            return html;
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
            catch { /* Fallback */ }
        }
    }
}
