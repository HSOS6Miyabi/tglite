//
// Copyright (c) Fela Ameghino 2015-2026
//
// Distributed under the GNU General Public License v3.0. (See accompanying
// file LICENSE or copy at https://www.gnu.org/licenses/gpl-3.0.txt)
//

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Telegram.Common
{
    public partial class ConcurrentQueueWorker
    {
        private readonly Queue<Func<Task>> taskQueue = new();
        private readonly object o = new();
        private int _concurrentCount;

        /// <summary>
        /// Maximum number of tasks that can run concurrently.
        /// </summary>
        public int MaxConcurrentCount { get; private set; }

        public ConcurrentQueueWorker(int maxConcurrentCount)
        {
            if (maxConcurrentCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxConcurrentCount));
            }

            MaxConcurrentCount = maxConcurrentCount;
        }

        /// <summary>
        /// Enqueues a task and returns its individual completion.
        /// </summary>
        public Task Enqueue(Func<Task> task)
        {
            if (task == null)
            {
                throw new ArgumentNullException(nameof(task));
            }

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (o)
            {
                taskQueue.Enqueue(async () =>
                {
                    try
                    {
                        await task();
                        completion.TrySetResult(true);
                    }
                    catch (OperationCanceledException)
                    {
                        completion.TrySetCanceled();
                    }
                    catch (Exception ex)
                    {
                        completion.TrySetException(ex);
                    }
                });

                if (_concurrentCount < MaxConcurrentCount)
                {
                    _concurrentCount++;
                    _ = Task.Run(DrainAsync);
                }
            }

            return completion.Task;
        }

        private async Task DrainAsync()
        {
            while (true)
            {
                Func<Task> task;

                lock (o)
                {
                    if (taskQueue.Count == 0)
                    {
                        _concurrentCount--;
                        return;
                    }

                    task = taskQueue.Dequeue();
                }

                await task();
            }
        }
    }

    public partial class LifoActionWorker
    {
        private readonly ConcurrentStack<Action> taskQueue = new();
        private int _concurrentCount = 0;

        public void Run(Action task)
        {
            taskQueue.Push(task);

            if (0 != Interlocked.Exchange(ref _concurrentCount, 1))
            {
                return;
            }

            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                var self = (LifoActionWorker)state!;
                try
                {
                    do
                    {
                        while (self.taskQueue.TryPop(out var next))
                        {
                            next();
                        }

                        Interlocked.Exchange(ref self._concurrentCount, 0);

                        if (self.taskQueue.IsEmpty)
                        {
                            return;
                        }

                    } while (0 == Interlocked.Exchange(ref self._concurrentCount, 1));
                }
                catch (Exception ex)
                {
                    Logger.Error(ex);
                    Interlocked.Exchange(ref self._concurrentCount, 0);
                }
            }, this);
        }
    }

    public partial class FifoActionWorker
    {
        private readonly ConcurrentQueue<Action> taskQueue = new();
        private int _concurrentCount = 0;

        public void Run(Action task)
        {
            taskQueue.Enqueue(task);

            if (0 != Interlocked.Exchange(ref _concurrentCount, 1))
            {
                return;
            }

            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                var self = (FifoActionWorker)state!;
                try
                {
                    do
                    {
                        while (self.taskQueue.TryDequeue(out var next))
                        {
                            next();
                        }

                        Interlocked.Exchange(ref self._concurrentCount, 0);

                        if (self.taskQueue.IsEmpty)
                        {
                            return;
                        }

                    } while (0 == Interlocked.Exchange(ref self._concurrentCount, 1));
                }
                catch (Exception ex)
                {
                    Logger.Error(ex);
                    Interlocked.Exchange(ref self._concurrentCount, 0);
                }
            }, this);
        }
    }

    /// <summary>
    /// A stack of actions drained by up to <see cref="MaxConcurrency"/> threads at once, for work
    /// that is independent per item and too expensive to serialise - decoding a panel's worth of
    /// stickers, where one at a time turns a few milliseconds each into seconds of them arriving
    /// one by one.
    /// </summary>
    /// <remarks>
    /// A stack rather than a queue: the most recently pushed item is the one nearest what the user
    /// is looking at, so taking from the back follows a scroll instead of trailing it.
    ///
    /// A failing action is logged and the drain continues. Abandoning the rest of the queue
    /// because one item threw would strand everything behind it.
    /// </remarks>
    public partial class ParallelActionWorker
    {
        private readonly ConcurrentStack<Action> taskQueue = new();
        private int _concurrentCount = 0;

        public int MaxConcurrency { get; }

        public ParallelActionWorker(int maxConcurrency)
        {
            MaxConcurrency = Math.Max(1, maxConcurrency);
        }

        public void Run(Action task)
        {
            taskQueue.Push(task);
            TryStartDrain();
        }

        private void TryStartDrain()
        {
            var count = Volatile.Read(ref _concurrentCount);

            while (count < MaxConcurrency)
            {
                var previous = Interlocked.CompareExchange(ref _concurrentCount, count + 1, count);
                if (previous == count)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(static state => ((ParallelActionWorker)state!).Drain(), this);
                    return;
                }

                count = previous;
            }
        }

        private void Drain()
        {
            try
            {
                while (taskQueue.TryPop(out var next))
                {
                    try
                    {
                        next();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex);
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _concurrentCount);

                // A push that landed between the pop that failed and the decrement above would
                // otherwise sit in the stack with nobody left to drain it.
                if (!taskQueue.IsEmpty)
                {
                    TryStartDrain();
                }
            }
        }
    }
}
