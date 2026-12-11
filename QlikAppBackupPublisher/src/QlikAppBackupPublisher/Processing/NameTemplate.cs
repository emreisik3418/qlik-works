using System.Text;
using QlikAppBackupPublisher.Models;

namespace QlikAppBackupPublisher.Processing;

/// <summary>Publish adı ve yedek dosya adları.</summary>
public static class NameTemplate
{
    /// <summary>{AppName} {AppId} {OwnerUserId} {OwnerUserDirectory} {OwnerName} {Date}</summary>
    public static string Render(string template, QrsApp app, DateTime now)
    {
        var result = new StringBuilder(template)
            .Replace("{AppName}", app.Name)
            .Replace("{AppId}", app.Id.ToString("D"))
            .Replace("{OwnerUserId}", app.Owner?.UserId ?? "")
            .Replace("{OwnerUserDirectory}", app.Owner?.UserDirectory ?? "")
            .Replace("{OwnerName}", string.IsNullOrWhiteSpace(app.Owner?.Name) ? app.Owner?.UserId ?? "" : app.Owner!.Name)
            .Replace("{Date}", now.ToString("yyyyMMdd"))
            .ToString()
            .Trim();
        return result.Length == 0 ? app.Name : result;
    }

    /// <summary>Dosya/klasör adı için geçersiz karakterleri '_' yapar ve uzunluğu sınırlar.</summary>
    public static string SafeFileName(string? name, int maxLength = 80)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['\\', '/', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var sb = new StringBuilder();
        foreach (var c in (name ?? "").Trim())
            sb.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
        var s = sb.ToString().Trim().TrimEnd('.');
        if (s.Length > maxLength) s = s[..maxLength].TrimEnd();
        return s.Length == 0 ? "_" : s;
    }
}
