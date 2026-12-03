using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace KeyedSemaphores.Tests;

public class TestsForKeyedSemaphoresDictionary
{
    // Non-zero so that the tests below exercise both the synchronous and asynchronous wait paths
    private static readonly TimeSpan SynchronousWaitDuration = TimeSpan.FromMilliseconds(10);

    [Fact]
    public void DefaultSynchronousWaitDuration_ShouldBeZero()
    {
        Assert.Equal(TimeSpan.Zero, Constants.DefaultSynchronousWaitDuration);
    }

    [Fact]
    public async Task LockAsync_WhenContended_ShouldNotBlockTheCallingThreadByDefault()
    {
        // Arrange
        var keyedSemaphores = new KeyedSemaphoresDictionary<string>();
        const int numberOfWaiters = 50;
        var holder = await keyedSemaphores.LockAsync("test", TestContext.Current.CancellationToken);

        // Act
        var stopwatch = Stopwatch.StartNew();
        var waiters = new List<Task<IDisposable>>();
        for (var i = 0; i < numberOfWaiters; i++)
        {
            waiters.Add(
                keyedSemaphores.LockAsync("test", TestContext.Current.CancellationToken).AsTask()
            );
        }
        stopwatch.Stop();

        // Assert
        // A synchronous wait of N ms would block this thread for at least numberOfWaiters * N ms
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromMilliseconds(250),
            $"Queueing {numberOfWaiters} contended waiters took {stopwatch.Elapsed}, the calling thread was blocked"
        );
        Assert.All(waiters, w => Assert.False(w.IsCompleted));

        holder.Dispose();
        foreach (var waiter in waiters)
        {
            (await waiter).Dispose();
        }
        Assert.False(keyedSemaphores.IsInUse("test"));
    }

    [Fact]
    public async Task ThreeDifferentLocksShouldWork()
    {
        // Arrange
        var keyedSemaphores = new KeyedSemaphoresDictionary<int>();

        // Act
        using var _1 = await keyedSemaphores.LockAsync(1, TestContext.Current.CancellationToken);
        using var _2 = await keyedSemaphores.LockAsync(2, TestContext.Current.CancellationToken);
        using var _3 = await keyedSemaphores.LockAsync(3, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(_1);
        Assert.NotNull(_2);
        Assert.NotNull(_3);
    }

    [Fact]
    public async Task ThreeIdenticalLocksShouldWork()
    {
        // Arrange
        var keyedSemaphores = new KeyedSemaphoresDictionary<int>();

        // Act
        var t1 = Task.Run(
            async () =>
            {
                using var _ = await keyedSemaphores.LockAsync(
                    1,
                    TestContext.Current.CancellationToken
                );
            },
            TestContext.Current.CancellationToken
        );
        var t2 = Task.Run(
            async () =>
            {
                using var _ = await keyedSemaphores.LockAsync(
                    1,
                    TestContext.Current.CancellationToken
                );
            },
            TestContext.Current.CancellationToken
        );
        var t3 = Task.Run(
            async () =>
            {
                using var _ = await keyedSemaphores.LockAsync(
                    1,
                    TestContext.Current.CancellationToken
                );
            },
            TestContext.Current.CancellationToken
        );
        await t1;
        await t2;
        await t3;

        // Assert
        Assert.NotNull(t1);
        Assert.NotNull(t2);
        Assert.NotNull(t3);
    }

    [Fact]
    public async Task ShouldRunThreadsWithDistinctKeysInParallel()
    {
        // Arrange
        var currentParallelism = 0;
        var maxParallelism = 0;
        var parallelismLock = new object();
        var keyedSemaphores = new KeyedSemaphoresDictionary<int>();

        // 100 threads, 100 keys
        var threads = Enumerable
            .Range(0, 100)
            .Select(i =>
                Task.Run(
                    async () => await OccupyTheLockALittleBit(i),
                    TestContext.Current.CancellationToken
                )
            )
            .ToList();

        // Act
        await Task.WhenAll(threads);

        Assert.True((maxParallelism) > (10));
        foreach (var key in Enumerable.Range(0, 100))
        {
            Assert.False(keyedSemaphores.IsInUse(key));
        }

        async Task OccupyTheLockALittleBit(int key)
        {
            using (await keyedSemaphores.LockAsync(key, TestContext.Current.CancellationToken))
            {
                var incrementedCurrentParallelism = Interlocked.Increment(ref currentParallelism);

                lock (parallelismLock)
                {
                    maxParallelism = Math.Max(incrementedCurrentParallelism, maxParallelism);
                }

                const int delay = 250;

                await Task.Delay(TimeSpan.FromMilliseconds(delay));

                Interlocked.Decrement(ref currentParallelism);
            }
        }
    }

    [Fact]
    public async Task ShouldRunThreadsWithSameKeysLinearly()
    {
        // Arrange
        var runningTasksIndex = new ConcurrentDictionary<int, int>();
        var parallelismLock = new object();
        var currentParallelism = 0;
        var maxParallelism = 0;
        var keyedSemaphores = new KeyedSemaphoresDictionary<int>();

        // 100 threads, 10 keys
        var threads = Enumerable
            .Range(0, 100)
            .Select(i =>
                Task.Run(
                    async () => await OccupyTheLockALittleBit(i % 10),
                    TestContext.Current.CancellationToken
                )
            )
            .ToList();

        // Act + Assert
        await Task.WhenAll(threads);

        Assert.True(maxParallelism <= 10);

        foreach (var key in Enumerable.Range(0, 100))
        {
            Assert.False(keyedSemaphores.IsInUse(key % 10));
        }

        async Task OccupyTheLockALittleBit(int key)
        {
            using (await keyedSemaphores.LockAsync(key, TestContext.Current.CancellationToken))
            {
                var incrementedCurrentParallelism = Interlocked.Increment(ref currentParallelism);

                lock (parallelismLock)
                {
                    maxParallelism = Math.Max(incrementedCurrentParallelism, maxParallelism);
                }

                var currentTaskId = Task.CurrentId ?? -1;
                if (runningTasksIndex.TryGetValue(key, out var otherThread))
                    throw new Exception(
                        $"Thread #{currentTaskId} acquired a lock using key ${key} "
                            + $"but another thread #{otherThread} is also still running using this key!"
                    );

                runningTasksIndex[key] = currentTaskId;

                const int delay = 10;

                await Task.Delay(TimeSpan.FromMilliseconds(delay));

                if (!runningTasksIndex.TryRemove(key, out var value))
                {
                    var ex = new Exception(
                        $"Thread #{currentTaskId} has finished "
                            + "but when trying to cleanup the running threads index, the value is already gone"
                    );

                    throw ex;
                }

                if (value != currentTaskId)
                {
                    var ex = new Exception(
                        $"Thread #{currentTaskId} has finished and has removed itself from the running threads index,"
                            + $" but that index contained an incorrect value: #{value}!"
                    );

                    throw ex;
                }

                Interlocked.Decrement(ref currentParallelism);
            }
        }
    }

    [Fact]
    public async Task ShouldNeverCreateTwoSemaphoresForTheSameKey()
    {
        // Arrange
        var runningTasksIndex = new ConcurrentDictionary<int, int>();
        var parallelismLock = new object();
        var currentParallelism = 0;
        var maxParallelism = 0;
        var random = new Random();
        var keyedSemaphores = new KeyedSemaphoresDictionary<int>();

        // Many threads, 1 key
        var threads = Enumerable
            .Range(0, 100)
            .Select(_ =>
                Task.Run(
                    async () => await OccupyTheLockALittleBit(1),
                    TestContext.Current.CancellationToken
                )
            )
            .ToList();

        // Act + Assert
        await Task.WhenAll(threads);

        Assert.Equal(1, maxParallelism);
        Assert.False(keyedSemaphores.IsInUse(1));

        async Task OccupyTheLockALittleBit(int key)
        {
            var currentTaskId = Task.CurrentId ?? -1;
            var delay = random.Next(500);

            await Task.Delay(delay);

            using (await keyedSemaphores.LockAsync(key, TestContext.Current.CancellationToken))
            {
                var incrementedCurrentParallelism = Interlocked.Increment(ref currentParallelism);

                lock (parallelismLock)
                {
                    maxParallelism = Math.Max(incrementedCurrentParallelism, maxParallelism);
                }

                if (runningTasksIndex.TryGetValue(key, out var otherThread))
                    throw new Exception(
                        $"Task [{currentTaskId, 3}] has a lock for key ${key} "
                            + $"but another task [{otherThread, 3}] also has an active lock for this key!"
                    );

                runningTasksIndex[key] = currentTaskId;

                if (!runningTasksIndex.TryRemove(key, out var value))
                {
                    var ex = new Exception(
                        $"Task [{currentTaskId, 3}] has finished "
                            + "but when trying to cleanup the running tasks index, the value is already gone"
                    );

                    throw ex;
                }

                if (value != currentTaskId)
                {
                    var ex = new Exception(
                        $"Task [{currentTaskId, 3}] has finished and has removed itself from the running tasks index,"
                            + $" but that index contained a task ID of another task: [{value}]!"
                    );

                    throw ex;
                }

                Interlocked.Decrement(ref currentParallelism);
            }
        }
    }

    [Fact]
    public async Task ShouldRunThreadsWithDistinctStringKeysInParallel()
    {
        // Arrange
        var currentParallelism = 0;
        var maxParallelism = 0;
        var parallelismLock = new object();
        var keyedSemaphores = new KeyedSemaphoresDictionary<int>();

        // 100 threads, 100 keys
        var threads = Enumerable
            .Range(0, 100)
            .Select(i =>
                Task.Run(
                    async () => await OccupyTheLockALittleBit(i),
                    TestContext.Current.CancellationToken
                )
            )
            .ToList();

        // Act
        await Task.WhenAll(threads);

        Assert.True((maxParallelism) > (10));
        foreach (var key in Enumerable.Range(0, 100))
        {
            Assert.False(keyedSemaphores.IsInUse(key));
        }

        async Task OccupyTheLockALittleBit(int key)
        {
            using (await keyedSemaphores.LockAsync(key, TestContext.Current.CancellationToken))
            {
                var incrementedCurrentParallelism = Interlocked.Increment(ref currentParallelism);

                lock (parallelismLock)
                {
                    maxParallelism = Math.Max(incrementedCurrentParallelism, maxParallelism);
                }

                const int delay = 250;

                await Task.Delay(TimeSpan.FromMilliseconds(delay));

                Interlocked.Decrement(ref currentParallelism);
            }
        }
    }

    [Fact]
    public async Task IsInUseShouldReturnTrueWhenLockedAndFalseWhenNotLocked()
    {
        // Arrange
        var keyedSemaphores = new KeyedSemaphoresDictionary<int>();

        // 10 threads, 10 keys
        var threads = Enumerable
            .Range(0, 10)
            .Select(i =>
                Task.Run(
                    async () => await OccupyTheLockALittleBit(i),
                    TestContext.Current.CancellationToken
                )
            )
            .ToList();

        // Act
        await Task.WhenAll(threads);
        foreach (var key in Enumerable.Range(0, 10))
        {
            Assert.False(keyedSemaphores.IsInUse(key));
        }

        async Task OccupyTheLockALittleBit(int key)
        {
            Assert.False(keyedSemaphores.IsInUse(key));

            using (await keyedSemaphores.LockAsync(key, TestContext.Current.CancellationToken))
            {
                const int delay = 250;

                await Task.Delay(TimeSpan.FromMilliseconds(delay));

                Assert.True(keyedSemaphores.IsInUse(key));
            }

            Assert.False(keyedSemaphores.IsInUse(key));
        }
    }

    [Fact]
    public void Lock_WhenCancelled_ShouldReleaseKeyedSemaphoreAndThrowOperationCanceledException()
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>();
        var cancelledCancellationToken = new CancellationToken(true);

        // Act
        Action action = () =>
        {
            using var _ = dictionary.Lock("test", cancelledCancellationToken);
        };
        Assert.Throws<OperationCanceledException>(action);

        // Assert
        Assert.False(dictionary.IsInUse("test"));
    }

    [Fact]
    public void Lock_WhenNotCancelled_ShouldReturnDisposable()
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>();
        var cancellationToken = default(CancellationToken);

        // Act
        var releaser = dictionary.Lock("test", cancellationToken);

        // Assert
        Assert.True(dictionary.IsInUse("test"));
        releaser.Dispose();
        Assert.False(dictionary.IsInUse("test"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryLock_WhenCancelled_ShouldReleaseKeyedSemaphoreAndThrowOperationCanceledExceptionAndNotInvokeCallback(
        bool useShortTimeout
    )
    {
        // Arrange
        var isLockAcquired = false;
        var isCallbackInvoked = false;

        void Callback()
        {
            isCallbackInvoked = true;
        }

        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var cancelledCancellationToken = new CancellationToken(true);
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        // Act
        Action action = () =>
            isLockAcquired = dictionary.TryLock(
                "test",
                timeout,
                Callback,
                cancelledCancellationToken
            );
        Assert.Throws<OperationCanceledException>(action);

        // Assert
        Assert.False(dictionary.IsInUse("test"));
        Assert.False(isLockAcquired);
        Assert.False(isCallbackInvoked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryLock_WhenNotCancelled_ShouldInvokeCallbackAndReturnDisposable(
        bool useShortTimeout
    )
    {
        // Arrange
        bool isCallbackInvoked = false;

        void Callback()
        {
            isCallbackInvoked = true;
        }

        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var cancellationToken = default(CancellationToken);
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        // Act
        var isLockAcquired = dictionary.TryLock("test", timeout, Callback, cancellationToken);

        // Assert
        Assert.False(dictionary.IsInUse("test"));
        Assert.True(isLockAcquired);
        Assert.True(isCallbackInvoked);
    }

    [Fact]
    public async Task LockAsync_WhenCancelled_ShouldReleaseKeyedSemaphoreAndThrowOperationCanceledException()
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>();
        var cancelledCancellationToken = new CancellationToken(true);

        // Act
        Func<Task> action = async () =>
        {
            using var _ = await dictionary.LockAsync("test", cancelledCancellationToken);
        };
        await Assert.ThrowsAsync<OperationCanceledException>(action);

        // Assert
        Assert.False(dictionary.IsInUse("test"));
    }

    [Fact]
    public async Task LockAsync_WhenNotCancelled_ShouldReturnDisposable()
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>();
        var cancellationToken = default(CancellationToken);

        // Act
        var releaser = await dictionary.LockAsync("test", cancellationToken);

        // Assert
        Assert.True(dictionary.IsInUse("test"));
        releaser.Dispose();
        Assert.False(dictionary.IsInUse("test"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLockAsync_WithSynchronousCallback_WhenCancelled_ShouldReleaseKeyedSemaphoreAndThrowOperationCanceledExceptionAndNotInvokeCallback(
        bool useShortTimeout
    )
    {
        // Arrange
        bool isLockAcquired = false;
        bool isCallbackInvoked = false;

        void Callback()
        {
            isCallbackInvoked = true;
        }

        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var cancelledCancellationToken = new CancellationToken(true);
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        // Act
        Func<Task> action = async () =>
            isLockAcquired = await dictionary.TryLockAsync(
                "test",
                timeout,
                Callback,
                cancelledCancellationToken
            );
        await Assert.ThrowsAsync<OperationCanceledException>(action);

        // Assert
        Assert.False(dictionary.IsInUse("test"));
        Assert.False(isLockAcquired);
        Assert.False(isCallbackInvoked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLockAsync_WithSynchronousCallback_WhenNotCancelled_ShouldInvokeCallbackAndReturnTrue(
        bool useShortTimeout
    )
    {
        // Arrange
        var isCallbackInvoked = false;

        void Callback()
        {
            isCallbackInvoked = true;
        }

        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var cancellationToken = default(CancellationToken);
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        // Act
        var isLockAcquired = await dictionary.TryLockAsync(
            "test",
            timeout,
            Callback,
            cancellationToken
        );

        // Assert
        Assert.False(dictionary.IsInUse("test"));
        Assert.True(isLockAcquired);
        Assert.True(isCallbackInvoked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLockAsync_WithAsynchronousCallback_WhenCancelled_ShouldReleaseKeyedSemaphoreAndThrowOperationCanceledExceptionAndNotInvokeCallback(
        bool useShortTimeout
    )
    {
        // Arrange
        bool isLockAcquired = false;
        bool isCallbackInvoked = false;

        async Task Callback()
        {
            await Task.Delay(1);
            isCallbackInvoked = true;
        }

        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var cancelledCancellationToken = new CancellationToken(true);
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        // Act
        Func<Task> action = async () =>
        {
            isLockAcquired = await dictionary.TryLockAsync(
                "test",
                timeout,
                Callback,
                cancelledCancellationToken
            );
        };
        await Assert.ThrowsAsync<OperationCanceledException>(action);

        // Assert
        Assert.False(dictionary.IsInUse("test"));
        Assert.False(isLockAcquired);
        Assert.False(isCallbackInvoked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLockAsync_WithAsynchronousCallback_WhenNotCancelled_ShouldInvokeCallbackAndReturnTrue(
        bool useShortTimeout
    )
    {
        // Arrange
        var isCallbackInvoked = false;

        async Task Callback()
        {
            await Task.Delay(1);
            isCallbackInvoked = true;
        }

        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var cancellationToken = default(CancellationToken);
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        // Act
        var isLockAcquired = await dictionary.TryLockAsync(
            "test",
            timeout,
            Callback,
            cancellationToken
        );

        // Assert
        Assert.False(dictionary.IsInUse("test"));
        Assert.True(isLockAcquired);
        Assert.True(isCallbackInvoked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryLock_WhenTimedOut_ShouldNotInvokeCallbackAndReturnFalse(bool useShortTimeout)
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var key = "test";
        using var _ = dictionary.Lock(key, TestContext.Current.CancellationToken);
        var isCallbackInvoked = false;

        void Callback()
        {
            isCallbackInvoked = true;
        }

        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        // Act
        var isLockAcquired = dictionary.TryLock(
            key,
            timeout,
            Callback,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.False(isLockAcquired);
        Assert.False(isCallbackInvoked);
        Assert.True(dictionary.IsInUse(key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryLock_WhenNotTimedOut_ShouldInvokeCallbackAndReturnTrue(bool useShortTimeout)
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var key = "test";
        var isCallbackInvoked = false;
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        void Callback()
        {
            isCallbackInvoked = true;
        }

        // Act
        var isLockAcquired = dictionary.TryLock(
            key,
            timeout,
            Callback,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.True(isLockAcquired);
        Assert.True(isCallbackInvoked);
        Assert.False(dictionary.IsInUse(key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLockAsync_WhenTimedOut_ShouldNotInvokeCallbackAndReturnFalse(
        bool useShortTimeout
    )
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var key = "test";
        using var _ = await dictionary.LockAsync(key, TestContext.Current.CancellationToken);
        var isCallbackInvoked = false;
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        void Callback()
        {
            isCallbackInvoked = true;
        }

        // Act
        var isLockAcquired = await dictionary.TryLockAsync(
            key,
            timeout,
            Callback,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.False(isLockAcquired);
        Assert.False(isCallbackInvoked);
        Assert.True(dictionary.IsInUse(key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLockAsync_WhenNotTimedOut_ShouldNotInvokeCallbackAndReturnFalse(
        bool useShortTimeout
    )
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var key = "test";
        var isCallbackInvoked = false;
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        void Callback()
        {
            isCallbackInvoked = true;
        }

        // Act
        var isLockAcquired = await dictionary.TryLockAsync(
            key,
            timeout,
            Callback,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.True(isLockAcquired);
        Assert.True(isCallbackInvoked);
        Assert.False(dictionary.IsInUse(key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLockAsync_WithoutCallback_ShouldReturnDisposable(bool useShortTimeout)
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var key = "test";
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        // Act
        using (
            var lockScope = await dictionary.TryLockAsync(
                key,
                timeout,
                TestContext.Current.CancellationToken
            )
        )
        {
            // Assert
            Assert.NotNull(lockScope);
            Assert.True(dictionary.IsInUse(key));
        }

        Assert.False(dictionary.IsInUse(key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLockAsync_WithoutCallback_ShouldBlockConflictingTryLockAsync(
        bool useShortTimeout
    )
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var key = "test";
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        // Act
        using var lockScopeOne = await dictionary.TryLockAsync(
            key,
            timeout,
            TestContext.Current.CancellationToken
        );
        using var lockScopeTwo = await dictionary.TryLockAsync(
            key,
            timeout,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.NotNull(lockScopeOne);
        Assert.Null(lockScopeTwo);
        Assert.True(dictionary.IsInUse(key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLockAsync_WithoutCallback_ShouldBlockConflictingTryLockAsync_UntilDisposed(
        bool useShortTimeout
    )
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            SynchronousWaitDuration
        );
        var key = "test";
        var jobComplet = false;
        var jobEntered = false;
        var timeout = useShortTimeout
            ? SynchronousWaitDuration.Subtract(TimeSpan.FromMilliseconds(1))
            : SynchronousWaitDuration.Add(TimeSpan.FromMilliseconds(1));

        async Task<bool> Job()
        {
            jobEntered = true;

            using var _ = await dictionary.TryLockAsync(
                key,
                TimeSpan.FromDays(1),
                TestContext.Current.CancellationToken
            );

            jobComplet = true;

            return true;
        }

        // Act
        var lockScopeOne = await dictionary.TryLockAsync(
            key,
            timeout,
            TestContext.Current.CancellationToken
        );
        var callbackTask = Job();

        // Assert
        Assert.NotNull(lockScopeOne);
        Assert.True(jobEntered);
        Assert.False(jobComplet);
        Assert.True(dictionary.IsInUse(key));

        lockScopeOne!.Dispose(); // Release the lock to allow the callback to proceed

        Assert.True((await callbackTask));
        Assert.False(dictionary.IsInUse(key));
        Assert.True(jobComplet);
    }

    public static TheoryData<string> FailedAcquireScenarios =>
        new TheoryData<string>
        {
            "TryLock timed out",
            "TryLockAsync with synchronous callback timed out",
            "TryLockAsync with asynchronous callback timed out",
            "TryLockAsync returning IDisposable timed out",
            "Lock cancelled while waiting",
            "LockAsync cancelled while waiting",
            "TryLock cancelled while waiting",
            "TryLockAsync with synchronous callback cancelled while waiting",
            "TryLockAsync with asynchronous callback cancelled while waiting",
            "TryLockAsync returning IDisposable cancelled while waiting",
        };

    [Theory]
    [MemberData(nameof(FailedAcquireScenarios))]
    public async Task FailedAcquire_ShouldNotLeakKeyedSemaphore(string scenario)
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<string>();
        const string key = "test";
        var timeout = TimeSpan.FromMilliseconds(20);
        var callbackInvoked = false;
        void Callback() => callbackInvoked = true;
        Task AsyncCallback()
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        }

        // Act
        using (dictionary.Lock(key, TestContext.Current.CancellationToken))
        {
            var testCt = TestContext.Current.CancellationToken;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(testCt);
            cts.CancelAfter(timeout);
            var ct = cts.Token;
            switch (scenario)
            {
                case "TryLock timed out":
                    Assert.False(dictionary.TryLock(key, timeout, Callback, testCt));
                    break;
                case "TryLockAsync with synchronous callback timed out":
                    Assert.False(await dictionary.TryLockAsync(key, timeout, Callback, testCt));
                    break;
                case "TryLockAsync with asynchronous callback timed out":
                    Assert.False(
                        await dictionary.TryLockAsync(key, timeout, AsyncCallback, testCt)
                    );
                    break;
                case "TryLockAsync returning IDisposable timed out":
                    Assert.Null(await dictionary.TryLockAsync(key, timeout, testCt));
                    break;
                case "Lock cancelled while waiting":
                    Assert.ThrowsAny<OperationCanceledException>(() => dictionary.Lock(key, ct));
                    break;
                case "LockAsync cancelled while waiting":
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await dictionary.LockAsync(key, ct)
                    );
                    break;
                case "TryLock cancelled while waiting":
                    Assert.ThrowsAny<OperationCanceledException>(() =>
                        dictionary.TryLock(key, Timeout.InfiniteTimeSpan, Callback, ct)
                    );
                    break;
                case "TryLockAsync with synchronous callback cancelled while waiting":
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await dictionary.TryLockAsync(key, TimeSpan.FromMinutes(1), Callback, ct)
                    );
                    break;
                case "TryLockAsync with asynchronous callback cancelled while waiting":
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await dictionary.TryLockAsync(
                            key,
                            TimeSpan.FromMinutes(1),
                            AsyncCallback,
                            ct
                        )
                    );
                    break;
                case "TryLockAsync returning IDisposable cancelled while waiting":
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await dictionary.TryLockAsync(key, TimeSpan.FromMinutes(1), ct)
                    );
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
            }
        }

        // Assert
        Assert.False(callbackInvoked);
        Assert.False(dictionary.IsInUse(key));
        Assert.Equal(0, dictionary.Count);

        // The key must still be usable afterwards
        using (await dictionary.LockAsync(key, TestContext.Current.CancellationToken))
        {
            Assert.True(dictionary.IsInUse(key));
        }
        Assert.Equal(0, dictionary.Count);
    }

    [Fact]
    public async Task ConcurrentTimeoutsAndCancellations_ShouldNotLeakKeyedSemaphores()
    {
        // Arrange
        var dictionary = new KeyedSemaphoresDictionary<int>();
        var concurrentHolders = 0;
        var maxConcurrentHoldersPerKey = new ConcurrentDictionary<int, int>();
        var keyCounters = new ConcurrentDictionary<int, int>();

        async Task Work(int i)
        {
            var key = i % 10;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            cts.CancelAfter(TimeSpan.FromMilliseconds(i % 7));
            try
            {
                var releaser = await dictionary.TryLockAsync(
                    key,
                    TimeSpan.FromMilliseconds(i % 5),
                    cts.Token
                );
                if (releaser == null)
                {
                    return;
                }

                using (releaser)
                {
                    var holders = keyCounters.AddOrUpdate(key, 1, (_, c) => c + 1);
                    maxConcurrentHoldersPerKey.AddOrUpdate(
                        key,
                        holders,
                        (_, m) => Math.Max(m, holders)
                    );
                    Interlocked.Increment(ref concurrentHolders);
                    await Task.Yield();
                    keyCounters.AddOrUpdate(key, 0, (_, c) => c - 1);
                }
            }
            catch (OperationCanceledException) { }
        }

        // Act
        await Task.WhenAll(Enumerable.Range(0, 5000).Select(i => Task.Run(() => Work(i))));

        // Assert
        Assert.True(concurrentHolders > 0);
        Assert.All(maxConcurrentHoldersPerKey.Values, max => Assert.Equal(1, max));
        Assert.Equal(0, dictionary.Count);
    }

    private static KeyedSemaphoresDictionary<string> CreateWithSynchronousWait(
        int synchronousWaitMs
    ) =>
        new KeyedSemaphoresDictionary<string>(
            Environment.ProcessorCount,
            31,
            EqualityComparer<string>.Default,
            TimeSpan.FromMilliseconds(synchronousWaitMs)
        );

    /// <summary>
    ///     Asserts that <paramref name="tryLock"/>, called with an infinite timeout on a held key, returns to the caller immediately,
    ///     keeps waiting, and acquires the key once it is released
    /// </summary>
    private static async Task AssertInfiniteTimeoutWaitsAsynchronouslyUntilReleased(
        KeyedSemaphoresDictionary<string> semaphores,
        Func<CancellationToken, Task<bool>> tryLock
    )
    {
        // A deadline so that a regression that waits forever fails the test instead of hanging the run
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        watchdog.CancelAfter(TimeSpan.FromSeconds(10));
        var holder = await semaphores.LockAsync("test", TestContext.Current.CancellationToken);

        var stopwatch = Stopwatch.StartNew();
        var waiter = tryLock(watchdog.Token);
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(1),
            $"The calling thread was blocked for {stopwatch.Elapsed}"
        );
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(waiter.IsCompleted);
        holder.Dispose();
        Assert.True(await waiter);
        Assert.False(semaphores.IsInUse("test"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task TryLockAsync_WithSynchronousCallback_WithInfiniteTimeout_ShouldWaitAsynchronouslyUntilReleased(
        int synchronousWaitMs
    )
    {
        var semaphores = CreateWithSynchronousWait(synchronousWaitMs);
        await AssertInfiniteTimeoutWaitsAsynchronouslyUntilReleased(
            semaphores,
            ct => semaphores.TryLockAsync("test", Timeout.InfiniteTimeSpan, () => { }, ct).AsTask()
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task TryLockAsync_WithAsynchronousCallback_WithInfiniteTimeout_ShouldWaitAsynchronouslyUntilReleased(
        int synchronousWaitMs
    )
    {
        var semaphores = CreateWithSynchronousWait(synchronousWaitMs);
        await AssertInfiniteTimeoutWaitsAsynchronouslyUntilReleased(
            semaphores,
            ct =>
                semaphores
                    .TryLockAsync("test", Timeout.InfiniteTimeSpan, () => Task.CompletedTask, ct)
                    .AsTask()
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task TryLockAsync_WithoutCallback_WithInfiniteTimeout_ShouldWaitAsynchronouslyUntilReleased(
        int synchronousWaitMs
    )
    {
        var semaphores = CreateWithSynchronousWait(synchronousWaitMs);
        await AssertInfiniteTimeoutWaitsAsynchronouslyUntilReleased(
            semaphores,
            async ct =>
            {
                var releaser = await semaphores.TryLockAsync("test", Timeout.InfiniteTimeSpan, ct);
                releaser?.Dispose();
                return releaser != null;
            }
        );
    }

    [Fact]
    public async Task TryLock_WithInfiniteTimeout_ShouldWaitUntilReleased()
    {
        // Arrange
        var semaphores = new KeyedSemaphoresDictionary<string>();
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        watchdog.CancelAfter(TimeSpan.FromSeconds(10));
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

    [Fact]
    public async Task TryLockAndTryLockAsync_WithNegativeTimeout_ShouldThrowArgumentOutOfRangeException()
    {
        // Arrange
        var semaphores = new KeyedSemaphoresDictionary<string>();
        var timeout = TimeSpan.FromMilliseconds(-2);
        var ct = TestContext.Current.CancellationToken;
        using var _ = semaphores.Lock("test", ct);

        // Act + Assert
        Assert.Equal(
            "timeout",
            Assert
                .Throws<ArgumentOutOfRangeException>(() =>
                    semaphores.TryLock("test", timeout, () => { }, ct)
                )
                .ParamName
        );
        Assert.Equal(
            "timeout",
            (
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                    await semaphores.TryLockAsync("test", timeout, () => { }, ct)
                )
            ).ParamName
        );
        Assert.Equal(
            "timeout",
            (
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                    await semaphores.TryLockAsync("test", timeout, () => Task.CompletedTask, ct)
                )
            ).ParamName
        );
        Assert.Equal(
            "timeout",
            (
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                    await semaphores.TryLockAsync("test", timeout, ct)
                )
            ).ParamName
        );

        // Nothing but the holder's reference may remain
        Assert.Equal(1, semaphores.Count);
    }

    [Fact]
    public void Constructor_WithNegativeSynchronousWaitDuration_ShouldThrowArgumentOutOfRangeException()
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
}
