# OPPO 云相册下载器 v1.0.0

首个公开发布版本（2026-12-30）。

## 功能

- 程序内独立的官方登录窗口（WebView2，专用配置目录，不读取系统 Chrome/Edge 的登录态）；登录（含新设备可能触发的手机验证码/身份验证）完成后，由用户手动点击「我已完成登录，进入下载器」，程序校验相册接口通过后进入主界面。
- 带缩略图的时间线/相册来源面板，按拍摄日期分组；支持来源、媒体类型（全部/照片/视频）、拍摄日期筛选。
- 单击勾选、Shift 连选、全选当前筛选结果（自动加载该来源全部分页）、取消选择、仅选未下载。
- 内置官方 aria2c 1.37.0，通过仅绑定 `127.0.0.1` 的 JSON-RPC 控制（每次启动随机 `rpc-secret`）；支持同时下载多个文件（默认 3，可设 1–8）、暂停/继续、重试（默认 5 次，可设 0–10）、取消、打开所在目录、任务进度/速度显示。
- 下载任务面板提供 **已完成 / 未完成 / 下载中 / 下载失败** 四类标签（带数量），默认显示「未完成」（所有尚未完成的任务，含下载中与失败）；任务完成时自动排到任务列表最后。
- 按 `下载目录\拍摄年份\拍摄年份-月份\原文件名` 归档；非法文件名清洗、Windows 保留名规避；已存在完整同名文件跳过，重名不覆盖（`名称 (1).扩展名`）。
- 启动下载目录确认窗（Known Folder 解析系统真实“下载”文件夹；留空使用其下 `oppo`；支持“不再提示”；取消即退出）；设置页可重新开启询问、更改目录、调整并发/重试。
- **开源与第三方声明**：主界面右上角新增「声明」窗口，明确声明本软件为 GPL-2.0-or-later 开源软件（源代码仓库：<https://github.com/dcx022801/oppo-cloud-album-downloader>），并使用内置 **aria2 1.37.0**（GPLv2-or-later，源码：<https://github.com/aria2/aria2>，含许可证与 SHA-256）；主界面底部常驻显示 `GPL-2.0-or-later · 使用 aria2 1.37.0 · 源码：github.com/dcx022801/oppo-cloud-album-downloader`。README 顶部新增“开源与第三方声明”章节。
- **登录态自动续期**：进入主界面后立即、并在运行期间每 3 分钟调用 `POST /ucweb/token/v1/refresh` 延长会话；任一接口返回 401/403/222 时先自动刷新登录态并重试一次，只有刷新也失败才提示重新登录（不再仅因登录态到期就直接报“登录状态已失效”）。
- 只读：仅调用登录、设备/相册列表、缩略图、临时签名/路由与单文件原件下载读取接口；不上传、删除、移动、分享或编辑云端数据。无遥测、无自动更新、无大图/视频在线预览。

## 实测与已知限制

- 服务端当前忽略 `Range`（返回 HTTP 200 与完整文件），故采用单文件单连接；**不提供多连接分片，不承诺跨会话断点续传**，失败/退出/重启后从头重下。`每文件连接数` 设置固定按 1 生效。
- 登录会话 Cookie 为会话级（`expires=-1`），每次启动会重新打开登录窗口；全新 WebView2 配置可能需要完成手机短信验证码二次验证。
- 测试账号仅包含 12 张 jpg/png 图片、1 个相册、无视频与实况照片；视频（`fileMediaType=3`）、实况（`isOlive`）、HEIC/RAW、备份设备来源等未实测。
- 仅支持 `cloud.oppo.com` 国内站；不实现官网批量 ZIP/准备任务路径。

## 已验证

- 13 项自动测试全部通过：`ctoken` 浏览器向量、AES-CTR 向量、V2 信封结构、requestId 格式、文件名清洗/保留名、Known Folder 解析、目录可写性、落盘路径/跳过/重名后缀、时间字段优先级、`transparent/isOlive` 解析、大小格式化、设置与索引读写。
- C# 客户端真实账号联调：`deviceView`→12 项、`getAlbumCount`、`dayView`、`albumDirList`、`albumDirDetail`、250×250 缩略图、`download_file` 302 解析、aria2 单文件下载，落盘 17,531 字节与云端 `fileSize` 一致。
- 界面实测：WebView2 登录 + 手机验证码二次验证 → 手动确认 → 主界面加载 12 张缩略图 → 勾选 1 项（预计 3.67 MB）→“下载所选”→ aria2 完成，落盘 3,845,021 字节与云端大小一致。

## 发行包内容

`OppoCloudAlbumDownloader-1.0.0-win-x64.zip`（绿色版，自包含 .NET 10，解压即用）：

- `OppoCloudAlbumDownloader.exe`
- `aria2\aria2c.exe`（1.37.0，官方 Windows x64 发布包，SHA-256 `be2099c214f63a3cb4954b09a0becd6e2e34660b886d4c898d260febfe9d70c2`）
- `aria2\COPYING`、`aria2\LICENSE.OpenSSL`
- `LICENSE`（GPL-2.0）、`THIRD-PARTY-NOTICES.md`、`README.md`、`docs\research-actual.md`
- `licenses\WebView2-LICENSE.txt`、`licenses\WebView2-NOTICE.txt`

- ZIP SHA-256：`b04fba5a4495d67a01c641d2e4ee8526fa3e18c7475992aa9b1a779a40145c7e`
- 校验文件：`SHA256SUMS.txt`

## 系统要求

Windows 10/11 x64；系统已安装 Microsoft WebView2 Runtime（缺失时程序给出中文提示与微软官方安装入口，不静默安装）。无需另装 .NET 运行时。

## 许可证

GPL-2.0-or-later。
