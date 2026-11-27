using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media.Imaging;

namespace ClipGif.Services;

public sealed class ThumbnailService
{
    public async Task<IReadOnlyList<BitmapImage>> ExtractThumbnailsAsync(
        string mediaPath,
        double durationSeconds,
        int count = 12,
        CancellationToken ct = default)
    {
        if (!File.Exists(mediaPath) || durationSeconds <= 0.05 || count <= 0)
            return [];

        var ffmpeg = FfmpegLocator.FindFfmpeg();
        string tempDir = Path.Combine(Path.GetTempPath(), "ClipGif", "Thumbs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            int actualCount = durationSeconds < 1.0 ? Math.Clamp((int)Math.Ceiling(durationSeconds * 6), 2, count) : count;
            double usableMax = Math.Max(0.05, durationSeconds - 0.15);

            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8
            };

            psi.ArgumentList.Add("-y");
            var filterParts = new StringBuilder();

            for (int i = 0; i < actualCount; i++)
            {
                double t = actualCount == 1
                    ? usableMax * 0.5
                    : (i + 0.5) / actualCount * usableMax;
                t = Math.Clamp(t, 0, usableMax);

                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(t.ToString("0.###", CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(mediaPath);

                if (i > 0) filterParts.Append(';');
                filterParts.Append($"[{i}:v]scale=140:-1:flags=fast_bilinear[v{i}]");
            }

            psi.ArgumentList.Add("-filter_complex");
            psi.ArgumentList.Add(filterParts.ToString());

            var outFiles = new List<string>(actualCount);
            for (int i = 0; i < actualCount; i++)
            {
                string outFile = Path.Combine(tempDir, $"thumb_{i:00}.jpg");
                outFiles.Add(outFile);
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add($"[v{i}]");
                psi.ArgumentList.Add("-frames:v");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-q:v");
                psi.ArgumentList.Add("6");
                psi.ArgumentList.Add(outFile);
            }

            using var process = Process.Start(psi);
            if (process is null) return [];

            using var reg = ct.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            });

            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.WaitForExitAsync(ct);
            await stdoutTask;
            await stderrTask;

            var images = new List<BitmapImage>(actualCount);
            foreach (var file in outFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(file) || new FileInfo(file).Length == 0) continue;

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.UriSource = new Uri(file, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                images.Add(bmp);
            }

            return images;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return [];
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup
            }
        }
    }
}
