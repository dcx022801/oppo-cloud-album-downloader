# OPPO 云相册带登录态只读实测记录

- 日期：2026-12-30（Asia/Shanghai）
- 范围：`cloud.oppo.com` 国内站相册；仅调用登录、列表、缩略图、临时签名与原件下载读取接口；未执行上传、删除、移动、分享等写入操作。
- 账号：用户提供的测试账号；本文不记录账号、密码、验证码、Cookie、令牌、设备指纹、真实文件名等敏感数据。
- 原始抓包与解密响应保存在 `research/capture/`（已被 `.gitignore` 排除，不入库）。

## 1. 登录

- 未登录访问 `https://cloud.oppo.com/module.html#/photo` 会跳转到 `https://cloud.oppo.com/login.html?callback=...`。
- 登录页点击「登录账号」后，页面嵌入 `id.oppo.com` 的 OPPO/HeyTap 统一登录 SDK iframe（`id.oppo.com/v3/popper/login?...`）。表单为手机号 + 密码，首次需要同意《账号使用协议及隐私保护》。
- 登录成功后跳回 `https://cloud.oppo.com/index.html`；再进入 `module.html#/photo` 可显示相册。
- 新设备通常会出现「手机验证码验证」弹窗（短信发送到绑定手机，5 分钟内有效）；验证码只能由用户本人完成。本次研究浏览器因用户当天已登录过浏览器，未触发二次验证。
- 登录后出现的关键 Cookie（只列名称）: `TOKENKEY`（`.oppo.com`）、`HASLOGIN`（`cloud.oppo.com`）、`USER_ID_DIGEST`、`OCLOUD_ACCESS_TOKEN`、`OCLOUD_USER_REGION` 等。

## 2. 加密封装

相册 chunk 使用的新请求封装（chunk-common 模块 `ff59`，axios）如下：

1. 明文载荷 = 数据字段 + `ctoken`（`TOKENKEY` 的 DJB2 变体哈希）、`TOKENKEY`、`nonce`（`Math.floor(1e8*Math.random())`）、`requestId`（`e1bd`：21 个随机字节映射为 `[0-9a-zA-Z_-]`）。
2. V2 信封（`OcloudEncrypt`，chunk-vendors-ext）：`rsaPublicKey` 为 2048 位；随机生成 16 字符的 key/iv（`genKeyIv(128)`，字符集 `a-z0-9`；V2 下不做 Base64 包装）。
3. 组包：`RSA_PKCS1v15(key) + "." + RSA_PKCS1v15(iv) + "." + Base64(AES-CTR(key,iv,noPadding,JSON明文))`。
4. 请求头：`Content-Type: application/json`、`OCLOUD-DIGITAL-ENVELOPE: V2`、`OCLOUD-AUTH-TERMINAL: web`、`Accept-Language: zh-CN`、Cookie。
5. 响应：AES-CTR 用同一 key/iv 解密（无填充）后 `JSON.parse`。
6. 旧封装（chunk-common 模块 `cc76`）仍用于 `sign`、`getRoute`、`config` 等：表单明文载荷仅追加 `TOKENKEY` 与 `ctoken`；其 V1 加密（512 位 RSA + AES-CBC）对新接口已不适用：不带 V2 头的加密请求调用 `deviceView` 会收到 HTTP 222 与 94 字节 DER 公钥挑战。

公钥来源：`chunk-vendors-ext.6fac462e.js` 中 `OcloudEncrypt` 的 `V2.rsaPublicKey`；V2 配置同时写明 `rsaKeySize: 2048, aesKeyIvSize: 256, aesMode: "CTR", aesPadding: "nopadding"`（`genKeyIv()` 不传参时取默认 128，即 16 字符）。

## 3. 实测接口与字段

| 用途 | 方法与路径 | 实测结果 |
|---|---|---|
| 临时签名 | 明文表单 POST `/albumpc/v1/sign` | `{"errorCode":0,"errmsg":"ok","token","uploadToken"}` |
| 临时路由 | 明文表单 POST `/albumpc/v1/getRoute` | `{"errorCode":0,"errmsg":"ok","route":{"userId","manufacturer","bucket","address":["https://…"],"ioLimit","serverTime","retryTime"},"playVideo":false}`；bucket 长度 22，address[0] 为临时介质主机 |
| 设备/来源 | 加密 POST `/portal/h5/album/v1/deviceView`，载荷 `{}` | `code=200`，`data: {syncAmount:12, currentDevice:null, backupDatas:[]}` → 前端映射为 `{deviceId:"syncAll", modeType:"sync"}` |
| 计数 | 加密 POST `/portal/h5/album/v1/getAlbumCount`，`{businessType:"sync",deviceId:"syncAll"}` | `code=200`，`data.fileCount = {photo:12, album:1, recycle:0}` |
| 时间线 | 加密 POST `/albumpc/v4/dayView`，`{transparent:"",firstPage:true,businessType:"sync",deviceId:"syncAll"}` | `code=200`；`data: {items, transparent(39 字符游标), final:true}`；`items[].date` 为 `YYYYMMDD`；`items[].cloudAlbumItemList[]` 共 12 项 |
| 相册目录 | 加密 POST `/portal/h5/album/v1/albumDirList`，`{last:"0",type:1,businessType:"sync",deviceId:"syncAll"}` | `code=200`；`data: {hasMore:false,last:"",albumContents:[{albumName,albumPath,albumCount,albumType:1,albumId:"1_3",routeSN,fileType:1,...}]}` |
| 相册明细 | 加密 POST `/portal/h5/album/v1/albumDirDetail`，`{transparent:"",expectMinSize:200,albumId,mediaTypeDesc:"all",businessType:"sync",deviceId:"syncAll"}` | `code=200`；`data: {items,hasMore:false,totalCount,lastCreateTime,lastSysVersion,lastCreateTimeNull,transparent}`；条目结构与时间线相同 |

时间线条目实测字段（12 项一致）：
`globalUniqId, userId, oosId, sysDeviceIds, fileMediaType, fileName, datetaken, remainDeleteDays, orientation, height, width, duration, uploadTime, transparent, fileSize, fileMD5, fileModifyTime, filePath, createTime, updateTime, sysVersion, containerAlias, fileExtension, albumId, existAlbumIds`。

要点：
- `width/height` 为整数；`fileMediaType=1` 为图片（12 项全部为 1）；`transparent` 为 JSON 字符串 `{"isOlive":0}`。
- `oosId` 为长字符串（约 100 字符），`globalUniqId` 为 32 字符；`fileMD5=null`、`containerAlias=null`、`fileExtension=null`。
- 条目中**没有 `routeSN` 字段**；单文件下载的 `bucket` 应使用 `getRoute.route.bucket`（列表 API 返回的相册条目 `albumDirList` 才带 `routeSN`）。
- `datetaken/createTime/updateTime/datetaken` 等为 13 位毫秒时间戳；`uploadTime/fileModifyTime` 为 0。
- 测试账号：12 张图片（jpg/png，大小 17,531–3,845,021 字节），1 个相册，0 个回收站；无视频、无实况。

## 4. 单文件原件下载

`GET https://ck-rest-cn.oppo.com/albumpc/v4/download_file?businessType=sync&deviceId=syncAll&sign=<TEMPTOKEN>&fileId=<oosId>&fileName=<encoded>&bucket=<bucket>&globalUniqId=<globalUniqId>&ts=<ms>`（带登录 Cookie）。

- 首跳：`302`，`Location: https://pcio75a.ocloud.heytapmobi.com/media/v2/download_file?sign=<86 字符>&fileId=<...>&fileName=<...>&bucket=<...>&ts=<ms>`。
- 最终响应（不带 Cookie 可访问）：`200`，`Content-Type: application/octet-stream;charset=UTF-8`，`Content-Length` 等于列表 `fileSize`；`Accept-Ranges: bytes`；`Content-Disposition` 的文件名出现乱码（`%EF%BF%BD...`），不能依赖它命名。
- 完整下载最小文件：17,531 字节，开头为 JPEG SOI（`FF D8 FF E0`），大小与 `fileSize` 一致。
- 大文件（3,845,021 字节，2935×4151）：最终地址带 `Range: bytes=0-1023`、`bytes=1000000-1000999` 均返回 `200` 与完整 `Content-Length=3845021`、`Content-Range: bytes 0-3845020/3845021`，**未按 Range 返回 206**。
- 结论：服务端当前不执行 Range。aria2 多连接分片与跨会话断点续传不可依赖；v1 固定单连接，失败/退出后从头重下。最终 URL 自带签名，无需 Cookie/自定义头即可交给 aria2。

## 5. 其他观察

- **登录态刷新接口（抓包实测）**：`POST https://ck-rest-cn.oppo.com/ucweb/token/v1/refresh`，明文 JSON（`Content-Type: application/json;charset=UTF-8`），请求体 `{timestamp, nonce, ctoken, TOKENKEY}`，成功响应 `{"code":200,"errmsg":"SUCCESS","data":{}}`。登录后页面在约 20 秒及约 70 秒时调用过它；应用据此实现自动续期：进入主界面后刷新一次、运行期间每 3 分钟刷新一次；任一接口 401/403 时先调用刷新并重试一次，刷新失败才提示重新登录。（响应 `Set-Cookie` 是否下发未在抓包中观察到，客户端已在刷新响应携带 `Set-Cookie` 时更新内存 Cookie。）
- `sign`/`getRoute` 返回的临时签名与路由会被前端写入 sessionStorage；TTL 尚未精确验证（代码有 15 分钟量级的线索），应用按“失效则刷新并重试”处理。
- 对 `ck-rest-cn.oppo.com` 的新连接偶发 TCP 超时（WinError 10060），重试 1–3 次即可成功；aria2/HTTP 客户端需配置递增间隔重试。
- `/ucweb/basic/v1/config` 用新 V2 信封按 `{uniqueId,timestamp}` 调用返回 HTTP 400；该接口与下载核心无关，本次未继续追查。前端另有 `ucweb/token/v1/status`、`ucweb/token/v1/refresh` 保活请求，未纳入客户端必需接口。

## 6. 尚未验证

- 视频（`fileMediaType=3`）、实况照片（`isOlive=1`）的下载表现；`playVideo` 本次为 `false`。
- HEIC/RAW/HDR 等格式、批量 ZIP 的响应头与 ZIP 内部结构（不用于本项目）。
- 精确的 `sign` TTL、Cookie 过期时间、HTTP 429/风控行为；`pause/unpause` 在无 Range 服务器上的断线行为。
- 跨设备 `backupDatas` 来源的列表与下载（测试账号为空）。
