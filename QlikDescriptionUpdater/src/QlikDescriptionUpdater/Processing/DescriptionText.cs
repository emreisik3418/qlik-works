namespace QlikDescriptionUpdater.Processing;

/// <summary>Açıklama metni karşılaştırma/normalizasyon kuralları (saf mantık, test edilebilir).</summary>
public static class DescriptionText
{
    /// <summary>
    /// Satır sonlarını \n'e çevirir, kaynaktan gelen görünmez karakterleri temizler, baş/son boşlukları atar.
    /// Satır içindeki boşluklara dokunmaz.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Replace("​", "")   // zero-width space
            .Replace(' ', ' ')  // non-breaking space
            .Trim();
    }

    /// <summary>İki açıklama Qlik açısından aynı mı (normalize edilmiş halleri eşit mi)?</summary>
    public static bool AreEqual(string? a, string? b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);

    /// <summary>Rapor/log için tek satırlık kısa önizleme.</summary>
    public static string Preview(string? text, int max = 80)
    {
        var t = Normalize(text).Replace('\n', ' ');
        return t.Length <= max ? t : t[..max] + "…";
    }
}
