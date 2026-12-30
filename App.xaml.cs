using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace BiliDirect;

public partial class App : System.Windows.Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 1 && e.Args[0] == "--selftest")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string reportPath = e.Args.Length >= 2 ? e.Args[1] : Path.Combine(Path.GetTempPath(), "bilidirect_selftest.txt");
            try
            {
                using var client = new BiliClient();
                var video = await client.ParseInputAsync("https://www.bilibili.com/video/BV1jJSszgEYo/");
                var play = await client.GetPlayUrlAsync(video, video.Pages[0], 120);
                var (qrUrl, _) = await client.GenerateQrLoginAsync();
                var qrMatrix = QrCodeGen.Encode(qrUrl);
                var qrBmp = QrCodeGen.RenderBitmap(qrUrl, 5, 3);
                string? ffmpeg = FfmpegMuxer.FindFfmpegPath();

                string summary =
                    $"PASS\n" +
                    $"Title={video.Title}\n" +
                    $"Author={video.Author}\n" +
                    $"Pages={video.Pages.Count}\n" +
                    $"DashVideos={play.Videos.Count} (MaxH={play.Videos.Select(v => v.Height).DefaultIfEmpty(0).Max()}p)\n" +
                    $"DashAudios={play.Audios.Count}\n" +
                    $"TopVideoHost={new Uri(play.Videos[0].CandidateUrls[0]).Host}\n" +
                    $"QrUrlLen={qrUrl.Length} Matrix={qrMatrix.GetLength(0)}x{qrMatrix.GetLength(1)} Bmp={qrBmp.PixelWidth}x{qrBmp.PixelHeight}\n" +
                    $"Ffmpeg={ffmpeg ?? "MISSING"}\n";
                File.WriteAllText(reportPath, summary);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(reportPath, "FAIL\n" + ex);
                Shutdown(1);
            }
            return;
        }

        base.OnStartup(e);
    }
}
