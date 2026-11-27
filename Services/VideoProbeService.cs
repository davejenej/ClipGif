using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using ClipGif.Models;

namespace ClipGif.Services;

public sealed class VideoProbeService
{
    private static readonly HashSet<string> NativeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v"
    };

    private static readonly HashSet<string> NativePixelFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "yuv420p", "nv12"
    };

    private static readonly HashSet<string> NativeAudioCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "mp3", "ac3", "eac3", "alac", "pcm_s16le", "pcm_s24le", "pcm_f32le"
    };

    public async Task<VideoInfo> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Vybraný video soubor neexistuje.", filePath);

        var ffprobe = FfmpegLocator.FindFfprobe();
        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("quiet");
        psi.ArgumentList.Add("-print_format");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("-show_format");
        psi.ArgumentList.Add("-show_streams");
        psi.ArgumentList.Add(filePath);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Nepodařilo se spustit ffprobe.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        var json = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException($"Nepodařilo se načíst informace o videu. {stderr}".Trim());

        return ParseProbeJson(filePath, json);
    }

    public static VideoInfo ParseProbeJson(string filePath, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Soubor neobsahuje žádné mediální proudy.");

        JsonElement? videoStream = null;
        bool hasAudio = false;
        bool hasUnsupportedAudio = false;

        foreach (var stream in streams.EnumerateArray())
        {
            var codecType = stream.TryGetProperty("codec_type", out var ctEl) ? ctEl.GetString() : null;
            if (codecType == "audio")
            {
                hasAudio = true;
                var audioCodec = stream.TryGetProperty("codec_name", out var acEl) ? (acEl.GetString() ?? "") : "";
                if (!string.IsNullOrEmpty(audioCodec) && !NativeAudioCodecs.Contains(audioCodec))
                    hasUnsupportedAudio = true;
            }
            else if (codecType == "video" && videoStream is null)
            {
                bool isAttachedPic = false;
                if (stream.TryGetProperty("disposition", out var disp) &&
                    disp.TryGetProperty("attached_pic", out var ap) &&
                    ap.ValueKind == JsonValueKind.Number &&
                    ap.GetInt32() == 1)
                {
                    isAttachedPic = true;
                }

                if (!isAttachedPic)
                    videoStream = stream;
            }
        }

        if (videoStream is null)
            throw new InvalidOperationException("Soubor neobsahuje žádnou platnou video stopu.");

        var vs = videoStream.Value;
        int streamIndex = vs.TryGetProperty("index", out var idxEl) ? idxEl.GetInt32() : 0;
        int codedW = vs.TryGetProperty("width", out var wEl) ? wEl.GetInt32() : 0;
        int codedH = vs.TryGetProperty("height", out var hEl) ? hEl.GetInt32() : 0;

        if (codedW <= 0 || codedH <= 0)
            throw new InvalidOperationException("Video nemá platné rozlišení.");

        string codecName = vs.TryGetProperty("codec_name", out var cnEl) ? (cnEl.GetString() ?? "") : "";
        string pixFmt = vs.TryGetProperty("pix_fmt", out var pfEl) ? (pfEl.GetString() ?? "") : "";

        int rotation = ExtractRotationDegrees(vs);
        int displayW = codedW;
        int displayH = codedH;
        if (rotation is 90 or 270)
            (displayW, displayH) = (displayH, displayW);

        bool needsSarNorm = false;
        if (vs.TryGetProperty("sample_aspect_ratio", out var sarEl) &&
            TryParseRatio(sarEl.GetString(), out double sar) &&
            sar > 0 &&
            Math.Abs(sar - 1.0) > 0.02)
        {
            displayW = Math.Max(2, (int)Math.Round(displayW * sar));
            needsSarNorm = true;
        }

        double duration = ExtractDuration(vs, root);
        double fps = ExtractFps(vs);

        string ext = Path.GetExtension(filePath);
        bool nativeCompatible =
            NativeExtensions.Contains(ext) &&
            string.Equals(codecName, "h264", StringComparison.OrdinalIgnoreCase) &&
            NativePixelFormats.Contains(pixFmt) &&
            rotation == 0 &&
            !needsSarNorm &&
            !hasUnsupportedAudio &&
            fps <= 65.0 &&
            duration > 0;

        return new VideoInfo
        {
            FilePath = filePath,
            FileName = Path.GetFileName(filePath),
            VideoStreamIndex = streamIndex,
            CodedWidth = codedW,
            CodedHeight = codedH,
            DisplayWidth = displayW,
            DisplayHeight = displayH,
            RotationDegrees = rotation,
            NeedsSarNormalization = needsSarNorm,
            DurationSeconds = duration,
            Fps = fps,
            CodecName = codecName,
            PixelFormat = pixFmt,
            HasAudio = hasAudio,
            IsNativePreviewCompatible = nativeCompatible
        };
    }

    private static int ExtractRotationDegrees(JsonElement stream)
    {
        if (stream.TryGetProperty("side_data_list", out var sideList) && sideList.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sideList.EnumerateArray())
            {
                if (item.TryGetProperty("rotation", out var rotEl) && rotEl.TryGetDouble(out double rot))
                    return NormalizeRotation(rot);
            }
        }

        if (stream.TryGetProperty("tags", out var tags) &&
            tags.TryGetProperty("rotate", out var tagRotEl) &&
            double.TryParse(tagRotEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double tagRot))
        {
            return NormalizeRotation(tagRot);
        }

        return 0;
    }

    private static int NormalizeRotation(double deg)
    {
        int rounded = (int)Math.Round(deg);
        int mod = ((rounded % 360) + 360) % 360;
        return mod switch
        {
            >= 45 and < 135 => 90,
            >= 135 and < 225 => 180,
            >= 225 and < 315 => 270,
            _ => 0
        };
    }

    private static double ExtractDuration(JsonElement stream, JsonElement root)
    {
        if (stream.TryGetProperty("duration", out var sdEl) &&
            double.TryParse(sdEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sd) &&
            sd > 0)
            return sd;

        if (root.TryGetProperty("format", out var fmt) &&
            fmt.TryGetProperty("duration", out var fdEl) &&
            double.TryParse(fdEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fd) &&
            fd > 0)
            return fd;

        if (stream.TryGetProperty("tags", out var tags) &&
            tags.TryGetProperty("DURATION", out var tdEl) &&
            TimeSpan.TryParse(tdEl.GetString(), CultureInfo.InvariantCulture, out var ts) &&
            ts.TotalSeconds > 0)
            return ts.TotalSeconds;

        return 0;
    }

    private static double ExtractFps(JsonElement stream)
    {
        if (stream.TryGetProperty("avg_frame_rate", out var afr) &&
            TryParseRatio(afr.GetString(), out double fps) &&
            fps > 0 && fps < 1000)
            return fps;

        if (stream.TryGetProperty("r_frame_rate", out var rfr) &&
            TryParseRatio(rfr.GetString(), out double rfps) &&
            rfps > 0 && rfps < 1000)
            return rfps;

        return 30.0;
    }

    private static bool TryParseRatio(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Split(':', '/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
            den > 0)
        {
            value = num / den;
            return true;
        }

        return false;
    }
}
