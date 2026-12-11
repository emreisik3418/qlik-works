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
        var sql = PrepareQuery(LoadQuery(), _db.Provider);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = _db.CommandTimeoutSeconds;

        var started = DateTime.UtcNow;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
        var records = await ReadRecordsAsync(reader, _job.UserDirectoryColumn, _job.UserIdColumn, ct);
        _log.Information("Ayrılan kullanıcı sorgusu çalıştı: {Count} satır, {Seconds:n1} sn", records.Count, (DateTime.UtcNow - started).TotalSeconds);
        return records;
    }

    public async Task<string> TestConnectionAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return connection.ServerVersion;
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
