using NovaSonics.Models;
using Timer = System.Threading.Timer;

namespace NovaSonics.Services;

// One writer owns both volatile changes and EEPROM commits. The queue lock is
// never held while talking to the headset, so slider changes can still coalesce.
internal sealed class HeadsetWriteQueue : IDisposable
{
    private const int CoalesceMs = 60;
    private const int FlashDelayMs = 2500;
    private enum Trigger { Timer, Save, Exit }
    private readonly record struct PendingWrite(Func<CancellationToken, bool> Send, TaskCompletionSource<bool> Completion);
    private readonly Dictionary<(byte, EqualizerTarget), PendingWrite> _pending = [];
    private readonly Lock _gate = new();
    private readonly Lock _writer = new();
    private readonly Timer _timer;
    private readonly Func<CancellationToken, bool> _commit;
    private CancellationTokenSource? _inFlight;
    private long _dueAt;
    private int _generation;
    private bool _dirty, _stopping, _disposed;

    internal HeadsetWriteQueue(Func<CancellationToken, bool> commit)
    {
        _commit = commit;
        _timer = new Timer(_ => Run(Trigger.Timer), null, Timeout.Infinite, Timeout.Infinite);
    }

    internal Task<bool> Enqueue(byte opcode, Func<CancellationToken, bool> send, EqualizerTarget target = default)
    {
        lock (_gate)
        {
            if (_disposed || _stopping) return Task.FromResult(false);
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_pending.TryGetValue((opcode, target), out var prior)) prior.Completion.TrySetResult(false);
            _pending[(opcode, target)] = new(send, completion);
            Schedule(CoalesceMs);
            return completion.Task;
        }
    }

    private void Schedule(int delay)
    {
        _dueAt = Environment.TickCount64 + delay;
        _timer.Change(delay, Timeout.Infinite);
    }

    internal bool FlushAndCommit() => Run(Trigger.Save);

    internal bool FlushOnExit(CancellationToken token)
    {
        lock (_gate)
        {
            if (_disposed || _stopping) return false;
            _stopping = true;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        return Run(Trigger.Exit, token);
    }

    private bool Run(Trigger trigger, CancellationToken token = default)
    {
        if (!_writer.TryEnter(trigger == Trigger.Exit ? 1200 : Timeout.Infinite)) return false;
        try
        {
            PendingWrite[] batch;
            int generation;
            lock (_gate)
            {
                if (_disposed || token.IsCancellationRequested || (_stopping && trigger != Trigger.Exit)) return false;
                // A timer callback may have been queued just before a new edit.
                if (trigger == Trigger.Timer && _dueAt == 0) return false;
                long remaining = _dueAt - Environment.TickCount64;
                if (trigger == Trigger.Timer && remaining > 0)
                {
                    _timer.Change(remaining, Timeout.Infinite);
                    return false;
                }
                generation = _generation;
                _inFlight = token.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(token) : new CancellationTokenSource();
                token = _inFlight.Token;
                batch = _pending.Values.ToArray();
                _pending.Clear();
                _dueAt = 0;
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
            }

            int pass = 0;
            while (true)
            {
                foreach (var write in batch)
                {
                    bool sent = false;
                    try
                    {
                        if (!token.IsCancellationRequested && generation == Volatile.Read(ref _generation))
                            sent = write.Send(token);
                    }
                    catch (Exception ex) { App.LogCrash("HeadsetWriteQueue.Write", ex); }
                    lock (_gate)
                    {
                        sent &= generation == _generation;
                        _dirty |= sent;
                        write.Completion.TrySetResult(sent);
                    }
                }

                lock (_gate)
                {
                    if (generation != _generation) return false;
                    if (_pending.Count != 0)
                    {
                        // Explicit save/exit drains concurrent writes (such as an unrelated
                        // register edit) before committing rather than spuriously failing.
                        if (trigger == Trigger.Timer || token.IsCancellationRequested || ++pass >= 4) return false;
                        batch = _pending.Values.ToArray();
                        _pending.Clear();
                        _dueAt = 0;
                        _timer.Change(Timeout.Infinite, Timeout.Infinite);
                        continue;
                    }
                    if (!_dirty) return false;
                    if (trigger == Trigger.Timer && batch.Length > 0)
                    {
                        if (!_stopping) Schedule(FlashDelayMs);
                        return false;
                    }
                    break;
                }
            }
            // A failed commit leaves the registers dirty for an explicit retry or
            // the next edit. Never loop automatically on an unresponsive dongle.
            if (token.IsCancellationRequested || !_commit(token)) return false;
            lock (_gate)
            {
                if (generation != _generation) return false;
                _dirty = false;
                return true;
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("HeadsetWriteQueue.Commit", ex);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                _inFlight?.Dispose();
                _inFlight = null;
            }
            _writer.Exit();
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _generation++;
            // Interrupt a firmware spacing wait before the next packet can be sent.
            _inFlight?.Cancel();
            _dueAt = 0;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            _dirty = false;
            foreach (var item in _pending.Values) item.Completion.TrySetResult(false);
            _pending.Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Clear();
            _disposed = true;
            _timer.Dispose();
        }
    }
}
