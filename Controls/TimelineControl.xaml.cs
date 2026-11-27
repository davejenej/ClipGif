using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace ClipGif.Controls;

public enum TimelineDragMode
{
    None,
    Playhead,
    TrimStart,
    TrimEnd
}

public static class TimelineMath
{
    public static (double Start, double End) ApplyTrimDrag(
        double start,
        double end,
        double duration,
        TimelineDragMode mode,
        double targetSeconds,
        double minTrimSeconds = 0.1)
    {
        if (duration <= 0) return (0, 0);
        double effMin = Math.Min(minTrimSeconds, duration);

        if (mode == TimelineDragMode.TrimStart)
        {
            double newStart = Math.Clamp(targetSeconds, 0, Math.Max(0, end - effMin));
            return (newStart, end);
        }

        if (mode == TimelineDragMode.TrimEnd)
        {
            double newEnd = Math.Clamp(targetSeconds, Math.Min(duration, start + effMin), duration);
            return (start, newEnd);
        }

        return (start, end);
    }
}

public partial class TimelineControl : UserControl
{
    private static readonly SolidColorBrush TickLineBrush = new(Color.FromRgb(75, 84, 104));
    private static readonly SolidColorBrush TickTextBrush = new(Color.FromRgb(142, 152, 175));

    private double _durationSeconds;
    private double _currentSeconds;
    private double _trimStartSeconds;
    private double _trimEndSeconds;

    private TimelineDragMode _dragMode = TimelineDragMode.None;
    private UIElement? _capturedElement;

    public event EventHandler<double>? SeekRequested;
    public event EventHandler<(double Start, double End)>? TrimChanged;
    public event EventHandler<TimelineDragMode>? ScrubStarted;
    public event EventHandler<TimelineDragMode>? ScrubEnded;

    public TimelineControl()
    {
        InitializeComponent();
        UpdateVisuals();
    }

    public double DurationSeconds => _durationSeconds;
    public double CurrentSeconds => _currentSeconds;
    public double TrimStartSeconds => _trimStartSeconds;
    public double TrimEndSeconds => _trimEndSeconds;

    public void Initialize(double durationSeconds)
    {
        _durationSeconds = Math.Max(0, durationSeconds);
        _currentSeconds = 0;
        _trimStartSeconds = 0;
        _trimEndSeconds = _durationSeconds;
        ThumbnailsList.ItemsSource = null;
        RebuildTicks();
        UpdateVisuals();
    }

    public void SetThumbnails(IReadOnlyList<BitmapImage> thumbnails)
    {
        ThumbnailsList.ItemsSource = thumbnails;
    }

    public void SetCurrentSeconds(double seconds)
    {
        _currentSeconds = _durationSeconds > 0 ? Math.Clamp(seconds, 0, _durationSeconds) : 0;
        UpdateVisuals();
    }

    public void SetTrim(double startSeconds, double endSeconds, bool notify = false)
    {
        if (_durationSeconds <= 0) return;

        double effMin = Math.Min(0.1, _durationSeconds);
        double clampedStart = Math.Clamp(startSeconds, 0, Math.Max(0, _durationSeconds - effMin));
        double clampedEnd = Math.Clamp(endSeconds, Math.Min(_durationSeconds, clampedStart + effMin), _durationSeconds);

        _trimStartSeconds = clampedStart;
        _trimEndSeconds = clampedEnd;
        UpdateVisuals();
        if (notify) TrimChanged?.Invoke(this, (_trimStartSeconds, _trimEndSeconds));
    }

    private void Track_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RebuildTicks();
        UpdateVisuals();
    }

    private void TrimHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_durationSeconds <= 0) return;
        if (sender is not UIElement el) return;

        _dragMode = ReferenceEquals(sender, LeftTrimHandle)
            ? TimelineDragMode.TrimStart
            : TimelineDragMode.TrimEnd;

        _capturedElement = el;
        el.LostMouseCapture += Element_LostMouseCapture;
        el.CaptureMouse();
        ScrubStarted?.Invoke(this, _dragMode);
        e.Handled = true;
    }

    private void RulerOrTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_durationSeconds <= 0) return;
        if (sender is not UIElement el) return;

        _dragMode = TimelineDragMode.Playhead;
        _capturedElement = el;
        el.LostMouseCapture += Element_LostMouseCapture;
        el.CaptureMouse();
        ScrubStarted?.Invoke(this, _dragMode);
        HandlePointerMove(e.GetPosition(TrackCanvas));
        e.Handled = true;
    }

    private void Timeline_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragMode == TimelineDragMode.None) return;
        HandlePointerMove(e.GetPosition(TrackCanvas));
    }

    private void Timeline_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndDrag(releaseCapture: true);
        if (e is not null) e.Handled = true;
    }

    private void Element_LostMouseCapture(object sender, MouseEventArgs e)
    {
        EndDrag(releaseCapture: false);
    }

    private void EndDrag(bool releaseCapture)
    {
        if (_dragMode == TimelineDragMode.None) return;
        var endedMode = _dragMode;
        _dragMode = TimelineDragMode.None;
        if (_capturedElement is not null)
        {
            _capturedElement.LostMouseCapture -= Element_LostMouseCapture;
            if (releaseCapture && _capturedElement.IsMouseCaptured)
                _capturedElement.ReleaseMouseCapture();
            _capturedElement = null;
        }
        ScrubEnded?.Invoke(this, endedMode);
    }

    private void HandlePointerMove(Point pos)
    {
        double w = TrackCanvas.ActualWidth;
        if (w <= 1 || _durationSeconds <= 0) return;

        double targetSeconds = Math.Clamp(pos.X / w, 0, 1) * _durationSeconds;

        if (_dragMode == TimelineDragMode.Playhead)
        {
            _currentSeconds = targetSeconds;
            UpdateVisuals();
            SeekRequested?.Invoke(this, targetSeconds);
        }
        else if (_dragMode is TimelineDragMode.TrimStart or TimelineDragMode.TrimEnd)
        {
            var (newStart, newEnd) = TimelineMath.ApplyTrimDrag(
                _trimStartSeconds,
                _trimEndSeconds,
                _durationSeconds,
                _dragMode,
                targetSeconds);

            bool changed = Math.Abs(newStart - _trimStartSeconds) > 0.0001 ||
                           Math.Abs(newEnd - _trimEndSeconds) > 0.0001;

            _trimStartSeconds = newStart;
            _trimEndSeconds = newEnd;

            double edgeTime = _dragMode == TimelineDragMode.TrimStart ? newStart : newEnd;
            _currentSeconds = edgeTime;
            UpdateVisuals();

            if (changed)
                TrimChanged?.Invoke(this, (_trimStartSeconds, _trimEndSeconds));

            SeekRequested?.Invoke(this, edgeTime);
        }
    }

    private void RebuildTicks()
    {
        TicksLayer.Children.Clear();
        double w = RulerCanvas.ActualWidth;
        if (w <= 20 || _durationSeconds <= 0) return;

        double targetTickCount = Math.Max(2, Math.Floor(w / 85.0));
        double rawStep = _durationSeconds / targetTickCount;
        double[] niceSteps = [0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600];
        double step = niceSteps.FirstOrDefault(s => s >= rawStep);
        if (step <= 0) step = Math.Ceiling(rawStep / 60.0) * 60.0;

        for (double t = 0; t <= _durationSeconds + 0.0001; t += step)
        {
            double x = Math.Clamp(t / _durationSeconds * w, 0, w);

            var line = new Line
            {
                X1 = x, X2 = x,
                Y1 = 16, Y2 = 23,
                Stroke = TickLineBrush,
                StrokeThickness = 1
            };
            TicksLayer.Children.Add(line);

            var label = new TextBlock
            {
                Text = FormatTickTime(t, step < 1.0),
                Foreground = TickTextBrush,
                FontSize = 10.5
            };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double labelLeft = Math.Clamp(x - label.DesiredSize.Width / 2.0, 0, Math.Max(0, w - label.DesiredSize.Width));
            Canvas.SetLeft(label, labelLeft);
            Canvas.SetTop(label, 0);
            TicksLayer.Children.Add(label);
        }
    }

    private void UpdateVisuals()
    {
        double w = TrackCanvas.ActualWidth;
        double h = TrackCanvas.ActualHeight;
        if (w <= 1 || h <= 1)
            return;

        if (_durationSeconds <= 0)
        {
            LeftMask.Width = 0;
            RightMask.Width = 0;
            SelectionHighlight.Width = w;
            SelectionHighlight.Height = h;
            return;
        }

        double xStart = Math.Clamp(_trimStartSeconds / _durationSeconds * w, 0, w);
        double xEnd = Math.Clamp(_trimEndSeconds / _durationSeconds * w, xStart, w);
        double xCur = Math.Clamp(_currentSeconds / _durationSeconds * w, 0, w);

        // Masks outside trim range
        Canvas.SetLeft(LeftMask, 0);
        Canvas.SetTop(LeftMask, 0);
        LeftMask.Width = Math.Max(0, xStart);
        LeftMask.Height = Math.Max(0, h);

        Canvas.SetLeft(RightMask, xEnd);
        Canvas.SetTop(RightMask, 0);
        RightMask.Width = Math.Max(0, w - xEnd);
        RightMask.Height = Math.Max(0, h);

        // Selection frame
        Canvas.SetLeft(SelectionHighlight, xStart);
        Canvas.SetTop(SelectionHighlight, 0);
        SelectionHighlight.Width = Math.Max(0, xEnd - xStart);
        SelectionHighlight.Height = Math.Max(0, h);

        // Trim handles sit cleanly right outside the active edge
        Canvas.SetLeft(LeftTrimHandle, xStart - LeftTrimHandle.Width);
        Canvas.SetTop(LeftTrimHandle, 0);
        LeftTrimHandle.Height = Math.Max(0, h);

        Canvas.SetLeft(RightTrimHandle, xEnd);
        Canvas.SetTop(RightTrimHandle, 0);
        RightTrimHandle.Height = Math.Max(0, h);

        // Playhead bar
        Canvas.SetLeft(PlayheadShadow, xCur - 2);
        Canvas.SetTop(PlayheadShadow, 0);
        PlayheadShadow.Height = Math.Max(0, h);

        Canvas.SetLeft(PlayheadLine, xCur - 1);
        Canvas.SetTop(PlayheadLine, 0);
        PlayheadLine.Height = Math.Max(0, h);

        // Ruler knob
        double rulerW = RulerCanvas.ActualWidth;
        double knobX = rulerW > 1 ? Math.Clamp(_currentSeconds / _durationSeconds * rulerW, 0, rulerW) : xCur;
        Canvas.SetLeft(PlayheadKnob, knobX - 6);
        Canvas.SetTop(PlayheadKnob, 10);
    }

    private static string FormatTickTime(double seconds, bool showTenths)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (ts.TotalHours >= 1)
            return ts.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);
        if (showTenths)
            return $"{(int)ts.TotalMinutes}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
        return $"{(int)ts.TotalMinutes}:{ts.Seconds:00}";
    }
}
