using System.Text;

namespace Fantec.Service;

internal static class ServiceErrorLog
{
    internal const int MaxBytes = 64 * 1024;

    public static void Write(string dataDirectory, Exception error)
    {
        Console.Error.WriteLine(error.Message);
        try
        {
            Directory.CreateDirectory(dataDirectory);
            var details = $"{DateTimeOffset.UtcNow:O} {error}{Environment.NewLine}";
            if (details.Length > 8192) details = details[..8192] + Environment.NewLine;
            var line = Encoding.UTF8.GetBytes(details);
            using var file = new FileStream(Path.Combine(dataDirectory, "service-error.log"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            if (file.Length + line.Length > MaxBytes) file.SetLength(0);
            file.Seek(0, SeekOrigin.End);
            file.Write(line);
            file.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"Could not write service-error.log. {ex.Message}");
        }
    }
}
