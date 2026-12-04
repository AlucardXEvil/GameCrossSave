using System.Collections.Concurrent;
using System.Threading.Channels;

namespace GameCrossSave;

public sealed class SessionWatchService
{
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _shutdownEvent = new(false);
    private readonly ConcurrentDictionary<Guid, Channel<string>> _subscribers = new();
    private long _changeVersion;
    private int _activeSessions;
    private bool _hasEverConnected;
    private bool _autoExitEnabled;
    private CancellationTokenSource? _graceCts;

    public WaitHandle ShutdownWaitHandle => _shutdownEvent.WaitHandle;
    public long ChangeVersion => Interlocked.Read(ref _changeVersion);

    public (Guid Id, ChannelReader<string> Reader) SubscribeEvents()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void UnsubscribeEvents(Guid id)
    {
        if (_subscribers.TryRemove(id, out var ch))
        {
            ch.Writer.TryComplete();
        }
    }

    public void NotifyDataChanged(string reason)
    {
        Interlocked.Increment(ref _changeVersion);
        foreach (var ch in _subscribers.Values)
        {
            ch.Writer.TryWrite(reason);
        }
    }

    public void EnableAutoExit()
    {
        lock (_lock)
        {
            _autoExitEnabled = true;
            if (_hasEverConnected && _activeSessions == 0)
            {
                ScheduleGraceShutdownLocked();
            }
        }
    }

    public void RegisterSession()
    {
        lock (_lock)
        {
            _activeSessions++;
            _hasEverConnected = true;
            _graceCts?.Cancel();
            _graceCts?.Dispose();
            _graceCts = null;
        }
    }

    public void UnregisterSession()
    {
        lock (_lock)
        {
            if (_activeSessions > 0)
            {
                _activeSessions--;
            }

            if (_autoExitEnabled && _hasEverConnected && _activeSessions == 0)
            {
                ScheduleGraceShutdownLocked();
            }
        }
    }

    public void TriggerShutdown()
    {
        lock (_lock)
        {
            _graceCts?.Cancel();
            _graceCts?.Dispose();
            _graceCts = null;
        }

        _shutdownEvent.Set();
    }

    private void ScheduleGraceShutdownLocked()
    {
        _graceCts?.Cancel();
        _graceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _graceCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
                lock (_lock)
                {
                    if (_autoExitEnabled && _hasEverConnected && _activeSessions == 0 && !cts.IsCancellationRequested)
                    {
                        _shutdownEvent.Set();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }
}
