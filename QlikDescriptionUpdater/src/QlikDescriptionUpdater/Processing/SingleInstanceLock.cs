namespace QlikDescriptionUpdater.Processing;

/// <summary>
/// Zamanlanmış çalıştırmaların üst üste binmesini önleyen kilit dosyası.
/// Mutex yerine dosya kullanılır: Mutex onu alan thread'e bağlıdır, async kodda başka thread'den bırakılamaz.
/// Dosya özel (FileShare.None) açılır; süreç çökse bile işletim sistemi tutamacı kapatır, kilit kendiliğinden kalkar.
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    private readonly FileStream _stream;

    private SingleInstanceLock(FileStream stream) => _stream = stream;

    /// <summary>Kilidi almayı dener; başka bir çalışma tutuyorsa null döner.</summary>
    public static SingleInstanceLock? TryAcquire(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            var info = System.Text.Encoding.UTF8.GetBytes($"pid={Environment.ProcessId} start={DateTimeOffset.Now:O}");
            stream.Write(info);
            stream.Flush();
            return new SingleInstanceLock(stream);
        }
        catch (IOException)
        {
            return null; // dosya başka bir süreçte açık
        }
    }

    public void Dispose() => _stream.Dispose();
}
