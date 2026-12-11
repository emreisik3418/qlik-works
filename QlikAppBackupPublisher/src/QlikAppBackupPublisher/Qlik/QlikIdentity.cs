namespace QlikAppBackupPublisher.Qlik;

/// <summary>X-Qlik-User header'ında gönderilen / app sahibi olarak karşılaştırılan kimlik.</summary>
public sealed record QlikIdentity(string UserDirectory, string UserId)
{
    public string ToHeaderValue() => $"UserDirectory={UserDirectory}; UserId={UserId}";

    /// <summary>false: kullanıcı dizinsiz yazılmış; sahip eşleşmesi izinli dizin listesine göre yapılır.</summary>
    public bool HasDirectory => UserDirectory.Length > 0;

    public override string ToString() => HasDirectory ? $"{UserDirectory}\\{UserId}" : UserId;

    public bool Matches(QlikIdentity other) =>
        string.Equals(UserDirectory, other.UserDirectory, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(UserId, other.UserId, StringComparison.OrdinalIgnoreCase);

    public bool Matches(string? userDirectory, string? userId) =>
        string.Equals(UserDirectory, userDirectory, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(UserId, userId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// App sahibi bu kullanıcı mı: dizin yazılmışsa birebir; yazılmamışsa kullanıcı adı eşit ve
    /// sahibin dizini izinli listede (liste boşsa her dizin).
    /// </summary>
    public bool MatchesOwner(string? ownerDirectory, string? ownerUserId, IReadOnlyList<string> allowedDirectories)
    {
        if (!string.Equals(UserId, ownerUserId, StringComparison.OrdinalIgnoreCase)) return false;
        if (HasDirectory) return string.Equals(UserDirectory, ownerDirectory, StringComparison.OrdinalIgnoreCase);
        return allowedDirectories.Count == 0 ||
               allowedDirectories.Any(d => string.Equals(d, ownerDirectory, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Listeden gelen kullanıcı: "DOMAIN\kullanici" birebir; yalnızca "kullanici" ise izinli dizin tek ise o dizin,
    /// birden fazla ya da hiç yoksa dizinsiz kimlik (sahip eşleşmesi <see cref="MatchesOwner"/> ile yapılır).
    /// </summary>
    public static bool TryParseUser(string? text, IReadOnlyList<string> allowedDirectories, out QlikIdentity identity, out string error) =>
        TryParseCore(text, allowedDirectories.Count == 1 ? allowedDirectories[0] : null, allowEmptyDirectory: true, out identity, out error);

    /// <summary>
    /// "DOMAIN\kullanici", "UserDirectory=DOMAIN; UserId=kullanici" veya yalnızca "kullanici" (varsayılan dizinle) ayrıştırır.
    /// QRS filtre ifadelerine güvenle girebilmesi için tek tırnak, ters bölü (dizinde) ve kontrol karakterleri reddedilir.
    /// </summary>
    public static bool TryParse(string? text, string? defaultDirectory, out QlikIdentity identity, out string error) =>
        TryParseCore(text, defaultDirectory, allowEmptyDirectory: false, out identity, out error);

    private static bool TryParseCore(string? text, string? defaultDirectory, bool allowEmptyDirectory, out QlikIdentity identity, out string error)
    {
        identity = new QlikIdentity("", "");
        error = "";
        var t = (text ?? "").Trim();
        if (t.Length == 0) { error = "Kullanıcı boş"; return false; }

        string dir, id;
        if (t.Contains("UserDirectory=", StringComparison.OrdinalIgnoreCase))
        {
            dir = ""; id = "";
            foreach (var part in t.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;
                var key = part[..eq].Trim();
                var value = part[(eq + 1)..].Trim();
                if (key.Equals("UserDirectory", StringComparison.OrdinalIgnoreCase)) dir = value;
                else if (key.Equals("UserId", StringComparison.OrdinalIgnoreCase)) id = value;
            }
        }
        else
        {
            var slash = t.IndexOf('\\');
            if (slash >= 0)
            {
                dir = t[..slash].Trim();
                id = t[(slash + 1)..].Trim();
            }
            else
            {
                dir = (defaultDirectory ?? "").Trim();
                id = t;
            }
        }

        if (dir.Length == 0 && !allowEmptyDirectory)
        {
            error = $"Kullanıcı dizini yok: '{t}' (DOMAIN\\kullanici yazın veya varsayılan dizini ayarlayın)";
            return false;
        }
        if (id.Length == 0) { error = $"Kullanıcı adı yok: '{t}'"; return false; }
        if (HasUnsafeChars(dir) || HasUnsafeChars(id) || id.Contains('\\') || dir.Contains('\\'))
        {
            error = $"Kullanıcıda geçersiz karakter var: '{t}'";
            return false;
        }

        identity = new QlikIdentity(dir, id);
        return true;
    }

    public static QlikIdentity Parse(string? text, string? defaultDirectory) =>
        TryParse(text, defaultDirectory, out var identity, out var error)
            ? identity
            : throw new FormatException(error);

    private static bool HasUnsafeChars(string s) => s.Any(c => c == '\'' || char.IsControl(c));
}
