using System.Text.Json.Nodes;
using QlikSheetCleaner.Qlik;

namespace QlikSheetCleaner.Restore;

public enum RestoreStatus
{
    Pending,
    WouldRestore,
    Restored,
    Skipped,
    Error
}

/// <summary>Geri yüklenecek tek bir sheet (bir JSON yedeği).</summary>
public sealed class RestoreItem
{
    /// <summary>Kaynak: JSON dosya yolu veya "rapor satır N".</summary>
    public required string Source { get; init; }
    public string? BackupFile { get; set; }

    public Guid AppId { get; set; }
    public string? AppName { get; set; }
    public string EngineObjectId { get; set; } = "";
    public Guid? OriginalQrsObjectId { get; set; }
    public string? Title { get; set; }
    public QlikIdentity? Owner { get; set; }
    public bool WasPublished { get; set; }
    public DateTimeOffset? BackupCreatedAt { get; set; }
    public JsonNode? PropertyTree { get; set; }

    /// <summary>Engine'de oluşturan kimlik (owner veya servis hesabı).</summary>
    public QlikIdentity? CreatedAs { get; set; }

    public RestoreStatus Status { get; private set; } = RestoreStatus.Pending;
    public string Reason { get; private set; } = "";
    public DateTimeOffset? ProcessedAt { get; private set; }

    public bool IsReady => Status == RestoreStatus.Pending;

    public void SetResult(RestoreStatus status, string reason)
    {
        Status = status;
        Reason = reason;
        ProcessedAt = DateTimeOffset.Now;
    }

    public override string ToString() => $"{Title} ({EngineObjectId}) app {AppId}";
}
