using System.Runtime.InteropServices;

namespace playerr.WinUI;

public sealed partial class MainWindow
{
    private const uint RenderingTimerResolutionMilliseconds = 1;

    private bool _renderingTimerResolutionRequested;
    private uint _lastTimeBeginPeriodResult = uint.MaxValue;
    private uint _lastTimeEndPeriodResult = uint.MaxValue;

    internal bool RenderingTimerResolutionRequested =>
        _renderingTimerResolutionRequested;

    internal uint LastTimeBeginPeriodResult =>
        _lastTimeBeginPeriodResult;

    internal uint LastTimeEndPeriodResult =>
        _lastTimeEndPeriodResult;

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
            _lastTimeBeginPeriodResult =
                TimeBeginPeriod(RenderingTimerResolutionMilliseconds);

            _renderingTimerResolutionRequested =
                _lastTimeBeginPeriodResult == 0;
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
            _lastTimeEndPeriodResult =
                TimeEndPeriod(RenderingTimerResolutionMilliseconds);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }
}
