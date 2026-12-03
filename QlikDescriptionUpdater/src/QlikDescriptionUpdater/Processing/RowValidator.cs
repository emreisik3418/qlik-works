using QlikDescriptionUpdater.Configuration;
using QlikDescriptionUpdater.Models;

namespace QlikDescriptionUpdater.Processing;

/// <summary>Kaynaktan gelen ham kayıt (sorgu satırı).</summary>
public sealed record SourceRecord(int RowNumber, string AppIdRaw, string? Description);

/// <summary>
/// Ham kayıtları doğrular (saf mantık): geçersiz GUID, boş/uzun açıklama, tekrar eden ve çelişen app'ler.
/// </summary>
public static class RowValidator
{
    public static List<DescriptionRow> Validate(IEnumerable<SourceRecord> records, ProcessingSettings processing)
    {
        var rows = new List<DescriptionRow>();
        var seen = new Dictionary<Guid, DescriptionRow>();

        foreach (var rec in records)
        {
            var appRaw = DescriptionText.Normalize(rec.AppIdRaw);
            var desc = DescriptionText.Normalize(rec.Description);
            var row = new DescriptionRow { RowNumber = rec.RowNumber, AppIdRaw = appRaw, NewDescription = desc };
            rows.Add(row);

            if (appRaw.Length == 0)
            {
                row.SetResult(RowStatus.Error, "Eksik değer: AppId boş");
                continue;
            }

            if (!TryParseGuid(appRaw, out var appId))
            {
                row.SetResult(RowStatus.Error, $"Geçersiz GUID: AppId '{appRaw}'");
                continue;
            }
            row.AppId = appId;

            if (desc.Length == 0 && processing.EmptyDescription == EmptyDescriptionMode.Skip)
            {
                row.SetResult(RowStatus.Skipped, "Description boş (EmptyDescription=Skip)");
                continue;
            }

            if (processing.MaxDescriptionLength > 0 && desc.Length > processing.MaxDescriptionLength)
            {
                row.SetResult(RowStatus.Error, $"Description çok uzun: {desc.Length} karakter (sınır {processing.MaxDescriptionLength})");
                continue;
            }

            if (seen.TryGetValue(appId, out var first))
            {
                if (DescriptionText.AreEqual(first.NewDescription, desc))
                {
                    row.SetResult(RowStatus.Skipped, $"Tekrar eden kayıt (ilk geçtiği satır: {first.RowNumber})");
                }
                else
                {
                    // Aynı app için iki farklı metin: hangisinin doğru olduğu bilinemez → ikisi de yazılmaz.
                    row.SetResult(RowStatus.Error, $"Çelişkili kayıt: aynı AppId {first.RowNumber}. satırda farklı description ile var");
                    if (first.IsValid)
                    {
                        first.IsValid = false;
                        first.SetResult(RowStatus.Error, $"Çelişkili kayıt: aynı AppId {rec.RowNumber}. satırda farklı description ile var");
                    }
                }
                continue;
            }

            seen[appId] = row;
            row.IsValid = true;
        }

        return rows;
    }

    private static bool TryParseGuid(string text, out Guid value)
    {
        var t = text.Trim().Trim('{', '}');
        return Guid.TryParseExact(t, "D", out value) || Guid.TryParseExact(t, "N", out value);
    }
}
