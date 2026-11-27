using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClipGif.Models;
using ClipGif.Services;
using Microsoft.Win32;

namespace ClipGif;

public partial class MainWindow : Window
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".wmv", ".m4v", ".flv", ".ts", ".mts", ".gif", ".ogv", ".3gp"
    };

    private readonly VideoProbeService _probeService = new();
    private readonly PreviewService _previewService = new();
    private readonly ThumbnailService _thumbnailService = new();
    private readonly ExportService _exportService = new();

    private readonly DispatcherTimer _playbackTimer;
    private readonly DispatcherTimer _seekCoalesceTimer;
    private readonly Stopwatch _lastSeekStopwatch = Stopwatch.StartNew();

    private VideoInfo? _currentVideo;
    private MediaPlayer? _mediaPlayer;
    private string? _tempPreviewPath;
    private string? _lastExportedPath;
    private bool _isPlaying;
    private bool _isSeekingGuard;
    private bool _wasPlayingBeforeScrub;
    private Controls.TimelineDragMode _activeScrubMode;
    private double? _pendingSeekSeconds;
    private DateTime _ignoreLoopUntilUtc = DateTime.MinValue;
    private double _loopTargetSeconds;
    private DateTime _playStartedUtc = DateTime.MinValue;
    private double _playStartPosSeconds;
    private bool _isRecoveringPreview;

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _exportCts;

    public MainWindow()
    {
        InitializeComponent();

        _playbackTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _playbackTimer.Tick += PlaybackTimer_Tick;

        _seekCoalesceTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(35)
        };
        _seekCoalesceTimer.Tick += SeekCoalesceTimer_Tick;

        CropOverlay.CropChanged += CropOverlay_CropChanged;
        Timeline.SeekRequested += Timeline_SeekRequested;
        Timeline.TrimChanged += Timeline_TrimChanged;
        Timeline.ScrubStarted += Timeline_ScrubStarted;
        Timeline.ScrubEnded += Timeline_ScrubEnded;

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1 && File.Exists(args[1]) && IsSupportedVideoFile(args[1]))
        {
            await LoadVideoAsync(args[1]);
        }
    }

    public Task OpenVideoFileAsync(string filePath) => LoadVideoAsync(filePath);

    private static bool IsSupportedVideoFile(string path)
    {
        string ext = Path.GetExtension(path);
        return SupportedExtensions.Contains(ext);
    }

    private async void OpenVideoButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Vyberte video k úpravě",
            Filter = "Video soubory|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.wmv;*.m4v;*.flv;*.ts;*.mts;*.gif;*.ogv;*.3gp|Všechny soubory|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            await LoadVideoAsync(dlg.FileName);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Any(IsSupportedVideoFile))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_exportCts is not null) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            var videoFile = files.FirstOrDefault(IsSupportedVideoFile);
            if (videoFile is not null)
            {
                await LoadVideoAsync(videoFile);
            }
            else
            {
                MessageBox.Show(this,
                    "Tento formát souboru není podporován. Vyberte prosím video (MP4, MKV, MOV, WebM, AVI, WMV nebo GIF).",
                    "Nepodporovaný soubor",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
    }

    private async Task LoadVideoAsync(string filePath)
    {
        if (_exportCts is not null)
        {
            MessageBox.Show(this, "Nejprve dokončete nebo zrušte probíhající export.", "Probíhá export", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        CloseCurrentMedia();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        ShowLoading("Načítám video...");
        HideExportDoneBanner();

        try
        {
            var video = await _probeService.ProbeAsync(filePath, ct);

            if (!video.IsNativePreviewCompatible)
                ShowLoading("Připravuji plynulý náhled videa...");

            var preview = await _previewService.PreparePreviewAsync(video, forceTranscode: false, ct);
            if (preview.IsTemporary)
                _tempPreviewPath = preview.PreviewPath;

            var (player, naturalDur) = await OpenMediaPlayerWithFallbackAsync(preview.PreviewPath, video, ct);
            _mediaPlayer = player;

            double duration = video.DurationSeconds > 0
                ? video.DurationSeconds
                : (preview.ProbedDurationSeconds ?? naturalDur);

            if (duration <= 0)
                throw new InvalidOperationException("Nepodařilo se zjistit délku videa.");

            if (video.DurationSeconds <= 0)
            {
                video = new VideoInfo
                {
                    FilePath = video.FilePath,
                    FileName = video.FileName,
                    VideoStreamIndex = video.VideoStreamIndex,
                    CodedWidth = video.CodedWidth,
                    CodedHeight = video.CodedHeight,
                    DisplayWidth = video.DisplayWidth,
                    DisplayHeight = video.DisplayHeight,
                    RotationDegrees = video.RotationDegrees,
                    NeedsSarNormalization = video.NeedsSarNormalization,
                    DurationSeconds = duration,
                    Fps = video.Fps,
                    CodecName = video.CodecName,
                    PixelFormat = video.PixelFormat,
                    HasAudio = video.HasAudio,
                    IsNativePreviewCompatible = video.IsNativePreviewCompatible
                };
            }

            _currentVideo = video;

            // Attach DrawingImage for airspace-free rendering under CropOverlay
            var videoDrawing = new VideoDrawing
            {
                Player = player,
                Rect = new Rect(0, 0, Math.Max(1, player.NaturalVideoWidth), Math.Max(1, player.NaturalVideoHeight))
            };
            var drawingImage = new DrawingImage(videoDrawing);
            VideoImage.Source = drawingImage;

            // Prime MediaPlayer graph so ScrubbingEnabled updates frames reliably while paused
            player.Volume = 0;
            player.Play();
            player.Pause();
            player.Position = TimeSpan.Zero;
            player.Volume = MuteToggle.IsChecked == true ? 0 : 0.85;
            player.MediaEnded += MediaPlayer_MediaEnded;
            player.MediaFailed += MediaPlayer_RuntimeMediaFailed;

            // Initialize UI state
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            EditorVideoPanel.Visibility = Visibility.Visible;
            TimelinePanel.Visibility = Visibility.Visible;
            ExportPanel.Visibility = Visibility.Visible;
            FileInfoBadge.Visibility = Visibility.Visible;
            HideOutsideToggle.Visibility = Visibility.Visible;
            ResetCropButton.Visibility = Visibility.Visible;

            FileInfoText.Text = $"{video.FileName}  •  {video.ResolutionText}  •  {FormatDuration(duration)}";
            MuteToggle.Visibility = video.HasAudio ? Visibility.Visible : Visibility.Collapsed;

            CropOverlay.SetSourceDimensions(video.DisplayWidth, video.DisplayHeight, resetCrop: true);
            CropOverlay.SetHideOutsideCrop(HideOutsideToggle.IsChecked == true);
            Timeline.Initialize(duration);

            UpdateVideoFrameSize();
            UpdatePlaybackTimeText(0);
            UpdateTrimSummaryText();
            UpdateCropSummary();
            UpdateExportSummary();

            // Load filmstrip thumbnails asynchronously
            string thumbSource = _tempPreviewPath ?? video.FilePath;
            _ = LoadThumbnailsAsync(thumbSource, duration, ct);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another load or closing
        }
        catch (Exception ex)
        {
            CloseCurrentMedia();
            MessageBox.Show(this,
                $"Nepodařilo se otevřít video.\n\n{ex.Message}",
                "Chyba při načítání videa",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            HideLoading();
        }
    }

    private async Task<(MediaPlayer Player, double NaturalDurationSeconds)> OpenMediaPlayerWithFallbackAsync(
        string initialPreviewPath,
        VideoInfo video,
        CancellationToken ct)
    {
        try
        {
            return await TryOpenMediaPlayerAsync(initialPreviewPath, ct);
        }
        catch when (!ct.IsCancellationRequested && string.Equals(initialPreviewPath, video.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            ShowLoading("Převádím náhled do kompatibilního formátu...");
            var fallback = await _previewService.PreparePreviewAsync(video, forceTranscode: true, ct);
            if (fallback.IsTemporary)
                _tempPreviewPath = fallback.PreviewPath;

            return await TryOpenMediaPlayerAsync(fallback.PreviewPath, ct);
        }
    }

    private async Task<(MediaPlayer Player, double NaturalDurationSeconds)> TryOpenMediaPlayerAsync(
        string mediaPath,
        CancellationToken ct)
    {
        var player = new MediaPlayer
        {
            ScrubbingEnabled = true
        };

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnOpened(object? s, EventArgs e) => tcs.TrySetResult(true);
        void OnFailed(object? s, ExceptionEventArgs e) =>
            tcs.TrySetException(e.ErrorException ?? new InvalidOperationException("MediaPlayer nedokázal přehrát tento soubor."));

        player.MediaOpened += OnOpened;
        player.MediaFailed += OnFailed;

        using var cancelReg = ct.Register(() => tcs.TrySetCanceled(ct));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
        using var timeoutReg = timeoutCts.Token.Register(() =>
        {
            if (!ct.IsCancellationRequested)
                tcs.TrySetException(new TimeoutException("Vypršel čas při otevírání náhledu videa."));
        });

        try
        {
            player.Open(new Uri(mediaPath, UriKind.Absolute));
            await tcs.Task;

            if (player.NaturalVideoWidth <= 0 || player.NaturalVideoHeight <= 0)
                throw new InvalidOperationException("Video neobsahuje zobrazitelný obraz.");

            double natDur = player.NaturalDuration.HasTimeSpan
                ? player.NaturalDuration.TimeSpan.TotalSeconds
                : 0;

            return (player, natDur);
        }
        catch
        {
            player.MediaOpened -= OnOpened;
            player.MediaFailed -= OnFailed;
            player.Close();
            throw;
        }
        finally
        {
            player.MediaOpened -= OnOpened;
            player.MediaFailed -= OnFailed;
        }
    }

    private async Task LoadThumbnailsAsync(string mediaPath, double duration, CancellationToken ct)
    {
        try
        {
            var thumbs = await _thumbnailService.ExtractThumbnailsAsync(mediaPath, duration, 12, ct);
            if (!ct.IsCancellationRequested && thumbs.Count > 0)
            {
                Timeline.SetThumbnails(thumbs);
            }
        }
        catch
        {
            // Non-fatal: timeline works cleanly even without thumbnails
        }
    }

    private void CloseCurrentMedia()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        _playbackTimer.Stop();
        _seekCoalesceTimer.Stop();
        _pendingSeekSeconds = null;
        _isPlaying = false;
        _isRecoveringPreview = false;
        _ignoreLoopUntilUtc = DateTime.MinValue;
        PlayPauseButton.Content = "▶ Přehrát";

        VideoImage.Source = null;

        if (_mediaPlayer is not null)
        {
            try
            {
                _mediaPlayer.MediaEnded -= MediaPlayer_MediaEnded;
                _mediaPlayer.MediaFailed -= MediaPlayer_RuntimeMediaFailed;
                _mediaPlayer.Stop();
                _mediaPlayer.Close();
            }
            catch { }
            _mediaPlayer = null;
        }

        if (_tempPreviewPath is not null)
        {
            PreviewService.TryDeleteFile(_tempPreviewPath);
            _tempPreviewPath = null;
        }
    }

    private void VideoStageHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateVideoFrameSize();
    }

    private void UpdateVideoFrameSize()
    {
        if (_currentVideo is null) return;
        double availW = VideoStageHost.ActualWidth - 8;
        double availH = VideoStageHost.ActualHeight - 8;
        if (availW <= 10 || availH <= 10) return;

        double srcW = _currentVideo.DisplayWidth;
        double srcH = _currentVideo.DisplayHeight;
        if (srcW <= 0 || srcH <= 0) return;

        double scale = Math.Min(availW / srcW, availH / srcH);
        VideoFrameBox.Width = Math.Max(32, Math.Floor(srcW * scale));
        VideoFrameBox.Height = Math.Max(32, Math.Floor(srcH * scale));
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        TogglePlayPause();
    }

    private void TogglePlayPause()
    {
        if (_mediaPlayer is null || _currentVideo is null) return;

        if (_isPlaying)
        {
            PausePlayback();
        }
        else
        {
            double cur = Timeline.CurrentSeconds;
            if (LoopTrimCheckBox.IsChecked == true)
            {
                if (cur < Timeline.TrimStartSeconds - 0.03 || cur >= Timeline.TrimEndSeconds - 0.03)
                {
                    _loopTargetSeconds = Timeline.TrimStartSeconds;
                    _ignoreLoopUntilUtc = DateTime.UtcNow.AddMilliseconds(400);
                    SeekImmediate(Timeline.TrimStartSeconds);
                }
            }
            else if (cur >= _currentVideo.DurationSeconds - 0.03)
            {
                _loopTargetSeconds = 0;
                _ignoreLoopUntilUtc = DateTime.UtcNow.AddMilliseconds(400);
                SeekImmediate(0);
            }

            _playStartPosSeconds = Timeline.CurrentSeconds;
            _playStartedUtc = DateTime.UtcNow;
            _mediaPlayer.Play();
            _isPlaying = true;
            _playbackTimer.Start();
            PlayPauseButton.Content = "⏸ Pauza";
        }
    }

    private void PausePlayback()
    {
        _playbackTimer.Stop();
        _isPlaying = false;
        _mediaPlayer?.Pause();
        PlayPauseButton.Content = "▶ Přehrát";
    }

    private void PlaybackTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isPlaying || _mediaPlayer is null || _currentVideo is null) return;
        if (_isSeekingGuard) return;

        double pos = _mediaPlayer.Position.TotalSeconds;
        double trimStart = Timeline.TrimStartSeconds;
        double trimEnd = Timeline.TrimEndSeconds;

        // Wait for an async jump back to TrimStart to settle so we don't re-trigger loop on stale Position
        if (DateTime.UtcNow < _ignoreLoopUntilUtc)
        {
            if (pos >= trimEnd - 0.05 || pos < _loopTargetSeconds - 0.05)
            {
                Timeline.SetCurrentSeconds(_loopTargetSeconds);
                UpdatePlaybackTimeText(_loopTargetSeconds);
                return;
            }
            _ignoreLoopUntilUtc = DateTime.MinValue;
        }

        // Auto-recover if native Windows MediaFoundation stalls and refuses to advance frames for 1.5s
        if (Math.Abs(pos - _playStartPosSeconds) >= 0.02)
        {
            _playStartPosSeconds = pos;
            _playStartedUtc = DateTime.UtcNow;
        }
        else if (_tempPreviewPath is null &&
                 !_isRecoveringPreview &&
                 _currentVideo.DurationSeconds > 0.5 &&
                 (DateTime.UtcNow - _playStartedUtc).TotalMilliseconds > 1500)
        {
            _ = RecoverPreviewWithTranscodeAsync();
            return;
        }

        if (pos >= trimEnd - 0.015)
        {
            if (LoopTrimCheckBox.IsChecked == true)
            {
                _isSeekingGuard = true;
                _loopTargetSeconds = trimStart;
                _ignoreLoopUntilUtc = DateTime.UtcNow.AddMilliseconds(400);
                _playStartPosSeconds = trimStart;
                _playStartedUtc = DateTime.UtcNow;
                _mediaPlayer.Position = TimeSpan.FromSeconds(trimStart);
                Timeline.SetCurrentSeconds(trimStart);
                UpdatePlaybackTimeText(trimStart);
                _isSeekingGuard = false;
                return;
            }
            else if (pos >= _currentVideo.DurationSeconds - 0.02)
            {
                PausePlayback();
                pos = _currentVideo.DurationSeconds;
            }
        }

        Timeline.SetCurrentSeconds(pos);
        UpdatePlaybackTimeText(pos);
    }

    private void MediaPlayer_MediaEnded(object? sender, EventArgs e)
    {
        if (!_isPlaying || _mediaPlayer is null || _currentVideo is null) return;

        if (LoopTrimCheckBox.IsChecked == true)
        {
            _isSeekingGuard = true;
            double start = Timeline.TrimStartSeconds;
            _loopTargetSeconds = start;
            _ignoreLoopUntilUtc = DateTime.UtcNow.AddMilliseconds(400);
            _mediaPlayer.Position = TimeSpan.FromSeconds(start);
            _mediaPlayer.Play();
            Timeline.SetCurrentSeconds(start);
            UpdatePlaybackTimeText(start);
            _isSeekingGuard = false;
        }
        else
        {
            PausePlayback();
            Timeline.SetCurrentSeconds(_currentVideo.DurationSeconds);
            UpdatePlaybackTimeText(_currentVideo.DurationSeconds);
        }
    }

    private void MediaPlayer_RuntimeMediaFailed(object? sender, ExceptionEventArgs e)
    {
        _ = RecoverPreviewWithTranscodeAsync();
    }

    private async Task RecoverPreviewWithTranscodeAsync()
    {
        if (_currentVideo is null || _isRecoveringPreview || _tempPreviewPath is not null)
            return;

        _isRecoveringPreview = true;
        var video = _currentVideo;
        double resumeAt = Timeline.CurrentSeconds;
        bool wasPlaying = _isPlaying;

        PausePlayback();
        ShowLoading("Převádím náhled do kompatibilního formátu...");

        try
        {
            var ct = _loadCts?.Token ?? CancellationToken.None;
            var fallback = await _previewService.PreparePreviewAsync(video, forceTranscode: true, ct);
            if (!ReferenceEquals(_currentVideo, video)) return;

            if (fallback.IsTemporary)
                _tempPreviewPath = fallback.PreviewPath;

            var (player, _) = await TryOpenMediaPlayerAsync(fallback.PreviewPath, ct);
            if (!ReferenceEquals(_currentVideo, video))
            {
                player.Close();
                return;
            }

            if (_mediaPlayer is not null)
            {
                _mediaPlayer.MediaEnded -= MediaPlayer_MediaEnded;
                _mediaPlayer.MediaFailed -= MediaPlayer_RuntimeMediaFailed;
                _mediaPlayer.Stop();
                _mediaPlayer.Close();
            }

            _mediaPlayer = player;
            var videoDrawing = new VideoDrawing
            {
                Player = player,
                Rect = new Rect(0, 0, Math.Max(1, player.NaturalVideoWidth), Math.Max(1, player.NaturalVideoHeight))
            };
            VideoImage.Source = new DrawingImage(videoDrawing);

            player.Volume = 0;
            player.Play();
            player.Pause();
            player.Volume = MuteToggle.IsChecked == true ? 0 : 0.85;
            player.MediaEnded += MediaPlayer_MediaEnded;
            player.MediaFailed += MediaPlayer_RuntimeMediaFailed;
            SeekImmediate(resumeAt);

            if (wasPlaying)
                TogglePlayPause();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Náhled videa selhal.\n\n{ex.Message}", "Chyba přehrávání", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isRecoveringPreview = false;
            HideLoading();
        }
    }

    private void Timeline_ScrubStarted(object? sender, Controls.TimelineDragMode mode)
    {
        _activeScrubMode = mode;
        _wasPlayingBeforeScrub = _isPlaying;
        if (_isPlaying)
            PausePlayback();
    }

    private void Timeline_SeekRequested(object? sender, double seconds)
    {
        UpdatePlaybackTimeText(seconds);
        _pendingSeekSeconds = seconds;

        if (_lastSeekStopwatch.ElapsedMilliseconds >= 35)
        {
            FlushPendingSeek();
        }
        else if (!_seekCoalesceTimer.IsEnabled)
        {
            _seekCoalesceTimer.Start();
        }
    }

    private void Timeline_ScrubEnded(object? sender, Controls.TimelineDragMode mode)
    {
        _seekCoalesceTimer.Stop();
        FlushPendingSeek();

        bool shouldResume = _wasPlayingBeforeScrub && _activeScrubMode == Controls.TimelineDragMode.Playhead;
        _wasPlayingBeforeScrub = false;
        _activeScrubMode = Controls.TimelineDragMode.None;

        if (shouldResume && _mediaPlayer is not null && _currentVideo is not null)
        {
            _playStartPosSeconds = Timeline.CurrentSeconds;
            _playStartedUtc = DateTime.UtcNow;
            _mediaPlayer.Play();
            _isPlaying = true;
            _playbackTimer.Start();
            PlayPauseButton.Content = "⏸ Pauza";
        }
    }

    private void SeekCoalesceTimer_Tick(object? sender, EventArgs e)
    {
        _seekCoalesceTimer.Stop();
        FlushPendingSeek();
    }

    private void FlushPendingSeek()
    {
        if (_pendingSeekSeconds is not double target) return;
        _pendingSeekSeconds = null;
        SeekImmediate(target);
    }

    private void SeekImmediate(double seconds)
    {
        if (_mediaPlayer is null || _currentVideo is null) return;
        double maxPos = Math.Max(0, _currentVideo.DurationSeconds - 0.02);
        double clamped = Math.Clamp(seconds, 0, maxPos);
        _mediaPlayer.Position = TimeSpan.FromSeconds(clamped);
        Timeline.SetCurrentSeconds(clamped);
        UpdatePlaybackTimeText(clamped);
        _lastSeekStopwatch.Restart();
    }

    private void Timeline_TrimChanged(object? sender, (double Start, double End) range)
    {
        UpdateTrimSummaryText();
        UpdateExportSummary();
        HideExportDoneBanner();
    }

    private void SetTrimStartHere_Click(object sender, RoutedEventArgs e)
    {
        if (_currentVideo is null) return;
        double cur = Timeline.CurrentSeconds;
        double minDur = Math.Min(0.1, _currentVideo.DurationSeconds);
        double newEnd = Math.Max(Timeline.TrimEndSeconds, Math.Min(_currentVideo.DurationSeconds, cur + minDur));
        Timeline.SetTrim(cur, newEnd, notify: true);
    }

    private void SetTrimEndHere_Click(object sender, RoutedEventArgs e)
    {
        if (_currentVideo is null) return;
        double cur = Timeline.CurrentSeconds;
        double minDur = Math.Min(0.1, _currentVideo.DurationSeconds);
        double newStart = Math.Min(Timeline.TrimStartSeconds, Math.Max(0, cur - minDur));
        Timeline.SetTrim(newStart, cur, notify: true);
    }

    private void CropOverlay_CropChanged(object? sender, CropRect e)
    {
        UpdateCropSummary();
        UpdateExportSummary();
        HideExportDoneBanner();
    }

    private void ResetCropButton_Click(object sender, RoutedEventArgs e)
    {
        CropOverlay.ResetCrop(notify: true);
    }

    private void HideOutsideToggle_Changed(object sender, RoutedEventArgs e)
    {
        CropOverlay.SetHideOutsideCrop(HideOutsideToggle.IsChecked == true);
    }

    private void MuteToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool muted = MuteToggle.IsChecked == true;
        MuteToggle.Content = muted ? "🔇" : "🔊";
        if (_mediaPlayer is not null)
            _mediaPlayer.Volume = muted ? 0 : 0.85;
    }

    private void ExportOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateExportButtonLabel();
        UpdateExportSummary();
        HideExportDoneBanner();
    }

    private void WidthPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateExportSummary();
        HideExportDoneBanner();
    }

    private ExportFormat SelectedFormat =>
        FormatMp4Radio.IsChecked == true ? ExportFormat.Mp4 : ExportFormat.Gif;

    private int SelectedFps
    {
        get
        {
            if (Fps10Radio.IsChecked == true) return 10;
            if (Fps20Radio.IsChecked == true) return 20;
            if (Fps24Radio.IsChecked == true) return 24;
            if (Fps30Radio.IsChecked == true) return 30;
            return 15;
        }
    }

    private int SelectedMaxWidth
    {
        get
        {
            if (WidthPresetCombo.SelectedItem is ComboBoxItem item &&
                item.Tag is string tagStr &&
                int.TryParse(tagStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w))
            {
                return w;
            }
            return 0;
        }
    }

    private void UpdateExportButtonLabel()
    {
        ExportButton.Content = SelectedFormat == ExportFormat.Gif ? "Exportovat GIF" : "Exportovat MP4";
    }

    private void UpdatePlaybackTimeText(double currentSeconds)
    {
        double total = _currentVideo?.DurationSeconds ?? 0;
        PlaybackTimeText.Text = $"{FormatDuration(currentSeconds)} / {FormatDuration(total)}";
    }

    private void UpdateTrimSummaryText()
    {
        double dur = Math.Max(0, Timeline.TrimEndSeconds - Timeline.TrimStartSeconds);
        TrimRangeText.Text = $"Výběr: {FormatDuration(Timeline.TrimStartSeconds)} – {FormatDuration(Timeline.TrimEndSeconds)}  •  Délka: {dur:0.00} s";
    }

    private void UpdateCropSummary()
    {
        if (_currentVideo is null) return;
        var crop = CropOverlay.Crop;
        bool isFull = crop.IsFullFrame(_currentVideo.DisplayWidth, _currentVideo.DisplayHeight);
        ResetCropButton.IsEnabled = !isFull;

        if (isFull)
        {
            CropSummaryText.Text = $"Výřez: {crop.Width} × {crop.Height} px (celý obraz)";
            return;
        }

        var trimmed = new List<string>();
        int topCut = crop.Y;
        int bottomCut = _currentVideo.DisplayHeight - crop.Bottom;
        int leftCut = crop.X;
        int rightCut = _currentVideo.DisplayWidth - crop.Right;

        if (topCut > 0) trimmed.Add($"nahoře −{topCut} px");
        if (bottomCut > 0) trimmed.Add($"dole −{bottomCut} px");
        if (leftCut > 0) trimmed.Add($"vlevo −{leftCut} px");
        if (rightCut > 0) trimmed.Add($"vpravo −{rightCut} px");

        CropSummaryText.Text = $"Výřez: {crop.Width} × {crop.Height} px ({string.Join(", ", trimmed)})";
    }

    private void UpdateExportSummary()
    {
        if (_currentVideo is null) return;
        var crop = CropOverlay.Crop;
        int outW = crop.Width;
        int outH = crop.Height;
        int maxW = SelectedMaxWidth;
        if (maxW > 0 && outW > maxW)
        {
            outH = Math.Max(1, (int)Math.Round(outH * (maxW / (double)outW)));
            outW = maxW;
        }

        if (SelectedFormat == ExportFormat.Mp4)
        {
            outW = Math.Max(2, outW - (outW % 2));
            outH = Math.Max(2, outH - (outH % 2));
        }

        double dur = Math.Max(0.1, Timeline.TrimEndSeconds - Timeline.TrimStartSeconds);
        string fmt = SelectedFormat == ExportFormat.Gif ? "GIF" : "MP4";
        string hint = SelectedFormat == ExportFormat.Gif && dur > 15.0
            ? "  (delší GIF může mít větší soubor)"
            : string.Empty;

        ExportSummaryText.Text = $"Výstup: {fmt} • {outW} × {outH} px • {SelectedFps} FPS • {dur:0.0} s{hint}";
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentVideo is null || _exportCts is not null) return;
        if (_isPlaying) PausePlayback();

        var format = SelectedFormat;
        string ext = format == ExportFormat.Gif ? ".gif" : ".mp4";
        string baseName = Path.GetFileNameWithoutExtension(_currentVideo.FileName);
        bool cropped = !CropOverlay.Crop.IsFullFrame(_currentVideo.DisplayWidth, _currentVideo.DisplayHeight);
        string suffix = cropped ? "_crop" : "_clip";

        var dlg = new SaveFileDialog
        {
            Title = format == ExportFormat.Gif ? "Uložit GIF" : "Uložit MP4 video",
            InitialDirectory = Path.GetDirectoryName(_currentVideo.FilePath),
            FileName = $"{baseName}{suffix}{ext}",
            Filter = format == ExportFormat.Gif
                ? "Animovaný GIF (*.gif)|*.gif"
                : "Video MP4 (*.mp4)|*.mp4",
            DefaultExt = ext
        };

        if (dlg.ShowDialog(this) != true) return;

        var options = new ExportOptions
        {
            Format = format,
            Fps = SelectedFps,
            MaxWidth = SelectedMaxWidth,
            TrimStartSeconds = Timeline.TrimStartSeconds,
            TrimEndSeconds = Timeline.TrimEndSeconds,
            Crop = CropOverlay.Crop,
            OutputPath = dlg.FileName
        };

        await RunExportAsync(_currentVideo, options);
    }

    private async Task RunExportAsync(VideoInfo video, ExportOptions options)
    {
        _exportCts = new CancellationTokenSource();
        var ct = _exportCts.Token;

        SetExportUiBusy(true);
        ExportProgressBar.Value = 0;
        ExportProgressLabel.Text = options.Format == ExportFormat.Gif
            ? "Analyzuji barvy (1/2)..."
            : "Exportuji MP4... 0 %";

        var progress = new Progress<ExportProgress>(p =>
        {
            ExportProgressBar.Value = p.Percent;
            ExportProgressLabel.Text = p.StatusText;
        });

        try
        {
            var result = await _exportService.ExportAsync(video, options, progress, ct);
            _lastExportedPath = result.OutputPath;

            ExportDoneText.Text = $"Hotovo • {FormatBytes(result.FileSizeBytes)}";
            ExportDonePanel.Visibility = Visibility.Visible;
            ExportSummaryText.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            ExportSummaryText.Text = "Export byl zrušen.";
            ExportSummaryText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"Export se nezdařil.\n\n{ex.Message}",
                "Chyba exportu",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _exportCts?.Dispose();
            _exportCts = null;
            SetExportUiBusy(false);
        }
    }

    private void CancelExportButton_Click(object sender, RoutedEventArgs e)
    {
        _exportCts?.Cancel();
    }

    private void SetExportUiBusy(bool busy)
    {
        ExportButton.IsEnabled = !busy;
        OpenVideoButton.IsEnabled = !busy;
        FormatGifRadio.IsEnabled = !busy;
        FormatMp4Radio.IsEnabled = !busy;
        Fps10Radio.IsEnabled = !busy;
        Fps15Radio.IsEnabled = !busy;
        Fps20Radio.IsEnabled = !busy;
        Fps24Radio.IsEnabled = !busy;
        Fps30Radio.IsEnabled = !busy;
        WidthPresetCombo.IsEnabled = !busy;

        ExportProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
        {
            ExportSummaryText.Visibility = Visibility.Collapsed;
            ExportDonePanel.Visibility = Visibility.Collapsed;
        }
        else if (ExportDonePanel.Visibility != Visibility.Visible)
        {
            ExportSummaryText.Visibility = Visibility.Visible;
        }
    }

    private void HideExportDoneBanner()
    {
        ExportDonePanel.Visibility = Visibility.Collapsed;
        if (_exportCts is null)
            ExportSummaryText.Visibility = Visibility.Visible;
    }

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastExportedPath) || !File.Exists(_lastExportedPath)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastExportedPath}\"")
        {
            UseShellExecute = true
        });
    }

    private void OpenOutputFile_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastExportedPath) || !File.Exists(_lastExportedPath)) return;
        Process.Start(new ProcessStartInfo(_lastExportedPath)
        {
            UseShellExecute = true
        });
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_currentVideo is null || _exportCts is not null) return;

        switch (e.Key)
        {
            case Key.Space:
                TogglePlayPause();
                e.Handled = true;
                break;
            case Key.I:
                SetTrimStartHere_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.O:
                SetTrimEndHere_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Left:
                if (_isPlaying) PausePlayback();
                SeekImmediate(Timeline.CurrentSeconds - 0.1);
                e.Handled = true;
                break;
            case Key.Right:
                if (_isPlaying) PausePlayback();
                SeekImmediate(Timeline.CurrentSeconds + 0.1);
                e.Handled = true;
                break;
        }
    }

    private void ShowLoading(string message)
    {
        LoadingOverlayText.Text = message;
        LoadingOverlay.Visibility = Visibility.Visible;
    }

    private void HideLoading()
    {
        LoadingOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _exportCts?.Cancel();
        CloseCurrentMedia();
        _previewService.CleanupAll();
    }

    private static string FormatDuration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        int tenths = ts.Milliseconds / 100;
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}.{tenths}";
        return $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}.{tenths}";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes / (1024.0 * 1024.0):0.00} MB";
    }
}
