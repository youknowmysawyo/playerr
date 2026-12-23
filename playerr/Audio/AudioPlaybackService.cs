using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using playerr;

namespace playerr.Audio
{
    /// <summary>
    /// Отвечает только за открытие и воспроизведение одного аудиофайла.
    ///
    /// Сервис не обращается к музыкальной библиотеке и не изменяет
    /// исходные аудиофайлы. Путь к файлу передаётся вызывающей стороной
    /// после разрешения TrackId через TrackRepository.
    /// </summary>
    public sealed class AudioPlaybackService : IDisposable, IAsyncDisposable
    {
        private readonly SemaphoreSlim _operationGate = new(1, 1);

        private AudioFileReader? _audioFile;
        private WasapiPlayer? _outputDevice;
        private string? _currentFilePath;
        private bool _disposed;
        private float _userVolume = 1.0f;
        private float _fadeLevel = 1.0f;

        public const int TrackFadeInDurationMilliseconds = 300;
        public const int PauseFadeDurationMilliseconds = 280;
        public const int ResumeFadeDurationMilliseconds = 300;
        public const int TrackSwitchFadeOutDurationMilliseconds = 400;


        /// <summary>
        /// Текущее состояние аудиоустройства.
        /// </summary>
        public PlaybackState State =>
            _outputDevice?.PlaybackState ?? NAudio.Wave.PlaybackState.Stopped;


        /// <summary>
        /// Позиция воспроизведения текущего файла.
        /// </summary>
        public TimeSpan Position =>
            _audioFile?.CurrentTime ?? TimeSpan.Zero;


        /// <summary>
        /// Полная продолжительность текущего файла.
        /// </summary>
        public TimeSpan Duration =>
            _audioFile?.TotalTime ?? TimeSpan.Zero;


        /// <summary>
        /// Полный путь к открытому файлу.
        /// </summary>
        public string? CurrentFilePath => _currentFilePath;


        /// <summary>
        /// Показывает, открыт ли аудиофайл.
        /// </summary>
        public bool HasCurrentTrack =>
            _audioFile != null && _outputDevice != null;


        /// <summary>
        /// Пользовательский уровень громкости от 0 до 1.
        /// </summary>
        public float Volume => _userVolume;


        /// <summary>
        /// Изменяет общую громкость, не нарушая текущий fade-переход.
        /// </summary>
        public void SetVolume(float volume)
        {
            ThrowIfDisposed();

            _userVolume = Math.Clamp(volume, 0.0f, 1.0f);

            if (_audioFile != null)
                ApplyEffectiveVolume(_audioFile);
        }


        /// <summary>
        /// Перемещает позицию текущей композиции. Состояние паузы сохраняется.
        /// Если композиция уже закончилась, переход к более ранней позиции
        /// снова запускает её воспроизведение.
        /// </summary>
        public void Seek(TimeSpan position)
        {
            ThrowIfDisposed();

            if (_audioFile == null)
                return;

            TimeSpan target = position;

            if (target < TimeSpan.Zero)
                target = TimeSpan.Zero;
            else if (target > _audioFile.TotalTime)
                target = _audioFile.TotalTime;

            _audioFile.CurrentTime = target;

            if (_outputDevice?.PlaybackState == PlaybackState.Stopped &&
                target < _audioFile.TotalTime)
            {
                _outputDevice.Play();
            }
        }


        /// <summary>
        /// Открывает файл и начинает его воспроизведение с начала.
        ///
        /// При смене композиции предыдущее WASAPI-устройство
        /// асинхронно освобождается до открытия следующего файла.
        /// </summary>
        public async Task PlayAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException(
                    "Путь к музыкальному файлу не может быть пустым.",
                    nameof(filePath));
            }

            string normalizedPath = Path.GetFullPath(filePath);

            if (!File.Exists(normalizedPath))
            {
                throw new FileNotFoundException(
                    "Музыкальный файл не найден.",
                    normalizedPath);
            }

            ArtistNavigationDiagnostics.RecordAudioOperation(
                "PlayAsync вызван",
                $"file={Path.GetFileName(normalizedPath)}; state={State}; hasTrack={HasCurrentTrack}",
                includeStackTrace: true);

            await _operationGate.WaitAsync(cancellationToken);

            ArtistNavigationDiagnostics.RecordAudioOperation(
                "PlayAsync получил operation gate",
                $"state={State}; hasTrack={HasCurrentTrack}");

            try
            {
                ThrowIfDisposed();

                await ReleaseCurrentPlaybackAsync();

                AudioFileReader? newAudioFile = null;
                WasapiPlayer? newOutputDevice = null;

                try
                {
                    // Открытие файла и чтение его заголовка выполняются
                    // вне UI-потока.
                    AudioFileReader openedAudioFile = await Task.Run(
                        () => new AudioFileReader(normalizedPath),
                        cancellationToken);

                    newAudioFile = openedAudioFile;

                    // Shared mode позволяет Windows сводить звук playerr
                    // с другими приложениями и автоматически согласовывать
                    // частоту дискретизации с устройством вывода.
                    newOutputDevice =
                        new WasapiPlayerBuilder().Build();

                    // Новая композиция начинает звучать с нулевой громкости,
                    // после чего плавно выходит на обычный уровень.
                    _fadeLevel = 0.0f;
                    openedAudioFile.Volume = 0.0f;

                    newOutputDevice.Init(openedAudioFile);
                    newOutputDevice.Play();

                    ArtistNavigationDiagnostics.RecordAudioOperation(
                        "PlayAsync вызвал outputDevice.Play",
                        $"state={newOutputDevice.PlaybackState}; file={Path.GetFileName(normalizedPath)}");

                    _audioFile = newAudioFile;
                    _outputDevice = newOutputDevice;
                    _currentFilePath = normalizedPath;

                    // Владение ресурсами передано полям сервиса.
                    newAudioFile = null;
                    newOutputDevice = null;

                    await FadeVolumeAsync(
                        _audioFile!,
                        startFadeLevel: 0.0f,
                        targetFadeLevel: 1.0f,
                        durationMilliseconds: TrackFadeInDurationMilliseconds);
                }
                catch
                {
                    if (newOutputDevice != null)
                    {
                        await newOutputDevice.DisposeAsync();
                    }

                    newAudioFile?.Dispose();
                    throw;
                }
            }
            finally
            {
                _operationGate.Release();
            }
        }


        /// <summary>
        /// Переключает текущую композицию между воспроизведением и паузой.
        ///
        /// Если композиция уже закончилась, повторный запуск начинается
        /// с её начала.
        /// </summary>
        public async Task PauseAsync(Action? onFadeStarted = null)
        {
            ArtistNavigationDiagnostics.RecordAudioOperation(
                "PauseAsync вызван",
                $"state={State}; hasTrack={HasCurrentTrack}",
                includeStackTrace: true);

            await _operationGate.WaitAsync();

            try
            {
                ThrowIfDisposed();

                if (_audioFile == null ||
                    _outputDevice == null ||
                    _outputDevice.PlaybackState != PlaybackState.Playing)
                {
                    return;
                }

                // Сначала плавно убираем звук, пока поток ещё играет,
                // и только затем ставим устройство на паузу.
                onFadeStarted?.Invoke();

                await FadeVolumeAsync(
                    _audioFile,
                    _fadeLevel,
                    targetFadeLevel: 0.0f,
                    durationMilliseconds: PauseFadeDurationMilliseconds);

                _outputDevice.Pause();

                ArtistNavigationDiagnostics.RecordAudioOperation(
                    "PauseAsync: устройство поставлено на паузу",
                    $"state={_outputDevice.PlaybackState}");
            }
            finally
            {
                _operationGate.Release();
            }
        }


        public async Task ResumeAsync(Action? onFadeStarted = null)
        {
            ArtistNavigationDiagnostics.RecordAudioOperation(
                "ResumeAsync вызван",
                $"state={State}; hasTrack={HasCurrentTrack}",
                includeStackTrace: true);

            await _operationGate.WaitAsync();

            try
            {
                ThrowIfDisposed();

                if (_audioFile == null || _outputDevice == null)
                    return;

                if (_audioFile.CurrentTime >= _audioFile.TotalTime)
                {
                    _audioFile.CurrentTime = TimeSpan.Zero;
                }

                if (_outputDevice.PlaybackState == PlaybackState.Playing)
                    return;

                // Возобновляем с нулевой громкости, чтобы звук
                // не появлялся скачком в первом же аудиобуфере.
                _fadeLevel = 0.0f;
                ApplyEffectiveVolume(_audioFile);
                _outputDevice.Play();

                ArtistNavigationDiagnostics.RecordAudioOperation(
                    "ResumeAsync: вызван outputDevice.Play",
                    $"state={_outputDevice.PlaybackState}");

                onFadeStarted?.Invoke();

                await FadeVolumeAsync(
                    _audioFile,
                    startFadeLevel: 0.0f,
                    targetFadeLevel: 1.0f,
                    durationMilliseconds: ResumeFadeDurationMilliseconds);
            }
            finally
            {
                _operationGate.Release();
            }
        }


        /// <summary>
        /// Перематывает текущую композицию в начало.
        ///
        /// Если воспроизведение было остановлено естественным окончанием
        /// файла, оно запускается снова. Пауза при перемотке сохраняется.
        /// </summary>
        public void RestartCurrentTrack()
        {
            ArtistNavigationDiagnostics.RecordAudioOperation(
                "RestartCurrentTrack вызван",
                $"state={State}; hasTrack={HasCurrentTrack}",
                includeStackTrace: true);

            ThrowIfDisposed();

            if (_audioFile == null || _outputDevice == null)
                return;

            PlaybackState previousState =
                _outputDevice.PlaybackState;

            _audioFile.CurrentTime = TimeSpan.Zero;

            if (previousState == PlaybackState.Stopped)
            {
                _outputDevice.Play();
            }
        }


        /// <summary>
        /// Асинхронно останавливает воспроизведение и освобождает
        /// открытые аудиоресурсы, не закрывая сам сервис.
        /// </summary>
        public async Task StopAsync()
        {
            ArtistNavigationDiagnostics.RecordAudioOperation(
                "StopAsync вызван",
                $"state={State}; hasTrack={HasCurrentTrack}; file={Path.GetFileName(_currentFilePath ?? string.Empty)}",
                includeStackTrace: true);

            await _operationGate.WaitAsync();

            try
            {
                ThrowIfDisposed();

                await ReleaseCurrentPlaybackAsync();

                ArtistNavigationDiagnostics.RecordAudioOperation(
                    "StopAsync завершил освобождение аудио",
                    $"state={State}; hasTrack={HasCurrentTrack}");
            }
            finally
            {
                _operationGate.Release();
            }
        }


        /// <summary>
        /// Освобождает аудиоустройство без блокировки UI-потока
        /// во время завершения потока воспроизведения.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            ArtistNavigationDiagnostics.RecordAudioOperation(
                "DisposeAsync вызван",
                $"state={State}; hasTrack={HasCurrentTrack}",
                includeStackTrace: true);

            await _operationGate.WaitAsync().ConfigureAwait(false);

            try
            {
                if (_disposed)
                    return;

                _disposed = true;

                await ReleaseCurrentPlaybackAsync()
                    .ConfigureAwait(false);
            }
            finally
            {
                _operationGate.Release();
            }
        }


        /// <summary>
        /// Синхронное освобождение ресурсов для завершения приложения.
        /// </summary>
        public void Dispose()
        {
            ArtistNavigationDiagnostics.RecordAudioOperation(
                "Dispose вызван",
                $"state={State}; hasTrack={HasCurrentTrack}",
                includeStackTrace: true);

            _operationGate.Wait();

            try
            {
                if (_disposed)
                    return;

                _disposed = true;
                ReleaseCurrentPlayback();
            }
            finally
            {
                _operationGate.Release();
            }
        }


        private async Task ReleaseCurrentPlaybackAsync()
        {
            ArtistNavigationDiagnostics.RecordAudioOperation(
                "ReleaseCurrentPlaybackAsync: вход",
                $"state={State}; hasTrack={HasCurrentTrack}; file={Path.GetFileName(_currentFilePath ?? string.Empty)}");

            WasapiPlayer? outputDevice = _outputDevice;
            AudioFileReader? audioFile = _audioFile;

            _outputDevice = null;
            _audioFile = null;
            _currentFilePath = null;

            // Сначала плавно убираем громкость, затем завершаем
            // аудиопоток и только после этого закрываем читаемый файл.
            try
            {
                if (audioFile != null &&
                    outputDevice?.PlaybackState == PlaybackState.Playing)
                {
                    await FadeVolumeAsync(
                        audioFile,
                        _fadeLevel,
                        targetFadeLevel: 0.0f,
                        durationMilliseconds: TrackSwitchFadeOutDurationMilliseconds);
                }
            }
            finally
            {
                try
                {
                    if (outputDevice != null)
                    {
                        await outputDevice.DisposeAsync();
                    }
                }
                finally
                {
                    audioFile?.Dispose();

                    ArtistNavigationDiagnostics.RecordAudioOperation(
                        "ReleaseCurrentPlaybackAsync: выход",
                        $"state={State}; hasTrack={HasCurrentTrack}");
                }
            }
        }


        private void ReleaseCurrentPlayback()
        {
            ArtistNavigationDiagnostics.RecordAudioOperation(
                "ReleaseCurrentPlayback: вход",
                $"state={State}; hasTrack={HasCurrentTrack}; file={Path.GetFileName(_currentFilePath ?? string.Empty)}");

            WasapiPlayer? outputDevice = _outputDevice;
            AudioFileReader? audioFile = _audioFile;

            _outputDevice = null;
            _audioFile = null;
            _currentFilePath = null;

            try
            {
                if (outputDevice != null)
                {
                    outputDevice.Stop();
                    outputDevice.Dispose();
                }
            }
            finally
            {
                audioFile?.Dispose();
            }
        }


        private async Task FadeVolumeAsync(
            AudioFileReader audioFile,
            float startFadeLevel,
            float targetFadeLevel,
            int durationMilliseconds)
        {
            const int intervalMilliseconds = 10;

            int steps = Math.Max(
                1,
                durationMilliseconds / intervalMilliseconds);

            _fadeLevel = startFadeLevel;
            ApplyEffectiveVolume(audioFile);

            for (int step = 1; step <= steps; step++)
            {
                await Task.Delay(intervalMilliseconds)
                    .ConfigureAwait(false);

                float linearProgress = (float)step / steps;
                float easedProgress;

                // Та же CubicEase EaseInOut, что используется обложкой.
                if (linearProgress < 0.5f)
                {
                    float doubledProgress = linearProgress * 2.0f;
                    easedProgress =
                        0.5f * doubledProgress *
                        doubledProgress * doubledProgress;
                }
                else
                {
                    float doubledRemaining =
                        (1.0f - linearProgress) * 2.0f;

                    easedProgress =
                        1.0f -
                        0.5f * doubledRemaining *
                        doubledRemaining * doubledRemaining;
                }

                _fadeLevel =
                    startFadeLevel +
                    (targetFadeLevel - startFadeLevel) * easedProgress;

                ApplyEffectiveVolume(audioFile);
            }

            _fadeLevel = targetFadeLevel;
            ApplyEffectiveVolume(audioFile);
        }


        private void ApplyEffectiveVolume(AudioFileReader audioFile)
        {
            audioFile.Volume = Math.Clamp(
                _userVolume * _fadeLevel,
                0.0f,
                1.0f);
        }


        private void ThrowIfDisposed()
        {
            ObjectDisposedException.ThrowIf(
                _disposed,
                this);
        }
    }
}
