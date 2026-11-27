using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipGif.Models;

namespace ClipGif.Controls;

public enum CropDragMode
{
    None,
    Move,
    Top,
    Bottom,
    Left,
    Right,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight
}

public static class CropDragMath
{
    public static CropRect ApplyDrag(
        CropRect startCrop,
        CropDragMode mode,
        int dxSource,
        int dySource,
        int sourceWidth,
        int sourceHeight,
        int minSize = 32)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            return startCrop;

        int effMinW = Math.Min(minSize, sourceWidth);
        int effMinH = Math.Min(minSize, sourceHeight);

        int left = startCrop.X;
        int top = startCrop.Y;
        int right = startCrop.Right;
        int bottom = startCrop.Bottom;

        switch (mode)
        {
            case CropDragMode.Move:
            {
                int newX = Math.Clamp(left + dxSource, 0, sourceWidth - startCrop.Width);
                int newY = Math.Clamp(top + dySource, 0, sourceHeight - startCrop.Height);
                return new CropRect(newX, newY, startCrop.Width, startCrop.Height);
            }
            case CropDragMode.Left:
                left = Math.Clamp(left + dxSource, 0, right - effMinW);
                break;
            case CropDragMode.Right:
                right = Math.Clamp(right + dxSource, left + effMinW, sourceWidth);
                break;
            case CropDragMode.Top:
                top = Math.Clamp(top + dySource, 0, bottom - effMinH);
                break;
            case CropDragMode.Bottom:
                bottom = Math.Clamp(bottom + dySource, top + effMinH, sourceHeight);
                break;
            case CropDragMode.TopLeft:
                left = Math.Clamp(left + dxSource, 0, right - effMinW);
                top = Math.Clamp(top + dySource, 0, bottom - effMinH);
                break;
            case CropDragMode.TopRight:
                right = Math.Clamp(right + dxSource, left + effMinW, sourceWidth);
                top = Math.Clamp(top + dySource, 0, bottom - effMinH);
                break;
            case CropDragMode.BottomLeft:
                left = Math.Clamp(left + dxSource, 0, right - effMinW);
                bottom = Math.Clamp(bottom + dySource, top + effMinH, sourceHeight);
                break;
            case CropDragMode.BottomRight:
                right = Math.Clamp(right + dxSource, left + effMinW, sourceWidth);
                bottom = Math.Clamp(bottom + dySource, top + effMinH, sourceHeight);
                break;
        }

        return new CropRect(left, top, right - left, bottom - top).Clamp(sourceWidth, sourceHeight, minSize);
    }
}

public partial class CropOverlayControl : UserControl
{
    private static readonly SolidColorBrush DimMaskBrush = new(Color.FromArgb(160, 11, 13, 18));
    private static readonly SolidColorBrush OpaqueMaskBrush = new(Color.FromArgb(255, 17, 19, 24));

    private int _sourceWidth = 1920;
    private int _sourceHeight = 1080;
    private CropRect _crop = CropRect.Full(1920, 1080);
    private bool _hideOutsideCrop;

    private CropDragMode _dragMode = CropDragMode.None;
    private Point _dragStartPoint;
    private CropRect _dragStartCrop;
    private UIElement? _capturedElement;

    public event EventHandler<CropRect>? CropChanged;

    public CropOverlayControl()
    {
        InitializeComponent();
        UpdateVisuals();
    }

    public int SourceWidth => _sourceWidth;
    public int SourceHeight => _sourceHeight;
    public CropRect Crop => _crop;

    public void SetSourceDimensions(int sourceWidth, int sourceHeight, bool resetCrop = true)
    {
        _sourceWidth = Math.Max(1, sourceWidth);
        _sourceHeight = Math.Max(1, sourceHeight);
        _crop = resetCrop
            ? CropRect.Full(_sourceWidth, _sourceHeight)
            : _crop.Clamp(_sourceWidth, _sourceHeight);
        UpdateVisuals();
    }

    public void SetCrop(CropRect crop, bool notify = false)
    {
        var clamped = crop.Clamp(_sourceWidth, _sourceHeight);
        if (clamped == _crop) return;
        _crop = clamped;
        UpdateVisuals();
        if (notify) CropChanged?.Invoke(this, _crop);
    }

    public void ResetCrop(bool notify = true)
    {
        SetCrop(CropRect.Full(_sourceWidth, _sourceHeight), notify);
    }

    public void SetHideOutsideCrop(bool hide)
    {
        _hideOutsideCrop = hide;
        var brush = hide ? OpaqueMaskBrush : DimMaskBrush;
        MaskTop.Fill = brush;
        MaskBottom.Fill = brush;
        MaskLeft.Fill = brush;
        MaskRight.Fill = brush;
        CropBorder.Opacity = hide ? 0.35 : 1.0;
        CropOuterShadow.Opacity = hide ? 0.0 : 1.0;
    }

    private void OverlayCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateVisuals();
    }

    private void Handle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (OverlayCanvas.ActualWidth <= 1 || OverlayCanvas.ActualHeight <= 1) return;
        if (sender is not UIElement element) return;

        _dragMode = sender switch
        {
            var s when ReferenceEquals(s, MoveHitRect) => CropDragMode.Move,
            var s when ReferenceEquals(s, HandleTop) => CropDragMode.Top,
            var s when ReferenceEquals(s, HandleBottom) => CropDragMode.Bottom,
            var s when ReferenceEquals(s, HandleLeft) => CropDragMode.Left,
            var s when ReferenceEquals(s, HandleRight) => CropDragMode.Right,
            var s when ReferenceEquals(s, HandleTopLeft) => CropDragMode.TopLeft,
            var s when ReferenceEquals(s, HandleTopRight) => CropDragMode.TopRight,
            var s when ReferenceEquals(s, HandleBottomLeft) => CropDragMode.BottomLeft,
            var s when ReferenceEquals(s, HandleBottomRight) => CropDragMode.BottomRight,
            _ => CropDragMode.None
        };

        if (_dragMode == CropDragMode.None) return;

        _dragStartPoint = e.GetPosition(OverlayCanvas);
        _dragStartCrop = _crop;
        _capturedElement = element;
        element.LostMouseCapture += Element_LostMouseCapture;
        element.CaptureMouse();
        SetGridVisibility(Visibility.Visible);
        e.Handled = true;
    }

    private void OverlayCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragMode == CropDragMode.None) return;
        if (OverlayCanvas.ActualWidth <= 1 || OverlayCanvas.ActualHeight <= 1) return;

        var pos = e.GetPosition(OverlayCanvas);
        double scaleX = _sourceWidth / OverlayCanvas.ActualWidth;
        double scaleY = _sourceHeight / OverlayCanvas.ActualHeight;

        int dxSrc = (int)Math.Round((pos.X - _dragStartPoint.X) * scaleX);
        int dySrc = (int)Math.Round((pos.Y - _dragStartPoint.Y) * scaleY);

        var updated = CropDragMath.ApplyDrag(
            _dragStartCrop,
            _dragMode,
            dxSrc,
            dySrc,
            _sourceWidth,
            _sourceHeight);

        if (updated != _crop)
        {
            _crop = updated;
            UpdateVisuals();
            CropChanged?.Invoke(this, _crop);
        }
    }

    private void OverlayCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndDrag(releaseCapture: true);
        e.Handled = true;
    }

    private void Element_LostMouseCapture(object sender, MouseEventArgs e)
    {
        EndDrag(releaseCapture: false);
    }

    private void EndDrag(bool releaseCapture)
    {
        if (_dragMode == CropDragMode.None) return;
        _dragMode = CropDragMode.None;
        if (_capturedElement is not null)
        {
            _capturedElement.LostMouseCapture -= Element_LostMouseCapture;
            if (releaseCapture && _capturedElement.IsMouseCaptured)
                _capturedElement.ReleaseMouseCapture();
            _capturedElement = null;
        }
        SetGridVisibility(Visibility.Collapsed);
    }

    private void SetGridVisibility(Visibility vis)
    {
        GridV1.Visibility = vis;
        GridV2.Visibility = vis;
        GridH1.Visibility = vis;
        GridH2.Visibility = vis;
    }

    private void UpdateVisuals()
    {
        double cw = OverlayCanvas.ActualWidth;
        double ch = OverlayCanvas.ActualHeight;
        if (cw <= 1 || ch <= 1 || _sourceWidth <= 0 || _sourceHeight <= 0)
            return;

        double scaleX = cw / _sourceWidth;
        double scaleY = ch / _sourceHeight;

        double rLeft = Math.Clamp(_crop.X * scaleX, 0, cw);
        double rTop = Math.Clamp(_crop.Y * scaleY, 0, ch);
        double rWidth = Math.Clamp(_crop.Width * scaleX, 2, cw - rLeft);
        double rHeight = Math.Clamp(_crop.Height * scaleY, 2, ch - rTop);
        double rRight = rLeft + rWidth;
        double rBottom = rTop + rHeight;

        // 4 non-overlapping mask rectangles around the crop region
        Canvas.SetLeft(MaskTop, 0);
        Canvas.SetTop(MaskTop, 0);
        MaskTop.Width = Math.Max(0, cw);
        MaskTop.Height = Math.Max(0, rTop);

        Canvas.SetLeft(MaskBottom, 0);
        Canvas.SetTop(MaskBottom, rBottom);
        MaskBottom.Width = Math.Max(0, cw);
        MaskBottom.Height = Math.Max(0, ch - rBottom);

        Canvas.SetLeft(MaskLeft, 0);
        Canvas.SetTop(MaskLeft, rTop);
        MaskLeft.Width = Math.Max(0, rLeft);
        MaskLeft.Height = Math.Max(0, rHeight);

        Canvas.SetLeft(MaskRight, rRight);
        Canvas.SetTop(MaskRight, rTop);
        MaskRight.Width = Math.Max(0, cw - rRight);
        MaskRight.Height = Math.Max(0, rHeight);

        // Move area
        Canvas.SetLeft(MoveHitRect, rLeft);
        Canvas.SetTop(MoveHitRect, rTop);
        MoveHitRect.Width = Math.Max(0, rWidth);
        MoveHitRect.Height = Math.Max(0, rHeight);

        // Borders
        Canvas.SetLeft(CropOuterShadow, rLeft);
        Canvas.SetTop(CropOuterShadow, rTop);
        CropOuterShadow.Width = Math.Max(0, rWidth);
        CropOuterShadow.Height = Math.Max(0, rHeight);

        Canvas.SetLeft(CropBorder, rLeft);
        Canvas.SetTop(CropBorder, rTop);
        CropBorder.Width = Math.Max(0, rWidth);
        CropBorder.Height = Math.Max(0, rHeight);

        // Rule of thirds lines
        GridV1.X1 = GridV1.X2 = rLeft + rWidth / 3.0;
        GridV1.Y1 = rTop; GridV1.Y2 = rBottom;
        GridV2.X1 = GridV2.X2 = rLeft + 2.0 * rWidth / 3.0;
        GridV2.Y1 = rTop; GridV2.Y2 = rBottom;

        GridH1.Y1 = GridH1.Y2 = rTop + rHeight / 3.0;
        GridH1.X1 = rLeft; GridH1.X2 = rRight;
        GridH2.Y1 = GridH2.Y2 = rTop + 2.0 * rHeight / 3.0;
        GridH2.X1 = rLeft; GridH2.X2 = rRight;

        // Edge handles (centered along each edge)
        double edgeW = Math.Max(16, rWidth - 20);
        double edgeH = Math.Max(16, rHeight - 20);

        Canvas.SetLeft(HandleTop, rLeft + (rWidth - edgeW) / 2.0);
        Canvas.SetTop(HandleTop, rTop - 8);
        HandleTop.Width = edgeW;

        Canvas.SetLeft(HandleBottom, rLeft + (rWidth - edgeW) / 2.0);
        Canvas.SetTop(HandleBottom, rBottom - 8);
        HandleBottom.Width = edgeW;

        Canvas.SetLeft(HandleLeft, rLeft - 8);
        Canvas.SetTop(HandleLeft, rTop + (rHeight - edgeH) / 2.0);
        HandleLeft.Height = edgeH;

        Canvas.SetLeft(HandleRight, rRight - 8);
        Canvas.SetTop(HandleRight, rTop + (rHeight - edgeH) / 2.0);
        HandleRight.Height = edgeH;

        // Corner handles
        Canvas.SetLeft(HandleTopLeft, rLeft - 10);
        Canvas.SetTop(HandleTopLeft, rTop - 10);

        Canvas.SetLeft(HandleTopRight, rRight - 10);
        Canvas.SetTop(HandleTopRight, rTop - 10);

        Canvas.SetLeft(HandleBottomLeft, rLeft - 10);
        Canvas.SetTop(HandleBottomLeft, rBottom - 10);

        Canvas.SetLeft(HandleBottomRight, rRight - 10);
        Canvas.SetTop(HandleBottomRight, rBottom - 10);

        // Badge
        SizeBadgeText.Text = $"{_crop.Width} × {_crop.Height} px";
        double badgeLeft = Math.Clamp(rLeft + 10, 6, Math.Max(6, cw - 130));
        double badgeTop = Math.Clamp(rTop + 10, 6, Math.Max(6, ch - 30));
        Canvas.SetLeft(SizeBadge, badgeLeft);
        Canvas.SetTop(SizeBadge, badgeTop);
    }
}
