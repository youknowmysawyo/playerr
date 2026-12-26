using SharpDX;
using SharpDX.DXGI;
using SharpDX.Direct3D11;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;
using DxgiResource = SharpDX.DXGI.Resource;

namespace playerr
{
    /// <summary>
    /// Однократная запись обновлений фактического изображения монитора
    /// через DXGI Desktop Duplication. Класс не взаимодействует с UI-потоком
    /// после передачи координат области захвата.
    /// </summary>
    internal sealed class VinylDisplayCapture : IDisposable
    {
        private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
        private const int MaximumQueuedImages = 256;
        private const int AcquireTimeoutMilliseconds = 20;
        private const int PostMotionCaptureMilliseconds = 160;
        private const int MaximumCaptureDurationMilliseconds = 5000;
        private const uint MonitorDefaultToNearest = 2;

        private readonly object _sync = new();
        private readonly ManualResetEvent _startRequested = new(false);

        private Thread? _captureThread;
        private IntPtr _windowHandle;
        private CaptureRequest? _request;

        private int _initializeCalled;
        private int _requestCreated;
        private int _disposed;
        private long _stopAfterQpc;
        private readonly ConcurrentQueue<WpfRenderingSample> _wpfRenderingSamples = new();
        private long _wpfRenderingFrameIndex;

        private string? _initializationError;
        private Device? _device;
        private OutputDuplication? _duplication;

        private string _outputName = "не определён";
        private int _outputLeft;
        private int _outputTop;
        private int _outputRight;
        private int _outputBottom;
        private int _textureWidth;
        private int _textureHeight;
        private string _outputRotation = "не определён";
        private double _outputRefreshRateHz;
        private double _outputRefreshIntervalMilliseconds;

        private readonly struct WpfRenderingSample
        {
            public WpfRenderingSample(
                long frameIndex,
                long startQpc,
                long endQpc,
                long renderingTimeTicks,
                double vinylX,
                double vinylAngle,
                double coverX)
            {
                FrameIndex = frameIndex;
                StartQpc = startQpc;
                EndQpc = endQpc;
                RenderingTimeTicks = renderingTimeTicks;
                VinylX = vinylX;
                VinylAngle = vinylAngle;
                CoverX = coverX;
            }

            public long FrameIndex { get; }
            public long StartQpc { get; }
            public long EndQpc { get; }
            public long RenderingTimeTicks { get; }
            public double VinylX { get; }
            public double VinylAngle { get; }
            public double CoverX { get; }
        }

        private sealed class CaptureRequest
        {
            public int ScreenLeft { get; init; }
            public int ScreenTop { get; init; }
            public int Width { get; init; }
            public int Height { get; init; }
            public string? CropWarning { get; init; }
            public bool TrackListHiddenForIsolationTest { get; init; }
        }

        private sealed class PendingImage
        {
            public PendingImage(string fileName, byte[] pixels, int width, int height)
            {
                FileName = fileName;
                Pixels = pixels;
                Width = width;
                Height = height;
            }

            public string FileName { get; }
            public byte[] Pixels { get; }
            public int Width { get; }
            public int Height { get; }
        }

        private sealed class CaptureStatistics
        {
            public long DesktopUpdates;
            public long PointerOnlyUpdates;
            public long IdenticalCropImages;
            public long UniqueImagesQueued;
            public long UniqueImagesNotQueued;
            public long AccumulatedFrameEvents;
            public long AccumulatedExtraFrames;
            public int MaximumAccumulatedFrames;
            public long ProtectedContentFrames;
            public long CoalescedRectFrames;
            public long BackwardsTimestampCount;
            public long FirstPresentQpc;
            public long LastPresentQpc;
            public long FirstArrivalQpc;
            public long LastArrivalQpc;
            public long EstimatedRefreshSlots;
            public long EstimatedUnchangedRefreshes;
            public int MaximumRefreshSlots;
            public long PngSaved;
            public bool HardLimitReached;
            public long WpfRenderingCallbacks;
            public long WpfRenderingTimeDuplicateCount;
            public long WpfRenderingTimeBackwardsCount;
            public readonly List<double> PresentIntervalsMilliseconds = new();
            public readonly List<double> CaptureLagMilliseconds = new();
            public readonly List<double> WpfCallbackIntervalsMilliseconds = new();
            public readonly List<double> WpfCallbackDurationsMilliseconds = new();
            public readonly List<double> WpfRenderingTimeIntervalsMilliseconds = new();
            public readonly List<double> WpfVinylPositionSteps = new();
        }

        public void Initialize(IntPtr windowHandle)
        {
            if (windowHandle == IntPtr.Zero ||
                Interlocked.CompareExchange(ref _initializeCalled, 1, 0) != 0 ||
                Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _windowHandle = windowHandle;

            _captureThread = new Thread(CaptureThreadMain)
            {
                IsBackground = true,
                Name = "playerr — DXGI display capture"
            };

            _captureThread.SetApartmentState(ApartmentState.MTA);
            _captureThread.Start();
        }

        public void StartFirstOpening(
            int screenLeft,
            int screenTop,
            int width,
            int height,
            string? cropWarning = null,
            bool trackListHiddenForIsolationTest = false)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                Interlocked.CompareExchange(ref _requestCreated, 1, 0) != 0)
            {
                return;
            }

            lock (_sync)
            {
                _request = new CaptureRequest
                {
                    ScreenLeft = screenLeft,
                    ScreenTop = screenTop,
                    Width = width,
                    Height = height,
                    CropWarning = cropWarning,
                    TrackListHiddenForIsolationTest =
                        trackListHiddenForIsolationTest
                };
            }

            _startRequested.Set();
        }

        public long BeginWpfRenderingFrame()
        {
            if (Volatile.Read(ref _requestCreated) == 0 ||
                Volatile.Read(ref _disposed) != 0 ||
                Interlocked.Read(ref _stopAfterQpc) != 0)
            {
                return 0;
            }

            return Stopwatch.GetTimestamp();
        }

        public void CompleteWpfRenderingFrame(
            long startedQpc,
            long renderingTimeTicks,
            double vinylX,
            double vinylAngle,
            double coverX)
        {
            if (startedQpc <= 0)
                return;

            long completedQpc = Stopwatch.GetTimestamp();
            long frameIndex = Interlocked.Increment(ref _wpfRenderingFrameIndex);

            _wpfRenderingSamples.Enqueue(
                new WpfRenderingSample(
                    frameIndex,
                    startedQpc,
                    completedQpc,
                    renderingTimeTicks,
                    vinylX,
                    vinylAngle,
                    coverX));
        }

        public void StopAfterMotion()
        {
            if (Volatile.Read(ref _requestCreated) == 0)
                return;

            long stopAt =
                StopwatchTimestampAfter(PostMotionCaptureMilliseconds);

            Interlocked.Exchange(ref _stopAfterQpc, stopAt);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (Volatile.Read(ref _requestCreated) != 0)
            {
                Interlocked.Exchange(
                    ref _stopAfterQpc,
                    Stopwatch.GetTimestamp());
            }

            _startRequested.Set();

            Thread? thread = _captureThread;
            if (thread != null && thread != Thread.CurrentThread)
            {
                thread.Join(TimeSpan.FromSeconds(4));
            }

            if (thread == null || !thread.IsAlive)
                _startRequested.Dispose();
        }

        private static long StopwatchTimestampAfter(int milliseconds)
        {
            return Stopwatch.GetTimestamp() +
                   (long)Math.Ceiling(
                       milliseconds * (double)Stopwatch.Frequency / 1000.0);
        }

        private void CaptureThreadMain()
        {
            try
            {
                try
                {
                    InitializeDuplication();
                }
                catch (Exception exception)
                {
                    _initializationError = exception.ToString();
                }

                _startRequested.WaitOne();

                CaptureRequest? request;
                lock (_sync)
                    request = _request;

                if (request == null)
                    return;

                CaptureSession(request);
            }
            catch (Exception exception)
            {
                TryWriteFailureArchive(exception);
            }
            finally
            {
                ReleaseDxgiResources();
            }
        }

        private void InitializeDuplication()
        {
            if (_windowHandle == IntPtr.Zero)
                throw new InvalidOperationException("Не получен HWND окна playerr.");

            IntPtr targetMonitor =
                MonitorFromWindow(_windowHandle, MonitorDefaultToNearest);

            if (targetMonitor == IntPtr.Zero)
                throw new InvalidOperationException("Windows не определила монитор окна playerr.");

            using var factory = new Factory1();

            int adapterCount = factory.GetAdapterCount1();

            for (int adapterIndex = 0;
                 adapterIndex < adapterCount;
                 adapterIndex++)
            {
                using Adapter1 adapter =
                    factory.GetAdapter1(adapterIndex);

                int outputCount = adapter.GetOutputCount();

                for (int outputIndex = 0;
                     outputIndex < outputCount;
                     outputIndex++)
                {
                    using Output output =
                        adapter.GetOutput(outputIndex);

                    OutputDescription description = output.Description;

                    if (description.MonitorHandle != targetMonitor)
                        continue;

                    var desktopBounds = description.DesktopBounds;

                    Device device =
                        new Device(
                            adapter,
                            DeviceCreationFlags.BgraSupport);

                    try
                    {
                        using Output1 output1 =
                            output.QueryInterface<Output1>();

                        OutputDuplication duplication =
                            output1.DuplicateOutput(device);

                        OutputDuplicateDescription duplicateDescription =
                            duplication.Description;

                        _device = device;
                        _duplication = duplication;

                        _outputName = description.DeviceName;
                        _outputLeft = desktopBounds.Left;
                        _outputTop = desktopBounds.Top;
                        _outputRight = desktopBounds.Right;
                        _outputBottom = desktopBounds.Bottom;
                        _textureWidth =
                            duplicateDescription.ModeDescription.Width;
                        _textureHeight =
                            duplicateDescription.ModeDescription.Height;

                        Rational refreshRate =
                            duplicateDescription.ModeDescription.RefreshRate;

                        _outputRefreshRateHz =
                            refreshRate.Denominator > 0
                                ? (double)refreshRate.Numerator /
                                  refreshRate.Denominator
                                : 0;

                        _outputRefreshIntervalMilliseconds =
                            _outputRefreshRateHz > 0
                                ? 1000.0 / _outputRefreshRateHz
                                : 0;

                        _outputRotation =
                            duplicateDescription.Rotation.ToString();

                        return;
                    }
                    catch
                    {
                        device.Dispose();
                        throw;
                    }
                }
            }

            throw new InvalidOperationException(
                "Не удалось найти DXGI-выход монитора, на котором находится playerr.");
        }

        private void CaptureSession(CaptureRequest request)
        {
            string diagnosticsRoot = GetDiagnosticsRoot();
            Directory.CreateDirectory(diagnosticsRoot);

            string sessionDirectory =
                Path.Combine(
                    diagnosticsRoot,
                    "vinyl-display-" +
                    DateTime.UtcNow.ToString(
                        "yyyyMMdd-HHmmss-fff",
                        CultureInfo.InvariantCulture));

            string framesDirectory =
                Path.Combine(sessionDirectory, "frames");

            Directory.CreateDirectory(framesDirectory);

            string csvPath =
                Path.Combine(sessionDirectory, "frames.csv");

            var statistics = new CaptureStatistics();
            var errors = new List<string>();
            var writerErrors = new ConcurrentQueue<string>();

            long captureStartedQpc = Stopwatch.GetTimestamp();
            DateTime captureStartedUtc = DateTime.UtcNow;

            if (!string.IsNullOrWhiteSpace(_initializationError))
                errors.Add("Инициализация DXGI:\n" + _initializationError);

            if (!string.IsNullOrWhiteSpace(request.CropWarning))
                errors.Add("Предупреждение о геометрии области:\n" + request.CropWarning);

            long cropRight = (long)request.ScreenLeft + request.Width;
            long cropBottom = (long)request.ScreenTop + request.Height;

            int sourceLeft = request.ScreenLeft - _outputLeft;
            int sourceTop = request.ScreenTop - _outputTop;
            int sourceRight = sourceLeft + request.Width;
            int sourceBottom = sourceTop + request.Height;

            if (_duplication == null || _device == null)
            {
                if (string.IsNullOrWhiteSpace(_initializationError))
                    errors.Add("DXGI Desktop Duplication не был создан.");
            }
            else if (request.Width <= 0 ||
                     request.Height <= 0 ||
                     cropRight > int.MaxValue ||
                     cropBottom > int.MaxValue)
            {
                errors.Add("Некорректный прямоугольник области захвата.");
            }
            else if (_outputRotation != DisplayModeRotation.Identity.ToString())
            {
                errors.Add(
                    "Монитор использует поворот изображения (" +
                    _outputRotation +
                    "); диагностический захват этой ориентации не поддержан.");
            }
            else if (sourceLeft < 0 ||
                     sourceTop < 0 ||
                     sourceRight > _textureWidth ||
                     sourceBottom > _textureHeight)
            {
                errors.Add(
                    "Область пластинки вышла за границы DXGI-поверхности. " +
                    $"Область={sourceLeft},{sourceTop}–{sourceRight},{sourceBottom}; " +
                    $"поверхность={_textureWidth}×{_textureHeight}.");
            }

            long stopAt =
                Interlocked.Read(ref _stopAfterQpc);

            if (stopAt == 0)
            {
                // Защитный предел на случай, если событие завершения движения
                // по какой-либо причине не пришло.
                stopAt = captureStartedQpc +
                         Stopwatch.Frequency *
                         MaximumCaptureDurationMilliseconds / 1000;
            }

            string captureStopReason = "Ожидание завершения движения";

            using (var csv = new StreamWriter(
                       csvPath,
                       false,
                       new UTF8Encoding(false)))
            {
                csv.WriteLine(
                    "frame_index,last_present_qpc,arrival_qpc,interval_ms," +
                    "capture_lag_ms,accumulated_frames,estimated_refresh_slots," +
                    "estimated_unchanged_refreshes,identical_to_previous," +
                    "image_file,protected_content_masked_out,rects_coalesced");

                if (errors.Count == 0)
                {
                    CaptureFrames(
                        request,
                        csv,
                        framesDirectory,
                        sourceLeft,
                        sourceTop,
                        sourceRight,
                        sourceBottom,
                        statistics,
                        writerErrors,
                        ref captureStopReason);
                }
            }

            foreach (string writerError in writerErrors)
                errors.Add("Сохранение PNG: " + writerError);

            WriteWpfRenderingSamples(
                Path.Combine(sessionDirectory, "wpf-rendering.csv"),
                statistics);

            DateTime captureFinishedUtc = DateTime.UtcNow;
            long captureFinishedQpc = Stopwatch.GetTimestamp();

            string summary =
                BuildSummary(
                    request,
                    statistics,
                    errors,
                    captureStartedUtc,
                    captureFinishedUtc,
                    captureStartedQpc,
                    captureFinishedQpc,
                    captureStopReason);

            File.WriteAllText(
                Path.Combine(sessionDirectory, "summary.txt"),
                summary,
                new UTF8Encoding(false));

            if (errors.Count > 0)
            {
                File.WriteAllLines(
                    Path.Combine(sessionDirectory, "capture-errors.txt"),
                    errors,
                    new UTF8Encoding(false));
            }

            // Короткая сводка доступна отдельно от ZIP с PNG-кадрами:
            // пользователю достаточно скопировать этот небольшой TXT в чат.
            File.WriteAllText(
                Path.Combine(
                    diagnosticsRoot,
                    "vinyl-display-capture-summary.txt"),
                summary,
                new UTF8Encoding(false));

            CreateArchive(sessionDirectory, diagnosticsRoot);
        }

        private void CaptureFrames(
            CaptureRequest request,
            StreamWriter csv,
            string framesDirectory,
            int sourceLeft,
            int sourceTop,
            int sourceRight,
            int sourceBottom,
            CaptureStatistics statistics,
            ConcurrentQueue<string> writerErrors,
            ref string captureStopReason)
        {
            int width = request.Width;
            int height = request.Height;
            int stride = checked(width * 4);

            var stagingDescription = new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CpuAccessFlags = CpuAccessFlags.Read,
                OptionFlags = ResourceOptionFlags.None
            };

            using var staging =
                new Texture2D(_device!, stagingDescription);

            using var pendingImages =
                new BlockingCollection<PendingImage>(
                    new ConcurrentQueue<PendingImage>(),
                    MaximumQueuedImages);

            var writerThread = new Thread(
                () => WritePngFrames(
                    pendingImages,
                    framesDirectory,
                    writerErrors,
                    statistics))
            {
                IsBackground = true,
                Name = "playerr — PNG capture writer"
            };

            writerThread.SetApartmentState(ApartmentState.STA);
            writerThread.Start();

            byte[]? previousPixels = null;
            string? previousImageFile = null;
            long previousPresentQpc = 0;
            long startQpc = Stopwatch.GetTimestamp();
            long hardStopQpc =
                startQpc +
                Stopwatch.Frequency *
                MaximumCaptureDurationMilliseconds / 1000;

            try
            {
                while (true)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        captureStopReason = "Закрытие приложения";
                        break;
                    }

                    long now = Stopwatch.GetTimestamp();
                    long requestedStopQpc =
                        Interlocked.Read(ref _stopAfterQpc);

                    if (requestedStopQpc > 0 &&
                        now >= requestedStopQpc)
                    {
                        captureStopReason = "Завершение движения + контрольный интервал";
                        break;
                    }

                    if (now >= hardStopQpc)
                    {
                        statistics.HardLimitReached = true;
                        captureStopReason = "Сработал защитный предел длительности записи";
                        break;
                    }

                    DxgiResource? desktopResource = null;
                    bool frameAcquired = false;

                    try
                    {
                        Result acquireResult =
                            _duplication!.TryAcquireNextFrame(
                                AcquireTimeoutMilliseconds,
                                out OutputDuplicateFrameInformation frameInfo,
                                out DxgiResource acquiredResource);

                        if (acquireResult.Code == DxgiErrorWaitTimeout)
                            continue;

                        acquireResult.CheckError();

                        desktopResource = acquiredResource;
                        frameAcquired = true;

                        long arrivalQpc = Stopwatch.GetTimestamp();
                        long presentQpc = frameInfo.LastPresentTime;

                        if (presentQpc == 0)
                        {
                            statistics.PointerOnlyUpdates++;
                            continue;
                        }

                        statistics.DesktopUpdates++;

                        if (statistics.FirstPresentQpc == 0)
                        {
                            statistics.FirstPresentQpc = presentQpc;
                            statistics.FirstArrivalQpc = arrivalQpc;
                        }

                        statistics.LastPresentQpc = presentQpc;
                        statistics.LastArrivalQpc = arrivalQpc;

                        double captureLagMilliseconds =
                            (arrivalQpc - presentQpc) *
                            1000.0 /
                            Stopwatch.Frequency;

                        statistics.CaptureLagMilliseconds.Add(
                            captureLagMilliseconds);

                        double intervalMilliseconds = 0;

                        if (previousPresentQpc != 0)
                        {
                            long deltaQpc = presentQpc - previousPresentQpc;

                            if (deltaQpc < 0)
                            {
                                statistics.BackwardsTimestampCount++;
                            }
                            else
                            {
                                intervalMilliseconds =
                                    deltaQpc * 1000.0 /
                                    Stopwatch.Frequency;

                                statistics.PresentIntervalsMilliseconds.Add(
                                    intervalMilliseconds);
                            }
                        }

                        previousPresentQpc = presentQpc;

                        int estimatedRefreshSlots = 1;

                        if (intervalMilliseconds > 0 &&
                            _outputRefreshIntervalMilliseconds > 0)
                        {
                            estimatedRefreshSlots = Math.Max(
                                1,
                                (int)Math.Round(
                                    intervalMilliseconds /
                                    _outputRefreshIntervalMilliseconds));

                            statistics.EstimatedRefreshSlots +=
                                estimatedRefreshSlots;
                            statistics.EstimatedUnchangedRefreshes +=
                                Math.Max(0, estimatedRefreshSlots - 1);
                            statistics.MaximumRefreshSlots =
                                Math.Max(
                                    statistics.MaximumRefreshSlots,
                                    estimatedRefreshSlots);
                        }

                        statistics.AccumulatedFrameEvents +=
                            frameInfo.AccumulatedFrames;

                        statistics.AccumulatedExtraFrames +=
                            Math.Max(0, frameInfo.AccumulatedFrames - 1);

                        statistics.MaximumAccumulatedFrames =
                            Math.Max(
                                statistics.MaximumAccumulatedFrames,
                                frameInfo.AccumulatedFrames);

                        if (frameInfo.ProtectedContentMaskedOut == true)
                            statistics.ProtectedContentFrames++;

                        if (frameInfo.RectsCoalesced == true)
                            statistics.CoalescedRectFrames++;

                        byte[] pixels;

                        using (Texture2D desktopTexture =
                               desktopResource.QueryInterface<Texture2D>())
                        {
                            var sourceRegion =
                                new ResourceRegion(
                                    sourceLeft,
                                    sourceTop,
                                    0,
                                    sourceRight,
                                    sourceBottom,
                                    1);

                            _device!.ImmediateContext.CopySubresourceRegion(
                                desktopTexture,
                                0,
                                sourceRegion,
                                staging,
                                0,
                                0,
                                0,
                                0);

                            DataBox mapped =
                                _device.ImmediateContext.MapSubresource(
                                    staging,
                                    0,
                                    MapMode.Read,
                                    MapFlags.None);

                            try
                            {
                                pixels = new byte[checked(stride * height)];

                                for (int y = 0; y < height; y++)
                                {
                                    Marshal.Copy(
                                        IntPtr.Add(
                                            mapped.DataPointer,
                                            y * mapped.RowPitch),
                                        pixels,
                                        y * stride,
                                        stride);
                                }
                            }
                            finally
                            {
                                _device.ImmediateContext.UnmapSubresource(
                                    staging,
                                    0);
                            }
                        }

                        bool identicalToPrevious =
                            previousPixels != null &&
                            pixels.AsSpan().SequenceEqual(previousPixels);

                        string imageFile = string.Empty;

                        if (identicalToPrevious &&
                            !string.IsNullOrWhiteSpace(previousImageFile))
                        {
                            statistics.IdenticalCropImages++;
                            imageFile = previousImageFile!;
                        }
                        else
                        {
                            string fileName =
                                "frame-" +
                                (statistics.UniqueImagesQueued +
                                 statistics.UniqueImagesNotQueued +
                                 1).ToString(
                                     "D5",
                                     CultureInfo.InvariantCulture) +
                                ".png";

                            var pendingImage =
                                new PendingImage(
                                    fileName,
                                    pixels,
                                    width,
                                    height);

                            if (pendingImages.TryAdd(pendingImage))
                            {
                                statistics.UniqueImagesQueued++;
                                previousPixels = pixels;
                                previousImageFile = "frames/" + fileName;
                                imageFile = previousImageFile;
                            }
                            else
                            {
                                statistics.UniqueImagesNotQueued++;
                            }
                        }

                        csv.WriteLine(
                            string.Join(
                                ",",
                                statistics.DesktopUpdates.ToString(CultureInfo.InvariantCulture),
                                presentQpc.ToString(CultureInfo.InvariantCulture),
                                arrivalQpc.ToString(CultureInfo.InvariantCulture),
                                intervalMilliseconds.ToString("F4", CultureInfo.InvariantCulture),
                                captureLagMilliseconds.ToString("F4", CultureInfo.InvariantCulture),
                                frameInfo.AccumulatedFrames.ToString(CultureInfo.InvariantCulture),
                                estimatedRefreshSlots.ToString(CultureInfo.InvariantCulture),
                                Math.Max(0, estimatedRefreshSlots - 1).ToString(CultureInfo.InvariantCulture),
                                identicalToPrevious ? "true" : "false",
                                imageFile,
                                frameInfo.ProtectedContentMaskedOut == true ? "true" : "false",
                                frameInfo.RectsCoalesced == true ? "true" : "false"));

                        if (statistics.DesktopUpdates % 16 == 0)
                            csv.Flush();
                    }
                    finally
                    {
                        desktopResource?.Dispose();

                        if (frameAcquired)
                            _duplication!.ReleaseFrame();
                    }
                }
            }
            catch (Exception exception)
            {
                writerErrors.Enqueue(
                    "Захват остановлен из-за ошибки: " + exception);
                captureStopReason = "Ошибка захвата";
            }
            finally
            {
                pendingImages.CompleteAdding();
                writerThread.Join();
            }
        }

        private static void WritePngFrames(
            BlockingCollection<PendingImage> pendingImages,
            string framesDirectory,
            ConcurrentQueue<string> writerErrors,
            CaptureStatistics statistics)
        {
            foreach (PendingImage frame in pendingImages.GetConsumingEnumerable())
            {
                try
                {
                    BitmapSource bitmap =
                        BitmapSource.Create(
                            frame.Width,
                            frame.Height,
                            96,
                            96,
                            PixelFormats.Bgra32,
                            null,
                            frame.Pixels,
                            frame.Width * 4);

                    bitmap.Freeze();

                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));

                    string path =
                        Path.Combine(framesDirectory, frame.FileName);

                    using var stream =
                        new FileStream(
                            path,
                            FileMode.Create,
                            FileAccess.Write,
                            FileShare.None);

                    encoder.Save(stream);
                    Interlocked.Increment(ref statistics.PngSaved);
                }
                catch (Exception exception)
                {
                    writerErrors.Enqueue(
                        frame.FileName + ": " + exception.Message);
                }
            }
        }

        private void WriteWpfRenderingSamples(
            string csvPath,
            CaptureStatistics statistics)
        {
            WpfRenderingSample[] samples = _wpfRenderingSamples.ToArray();
            statistics.WpfRenderingCallbacks = samples.LongLength;

            using var csv = new StreamWriter(
                csvPath,
                false,
                new UTF8Encoding(false));

            csv.WriteLine(
                "frame_index,start_qpc,end_qpc,callback_interval_ms," +
                "callback_duration_ms,rendering_time_ticks," +
                "rendering_time_interval_ms,vinyl_x,vinyl_angle,cover_x,vinyl_delta_px");

            long previousStartQpc = 0;
            long previousRenderingTimeTicks = -1;
            double previousVinylX = 0;
            bool hasPreviousVinylX = false;

            foreach (WpfRenderingSample sample in samples)
            {
                double callbackIntervalMilliseconds = 0;
                bool hasCallbackInterval = previousStartQpc > 0;

                if (hasCallbackInterval)
                {
                    long deltaQpc = sample.StartQpc - previousStartQpc;
                    if (deltaQpc > 0)
                    {
                        callbackIntervalMilliseconds =
                            deltaQpc * 1000.0 / Stopwatch.Frequency;

                        statistics.WpfCallbackIntervalsMilliseconds.Add(
                            callbackIntervalMilliseconds);
                    }
                }

                double callbackDurationMilliseconds =
                    (sample.EndQpc - sample.StartQpc) *
                    1000.0 /
                    Stopwatch.Frequency;

                statistics.WpfCallbackDurationsMilliseconds.Add(
                    callbackDurationMilliseconds);

                double renderingTimeIntervalMilliseconds = 0;
                bool hasRenderingTimeInterval = false;

                if (sample.RenderingTimeTicks >= 0 &&
                    previousRenderingTimeTicks >= 0)
                {
                    long deltaRenderingTicks =
                        sample.RenderingTimeTicks - previousRenderingTimeTicks;

                    if (deltaRenderingTicks > 0)
                    {
                        renderingTimeIntervalMilliseconds =
                            deltaRenderingTicks * 1000.0 /
                            TimeSpan.TicksPerSecond;

                        statistics.WpfRenderingTimeIntervalsMilliseconds.Add(
                            renderingTimeIntervalMilliseconds);
                        hasRenderingTimeInterval = true;
                    }
                    else if (deltaRenderingTicks == 0)
                    {
                        statistics.WpfRenderingTimeDuplicateCount++;
                    }
                    else
                    {
                        statistics.WpfRenderingTimeBackwardsCount++;
                    }
                }

                double vinylDelta = 0;
                bool hasVinylDelta = hasPreviousVinylX;

                if (hasVinylDelta)
                {
                    vinylDelta = Math.Abs(sample.VinylX - previousVinylX);
                    statistics.WpfVinylPositionSteps.Add(vinylDelta);
                }

                csv.WriteLine(string.Join(
                    ",",
                    sample.FrameIndex.ToString(CultureInfo.InvariantCulture),
                    sample.StartQpc.ToString(CultureInfo.InvariantCulture),
                    sample.EndQpc.ToString(CultureInfo.InvariantCulture),
                    hasCallbackInterval
                        ? callbackIntervalMilliseconds.ToString("F4", CultureInfo.InvariantCulture)
                        : string.Empty,
                    callbackDurationMilliseconds.ToString("F4", CultureInfo.InvariantCulture),
                    sample.RenderingTimeTicks >= 0
                        ? sample.RenderingTimeTicks.ToString(CultureInfo.InvariantCulture)
                        : string.Empty,
                    hasRenderingTimeInterval
                        ? renderingTimeIntervalMilliseconds.ToString("F4", CultureInfo.InvariantCulture)
                        : string.Empty,
                    sample.VinylX.ToString("F4", CultureInfo.InvariantCulture),
                    sample.VinylAngle.ToString("F4", CultureInfo.InvariantCulture),
                    sample.CoverX.ToString("F4", CultureInfo.InvariantCulture),
                    hasVinylDelta
                        ? vinylDelta.ToString("F4", CultureInfo.InvariantCulture)
                        : string.Empty));

                previousStartQpc = sample.StartQpc;

                if (sample.RenderingTimeTicks >= 0)
                    previousRenderingTimeTicks = sample.RenderingTimeTicks;

                previousVinylX = sample.VinylX;
                hasPreviousVinylX = true;
            }
        }

        private string BuildSummary(
            CaptureRequest request,
            CaptureStatistics statistics,
            IReadOnlyCollection<string> errors,
            DateTime startedUtc,
            DateTime finishedUtc,
            long startedQpc,
            long finishedQpc,
            string stopReason)
        {
            var builder = new StringBuilder();

            builder.AppendLine("playerr — DXGI Desktop Duplication");
            builder.AppendLine();
            builder.AppendLine("Захватывалось фактическое изображение выбранного выхода монитора.");
            builder.AppendLine("LastPresentTime — QPC-время обновления desktop image.");
            builder.AppendLine("AccumulatedFrames — число обновлений, накопленных ОС до обработки текущего изображения.");
            builder.AppendLine();
            builder.AppendLine("Время начала UTC: " + startedUtc.ToString("O", CultureInfo.InvariantCulture));
            builder.AppendLine("Время окончания UTC: " + finishedUtc.ToString("O", CultureInfo.InvariantCulture));
            builder.AppendLine("Длительность записи: " +
                               ((finishedQpc - startedQpc) * 1000.0 / Stopwatch.Frequency)
                                   .ToString("F2", CultureInfo.InvariantCulture) +
                               " мс");
            builder.AppendLine("QPC / Stopwatch.Frequency: " +
                               Stopwatch.Frequency.ToString(CultureInfo.InvariantCulture));
            builder.AppendLine();
            builder.AppendLine("Монитор: " + _outputName);
            builder.AppendLine(
                $"Границы монитора: {_outputLeft},{_outputTop}–{_outputRight},{_outputBottom}");
            builder.AppendLine(
                $"DXGI-поверхность: {_textureWidth}×{_textureHeight}; поворот={_outputRotation}");
            builder.AppendLine(
                "Номинальная частота выхода: " +
                (_outputRefreshRateHz > 0
                    ? _outputRefreshRateHz.ToString("F3", CultureInfo.InvariantCulture) + " Гц"
                    : "не определена"));
            builder.AppendLine(
                "Интервал обновления по номинальной частоте: " +
                (_outputRefreshIntervalMilliseconds > 0
                    ? _outputRefreshIntervalMilliseconds.ToString("F3", CultureInfo.InvariantCulture) + " мс"
                    : "не определён"));
            builder.AppendLine(
                "Оценка неизменившихся обновлений: число интервалов LastPresentTime / номинальный период минус один; " +
                "это оценка, а не прямой счётчик физических VBlank.");
            builder.AppendLine(
                $"Область захвата: экран X={request.ScreenLeft}, Y={request.ScreenTop}, " +
                $"ширина={request.Width}, высота={request.Height} пикселей");
            builder.AppendLine(
                "Изоляция отрисовки TrackList: " +
                (request.TrackListHiddenForIsolationTest
                    ? "включена — на время движения Visibility.Hidden; список сохраняет место в разметке."
                    : "выключена."));
            builder.AppendLine();
            builder.AppendLine("ОБНОВЛЕНИЯ ЭКРАНА");
            builder.AppendLine("Desktop image updates: " + statistics.DesktopUpdates);
            builder.AppendLine("Pointer-only updates (LastPresentTime=0): " + statistics.PointerOnlyUpdates);
            builder.AppendLine("QPC intervals: " +
                               FormatStatistics(statistics.PresentIntervalsMilliseconds));
            builder.AppendLine("Capture arrival lag: " +
                               FormatStatistics(statistics.CaptureLagMilliseconds));
            builder.AppendLine("Backwards QPC timestamps: " + statistics.BackwardsTimestampCount);
            builder.AppendLine(
                "Estimated refresh slots (sum): " + statistics.EstimatedRefreshSlots);
            builder.AppendLine(
                "Estimated unchanged refresh slots (sum): " +
                statistics.EstimatedUnchangedRefreshes);
            builder.AppendLine(
                "Maximum estimated refresh slots between image updates: " +
                statistics.MaximumRefreshSlots);
            builder.AppendLine();
            builder.AppendLine("PIXEL COMPARISON");
            builder.AppendLine("Identical crop images to previous frame: " + statistics.IdenticalCropImages);
            builder.AppendLine("Unique PNG images queued: " + statistics.UniqueImagesQueued);
            builder.AppendLine("Unique PNG images saved: " +
                               Interlocked.Read(ref statistics.PngSaved));
            builder.AppendLine("Unique images omitted because the PNG queue was full: " +
                               statistics.UniqueImagesNotQueued);
            builder.AppendLine();
            builder.AppendLine("WPF RENDER CALLBACKS");
            builder.AppendLine("WPF Rendering callbacks captured: " +
                               statistics.WpfRenderingCallbacks);
            builder.AppendLine("Callback intervals (Stopwatch/QPC): " +
                               FormatStatistics(statistics.WpfCallbackIntervalsMilliseconds));
            builder.AppendLine("Callback execution duration: " +
                               FormatStatistics(statistics.WpfCallbackDurationsMilliseconds));
            builder.AppendLine("WPF RenderingTime intervals: " +
                               FormatStatistics(statistics.WpfRenderingTimeIntervalsMilliseconds));
            builder.AppendLine("Repeated RenderingTime values: " +
                               statistics.WpfRenderingTimeDuplicateCount);
            builder.AppendLine("Backwards RenderingTime values: " +
                               statistics.WpfRenderingTimeBackwardsCount);
            builder.AppendLine("Vinyl X step between callbacks: " +
                               FormatStatistics(statistics.WpfVinylPositionSteps));
            builder.AppendLine("Detailed callback timeline: wpf-rendering.csv");
            builder.AppendLine();
            builder.AppendLine("DXGI ACCUMULATION");
            builder.AppendLine("Sum of AccumulatedFrames values: " + statistics.AccumulatedFrameEvents);
            builder.AppendLine("Extra accumulated frames (sum max(0, value-1)): " +
                               statistics.AccumulatedExtraFrames);
            builder.AppendLine("Maximum AccumulatedFrames in one event: " +
                               statistics.MaximumAccumulatedFrames);
            builder.AppendLine("ProtectedContentMaskedOut frames: " +
                               statistics.ProtectedContentFrames);
            builder.AppendLine("RectsCoalesced frames: " +
                               statistics.CoalescedRectFrames);
            builder.AppendLine();
            builder.AppendLine("Причина окончания: " + stopReason);
            builder.AppendLine("Сработал предел длительности 5 секунд: " +
                               (statistics.HardLimitReached ? "да" : "нет"));
            builder.AppendLine("Область содержит только участок окна, где движется пластинка; системный указатель мыши не включён в сравнение как отдельный тип события.");
            builder.AppendLine();
            builder.AppendLine("Ошибок: " + errors.Count);

            if (errors.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("ПОДРОБНОСТИ ОШИБОК:");
                foreach (string error in errors)
                {
                    builder.AppendLine(error);
                    builder.AppendLine();
                }
            }

            return builder.ToString();
        }

        private static string FormatStatistics(List<double> values)
        {
            if (values.Count == 0)
                return "нет пригодных измерений";

            double[] sorted = values.OrderBy(value => value).ToArray();

            double Percentile(double percentile)
            {
                int index = (int)Math.Floor((sorted.Length - 1) * percentile);
                return sorted[index];
            }

            return
                $"n={sorted.Length}; " +
                $"p50={Percentile(0.50):F3} мс; " +
                $"p95={Percentile(0.95):F3} мс; " +
                $"p99={Percentile(0.99):F3} мс; " +
                $"max={sorted[^1]:F3} мс";
        }

        private void CreateArchive(
            string sessionDirectory,
            string diagnosticsRoot)
        {
            string archivePath =
                Path.Combine(
                    diagnosticsRoot,
                    "vinyl-display-capture.zip");

            string temporaryArchivePath =
                archivePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                ZipFile.CreateFromDirectory(
                    sessionDirectory,
                    temporaryArchivePath,
                    CompressionLevel.Optimal,
                    includeBaseDirectory: false);

                File.Move(
                    temporaryArchivePath,
                    archivePath,
                    overwrite: true);
            }
            finally
            {
                if (Directory.Exists(sessionDirectory))
                    Directory.Delete(sessionDirectory, recursive: true);

                if (File.Exists(temporaryArchivePath))
                    File.Delete(temporaryArchivePath);
            }
        }

        private void TryWriteFailureArchive(Exception exception)
        {
            try
            {
                string root = GetDiagnosticsRoot();
                Directory.CreateDirectory(root);

                File.WriteAllText(
                    Path.Combine(root, "vinyl-display-capture-error.txt"),
                    "Не удалось сформировать архив захвата.\n\n" + exception,
                    new UTF8Encoding(false));
            }
            catch
            {
                // Диагностическая запись не должна влиять на завершение плеера.
            }
        }

        private static string GetDiagnosticsRoot()
        {
            string localAppData =
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);

            if (string.IsNullOrWhiteSpace(localAppData))
                throw new InvalidOperationException(
                    "Windows не вернула путь LocalApplicationData.");

            return Path.Combine(
                localAppData,
                "playerr",
                "Diagnostics");
        }

        private void ReleaseDxgiResources()
        {
            try
            {
                _duplication?.Dispose();
            }
            catch
            {
            }

            _duplication = null;

            try
            {
                _device?.Dispose();
            }
            catch
            {
            }

            _device = null;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(
            IntPtr hwnd,
            uint dwFlags);
    }
}
