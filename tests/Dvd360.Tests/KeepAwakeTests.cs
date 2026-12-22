using Dvd360.Core;

namespace Dvd360.Tests;

public sealed class KeepAwakeTests
{
    [Fact]
    public async Task Windows_accepts_the_request_and_it_survives_an_await()
    {
        var a = new KeepAwake("test");
        using var b = new KeepAwake("test 2");
        Assert.True(a.IsActive);
        await Task.Delay(10).ConfigureAwait(false);
        a.Dispose();
        a.Dispose(); // twice is harmless
        Assert.False(a.IsActive);
        Assert.True(b.IsActive); // another job still holds its own
    }
}
