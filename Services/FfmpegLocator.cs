using System.IO;

namespace ClipGif.Services;

public static class FfmpegLocator
{
    public static string FindFfmpeg() => FindExecutable("ffmpeg.exe");
    public static string FindFfprobe() => FindExecutable("ffprobe.exe");

    private static string FindExecutable(string exeName)
    {
        var baseDir = AppContext.BaseDirectory;
        var localCandidate = Path.Combine(baseDir, exeName);
        if (File.Exists(localCandidate))
            return localCandidate;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = dir.Trim().Trim('"');
                if (string.IsNullOrEmpty(trimmed)) continue;
                var candidate = Path.Combine(trimmed, exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        string[] fallbackDirs =
        [
            @"C:\ffmpeg\bin",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links")
        ];

        foreach (var dir in fallbackDirs)
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException(
            $"Nástroj {exeName} nebyl nalezen. Nainstalujte FFmpeg (např. do C:\\ffmpeg\\bin nebo do PATH).",
            exeName);
    }
}
