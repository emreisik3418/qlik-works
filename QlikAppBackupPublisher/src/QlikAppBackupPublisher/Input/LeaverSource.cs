using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Oracle.ManagedDataAccess.Client;
using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Credentials;
using Serilog;

namespace QlikAppBackupPublisher.Input;

/// <summary>Sorgudan gelen ham kullanıcı satırı.</summary>
public sealed record LeaverRecord(int RowNumber, string UserDirectory, string UserId);

/// <summary>ping için sorgu denemesi sonucu.</summary>
public sealed record LeaverProbe(string ServerVersion, string SessionUser, string SessionRoles, int RowCount, IReadOnlyList<LeaverRecord> Sample);

/// <summary>
/// İşten ayrılan kullanıcıları veritabanı sorgusundan okur (Oracle / SQL Server). DB kullanıcı/şifresi Sbox'tan
/// her çalıştırmada alınır ve yalnızca bellekte bağlantı cümlesine eklenir.
/// </summary>
public sealed class LeaverSource
{
    private static readonly string[] CredentialKeys = ["User Id", "UserId", "Uid", "User", "Username", "Password", "Pwd"];

    private readonly DatabaseSettings _db;
    private readonly LeaversJobSettings _job;
    private readonly ICredentialProvider? _credentials;
    private readonly ILogger _log = Log.ForContext<LeaverSource>();

    public LeaverSource(DatabaseSettings db, LeaversJobSettings job, ICredentialProvider? credentials)
    {
        _db = db;
        _job = job;
        _credentials = credentials;
        if (db.CredentialSource == DbCredentialSource.Sbox && credentials is null)
            throw new ArgumentNullException(nameof(credentials), "Sbox modunda kimlik sağlayıcı gerekli.");
    }

    public string Describe() =>
        $"{_db.Provider}, kimlik={_db.CredentialSource} " +
        $"({(string.IsNullOrWhiteSpace(_job.QueryFile) ? "appsettings Query" : AppPaths.Resolve(_job.QueryFile))})";

    public async Task<IReadOnlyList<LeaverRecord>> ReadAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var user = await ScalarAsync(connection, SessionUserSql(_db.Provider), ct);
        _log.Information("Veritabanına {DbUser} kullanıcısıyla bağlanıldı.", user);

        var started = DateTime.UtcNow;
        var records = await RunQueryAsync(connection, user, ct);
        _log.Information("Ayrılan kullanıcı sorgusu çalıştı: {Count} satır, {Seconds:n1} sn", records.Count, (DateTime.UtcNow - started).TotalSeconds);
        return records;
    }

    /// <summary>ping: bağlantı, oturum kullanıcısı/rolleri ve sorgunun kendisi (satır sayısı + ilk birkaç kullanıcı).</summary>
    public async Task<LeaverProbe> ProbeAsync(int sampleSize, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var user = await ScalarAsync(connection, SessionUserSql(_db.Provider), ct);
        var roles = _db.Provider == DbProvider.Oracle
            ? await ListAsync(connection, "SELECT ROLE FROM SESSION_ROLES ORDER BY ROLE", ct)
            : "";
        var records = await RunQueryAsync(connection, user, ct);
        return new LeaverProbe(connection.ServerVersion, user, roles, records.Count, records.Take(sampleSize).ToList());
    }

    private async Task<List<LeaverRecord>> RunQueryAsync(DbConnection connection, string sessionUser, CancellationToken ct)
    {
        var sql = PrepareQuery(LoadQuery(), _db.Provider);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = _db.CommandTimeoutSeconds;
        try
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
            return await ReadRecordsAsync(reader, _job.UserDirectoryColumn, _job.UserIdColumn, ct);
        }
        catch (DbException ex) when (ExplainDbError(ex.Message, sessionUser) is { } hint)
        {
            throw new InvalidOperationException(hint, ex);
        }
    }

    /// <summary>Sık görülen Oracle yetki hatalarına açıklama ekler (saf, test edilebilir).</summary>
    internal static string? ExplainDbError(string message, string sessionUser)
    {
        if (message.Contains("ORA-01031", StringComparison.Ordinal))
            return $"Sorgu yetki hatası (ORA-01031). Bağlanılan DB kullanıcısı: {sessionUser}. Olası nedenler: " +
                   "(1) yetki başka bir kullanıcıya verilmiş (Sbox:DbTarget kaydı farklı kullanıcı döndürüyor olabilir); " +
                   "(2) sorgulanan nesne başka şemadaki bir VIEW ve view sahibinin alttaki tablolarda WITH GRANT OPTION yetkisi yok; " +
                   "(3) yetki bir role verilmiş ve rol bu kullanıcı için varsayılan (default) rol değil; " +
                   "(4) sorgu DB link veya yetkisi olmayan bir fonksiyon kullanıyor. " +
                   $"Aynı kullanıcıyla SQL Developer'da sorguyu deneyin. Asıl hata: {message}";
        if (message.Contains("ORA-00942", StringComparison.Ordinal))
            return $"Tablo/view bulunamadı veya görülemiyor (ORA-00942). Bağlanılan DB kullanıcısı: {sessionUser}. " +
                   $"Sorguda şema adını yazın (ŞEMA.TABLO) ve bu kullanıcıya SELECT yetkisi verildiğini kontrol edin. Asıl hata: {message}";
        return null;
    }

    private static string SessionUserSql(DbProvider provider) =>
        provider == DbProvider.Oracle ? "SELECT USER FROM DUAL" : "SELECT SUSER_SNAME()";

    private async Task<string> ScalarAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = _db.CommandTimeoutSeconds;
            return ToText(await command.ExecuteScalarAsync(ct));
        }
        catch (DbException ex)
        {
            _log.Debug(ex, "Oturum bilgisi okunamadı: {Sql}", sql);
            return "?";
        }
    }

    private async Task<string> ListAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = _db.CommandTimeoutSeconds;
            await using var reader = await command.ExecuteReaderAsync(ct);
            var values = new List<string>();
            while (await reader.ReadAsync(ct)) values.Add(ToText(reader.GetValue(0)));
            return values.Count == 0 ? "(yok)" : string.Join(", ", values);
        }
        catch (DbException ex)
        {
            _log.Debug(ex, "Oturum bilgisi okunamadı: {Sql}", sql);
            return "?";
        }
    }

    /// <summary>Sonuç kümesini okur (saf; DataTable.CreateDataReader ile test edilebilir). Dizin kolonu isteğe bağlıdır.</summary>
    internal static async Task<List<LeaverRecord>> ReadRecordsAsync(DbDataReader reader, string? directoryColumn, string userIdColumn, CancellationToken ct)
    {
        var userOrdinal = FindOrdinal(reader, userIdColumn)
                          ?? throw new InvalidOperationException(
                              $"Sorgu sonucunda '{userIdColumn}' kolonu yok. Dönen kolonlar: {ColumnList(reader)}. Sorguda alias kullanın veya LeaversJob:UserIdColumn'u düzeltin.");
        var dirOrdinal = string.IsNullOrWhiteSpace(directoryColumn) ? null : FindOrdinal(reader, directoryColumn);

        var list = new List<LeaverRecord>();
        var row = 0;
        while (await reader.ReadAsync(ct))
        {
            row++;
            var dir = dirOrdinal is null ? "" : ToText(reader.GetValue(dirOrdinal.Value));
            list.Add(new LeaverRecord(row, dir.Trim(), ToText(reader.GetValue(userOrdinal)).Trim()));
        }
        return list;
    }

    private static int? FindOrdinal(DbDataReader reader, string column)
    {
        for (var i = 0; i < reader.FieldCount; i++)
            if (string.Equals(reader.GetName(i), column.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;
        return null;
    }

    private static string ColumnList(DbDataReader reader) =>
        string.Join(", ", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));

    private static string ToText(object? value) => value switch
    {
        null or DBNull => "",
        string s => s,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    private string LoadQuery() =>
        string.IsNullOrWhiteSpace(_job.QueryFile) ? _job.Query! : File.ReadAllText(AppPaths.Resolve(_job.QueryFile));

    internal static string PrepareQuery(string sql, DbProvider provider)
    {
        var s = sql.Trim();
        if (provider == DbProvider.Oracle) s = s.TrimEnd(';').TrimEnd();
        if (s.Length == 0) throw new InvalidOperationException("Sorgu boş.");
        return s;
    }

    /// <summary>Sbox'tan gelen kullanıcı/şifreyi bağlantı cümlesine ekler; ayardaki cümle kullanıcı/şifre içeremez.</summary>
    internal static string BuildConnectionString(string baseConnectionString, Credential? credential)
    {
        if (credential is null) return baseConnectionString;
        var builder = new DbConnectionStringBuilder { ConnectionString = baseConnectionString };
        var present = CredentialKeys.Where(builder.ContainsKey).ToList();
        if (present.Count > 0)
            throw new InvalidOperationException(
                $"Database:CredentialSource=Sbox iken Database:ConnectionString kullanıcı/şifre içeremez (bulunan: {string.Join(", ", present)}).");
        builder["User Id"] = credential.Username;
        builder["Password"] = credential.Password;
        return builder.ConnectionString;
    }

    private async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        Credential? credential = null;
        if (_db.CredentialSource == DbCredentialSource.Sbox)
        {
            credential = await _credentials!.GetAsync(ct);
            _log.Information("Veritabanı kimlik bilgisi Sbox'tan alındı.");
        }

        var cs = BuildConnectionString(_db.ConnectionString, credential);
        DbConnection connection = _db.Provider switch
        {
            DbProvider.Oracle => new OracleConnection(cs),
            DbProvider.SqlServer => new SqlConnection(cs),
            _ => throw new NotSupportedException($"Desteklenmeyen veritabanı: {_db.Provider}")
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
