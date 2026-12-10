using Telegram.Common;

var timeout = TimeSpan.FromSeconds(10);
var serial = new ConcurrentQueueWorker(1);
var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var order = new List<int>();
var first = serial.Enqueue(async () =>
{
    order.Add(1);
    entered.SetResult(true);
    await release.Task;
    order.Add(2);
});
await entered.Task.WaitAsync(timeout);
var second = serial.Enqueue(() =>
{
    order.Add(3);
    throw new InvalidOperationException("expected failure");
});
var third = serial.Enqueue(() =>
{
    order.Add(4);
    return Task.CompletedTask;
});
if (first.IsCompleted || second.IsCompleted || third.IsCompleted)
    throw new Exception("A queued task completed before its turn.");
release.SetResult(true);
await first.WaitAsync(timeout);
try
{
    await second.WaitAsync(timeout);
    throw new Exception("The failed task did not propagate its exception.");
}
catch (InvalidOperationException ex) when (ex.Message == "expected failure") { }
await third.WaitAsync(timeout);
if (!order.SequenceEqual(new[] { 1, 2, 3, 4 }))
    throw new Exception("Serial execution order is incorrect.");
await serial.Enqueue(() => Task.CompletedTask).WaitAsync(timeout);

var parallel = new ConcurrentQueueWorker(2);
var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var unblock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
int active = 0, peak = 0;
var tasks = Enumerable.Range(0, 12).Select(_ => parallel.Enqueue(async () =>
{
    var count = Interlocked.Increment(ref active);
    int observed;
    do { observed = Volatile.Read(ref peak); }
    while (count > observed && Interlocked.CompareExchange(ref peak, count, observed) != observed);
    if (count == 2) ready.TrySetResult(true);
    try { await unblock.Task; }
    finally { Interlocked.Decrement(ref active); }
})).ToArray();
await ready.Task.WaitAsync(timeout);
if (tasks.Any(task => task.IsCompleted))
    throw new Exception("A blocked task completed early.");
unblock.SetResult(true);
await Task.WhenAll(tasks).WaitAsync(timeout);
if (peak != 2 || active != 0)
    throw new Exception("Concurrency limit was not respected.");

var canceled = serial.Enqueue(() => Task.FromCanceled(new CancellationToken(true)));
try
{
    await canceled.WaitAsync(timeout);
    throw new Exception("Cancellation was not propagated.");
}
catch (OperationCanceledException) when (canceled.IsCanceled) { }
await serial.Enqueue(() => Task.CompletedTask).WaitAsync(timeout);
Console.WriteLine("PASS queue order, individual completion, concurrency, failure and cancellation");

namespace Telegram.Common
{
    internal static class Logger
    {
        internal static void Error(Exception exception) => Console.Error.WriteLine(exception);
    }
}
