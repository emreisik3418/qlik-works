using QlikAppBackupPublisher.Qlik;

namespace QlikAppBackupPublisher.Models;

public enum ItemStatus
{
    /// <summary>Henüz değerlendirilmedi.</summary>
    Pending,
    /// <summary>DRY-RUN: işlenecek.</summary>
    Planned,
    /// <summary>EXECUTE: yedek alındı ve publish/replace yapıldı.</summary>
    Done,
    Skipped,
    Error
}

public enum PlannedAction
{
    None,
    /// <summary>Yeni app olarak hedef stream'e publish.</summary>
    Publish,
    /// <summary>Hedef stream'deki aynı isimli app'in içeriğini değiştir.</summary>
    Replace
}

/// <summary>Tek bir app için iş kaydı (Excel satırı veya ayrılan kullanıcının bir app'i).</summary>
public sealed class WorkItem
{
    /// <summary>Excel satır numarası veya sorgu satır numarası.</summary>
    public int SourceRow { get; init; }
    /// <summary>Kaynakta yazan kullanıcı (ham).</summary>
    public string InputUser { get; init; } = "";
    public string AppIdRaw { get; init; } = "";

    public QlikIdentity? ExpectedOwner { get; set; }
    public Guid? AppId { get; set; }
    public QrsApp? App { get; set; }

    public string? TargetName { get; set; }
    public QrsApp? ExistingTarget { get; set; }
    public PlannedAction Action { get; set; } = PlannedAction.None;

    public ItemStatus Status { get; private set; } = ItemStatus.Pending;
    public string Reason { get; private set; } = "";
    /// <summary>Hata olmayan uyarılar (ör. sahip uyuşmazlığı, RequireOwnerMatch=false).</summary>
    public List<string> Warnings { get; } = [];

    public string? BackupFile { get; set; }
    public long BackupSize { get; set; }
    public Guid? ImportedCopyId { get; set; }
    public Guid? ResultAppId { get; set; }
    public DateTime? ProcessedAt { get; set; }

    /// <summary>Değerlendirmeye / işlemeye devam edilebilir mi.</summary>
    public bool IsOpen => Status is ItemStatus.Pending or ItemStatus.Planned;

    public void SetResult(ItemStatus status, string reason = "")
    {
        Status = status;
        Reason = reason;
    }
}

public sealed record ResolvedNodes(string ExportHost, string ExportSource, string PublishHost, string PublishSource);
