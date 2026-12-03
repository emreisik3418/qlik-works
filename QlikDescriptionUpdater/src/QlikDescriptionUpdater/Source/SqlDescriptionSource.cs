using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Oracle.ManagedDataAccess.Client;
using QlikDescriptionUpdater.Configuration;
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
    private readonly SourceSettings _settings;
    private readonly ILogger _log = Log.ForContext<SqlDescriptionSource>();

    public SqlDescriptionSource(SourceSettings settings) => _settings = settings;

    public string Describe() =>
        $"{_settings.Provider} ({(string.IsNullOrWhiteSpace(_settings.QueryFile) ? "appsettings Query" : AppPaths.Resolve(_settings.QueryFile))})";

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

    private async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        DbConnection connection = _settings.Provider switch
        {
            DbProvider.Oracle => new OracleConnection(_settings.ConnectionString),
            DbProvider.SqlServer => new SqlConnection(_settings.ConnectionString),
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
