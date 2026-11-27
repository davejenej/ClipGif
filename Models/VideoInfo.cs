namespace ClipGif.Models;

public sealed class VideoInfo
{
    public required string FilePath { get; init; }
    public required string FileName { get; init; }
    public int VideoStreamIndex { get; init; }
    public int CodedWidth { get; init; }
    public int CodedHeight { get; init; }
    public int DisplayWidth { get; init; }
    public int DisplayHeight { get; init; }
    public int RotationDegrees { get; init; }
    public bool NeedsSarNormalization { get; init; }
    public double DurationSeconds { get; init; }
    public double Fps { get; init; }
    public string CodecName { get; init; } = string.Empty;
    public string PixelFormat { get; init; } = string.Empty;
    public bool HasAudio { get; init; }
    public bool IsNativePreviewCompatible { get; init; }

    public string ResolutionText => $"{DisplayWidth} × {DisplayHeight} px";
}
