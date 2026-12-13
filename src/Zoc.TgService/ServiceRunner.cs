using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Zoc.TgService;

internal static class ServiceRunner
{
    public const string ServiceName = "ZocTelegramProxy";

    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceControlInterrogate = 0x00000004;
    private const uint ServiceControlShutdown = 0x00000005;

    private static ServiceMainFunction? _serviceMain;
    private static ServiceControlHandler? _handler;
    private static IntPtr _statusHandle;
    private static ManualResetEvent _stopEvent = new(false);
    private static ProxyHost? _host;
    private static string _configPath = string.Empty;
    private static uint _currentState = ServiceStopped;
    private static uint _checkpoint;

    public static int Run(string configPath)
    {
        _configPath = configPath;
        _serviceMain = ServiceMain;
        var table = new ServiceTableEntry[2];
        table[0] = new ServiceTableEntry
        {
            ServiceName = ServiceName,
            ServiceProc = _serviceMain,
        };

        if (!StartServiceCtrlDispatcher(table))
        {
            var error = Marshal.GetLastWin32Error();
            FallbackLog("StartServiceCtrlDispatcher failed: " + new Win32Exception(error).Message);
            return error;
        }

        return 0;
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        _handler = Handler;
        _statusHandle = RegisterServiceCtrlHandlerEx(ServiceName, _handler, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            FallbackLog("RegisterServiceCtrlHandlerEx failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
            return;
        }

        SetStatus(ServiceStartPending, waitHint: 30000);
        try
        {
            var config = ServiceConfig.Load(_configPath);
            _host = new ProxyHost(config);
            _stopEvent.Reset();
            using var cancellation = new CancellationTokenSource();
            var thread = new Thread(() => _host.Run(cancellation.Token))
            {
                IsBackground = true,
                Name = "TgProxyHost",
            };
            thread.Start();

            SetStatus(ServiceRunning);
            _stopEvent.WaitOne();
            SetStatus(ServiceStopPending, waitHint: 30000);
            cancellation.Cancel();
            _host.Stop();
            thread.Join(8000);
            SetStatus(ServiceStopped);
        }
        catch (Exception ex)
        {
            FallbackLog("Service failed: " + ex);
            SetStatus(ServiceStopped, exitCode: 1066);
        }
    }

    private static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                SetStatus(ServiceStopPending, waitHint: 30000);
                _stopEvent.Set();
                return 0;
            case ServiceControlInterrogate:
                SetStatus(_currentState);
                return 0;
            default:
                return 0;
        }
    }

    private static void SetStatus(uint state, uint exitCode = 0, uint waitHint = 0)
    {
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        _currentState = state;
        if (state is ServiceRunning or ServiceStartPending or ServiceStopPending)
        {
            _checkpoint++;
        }

        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == ServiceRunning
                ? ServiceAcceptStop | ServiceAcceptShutdown
                : 0,
            Win32ExitCode = exitCode,
            ServiceSpecificExitCode = 0,
            CheckPoint = _checkpoint,
            WaitHint = waitHint,
        };

        SetServiceStatus(_statusHandle, ref status);
    }

    private static void FallbackLog(string message)
    {
        try
        {
            var directory = string.IsNullOrWhiteSpace(_configPath)
                ? AppContext.BaseDirectory
                : Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory;
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "tgservice-host.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch (Exception)
        {
            // Нечего больше делать.
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainFunction(int argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ServiceControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? ServiceName;

        [MarshalAs(UnmanagedType.FunctionPtr)]
        public ServiceMainFunction? ServiceProc;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(
        string serviceName,
        ServiceControlHandler handler,
        IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcher([In] ServiceTableEntry[] serviceTable);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus status);
}
