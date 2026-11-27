using System.Diagnostics;
using System.IO;
using System.Text;
using ClipGif.Models;

namespace ClipGif.Services;

public sealed record PreviewResult(string PreviewPath, bool IsTemporary, double? ProbedDurationSeconds);

public sealed class PreviewService
{
    private readonly string _tempRoot;

    public PreviewService()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ClipGif", "Previews");
        Directory.CreateDirectory(_tempRoot);
    }

    public async Task<PreviewResult> PreparePreviewAsync(
        VideoInfo video,
        bool forceTranscode = false,
        CancellationToken ct = default)
    {
        if (!forceTranscode && video.IsNativePreviewCompatible)
            return new PreviewResult(video.FilePath, false, video.DurationSeconds);

        var ffmpeg = FfmpegLocator.FindFfmpeg();
        string previewPath = Path.Combine(_tempRoot, $"preview_{Guid.NewGuid():N}.mp4");

        try
        {
            await TranscodePreviewAsync(ffmpeg, video, previewPath, includeAudio: video.HasAudio, ct);
        }
        catch when (!ct.IsCancellationRequested && video.HasAudio)
        {
            // Retry without audio in case an exotic audio stream fails AAC transcoding
            TryDeleteFile(previewPath);
            await TranscodePreviewAsync(ffmpeg, video, previewPath, includeAudio: false, ct);
        }

        double? probedDuration = video.DurationSeconds > 0 ? video.DurationSeconds : null;
        if (probedDuration is null)
        {
            try
            {
                var probe = await new VideoProbeService().ProbeAsync(previewPath, ct);
                if (probe.DurationSeconds > 0)
                    probedDuration = probe.DurationSeconds;
            }
            catch
            {
                // Ignore; MediaPlayer.NaturalDuration will still be checked when opened
            }
        }

        return new PreviewResult(previewPath, true, probedDuration);
    }

    private static async Task TranscodePreviewAsync(
        string ffmpeg,
        VideoInfo video,
        string previewPath,
        bool includeAudio,
        CancellationToken ct)
    {
        string vf = video.NeedsSarNormalization
            ? $"scale={video.DisplayWidth}:{video.DisplayHeight}:flags=bilinear,setsar=1,scale='trunc(min(1280,iw)/2)*2':-2:flags=bilinear"
            : "scale='trunc(min(1280,iw)/2)*2':-2:flags=bilinear,setsar=1";

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(video.FilePath);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add($"0:{video.VideoStreamIndex}");
        if (includeAudio)
        {
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:a:0?");
        }
        else
        {
            psi.ArgumentList.Add("-an");
        }

        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add(vf);
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("libx264");
        psi.ArgumentList.Add("-preset");
        psi.ArgumentList.Add("ultrafast");
        psi.ArgumentList.Add("-crf");
        psi.ArgumentList.Add("23");
        psi.ArgumentList.Add("-g");
        psi.ArgumentList.Add("10");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("yuv420p");

        if (includeAudio)
        {
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("aac");
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add("44100");
        }

        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(previewPath);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Nepodařilo se spustit FFmpeg pro přípravu náhledu.");

        using var reg = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await process.WaitForExitAsync(ct);

        await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0 || !File.Exists(previewPath))
        {
            TryDeleteFile(previewPath);
            throw new InvalidOperationException($"Nepodařilo se připravit náhled videa. {TailLines(stderr, 4)}");
        }
    }

    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    public void CleanupAll()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static string TailLines(string text, int count)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", lines.TakeLast(count));
    }
}
