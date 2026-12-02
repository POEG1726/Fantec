using System.Text.Json;
using Fantec.Contracts;
using Fantec.Core;
using Xunit;

namespace Fantec.Backend.Tests;

public sealed class DocumentUpgradeTests
{
    [Fact]
    public void MissingFieldsTakeTheirDefaults()
    {
        var doc = JsonSerializer.Deserialize("""
            {"fans":[{"id":"rear","name":""}],"curves":[{"type":"graph","id":"g","name":"G","damping":{}}],"settings":{}}
            """, FantecJsonContext.Type<Document>())!;
        string Json<T>(T value) => JsonSerializer.Serialize(value, FantecJsonContext.Type<T>());
        Assert.Equal(Json(new Settings()), Json(doc.Settings));
        Assert.Equal(Json(new Fan { Id = "rear", Name = "" }), Json(doc.Fans[0]));
        Assert.Equal(Json(new Damping()), Json(((GraphCurve)doc.Curves[0]).Damping));
    }

    [Fact]
    public void AnUnreadableJournalIsKeptAside()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fantec-upgrade-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "draft.json"), """{"current":{"fans":[],"curves":[],"settings":{"storageIntervalSeconds":0}}}""");
            var store = new DocumentStore(directory, new Document(), TimeProvider.System);
            Assert.Empty(store.Current.Curves);
            var kept = Assert.Single(Directory.GetFiles(directory, "draft.json.unreadable-*"));
            Assert.Contains("storageIntervalSeconds", File.ReadAllText(kept));
        }
        finally { Directory.Delete(directory, true); }
    }
}
