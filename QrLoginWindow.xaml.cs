using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace BiliDirect;

public partial class QrLoginWindow : Window
{
    private readonly BiliClient _client;
    private CancellationTokenSource? _pollCts;

    public string ResultingCookie { get; private set; } = "";

    public QrLoginWindow(BiliClient client)
    {
        InitializeComponent();
        _client = client;
        Loaded += async (_, _) => await StartQrSessionAsync();
        Closed += (_, _) => _pollCts?.Cancel();
    }

    private async Task StartQrSessionAsync()
    {
        _pollCts?.Cancel();
        _pollCts = new CancellationTokenSource();
        var ct = _pollCts.Token;

        RefreshBtn.IsEnabled = false;
        StatusLabel.Text = "正在直连 B 站生成二维码...";

        try
        {
            var (qrUrl, qrKey) = await _client.GenerateQrLoginAsync(ct);
            QrImage.Source = QrCodeGen.RenderBitmap(qrUrl, pixelsPerModule: 6, quietZone: 3);
            StatusLabel.Text = "请使用手机 B 站客户端扫描二维码";
            RefreshBtn.IsEnabled = true;

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1800, ct);
                var (code, msg, cookie) = await _client.PollQrLoginAsync(qrKey, ct);
                if (code == 0 && !string.IsNullOrEmpty(cookie))
                {
                    ResultingCookie = cookie;
                    StatusLabel.Text = "登录成功！";
                    DialogResult = true;
                    Close();
                    return;
                }
                if (code == 86090)
                {
                    StatusLabel.Text = "已扫描！请在手机上点击「确认登录」";
                }
                else if (code == 86038)
                {
                    StatusLabel.Text = "二维码已过期，请点击下方「刷新二维码」";
                    return;
                }
                else if (code != 86101)
                {
                    StatusLabel.Text = string.IsNullOrEmpty(msg) ? $"状态码 {code}" : msg;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusLabel.Text = $"获取二维码失败：{ex.Message}";
            RefreshBtn.IsEnabled = true;
        }
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e) => await StartQrSessionAsync();

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        _pollCts?.Cancel();
        DialogResult = false;
        Close();
    }
}
