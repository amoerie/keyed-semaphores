using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace KeyedSemaphores
{
    internal static class Timeouts
    {
        /// <summary>
        ///     Throws when <paramref name="timeout"/> is negative, unless it is <see cref="Timeout.InfiniteTimeSpan"/> (wait indefinitely)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ThrowIfInvalid(TimeSpan timeout)
        {
            if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeout),
                    timeout,
                    "Timeout must be non-negative, or Timeout.InfiniteTimeSpan to wait indefinitely"
                );
            }
        }

        /// <summary>
        ///     Whether the whole <paramref name="timeout"/> fits within the synchronous wait, so it can be waited synchronously.
        ///     An infinite timeout never fits, so it is always waited asynchronously.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FitsInSynchronousWait(TimeSpan timeout, TimeSpan synchronousWaitDuration)
        {
            return timeout != Timeout.InfiniteTimeSpan && timeout < synchronousWaitDuration;
        }

        /// <summary>
        ///     The part of <paramref name="timeout"/> that remains after the synchronous wait
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TimeSpan RemainingAfterSynchronousWait(
            TimeSpan timeout,
            TimeSpan synchronousWaitDuration
        )
        {
            return timeout == Timeout.InfiniteTimeSpan
                ? Timeout.InfiniteTimeSpan
                : timeout - synchronousWaitDuration;
        }
    }
}
