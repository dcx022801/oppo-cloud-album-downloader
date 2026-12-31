# OPPO 云相册下载器 v0.0.5

修复登录后主窗口白屏卡死的问题。

## 修复内容

- 登录后启动阶段不再阻塞界面线程：下载索引的读取与不完整记录清理移到后台线程执行，主窗口先显示。
- 索引清理改为批量处理，只在整个清理结束后写盘一次。旧逻辑每处理一条记录就把完整索引（实测 15,615 条、约 6.7 MB）重写一遍，下载目录在网络盘时会长时间白屏。
- 单文件发布的主程序可直接运行；发行包只保留可执行程序与内置 aria2。

## 发行包内容

`OppoCloudAlbumDownloader-0.0.5-win-x64.zip`：

- `OppoCloudAlbumDownloader.exe`（自包含 .NET 10，单文件）
- `aria2\aria2c.exe`（官方 1.37.0 Windows x64）
- `aria2\COPYING`、`aria2\LICENSE.OpenSSL`（aria2 许可证）

不包含 README、文档、图片或其他运行时文件，也不上传 `SHA256SUMS.txt`。

## 验证

- 自动测试 14 项全部通过，新增“3000 条索引批量清理只写盘一次且不长时间阻塞”回归测试。
- 本机实际索引 15,615 条、下载目录为 SMB 网络盘；修复前启动清理会逐条全量写盘，修复后后台执行并只写盘一次。

## 系统要求

Windows 10/11 x64；系统已安装 Microsoft WebView2 Runtime；无需另装 .NET 运行时。

## 许可证

GPL-2.0-or-later。源码：<https://github.com/dcx022801/oppo-cloud-album-downloader>
