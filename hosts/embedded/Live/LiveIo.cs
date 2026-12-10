using System.Collections.Concurrent;

namespace Cnr.Embedded.Live;

/// <summary>
/// A small pool of dedicated threads for the blocking native HTTPS calls (design §L.2.6): a JNI request cannot be
/// cancelled and may block for its connect + read timeouts, so it never runs on the .NET thread pool that serves the
/// game's loopback HTTP and KBE. Work items carry the caller's token: an item whose caller already gave up (deadline or
/// cancellation) is dropped before it starts, so an abandoned request is never sent late. The queue is bounded; a full
/// queue is refused at once (the caller answers local-only).
/// </summary>
internal sealed class LiveIo : IDisposable
{
    public const int DefaultThreads = 4, DefaultQueue = 64;
    private static readonly Lazy<LiveIo> SharedPool = new(() => new LiveIo());
    public static LiveIo Shared => SharedPool.Value;

    private readonly BlockingCollection<Action> _queue;
    private readonly Thread[] _threads;

    public LiveIo(int threads = DefaultThreads, int queue = DefaultQueue, string name = "cnr-live-io")
    {
        _queue = new BlockingCollection<Action>(new ConcurrentQueue<Action>(), Math.Max(1, queue));
        _threads = new Thread[Math.Max(1, threads)];
        for (int i = 0; i < _threads.Length; i++)
        {
            _threads[i] = new Thread(Loop) { IsBackground = true, Name = $"{name}-{i}" };
            _threads[i].Start();
        }
    }

    public int Threads => _threads.Length;

    /// <summary>Queue <paramref name="work"/>. The task is cancelled (and the work never runs) when
    /// <paramref name="abandoned"/> is cancelled before a thread picks it up. False if the queue is full.</summary>
    public bool TryRun<T>(Func<T> work, CancellationToken abandoned, out Task<T> task)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        task = tcs.Task;
        bool added;
        try
        {
            added = _queue.TryAdd(() =>
            {
                if (abandoned.IsCancellationRequested) { tcs.TrySetCanceled(abandoned); return; }
                try { tcs.TrySetResult(work()); }
                catch (Exception e) { tcs.TrySetException(e); }
            });
        }
        catch (InvalidOperationException) { added = false; } // disposed
        if (!added) tcs.TrySetCanceled();
        return added;
    }

    private void Loop()
    {
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable())
            {
                try { item(); } catch { /* an item never throws; belt and braces for the thread */ }
            }
        }
        catch (ObjectDisposedException) { /* shut down */ }
    }

    public void Dispose() => _queue.CompleteAdding();
}
