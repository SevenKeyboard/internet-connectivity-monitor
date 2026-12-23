using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace SevenKeyboard;

public static partial class InternetConnectivityMonitor
{
    internal sealed unsafe partial class NlmBackend : IBackend
    {
        private static readonly Guid ClassId = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
        private static readonly Guid ManagerId = new("DCB00000-570F-4A9B-8D69-199FDBA5723B");
        private static readonly Guid ContainerId = new("B196B284-BAB4-101A-B69C-00AA00341D07");
        private static readonly Guid EventsId = new("DCB00001-570F-4A9B-8D69-199FDBA5723B");
        private static readonly StrategyBasedComWrappers Wrappers = new();
        private nint _manager;
        private nint _connectionPoint;
        private uint _cookie;
        private bool _comInitialized;
        private NlmEventSink? _sink;

        public uint GetConnectivity()
        {
            Initialize();
            uint connectivity = 0;
            // INetworkListManager derives from IDispatch; GetConnectivity is slot 13, not slot 6.
            int result = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Method(_manager, 13))(_manager, &connectivity);
            Marshal.ThrowExceptionForHR(result);
            return connectivity;
        }

        private void Initialize()
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10))
                throw new PlatformNotSupportedException();
            if (!_comInitialized)
            {
                Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0));
                _comInitialized = true; // S_FALSE also requires a matching CoUninitialize.
            }
            if (_manager == 0)
            {
                Guid classId = ClassId;
                Guid managerId = ManagerId;
                // Match COM activation of the system Network List Manager, without automation/RCWs.
                Marshal.ThrowExceptionForHR(CoCreateInstance(in classId, 0, 0x17, in managerId, out _manager));
            }
        }

        public void Start(Action<uint> changed)
        {
            Initialize();
            nint container = 0;
            nint connectionPoint = 0;
            nint sinkPointer = 0;
            uint cookie = 0;
            try
            {
                Guid containerId = ContainerId;
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_manager, in containerId, out container));
                Guid eventsId = EventsId;
                Marshal.ThrowExceptionForHR(
                    ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(container, 4))(
                        container, &eventsId, &connectionPoint));
                NlmEventSink sink = new(changed);
                sinkPointer = Wrappers.GetOrCreateComInterfaceForObject(sink, CreateComInterfaceFlags.None);
                Marshal.ThrowExceptionForHR(
                    ((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)Method(connectionPoint, 5))(
                        connectionPoint, sinkPointer, &cookie));
                if (cookie == 0)
                    throw new COMException("NLM returned an invalid subscription cookie.", unchecked((int)0x8000FFFF));
                _connectionPoint = connectionPoint;
                _cookie = cookie;
                _sink = sink;
                connectionPoint = 0;
            }
            finally
            {
                if (sinkPointer != 0)
                    Marshal.Release(sinkPointer);
                if (connectionPoint != 0)
                    Marshal.Release(connectionPoint);
                if (container != 0)
                    Marshal.Release(container);
            }
        }

        // The result is ignored: Unadvise fails when the service behind the connection is gone.
        public void Reset() => _ = Release();

        public void Dispose()
        {
            int result = Release();
            if (_comInitialized)
                CoUninitialize();
            _comInitialized = false;
            Marshal.ThrowExceptionForHR(result);
        }

        private int Release()
        {
            int result = 0;
            if (_connectionPoint != 0)
            {
                result = ((delegate* unmanaged[Stdcall]<nint, uint, int>)Method(_connectionPoint, 6))(
                    _connectionPoint, _cookie);
                Marshal.Release(_connectionPoint);
            }
            _connectionPoint = 0;
            _cookie = 0;
            _sink = null;
            if (_manager != 0)
                Marshal.Release(_manager);
            _manager = 0;
            return result;
        }

        private static nint Method(nint instance, int index) => (*(nint**)instance)[index];

        [LibraryImport("ole32.dll")]
        private static partial int CoInitializeEx(nint reserved, uint apartment);

        [LibraryImport("ole32.dll")]
        private static partial void CoUninitialize();

        [LibraryImport("ole32.dll")]
        private static partial int CoCreateInstance(in Guid classId, nint outer, uint context,
            in Guid interfaceId, out nint instance);
    }
}

[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("DCB00001-570F-4A9B-8D69-199FDBA5723B")]
internal partial interface INlmEvents
{
    [PreserveSig]
    int ConnectivityChanged(uint connectivity);
}

[GeneratedComClass]
internal sealed partial class NlmEventSink(Action<uint> changed) : INlmEvents
{
    public int ConnectivityChanged(uint connectivity)
    {
        try
        {
            changed(connectivity);
            return 0;
        }
        catch (Exception exception)
        {
            return exception.HResult;
        }
    }
}
