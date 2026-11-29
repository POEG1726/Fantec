using System.Text.Json;
using Fantec.Contracts;

namespace Fantec.Core;

public sealed class EventJournal
{
    private readonly string path;
    private readonly Queue<EventEntry> entries = new();

    public EventJournal(string dataDirectory)
    {
        path = Path.Combine(dataDirectory, "events.json");
        try
        {
            if (!File.Exists(path)) return;
            var stored = JsonSerializer.Deserialize(File.ReadAllBytes(path), FantecJsonContext.Type<EventEntry[]>()) ?? [];
            foreach (var entry in stored.TakeLast(1000)) entries.Enqueue(entry);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public EventEntry[] Latest(int max) => entries.Reverse().Take(max).ToArray();

    public void Add(EventEntry entry)
    {
        entries.Enqueue(entry);
        if (entries.Count > 1000) entries.Dequeue();
        try
        {
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(entries.ToArray(), FantecJsonContext.Type<EventEntry[]>()));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
