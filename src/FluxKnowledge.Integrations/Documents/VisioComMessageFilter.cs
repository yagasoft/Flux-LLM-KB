using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FluxKnowledge.Integrations.Documents;

/// <summary>Retries only COM calls that Visio rejected before processing them, on the dedicated STA.</summary>
internal sealed class VisioComMessageFilter(CancellationToken cancellationToken, Func<bool>? mayRetry)
    : IVisioOleMessageFilter, IDisposable
{
    private const uint ServerCallRejected = 1;
    private const uint ServerCallRetryLater = 2;
    private const int RetryDelayMilliseconds = 150;
    private const uint RejectedCallBudgetMilliseconds = 3000;
    private IVisioOleMessageFilter? _previous;
    private bool _disposed;

    [SupportedOSPlatform("windows")]
    internal static VisioComMessageFilter Register(CancellationToken cancellationToken, Func<bool>? mayRetry = null)
    {
        const uint apartmentThreaded = 2;
        Marshal.ThrowExceptionForHR(CoInitializeEx(IntPtr.Zero, apartmentThreaded));
        try
        {
            var filter = new VisioComMessageFilter(cancellationToken, mayRetry);
            filter._previous = SetMessageFilter(filter);
            return filter;
        }
        catch
        {
            CoUninitialize();
            throw;
        }
    }

    public int HandleInComingCall(uint callType, IntPtr caller, uint elapsedMilliseconds, IntPtr interfaceInfo) => 0;

    public int RetryRejectedCall(IntPtr callee, uint elapsedMilliseconds, uint rejection) =>
        RetryDelayForRejectedCall(elapsedMilliseconds, rejection,
            !cancellationToken.IsCancellationRequested && (mayRetry?.Invoke() ?? true));

    public int MessagePending(IntPtr callee, uint elapsedMilliseconds, uint pendingType) => 2; // PENDINGMSG_WAITDEFPROCESS

    internal static int RetryDelayForRejectedCall(uint elapsedMilliseconds, uint rejection, bool canRetry) =>
        canRetry && (rejection is ServerCallRejected or ServerCallRetryLater) &&
        elapsedMilliseconds <= RejectedCallBudgetMilliseconds - RetryDelayMilliseconds ? RetryDelayMilliseconds : -1;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { SetMessageFilter(_previous); }
        finally { CoUninitialize(); }
    }

    private static IVisioOleMessageFilter? SetMessageFilter(IVisioOleMessageFilter? filter)
    {
        var result = CoRegisterMessageFilter(filter, out var previous);
        if (result != 0) throw new COMException("Could not set the STA COM message filter.", result);
        return previous;
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoRegisterMessageFilter(IVisioOleMessageFilter? filter, out IVisioOleMessageFilter? previous);
}

[ComImport]
[Guid("00000016-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IVisioOleMessageFilter
{
    [PreserveSig]
    int HandleInComingCall(uint callType, IntPtr caller, uint elapsedMilliseconds, IntPtr interfaceInfo);

    [PreserveSig]
    int RetryRejectedCall(IntPtr callee, uint elapsedMilliseconds, uint rejection);

    [PreserveSig]
    int MessagePending(IntPtr callee, uint elapsedMilliseconds, uint pendingType);
}
