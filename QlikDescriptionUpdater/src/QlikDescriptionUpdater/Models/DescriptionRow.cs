namespace QlikDescriptionUpdater.Models;

public enum RowStatus
{
    Pending,
    /// <summary>DRY-RUN: güncellenecekti.</summary>
    WouldUpdate,
    Updated,
    /// <summary>Qlik'teki description zaten sorgudakiyle aynı.</summary>
    Unchanged,
    Skipped,
    Error
}

/// <summary>Sorgu sonucundaki bir satır ve işlem sonucu.</summary>
public sealed class DescriptionRow
{
    /// <summary>Sorgu sonucundaki sıra numarası (1'den başlar).</summary>
    public int RowNumber { get; init; }
    public string AppIdRaw { get; init; } = "";
    public Guid AppId { get; set; }

    /// <summary>Sorgudan okunan, normalize edilmiş yeni açıklama.</summary>
    public string NewDescription { get; set; } = "";

    /// <summary>GUID geçerli, tekrar etmiyor → QRS'e gidilecek.</summary>
    public bool IsValid { get; set; }

    // ---- QRS ön kontrolünden
    public string? AppName { get; set; }
    public bool? AppPublished { get; set; }
    public string? StreamName { get; set; }
    public string? AppOwner { get; set; }
    /// <summary>Ön kontrolde okunan mevcut açıklama (rapor + yedek).</summary>
    public string? OldDescription { get; set; }

    // ---- sonuç
    public RowStatus Status { get; private set; } = RowStatus.Pending;
    public string Reason { get; private set; } = "";
    public DateTimeOffset? ProcessedAt { get; private set; }

    public bool IsActionable => Status == RowStatus.WouldUpdate;

    public void SetResult(RowStatus status, string reason)
    {
        Status = status;
        Reason = reason;
        ProcessedAt = DateTimeOffset.Now;
    }
}
