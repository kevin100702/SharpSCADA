using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;

namespace DatabaseLib
{
    /// <summary>Local diagnostic logs. Business events and alarms remain in the database.</summary>
    public static class DiagnosticLog
    {
        private static readonly object Sync = new object();
        private static readonly int ProcessId = GetProcessId();

        private static int GetProcessId()
        {
            using (var process = Process.GetCurrentProcess())
                return process.Id;
        }

        public static void Write(string category, string message, int maxKilobytes = 1024)
        {
            try
            {
                if (!File.Exists(ConfigPaths.Resolve("scada.xml")))
                {
                    Trace.TraceError("{0}: {1}", category, message);
                    return;
                }

                DateTime now = DateTime.Now;
                string directory = ConfigPaths.Resolve("Logs");
                string file = Path.Combine(directory, string.Format(CultureInfo.InvariantCulture,
                    "{0}-{1}-{2:yyyy-MM-dd}.log", category, ProcessId, now));
                string line = now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                    + " [ERROR] " + message + Environment.NewLine;
                lock (Sync)
                {
                    Directory.CreateDirectory(directory);
                    long maxBytes = Math.Max(1, maxKilobytes) * 1024L;
                    if (File.Exists(file) && new FileInfo(file).Length + Encoding.UTF8.GetByteCount(line) > maxBytes)
                    {
                        string previous = file + ".1";
                        if (File.Exists(previous)) File.Delete(previous);
                        File.Move(file, previous);
                    }
                    File.AppendAllText(file, line, Encoding.UTF8);
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is SecurityException)
            {
                // Diagnostic I/O must not hide the original application failure.
                Trace.TraceError("{0}: {1}{2}Log write failed: {3}", category, message, Environment.NewLine, error.Message);
            }
        }
    }
}
