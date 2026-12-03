using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Polly;
using QlikDescriptionUpdater.Configuration;
using QlikDescriptionUpdater.Models;
using QlikDescriptionUpdater.Processing;
using Serilog;

namespace QlikDescriptionUpdater.Qlik;

public sealed class QrsException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public QrsException(HttpStatusCode statusCode, string message) : base(message) => StatusCode = statusCode;
}

/// <summary>Ön kontrol ile güncelleme arasında açıklama başkası tarafından değiştirildi.</summary>
public sealed class DescriptionChangedException(string current) : Exception("Ön kontrolden sonra description Qlik'te değişti.")
{
    public string CurrentDescription { get; } = current;
}

/// <summary>
/// QRS API istemcisi (port 4242). Her çağrıda X-Qlik-Xrfkey header'ı + xrfkey query parametresi kullanılır.
/// GET çağrıları retry hattından geçer; PUT tek seferdir.
/// </summary>
public sealed class QrsClient : IDisposable
{
    private const string XrfChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly QlikSettings _settings;
    private readonly ResiliencePipeline _readPipeline;
    private readonly ILogger _log = Log.ForContext<QrsClient>();
    private readonly string _userHeader;

    public QrsClient(QlikSettings settings, CertificateProvider certificates)
    {
        _settings = settings;
        _userHeader = new QlikIdentity(settings.UserDirectory, settings.UserId).ToHeaderValue();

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
            BaseAddress = new Uri($"https://{settings.Host}:{settings.QrsPort}"),
            Timeout = Timeout.InfiniteTimeSpan // zaman aşımı istek bazında CancellationToken ile yönetilir
        };

        _readPipeline = ReadRetryPolicy.Create(settings.ReadRetryCount, settings.ReadRetryBaseDelaySeconds, _log);
    }

    // ---------------------------------------------------------------- okuma (retry'lı)

    /// <summary>GET /qrs/about — bağlantı + sertifika kontrolü.</summary>
    public async Task<string> GetAboutAsync(CancellationToken ct)
    {
        var node = await GetNodeAsync("/qrs/about", allowNotFound: false, ct);
        return node?["buildVersion"]?.GetValue<string>() ?? "?";
    }

    /// <summary>GET /qrs/app/{id}. 404 ise null.</summary>
    public async Task<QrsApp?> GetAppAsync(Guid appId, CancellationToken ct)
    {
        var node = await GetNodeAsync($"/qrs/app/{appId}", allowNotFound: true, ct);
        return node?.Deserialize<QrsApp>(JsonOptions);
    }

    // ---------------------------------------------------------------- yazma (retry YOK)

    /// <summary>
    /// App açıklamasını günceller: GET /qrs/app/{id} → description alanı değiştirilir → PUT /qrs/app/{id}.
    /// Nesnenin geri kalanı (modifiedDate dahil) olduğu gibi geri gönderilir; arada başka biri app'i değiştirdiyse
    /// QRS 409 Conflict döner. Ayrıca açıklama ön kontroldeki <paramref name="expectedCurrent"/> ile aynı değilse
    /// <see cref="DescriptionChangedException"/> fırlatılır ve hiçbir şey yazılmaz.
    /// </summary>
    public async Task UpdateAppDescriptionAsync(Guid appId, string newDescription, string? expectedCurrent, CancellationToken ct)
    {
        var node = await GetNodeAsync($"/qrs/app/{appId}", allowNotFound: false, ct)
                   ?? throw new InvalidOperationException($"App {appId} okunamadı.");

        var current = node["description"]?.GetValue<string>() ?? "";
        if (!DescriptionText.AreEqual(current, expectedCurrent))
            throw new DescriptionChangedException(current);

        ApplyDescription((JsonObject)node, newDescription);

        using var put = CreateRequest(HttpMethod.Put, $"/qrs/app/{appId}", null);
        put.Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await SendOnceAsync(put, _settings.RequestTimeoutSeconds, ct);
        await EnsureSuccessAsync(response, $"PUT app {appId} (description)", ct);
        _log.Information("Description güncellendi: app {AppId}", appId);
    }

    /// <summary>QRS app JSON'ında yalnızca description alanını değiştirir (saf, test edilebilir).</summary>
    internal static void ApplyDescription(JsonObject app, string newDescription) =>
        app["description"] = newDescription;

    // ---------------------------------------------------------------- yardımcılar

    private async Task<JsonNode?> GetNodeAsync(string path, bool allowNotFound, CancellationToken ct)
    {
        return await _readPipeline.ExecuteAsync(async token =>
        {
            using var request = CreateRequest(HttpMethod.Get, path, null);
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
            _log.Debug("QRS {Method} {Uri}", request.Method, request.RequestUri);
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"QRS isteği {timeoutSeconds} sn içinde yanıt vermedi: {request.Method} {request.RequestUri?.AbsolutePath}");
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

    private static string NewXrfKey() => RandomNumberGenerator.GetString(XrfChars, 16);

    public void Dispose() => _http.Dispose();
}
