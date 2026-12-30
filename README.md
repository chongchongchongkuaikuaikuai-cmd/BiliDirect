# BiliDirect

轻量、纯净的 Windows B 站无代理直连多线程视频下载器（.NET 6 WPF 单文件），全程直连 B 站官方接口与国内 CDN，不经过任何第三方中转服务器。

## 特性

- **Socket 级绕过系统代理**：内置 `SocketsHttpHandler { UseProxy = false }`，即使本机开启全局/系统代理，下载流量依然 100% 走本地直连，不消耗代理流量。
- **多线程分片 + 优选 CDN**：支持 1–8 线程并发 Range 下载，自动优先选择 `upos` 镜像节点并屏蔽慢速 PCDN，内置 `backupUrl` 自动回退与 302 重定向处理。
- **免登录 1080P & 官方扫码登录**：未登录模式自动通过 `try_look=1` 获取 1080P DASH 音视频流；支持 B 站官方二维码扫码登录解锁 1080P60 / 1080P+ / 4K / 大会员画质，登录 Cookie 使用 Windows DPAPI 本地加密保存。
- **全格式支持**：支持粘贴链接、完整分享文案、`BV` / `av` / `ep` / `ss` / `b23.tv` 短链、多 P 选集、AVC/HEVC/AV1 编码选择、输出 `MP4` / `MP3 320k` / `M4A` / 纯视频，并支持一键保存高清封面与 XML 弹幕。

## 使用要求

- Windows 10 / 11 (x64)
- [.NET 6.0 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/6.0)
- 系统 `PATH`（或程序同目录）中存在 `ffmpeg.exe` 用于无损音视频封装。

## 快速开始

从 [Releases](../../releases) 下载 `BiliDirect-v1.0.0-win-x64.zip` 解压运行 `BiliDirect.exe` 即可。

## 从源码构建

```powershell
dotnet publish BiliDirect.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o .\publish
```

## 开源协议

MIT License
