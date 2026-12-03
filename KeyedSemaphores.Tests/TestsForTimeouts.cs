using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace KeyedSemaphores.Tests;

public class TestsForTimeouts
{
    public static TheoryData<string, int> Implementations =>
        new TheoryData<string, int>
        {
            { nameof(KeyedSemaphoresDictionary<string>), 0 },
            { nameof(KeyedSemaphoresDictionary<string>), 10 },
            { nameof(KeyedSemaphoresCollection<string>), 0 },
            { nameof(KeyedSemaphoresCollection<string>), 10 },
        };

    private static IKeyedSemaphoresCollection<string> Create(
        string implementation,
        int synchronousWaitMs
    )
    {
        var synchronousWaitDuration = TimeSpan.FromMilliseconds(synchronousWaitMs);
        return implementation == nameof(KeyedSemaphoresDictionary<string>)
            ? new KeyedSemaphoresDictionary<string>(
                Environment.ProcessorCount,
                31,
                EqualityComparer<string>.Default,
                synchronousWaitDuration
            )
            : new KeyedSemaphoresCollection<string>(
                Constants.DefaultNumberOfSemaphores,
                synchronousWaitDuration
            );
    }

    private static readonly string[] AsyncOverloads =
    {
        "TryLockAsync with synchronous callback",
        "TryLockAsync with asynchronous callback",
        "TryLockAsync returning IDisposable",
    };

    private static async Task<bool> TryLockAsync(
        IKeyedSemaphoresCollection<string> semaphores,
        string overload,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        switch (overload)
        {
            case "TryLockAsync with synchronous callback":
                return await semaphores.TryLockAsync("test", timeout, () => { }, cancellationToken);
            case "TryLockAsync with asynchronous callback":
                return await semaphores.TryLockAsync(
                    "test",
                    timeout,
                    () => Task.CompletedTask,
                    cancellationToken
                );
            case "TryLockAsync returning IDisposable":
                var releaser = await semaphores.TryLockAsync("test", timeout, cancellationToken);
                releaser?.Dispose();
                return releaser != null;
            default:
                throw new ArgumentOutOfRangeException(nameof(overload), overload, null);
        }
    }

    public static TheoryData<string, int, string> ImplementationsAndAsyncOverloads()
    {
        var data = new TheoryData<string, int, string>();
        foreach (var implementation in Implementations)
        {
            foreach (var overload in AsyncOverloads)
            {
                data.Add(implementation.Data.Item1, implementation.Data.Item2, overload);
            }
        }
        return data;
    }

    /// <summary>
    ///     A deadline for waits that are expected to succeed, so a regression that waits forever fails the test instead of hanging the run
    /// </summary>
    private static CancellationTokenSource Watchdog()
    {
        var watchdog = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        watchdog.CancelAfter(TimeSpan.FromSeconds(10));
        return watchdog;
    }

    [Theory]
    [MemberData(nameof(ImplementationsAndAsyncOverloads))]
    public async Task TryLockAsync_WithInfiniteTimeout_ShouldWaitAsynchronouslyUntilReleased(
        string implementation,
        int synchronousWaitMs,
        string overload
    )
    {
        // Arrange
        var semaphores = Create(implementation, synchronousWaitMs);
        using var watchdog = Watchdog();
        var holder = await semaphores.LockAsync("test", TestContext.Current.CancellationToken);

        // Act
        var stopwatch = Stopwatch.StartNew();
        var waiter = TryLockAsync(semaphores, overload, Timeout.InfiniteTimeSpan, watchdog.Token);
        stopwatch.Stop();

        // Assert: the caller must not be blocked, and the waiter must still be waiting
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(1),
            $"{overload} blocked the calling thread for {stopwatch.Elapsed}"
        );
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(waiter.IsCompleted, $"{overload} gave up waiting");

        holder.Dispose();
        Assert.True(await waiter, $"{overload} did not acquire the lock after release");
        Assert.False(semaphores.IsInUse("test"));
    }

    [Theory]
    [MemberData(nameof(Implementations))]
    public async Task TryLock_WithInfiniteTimeout_ShouldWaitUntilReleased(
        string implementation,
        int synchronousWaitMs
    )
    {
        // Arrange
        var semaphores = Create(implementation, synchronousWaitMs);
        using var watchdog = Watchdog();
        var holder = semaphores.Lock("test", TestContext.Current.CancellationToken);

        // Act
        var waiter = Task.Run(
            () => semaphores.TryLock("test", Timeout.InfiniteTimeSpan, () => { }, watchdog.Token),
            TestContext.Current.CancellationToken
        );
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(waiter.IsCompleted);
        holder.Dispose();

        // Assert
        Assert.True(await waiter);
        Assert.False(semaphores.IsInUse("test"));
    }

    [Theory]
    [MemberData(nameof(Implementations))]
    public async Task TryLock_WithNegativeTimeout_ShouldThrowWithoutWaiting(
        string implementation,
        int synchronousWaitMs
    )
    {
        // Arrange
        var semaphores = Create(implementation, synchronousWaitMs);
        var timeout = TimeSpan.FromMilliseconds(-2);
        using var _ = semaphores.Lock("test", TestContext.Current.CancellationToken);

        // Act + Assert
        foreach (var overload in AsyncOverloads)
        {
            var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                TryLockAsync(semaphores, overload, timeout, TestContext.Current.CancellationToken)
            );
            Assert.Equal("timeout", exception.ParamName);
        }

        var syncException = Assert.Throws<ArgumentOutOfRangeException>(() =>
            semaphores.TryLock("test", timeout, () => { }, TestContext.Current.CancellationToken)
        );
        Assert.Equal("timeout", syncException.ParamName);

        if (semaphores is KeyedSemaphoresDictionary<string> dictionary)
        {
            // Only the holder's reference remains
            Assert.Equal(1, dictionary.Count);
        }
    }

    [Fact]
    public void KeyedSemaphoresDictionary_WithNegativeSynchronousWaitDuration_ShouldThrow()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new KeyedSemaphoresDictionary<string>(
                Environment.ProcessorCount,
                31,
                EqualityComparer<string>.Default,
                TimeSpan.FromMilliseconds(-1)
            )
        );
        Assert.Equal("synchronousWaitDuration", exception.ParamName);
    }

    [Fact]
    public void KeyedSemaphoresCollection_WithNegativeSynchronousWaitDuration_ShouldThrow()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new KeyedSemaphoresCollection<string>(
                Constants.DefaultNumberOfSemaphores,
                TimeSpan.FromMilliseconds(-1)
            )
        );
        Assert.Equal("synchronousWaitDuration", exception.ParamName);
    }
}
