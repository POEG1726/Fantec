using System.Text;

namespace Fantec.Client;

/// <summary>Appends verbose log lines to verbose.log and keeps one older file, so the log stays under twice the limit.</summary>
public sealed class TraceFile(string directory, long maxBytes = 1_048_576)
{
    private readonly object gate = new();

    public string Directory { get; } = directory;

    public void Write(string source, string text)
    {
        var line = Encoding.UTF8.GetBytes($"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ss.fff}Z [{source}] {text}{Environment.NewLine}");
        lock (gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                var path = Path.Combine(Directory, "verbose.log");
                if (File.Exists(path) && new FileInfo(path).Length + line.Length > maxBytes)
                    File.Move(path, Path.Combine(Directory, "verbose.1.log"), overwrite: true);
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                file.Write(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // a log line is not worth an error
        }
    }
}
