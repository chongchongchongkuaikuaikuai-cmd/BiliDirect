using System.IO;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;

namespace BiliDirect;

public sealed class AppConfig
{
    public string OutputDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BiliDirect");
    public int PreferredQuality { get; set; } = 80; // 80=1080P, 112=1080P+, 116=1080P60, 120=4K
    public string PreferredCodec { get; set; } = "avc"; // avc, hevc, av01
    public string OutputFormat { get; set; } = "mp4"; // mp4, mp3, m4a, video_only
    public int ThreadCount { get; set; } = 4;
    public bool DownloadCover { get; set; } = false;
    public bool DownloadDanmaku { get; set; } = false;
    public string EncryptedCookie { get; set; } = "";
}

public sealed class UserProfile
{
    public bool IsLoggedIn { get; set; }
    public string Username { get; set; } = "";
    public long Mid { get; set; }
    public bool IsVip { get; set; }
    public string VipLabel { get; set; } = "";
    public string FaceUrl { get; set; } = "";
}

public sealed class VideoInfo
{
    public string Bvid { get; set; } = "";
    public long Aid { get; set; }
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public int DurationSeconds { get; set; }
    public bool IsBangumi { get; set; }
    public List<PageItem> Pages { get; set; } = new();
}

public sealed class PageItem : INotifyPropertyChanged
{
    private bool _isSelected = true;
    public int PageNumber { get; set; }
    public long Cid { get; set; }
    public long EpId { get; set; }
    public string PartTitle { get; set; } = "";
    public int DurationSeconds { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public string DisplayDuration => TimeSpan.FromSeconds(DurationSeconds).ToString(DurationSeconds >= 3600 ? @"h\:mm\:ss" : @"mm\:ss");
    public string DisplayName => $"P{PageNumber}  {PartTitle}  ({DisplayDuration})";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class QualityOption
{
    public int QualityId { get; set; }
    public string Label { get; set; } = "";
    public override string ToString() => Label;
}

public sealed class MediaStreamInfo
{
    public int QualityId { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string Codecs { get; set; } = "";
    public long Bandwidth { get; set; }
    public List<string> CandidateUrls { get; set; } = new();
}

public sealed class PlayUrlResult
{
    public int ActualQuality { get; set; }
    public List<QualityOption> AvailableQualities { get; set; } = new();
    public List<MediaStreamInfo> Videos { get; set; } = new();
    public List<MediaStreamInfo> Audios { get; set; } = new();
    public string? FallbackDurl { get; set; }
    public List<string> FallbackDurlBackups { get; set; } = new();
}

public sealed class DownloadTaskItem : INotifyPropertyChanged
{
    private double _progress;
    private string _statusText = "等待中...";
    private string _speedText = "";
    private string _sizeText = "";
    private bool _isRunning;
    private bool _isCompleted;
    private bool _isFailed;
    private string _outputPath = "";

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public VideoInfo Video { get; set; } = new();
    public PageItem Page { get; set; } = new();
    public int RequestedQuality { get; set; }
    public string RequestedCodec { get; set; } = "avc";
    public string OutputFormat { get; set; } = "mp4";
    public string OutputDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BiliDirect");
    public int ThreadCount { get; set; } = 4;
    public bool DownloadCover { get; set; }
    public bool DownloadDanmaku { get; set; }
    public CancellationTokenSource Cts { get; } = new();

    public string DisplayTitle { get; set; } = "";
    public string TagText { get; set; } = "";

    public double Progress
    {
        get => _progress;
        set { _progress = value; OnPropertyChanged(); OnPropertyChanged(nameof(ProgressPercentText)); }
    }

    public string ProgressPercentText => $"{Progress:0.0}%";

    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(); }
    }

    public string SpeedText
    {
        get => _speedText;
        set { _speedText = value; OnPropertyChanged(); }
    }

    public string SizeText
    {
        get => _sizeText;
        set { _sizeText = value; OnPropertyChanged(); }
    }

    public bool IsRunning
    {
        get => _isRunning;
        set { _isRunning = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanCancel)); }
    }

    public bool IsCompleted
    {
        get => _isCompleted;
        set { _isCompleted = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanOpenFolder)); OnPropertyChanged(nameof(CanCancel)); }
    }

    public bool IsFailed
    {
        get => _isFailed;
        set { _isFailed = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanCancel)); }
    }

    public string OutputPath
    {
        get => _outputPath;
        set { _outputPath = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanOpenFolder)); }
    }

    public bool CanOpenFolder => IsCompleted && !string.IsNullOrEmpty(OutputPath);
    public bool CanCancel => IsRunning && !IsCompleted && !IsFailed;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
