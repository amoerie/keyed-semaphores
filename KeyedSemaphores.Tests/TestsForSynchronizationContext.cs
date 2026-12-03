using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace KeyedSemaphores.Tests;

/// <summary>
///     A library must not resume on the caller's <see cref="SynchronizationContext"/> (UI thread, classic ASP.NET request, ...):
///     it is unnecessary overhead, and it deadlocks callers that block on the result
/// </summary>
public class TestsForSynchronizationContext
{
    private sealed class CountingSynchronizationContext : SynchronizationContext
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            base.Post(d, state);
        }
    }

    private static async Task AssertDoesNotResumeOnCallerContext(
        IDisposable holder,
        Func<Task> acquireAndRelease
    )
    {
        var context = new CountingSynchronizationContext();
        var previous = SynchronizationContext.Current;
        Task waiter;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            // Starts waiting on the held key, so the library has to await asynchronously
            waiter = acquireAndRelease();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.False(waiter.IsCompleted);
        holder.Dispose();
        await waiter;

        Assert.Equal(0, context.Posts);
    }

    [Fact]
    public async Task KeyedSemaphoresDictionary_LockAsync_ShouldNotResumeOnCallerContext()
    {
        var dictionary = new KeyedSemaphoresDictionary<string>();
        var holder = await dictionary.LockAsync("test", TestContext.Current.CancellationToken);

        await AssertDoesNotResumeOnCallerContext(
            holder,
            async () =>
            {
                var releaser = await dictionary
                    .LockAsync("test", TestContext.Current.CancellationToken)
                    .ConfigureAwait(false);
                releaser.Dispose();
            }
        );
    }

    [Fact]
    public async Task KeyedSemaphoresCollection_LockAsync_ShouldNotResumeOnCallerContext()
    {
        var collection = new KeyedSemaphoresCollection<string>();
        var holder = await collection.LockAsync("test", TestContext.Current.CancellationToken);

        await AssertDoesNotResumeOnCallerContext(
            holder,
            async () =>
            {
                var releaser = await collection
                    .LockAsync("test", TestContext.Current.CancellationToken)
                    .ConfigureAwait(false);
                releaser.Dispose();
            }
        );
    }

    [Fact]
    public async Task KeyedSemaphore_TryLockAsync_ShouldNotResumeOnCallerContext()
    {
        var key = $"{nameof(TestsForSynchronizationContext)}-{Guid.NewGuid()}";
        var holder = await KeyedSemaphore.LockAsync(key, TestContext.Current.CancellationToken);

        await AssertDoesNotResumeOnCallerContext(
            holder,
            async () =>
            {
                var releaser = await KeyedSemaphore
                    .TryLockAsync(
                        key,
                        TimeSpan.FromMinutes(1),
                        TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(false);
                Assert.NotNull(releaser);
                releaser.Dispose();
            }
        );
    }
}
