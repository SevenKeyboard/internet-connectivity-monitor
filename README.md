# internet-connectivity-monitor
Shared Internet connectivity queries and notifications for .NET 10 on Windows 10+ (x64/x86).

```csharp
using SevenKeyboard;

if (InternetConnectivityMonitor.TryGet(out bool connected))
    Console.WriteLine(connected);

using var subscription = InternetConnectivityMonitor.Subscribe(Console.WriteLine);
Console.ReadLine();
subscription.Dispose();
await subscription.Completion;
```

`TryGet` returns false if the query fails. Fresh queries do not start monitoring or update
the cache. `TryGet(out connected, useCache: true)` and `Subscribe` start one shared static
monitor, which stays active until process exit, even after the last subscription is disposed.

The shared monitor and callback threads do not inherit the first caller's execution context.
Subscription startup errors throw. An uncaught callback exception ends only that subscription
and faults its `Completion`. Dispose when finished; completion follows any running callback's return.
