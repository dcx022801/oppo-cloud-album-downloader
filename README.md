# OPPO 云相册下载器

仅用于下载自己 OPPO 云相册（`cloud.oppo.com` 国内站）原件的 Windows 桌面程序：在程序内打开官方登录页，用带缩略图的面板浏览、筛选、批量选择，再由内置 aria2 下载所选原件。

- 只读：只调用登录、设备/相册列表、缩略图、临时签名/路由与单文件原件读取接口；**不提供上传、删除、移动、分享或任何云端修改**。
- 不读取系统 Chrome/Edge 的登录态、Cookie、缓存或密码；登录只发生在程序自己的 WebView2 窗口与专用配置目录中。
- 不保存密码、验证码或 Cookie 到仓库/日志；`sign`、`TOKENKEY`、`rpc-secret` 不写入普通日志、错误提示或文档。
- 许可证：GPL-2.0-or-later；第三方组件见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

## 开源与第三方声明（重要）

- **本软件是自由软件，源代码公开**：按 **GPL-2.0-or-later** 发布，源代码仓库：<https://github.com/dcx022801/oppo-cloud-album-downloader>。可自由使用、研究、修改和再分发；本程序按“现状”提供，不附带任何担保，详见 [LICENSE](LICENSE)。
- **本软件使用 aria2 下载原件**：内置官方 **aria2 1.37.0**（Windows x64，独立子进程 `aria2\aria2c.exe`）完成下载。aria2 按 **GPLv2-or-later** 发布，源码：<https://github.com/aria2/aria2>，官方发布页：<https://github.com/aria2/aria2/releases/tag/release-1.37.0>。随包提供 `aria2\COPYING`、`aria2\LICENSE.OpenSSL` 与 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
  - 官方发布包 `aria2-1.37.0-win-64bit-build1.zip` SHA-256：`67d015301eef0b612191212d564c5bb0a14b5b9c4796b76454276a4d28d9b288`
  - 内置 `aria2c.exe` SHA-256：`be2099c214f63a3cb4954b09a0becd6e2e34660b886d4c898d260febfe9d70c2`
- **其他第三方组件**：Microsoft.Web.WebView2 SDK 1.0.4443.33（许可证与声明见 `licenses\WebView2-LICENSE.txt`、`licenses\WebView2-NOTICE.txt`）；.NET 10 运行时按 MIT 许可证。
- 程序主界面右上角有 **「声明」** 按钮，可随时查看以上声明，并打开本软件开源仓库、aria2 源码和许可证文件；主界面底部也常驻显示开源许可、aria2 使用与源码地址。

## 系统要求

- Windows 10 / 11 x64
- Microsoft WebView2 Runtime（缺失时程序会显示中文提示并给微软官方安装入口，不静默安装）
- 绿色版 ZIP 为自包含发布，不需要另外安装 .NET 运行时

## 使用

1. 解压 Release 中的绿色版 ZIP，运行 `OppoCloudAlbumDownloader.exe`。
2. 启动时确认下载目录（留空 = 系统「下载」文件夹下的 `oppo`；按 Known Folder 解析，本机当前指向 NAS 时也正确）。取消或关闭该窗口会直接退出，不启动 aria2、不排队下载。勾选「不再提示」后以后启动直接使用已保存目录。
3. 在程序内嵌的官方登录页完成登录（账号、密码、新设备可能出现的手机短信验证码/身份验证都由你本人输入）。**登录完成由你手动确认**：看到相册可用（或按页面提示完成“验证身份”）后，点击登录窗底部「我已完成登录，进入下载器」。程序此时才读取 Cookie 并用一次只读接口校验；通过后进入主界面，未通过会留在登录窗并提示原因（例如需先在页面内完成身份验证）。
4. 选择来源（同步数据/备份设备的时间线或相册）、类型、拍摄日期，点击缩略图勾选（Shift 连选），或用「全选当前筛选结果」「仅选未下载」。
5. 点击「下载所选」，右侧会自动打开「下载任务」面板：任务按 **已完成 / 未完成 / 下载中 / 下载失败** 四类标签筛选（默认「未完成」；「未完成」包含所有尚未完成的任务，含下载中与失败）；任务完成时自动排到任务列表最后。可查看进度、暂停/继续、重试、取消或打开所在目录。

原件保存规则：`<下载目录>\<拍摄年份>\<拍摄年份-月份>\<原文件名>`（优先 `datetaken`，依次回退 `createTime`、`uploadTime`、`fileModifyTime`、`updateTime`）。Windows 非法文件名字符替换为 `_`，尾随点/空格去除，`CON`/`NUL`/`COM1` 等保留名前加 `_`。已存在且完整（无 `.aria2` 控制文件且大小与云端一致）的同名文件跳过；同名但大小不同/有残留文件时不覆盖，另存为 `原名 (1).扩展名`、`原名 (2)...`。

## 实测结论与当前限制

带授权测试账号的只读实测记录见 [docs/research-actual.md](docs/research-actual.md)。重要限制：

- **服务端当前不支持 Range**：最终媒体地址对 `Range: bytes=...` 返回 HTTP 200 与完整文件（尽管响应带 `Accept-Ranges: bytes`）。因此本程序使用 aria2 单文件单连接下载，**不提供多连接分片，也不承诺跨会话断点续传**；失败、取消或重启后从头重下。设置里的「每文件连接数」固定按 1 生效。
- 测试账号仅有 12 张 jpg/png 图片、1 个相册（屏幕截图）、0 个回收站，无视频、无实况照片。`fileMediaType=3`、实况（`isOlive`）、HEIC/RAW 等未实测；程序按元数据尽量保留原始文件名与类型，不转码、不压缩、不改扩展名。
- 不下载官网生成的服务端 ZIP，也不实现官网的批量准备任务；只逐文件取原件。
- 不带大图预览、视频在线播放、上传/删除/移动/分享/编辑、自动更新或遥测。缩略图固定按 `w=250&h=250` 请求并缓存。
- 仅支持 `cloud.oppo.com` 国内站（默认 API 基址 `https://ck-rest-cn.oppo.com`）。
- 登录会话 Cookie 为会话级（`expires=-1`），程序不把 Cookie 另行缓存到磁盘；关闭程序后会话不保留，下次启动会重新打开官方登录窗口。全新 WebView2 配置/新设备通常需要完成一次手机验证码二次验证（页面提示“部分功能需验证身份后使用”时按提示验证）。
- **运行期间自动刷新登录态**：进入主界面后立即、并在运行期间每 3 分钟调用 `POST /ucweb/token/v1/refresh` 续期当前会话（若响应带 `Set-Cookie` 会更新内存中的 Cookie）；任一接口返回 401/403 时会先自动刷新登录态并重试一次，只有刷新也失败才提示重新登录。关闭程序后会话仍不保留，下次启动需要重新登录。
- 界面实测（2026-12-30）：登录（含手机验证码二次验证）→ 手动确认 → 主界面加载 12 张缩略图 → 勾选 1 项（预计 3.67 MB）→ aria2 下载完成，落盘文件 3,845,021 字节，与云端 `fileSize` 一致。

## 实现概要

- 技术：C# / .NET 10、WPF、Microsoft.Web.WebView2、内置 aria2c 1.37.0（JSON-RPC，仅绑定 `127.0.0.1`，每次启动随机 `rpc-secret`）。
- 加密协议：复现前端 V2 数字信封（2048 位 RSA PKCS#1 v1.5 + AES-CTR 无填充 + `ctoken`/`TOKENKEY`/`nonce`/`requestId`，请求头 `OCLOUD-DIGITAL-ENVELOPE: V2`、`OCLOUD-AUTH-TERMINAL: web`）。实现位于 `src/OppoCloudAlbumDownloader.Core/OppoEnvelope.cs`，不包含任何账号或令牌。
- 下载：应用先用 `GET /albumpc/v4/download_file` 解析 302 的自包含签名媒体地址，再把该地址交给 aria2；最终地址无需 Cookie。`sign`/`getRoute` 有缓存并在 401/403/222 时刷新重试；登录态通过 `POST /ucweb/token/v1/refresh` 自动续期（进入主界面后一次 + 每 3 分钟一次；接口返回 401/403 时立即刷新并重试一次），只有刷新失败才提示重新登录。
- 目录结构：
  - `src/OppoCloudAlbumDownloader.Core`：模型、加密、只读 API 客户端、路径/设置/索引、aria2 客户端
  - `src/OppoCloudAlbumDownloader`：WPF 界面（启动目录确认、登录窗口、主面板/任务面板、设置）
  - `tests/OppoCloudAlbumDownloader.Tests`：零依赖控制台测试运行器（加密向量、路径规则、设置与索引）
  - `third_party/aria2`：aria2 1.37.0 官方发布包的 `aria2c.exe`、`COPYING`、`LICENSE.OpenSSL`
  - `third_party/webview2`：WebView2 SDK 的许可证/声明文件
  - `scripts/build-release.ps1`：发布与打包脚本

## 数据位置

`%LOCALAPPDATA%\OppoCloudAlbumDownloader`：

- `settings.json`：下载目录、是否跳过启动询问、并发/重试设置
- `index.json`：下载记录（按 `globalUniqId` 记录最终路径与状态）；启动时清理本应用产生的未完成临时文件（服务端不支持 Range）
- `webview2\`：本应用专用 WebView2 用户数据（登录会话）；不读写系统浏览器配置
- `cache\thumbnails\`：缩略图缓存
- `logs\app.log`：仅含操作类别、数量、错误类型；不含 URL 查询串、Cookie、令牌、文件名

## 构建

要求：.NET 10 SDK（含 Windows Desktop）、Windows 10/11 x64；`third_party\aria2\aria2c.exe` 为官方 1.37.0。

```powershell
# 运行测试
dotnet run --project tests\OppoCloudAlbumDownloader.Tests\OppoCloudAlbumDownloader.Tests.csproj -c Release

# 构建并打绿色版 ZIP（自包含 win-x64）与 SHA256SUMS.txt
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts\build-release.ps1
```

`scripts/build-release.ps1` 会校验 `aria2c.exe` 版本为 1.37.0，执行 `dotnet publish -r win-x64 --self-contained true -p:PublishSingleFile=true`，把主程序、`aria2\`（`aria2c.exe`、`COPYING`、`LICENSE.OpenSSL`）、`LICENSE`、`THIRD-PARTY-NOTICES.md`、`licenses\WebView2-*.txt` 打入 `artifacts\OppoCloudAlbumDownloader-<版本>-win-x64.zip`，并生成 `artifacts\SHA256SUMS.txt`。离线构建时可传入 `-LocalSource .\local-packages`（先用 NuGet 客户端准备 WebView2、.NET 10 win-x64 运行时包与 ILLink 任务包）。

### 测试说明

测试运行器不依赖外部测试框架，覆盖：`ctoken` 与浏览器抓包向量一致、AES-CTR 与 pycryptodome 向量一致、V2 信封结构、`requestId` 格式、文件名清洗/保留名、Known Folder 下载目录解析、目录可写性、落盘路径/跳过/重名后缀、时间字段优先级、`transparent/isOlive` 解析、大小格式化、设置读写与范围钳制、下载索引读写。

联调脚本 `research/livecheck`（不入库）使用真实测试账号 Cookie 验证了 C# V2 协议、`deviceView`/`getAlbumCount`/`dayView`/`albumDirList`/`albumDirDetail`、缩略图、`download_file` 302 解析、aria2 RPC 单文件下载与字节一致性。

## 许可证

- 本项目：GPL-2.0-or-later，见 [LICENSE](LICENSE)。
- aria2：GPL-2.0-or-later（`third_party\aria2\COPYING`），另含 OpenSSL 许可证片段（`LICENSE.OpenSSL`）。
- Microsoft.Web.WebView2 SDK：按 NuGet 包内 `LICENSE.txt` 与 `NOTICE.txt` 分发（打包进 `licenses\`）。
