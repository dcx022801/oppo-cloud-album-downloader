# 第三方组件声明

本项目（OPPO 云相册下载器）按 GPL-2.0-or-later 发布，完整许可证文本见 `LICENSE`。

## aria2 1.37.0（Windows 64 位）

- 官方发布页：<https://github.com/aria2/aria2/releases/tag/release-1.37.0>
- 官方发布包：`aria2-1.37.0-win-64bit-build1.zip`
  - URL：<https://github.com/aria2/aria2/releases/download/release-1.37.0/aria2-1.37.0-win-64bit-build1.zip>
  - SHA-256：`67d015301eef0b612191212d564c5bb0a14b5b9c4796b76454276a4d28d9b288`
- 随本程序分发的文件：`aria2\aria2c.exe`（ariac 1.37.0，64 位）、`aria2\COPYING`（GPL-2.0 文本）、`aria2\LICENSE.OpenSSL`。
- 许可证：GPLv2-or-later（aria2 主页与源码：<https://github.com/aria2/aria2>）。
- 使用方式：作为独立子进程运行；只通过 `127.0.0.1` 本地 JSON-RPC 控制，每次启动使用随机 `rpc-secret`，不修改 aria2 源码或二进制。

## Microsoft.Web.WebView2 SDK 1.0.4443.33

- NuGet 包：`Microsoft.Web.WebView2` 1.0.4443.33
  - 包 SHA-256：`a570cb0767db31c525040c4f889aa32cedbd71ff92d5fc2e0e98b85f9530d44b`
- 许可证与声明：来自该 NuGet 包的 `LICENSE.txt` 与 `NOTICE.txt`，随发行版放在 `licenses\WebView2-LICENSE.txt`、`licenses\WebView2-NOTICE.txt`。
- Microsoft WebView2 Runtime 是系统组件，本程序只检测并使用它，不静默安装；缺失时给出中文提示与微软官方安装入口。

## 本项目使用的 .NET

- .NET 10（Windows Desktop Runtime / SDK），按 MIT 许可证；自包含发布包含运行时文件。
