using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Polly;
using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Models;
using Serilog;

namespace QlikAppBackupPublisher.Qlik;

public sealed class QrsException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public QrsException(HttpStatusCode statusCode, string message) : base(message) => StatusCode = statusCode;
}

/// <summary>
/// Tek bir node'a bağlı QRS istemcisi (port 4242, sertifika + X-Qlik-User). Export ve publish farklı node'lardan
/// yapıldığı için her node için ayrı bir örnek oluşturulur; sertifika ve servis kullanıcısı ortaktır.
/// GET çağrıları (ve export indirme) retry hattından geçer; POST/PUT/DELETE tek seferdir.
/// </summary>
public sealed class QrsClient : IExportNode, IPublishNode, IDisposable
{
    private const string XrfChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private const string QvfContentType = "application/vnd.qlik.sense.app";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly QlikSettings _settings;
    private readonly ResiliencePipeline _readPipeline;
    private readonly ILogger _log;
    private readonly string _userHeader;

    public string Host { get; }

    public QrsClient(string host, QlikSettings settings, CertificateProvider certificates, QlikIdentity identity)
    {
        Host = host;
        _settings = settings;
        _userHeader = identity.ToHeaderValue();
        _log = Log.ForContext<QrsClient>().ForContext("Node", host);

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions =
            {
                ClientCertificates = new System.Security.Cryptography.X509Certificates.X509CertificateCollection
                {
                    certificates.ClientCertificate
                },
                RemoteCertificateValidationCallback = certificates.ValidateServerCertificate
            }
        };

        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://{host}:{settings.QrsPort}"),
            Timeout = Timeout.InfiniteTimeSpan // zaman aşımı istek bazında CancellationToken ile
        };

        _readPipeline = ReadRetryPolicy.Create(settings.ReadRetryCount, settings.ReadRetryBaseDelaySeconds, _log);
    }

    // ================================================================ okuma (retry'lı)

    /// <summary>GET /qrs/about — bağlantı + sertifika + servis kullanıcısı kontrolü.</summary>
    public async Task<string> GetAboutAsync(CancellationToken ct)
    {
        var node = await GetNodeAsync("/qrs/about", null, allowNotFound: false, ct);
        return node?["buildVersion"]?.GetValue<string>() ?? "?";
    }

    public async Task<IReadOnlyList<QrsServerNode>> GetServerNodesAsync(CancellationToken ct) =>
        await GetJsonAsync<List<QrsServerNode>>("/qrs/servernodeconfiguration/full", null, ct) ?? [];

    /// <summary>GET /qrs/app/{id}. 404 ise null.</summary>
    public async Task<QrsApp?> GetAppAsync(Guid appId, CancellationToken ct)
    {
        var node = await GetNodeAsync($"/qrs/app/{appId:D}", null, allowNotFound: true, ct);
        return node?.Deserialize<QrsApp>(JsonOptions);
    }

    public async Task<IReadOnlyList<QrsApp>> GetAppsByOwnerAsync(QlikIdentity owner, CancellationToken ct)
    {
        // QlikIdentity.TryParse tek tırnak içeren değerleri reddeder; filtreye güvenle girer.
        // Dizinsiz kimlikte yalnızca kullanıcı adıyla aranır; dizin süzmesi çağıran tarafta (izinli dizinler) yapılır.
        var filter = owner.HasDirectory
            ? $"owner.userDirectory eq '{owner.UserDirectory}' and owner.userId eq '{owner.UserId}'"
            : $"owner.userId eq '{owner.UserId}'";
        return await GetJsonAsync<List<QrsApp>>("/qrs/app/full", $"filter={Uri.EscapeDataString(filter)}", ct) ?? [];
    }

    /// <summary>ping: kullanıcı adının Qlik'te hangi dizinlerde olduğunu bulur.</summary>
    public async Task<IReadOnlyList<QrsUser>> GetUsersByUserIdAsync(string userId, CancellationToken ct)
    {
        var filter = $"userId eq '{userId.Replace("'", "''")}'";
        return await GetJsonAsync<List<QrsUser>>("/qrs/user", $"filter={Uri.EscapeDataString(filter)}", ct) ?? [];
    }

    public async Task<IReadOnlyList<QrsStream>> GetStreamsAsync(CancellationToken ct) =>
        await GetJsonAsync<List<QrsStream>>("/qrs/stream", null, ct) ?? [];

    public async Task<IReadOnlyList<QrsApp>> GetAppsInStreamAsync(Guid streamId, CancellationToken ct)
    {
        var filter = $"stream.id eq {streamId:D}";
        return await GetJsonAsync<List<QrsApp>>("/qrs/app/full", $"filter={Uri.EscapeDataString(filter)}", ct) ?? [];
    }

    // ================================================================ export (Work node)

    /// <summary>
    /// POST /qrs/app/{id}/export/{token}?skipData=... ile export bileti alır ve .qvf'i aynı node'dan indirir.
    /// Export başlatma tek sefer; indirme okuma olduğu için retry'lı. Sunucudaki geçici dosya en sonda silinir.
    /// </summary>
    public async Task<long> ExportAppAsync(Guid appId, string targetFile, bool skipData, CancellationToken ct)
    {
        var token = Guid.NewGuid();
        QrsExportTicket ticket;

        using (var request = CreateRequest(HttpMethod.Post, $"/qrs/app/{appId:D}/export/{token:D}", $"skipData={(skipData ? "true" : "false")}"))
        {
            request.Content = new StringContent("", Encoding.UTF8, "application/json");
            using var response = await SendOnceAsync(request, _settings.ExportTimeoutSeconds, ct);
            await EnsureSuccessAsync(response, $"POST export {appId}", ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            ticket = JsonSerializer.Deserialize<QrsExportTicket>(body, JsonOptions)
                     ?? throw new InvalidOperationException("Export yanıtı boş.");
        }

        if (string.IsNullOrWhiteSpace(ticket.DownloadPath))
            throw new InvalidOperationException("Export yanıtında downloadPath yok.");

        // downloadPath örn: /tempcontent/{guid}/App.qvf?serverNodeId={guid}
        var (path, query) = SplitPathAndQuery(ticket.DownloadPath);
        var tempFile = targetFile + ".partial";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetFile))!);

        try
        {
            await _readPipeline.ExecuteAsync(async t =>
            {
                using var request = CreateRequest(HttpMethod.Get, path, query);
                request.Headers.Accept.Clear();
                request.Headers.Accept.ParseAdd("*/*");
                using var response = await SendOnceAsync(request, _settings.ExportTimeoutSeconds, t);
                await EnsureSuccessAsync(response, $"GET {path}", t);
                await using var source = await response.Content.ReadAsStreamAsync(t);
                await using var target = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                await source.CopyToAsync(target, t);
            }, ct);

            var length = new FileInfo(tempFile).Length;
            if (length == 0) throw new InvalidOperationException("İndirilen .qvf dosyası boş.");
            File.Move(tempFile, targetFile, overwrite: true);
            return length;
        }
        finally
        {
            if (File.Exists(tempFile)) TryDelete(tempFile);
            await TryDeleteExportTicketAsync(appId, token);
        }
    }

    private async Task TryDeleteExportTicketAsync(Guid appId, Guid token)
    {
        try
        {
            using var request = CreateRequest(HttpMethod.Delete, $"/qrs/app/{appId:D}/export/{token:D}", null);
            using var response = await SendOnceAsync(request, 60, CancellationToken.None);
            if (!response.IsSuccessStatusCode)
                _log.Debug("Export bileti silinemedi ({Status}) app {AppId}", (int)response.StatusCode, appId);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Export bileti temizlenemedi, app {AppId}", appId);
        }
    }

    // ================================================================ publish (Stream node) — retry YOK

    /// <summary>POST /qrs/app/upload?name=..&amp;keepData=false — .qvf'i yeni app olarak import eder.</summary>
    public async Task<QrsApp> UploadAppAsync(string qvfFile, string name, CancellationToken ct)
    {
        await using var file = new FileStream(qvfFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        using var request = CreateRequest(HttpMethod.Post, "/qrs/app/upload",
            $"name={Uri.EscapeDataString(name)}&keepData=false");
        var content = new StreamContent(file, 1 << 16);
        content.Headers.ContentType = new MediaTypeHeaderValue(QvfContentType);
        request.Content = content;

        using var response = await SendOnceAsync(request, _settings.UploadTimeoutSeconds, ct);
        await EnsureSuccessAsync(response, $"POST upload '{name}'", ct);
        var app = JsonSerializer.Deserialize<QrsApp>(await response.Content.ReadAsStringAsync(ct), JsonOptions)
                  ?? throw new InvalidOperationException("Upload yanıtı boş.");
        _log.Information("App import edildi: {Name} → {AppId} ({Node})", name, app.Id, Host);
        return app;
    }

    /// <summary>GET /qrs/app/{id} → owner değiştirilir → PUT (modifiedDate aynen gönderilir, çakışmada 409).</summary>
    public async Task ChangeAppOwnerAsync(Guid appId, Guid ownerUserId, CancellationToken ct)
    {
        var node = await GetNodeAsync($"/qrs/app/{appId:D}", null, allowNotFound: false, ct) as JsonObject
                   ?? throw new InvalidOperationException($"App {appId} okunamadı.");
        node["owner"] = new JsonObject { ["id"] = ownerUserId.ToString("D") };

        using var put = CreateRequest(HttpMethod.Put, $"/qrs/app/{appId:D}", null);
        put.Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await SendOnceAsync(put, _settings.RequestTimeoutSeconds, ct);
        await EnsureSuccessAsync(response, $"PUT app {appId} (owner)", ct);
        _log.Information("App sahibi değiştirildi: {AppId} → user {UserId}", appId, ownerUserId);
    }

    /// <summary>PUT /qrs/app/{id}/publish?stream={sid}&amp;name={ad}</summary>
    public async Task<QrsApp> PublishAppAsync(Guid appId, Guid streamId, string name, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Put, $"/qrs/app/{appId:D}/publish",
            $"stream={streamId:D}&name={Uri.EscapeDataString(name)}");
        request.Content = new StringContent("", Encoding.UTF8, "application/json");
        using var response = await SendOnceAsync(request, _settings.RequestTimeoutSeconds, ct);
        await EnsureSuccessAsync(response, $"PUT publish {appId}", ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        _log.Information("App publish edildi: {AppId} → stream {StreamId} '{Name}' ({Node})", appId, streamId, name, Host);
        return (string.IsNullOrWhiteSpace(body) ? null : JsonSerializer.Deserialize<QrsApp>(body, JsonOptions))
               ?? new QrsApp { Id = appId, Name = name, Published = true };
    }

    /// <summary>PUT /qrs/app/{source}/replace?app={target}</summary>
    public async Task ReplaceAppAsync(Guid sourceAppId, Guid targetAppId, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Put, $"/qrs/app/{sourceAppId:D}/replace", $"app={targetAppId:D}");
        request.Content = new StringContent("", Encoding.UTF8, "application/json");
        using var response = await SendOnceAsync(request, _settings.UploadTimeoutSeconds, ct);
        await EnsureSuccessAsync(response, $"PUT replace {sourceAppId} → {targetAppId}", ct);
        _log.Information("App içeriği değiştirildi (replace): {Source} → {Target} ({Node})", sourceAppId, targetAppId, Host);
    }

    public async Task DeleteAppAsync(Guid appId, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"/qrs/app/{appId:D}", null);
        using var response = await SendOnceAsync(request, _settings.RequestTimeoutSeconds, ct);
        await EnsureSuccessAsync(response, $"DELETE app {appId}", ct);
        _log.Information("App silindi: {AppId} ({Node})", appId, Host);
    }

    // ================================================================ yardımcılar

    private async Task<T?> GetJsonAsync<T>(string path, string? query, CancellationToken ct) where T : class
    {
        return await _readPipeline.ExecuteAsync(async token =>
        {
            using var request = CreateRequest(HttpMethod.Get, path, query);
            using var response = await SendOnceAsync(request, _settings.RequestTimeoutSeconds, token);
            await EnsureSuccessAsync(response, $"GET {path}", token);
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, token);
        }, ct);
    }

    private async Task<JsonNode?> GetNodeAsync(string path, string? query, bool allowNotFound, CancellationToken ct)
    {
        return await _readPipeline.ExecuteAsync(async token =>
        {
            using var request = CreateRequest(HttpMethod.Get, path, query);
            using var response = await SendOnceAsync(request, _settings.RequestTimeoutSeconds, token);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            await EnsureSuccessAsync(response, $"GET {path}", token);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(token));
        }, ct);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, string? query)
    {
        var xrfKey = NewXrfKey();
        var q = string.IsNullOrEmpty(query) ? $"xrfkey={xrfKey}" : $"{query}&xrfkey={xrfKey}";
        var request = new HttpRequestMessage(method, $"{path}?{q}");
        request.Headers.Add("X-Qlik-Xrfkey", xrfKey);
        request.Headers.Add("X-Qlik-User", _userHeader);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, int timeoutSeconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            _log.Debug("QRS {Method} {Host}{Path}", request.Method, Host, request.RequestUri?.ToString().Split('?')[0]);
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"QRS isteği {timeoutSeconds} sn içinde yanıt vermedi: {request.Method} {Host}{request.RequestUri?.ToString().Split('?')[0]}");
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string body;
        try { body = await response.Content.ReadAsStringAsync(ct); }
        catch { body = ""; }
        if (body.Length > 500) body = body[..500];
        throw new QrsException(response.StatusCode, $"{operation} başarısız: HTTP {(int)response.StatusCode} {response.ReasonPhrase} {body}".Trim());
    }

    internal static (string Path, string? Query) SplitPathAndQuery(string pathAndQuery)
    {
        var idx = pathAndQuery.IndexOf('?');
        return idx < 0 ? (pathAndQuery, null) : (pathAndQuery[..idx], pathAndQuery[(idx + 1)..]);
    }

    private static string NewXrfKey() => RandomNumberGenerator.GetString(XrfChars, 16);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* yoksay */ }
    }

    public void Dispose() => _http.Dispose();
}
