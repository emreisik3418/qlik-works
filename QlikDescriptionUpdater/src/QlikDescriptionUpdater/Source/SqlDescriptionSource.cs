using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Oracle.ManagedDataAccess.Client;
using QlikDescriptionUpdater.Configuration;
using QlikDescriptionUpdater.Credentials;
using QlikDescriptionUpdater.Processing;
using Serilog;

namespace QlikDescriptionUpdater.Source;

/// <summary>Açıklamaların güncel kaynağı.</summary>
public interface IDescriptionSource
{
    Task<IReadOnlyList<SourceRecord>> ReadAsync(CancellationToken ct);
}

/// <summary>
/// Sorguyu çalıştırır ve AppId + Description kolonlarını okur. Yalnızca okuma yapar; sorgu tek bir SELECT olmalıdır.
/// </summary>
public sealed class SqlDescriptionSource : IDescriptionSource
{
    /// <summary>Kullanıcı/şifre olarak kabul edilen bağlantı cümlesi anahtarları (Oracle ve SQL Server eş anlamlıları).</summary>
    private static readonly string[] CredentialKeys = ["User Id", "UserId", "Uid", "User", "Username", "Password", "Pwd"];

    private readonly SourceSettings _settings;
    private readonly ICredentialProvider? _credentials;
    private readonly ILogger _log = Log.ForContext<SqlDescriptionSource>();

    /// <param name="credentials">Sbox modunda kullanıcı/şifre sağlayıcı; ConnectionString modunda null.</param>
    public SqlDescriptionSource(SourceSettings settings, ICredentialProvider? credentials)
    {
        _settings = settings;
        _credentials = credentials;
        if (settings.CredentialSource == DbCredentialSource.Sbox && credentials is null)
            throw new ArgumentNullException(nameof(credentials), "Sbox modunda kimlik sağlayıcı gerekli.");
    }

    public string Describe() =>
        $"{_settings.Provider}, kimlik={_settings.CredentialSource} " +
        $"({(string.IsNullOrWhiteSpace(_settings.QueryFile) ? "appsettings Query" : AppPaths.Resolve(_settings.QueryFile))})";

    public async Task<IReadOnlyList<SourceRecord>> ReadAsync(CancellationToken ct)
    {
        var sql = LoadQuery();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = _settings.CommandTimeoutSeconds;
        if (command is OracleCommand oc) oc.InitialLOBFetchSize = -1; // CLOB açıklamaları tek seferde oku

        var started = DateTime.UtcNow;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
        var records = await ReadRecordsAsync(reader, _settings.AppIdColumn, _settings.DescriptionColumn, ct);

        _log.Information("Sorgu çalıştı: {Count} kayıt, {Seconds:n1} sn", records.Count, (DateTime.UtcNow - started).TotalSeconds);
        return records;
    }

    /// <summary>Bağlantı testi (ping komutu): bağlantıyı açar ve kapatır.</summary>
    public async Task<string> TestConnectionAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return connection.ServerVersion;
    }

    /// <summary>Sonuç kümesinden kayıtları okur (saf; DataTable.CreateDataReader ile test edilebilir).</summary>
    internal static async Task<List<SourceRecord>> ReadRecordsAsync(DbDataReader reader, string appIdColumn, string descriptionColumn, CancellationToken ct)
    {
        var appOrdinal = FindOrdinal(reader, appIdColumn);
        var descOrdinal = FindOrdinal(reader, descriptionColumn);

        var records = new List<SourceRecord>();
        var rowNumber = 0;
        while (await reader.ReadAsync(ct))
        {
            rowNumber++;
            records.Add(new SourceRecord(rowNumber, ToText(reader.GetValue(appOrdinal)), ToText(reader.GetValue(descOrdinal))));
        }
        return records;
    }

    private static int FindOrdinal(DbDataReader reader, string column)
    {
        for (var i = 0; i < reader.FieldCount; i++)
            if (string.Equals(reader.GetName(i), column.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;

        var available = string.Join(", ", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
        throw new InvalidOperationException($"Sorgu sonucunda '{column}' kolonu yok. Dönen kolonlar: {available}. " +
                                            "Sorguda alias kullanın veya Source:AppIdColumn / Source:DescriptionColumn ayarını düzeltin.");
    }

    private static string ToText(object value) => value switch
    {
        null or DBNull => "",
        string s => s,
        Guid g => g.ToString("D"),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    private string LoadQuery()
    {
        var sql = string.IsNullOrWhiteSpace(_settings.QueryFile)
            ? _settings.Query!
            : File.ReadAllText(AppPaths.Resolve(_settings.QueryFile));
        return PrepareQuery(sql, _settings.Provider);
    }

    /// <summary>Baş/son boşlukları ve Oracle'ın kabul etmediği sondaki ';' karakterini temizler.</summary>
    internal static string PrepareQuery(string sql, DbProvider provider)
    {
        var s = sql.Trim();
        if (provider == DbProvider.Oracle) s = s.TrimEnd(';').TrimEnd();
        if (s.Length == 0) throw new InvalidOperationException("Sorgu boş.");
        return s;
    }

    /// <summary>
    /// Bağlantı cümlesine Sbox'tan gelen kullanıcı/şifreyi ekler (saf, test edilebilir). Sbox modunda ayardaki
    /// bağlantı cümlesi kullanıcı/şifre içeremez; iki kaynağın karışması engellenir.
    /// </summary>
    internal static string BuildConnectionString(string baseConnectionString, Credential? credential)
    {
        if (credential is null) return baseConnectionString;

        var builder = new DbConnectionStringBuilder { ConnectionString = baseConnectionString };
        var present = CredentialKeys.Where(builder.ContainsKey).ToList();
        if (present.Count > 0)
            throw new InvalidOperationException(
                $"Source:CredentialSource=Sbox iken Source:ConnectionString kullanıcı/şifre içeremez (bulunan: {string.Join(", ", present)}).");

        builder["User Id"] = credential.Username;
        builder["Password"] = credential.Password;
        return builder.ConnectionString;
    }

    private async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        Credential? credential = null;
        if (_settings.CredentialSource == DbCredentialSource.Sbox)
        {
            credential = await _credentials!.GetAsync(ct);
            _log.Information("Veritabanı kimlik bilgisi Sbox'tan alındı.");
        }

        var connectionString = BuildConnectionString(_settings.ConnectionString, credential);
        DbConnection connection = _settings.Provider switch
        {
            DbProvider.Oracle => new OracleConnection(connectionString),
            DbProvider.SqlServer => new SqlConnection(connectionString),
            _ => throw new NotSupportedException($"Desteklenmeyen veritabanı: {_settings.Provider}")
        };
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
