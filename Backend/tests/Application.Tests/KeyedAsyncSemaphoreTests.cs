using Application.Concurrency;
using FluentAssertions;

namespace Application.Tests;

public sealed class KeyedAsyncSemaphoreTests
{
    [Fact]
    public async Task Limits_each_key_independently_and_releases_slots()
    {
        var semaphore = new KeyedAsyncSemaphore();
        var timeout = TimeSpan.FromMilliseconds(20);

        var first = await semaphore.TryAcquireAsync("user-a", 1, timeout);
        var otherUser = await semaphore.TryAcquireAsync("user-b", 1, timeout);

        first.Should().NotBeNull();
        otherUser.Should().NotBeNull();
        (await semaphore.TryAcquireAsync("user-a", 1, timeout)).Should().BeNull();

        first!.Dispose();
        var reacquired = await semaphore.TryAcquireAsync("user-a", 1, timeout);
        reacquired.Should().NotBeNull();

        reacquired!.Dispose();
        otherUser!.Dispose();
    }

    [Fact]
    public async Task Supports_the_configured_number_of_slots()
    {
        var semaphore = new KeyedAsyncSemaphore();
        var timeout = TimeSpan.FromSeconds(1);

        var first = await semaphore.TryAcquireAsync("user", 2, timeout);
        var second = await semaphore.TryAcquireAsync("user", 2, timeout);
        var third = await semaphore.TryAcquireAsync("user", 2, TimeSpan.FromMilliseconds(20));

        first.Should().NotBeNull();
        second.Should().NotBeNull();
        third.Should().BeNull();

        first!.Dispose();
        second!.Dispose();
    }

    [Fact]
    public async Task Lease_disposal_is_idempotent()
    {
        var semaphore = new KeyedAsyncSemaphore();
        var lease = await semaphore.TryAcquireAsync("user", 1, TimeSpan.FromSeconds(1));

        lease.Should().NotBeNull();
        lease!.Dispose();
        lease.Dispose();

        var next = await semaphore.TryAcquireAsync("user", 1, TimeSpan.FromMilliseconds(20));
        next.Should().NotBeNull();
        next!.Dispose();
    }
}
