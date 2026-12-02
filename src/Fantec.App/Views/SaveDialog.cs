using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Fantec.App.Services;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Fantec.App.Views;

/// <summary>Asks which profile to save the current setup to, and lists what changed since the active profile was saved.</summary>
public static class SaveDialog
{
    /// <returns>The slot to save to, or null when cancelled.</returns>
    public static async Task<int?> AskAsync(Session session, XamlRoot root)
    {
        var d = session.Document;
        var slots = d.Slots;
        if (slots.Count == 0) return null;
        var active = slots.FirstOrDefault(s => s.Index == d.ActiveSlot);
        ProfileData? saved = null;
        if (active is { HasData: true })
            try { saved = await session.Client.GetSavedProfileAsync(); }
            catch (Exception) { }      // the list only helps; saving works without it

        var target = new ComboBox { MinWidth = 260 };
        target.Loaded += Look.HidePill;
        foreach (var s in slots) target.Items.Add(s.Name + (s == active ? " (current)" : s.HasData ? "" : " (empty)"));
        var preferred = active ?? slots.FirstOrDefault(s => !s.HasData) ?? slots[0];
        target.SelectedIndex = IndexOf(preferred);

        var note = new TextBlock { Style = Style("SubText"), TextWrapping = TextWrapping.Wrap };
        void Note()
        {
            var slot = target.SelectedIndex >= 0 ? slots[target.SelectedIndex] : null;
            note.Text = slot is { HasData: true } && slot != active ? $"Replaces what {slot.Name} holds now." : "";
            note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        target.SelectionChanged += (_, _) => Note();
        Note();

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        row.Children.Add(new TextBlock { Style = Style("BodyText"), Text = "Save to", VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(target);

        var content = new StackPanel { Spacing = 12, Width = 440 };
        content.Children.Add(row);
        content.Children.Add(note);
        if (active is null)
            content.Children.Add(new TextBlock { Style = Style("SubText"), Text = "This setup is not saved to a profile yet.", TextWrapping = TextWrapping.Wrap });
        else if (saved is not null)
        {
            var lines = ProfileChanges.Describe(saved, d);
            content.Children.Add(new TextBlock
            {
                Style = Style("StrongText"), TextWrapping = TextWrapping.Wrap,
                Text = lines.Count == 0 ? $"No changes since {active.Name} was saved." : $"Changes since {active.Name} was saved",
            });
            var list = new StackPanel { Spacing = 4 };
            foreach (var line in lines) list.Children.Add(new TextBlock { Style = Style("SubText"), Text = "•  " + line, TextWrapping = TextWrapping.Wrap });
            // Auto: an always-on scroll bar expands under the pointer, taller than a short list, and grew the dialog.
            if (lines.Count > 0)
                content.Children.Add(new ScrollViewer { Content = list, MaxHeight = 300, Background = Look.Clear, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        }

        var result = await Dialogs.Create(root, "Save changes", content, "Save", "Cancel", width: 440).OpenAsync();
        return result == ContentDialogResult.Primary && target.SelectedIndex >= 0 ? slots[target.SelectedIndex].Index : null;

        int IndexOf(ProfileSlot slot)
        {
            for (var i = 0; i < slots.Count; i++) if (slots[i] == slot) return i;
            return 0;
        }
    }

    private static Style Style(string key) => (Style)Application.Current.Resources[key];
}

/// <summary>Plain lines describing how the fans and curves differ from a saved profile.</summary>
public static class ProfileChanges
{
    public static List<string> Describe(ProfileData saved, Document now)
    {
        var lines = new List<string>();
        Compare("fan", [.. saved.Fans.OrderBy(f => f.Order)], [.. now.Fans.OrderBy(f => f.Order)], f => f.Id, f => f.DisplayName, FantecJsonContext.Type<Fan>(), lines);
        Compare("curve", saved.Curves, now.Curves, c => c.Id, c => c.Name, FantecJsonContext.Type<Curve>(), lines);
        return lines;
    }

    private static void Compare<T>(string kind, IReadOnlyList<T> before, IReadOnlyList<T> after, Func<T, string> id, Func<T, string> name,
        JsonTypeInfo<T> type, List<string> lines)
    {
        var old = before.GroupBy(id).ToDictionary(g => g.Key, g => g.First());
        var kept = after.Select(id).ToHashSet();
        foreach (var item in after)
        {
            if (!old.TryGetValue(id(item), out var was)) { lines.Add($"Added {kind} {name(item)}"); continue; }
            if (name(was) != name(item)) lines.Add($"Renamed {kind} {name(was)} to {name(item)}");
            var changed = Differences(JsonSerializer.SerializeToElement(was, type), JsonSerializer.SerializeToElement(item, type));
            if (changed.Count > 0) lines.Add($"{name(item)}: {string.Join(", ", changed)}");
        }
        foreach (var gone in before.Where(b => !kept.Contains(id(b)))) lines.Add($"Removed {kind} {name(gone)}");
        if (!after.Select(id).Where(old.ContainsKey).SequenceEqual(before.Select(id).Where(kept.Contains)))
            lines.Add($"Changed the order of the {kind}s");
    }

    // Top-level properties that differ, as words; a plain value shows how it changed ("min duty 20 → 25").
    private static List<string> Differences(JsonElement before, JsonElement after)
    {
        var result = new List<string>();
        var names = before.EnumerateObject().Select(p => p.Name).Union(after.EnumerateObject().Select(p => p.Name));
        foreach (var property in names)
        {
            if (property is "name" or "order" or "systemName") continue;     // renames and order have their own lines
            var a = before.TryGetProperty(property, out var x) ? x : default;
            var b = after.TryGetProperty(property, out var y) ? y : default;
            if (Raw(a) == Raw(b)) continue;
            var words = Words(property);
            result.Add(property.EndsWith("Id", StringComparison.Ordinal) || property.EndsWith("Ids", StringComparison.Ordinal) || !Plain(a) || !Plain(b)
                ? words : $"{words} {Value(a)} → {Value(b)}");
        }
        return result;
    }

    private static string Raw(JsonElement e) => e.ValueKind == JsonValueKind.Undefined ? "" : e.GetRawText();

    private static bool Plain(JsonElement e) =>
        e.ValueKind is JsonValueKind.Number or JsonValueKind.String or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined;

    private static string Value(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.True => "on",
        JsonValueKind.False => "off",
        JsonValueKind.Number => e.GetDouble().ToString("0.#", System.Globalization.CultureInfo.CurrentCulture),
        _ => "none",
    };

    // "speedSensorId" → "speed sensor", "curveIds" → "curves", "minDuty" → "min duty".
    private static string Words(string property)
    {
        if (property.EndsWith("Ids", StringComparison.Ordinal)) property = property[..^3] + "s";
        else if (property.EndsWith("Id", StringComparison.Ordinal)) property = property[..^2];
        var text = new System.Text.StringBuilder();
        foreach (var c in property)
        {
            if (char.IsUpper(c)) text.Append(' ').Append(char.ToLowerInvariant(c));
            else text.Append(c);
        }
        return text.ToString();
    }
}
