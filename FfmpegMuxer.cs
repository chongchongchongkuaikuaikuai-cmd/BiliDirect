using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BiliDirect;

public static class FfmpegMuxer
{
    public static string? FindFfmpegPath()
    {
        // 1. Next to executable
        string local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;

        // 2. PATH environment variable
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string p = Path.Combine(dir.Trim(), "ffmpeg.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        }

        // 3. Fallback known locations
        string[] fallbacks =
        {
            @"D:\Program Files\JiJiDown\OrderEXE\ffmpeg.exe",
            @"C:\ffmpeg\bin\ffmpeg.exe"
        };
        foreach (string f in fallbacks)
            if (File.Exists(f)) return f;

        return null;
    }

    public static async Task RunAsync(string ffmpegPath, string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ffmpeg 进程");
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        });

        string stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
        {
            string tail = stderr.Length > 400 ? stderr[^400..] : stderr;
            throw new InvalidOperationException($"FFmpeg 退出码 {proc.ExitCode}: {tail.Trim()}");
        }
    }

    public static Task MuxMp4Async(string ffmpegPath, string videoPath, string audioPath, string outputPath, CancellationToken ct) =>
        RunAsync(ffmpegPath, $"-y -v error -i \"{videoPath}\" -i \"{audioPath}\" -c copy -movflags +faststart \"{outputPath}\"", ct);

    public static Task RemuxVideoOnlyAsync(string ffmpegPath, string videoPath, string outputPath, CancellationToken ct) =>
        RunAsync(ffmpegPath, $"-y -v error -i \"{videoPath}\" -an -c:v copy -movflags +faststart \"{outputPath}\"", ct);

    public static Task ExtractMp3Async(string ffmpegPath, string audioPath, string outputPath, CancellationToken ct) =>
        RunAsync(ffmpegPath, $"-y -v error -i \"{audioPath}\" -vn -c:a libmp3lame -b:a 320k \"{outputPath}\"", ct);

    public static Task ExtractM4aAsync(string ffmpegPath, string audioPath, string outputPath, CancellationToken ct) =>
        RunAsync(ffmpegPath, $"-y -v error -i \"{audioPath}\" -vn -c:a copy -movflags +faststart \"{outputPath}\"", ct);
}
