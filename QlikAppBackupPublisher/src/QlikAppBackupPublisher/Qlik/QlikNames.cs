using System.Globalization;
using System.Text;

namespace QlikAppBackupPublisher.Qlik;

/// <summary>
/// Stream / app adı karşılaştırması. Türkçe adlarda aynı görünen ama farklı yazılmış karakterler olabilir:
/// "İ" tek karakter (U+0130) veya "I" + birleşik nokta (U+0307), bölünmez boşluk (U+00A0), çift boşluk,
/// sıfır genişlikli karakterler. Adlar karşılaştırmadan önce NFC'ye çevrilir, boşluklar sadeleştirilir ve
/// tr-TR kültürüyle büyük/küçük harf duyarsız karşılaştırılır (i/İ, ı/I doğru eşleşir).
/// </summary>
public static class QlikNames
{
    private static readonly CompareInfo Turkish = CultureInfo.GetCultureInfo("tr-TR").CompareInfo;

    public static readonly StringComparer Comparer = new NameComparer();

    public static string Normalize(string? name)
    {
        var s = (name ?? "").Normalize(NormalizationForm.FormC);
        var sb = new StringBuilder(s.Length);
        var lastWasSpace = false;
        foreach (var c in s)
        {
            if (c is '​' or '‌' or '‍' or '﻿') continue; // görünmez karakterler
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace) sb.Append(' ');
                lastWasSpace = true;
                continue;
            }
            sb.Append(c);
            lastWasSpace = false;
        }
        return sb.ToString().Trim();
    }

    /// <summary>Normalize edilmiş adlar Türkçe kurallarla, büyük/küçük harf duyarsız eşit mi.</summary>
    public static bool AreEqual(string? a, string? b) =>
        Turkish.Compare(Normalize(a), Normalize(b), CompareOptions.IgnoreCase) == 0;

    /// <summary>Aksan/nokta duyarsız eşitlik (İŞTEN = ISTEN = işten). Yalnızca tek eşleşme varsa yedek olarak kullanılır.</summary>
    public static bool AreLooselyEqual(string? a, string? b) =>
        string.Equals(Fold(a), Fold(b), StringComparison.Ordinal);

    /// <summary>Hata mesajında karakter farkını görmek için ASCII dışı karakterleri U+XXXX olarak gösterir.</summary>
    public static string Describe(string? name)
    {
        var sb = new StringBuilder();
        foreach (var c in name ?? "")
            sb.Append(c is >= ' ' and <= '~' ? c.ToString() : $"[U+{(int)c:X4}]");
        return sb.ToString();
    }

    private static string Fold(string? name)
    {
        var decomposed = Normalize(name).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(c switch
            {
                'ı' => 'i',
                'İ' => 'i',
                _ => char.ToLowerInvariant(c)
            });
        }
        return sb.ToString();
    }

    private sealed class NameComparer : StringComparer
    {
        public override int Compare(string? x, string? y) => Turkish.Compare(Normalize(x), Normalize(y), CompareOptions.IgnoreCase);
        public override bool Equals(string? x, string? y) => Compare(x, y) == 0;
        public override int GetHashCode(string obj) => Turkish.GetHashCode(Normalize(obj), CompareOptions.IgnoreCase);
    }
}
