using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace BiliDirect;

public sealed class BiliClient : IDisposable
{
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string BiliReferer = "https://www.bilibili.com/";

    private static readonly int[] MixinKeyEncTab =
    {
        46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35,
        27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13,
        37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4,
        22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52
    };

    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _http;
    private string _cookie = "";
    private string _wbiMixinKey = "";
    private DateTime _wbiFetchedAt = DateTime.MinValue;

    public BiliClient()
    {
        // Strictly bypass all system/environment proxies at socket level
        _handler = new SocketsHttpHandler
        {
            UseProxy = false,
            Proxy = null,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            MaxConnectionsPerServer = 24,
            ConnectTimeout = TimeSpan.FromSeconds(12)
        };
        _http = new HttpClient(_handler)
        {
            Timeout = TimeSpan.FromMinutes(15)
        };
    }

    public string Cookie => _cookie;

    public void SetCookie(string cookie)
    {
        _cookie = (cookie ?? "").Trim();
        _wbiFetchedAt = DateTime.MinValue;
    }

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
    }

    private async Task<HttpResponseMessage> SendFollowRedirectAsync(
        string url,
        bool attachCookie,
        long? rangeStart = null,
        long? rangeEnd = null,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
        CancellationToken ct = default)
    {
        string current = url;
        for (int hops = 0; hops < 6; hops++)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Referer", BiliReferer);
            req.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");
            if (attachCookie && !string.IsNullOrEmpty(_cookie))
                req.Headers.TryAddWithoutValidation("Cookie", _cookie);
            if (rangeStart.HasValue)
            {
                string rangeVal = rangeEnd.HasValue ? $"bytes={rangeStart.Value}-{rangeEnd.Value}" : $"bytes={rangeStart.Value}-";
                req.Headers.TryAddWithoutValidation("Range", rangeVal);
            }

            var resp = await _http.SendAsync(req, completion, ct);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
            {
                Uri next = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(new Uri(current), resp.Headers.Location);
                resp.Dispose();
                current = next.AbsoluteUri;
                continue;
            }
            return resp;
        }
        throw new InvalidOperationException("重定向次数过多");
    }

    private async Task<JsonDocument> GetJsonAsync(string url, bool attachCookie = true, CancellationToken ct = default)
    {
        using var resp = await SendFollowRedirectAsync(url, attachCookie, ct: ct);
        resp.EnsureSuccessStatusCode();
        string text = await resp.Content.ReadAsStringAsync(ct);
        return JsonDocument.Parse(text);
    }

    public async Task<UserProfile> GetUserProfileAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_cookie))
            return new UserProfile { IsLoggedIn = false };

        try
        {
            using var doc = await GetJsonAsync("https://api.bilibili.com/x/web-interface/nav", attachCookie: true, ct: ct);
            var root = doc.RootElement;
            if (root.TryGetProperty("data", out var data) && data.TryGetProperty("isLogin", out var isLogin) && isLogin.GetBoolean())
            {
                ExtractWbiKeyFromNav(data);
                bool isVip = data.TryGetProperty("vipStatus", out var vs) && vs.GetInt32() == 1;
                string vipLabel = "";
                if (data.TryGetProperty("vip_label", out var vl) && vl.TryGetProperty("text", out var vt))
                    vipLabel = vt.GetString() ?? "";
                return new UserProfile
                {
                    IsLoggedIn = true,
                    Username = data.TryGetProperty("uname", out var un) ? un.GetString() ?? "" : "",
                    Mid = data.TryGetProperty("mid", out var mid) ? mid.GetInt64() : 0,
                    IsVip = isVip,
                    VipLabel = string.IsNullOrEmpty(vipLabel) ? (isVip ? "大会员" : "正式会员") : vipLabel,
                    FaceUrl = data.TryGetProperty("face", out var face) ? face.GetString() ?? "" : ""
                };
            }
        }
        catch { }
        return new UserProfile { IsLoggedIn = false };
    }

    private void ExtractWbiKeyFromNav(JsonElement data)
    {
        if (!data.TryGetProperty("wbi_img", out var wbi)) return;
        string imgUrl = wbi.TryGetProperty("img_url", out var iu) ? iu.GetString() ?? "" : "";
        string subUrl = wbi.TryGetProperty("sub_url", out var su) ? su.GetString() ?? "" : "";
        string imgKey = Path.GetFileNameWithoutExtension(imgUrl);
        string subKey = Path.GetFileNameWithoutExtension(subUrl);
        string raw = imgKey + subKey;
        if (raw.Length < 64) return;
        var sb = new StringBuilder(32);
        for (int i = 0; i < 32; i++) sb.Append(raw[MixinKeyEncTab[i]]);
        _wbiMixinKey = sb.ToString();
        _wbiFetchedAt = DateTime.UtcNow;
    }

    private async Task EnsureWbiKeyAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_wbiMixinKey) && (DateTime.UtcNow - _wbiFetchedAt).TotalMinutes < 30)
            return;
        try
        {
            using var doc = await GetJsonAsync("https://api.bilibili.com/x/web-interface/nav", attachCookie: true, ct: ct);
            if (doc.RootElement.TryGetProperty("data", out var data))
                ExtractWbiKeyFromNav(data);
        }
        catch { }
    }

    private async Task<string> SignWbiQueryAsync(Dictionary<string, string> parameters, CancellationToken ct)
    {
        await EnsureWbiKeyAsync(ct);
        var sorted = new SortedDictionary<string, string>(parameters, StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(_wbiMixinKey))
            sorted["wts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

        var pairs = new List<string>(sorted.Count);
        foreach (var kv in sorted)
        {
            string cleanVal = Regex.Replace(kv.Value, @"[!'()*]", "");
            pairs.Add($"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(cleanVal)}");
        }
        string query = string.Join("&", pairs);
        if (string.IsNullOrEmpty(_wbiMixinKey)) return query;

        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(query + _wbiMixinKey));
        string wRid = Convert.ToHexString(hash).ToLowerInvariant();
        return $"{query}&w_rid={wRid}";
    }

    public async Task<(string QrUrl, string QrKey)> GenerateQrLoginAsync(CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync("https://passport.bilibili.com/x/passport-login/web/qrcode/generate", attachCookie: false, ct: ct);
        var data = doc.RootElement.GetProperty("data");
        return (data.GetProperty("url").GetString() ?? "", data.GetProperty("qrcode_key").GetString() ?? "");
    }

    public async Task<(int Code, string Message, string Cookie)> PollQrLoginAsync(string qrKey, CancellationToken ct = default)
    {
        string url = $"https://passport.bilibili.com/x/passport-login/web/qrcode/poll?qrcode_key={Uri.EscapeDataString(qrKey)}";
        using var resp = await SendFollowRedirectAsync(url, attachCookie: false, ct: ct);
        resp.EnsureSuccessStatusCode();
        string body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");
        int code = data.GetProperty("code").GetInt32();
        string msg = data.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";

        if (code != 0)
            return (code, msg, "");

        var cookieParts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (resp.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (string sc in setCookies)
            {
                string first = sc.Split(';', 2)[0].Trim();
                int eq = first.IndexOf('=');
                if (eq > 0) cookieParts[first[..eq].Trim()] = first[(eq + 1)..].Trim();
            }
        }
        // Also parse query parameters from callback url as backup
        string cbUrl = data.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
        if (!string.IsNullOrEmpty(cbUrl) && Uri.TryCreate(cbUrl, UriKind.Absolute, out var cbUri))
        {
            foreach (string part in cbUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string k = Uri.UnescapeDataString(part[..eq]);
                string v = Uri.UnescapeDataString(part[(eq + 1)..]);
                if (k is "DedeUserID" or "DedeUserID__ckMd5" or "SESSDATA" or "bili_jct" && !cookieParts.ContainsKey(k))
                    cookieParts[k] = v;
            }
        }

        string finalCookie = string.Join("; ", cookieParts.Select(kv => $"{kv.Key}={kv.Value}"));
        return (0, "登录成功", finalCookie);
    }

    public async Task<VideoInfo> ParseInputAsync(string rawInput, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            throw new ArgumentException("请输入 B 站视频链接、BV 号或 av 号");

        string text = rawInput.Trim();

        // Expand b23.tv / bili2233.cn short URL directly
        var shortMatch = Regex.Match(text, @"https?://(?:b23\.tv|bili2233\.cn)/[A-Za-z0-9]+", RegexOptions.IgnoreCase);
        if (shortMatch.Success)
        {
            using var resp = await SendFollowRedirectAsync(shortMatch.Value, attachCookie: false, completion: HttpCompletionOption.ResponseHeadersRead, ct: ct);
            if (resp.RequestMessage?.RequestUri != null)
                text = resp.RequestMessage.RequestUri.AbsoluteUri;
        }

        // Check BV
        var bvMatch = Regex.Match(text, @"BV[0-9A-Za-z]{10}", RegexOptions.IgnoreCase);
        if (bvMatch.Success)
            return await FetchUgcVideoInfoAsync($"bvid={bvMatch.Value}", ct);

        // Check av
        var avMatch = Regex.Match(text, @"(?:^|[^A-Za-z0-9])av(\d+)", RegexOptions.IgnoreCase);
        if (avMatch.Success)
            return await FetchUgcVideoInfoAsync($"aid={avMatch.Groups[1].Value}", ct);

        // Check Bangumi ep/ss
        var epMatch = Regex.Match(text, @"(?:^|[^A-Za-z0-9])ep(\d+)", RegexOptions.IgnoreCase);
        if (epMatch.Success)
            return await FetchBangumiInfoAsync($"ep_id={epMatch.Groups[1].Value}", long.Parse(epMatch.Groups[1].Value), ct);

        var ssMatch = Regex.Match(text, @"(?:^|[^A-Za-z0-9])ss(\d+)", RegexOptions.IgnoreCase);
        if (ssMatch.Success)
            return await FetchBangumiInfoAsync($"season_id={ssMatch.Groups[1].Value}", 0, ct);

        throw new InvalidOperationException("未能识别有效的 B 站链接（支持 BV号、av号、ep/ss 番剧链接或 b23.tv 短链）");
    }

    private async Task<VideoInfo> FetchUgcVideoInfoAsync(string idParam, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://api.bilibili.com/x/web-interface/view?{idParam}", attachCookie: true, ct: ct);
        var root = doc.RootElement;
        int code = root.GetProperty("code").GetInt32();
        if (code != 0)
            throw new InvalidOperationException($"B 站接口返回错误 ({code}): {(root.TryGetProperty("message", out var m) ? m.GetString() : "未知错误")}");

        var d = root.GetProperty("data");
        var info = new VideoInfo
        {
            Bvid = d.GetProperty("bvid").GetString() ?? "",
            Aid = d.GetProperty("aid").GetInt64(),
            Title = d.GetProperty("title").GetString() ?? "未命名视频",
            Author = d.TryGetProperty("owner", out var ow) && ow.TryGetProperty("name", out var on) ? on.GetString() ?? "" : "",
            CoverUrl = d.TryGetProperty("pic", out var pic) ? (pic.GetString() ?? "").Replace("http://", "https://") : "",
            DurationSeconds = d.TryGetProperty("duration", out var dur) ? dur.GetInt32() : 0,
            IsBangumi = false
        };

        if (d.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in pages.EnumerateArray())
            {
                info.Pages.Add(new PageItem
                {
                    PageNumber = p.TryGetProperty("page", out var pn) ? pn.GetInt32() : info.Pages.Count + 1,
                    Cid = p.GetProperty("cid").GetInt64(),
                    PartTitle = p.TryGetProperty("part", out var pt) ? pt.GetString() ?? "" : info.Title,
                    DurationSeconds = p.TryGetProperty("duration", out var pd) ? pd.GetInt32() : info.DurationSeconds,
                    IsSelected = true
                });
            }
        }
        return info;
    }

    private async Task<VideoInfo> FetchBangumiInfoAsync(string queryParam, long targetEpId, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://api.bilibili.com/pgc/view/web/season?{queryParam}", attachCookie: true, ct: ct);
        var root = doc.RootElement;
        int code = root.GetProperty("code").GetInt32();
        if (code != 0)
            throw new InvalidOperationException($"番剧接口错误 ({code}): {(root.TryGetProperty("message", out var m) ? m.GetString() : "")}");

        var res = root.GetProperty("result");
        var info = new VideoInfo
        {
            Title = res.TryGetProperty("season_title", out var st) ? st.GetString() ?? "番剧" : "番剧",
            Author = res.TryGetProperty("up_info", out var up) && up.TryGetProperty("uname", out var un) ? un.GetString() ?? "番剧" : "Bilibili 番剧",
            CoverUrl = res.TryGetProperty("cover", out var cv) ? (cv.GetString() ?? "").Replace("http://", "https://") : "",
            IsBangumi = true
        };

        if (res.TryGetProperty("episodes", out var eps) && eps.ValueKind == JsonValueKind.Array)
        {
            int idx = 1;
            foreach (var ep in eps.EnumerateArray())
            {
                long epId = ep.GetProperty("id").GetInt64();
                long cid = ep.GetProperty("cid").GetInt64();
                string title = ep.TryGetProperty("share_copy", out var sc) ? sc.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(title))
                {
                    string t1 = ep.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                    string t2 = ep.TryGetProperty("long_title", out var ltEl) ? ltEl.GetString() ?? "" : "";
                    title = string.IsNullOrWhiteSpace(t2) ? $"第{t1}话" : $"{t1} {t2}";
                }
                int durMs = ep.TryGetProperty("duration", out var dEl) ? dEl.GetInt32() : 0;
                info.Pages.Add(new PageItem
                {
                    PageNumber = idx++,
                    Cid = cid,
                    EpId = epId,
                    PartTitle = title,
                    DurationSeconds = durMs > 10000 ? durMs / 1000 : durMs,
                    IsSelected = targetEpId == 0 || epId == targetEpId
                });
            }
        }
        return info;
    }

    public async Task<PlayUrlResult> GetPlayUrlAsync(VideoInfo video, PageItem page, int preferredQn = 120, CancellationToken ct = default)
    {
        JsonDocument? doc = null;
        try
        {
            if (video.IsBangumi)
            {
                string url = $"https://api.bilibili.com/pgc/player/web/playurl?ep_id={page.EpId}&cid={page.Cid}&qn={preferredQn}&fnval=4048&fourk=1";
                doc = await GetJsonAsync(url, attachCookie: true, ct: ct);
            }
            else
            {
                bool hasLogin = !string.IsNullOrWhiteSpace(_cookie);
                if (hasLogin)
                {
                    var p = new Dictionary<string, string>
                    {
                        ["bvid"] = video.Bvid,
                        ["cid"] = page.Cid.ToString(),
                        ["qn"] = preferredQn.ToString(),
                        ["fnval"] = "4048",
                        ["fourk"] = "1",
                        ["try_look"] = "1"
                    };
                    string signed = await SignWbiQueryAsync(p, ct);
                    try
                    {
                        doc = await GetJsonAsync($"https://api.bilibili.com/x/player/wbi/playurl?{signed}", attachCookie: true, ct: ct);
                        if (doc.RootElement.GetProperty("code").GetInt32() != 0)
                        {
                            doc.Dispose();
                            doc = null;
                        }
                    }
                    catch
                    {
                        doc?.Dispose();
                        doc = null;
                    }
                }

                if (doc == null)
                {
                    // Guest mode: classic playurl with try_look=1 unlocks full 1080P DASH without login
                    string fallback = $"https://api.bilibili.com/x/player/playurl?bvid={video.Bvid}&cid={page.Cid}&qn={Math.Min(preferredQn, 80)}&fnval=4048&fourk=1&try_look=1";
                    doc = await GetJsonAsync(fallback, attachCookie: hasLogin, ct: ct);
                }
            }

            var root = doc.RootElement;
            int code = root.GetProperty("code").GetInt32();
            if (code != 0)
                throw new InvalidOperationException($"获取视频流失败 ({code}): {(root.TryGetProperty("message", out var m) ? m.GetString() : "")}");

            var data = root.TryGetProperty("data", out var dEl) ? dEl : root.GetProperty("result");
            var result = new PlayUrlResult
            {
                ActualQuality = data.TryGetProperty("quality", out var qEl) ? qEl.GetInt32() : 80
            };

            if (data.TryGetProperty("accept_quality", out var aq) && data.TryGetProperty("accept_description", out var ad))
            {
                int count = Math.Min(aq.GetArrayLength(), ad.GetArrayLength());
                for (int i = 0; i < count; i++)
                {
                    result.AvailableQualities.Add(new QualityOption
                    {
                        QualityId = aq[i].GetInt32(),
                        Label = ad[i].GetString() ?? aq[i].GetInt32().ToString()
                    });
                }
            }

            if (data.TryGetProperty("dash", out var dash) && dash.ValueKind == JsonValueKind.Object)
            {
                if (dash.TryGetProperty("video", out var vids) && vids.ValueKind == JsonValueKind.Array)
                {
                    foreach (var v in vids.EnumerateArray())
                        result.Videos.Add(ParseMediaStream(v));
                }
                if (dash.TryGetProperty("audio", out var auds) && auds.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in auds.EnumerateArray())
                        result.Audios.Add(ParseMediaStream(a));
                }
                if (dash.TryGetProperty("flac", out var flac) && flac.ValueKind == JsonValueKind.Object &&
                    flac.TryGetProperty("audio", out var flacAudio) && flacAudio.ValueKind == JsonValueKind.Object)
                {
                    result.Audios.Add(ParseMediaStream(flacAudio));
                }
                if (dash.TryGetProperty("dolby", out var dolby) && dolby.ValueKind == JsonValueKind.Object &&
                    dolby.TryGetProperty("audio", out var dolbyAuds) && dolbyAuds.ValueKind == JsonValueKind.Array)
                {
                    foreach (var da in dolbyAuds.EnumerateArray())
                        result.Audios.Add(ParseMediaStream(da));
                }

                // Filter AvailableQualities down to ones actually present in DASH streams if needed
                var presentIds = new HashSet<int>(result.Videos.Select(v => v.QualityId));
                foreach (var opt in result.AvailableQualities)
                {
                    if (!presentIds.Contains(opt.QualityId))
                        opt.Label += " (需登录/大会员)";
                }
            }
            else if (data.TryGetProperty("durl", out var durl) && durl.ValueKind == JsonValueKind.Array && durl.GetArrayLength() > 0)
            {
                var first = durl[0];
                result.FallbackDurl = first.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                if (first.TryGetProperty("backup_url", out var bEl) && bEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var b in bEl.EnumerateArray())
                        if (!string.IsNullOrEmpty(b.GetString())) result.FallbackDurlBackups.Add(b.GetString()!);
                }
            }

            return result;
        }
        finally
        {
            doc?.Dispose();
        }
    }

    private static MediaStreamInfo ParseMediaStream(JsonElement el)
    {
        var urls = new List<string>();
        if (el.TryGetProperty("baseUrl", out var bu) && !string.IsNullOrEmpty(bu.GetString()))
            urls.Add(bu.GetString()!);
        else if (el.TryGetProperty("base_url", out var bu2) && !string.IsNullOrEmpty(bu2.GetString()))
            urls.Add(bu2.GetString()!);

        if (el.TryGetProperty("backupUrl", out var bku) && bku.ValueKind == JsonValueKind.Array)
            foreach (var item1 in bku.EnumerateArray())
                if (!string.IsNullOrEmpty(item1.GetString())) urls.Add(item1.GetString()!);
        else if (el.TryGetProperty("backup_url", out var bku2) && bku2.ValueKind == JsonValueKind.Array)
            foreach (var item2 in bku2.EnumerateArray())
                if (!string.IsNullOrEmpty(item2.GetString())) urls.Add(item2.GetString()!);

        return new MediaStreamInfo
        {
            QualityId = el.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0,
            Width = el.TryGetProperty("width", out var wEl) ? wEl.GetInt32() : 0,
            Height = el.TryGetProperty("height", out var hEl) ? hEl.GetInt32() : 0,
            Codecs = el.TryGetProperty("codecs", out var cEl) ? cEl.GetString() ?? "" : "",
            Bandwidth = el.TryGetProperty("bandwidth", out var bwEl) ? bwEl.GetInt64() : 0,
            CandidateUrls = PrioritizeCdnUrls(urls)
        };
    }

    public static List<string> PrioritizeCdnUrls(IEnumerable<string> rawUrls)
    {
        int Score(string url)
        {
            string lower = url.ToLowerInvariant();
            if (lower.Contains("upos-sz-mirror") && !lower.Contains("mcdn")) return 0;
            if (lower.Contains(".bilivideo.com") && !lower.Contains("mcdn")) return 1;
            if (lower.Contains(".bilivideo.cn") && !lower.Contains("mcdn")) return 2;
            if (lower.Contains("mcdn.bilivideo")) return 3;
            return 4;
        }
        return rawUrls.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().OrderBy(Score).ToList();
    }

    public async Task<byte[]> DownloadBytesAsync(string url, CancellationToken ct = default)
    {
        using var resp = await SendFollowRedirectAsync(url, attachCookie: false, ct: ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task DownloadDanmakuXmlAsync(long cid, string outputPath, CancellationToken ct = default)
    {
        string url = $"https://comment.bilibili.com/{cid}.xml";
        using var resp = await SendFollowRedirectAsync(url, attachCookie: false, ct: ct);
        resp.EnsureSuccessStatusCode();
        byte[] raw = await resp.Content.ReadAsByteArrayAsync(ct);
        // Bilibili comment.xml is often raw deflate without standard Content-Encoding header
        if (raw.Length > 2 && raw[0] != (byte)'<')
        {
            try
            {
                using var ms = new MemoryStream(raw);
                using var ds = new DeflateStream(ms, CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                await ds.CopyToAsync(outMs, ct);
                raw = outMs.ToArray();
            }
            catch { }
        }
        await File.WriteAllBytesAsync(outputPath, raw, ct);
    }

    public async Task DownloadMediaStreamAsync(
        IReadOnlyList<string> candidateUrls,
        string destPath,
        int threadCount,
        Action<long, long, double> onProgress,
        CancellationToken ct)
    {
        Exception? lastEx = null;
        foreach (string url in candidateUrls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await DownloadSingleUrlWithRangesAsync(url, destPath, Math.Clamp(threadCount, 1, 8), onProgress, ct);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastEx = ex;
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
            }
        }
        throw new InvalidOperationException($"所有 CDN 节点均下载失败: {lastEx?.Message}", lastEx);
    }

    private async Task DownloadSingleUrlWithRangesAsync(
        string url,
        string destPath,
        int threadCount,
        Action<long, long, double> onProgress,
        CancellationToken ct)
    {
        // Probe total size & range support with Range: bytes=0-0
        long totalSize = -1;
        bool supportsRange = false;
        using (var probe = await SendFollowRedirectAsync(url, attachCookie: false, rangeStart: 0, rangeEnd: 0, completion: HttpCompletionOption.ResponseHeadersRead, ct: ct))
        {
            if (probe.StatusCode == HttpStatusCode.PartialContent && probe.Content.Headers.ContentRange?.Length is long len && len > 0)
            {
                totalSize = len;
                supportsRange = true;
            }
            else if (probe.IsSuccessStatusCode && probe.Content.Headers.ContentLength is long cl && cl > 0)
            {
                totalSize = cl;
                supportsRange = false;
            }
            else
            {
                probe.EnsureSuccessStatusCode();
            }
        }

        // Small files (< 3 MB) or servers without Range -> fast single stream
        if (!supportsRange || totalSize < 3 * 1024 * 1024 || threadCount <= 1)
        {
            using var resp = await SendFollowRedirectAsync(url, attachCookie: false, completion: HttpCompletionOption.ResponseHeadersRead, ct: ct);
            resp.EnsureSuccessStatusCode();
            long expected = resp.Content.Headers.ContentLength ?? totalSize;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
            byte[] buf = new byte[131072];
            long done = 0;
            var sw = Stopwatch.StartNew();
            var lastTick = TimeSpan.Zero;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (sw.Elapsed - lastTick >= TimeSpan.FromMilliseconds(120))
                {
                    double speed = done / Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    onProgress(done, expected > 0 ? expected : done, speed);
                    lastTick = sw.Elapsed;
                }
            }
            onProgress(done, expected > 0 ? expected : done, done / Math.Max(0.05, sw.Elapsed.TotalSeconds));
            return;
        }

        // Pre-allocate file & run concurrent ranged chunks with lock-free RandomAccess.WriteAsync
        using SafeFileHandle handle = File.OpenHandle(destPath, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.Asynchronous, preallocationSize: totalSize);
        long downloaded = 0;
        var swAll = Stopwatch.StartNew();
        long lastReportMs = 0;
        long chunkSize = (totalSize + threadCount - 1) / threadCount;

        var tasks = new List<Task>(threadCount);
        for (int i = 0; i < threadCount; i++)
        {
            long start = i * chunkSize;
            if (start >= totalSize) break;
            long end = Math.Min(totalSize - 1, start + chunkSize - 1);

            tasks.Add(Task.Run(async () =>
            {
                long cursor = start;
                int retries = 0;
                while (cursor <= end)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var resp = await SendFollowRedirectAsync(url, attachCookie: false, rangeStart: cursor, rangeEnd: end, completion: HttpCompletionOption.ResponseHeadersRead, ct: ct);
                        if (resp.StatusCode != HttpStatusCode.PartialContent && resp.StatusCode != HttpStatusCode.OK)
                            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

                        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                        byte[] buf = new byte[131072];
                        int read;
                        while ((read = await stream.ReadAsync(buf, ct)) > 0)
                        {
                            await RandomAccess.WriteAsync(handle, buf.AsMemory(0, read), cursor, ct);
                            cursor += read;
                            long curTotal = Interlocked.Add(ref downloaded, read);
                            long nowMs = swAll.ElapsedMilliseconds;
                            long prevMs = Interlocked.Read(ref lastReportMs);
                            if (nowMs - prevMs >= 120 && Interlocked.CompareExchange(ref lastReportMs, nowMs, prevMs) == prevMs)
                            {
                                double speed = curTotal / Math.Max(0.05, swAll.Elapsed.TotalSeconds);
                                onProgress(curTotal, totalSize, speed);
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        retries++;
                        if (retries > 2) throw;
                        await Task.Delay(350 * retries, ct);
                    }
                }
            }, ct));
        }

        await Task.WhenAll(tasks);
        onProgress(totalSize, totalSize, totalSize / Math.Max(0.05, swAll.Elapsed.TotalSeconds));
    }
}
