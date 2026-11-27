using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using ClipGif.Models;

namespace ClipGif.Services;

public readonly record struct ExportProgress(double Percent, string StatusText);

public sealed record ExportResult(string OutputPath, long FileSizeBytes, TimeSpan Elapsed);

public sealed class ExportService
{
    public static string BuildVideoPreFilters(VideoInfo video, ExportOptions options, bool forMp4 = false, bool applyMaxWidth = true)
    {
        var crop = options.Crop.Clamp(video.DisplayWidth, video.DisplayHeight, minSize: 16);
        var filters = new List<string>
        {
            $"fps={Math.Clamp(options.Fps, 1, forMp4 ? 120 : 60)}"
        };

        if (video.NeedsSarNormalization)
            filters.Add($"scale={video.DisplayWidth}:{video.DisplayHeight}:flags=bilinear,setsar=1");
        else
            filters.Add("setsar=1");

        if (!crop.IsFullFrame(video.DisplayWidth, video.DisplayHeight))
            filters.Add($"crop={crop.Width}:{crop.Height}:{crop.X}:{crop.Y}");

        if (applyMaxWidth && options.MaxWidth > 0 && crop.Width > options.MaxWidth)
            filters.Add($"scale={options.MaxWidth}:{(forMp4 ? -2 : -1)}:flags=bilinear");

        if (forMp4)
            filters.Add("crop=trunc(iw/2)*2:trunc(ih/2)*2:0:0");

        return string.Join(",", filters);
    }

    public static string BuildGifPaletteFilterGraph(VideoInfo video, ExportOptions options)
    {
        var crop = options.Crop.Clamp(video.DisplayWidth, video.DisplayHeight, minSize: 16);
        int outW = options.MaxWidth > 0 && crop.Width > options.MaxWidth
            ? options.MaxWidth
            : crop.Width;
        int outH = outW == crop.Width
            ? crop.Height
            : Math.Max(1, (int)Math.Round(crop.Height * (outW / (double)crop.Width)));

        const int maxPaletteSide = 480;
        if (outW > maxPaletteSide || outH > maxPaletteSide)
        {
            string pre = BuildVideoPreFilters(video, options, forMp4: false, applyMaxWidth: false);
            int palW;
            int palH;
            if (outW >= outH)
            {
                palW = maxPaletteSide;
                palH = Math.Max(16, (int)Math.Round(outH * (maxPaletteSide / (double)outW)));
            }
            else
            {
                palH = maxPaletteSide;
                palW = Math.Max(16, (int)Math.Round(outW * (maxPaletteSide / (double)outH)));
            }

            return $"{pre},scale={palW}:{palH}:flags=fast_bilinear,palettegen=max_colors=256:stats_mode=diff";
        }

        string preFull = BuildVideoPreFilters(video, options, forMp4: false, applyMaxWidth: true);
        return $"{preFull},palettegen=max_colors=256:stats_mode=diff";
    }

    public static string BuildGifPass2FilterComplex(VideoInfo video, ExportOptions options)
    {
        string pre = BuildVideoPreFilters(video, options, forMp4: false);
        return $"[0:{video.VideoStreamIndex}]{pre}[x];[x][1:v]paletteuse=dither=bayer:bayer_scale=3:diff_mode=rectangle";
    }

    public static string BuildMp4FilterGraph(VideoInfo video, ExportOptions options)
        => BuildVideoPreFilters(video, options, forMp4: true);

    public async Task<ExportResult> ExportAsync(
        VideoInfo video,
        ExportOptions options,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var ffmpeg = FfmpegLocator.FindFfmpeg();
        var sw = Stopwatch.StartNew();

        double totalDur = Math.Max(0.1, video.DurationSeconds);
        double trimStart = Math.Clamp(options.TrimStartSeconds, 0, Math.Max(0, totalDur - 0.1));
        double trimDuration = Math.Max(0.1, options.TrimEndSeconds - trimStart);
        if (video.DurationSeconds > 0)
            trimDuration = Math.Min(trimDuration, Math.Max(0.1, video.DurationSeconds - trimStart));

        string outDir = Path.GetDirectoryName(options.OutputPath) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(outDir);

        bool sameAsInput = string.Equals(
            Path.GetFullPath(video.FilePath),
            Path.GetFullPath(options.OutputPath),
            StringComparison.OrdinalIgnoreCase);

        string actualTarget = sameAsInput
            ? Path.Combine(outDir, $"{Path.GetFileNameWithoutExtension(options.OutputPath)}.clipgif_tmp{Path.GetExtension(options.OutputPath)}")
            : options.OutputPath;

        try
        {
            ct.ThrowIfCancellationRequested();

            if (options.Format == ExportFormat.Gif)
            {
                await ExportGifTwoPassAsync(ffmpeg, video, options, trimStart, trimDuration, actualTarget, progress, ct);
            }
            else
            {
                await ExportMp4Async(ffmpeg, video, options, trimStart, trimDuration, actualTarget, progress, ct);
            }

            if (sameAsInput)
                File.Move(actualTarget, options.OutputPath, overwrite: true);

            progress?.Report(new ExportProgress(100.0, "Dokončeno"));
            sw.Stop();
            long size = new FileInfo(options.OutputPath).Length;
            return new ExportResult(options.OutputPath, size, sw.Elapsed);
        }
        catch
        {
            PreviewService.TryDeleteFile(actualTarget);
            throw;
        }
    }

    private static async Task ExportGifTwoPassAsync(
        string ffmpeg,
        VideoInfo video,
        ExportOptions options,
        double trimStart,
        double trimDuration,
        string outputPath,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        string paletteDir = Path.Combine(Path.GetTempPath(), "ClipGif", "Palettes");
        Directory.CreateDirectory(paletteDir);
        string palettePath = Path.Combine(paletteDir, $"pal_{Guid.NewGuid():N}.png");

        string startStr = trimStart.ToString("0.###", CultureInfo.InvariantCulture);
        string durStr = trimDuration.ToString("0.###", CultureInfo.InvariantCulture);

        try
        {
            // Pass 1: Fast downscaled palette analysis with live UI ticker (0% -> 18%)
            progress?.Report(new ExportProgress(1.0, "Analyzuji barvy (1/2)..."));
            using (var tickerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var pass1Sw = Stopwatch.StartNew();
                var tickerTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!tickerCts.Token.IsCancellationRequested)
                        {
                            double eased = 18.0 * (1.0 - Math.Exp(-pass1Sw.Elapsed.TotalSeconds / 1.2));
                            progress?.Report(new ExportProgress(Math.Clamp(eased, 1.0, 18.0), "Analyzuji barvy (1/2)..."));
                            await Task.Delay(80, tickerCts.Token);
                        }
                    }
                    catch (OperationCanceledException) { }
                }, CancellationToken.None);

                try
                {
                    var psi1 = CreateBaseFfmpegPsi(ffmpeg);
                    psi1.ArgumentList.Add("-y");
                    psi1.ArgumentList.Add("-ss");
                    psi1.ArgumentList.Add(startStr);
                    psi1.ArgumentList.Add("-i");
                    psi1.ArgumentList.Add(video.FilePath);
                    psi1.ArgumentList.Add("-t");
                    psi1.ArgumentList.Add(durStr);
                    psi1.ArgumentList.Add("-an");
                    psi1.ArgumentList.Add("-map");
                    psi1.ArgumentList.Add($"0:{video.VideoStreamIndex}");
                    psi1.ArgumentList.Add("-vf");
                    psi1.ArgumentList.Add(BuildGifPaletteFilterGraph(video, options));
                    psi1.ArgumentList.Add(palettePath);

                    await RunSimpleFfmpegAsync(psi1, "Analýza palety selhala", ct);
                }
                finally
                {
                    tickerCts.Cancel();
                    await tickerTask;
                }
            }

            progress?.Report(new ExportProgress(20.0, "Vytvářím GIF (2/2)... 20 %"));

            // Pass 2: Parallelized paletteuse with continuous frame-by-frame progress (20% -> 99%)
            int threads = Math.Clamp(Environment.ProcessorCount, 2, 16);
            var psi2 = CreateBaseFfmpegPsi(ffmpeg);
            psi2.ArgumentList.Add("-y");
            psi2.ArgumentList.Add("-ss");
            psi2.ArgumentList.Add(startStr);
            psi2.ArgumentList.Add("-i");
            psi2.ArgumentList.Add(video.FilePath);
            psi2.ArgumentList.Add("-i");
            psi2.ArgumentList.Add(palettePath);
            psi2.ArgumentList.Add("-t");
            psi2.ArgumentList.Add(durStr);
            psi2.ArgumentList.Add("-an");
            psi2.ArgumentList.Add("-filter_complex_threads");
            psi2.ArgumentList.Add(threads.ToString(CultureInfo.InvariantCulture));
            psi2.ArgumentList.Add("-lavfi");
            psi2.ArgumentList.Add(BuildGifPass2FilterComplex(video, options));
            psi2.ArgumentList.Add("-loop");
            psi2.ArgumentList.Add("0");
            psi2.ArgumentList.Add("-progress");
            psi2.ArgumentList.Add("pipe:1");
            psi2.ArgumentList.Add("-nostats");
            psi2.ArgumentList.Add(outputPath);

            await RunFfmpegWithProgressAsync(
                psi2,
                trimDuration,
                outputPath,
                pct =>
                {
                    double scaled = 20.0 + pct / 100.0 * 79.0;
                    progress?.Report(new ExportProgress(scaled, $"Vytvářím GIF (2/2)... {scaled:0} %"));
                },
                ct);
        }
        finally
        {
            PreviewService.TryDeleteFile(palettePath);
        }
    }

    private static async Task ExportMp4Async(
        string ffmpeg,
        VideoInfo video,
        ExportOptions options,
        double trimStart,
        double trimDuration,
        string outputPath,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        var psi = CreateBaseFfmpegPsi(ffmpeg);
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(trimStart.ToString("0.###", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(video.FilePath);
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add(trimDuration.ToString("0.###", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add($"0:{video.VideoStreamIndex}");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0?");
        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add(BuildMp4FilterGraph(video, options));
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("libx264");
        psi.ArgumentList.Add("-preset");
        psi.ArgumentList.Add("medium");
        psi.ArgumentList.Add("-crf");
        psi.ArgumentList.Add("20");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("yuv420p");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("aac");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add("-progress");
        psi.ArgumentList.Add("pipe:1");
        psi.ArgumentList.Add("-nostats");
        psi.ArgumentList.Add(outputPath);

        progress?.Report(new ExportProgress(0.0, "Exportuji MP4... 0 %"));
        await RunFfmpegWithProgressAsync(
            psi,
            trimDuration,
            outputPath,
            pct => progress?.Report(new ExportProgress(pct, $"Exportuji MP4... {pct:0} %")),
            ct);
    }

    private static ProcessStartInfo CreateBaseFfmpegPsi(string ffmpeg) => new()
    {
        FileName = ffmpeg,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };

    private static async Task RunSimpleFfmpegAsync(ProcessStartInfo psi, string errorPrefix, CancellationToken ct)
    {
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Nepodařilo se spustit FFmpeg.");

        using var reg = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await process.WaitForExitAsync(ct);

        await stdoutTask;
        var stderr = await stderrTask;
        ct.ThrowIfCancellationRequested();

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{errorPrefix} (kód {process.ExitCode}). {TailLines(stderr, 4)}");
    }

    private static async Task RunFfmpegWithProgressAsync(
        ProcessStartInfo psi,
        double trimDuration,
        string expectedOutputPath,
        Action<double> onPercent,
        CancellationToken ct)
    {
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Nepodařilo se spustit FFmpeg pro export.");

        using var reg = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(ct);
            if (line is null) break;

            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line["out_time_us=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) &&
                us >= 0)
            {
                double pct = Math.Clamp(us / 1_000_000.0 / trimDuration * 100.0, 0.0, 99.0);
                onPercent(pct);
            }
            else if (line == "progress=end")
            {
                onPercent(100.0);
            }
        }

        await process.WaitForExitAsync(ct);
        var stderr = await stderrTask;
        ct.ThrowIfCancellationRequested();

        if (process.ExitCode != 0 || !File.Exists(expectedOutputPath))
        {
            PreviewService.TryDeleteFile(expectedOutputPath);
            throw new InvalidOperationException($"Export selhal (kód {process.ExitCode}). {TailLines(stderr, 4)}");
        }
    }

    private static string TailLines(string text, int count)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", lines.TakeLast(count));
    }
}
