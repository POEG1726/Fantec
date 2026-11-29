using System.Text.Json;

namespace Fantec.Hardware;

internal sealed record NctFanOriginal(byte Mode, byte Command, bool RestoreRequired);
internal sealed record NctFanEntry(string Chip, int Index, string FanId, NctFanOriginal Original);

internal sealed class NctFanJournal
{
    private readonly string _path;
    private readonly string _boot;
    private readonly Dictionary<(string Chip, int Index), NctFanEntry> _entries = new();

    public NctFanJournal(string directory, string boot)
    {
        _path = Path.Combine(directory, "nct-fan-restore.json");
        _boot = boot;
        if (!File.Exists(_path))
            return;
        var saved = JsonSerializer.Deserialize<SavedJournal>(File.ReadAllBytes(_path));
        if (saved is not { Version: 1, Boot.Length: > 0, Entries: not null })
            throw new InvalidDataException("Unrecognized Nuvoton restore journal.");
        if (saved.Boot != _boot)
        {
            // Firmware reinitializes its controls on the next boot.
            File.Delete(_path);
            return;
        }
        foreach (var entry in saved.Entries)
            if (entry is not { Chip.Length: > 0, Index: >= 0 and <= 15, FanId.Length: > 0, Original.RestoreRequired: true } ||
                !_entries.TryAdd((entry.Chip, entry.Index), entry))
                throw new InvalidDataException("Invalid or duplicate Nuvoton restore journal entry.");
    }

    public IEnumerable<NctFanEntry> Pending => _entries.Values;

    public NctFanEntry? Find(string chip, int index) => _entries.GetValueOrDefault((chip, index));

    public void Save(NctFanEntry entry)
    {
        var key = (entry.Chip, entry.Index);
        if (_entries.ContainsKey(key))
            return;
        Persist(_entries.Values.Append(entry));
        _entries.Add(key, entry);
    }

    public void Forget(string chip, int index)
    {
        var key = (chip, index);
        if (!_entries.ContainsKey(key))
            return;
        Persist(_entries.Where(item => item.Key != key).Select(item => item.Value));
        _entries.Remove(key);
    }

    private void Persist(IEnumerable<NctFanEntry> entries)
    {
        var pending = entries.ToArray();
        if (pending.Length == 0)
        {
            File.Delete(_path);
            return;
        }
        var temporary = _path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, new SavedJournal(1, _boot, pending));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private sealed record SavedJournal(int Version, string Boot, NctFanEntry[] Entries);
}
