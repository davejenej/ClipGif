namespace ClipGif.Models;

public enum ExportFormat
{
    Gif,
    Mp4
}

public sealed class ExportOptions
{
    public ExportFormat Format { get; init; } = ExportFormat.Gif;
    public int Fps { get; init; } = 15;
    /// <summary>
    /// 0 = keep original cropped width; otherwise cap width to this many pixels.
    /// </summary>
    public int MaxWidth { get; init; } = 0;
    public double TrimStartSeconds { get; init; }
    public double TrimEndSeconds { get; init; }
    public CropRect Crop { get; init; }
    public required string OutputPath { get; init; }
}
