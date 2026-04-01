using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace NCC_Backup_Orchestrator
{
    public class DirectLogger : IDisposable
    {
        private FileStream? _fileStream;
        private StreamWriter? _streamWriter;
        private readonly ConcurrentQueue<string> _logQueue;

        private StreamReader? _streamReader;
        private Thread? _tailThread;
        private volatile bool _isTailing;

        public string LogFilePath { get; private set; } = "";

        public DirectLogger(string logDirectory, bool tailLatest = false)
        {
            if (!Directory.Exists(logDirectory))
            {
                Directory.CreateDirectory(logDirectory);
            }

            _logQueue = new ConcurrentQueue<string>();

            if (tailLatest)
            {
                StartTailingLatestLog(logDirectory);
            }
            else
            {
                string fileName = $"BackupLog_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
                LogFilePath = Path.Combine(logDirectory, fileName);
                
                // Open stream with ReadWrite sharing so other processes (like tail) can read it live
                _fileStream = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _streamWriter = new StreamWriter(_fileStream, Encoding.UTF8) { AutoFlush = true };
            }
        }

        private void StartTailingLatestLog(string logDirectory)
        {
            var directoryInfo = new DirectoryInfo(logDirectory);
            var latestFile = directoryInfo.GetFiles("BackupLog_*.txt")
                                          .OrderByDescending(f => f.CreationTime)
                                          .FirstOrDefault();

            if (latestFile != null)
            {
                LogFilePath = latestFile.FullName;
                _fileStream = new FileStream(LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                _streamReader = new StreamReader(_fileStream, Encoding.UTF8);
                _isTailing = true;
                
                _tailThread = new Thread(TailFileRoutine) { IsBackground = true };
                _tailThread.Start();
                
                _logQueue.Enqueue($"[Monitor Mode] Tailing latest log file: {latestFile.Name}");
            }
            else
            {
                _logQueue.Enqueue("[Monitor Mode] No existing log files found to tail.");
            }
        }

        private void TailFileRoutine()
        {
            try
            {
                while (_isTailing && _streamReader != null)
                {
                    string? line = _streamReader.ReadLine();
                    if (line != null)
                    {
                        _logQueue.Enqueue(line);
                    }
                    else
                    {
                        Thread.Sleep(500); // Wait for more data
                    }
                }
            }
            catch (Exception ex)
            {
                _logQueue.Enqueue($"[Monitor Mode] Error reading log file: {ex.Message}");
            }
        }

        public void Log(string message)
        {
            if (_isTailing) return; // Do not write to own log in monitor mode
            string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            string formattedMessage = $"[{timestamp}] {message}";

            // 1. Memory Safe: Write directly to disk and flush
            if (_streamWriter != null)
            {
                lock (_streamWriter)
                {
                    _streamWriter.WriteLine(formattedMessage);
                }
            }

            // 2. WPF Freeze Fix: Enqueue to the thread-safe buffer for UI to pull
            _logQueue.Enqueue(formattedMessage);
        }

        public bool TryDequeue(out string? message)
        {
            return _logQueue.TryDequeue(out message);
        }

        public void Dispose()
        {
            _isTailing = false;
            _streamWriter?.Dispose();
            _streamReader?.Dispose();
            _fileStream?.Dispose();
        }
    }
}
