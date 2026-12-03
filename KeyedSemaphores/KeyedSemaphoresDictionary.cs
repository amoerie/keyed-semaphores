using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace KeyedSemaphores
{
    /// <summary>
    ///     A dictionary of keyed semaphores
    ///     Each key will map to a unique <see cref="SemaphoreSlim"/>
    ///
    ///     Instance of <see cref="SemaphoreSlim"/> are created and disposed on the fly
    ///     This implementation uses a <see cref="ConcurrentDictionary{TKey,TValue}"/> in combination with ref counting
    ///
    ///     While <see cref="KeyedSemaphoresDictionary{TKey}"/> is more flexible (it supports nested locking) and more correct (one key maps to one semaphore) than <see cref="KeyedSemaphoresCollection{TKey}"/>,
    ///     it is slower and incurs more allocations.
    ///     Consider using a <see cref="KeyedSemaphoresCollection{TKey}"/> instead of this dictionary is long lived and never needs support for nested locking.
    /// </summary>
    /// <typeparam name="TKey">The type of key</typeparam>
    public sealed class KeyedSemaphoresDictionary<TKey> : IKeyedSemaphoresCollection<TKey>
        where TKey : notnull
    {
        private readonly ConcurrentDictionary<
            TKey,
            RefCountedKeyedSemaphore<TKey>
        > _keyedSemaphores;
        private readonly TimeSpan _synchronousWaitDuration;

        /// <summary>
        ///     Initializes a new, empty keyed semaphores dictionary
        /// </summary>
        public KeyedSemaphoresDictionary()
            : this(
                Environment.ProcessorCount,
                31,
                EqualityComparer<TKey>.Default,
                Constants.DefaultSynchronousWaitDuration
            ) { }

        /// <summary>
        /// Initializes a new, empty instance of the <see cref="KeyedSemaphoresDictionary{TKey}"/>
        /// class that is empty, has the specified concurrency level, has the specified initial capacity, and
        /// uses the specified <see cref="IEqualityComparer{TKey}"/> and specified <paramref name="synchronousWaitDuration"/>.
        /// </summary>
        /// <param name="concurrencyLevel">The estimated number of threads that will update the <see cref="ConcurrentDictionary{TKey,TValue}"/> concurrently.</param>
        /// <param name="capacity">The initial number of elements that the <see cref="ConcurrentDictionary{TKey,TValue}"/> can contain.</param>
        /// <param name="comparer">The <see cref="IEqualityComparer{TKey}"/> implementation to use when comparing keys.</param>
        /// <param name="synchronousWaitDuration">
        ///     The duration of time that the asynchronous methods will block the calling thread waiting for the semaphore, before waiting asynchronously.
        ///     The default is <see cref="TimeSpan.Zero"/>, meaning the asynchronous methods never block the calling thread.
        ///     A non-zero value can avoid a Task allocation when the semaphore is held only very briefly, but under contention every waiting caller
        ///     blocks a thread pool thread for this duration, which can starve the thread pool and delay the release of the lock itself.
        ///     Only use a non-zero value if you have measured that it helps in your workload.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="concurrencyLevel"/> is less than 1. -or- <paramref name="capacity"/> is less than 0. -or- <paramref name="synchronousWaitDuration"/> is negative.</exception>
        public KeyedSemaphoresDictionary(
            int concurrencyLevel,
            int capacity,
            IEqualityComparer<TKey> comparer,
            TimeSpan synchronousWaitDuration
        )
        {
            if (synchronousWaitDuration < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(synchronousWaitDuration),
                    synchronousWaitDuration,
                    "Synchronous wait duration cannot be negative"
                );
            }

            _keyedSemaphores = new ConcurrentDictionary<TKey, RefCountedKeyedSemaphore<TKey>>(
                concurrencyLevel,
                capacity,
                comparer
            );
            _synchronousWaitDuration = synchronousWaitDuration;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private RefCountedKeyedSemaphore<TKey> GetKeyedSemaphore(TKey key)
        {
            while (true)
            {
                if (_keyedSemaphores.TryGetValue(key, out var existingKeyedSemaphore))
                {
                    var keyedSemaphore = existingKeyedSemaphore.IncrementRefs();

                    if (_keyedSemaphores.TryUpdate(key, keyedSemaphore, existingKeyedSemaphore))
                    {
                        return keyedSemaphore;
                    }
                }
                else
                {
                    var keyedSemaphore = new RefCountedKeyedSemaphore<TKey>(key, _keyedSemaphores);

                    if (_keyedSemaphores.TryAdd(key, keyedSemaphore))
                    {
                        return keyedSemaphore;
                    }
                }
            }
        }

        /// <inheritdoc />
        [SuppressMessage("ReSharper", "MethodHasAsyncOverload")]
        public async ValueTask<IDisposable> LockAsync(
            TKey key,
            CancellationToken cancellationToken = default
        )
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            cancellationToken.ThrowIfCancellationRequested();

            var keyedSemaphore = GetKeyedSemaphore(key);
            var semaphore = keyedSemaphore._semaphore;
            var acquired = false;

            try
            {
                // Optionally wait synchronously for a little bit to try to avoid a Task allocation, then wait asynchronously
                if (!semaphore.Wait(_synchronousWaitDuration, cancellationToken))
                {
                    await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                acquired = true;
            }
            finally
            {
                if (!acquired)
                {
                    keyedSemaphore._releaser.ReleaseReference();
                }
            }

            return keyedSemaphore._releaser;
        }

        /// <inheritdoc />
        [SuppressMessage("ReSharper", "MethodHasAsyncOverload")]
        public async ValueTask<bool> TryLockAsync(
            TKey key,
            TimeSpan timeout,
            Action callback,
            CancellationToken cancellationToken = default
        )
        {
            if (key == null)
            {
                throw new ArgumentNullException(nameof(key));
            }
            if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeout),
                    timeout,
                    "Timeout cannot be negative, except for Timeout.InfiniteTimeSpan"
                );
            }

            cancellationToken.ThrowIfCancellationRequested();

            var keyedSemaphore = GetKeyedSemaphore(key);
            var semaphore = keyedSemaphore._semaphore;
            var acquired = false;

            try
            {
                if (timeout != Timeout.InfiniteTimeSpan && timeout < _synchronousWaitDuration)
                {
                    if (!semaphore.Wait(timeout, cancellationToken))
                    {
                        return false;
                    }
                }
                else
                {
                    // Optionally wait synchronously for a little bit to try to avoid a Task allocation, then wait asynchronously
                    if (
                        !semaphore.Wait(_synchronousWaitDuration, cancellationToken)
                        && !await semaphore
                            .WaitAsync(
                                timeout == Timeout.InfiniteTimeSpan
                                    ? timeout
                                    : timeout - _synchronousWaitDuration,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        return false;
                    }
                }

                acquired = true;
            }
            finally
            {
                if (!acquired)
                {
                    keyedSemaphore._releaser.ReleaseReference();
                }
            }

            try
            {
                callback();
            }
            finally
            {
                keyedSemaphore._releaser.Dispose();
            }

            return true;
        }

        /// <inheritdoc />
        [SuppressMessage("ReSharper", "MethodHasAsyncOverload")]
        public async ValueTask<bool> TryLockAsync(
            TKey key,
            TimeSpan timeout,
            Func<Task> callback,
            CancellationToken cancellationToken = default
        )
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeout),
                    timeout,
                    "Timeout cannot be negative, except for Timeout.InfiniteTimeSpan"
                );
            }

            cancellationToken.ThrowIfCancellationRequested();

            var keyedSemaphore = GetKeyedSemaphore(key);
            var semaphore = keyedSemaphore._semaphore;
            var acquired = false;

            try
            {
                if (timeout != Timeout.InfiniteTimeSpan && timeout < _synchronousWaitDuration)
                {
                    if (!semaphore.Wait(timeout, cancellationToken))
                    {
                        return false;
                    }
                }
                else
                {
                    // Optionally wait synchronously for a little bit to try to avoid a Task allocation, then wait asynchronously
                    if (
                        !semaphore.Wait(_synchronousWaitDuration, cancellationToken)
                        && !await semaphore
                            .WaitAsync(
                                timeout == Timeout.InfiniteTimeSpan
                                    ? timeout
                                    : timeout - _synchronousWaitDuration,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        return false;
                    }
                }

                acquired = true;
            }
            finally
            {
                if (!acquired)
                {
                    keyedSemaphore._releaser.ReleaseReference();
                }
            }

            try
            {
                await callback().ConfigureAwait(false);
            }
            finally
            {
                keyedSemaphore._releaser.Dispose();
            }

            return true;
        }

        /// <inheritdoc />
        [SuppressMessage("ReSharper", "MethodHasAsyncOverload")]
        public async ValueTask<IDisposable?> TryLockAsync(
            TKey key,
            TimeSpan timeout,
            CancellationToken cancellationToken = default
        )
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeout),
                    timeout,
                    "Timeout cannot be negative, except for Timeout.InfiniteTimeSpan"
                );
            }

            cancellationToken.ThrowIfCancellationRequested();

            var keyedSemaphore = GetKeyedSemaphore(key);
            var semaphore = keyedSemaphore._semaphore;
            var acquired = false;

            try
            {
                if (timeout != Timeout.InfiniteTimeSpan && timeout < _synchronousWaitDuration)
                {
                    if (!semaphore.Wait(timeout, cancellationToken))
                    {
                        return null;
                    }
                }
                else
                {
                    // Optionally wait synchronously for a little bit to try to avoid a Task allocation, then wait asynchronously
                    if (
                        !semaphore.Wait(_synchronousWaitDuration, cancellationToken)
                        && !await semaphore
                            .WaitAsync(
                                timeout == Timeout.InfiniteTimeSpan
                                    ? timeout
                                    : timeout - _synchronousWaitDuration,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        return null;
                    }
                }

                acquired = true;
            }
            finally
            {
                if (!acquired)
                {
                    keyedSemaphore._releaser.ReleaseReference();
                }
            }

            return keyedSemaphore._releaser;
        }

        /// <inheritdoc />
        public IDisposable Lock(TKey key, CancellationToken cancellationToken = default)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            cancellationToken.ThrowIfCancellationRequested();

            var keyedSemaphore = GetKeyedSemaphore(key);
            var semaphore = keyedSemaphore._semaphore;

            try
            {
                semaphore.Wait(cancellationToken);
            }
            catch
            {
                keyedSemaphore._releaser.ReleaseReference();
                throw;
            }

            return keyedSemaphore._releaser;
        }

        /// <inheritdoc />
        public bool TryLock(
            TKey key,
            TimeSpan timeout,
            Action callback,
            CancellationToken cancellationToken = default
        )
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeout),
                    timeout,
                    "Timeout cannot be negative, except for Timeout.InfiniteTimeSpan"
                );
            }
            cancellationToken.ThrowIfCancellationRequested();

            var keyedSemaphore = GetKeyedSemaphore(key);
            var semaphore = keyedSemaphore._semaphore;
            var acquired = false;

            try
            {
                if (!semaphore.Wait(timeout, cancellationToken))
                {
                    return false;
                }

                acquired = true;
            }
            finally
            {
                if (!acquired)
                {
                    keyedSemaphore._releaser.ReleaseReference();
                }
            }

            try
            {
                callback();
            }
            finally
            {
                keyedSemaphore._releaser.Dispose();
            }

            return true;
        }

        /// <summary>
        ///     The number of keys that currently have a semaphore in the dictionary (exposed for tests)
        /// </summary>
        internal int Count => _keyedSemaphores.Count;

        /// <inheritdoc />
        public bool IsInUse(TKey key)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            return _keyedSemaphores.TryGetValue(key, out var keyedSemaphore)
                && keyedSemaphore._semaphore.CurrentCount == 0;
        }
    }
}
