namespace QlikDescriptionUpdater.Credentials;

/// <summary>Kullanıcı adı + şifre. ToString şifreyi asla göstermez; loglara ve rapora yazılmaz.</summary>
public sealed class Credential(string username, string password)
{
    public string Username { get; } = username;
    public string Password { get; } = password;

    public override string ToString() => $"kullanici=****({Username.Length} karakter), sifre=****({Password.Length} karakter)";

    /// <summary>Sbox değerini ayrıştırır. Beklenen format "kullanici;sifre"; şifrede ';' varsa korunur.</summary>
    public static Credential ParseSboxValue(string? value, string target)
    {
        var idx = value?.IndexOf(';') ?? -1;
        if (value is null || idx <= 0 || idx == value.Length - 1)
            throw new CredentialException($"Sbox değeri 'kullanici;sifre' formatında değil: {target}");
        return new Credential(value[..idx], value[(idx + 1)..]);
    }
}

public sealed class CredentialException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Veritabanı kimlik bilgisini sağlar (Sbox). Her çağrıda güncel değer alınır.</summary>
public interface ICredentialProvider
{
    Task<Credential> GetAsync(CancellationToken ct);
}
