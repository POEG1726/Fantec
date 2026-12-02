namespace Fantec.Contracts;

public enum ClientKind { Ui, Tray, Cli, Mcp }
public enum ErrorCode { NotConnected, NotFound, Invalid, Conflict, Busy, Unsupported, Internal }

public sealed class FantecException(ErrorCode code, string message) : Exception(message)
{
    public ErrorCode Code { get; } = code;
}

// Implemented by Fantec.Client over the named pipe. Each method maps to the IPC method of the same name
// in camelCase ("upsertFan"). Mutations return the new document. Events arrive on a thread-pool thread.
public interface IFantecClient : IAsyncDisposable
{
    bool IsConnected { get; }
    event Action<Snapshot>? SnapshotReceived;
    event Action<Document>? DocumentChanged;
    event Action<EventEntry>? EventLogged;
    event Action<bool>? ConnectionChanged;

    Task ConnectAsync(CancellationToken ct = default);

    Task<Document> GetDocumentAsync(CancellationToken ct = default);
    Task<Snapshot> GetSnapshotAsync(CancellationToken ct = default);
    Task<History> GetHistoryAsync(IReadOnlyList<string> ids, CancellationToken ct = default);
    Task<IReadOnlyList<EventEntry>> GetEventsAsync(int max, CancellationToken ct = default);

    Task<Document> UpsertFanAsync(Fan fan, CancellationToken ct = default);
    Task<Document> UpsertCurveAsync(Curve curve, CancellationToken ct = default);
    Task<Document> DeleteCurveAsync(string id, CancellationToken ct = default);
    Task<Document> ReorderFansAsync(IReadOnlyList<string> ids, CancellationToken ct = default);
    Task<Document> ReorderCurvesAsync(IReadOnlyList<string> ids, CancellationToken ct = default);
    Task<Document> UpsertCustomSensorAsync(CustomSensor sensor, CancellationToken ct = default);
    Task<Document> DeleteCustomSensorAsync(string id, CancellationToken ct = default);
    Task<Document> UpdateSettingsAsync(Settings settings, CancellationToken ct = default);
    Task<double?> EvaluateCurveAsync(Curve curve, double temperature, CancellationToken ct = default);

    Task<Document> UndoAsync(CancellationToken ct = default);
    Task<Document> RedoAsync(CancellationToken ct = default);
    Task<Document> DiscardDraftAsync(CancellationToken ct = default);      // back to the active slot
    Task<Document> RestoreLastUnsavedAsync(CancellationToken ct = default); // swaps it with the current state if that is unsaved too
    Task<Document> DismissDraftNoticeAsync(CancellationToken ct = default);

    Task<ProfileData> GetSavedProfileAsync(CancellationToken ct = default);   // what the active slot holds; unsaved changes are measured against it
    Task<Document> SaveSlotAsync(int index, CancellationToken ct = default);
    Task<Document> LoadSlotAsync(int index, CancellationToken ct = default);
    Task<Document> RenameSlotAsync(int index, string name, CancellationToken ct = default);
    Task<Document> ClearSlotAsync(int index, CancellationToken ct = default);
    Task<Document> AddSlotAsync(CancellationToken ct = default);

    Task ExportFileAsync(string path, CancellationToken ct = default);
    Task<Document> ImportFileAsync(string path, CancellationToken ct = default);
    Task<ImportReport> ImportFanControlAsync(string path, CancellationToken ct = default);

    Task SetPausedAsync(bool paused, CancellationToken ct = default);
    Task BoostAsync(double duty, double seconds, CancellationToken ct = default);   // seconds <= 0 cancels
    Task OverrideFanAsync(string fanId, double duty, double seconds, CancellationToken ct = default);
    Task RefreshSensorsAsync(CancellationToken ct = default);
    Task SetWindowHiddenAsync(bool hidden, CancellationToken ct = default);   // a hidden window does not keep sensors at full rate

    Task StartCalibrationAsync(IReadOnlyList<string> fanIds, CancellationToken ct = default);
    Task CancelCalibrationAsync(CancellationToken ct = default);
    Task StartPairingAsync(IReadOnlyList<string> fanIds, CancellationToken ct = default);  // results are applied on completion
    Task CancelPairingAsync(CancellationToken ct = default);

    Task<IReadOnlyList<BiosTarget>> GetBiosTargetsAsync(CancellationToken ct = default);
    /// <param name="assignments">Null maps the board's fans to their headers and picks each source from the fan's curve.</param>
    Task<BiosPlan> PlanBiosExportAsync(string targetId, IReadOnlyList<BiosAssignment>? assignments, string? baseImageBase64, CancellationToken ct = default);

    Task ShutdownAsync(CancellationToken ct = default);
}
