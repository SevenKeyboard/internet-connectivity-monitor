using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using SevenKeyboard;
using Monitor = SevenKeyboard.InternetConnectivityMonitor.Monitor;
using Subscription = SevenKeyboard.InternetConnectivityMonitor.Subscription;

internal static class Program
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static int Main()
    {
        try
        {
            QueryAndStartup();
            InitializationFailure();
            RegistrationOrder();
            FailureIsolation();
            ReplaceWhileExecuting();
            DisposalAndCache();
            ProcessExitIdleStop();
            ProcessExitBlockedCallback();
            ProcessExitOnWorker();
            Coalescing();
            LiveEnumeration();
            NativeSinkAbi();
            RealNlm();
            Console.WriteLine($"PASS: all monitor contracts ({RuntimeInformation.ProcessArchitecture}).");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static void QueryAndStartup()
    {
        foreach (uint bits in new uint[] { 0, 1, 2, 0x10, 0x20, 0x100, 0x200, 0x333 })
            Check(!Monitor.HasInternet(bits), $"Non-Internet flags accepted: {bits:X}.");
        foreach (uint bits in new uint[] { 0x40, 0x400, 0x440, 0x773 })
            Check(Monitor.HasInternet(bits), $"Internet flags rejected: {bits:X}.");

        FakeBackend backend = new() { Current = 0x40 };
        using Monitor monitor = new(backend);
        Check(monitor.TryGet(out bool connected) && connected, "Fresh IPv4 query failed.");
        Check(backend.Starts == 0, "Fresh query started monitoring.");
        backend.Current = 0;
        Check(monitor.TryGet(out connected, true) && !connected, "Cached initialization failed.");
        Check(backend.Starts == 1, "Cached query did not start monitoring.");
        ConcurrentQueue<bool> values = new();
        using Subscription subscription = monitor.Subscribe(values.Enqueue);
        Thread.Sleep(30);
        Check(values.IsEmpty, "Synthetic initial notification.");

        backend.Current = 0x400;
        Check(monitor.TryGet(out connected) && connected, "Fresh IPv6 query failed.");
        Check(monitor.TryGet(out connected, true) && !connected, "Fresh query overwrote the cache.");
        backend.Emit(0x40);
        Until(() => values.Count == 1, "IPv4 transition missing.");
        backend.Emit(0x400);
        backend.Emit(0x440);
        Thread.Sleep(30);
        Check(values.Count == 1, "IPv4/IPv6 flags generated duplicate online notifications.");
        backend.Emit(0x20);
        Until(() => values.Count == 2, "Offline transition missing.");
        Check(values.ToArray().SequenceEqual(new[] { true, false }), "Wrong Boolean transitions.");
        subscription.Dispose();
        backend.Emit(0x400);
        Check(monitor.TryGet(out connected, true) && connected, "Last disposal stopped the cache.");
        Check(backend.Stops == 0, "Last disposal stopped NLM.");

        FakeBackend racing = new();
        racing.OnStart = () => racing.Current = 0x40;
        using Monitor baseline = new(racing);
        Check(baseline.TryGet(out connected, true) && !connected, "Query-before-Advise baseline changed.");
        Check(baseline.TryGet(out connected) && connected, "Fresh query did not expose the startup gap.");
        Console.WriteLine("PASS: bitmask, lazy startup, no initial callback, fresh/cache separation, persistent watch.");
    }

    private static void InitializationFailure()
    {
        FakeBackend backend = new() { QueryFailure = Failure("query") };
        using Monitor monitor = new(backend);
        Check(!monitor.TryGet(out bool connected) && !connected, "Query failure masqueraded as offline success.");
        Check(backend.Starts == 0, "Failed fresh query started monitoring.");
        backend.QueryFailure = null;
        backend.Current = 0x40;
        backend.StartFailure = Failure("advise");
        Check(!monitor.TryGet(out connected, true) && !connected, "Failed startup exposed a successful cache.");
        Action<bool> callback = _ => { };
        try
        {
            monitor.Subscribe(callback);
            throw new InvalidOperationException("Subscribe suppressed its startup failure.");
        }
        catch (COMException exception)
        {
            Check(ReferenceEquals(exception, backend.StartFailure), "Subscribe lost the native failure.");
        }
        backend.StartFailure = null;
        using Subscription subscription = monitor.Subscribe(callback);
        Check(monitor.TryGet(out connected, true) && connected, "Startup failure poisoned later retries.");
        Check(backend.Starts == 3, "Unexpected startup retry count.");
        Console.WriteLine("PASS: query/startup failures remain distinct and retryable.");
    }

    private static void RegistrationOrder()
    {
        FakeBackend backend = new();
        using Monitor monitor = new(backend);
        ConcurrentQueue<string> calls = new();
        Action<bool> a = _ => calls.Enqueue("A");
        Action<bool> b = _ => calls.Enqueue("B");
        Action<bool> c = _ => calls.Enqueue("C");
        using Subscription firstA = monitor.Subscribe(a);
        using Subscription firstB = monitor.Subscribe(b);
        using Subscription secondA = monitor.Subscribe(a);
        firstA.Completion.GetAwaiter().GetResult();
        firstA.Dispose();
        using Subscription firstC = monitor.Subscribe(c, true);
        backend.Emit(0x40);
        Until(() => calls.Count == 3, "Reordered callbacks missing.");
        Check(calls.ToArray().SequenceEqual(new[] { "C", "B", "A" }), "Append replacement or prepend order changed.");
        using Subscription thirdA = monitor.Subscribe(a, true);
        secondA.Completion.GetAwaiter().GetResult();
        secondA.Dispose();
        while (calls.TryDequeue(out _)) { }
        backend.Emit(0);
        Until(() => calls.Count == 3, "Prepend replacement missing.");
        Check(calls.ToArray().SequenceEqual(new[] { "A", "C", "B" }), "Old disposal removed the replacement.");
        Console.WriteLine("PASS: duplicate replacement, prepend/append order, obsolete handle disposal.");
    }

    private static void FailureIsolation()
    {
        FakeBackend backend = new();
        using Monitor monitor = new(backend);
        Exception expected = new InvalidOperationException("Expected subscriber failure.");
        int calls = 0;
        using Subscription bad = monitor.Subscribe(_ => throw expected);
        using Subscription good = monitor.Subscribe(_ => Interlocked.Increment(ref calls));
        backend.Emit(0x400);
        Check(ReferenceEquals(Fault(bad.Completion), expected), "Callback exception was lost.");
        Until(() => Volatile.Read(ref calls) == 1, "Failing callback prevented the next callback.");
        Check(monitor.TryGet(out bool connected, true) && connected, "Subscriber failure stopped the cache.");
        bad.Dispose();
        backend.Emit(0);
        Until(() => Volatile.Read(ref calls) == 2, "Other subscription stopped after a failure.");
        Check(!good.Completion.IsCompleted, "Other subscription completed unexpectedly.");
        Console.WriteLine("PASS: subscriber exceptions are isolated and observable.");
    }

    private static void ReplaceWhileExecuting()
    {
        FakeBackend backend = new();
        using Monitor monitor = new(backend);
        Subscription? replacement = null;
        int calls = 0;
        Exception expected = new InvalidOperationException("Old generation failed.");
        Action<bool>? callback = null;
        callback = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                replacement = monitor.Subscribe(callback!);
                throw expected;
            }
        };
        using Subscription original = monitor.Subscribe(callback);
        backend.Emit(0x40);
        Check(ReferenceEquals(Fault(original.Completion), expected), "Old callback generation did not fault.");
        original.Dispose();
        Check(replacement is not null && !replacement.Completion.IsCompleted, "Old failure terminated its replacement.");
        backend.Emit(0);
        Until(() => Volatile.Read(ref calls) == 2, "Replacement did not receive a later notification.");
        replacement!.Dispose();
        replacement.Completion.GetAwaiter().GetResult();
        Console.WriteLine("PASS: replacement survives its predecessor's exception and disposal.");
    }

    private static void DisposalAndCache()
    {
        FakeBackend backend = new();
        using Monitor monitor = new(backend);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        int active = 0;
        int maximum = 0;
        Subscription subscription = monitor.Subscribe(_ =>
        {
            int current = Interlocked.Increment(ref active);
            maximum = Math.Max(maximum, current);
            entered.Set();
            Check(release.Wait(Timeout), "Blocked callback timed out.");
            Interlocked.Decrement(ref active);
        });
        backend.Emit(0x40);
        Check(entered.Wait(Timeout), "Callback did not start.");
        Task removal = Task.Run(subscription.Dispose);
        try
        {
            Check(!removal.Wait(50), "External Dispose returned while the callback was running.");
            backend.Emit(0);
            Task<bool> cached = Task.Run(() => monitor.TryGet(out bool value, true) && !value);
            Check(cached.Wait(Timeout) && cached.Result, "Cache update waited for subscriber completion.");
            Check(!subscription.Completion.IsCompleted, "Completion preceded callback return.");
        }
        finally
        {
            release.Set();
        }
        Check(removal.Wait(Timeout), "Dispose did not complete.");
        subscription.Dispose();
        subscription.Completion.GetAwaiter().GetResult();
        Check(maximum == 1, "Callbacks overlapped.");

        // Isolate this scenario: the prior monitor can still have a delayed false notification.
        FakeBackend selfBackend = new();
        using Monitor selfMonitor = new(selfBackend);
        Subscription? self = null;
        using ManualResetEventSlim selfReturned = new();
        self = selfMonitor.Subscribe(_ =>
        {
            self!.Dispose();
            Check(!self.Completion.IsCompleted, "Self-disposal completed before callback return.");
            selfReturned.Set();
        });
        selfBackend.Emit(0x40);
        Check(selfReturned.Wait(Timeout), "Self-disposal deadlocked.");
        self.Completion.WaitAsync(Timeout).GetAwaiter().GetResult();
        Console.WriteLine("PASS: immediate cache updates, sequential dispatch, external/self/repeated disposal.");
    }

    private static void ProcessExitIdleStop()
    {
        FakeBackend backend = new();
        using Monitor monitor = new(backend);
        using Subscription subscription = monitor.Subscribe(_ => { });
        monitor.StopForProcessExit();
        Check(backend.Stops == 1, "Idle exit stop did not dispose the backend.");
        Check(backend.DisposeThreadId == backend.OwnerThreadId, "Exit cleanup left the COM owner thread.");
        subscription.Completion.GetAwaiter().GetResult();
        Check(!monitor.TryGet(out _, true), "Exit stop left the cache accessible.");
        monitor.StopForProcessExit();
        monitor.Dispose();
        Check(backend.Stops == 1, "Repeated exit stop disposed the backend twice.");
        Console.WriteLine("PASS: idle process-exit stop cleans up once on the owner thread.");
    }

    private static void ProcessExitBlockedCallback()
    {
        FakeBackend backend = new();
        using Monitor monitor = new(backend);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        using Subscription subscription = monitor.Subscribe(_ =>
        {
            entered.Set();
            Check(release.Wait(Timeout), "Exit-stop callback release timed out.");
        });
        backend.Emit(0x40);
        Task? disposal = null;
        try
        {
            Check(entered.Wait(Timeout), "Exit-stop callback did not start.");
            Task<TimeSpan> exitStop = Task.Run(() =>
            {
                Stopwatch timer = Stopwatch.StartNew();
                monitor.StopForProcessExit();
                return timer.Elapsed;
            });
            Check(exitStop.Wait(TimeSpan.FromSeconds(3)), "Exit stop waited indefinitely for a callback.");
            // Allow scheduling overhead beyond the one-second join budget.
            Check(exitStop.Result < TimeSpan.FromSeconds(2), "Exit stop exceeded its bounded wait.");
            Check(backend.Stops == 0, "Exit stop disposed the backend while its owner was in a callback.");
            Check(!subscription.Completion.IsCompleted, "Exit stop completed before the callback returned.");
            disposal = Task.Run(monitor.Dispose);
            Check(!disposal.Wait(50), "Explicit Dispose stopped waiting for the owner worker.");
        }
        finally
        {
            release.Set();
        }
        Check(disposal!.Wait(Timeout), "Explicit cleanup did not finish after callback release.");
        subscription.Completion.GetAwaiter().GetResult();
        Check(backend.Stops == 1, "Backend was not cleaned up after callback release.");
        Check(backend.DisposeThreadId == backend.OwnerThreadId, "Delayed cleanup left the COM owner thread.");
        Console.WriteLine("PASS: blocked callback bounds exit wait; explicit Dispose waits and owner cleanup follows release.");
    }

    private static void ProcessExitOnWorker()
    {
        FakeBackend backend = new();
        Monitor monitor = new(backend);
        using ManualResetEventSlim returned = new();
        TimeSpan elapsed = TimeSpan.Zero;
        Subscription subscription = monitor.Subscribe(_ =>
        {
            Stopwatch timer = Stopwatch.StartNew();
            monitor.StopForProcessExit();
            elapsed = timer.Elapsed;
            returned.Set();
        });
        backend.Emit(0x40);
        // Do not join the worker on a failing assertion: this test must detect a self-join deadlock.
        Check(returned.Wait(TimeSpan.FromSeconds(3)), "Exit stop deadlocked on its own worker.");
        Check(elapsed < TimeSpan.FromMilliseconds(750), "Exit stop waited for its own worker.");
        subscription.Completion.WaitAsync(Timeout).GetAwaiter().GetResult();
        monitor.Dispose();
        subscription.Dispose();
        Check(backend.Stops == 1, "Worker exit stop did not clean up.");
        Check(backend.DisposeThreadId == backend.OwnerThreadId, "Worker exit cleanup changed threads.");
        Console.WriteLine("PASS: process-exit stop on the owner worker returns without self-joining.");
    }

    private static void Coalescing()
    {
        FakeBackend backend = new();
        using Monitor monitor = new(backend);
        ConcurrentQueue<bool> values = new();
        using Subscription subscription = monitor.Subscribe(values.Enqueue);

        // Block the worker inside a fresh query while native notifications still update the cache.
        backend.QueryEntered = new ManualResetEventSlim();
        backend.QueryRelease = new ManualResetEventSlim();
        Task query = Task.Run(() => Check(monitor.TryGet(out _), "Blocking fresh query failed."));
        Check(backend.QueryEntered.Wait(Timeout), "Query did not block.");
        try
        {
            backend.Emit(0x40);
            backend.Emit(0);
            backend.Emit(0x400);
            Check(monitor.TryGet(out bool connected, true) && connected, "Burst did not immediately update cache.");
            Thread.Sleep(20);
        }
        finally
        {
            backend.QueryRelease.Set();
        }
        Check(query.Wait(Timeout), "Query did not resume.");
        Until(() => values.Count == 2, "Both independently pending states were not delivered.");
        Check(values.ToArray().SequenceEqual(new[] { true, false }), "Pending states lost their creation order.");
        Check(monitor.TryGet(out bool current, true) && current, "Delayed false overwrote the current true cache.");
        Thread.Sleep(30);
        Check(values.Count == 2, "Repeated true did not coalesce.");
        backend.QueryEntered.Dispose();
        backend.QueryRelease.Dispose();
        backend.QueryEntered = null;
        backend.QueryRelease = null;

        // One-shot records disappear after dispatch, so a later burst has a new creation order.
        while (values.TryDequeue(out _)) { }
        backend.QueryEntered = new ManualResetEventSlim();
        backend.QueryRelease = new ManualResetEventSlim();
        query = Task.Run(() => Check(monitor.TryGet(out _), "Second blocking query failed."));
        Check(backend.QueryEntered.Wait(Timeout), "Second query did not block.");
        try
        {
            backend.Emit(0);
            backend.Emit(0x40);
            backend.Emit(0);
            Thread.Sleep(20);
        }
        finally
        {
            backend.QueryRelease.Set();
        }
        Check(query.Wait(Timeout), "Second query did not resume.");
        Until(() => values.Count == 2, "Second burst missing.");
        Check(values.ToArray().SequenceEqual(new[] { false, true }), "Completed timers retained stale creation order.");
        backend.QueryEntered.Dispose();
        backend.QueryRelease.Dispose();
        backend.QueryEntered = null;
        backend.QueryRelease = null;
        Console.WriteLine("PASS: per-state delay/coalescing, creation order, cache independent of delayed payload.");
    }

    private static void LiveEnumeration()
    {
        FakeBackend backend = new();
        using Monitor monitor = new(backend);
        ConcurrentQueue<string> calls = new();
        Subscription? first = null;
        first = monitor.Subscribe(_ =>
        {
            calls.Enqueue("A");
            first!.Dispose();
        });
        using Subscription second = monitor.Subscribe(_ => calls.Enqueue("B"));
        using Subscription third = monitor.Subscribe(_ => calls.Enqueue("C"));
        backend.Emit(0x40);
        Until(() => calls.Count == 2, "Live-list callbacks missing.");
        Check(calls.ToArray().SequenceEqual(new[] { "A", "C" }), "AHK live-array removal behavior changed.");
        first.Completion.WaitAsync(Timeout).GetAwaiter().GetResult();
        Console.WriteLine("PASS: original live-array callback iteration.");
    }

    private static unsafe void NativeSinkAbi()
    {
        uint observed = 0;
        StrategyBasedComWrappers wrappers = new();
        nint unknown = wrappers.GetOrCreateComInterfaceForObject(new NlmEventSink(value => observed = value),
            CreateComInterfaceFlags.None);
        nint events = 0;
        try
        {
            Guid eventId = new("DCB00001-570F-4A9B-8D69-199FDBA5723B");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in eventId, out events));
            Guid unsupported = new("11111111-1111-1111-1111-111111111111");
            int result = Marshal.QueryInterface(events, in unsupported, out nint missing);
            Check(result == unchecked((int)0x80004002) && missing == 0, "Sink QueryInterface accepted an unknown IID.");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            nint* table = *(nint**)events;
            result = ((delegate* unmanaged[Stdcall]<nint, uint, int>)table[3])(events, 0x440);
            Check(result == 0 && observed == 0x440, "Native event ABI or lifetime is incorrect.");
        }
        finally
        {
            if (events != 0)
                Marshal.Release(events);
            Marshal.Release(unknown);
        }
        Console.WriteLine("PASS: generated sink QueryInterface/refcount/lifetime and native event ABI.");
    }

    private static void RealNlm()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Monitor monitor = new(new InternetConnectivityMonitor.NlmBackend());
            try
            {
                Check(monitor.TryGet(out bool connected), "Real NLM fresh query failed.");
                using Subscription subscription = monitor.Subscribe(_ => { });
                Check(monitor.TryGet(out _, true), "Real NLM cached query failed.");
                subscription.Dispose();
                subscription.Completion.GetAwaiter().GetResult();
                Console.WriteLine($"PASS: read-only NLM query/Advise/subscription disposal, Internet={connected}.");
            }
            finally
            {
                monitor.Dispose();
            }
            Check(monitor.Failure is null, "Real NLM Unadvise/release failed.");
        }
        Check(InternetConnectivityMonitor.TryGet(out _), "Public shared query failed.");
        using Subscription shared = InternetConnectivityMonitor.Subscribe(_ => { });
        shared.Dispose();
        Check(InternetConnectivityMonitor.TryGet(out _, true), "Public shared cache stopped after disposal.");
        Console.WriteLine("PASS: real NLM Unadvise/release and public static API.");
    }

    private static COMException Failure(string operation) =>
        new($"Expected {operation} failure.", unchecked((int)0x80004005));

    private static Exception Fault(Task completion)
    {
        try
        {
            completion.WaitAsync(Timeout).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is not TimeoutException)
        {
            return exception;
        }
        throw new InvalidOperationException("Expected a faulted completion.");
    }

    private static void Until(Func<bool> condition, string failure) =>
        Check(SpinWait.SpinUntil(condition, Timeout), failure);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class FakeBackend : InternetConnectivityMonitor.IBackend
    {
        internal uint Current;
        internal int Starts;
        internal int Stops;
        internal int OwnerThreadId;
        internal int DisposeThreadId;
        internal Exception? QueryFailure;
        internal Exception? StartFailure;
        internal Action? OnStart;
        internal ManualResetEventSlim? QueryEntered;
        internal ManualResetEventSlim? QueryRelease;
        private Action<uint>? _changed;

        public uint GetConnectivity()
        {
            OwnerThreadId = Environment.CurrentManagedThreadId;
            if (QueryFailure is not null)
                throw QueryFailure;
            QueryEntered?.Set();
            if (QueryRelease is not null)
                Check(QueryRelease.Wait(Timeout), "Fake query release timed out.");
            return Current;
        }

        public void Start(Action<uint> changed)
        {
            Starts++;
            if (StartFailure is not null)
                throw StartFailure;
            _changed = changed;
            OnStart?.Invoke();
        }

        internal void Emit(uint connectivity)
        {
            Current = connectivity;
            _changed?.Invoke(connectivity);
        }

        public void Dispose()
        {
            DisposeThreadId = Environment.CurrentManagedThreadId;
            Stops++;
            _changed = null;
        }
    }
}
