using System.Net.Sockets;
using Serilog;

namespace QlikSheetCleaner.Qlik;

/// <summary>Bir host:port'a TCP bağlantısı kurulabiliyor mu? (veri göndermez, yalnızca erişim kontrolü)</summary>
public static class PortProbe
{
    public static async Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await client.ConnectAsync(host, port, cts.Token);
            Log.Debug("Port erişilebilir: {Host}:{Port}", host, port);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.Warning("Port {Host}:{Port} {Timeout} sn içinde yanıt vermedi", host, port, timeout.TotalSeconds);
            return false;
        }
        catch (SocketException ex)
        {
            Log.Warning("Port {Host}:{Port} erişilemiyor: {Error}", host, port, ex.Message);
            return false;
        }
    }
}
