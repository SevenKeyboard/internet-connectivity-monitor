//==============================================================
// InternetConnectivityMonitor — Internet connect/disconnect event monitor (NLM events + connectivity query)
//
// GitHub: https://github.com/SevenKeyboard/internet-connectivity-monitor
// Author: SevenKeyboard Ltd. (2026)
// License: MIT License
//
// Documentation / References:
//   https://learn.microsoft.com/windows/win32/api/netlistmgr/nn-netlistmgr-inetworklistmanagerevents
//   https://learn.microsoft.com/windows/win32/api/ocidl/nn-ocidl-iconnectionpoint
//==============================================================

namespace SevenKeyboard;

public static partial class InternetConnectivityMonitor
{
    private static readonly Monitor Shared = new(new NlmBackend());

    static InternetConnectivityMonitor() =>
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Shared.StopForProcessExit();

    /// <summary>Queries NLM; false means the query failed, not that the machine is offline.</summary>
    /// <remarks>Only IPv4/IPv6 Internet bits count. A fresh query neither starts monitoring nor
    /// updates the cache. A cached query starts the shared, process-lifetime monitor if necessary.</remarks>
    public static bool TryGet(out bool connected, bool useCache = false) =>
        Shared.TryGet(out connected, useCache);

    /// <summary>Starts monitoring and registers a callback without an initial notification.</summary>
    /// <remarks>
    /// Startup errors throw. Callbacks run sequentially on a background thread and may begin before
    /// this method returns. Reusing the same delegate object replaces and repositions its registration;
    /// the previous handle cannot remove the replacement. Prepend inserts before existing callbacks.
    /// Disposing the last subscription leaves the shared monitor and cache running.
    /// </remarks>
    public static Subscription Subscribe(Action<bool> callback, bool prepend = false)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Shared.Subscribe(callback, prepend);
    }

    public sealed class Subscription : IDisposable
    {
        private readonly Monitor _owner;
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Subscription(Monitor owner, Action<bool> callback)
        {
            _owner = owner;
            Callback = callback;
        }

        internal Action<bool> Callback { get; }
        internal bool Active { get; set; } = true;
        internal bool Executing { get; set; }
        internal Exception? Failure { get; set; }

        /// <summary>Completes after removal and any running callback; faults if that callback throws.</summary>
        /// <remarks>An uncaught callback exception ends only this subscription. Do not wait for
        /// Completion inside its callback: completion follows callback return.</remarks>
        public Task Completion => _completion.Task;

        internal void Complete(Exception? failure = null)
        {
            if (failure is null)
                _completion.TrySetResult();
            else
                _completion.TrySetException(failure);
        }

        /// <summary>Removes this subscription and waits for its running callback, except on the dispatcher.</summary>
        /// <remarks>Repeatable; does not rethrow callback errors. From a callback, removal is immediate
        /// and completion follows callback return. Do not block a callback on a thread calling Dispose.</remarks>
        public void Dispose() => _owner.Unsubscribe(this);
    }
}
