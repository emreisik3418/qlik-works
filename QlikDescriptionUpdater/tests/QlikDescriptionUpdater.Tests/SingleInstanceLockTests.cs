using QlikDescriptionUpdater.Processing;

namespace QlikDescriptionUpdater.Tests;

public class SingleInstanceLockTests
{
    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"qdu-lock-{Guid.NewGuid():N}", "app.lock");

    [Fact]
    public void Second_acquire_fails_until_first_is_released()
    {
        var path = NewPath();
        var first = SingleInstanceLock.TryAcquire(path);
        Assert.NotNull(first);
        Assert.True(SingleInstanceLock.TryAcquire(path) is null);

        first!.Dispose();
        using var again = SingleInstanceLock.TryAcquire(path);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task Can_be_released_from_another_thread_after_await()
    {
        var path = NewPath();
        var l = SingleInstanceLock.TryAcquire(path);
        var acquiredOn = Environment.CurrentManagedThreadId;

        await Task.Run(() => { });             // devam başka thread'de olabilir
        await Task.Run(() => l!.Dispose());    // kesin olarak başka bir thread'de bırak

        Assert.False(File.Exists(path));
        using var again = SingleInstanceLock.TryAcquire(path);
        Assert.NotNull(again);
        Assert.True(acquiredOn > 0);
    }
}
