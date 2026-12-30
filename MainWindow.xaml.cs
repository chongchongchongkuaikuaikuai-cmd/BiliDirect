using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace BiliDirect;

public partial class MainWindow : Window
{
    private readonly BiliClient _client = new();
    private readonly ObservableCollection<DownloadTaskItem> _tasks = new();
    private readonly SemaphoreSlim _downloadSlots = new(2, 2);
    private readonly string _configPath;

    private AppConfig _config = new();
    private UserProfile _user = new();
    private VideoInfo? _currentVideo;
    private PlayUrlResult? _currentPreviewPlay;
    private string? _ffmpegPath;

    public MainWindow()
    {
        InitializeComponent();
        _configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
        QueueItemsControl.ItemsSource = _tasks;
        _tasks.CollectionChanged += (_, _) =>
            QueueEmptyText.Visibility = _tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        UrlTextBox.TextChanged += (_, _) =>
            UrlPlaceholder.Visibility = string.IsNullOrEmpty(UrlTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LoadConfig();
        OutputDirBox.Text = _config.OutputDir;
        SelectComboByTag(CodecCombo, _config.PreferredCodec);
        SelectComboByTag(FormatCombo, _config.OutputFormat);
        SelectComboByTag(ThreadsCombo, _config.ThreadCount.ToString());
        CoverCheck.IsChecked = _config.DownloadCover;
        DanmakuCheck.IsChecked = _config.DownloadDanmaku;

        _ffmpegPath = FfmpegMuxer.FindFfmpegPath();
        FfmpegStatusText.Text = _ffmpegPath != null
            ? $"FFmpeg 已就绪"
            : "未检测到 FFmpeg（仅支持单流下载）";

        string savedCookie = DpapiHelper.UnprotectString(_config.EncryptedCookie);
        if (!string.IsNullOrEmpty(savedCookie))
        {
            _client.SetCookie(savedCookie);
            await RefreshUserProfileAsync();
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        SaveConfig();
        foreach (var t in _tasks)
            if (t.IsRunning) t.Cts.Cancel();
        _client.Dispose();
    }

    private void LoadConfig()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var loaded = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(_configPath));
                if (loaded != null) _config = loaded;
            }
        }
        catch { }
        if (string.IsNullOrWhiteSpace(_config.OutputDir))
            _config.OutputDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BiliDirect");
    }

    private void SaveConfig()
    {
        try
        {
            _config.OutputDir = OutputDirBox.Text.Trim();
            _config.PreferredCodec = GetSelectedTag(CodecCombo, "avc");
            _config.OutputFormat = GetSelectedTag(FormatCombo, "mp4");
            _config.ThreadCount = int.TryParse(GetSelectedTag(ThreadsCombo, "4"), out int tc) ? tc : 4;
            _config.DownloadCover = CoverCheck.IsChecked == true;
            _config.DownloadDanmaku = DanmakuCheck.IsChecked == true;
            if (QualityCombo.SelectedItem is QualityOption q)
                _config.PreferredQuality = q.QualityId;
            string json = JsonSerializer.Serialize(_config, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_configPath, json);
        }
        catch { }
    }

    private async Task RefreshUserProfileAsync()
    {
        _user = await _client.GetUserProfileAsync();
        if (_user.IsLoggedIn)
        {
            AccountBtn.Content = $"{_user.Username} · {_user.VipLabel} (点击退出)";
            FooterStatusText.Text = $"已登录：{_user.Username}（{_user.VipLabel}），已解锁全部对应画质";
        }
        else
        {
            AccountBtn.Content = "扫码登录 (可选 · 解锁4K/大会员)";
        }
    }

    private async void AccountBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_user.IsLoggedIn)
        {
            var res = System.Windows.MessageBox.Show(this, $"当前已登录账号「{_user.Username}」，确定退出登录吗？", "退出登录", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res == MessageBoxResult.Yes)
            {
                _client.SetCookie("");
                _config.EncryptedCookie = "";
                _user = new UserProfile();
                SaveConfig();
                await RefreshUserProfileAsync();
                FooterStatusText.Text = "已退出登录（免登录仍可直连下载 1080P）";
            }
            return;
        }

        var dlg = new QrLoginWindow(_client) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.ResultingCookie))
        {
            _client.SetCookie(dlg.ResultingCookie);
            _config.EncryptedCookie = DpapiHelper.ProtectString(dlg.ResultingCookie);
            SaveConfig();
            await RefreshUserProfileAsync();
            if (_currentVideo != null)
                await ParseInputAndDisplayAsync(UrlTextBox.Text);
        }
    }

    private async void PasteParseBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                UrlTextBox.Text = System.Windows.Clipboard.GetText().Trim();
                await ParseInputAndDisplayAsync(UrlTextBox.Text);
            }
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = $"读取剪贴板失败：{ex.Message}";
        }
    }

    private async void ParseBtn_Click(object sender, RoutedEventArgs e) =>
        await ParseInputAndDisplayAsync(UrlTextBox.Text);

    private async void UrlTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            await ParseInputAndDisplayAsync(UrlTextBox.Text);
    }

    private async Task ParseInputAndDisplayAsync(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            FooterStatusText.Text = "请先粘贴 B 站视频链接或 BV 号";
            return;
        }

        ParseBtn.IsEnabled = false;
        PasteParseBtn.IsEnabled = false;
        FooterStatusText.Text = "正在直连 B 站解析视频信息...";

        try
        {
            var video = await _client.ParseInputAsync(input);
            if (video.Pages.Count == 0)
                throw new InvalidOperationException("未找到可下载的分 P");

            var previewPlay = await _client.GetPlayUrlAsync(video, video.Pages[0], 120);

            _currentVideo = video;
            _currentPreviewPlay = previewPlay;

            VideoTitleText.Text = video.Title;
            string durStr = TimeSpan.FromSeconds(video.DurationSeconds).ToString(video.DurationSeconds >= 3600 ? @"h\:mm\:ss" : @"mm\:ss");
            VideoMetaText.Text = $"UP主：{video.Author}  ·  {(video.IsBangumi ? "番剧" : video.Bvid)}  ·  共 {video.Pages.Count}P  ·  时长 {durStr}";

            // Populate qualities
            QualityCombo.ItemsSource = previewPlay.AvailableQualities;
            var unlockedIds = new HashSet<int>(previewPlay.Videos.Select(v => v.QualityId));
            var preferred = previewPlay.AvailableQualities.FirstOrDefault(q => q.QualityId == _config.PreferredQuality && unlockedIds.Contains(q.QualityId))
                            ?? previewPlay.AvailableQualities.FirstOrDefault(q => unlockedIds.Contains(q.QualityId))
                            ?? previewPlay.AvailableQualities.FirstOrDefault();
            QualityCombo.SelectedItem = preferred;

            // Multi-page list
            if (video.Pages.Count > 1)
            {
                PagesItemsControl.ItemsSource = video.Pages;
                PagesSummaryText.Text = $"多 P 选集（共 {video.Pages.Count} 个分 P）";
                MultiPageBorder.Visibility = Visibility.Visible;
            }
            else
            {
                MultiPageBorder.Visibility = Visibility.Collapsed;
            }

            EmptyHintPanel.Visibility = Visibility.Collapsed;
            VideoDetailPanel.Visibility = Visibility.Visible;
            FooterStatusText.Text = $"解析成功：{video.Title}（最高可用 {previewPlay.Videos.Select(v => v.Height).DefaultIfEmpty(0).Max()}P）";

            // Load cover async
            _ = LoadCoverImageAsync(video.CoverUrl);
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = $"解析失败：{ex.Message}";
            System.Windows.MessageBox.Show(this, ex.Message, "解析失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ParseBtn.IsEnabled = true;
            PasteParseBtn.IsEnabled = true;
        }
    }

    private async Task LoadCoverImageAsync(string coverUrl)
    {
        if (string.IsNullOrEmpty(coverUrl)) return;
        try
        {
            byte[] bytes = await _client.DownloadBytesAsync(coverUrl);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            Dispatcher.Invoke(() => CoverImage.Source = bmp);
        }
        catch { }
    }

    private void SelectAllPages_Click(object sender, RoutedEventArgs e)
    {
        if (_currentVideo == null) return;
        foreach (var p in _currentVideo.Pages) p.IsSelected = true;
    }

    private void SelectNoPages_Click(object sender, RoutedEventArgs e)
    {
        if (_currentVideo == null) return;
        foreach (var p in _currentVideo.Pages) p.IsSelected = false;
    }

    private void InvertPages_Click(object sender, RoutedEventArgs e)
    {
        if (_currentVideo == null) return;
        foreach (var p in _currentVideo.Pages) p.IsSelected = !p.IsSelected;
    }

    private void BrowseDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择视频保存目录",
            SelectedPath = Directory.Exists(OutputDirBox.Text) ? OutputDirBox.Text : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BiliDirect")
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            OutputDirBox.Text = dlg.SelectedPath;
            SaveConfig();
        }
    }

    private void OpenDir_Click(object sender, RoutedEventArgs e)
    {
        string dir = OutputDirBox.Text.Trim();
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void StartDownloadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentVideo == null) return;
        var selectedPages = _currentVideo.Pages.Where(p => p.IsSelected).ToList();
        if (selectedPages.Count == 0)
        {
            System.Windows.MessageBox.Show(this, "请至少勾选一个要下载的分 P。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string outDir = OutputDirBox.Text.Trim();
        if (string.IsNullOrEmpty(outDir)) outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BiliDirect");
        Directory.CreateDirectory(outDir);
        SaveConfig();

        int reqQ = (QualityCombo.SelectedItem as QualityOption)?.QualityId ?? 80;
        string qLabel = (QualityCombo.SelectedItem as QualityOption)?.Label.Split(' ')[0] ?? $"{reqQ}";
        string codec = GetSelectedTag(CodecCombo, "avc");
        string fmt = GetSelectedTag(FormatCombo, "mp4");
        int threads = int.TryParse(GetSelectedTag(ThreadsCombo, "4"), out int tc) ? tc : 4;
        bool dlCover = CoverCheck.IsChecked == true;
        bool dlDanmaku = DanmakuCheck.IsChecked == true;

        string fmtLabel = fmt switch
        {
            "mp3" => "MP3 320k",
            "m4a" => "M4A 原声",
            "video_only" => "无声 MP4",
            _ => $"{qLabel} · {codec.ToUpperInvariant()}"
        };

        foreach (var page in selectedPages)
        {
            string title = _currentVideo.Pages.Count > 1
                ? $"{_currentVideo.Title} - P{page.PageNumber} {page.PartTitle}"
                : _currentVideo.Title;

            var task = new DownloadTaskItem
            {
                Video = _currentVideo,
                Page = page,
                RequestedQuality = reqQ,
                RequestedCodec = codec,
                OutputFormat = fmt,
                OutputDir = outDir,
                ThreadCount = threads,
                DownloadCover = dlCover,
                DownloadDanmaku = dlDanmaku,
                DisplayTitle = title,
                TagText = fmtLabel,
                StatusText = "排队等待直连下载...",
                IsRunning = true
            };
            _tasks.Insert(0, task);
            _ = ExecuteDownloadTaskAsync(task);
        }

        FooterStatusText.Text = $"已添加 {selectedPages.Count} 个直连下载任务到队列";
    }

    private async Task ExecuteDownloadTaskAsync(DownloadTaskItem task)
    {
        var ct = task.Cts.Token;
        string tempDir = Path.Combine(task.OutputDir, ".bilidirect_tmp");
        string? tmpVideo = null;
        string? tmpAudio = null;

        await _downloadSlots.WaitAsync(ct).ContinueWith(_ => { }, TaskScheduler.Default);
        if (ct.IsCancellationRequested)
        {
            MarkCanceled(task);
            return;
        }

        try
        {
            Directory.CreateDirectory(tempDir);
            var swTotal = Stopwatch.StartNew();

            UpdateTask(task, status: "直连获取音视频流地址...");
            var play = (task.Page.PageNumber == 1 && _currentPreviewPlay != null && task.Video == _currentVideo)
                ? _currentPreviewPlay
                : await _client.GetPlayUrlAsync(task.Video, task.Page, task.RequestedQuality, ct);

            string baseName = BuildSafeFileName(task.Video, task.Page);
            string ext = task.OutputFormat switch
            {
                "mp3" => ".mp3",
                "m4a" => ".m4a",
                _ => ".mp4"
            };
            string finalPath = GetUniquePath(Path.Combine(task.OutputDir, baseName + ext));

            // Optional cover & danmaku
            if (task.DownloadCover && !string.IsNullOrEmpty(task.Video.CoverUrl))
            {
                try
                {
                    byte[] img = await _client.DownloadBytesAsync(task.Video.CoverUrl, ct);
                    await File.WriteAllBytesAsync(Path.Combine(task.OutputDir, baseName + ".jpg"), img, ct);
                }
                catch { }
            }
            if (task.DownloadDanmaku && task.Page.Cid > 0)
            {
                try
                {
                    await _client.DownloadDanmakuXmlAsync(task.Page.Cid, Path.Combine(task.OutputDir, baseName + ".xml"), ct);
                }
                catch { }
            }

            if (play.Videos.Count > 0 && play.Audios.Count > 0)
            {
                bool needVideo = task.OutputFormat is "mp4" or "video_only";
                bool needAudio = task.OutputFormat is "mp4" or "mp3" or "m4a";

                MediaStreamInfo? vStream = needVideo ? PickVideoStream(play.Videos, task.RequestedQuality, task.RequestedCodec) : null;
                MediaStreamInfo? aStream = needAudio ? PickBestAudioStream(play.Audios) : null;

                if (needVideo && vStream == null) throw new InvalidOperationException("未找到可用的视频流");
                if (needAudio && aStream == null) throw new InvalidOperationException("未找到可用的音频流");

                tmpVideo = Path.Combine(tempDir, $"{task.Id}_v.m4s");
                tmpAudio = Path.Combine(tempDir, $"{task.Id}_a.m4s");

                if (needVideo && needAudio)
                {
                    // Download video (0..78%) and audio (78..95%)
                    UpdateTask(task, status: $"直连下载视频 ({vStream!.Width}x{vStream.Height} {ShortCodec(vStream.Codecs)})...");
                    await _client.DownloadMediaStreamAsync(vStream.CandidateUrls, tmpVideo, task.ThreadCount, (done, total, speed) =>
                    {
                        double pct = total > 0 ? (double)done / total * 78.0 : 0;
                        UpdateTask(task, progress: pct, size: $"{FormatBytes(done)} / {FormatBytes(total)}", speed: $"{FormatBytes((long)speed)}/s");
                    }, ct);

                    UpdateTask(task, status: "直连下载高码率音轨...");
                    await _client.DownloadMediaStreamAsync(aStream!.CandidateUrls, tmpAudio, Math.Min(task.ThreadCount, 4), (done, total, speed) =>
                    {
                        double pct = 78.0 + (total > 0 ? (double)done / total * 17.0 : 0);
                        UpdateTask(task, progress: pct, size: $"{FormatBytes(done)} / {FormatBytes(total)}", speed: $"{FormatBytes((long)speed)}/s");
                    }, ct);

                    if (_ffmpegPath == null)
                        throw new InvalidOperationException("缺少 FFmpeg，无法无损合并音视频");

                    UpdateTask(task, progress: 96, status: "FFmpeg 无损封装 MP4...", speed: "");
                    await FfmpegMuxer.MuxMp4Async(_ffmpegPath, tmpVideo, tmpAudio, finalPath, ct);
                }
                else if (needVideo)
                {
                    UpdateTask(task, status: $"直连下载无声视频 ({vStream!.Width}x{vStream.Height})...");
                    await _client.DownloadMediaStreamAsync(vStream.CandidateUrls, tmpVideo, task.ThreadCount, (done, total, speed) =>
                    {
                        double pct = total > 0 ? (double)done / total * 95.0 : 0;
                        UpdateTask(task, progress: pct, size: $"{FormatBytes(done)} / {FormatBytes(total)}", speed: $"{FormatBytes((long)speed)}/s");
                    }, ct);

                    if (_ffmpegPath != null)
                    {
                        UpdateTask(task, progress: 97, status: "FFmpeg 封装 MP4...", speed: "");
                        await FfmpegMuxer.RemuxVideoOnlyAsync(_ffmpegPath, tmpVideo, finalPath, ct);
                    }
                    else
                    {
                        File.Move(tmpVideo, finalPath, true);
                    }
                }
                else if (needAudio)
                {
                    UpdateTask(task, status: "直连下载最高音质音轨...");
                    await _client.DownloadMediaStreamAsync(aStream!.CandidateUrls, tmpAudio, Math.Min(task.ThreadCount, 4), (done, total, speed) =>
                    {
                        double pct = total > 0 ? (double)done / total * 92.0 : 0;
                        UpdateTask(task, progress: pct, size: $"{FormatBytes(done)} / {FormatBytes(total)}", speed: $"{FormatBytes((long)speed)}/s");
                    }, ct);

                    if (_ffmpegPath == null)
                        throw new InvalidOperationException("缺少 FFmpeg，无法导出音频");

                    if (task.OutputFormat == "mp3")
                    {
                        UpdateTask(task, progress: 95, status: "FFmpeg 转码 MP3 320k...", speed: "");
                        await FfmpegMuxer.ExtractMp3Async(_ffmpegPath, tmpAudio, finalPath, ct);
                    }
                    else
                    {
                        UpdateTask(task, progress: 95, status: "FFmpeg 无损封装 M4A...", speed: "");
                        await FfmpegMuxer.ExtractM4aAsync(_ffmpegPath, tmpAudio, finalPath, ct);
                    }
                }
            }
            else if (!string.IsNullOrEmpty(play.FallbackDurl))
            {
                var urls = BiliClient.PrioritizeCdnUrls(new[] { play.FallbackDurl }.Concat(play.FallbackDurlBackups));
                UpdateTask(task, status: "直连下载单流视频...");
                await _client.DownloadMediaStreamAsync(urls, finalPath, task.ThreadCount, (done, total, speed) =>
                {
                    double pct = total > 0 ? (double)done / total * 100.0 : 0;
                    UpdateTask(task, progress: pct, size: $"{FormatBytes(done)} / {FormatBytes(total)}", speed: $"{FormatBytes((long)speed)}/s");
                }, ct);
            }
            else
            {
                throw new InvalidOperationException("未获取到任何可下载的音视频流");
            }

            long finalSize = new FileInfo(finalPath).Length;
            Dispatcher.Invoke(() =>
            {
                task.OutputPath = finalPath;
                task.Progress = 100;
                task.SizeText = FormatBytes(finalSize);
                task.SpeedText = $"耗时 {swTotal.Elapsed.TotalSeconds:0.1}s";
                task.StatusText = "下载完成（纯直连）";
                task.IsRunning = false;
                task.IsCompleted = true;
            });
        }
        catch (OperationCanceledException)
        {
            MarkCanceled(task);
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() =>
            {
                task.StatusText = $"失败：{ex.Message}";
                task.SpeedText = "";
                task.IsRunning = false;
                task.IsFailed = true;
            });
        }
        finally
        {
            try { if (tmpVideo != null && File.Exists(tmpVideo)) File.Delete(tmpVideo); } catch { }
            try { if (tmpAudio != null && File.Exists(tmpAudio)) File.Delete(tmpAudio); } catch { }
            try { if (Directory.Exists(tempDir) && !Directory.EnumerateFileSystemEntries(tempDir).Any()) Directory.Delete(tempDir); } catch { }
            _downloadSlots.Release();
        }
    }

    private void MarkCanceled(DownloadTaskItem task)
    {
        Dispatcher.Invoke(() =>
        {
            task.StatusText = "已取消";
            task.SpeedText = "";
            task.IsRunning = false;
            task.IsFailed = true;
        });
    }

    private void UpdateTask(DownloadTaskItem task, double? progress = null, string? status = null, string? size = null, string? speed = null)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (progress.HasValue) task.Progress = progress.Value;
            if (status != null) task.StatusText = status;
            if (size != null) task.SizeText = size;
            if (speed != null) task.SpeedText = speed;
        });
    }

    private static MediaStreamInfo? PickVideoStream(List<MediaStreamInfo> videos, int reqQuality, string prefCodec)
    {
        if (videos.Count == 0) return null;
        // Exact quality or closest lower/highest available
        var exact = videos.Where(v => v.QualityId == reqQuality).ToList();
        var pool = exact.Count > 0
            ? exact
            : videos.GroupBy(v => v.QualityId).OrderByDescending(g => g.Key).First().ToList();

        bool MatchCodec(string c)
        {
            string l = c.ToLowerInvariant();
            return prefCodec switch
            {
                "hevc" => l.Contains("hev") || l.Contains("hvc"),
                "av01" => l.Contains("av01"),
                _ => l.Contains("avc")
            };
        }

        return pool.FirstOrDefault(v => MatchCodec(v.Codecs))
               ?? pool.OrderByDescending(v => v.Bandwidth).First();
    }

    private static MediaStreamInfo? PickBestAudioStream(List<MediaStreamInfo> audios)
    {
        if (audios.Count == 0) return null;
        // Prefer standard AAC (30280/30232/30216) for universal MP4 compatibility; fallback to highest bandwidth
        var aac = audios.Where(a => a.QualityId is 30280 or 30232 or 30216).OrderByDescending(a => a.Bandwidth).FirstOrDefault();
        return aac ?? audios.OrderByDescending(a => a.Bandwidth).First();
    }

    private static string ShortCodec(string codecs)
    {
        string l = codecs.ToLowerInvariant();
        if (l.Contains("avc")) return "H.264";
        if (l.Contains("hev") || l.Contains("hvc")) return "HEVC";
        if (l.Contains("av01")) return "AV1";
        return codecs;
    }

    private static string BuildSafeFileName(VideoInfo video, PageItem page)
    {
        string raw = video.Pages.Count > 1
            ? $"{video.Title} - P{page.PageNumber}.{page.PartTitle} ({(video.IsBangumi ? $"ep{page.EpId}" : video.Bvid)})"
            : $"{video.Title} ({(video.IsBangumi ? $"ep{page.EpId}" : video.Bvid)})";
        string clean = Regex.Replace(raw, @"[\\/:*?""<>|]", "_").Trim();
        if (clean.Length > 140) clean = clean[..140].Trim();
        return clean;
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; i < 999; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.2} GB";
    }

    private static string GetSelectedTag(System.Windows.Controls.ComboBox cb, string fallback) =>
        (cb.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private static void SelectComboByTag(System.Windows.Controls.ComboBox cb, string tag)
    {
        foreach (var item in cb.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = cbi;
                return;
            }
        }
    }

    private void OpenTaskFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is DownloadTaskItem task && File.Exists(task.OutputPath))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{task.OutputPath}\"") { UseShellExecute = true });
        }
    }

    private void CancelTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is DownloadTaskItem task)
            task.Cts.Cancel();
    }

    private void ClearFinished_Click(object sender, RoutedEventArgs e)
    {
        var done = _tasks.Where(t => !t.IsRunning).ToList();
        foreach (var d in done) _tasks.Remove(d);
    }
}
