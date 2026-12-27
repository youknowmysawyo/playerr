using System.Runtime.InteropServices;

namespace playerr.WinUI;

public sealed partial class MainWindow
{
    private const uint RenderingTimerResolutionMilliseconds = 1;

    private bool _renderingTimerResolutionRequested;

    [DllImport(
        "winmm.dll",
        EntryPoint = "timeBeginPeriod",
        ExactSpelling = true)]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport(
        "winmm.dll",
        EntryPoint = "timeEndPeriod",
        ExactSpelling = true)]
    private static extern uint TimeEndPeriod(uint period);

    private void BeginRenderingTimerResolution()
    {
        if (_renderingTimerResolutionRequested)
            return;

        try
        {
            _renderingTimerResolutionRequested =
                TimeBeginPeriod(RenderingTimerResolutionMilliseconds) == 0;
        }
        catch (DllNotFoundException)
        {
            _renderingTimerResolutionRequested = false;
        }
        catch (EntryPointNotFoundException)
        {
            _renderingTimerResolutionRequested = false;
        }
    }

    private void EndRenderingTimerResolution()
    {
        if (!_renderingTimerResolutionRequested)
            return;

        _renderingTimerResolutionRequested = false;

        try
        {
            _ = TimeEndPeriod(RenderingTimerResolutionMilliseconds);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }
}
