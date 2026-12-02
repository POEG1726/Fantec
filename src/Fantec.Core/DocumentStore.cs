using System.Text.Json;
using System.Text.Json.Serialization;
using Fantec.Contracts;

namespace Fantec.Core;

internal sealed record StoredSlot(int Index, string Name, DateTimeOffset? SavedAt = null, ProfileData? Profile = null);
internal sealed record KeptProfile(ProfileData Profile, DateTimeOffset When);
internal sealed record Journal(Document Current, ProfileData Baseline, IReadOnlyList<StoredSlot> Slots,
    KeptProfile? LastUnsaved, bool ProfileRulesSuspended = false, IReadOnlyList<string>? KnownControls = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Journal))]
internal partial class JournalJson : JsonSerializerContext;

public sealed class DocumentStore
{
    private readonly string path;
    private readonly TimeProvider clock;
    private ProfileData initial;
    private readonly List<Journal> undo = [];
    private readonly List<Journal> redo = [];
    private Journal state;

    public DocumentStore(string dataDirectory, Document seed, TimeProvider clock)
    {
        Directory.CreateDirectory(dataDirectory);
        path = Path.Combine(dataDirectory, "draft.json");
        this.clock = clock;
        initial = Profile(seed);
        var primary = Read(path);
        // Keep a journal that no longer reads, so a failed upgrade never deletes the user's setup for good.
        if (primary is null && File.Exists(path))
            File.Copy(path, $"{path}.unreadable-{clock.GetUtcNow():yyyyMMdd-HHmmss}", overwrite: true);
        var persisted = primary ?? Read(path + ".bak");
        state = persisted ?? new Journal(seed, initial,
            Enumerable.Range(0, 4).Select(i => new StoredSlot(i, $"Profile {i + 1}")).ToArray(), null);
        var restored = persisted is not null && Dirty(state);
        if (restored && !state.Current.Settings.RestoreDraftOnStart)
        {
            state = Keep(state);
            state = state with { Current = WithProfile(state.Current, state.Baseline) };
        }
        state = state with { Current = Decorate(state, restored && state.Current.Settings.RestoreDraftOnStart) };
        if (primary is null || (restored && !state.Current.Settings.RestoreDraftOnStart))
            Write(state, preserveBackup: primary is null);
    }

    public Document Current => state.Current;
    public bool ProfileRulesSuspended => state.ProfileRulesSuspended;
    internal IEnumerable<string> KnownControlIds => state.KnownControls ??
        state.Slots.Select(slot => slot.Profile).Append(state.LastUnsaved?.Profile).Append(state.Baseline)
            .OfType<ProfileData>().SelectMany(profile => profile.Fans)
            .Concat(Current.Fans).Select(fan => fan.Id).Distinct();
    public event Action<Document>? Changed;

    public Document Edit(Func<Document, Document> edit)
    {
        var next = state with { Current = edit(Current) };
        return Commit(next);
    }

    public static Document? ReadStartupDocument(string dataDirectory)
    {
        var journal = Read(Path.Combine(dataDirectory, "draft.json")) ?? Read(Path.Combine(dataDirectory, "draft.json.bak"));
        return journal is null || journal.Current.Settings.RestoreDraftOnStart
            ? journal?.Current : WithProfile(journal.Current, journal.Baseline);
    }

    internal void DiscoverFans(IReadOnlyList<BackendFan> detected, IReadOnlyDictionary<string, string> pairs)
    {
        var controls = detected.DistinctBy(fan => fan.Id).ToDictionary(fan => fan.Id);
        IReadOnlyList<Fan> UpdateFans(IReadOnlyList<Fan> fans)
        {
            var updated = fans.Select(fan =>
            {
                if (!controls.TryGetValue(fan.Id, out var control)) return fan;
                var name = fan.Name.Trim();
                if (fan.SystemName.Length == 0 && name.Equals(control.Name, StringComparison.Ordinal)) name = "";
                var speed = fan.SpeedSensorId ?? pairs.GetValueOrDefault(fan.Id);
                return fan.SystemName == control.Name && fan.Name == name && fan.SpeedSensorId == speed
                    ? fan : fan with { Name = name, SystemName = control.Name, SpeedSensorId = speed };
            }).ToArray();
            var present = fans.Select(fan => fan.Id).ToHashSet();
            long order = fans.Count == 0 ? 0 : (long)fans.Max(fan => fan.Order) + 1;
            var additions = controls.Values.Where(control => !present.Contains(control.Id)).Select(control =>
                new Fan
                {
                    Id = control.Id, Name = "", SystemName = control.Name, Role = control.Role,
                    SpeedSensorId = pairs.GetValueOrDefault(control.Id), Order = (int)Math.Min(order++, int.MaxValue)
                }).ToArray();
            if (additions.Length != 0) return [.. updated, .. additions];
            return updated.SequenceEqual(fans) ? fans : updated;
        }

        var currentFans = UpdateFans(Current.Fans);
        if (ReferenceEquals(currentFans, Current.Fans)) return;
        ProfileData UpdateProfile(ProfileData profile) => profile with { Fans = UpdateFans(profile.Fans) };

        // System names and inventory belong to the backend, including in saved profiles and undo history.
        Journal UpdateJournal(Journal journal) => journal with
        {
            Current = journal.Current with { Fans = UpdateFans(journal.Current.Fans) },
            Baseline = UpdateProfile(journal.Baseline),
            Slots = journal.Slots.Select(slot => slot.Profile is { } profile
                ? slot with { Profile = UpdateProfile(profile) } : slot).ToArray(),
            LastUnsaved = journal.LastUnsaved is { } kept ? kept with { Profile = UpdateProfile(kept.Profile) } : null
        };

        var nextInitial = UpdateProfile(initial);
        var nextUndo = undo.Select(UpdateJournal).ToArray();
        var nextRedo = redo.Select(UpdateJournal).ToArray();
        Commit(UpdateJournal(state), remember: false, alterHistory: () =>
        {
            initial = nextInitial;
            undo.Clear();
            undo.AddRange(nextUndo);
            redo.Clear();
            redo.AddRange(nextRedo);
        });
    }

    public Document Dismiss() => Commit(state, remember: false, notice: false);

    public Document Undo()
    {
        if (undo.Count == 0) return Current;
        var candidate = undo[^1] with { ProfileRulesSuspended = ProfileRulesSuspended };
        return Commit(candidate, remember: false, alterHistory: () =>
        {
            undo.RemoveAt(undo.Count - 1);
            Push(redo, state);
        }, undoAvailable: undo.Count > 1, redoAvailable: true);
    }

    public Document Redo()
    {
        if (redo.Count == 0) return Current;
        var candidate = redo[^1] with { ProfileRulesSuspended = ProfileRulesSuspended };
        return Commit(candidate, remember: false, alterHistory: () =>
        {
            redo.RemoveAt(redo.Count - 1);
            Push(undo, state);
        }, undoAvailable: true, redoAvailable: redo.Count > 1);
    }

    public Document SaveSlot(int index)
    {
        var slot = Slot(index);
        var profile = Profile(Current);
        return Commit(state with
        {
            Slots = ReplaceSlot(slot with { Profile = profile, SavedAt = clock.GetUtcNow() }),
            Baseline = profile,
            Current = Current with { ActiveSlot = index }
        }, notice: false);
    }

    public Document LoadSlot(int index, bool manual = false)
    {
        var slot = Slot(index);
        var profile = slot.Profile ?? throw Error(ErrorCode.NotFound, "The profile slot is empty.");
        return Commit(Keep(state) with
        {
            Baseline = profile,
            Current = WithProfile(Current, profile) with { ActiveSlot = index },
            ProfileRulesSuspended = manual || ProfileRulesSuspended
        }, notice: false);
    }

    public void ResumeProfileRules()
    {
        if (ProfileRulesSuspended) Commit(state with { ProfileRulesSuspended = false }, remember: false);
    }

    public Document RenameSlot(int index, string name) =>
        Commit(state with { Slots = ReplaceSlot(Slot(index) with { Name = DocumentValidation.Name(name) }) });

    public Document ClearSlot(int index)
    {
        var next = state with { Slots = ReplaceSlot(Slot(index) with { Profile = null, SavedAt = null }) };
        if (Current.ActiveSlot == index)
            next = next with { Current = Current with { ActiveSlot = null }, Baseline = initial };
        return Commit(next);
    }

    public Document AddSlot()
    {
        if (state.Slots.Count >= 10) throw Error(ErrorCode.Invalid, "At most ten profile slots are supported.");
        var index = state.Slots.Count;
        return Commit(state with { Slots = [.. state.Slots, new StoredSlot(index, $"Profile {index + 1}")] });
    }

    public Document Discard() => Commit(Keep(state) with
    {
        Current = WithProfile(Current, state.Baseline)
    }, notice: false);

    public Document RestoreLastUnsaved()
    {
        var kept = state.LastUnsaved ?? throw Error(ErrorCode.NotFound, "There is no kept unsaved profile.");
        return Commit(state with
        {
            Current = WithProfile(Current, kept.Profile),
            LastUnsaved = Dirty(state) ? new KeptProfile(Profile(Current), clock.GetUtcNow()) : null
        }, notice: false);
    }

    public Document Import(Document document)
    {
        DocumentValidation.Validate(document);
        var systemNames = Current.Fans.ToDictionary(fan => fan.Id, fan => fan.SystemName);
        var importedFans = document.Fans.Select(fan => fan with
        {
            Name = DocumentValidation.Nickname(fan.Name),
            SystemName = systemNames.GetValueOrDefault(fan.Id, fan.SystemName)
        }).ToArray();
        return Commit(Keep(state) with
        {
            Current = Current with
            {
                Fans = importedFans,
                Curves = document.Curves,
                CustomSensors = document.CustomSensors,
                Settings = document.Settings with
                {
                    McpEnabled = Current.Settings.McpEnabled,
                    McpAllowWrites = Current.Settings.McpAllowWrites
                }
            }
        }, notice: false);
    }

    public void Export(string destination)
    {
        var document = Current with
        {
            Revision = 0, Slots = [], ActiveSlot = null, HasUnsavedChanges = false,
            LastUnsavedAt = null, RestoredDraft = false, CanUndo = false, CanRedo = false
        };
        using var file = File.Create(destination);
        JsonSerializer.Serialize(file, document, FantecJsonContext.Type<Document>());
    }

    public static Document ReadDocument(string source)
    {
        using var file = File.OpenRead(source);
        using var json = JsonDocument.Parse(file);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.EnumerateObject().Any(p => p.Name.Equals("fans", StringComparison.OrdinalIgnoreCase))
            || !root.EnumerateObject().Any(p => p.Name.Equals("curves", StringComparison.OrdinalIgnoreCase)))
            throw Error(ErrorCode.Invalid, "The file does not contain a Fantec document.");
        return root.Deserialize(FantecJsonContext.Type<Document>())
            ?? throw Error(ErrorCode.Invalid, "The file does not contain a Fantec document.");
    }

    private StoredSlot Slot(int index) => state.Slots.SingleOrDefault(x => x.Index == index)
        ?? throw Error(ErrorCode.NotFound, "Profile slot not found.");

    private StoredSlot[] ReplaceSlot(StoredSlot slot) => state.Slots.Select(x => x.Index == slot.Index ? slot : x).ToArray();

    private Journal Keep(Journal journal) => Dirty(journal)
        ? journal with { LastUnsaved = new KeptProfile(Profile(Current), clock.GetUtcNow()) }
        : journal;

    private static ProfileData Profile(Document doc) => new() { Fans = doc.Fans, Curves = doc.Curves };

    private static Document WithProfile(Document doc, ProfileData profile) =>
        doc with { Fans = profile.Fans, Curves = profile.Curves };

    private static bool Dirty(Journal journal)
    {
        var doc = journal.Current;
        if (ReferenceEquals(doc.Fans, journal.Baseline.Fans) && ReferenceEquals(doc.Curves, journal.Baseline.Curves)) return false;
        return !JsonSerializer.SerializeToUtf8Bytes(Profile(doc), FantecJsonContext.Type<ProfileData>()).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(journal.Baseline, FantecJsonContext.Type<ProfileData>()));
    }

    private Document Decorate(Journal journal, bool notice) => journal.Current with
    {
        Slots = journal.Slots.Select(slot => new ProfileSlot
        {
            Index = slot.Index, Name = slot.Name, SavedAt = slot.SavedAt, HasData = slot.Profile is not null
        }).ToArray(),
        HasUnsavedChanges = Dirty(journal),
        LastUnsavedAt = journal.LastUnsaved?.When,
        RestoredDraft = notice,
        CanUndo = undo.Count > 0,
        CanRedo = redo.Count > 0
    };

    private Document Commit(Journal next, bool remember = true, bool? notice = null, Action? alterHistory = null,
        bool? undoAvailable = null, bool? redoAvailable = null)
    {
        DocumentValidation.Validate(next.Current);
        next = next with
        {
            KnownControls = KnownControlIds.Concat(next.Current.Fans.Select(fan => fan.Id)).Distinct().ToArray(),
            Current = Decorate(next, notice ?? Current.RestoredDraft) with
            {
                Revision = checked(Current.Revision + 1),
                CanUndo = undoAvailable ?? (remember || undo.Count > 0),
                CanRedo = redoAvailable ?? (!remember && redo.Count > 0)
            }
        };
        Write(next);
        if (remember)
        {
            Push(undo, state);
            redo.Clear();
        }
        alterHistory?.Invoke();
        state = next;
        Changed?.Invoke(Current);
        return Current;
    }

    private static void Push(List<Journal> list, Journal journal)
    {
        if (list.Count == 50) list.RemoveAt(0);
        list.Add(journal);
    }

    private static Journal? Read(string file)
    {
        if (!File.Exists(file)) return null;
        try
        {
            using var stream = File.OpenRead(file);
            var journal = JsonSerializer.Deserialize(stream, JournalJson.Default.Journal);
            if (journal is not null)
            {
                DocumentValidation.Validate(journal.Current);
                DocumentValidation.Validate(new Document { Fans = journal.Baseline.Fans, Curves = journal.Baseline.Curves });
                var slots = journal.Slots;
                DocumentValidation.Require(slots.Count is >= 4 and <= 10 && slots.Select(x => x.Index).SequenceEqual(Enumerable.Range(0, slots.Count)),
                    "The journal profile slots are invalid.");
                DocumentValidation.Require(journal.Current.ActiveSlot is not { } active || (active >= 0 && active < slots.Count && slots[active].Profile is not null),
                    "The journal active slot is invalid.");
                var profiles = slots.Select(slot => slot.Profile).Append(journal.LastUnsaved?.Profile);
                foreach (var profile in profiles.OfType<ProfileData>())
                    DocumentValidation.Validate(new Document { Fans = profile.Fans, Curves = profile.Curves });
            }
            return journal;
        }
        catch (Exception ex) when (ex is JsonException or FantecException or NullReferenceException) { return null; }
    }

    private void Write(Journal journal, bool preserveBackup = false)
    {
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, journal, JournalJson.Default.Journal);
            file.Flush(flushToDisk: true);
        }
        if (!preserveBackup && File.Exists(path)) File.Replace(temporary, path, path + ".bak");
        else File.Move(temporary, path, overwrite: preserveBackup);
    }

    private static FantecException Error(ErrorCode code, string message) => new(code, message);
}
