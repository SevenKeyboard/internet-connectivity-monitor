namespace SevenKeyboard;

public static partial class InternetConnectivityMonitor
{
    internal interface IBackend : IDisposable
    {
        uint GetConnectivity();
        // Drops the connection and its event registration; the next call connects again.
        void Reset();
        void Start(Action<uint> changed);
    }

    internal sealed class Monitor : IDisposable
    {
        private const int ProcessExitWaitMilliseconds = 1000;
        private readonly IBackend _backend;
        private readonly object _gate = new();
        private readonly AutoResetEvent _wake = new(false);
        private readonly Queue<Request> _requests = new();
        private readonly List<Subscription> _subscriptions = [];
        private readonly List<Notification> _notifications = [];
        // Separate from the COM owner thread, so a query never waits for user code.
        private readonly AutoResetEvent _notify = new(false);
        private Thread? _thread;
        private Thread? _callbackThread;
        private object? _registration;
        private bool _monitoring;
        private bool _started;
        private bool _connected;
        private bool _stopping;
        private Exception? _failure;
        private long _nextOrder;
        private long _cursor;

        internal Monitor(IBackend backend) => _backend = backend;

        internal Exception? Failure
        {
            get
            {
                lock (_gate)
                    return _failure;
            }
        }

        internal bool TryGet(out bool connected, bool useCache = false)
        {
            connected = false;
            try
            {
                if (useCache)
                {
                    lock (_gate)
                    {
                        if (_monitoring && !_stopping && _failure is null)
                        {
                            connected = _connected;
                            return true;
                        }
                    }
                }
                bool value = false;
                Invoke(() =>
                {
                    if (useCache)
                    {
                        EnsureMonitoring();
                        lock (_gate)
                            value = _connected;
                    }
                    else
                    {
                        value = HasInternet(Query());
                        RestoreMonitoring();
                    }
                });
                connected = value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal Subscription Subscribe(Action<bool> callback, bool prepend = false)
        {
            ArgumentNullException.ThrowIfNull(callback);
            Subscription? result = null;
            Invoke(() =>
            {
                EnsureMonitoring();
                lock (_gate)
                {
                    Subscription? previous = _subscriptions.Find(item => ReferenceEquals(item.Callback, callback));
                    if (previous is not null)
                        Remove(previous);
                    result = new Subscription(this, callback);
                    if (prepend)
                        _subscriptions.Insert(0, result);
                    else
                        _subscriptions.Add(result);
                }
            });
            return result!;
        }

        internal void Unsubscribe(Subscription subscription)
        {
            lock (_gate)
                Remove(subscription);
            if (Thread.CurrentThread != _callbackThread)
                subscription.Completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        }

        private void Remove(Subscription subscription)
        {
            subscription.Active = false;
            _subscriptions.Remove(subscription);
            if (!subscription.Executing)
                subscription.Complete();
        }

        // A restarted Network List service leaves the old connection dead for good, so reconnect once.
        private uint Query()
        {
            try
            {
                return _backend.GetConnectivity();
            }
            catch (Exception)
            {
                lock (_gate)
                {
                    _registration = null;
                    _monitoring = false;
                }
                _backend.Reset();
                return _backend.GetConnectivity();
            }
        }

        private void RestoreMonitoring()
        {
            if (!_started || _monitoring)
                return;
            try
            {
                EnsureMonitoring();
            }
            catch (Exception)
            {
                // The caller's query succeeded. The next query tries to register again.
            }
        }

        private void EnsureMonitoring()
        {
            if (_monitoring)
                return;
            uint connectivity = Query();
            object registration = new();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                // Query the baseline before Advise. No initial notification.
                if (!_started)
                    _connected = HasInternet(connectivity);
                if (_callbackThread is null)
                {
                    Thread thread = new(RunCallbacks)
                        { IsBackground = true, Name = nameof(InternetConnectivityMonitor) + " callbacks" };
                    thread.UnsafeStart();
                    _callbackThread = thread;
                }
                _registration = registration;
            }
            // A change missed while the registration was lost still reaches the subscribers.
            if (_started)
                Receive(registration, connectivity);
            try
            {
                _backend.Start(value => Receive(registration, value));
                lock (_gate)
                    _monitoring = _started = true;
            }
            catch
            {
                lock (_gate)
                {
                    _registration = null;
                    if (!_started)
                        _notifications.Clear();
                }
                throw;
            }
        }

        private void Receive(object registration, uint connectivity)
        {
            lock (_gate)
            {
                // An in-flight COM callback can outlive Unadvise and the next Advise.
                if (_stopping || !ReferenceEquals(registration, _registration))
                    return;
                bool connected = HasInternet(connectivity);
                if (_connected == connected)
                    return;
                _connected = connected;
                Notification? notification = _notifications.Find(item => item.Connected == connected);
                if (notification is null)
                {
                    notification = new Notification(connected, ++_nextOrder);
                    _notifications.Add(notification);
                }
                // Two independent one-shot timers: resetting one does not cancel or reorder the other.
                notification.Due = Environment.TickCount64 + 1;
                notification.Pending = true;
                _notify.Set();
            }
        }

        private void Invoke(Action action)
        {
            Request request = new(action);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                if (_failure is not null)
                    throw new InvalidOperationException("The monitor stopped.", _failure);
                if (_thread is null)
                {
                    Thread thread = new(Run) { IsBackground = true, Name = nameof(InternetConnectivityMonitor) };
                    thread.SetApartmentState(ApartmentState.MTA);
                    // A caller's AsyncLocal change handler could query this monitor on the
                    // new COM owner and wait for a request that only that thread can run.
                    thread.UnsafeStart();
                    _thread = thread;
                }
                _requests.Enqueue(request);
                _wake.Set();
            }
            request.Completion.Task.GetAwaiter().GetResult();
        }

        private void Run()
        {
            Exception? failure = null;
            try
            {
                while (true)
                {
                    Request? request;
                    lock (_gate)
                    {
                        if (_stopping)
                            break;
                        _requests.TryDequeue(out request);
                    }
                    if (request is null)
                    {
                        _wake.WaitOne();
                        continue;
                    }
                    try
                    {
                        request.Action();
                        request.Completion.SetResult();
                    }
                    catch (Exception exception)
                    {
                        request.Completion.SetException(exception);
                    }
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                try
                {
                    _backend.Dispose();
                }
                catch (Exception exception)
                {
                    failure ??= exception;
                }
                lock (_gate)
                {
                    _failure = failure;
                    _monitoring = false;
                    if (!_stopping)
                    {
                        _stopping = true;
                        _notify.Set();
                    }
                    foreach (Subscription subscription in _subscriptions)
                    {
                        subscription.Active = false;
                        subscription.Failure = failure;
                        // A running callback completes its subscription when it returns.
                        if (!subscription.Executing)
                            subscription.Complete(failure);
                    }
                    _subscriptions.Clear();
                    _notifications.Clear();
                    while (_requests.TryDequeue(out Request? request))
                        request.Completion.TrySetException(failure ?? new ObjectDisposedException(nameof(Monitor)));
                    _wake.Dispose();
                }
            }
        }

        private void RunCallbacks()
        {
            while (true)
            {
                Notification? notification;
                int wait = Timeout.Infinite;
                lock (_gate)
                {
                    if (_stopping)
                    {
                        // Nothing signals this event after the stop.
                        _notify.Dispose();
                        return;
                    }
                    long now = Environment.TickCount64;
                    notification = TakeDue(now);
                    if (notification is null && _notifications.Count != 0)
                        wait = (int)Math.Clamp(_notifications.Min(item => item.Due) - now, 1, int.MaxValue);
                }
                if (notification is null)
                    _notify.WaitOne(wait);
                else
                    Dispatch(notification);
            }
        }

        private Notification? TakeDue(long now)
        {
            Notification? notification = _notifications.Find(item =>
                item.Order > _cursor && item.Pending && item.Due <= now);
            if (notification is null)
            {
                _cursor = 0;
                notification = _notifications.Find(item => item.Pending && item.Due <= now);
            }
            if (notification is not null)
            {
                _cursor = notification.Order;
                notification.Pending = false;
            }
            return notification;
        }

        private void Dispatch(Notification notification)
        {
            int index = 0;
            while (true)
            {
                Subscription subscription;
                lock (_gate)
                {
                    if (_stopping || index >= _subscriptions.Count)
                        break;
                    // Enumerate the live list by index. Removal/repositioning can skip or revisit entries.
                    subscription = _subscriptions[index++];
                    subscription.Executing = true;
                }
                Exception? failure = null;
                try
                {
                    subscription.Callback(notification.Connected);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
                lock (_gate)
                {
                    subscription.Executing = false;
                    if (failure is not null)
                    {
                        // Failure isolation is intentional: continue with the next remaining subscriber.
                        int removedIndex = _subscriptions.IndexOf(subscription);
                        if (removedIndex >= 0)
                        {
                            _subscriptions.RemoveAt(removedIndex);
                            if (removedIndex < index)
                                index--;
                        }
                        subscription.Active = false;
                        subscription.Complete(failure);
                    }
                    else if (!subscription.Active)
                        subscription.Complete(subscription.Failure);
                }
            }
            lock (_gate)
            {
                // A bound one-shot timer is deleted after return unless it was re-armed while running.
                if (!notification.Pending)
                    _notifications.Remove(notification);
            }
        }

        // Best-effort exit cleanup stays on the COM owner thread. A running callback gets the rest of
        // the time; process exit must not wait indefinitely for user code.
        internal void StopForProcessExit()
        {
            long start = Environment.TickCount64;
            RequestStop();
            _thread?.Join(ProcessExitWaitMilliseconds);
            if (Thread.CurrentThread != _callbackThread)
                _callbackThread?.Join((int)Math.Max(0, ProcessExitWaitMilliseconds - (Environment.TickCount64 - start)));
        }

        public void Dispose()
        {
            RequestStop();
            _thread?.Join();
            if (Thread.CurrentThread != _callbackThread)
                _callbackThread?.Join();
        }

        private void RequestStop()
        {
            lock (_gate)
            {
                if (_stopping)
                    return;
                _stopping = true;
                if (_thread is null)
                    _wake.Dispose();
                else
                    _wake.Set();
                if (_callbackThread is null)
                    _notify.Dispose();
                else
                    _notify.Set();
            }
        }

        internal static bool HasInternet(uint connectivity) => (connectivity & 0x440) != 0;

        private sealed class Request(Action action)
        {
            internal Action Action { get; } = action;
            internal TaskCompletionSource Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class Notification(bool connected, long order)
        {
            internal bool Connected { get; } = connected;
            internal long Order { get; } = order;
            internal long Due { get; set; }
            internal bool Pending { get; set; }
        }
    }
}
