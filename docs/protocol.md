# pi-cua 通信约定 v1

Pi 作为客户端连接 `wss://<ip>:<port>/cua`，不经过 HTTP 代理，不跟随重定向。每条 WebSocket 文本消息是一条 UTF-8 JSON-RPC 2.0 消息。请求 `id` 为 1–128 字符的字符串，`params` 必须是对象；不支持批处理、流水线或客户端通知。仅服务端初始 `challenge` 不带 `id`。请求最大 1 MiB，响应最大 32 MiB；不接受浏览器 Origin 和二进制消息。

## 认证与连接

1. TLS 1.2 或 1.3。客户端使用本次 TLS 连接的叶证书 DER 的 SHA-256 摘要和本地固定指纹建立信任，并检查有效期。这取代系统 CA / 域名验证，不可跳过指纹检查。没有指纹时仅探测证书，用户确认并保存后新建连接再次验证。
2. 升级成功后服务端发送 `{"jsonrpc":"2.0","method":"challenge","params":{"version":1,"nonce":"…"}}`。`nonce` 为每次连接独立生成的 32 个随机字节的标准 Base64 文本。
3. 客户端在 10 秒内发送 `{"jsonrpc":"2.0","id":"auth","method":"authenticate","params":{"proof":"…"}}`。`proof = Base64(HMAC-SHA256(UTF8(psk), ASCII("pi-cua-v1\n" + pin + "\n" + nonce)))`。两个分隔符是 LF，`pin` 是小写 `sha256:` 加小写十六进制指纹。原始密钥不经网络发送。
4. 成功响应为 `{"jsonrpc":"2.0","id":"auth","result":{"version":1}}`，此时才分配桌面会话。错误密钥返回 `AUTH_FAILED`，已有控制连接返回 `BUSY`，随后关闭。认证只区分成功或失败，无分角色授权。
5. 认证后每个请求等待响应再发下一个，控制帧 Ping/Pong 不受此限。每 15 秒心跳，连续一个周期收不到回应断开。客户端取消或超时直接断开连接，服务端感知断线后取消正在运行的操作、等待其退出，再释放持有输入、应用句柄和观察状态。不可中断的系统调用可能推迟这一过程。客户端不会重放任何请求。会话断开时已经投递的操作不能撤销。

## 请求与响应

```json
{"jsonrpc":"2.0","id":"1","method":"listApps","params":{}}
```

```json
{"jsonrpc":"2.0","id":"1","result":[{"id":"example","name":"示例","identity":null,"isRunning":true}]}
```

```json
{"jsonrpc":"2.0","id":"2","error":{"code":-32000,"message":"重新选择应用","data":{"code":"STALE_APP"}}}
```

标准错误 `-32700`、`-32600`、`-32601`、`-32602` 分别表示解析失败、请求格式错误、方法不支持、参数错误。`-32000` 表示原生拒绝，细分错误见 `error.data.code`，`-32001` 认证失败，`-32002` 设备繁忙，`-32003` 响应过大。0.2.0 起，未映射的原生异常不再统一返回 `INTERNAL_ERROR`，而是返回 `NATIVE_OPERATION` 或 `CAPTURE_FAILED`，并在 `error.data` 带 `stage`、`exception` 和 `hresult`，例如 `screenshot.wgc.item` 或 `screenshot.print.paint`。不回传异常原文、堆栈或请求内容。

## 参数适配

`transport/Rpc.cs` 限定 25 个上游公有方法，补齐 `findApps.maxAppMatches`、`getState.maxElements/maxDepth`、`paste` 资源上限、`drag.durationMs/steps` 等。之后使用 `windows/native/protocol.schema.json` 和 `NativeRequest.Parse` 进行实际校验。客户端不能调用原生宿主内部的权限管理、活动或清理方法。

`device`、`relative`、`frameId`、`observe`、`delayMs` 等仅是 Pi 工具参数。客户端按 `appHandle` 和 `windowId` 保存最近观察的原生窗口尺寸，以及实际 PNG 的像素尺寸。坐标操作必须匹配最新 `frameId`；按轴将千分比或截图像素换算为窗口原生坐标。后端再次核对窗口身份、尺寸及系统缩放。辅助功能操作传 `snapshotId` 和 `elementId`，截图不会替换辅助功能快照。

截图 `result` 包含 `windowId`、`bounds`、`pixelWidth`、`pixelHeight`、`coordinateSpace`、`captureMethod`（`wgc` 或 `printWindow`）、`mimeType` 和 `data`（PNG 的 Base64）。两种后端的坐标原点均为目标窗口的 DWM 可见边界，最长边 1600。Pi 工具将图片作为独立 `image` 内容返回，不在文本或 details 里重复存储。`both` 模式下一个通道失败时保留另一通道可用的结果，并标注 `treeError` 或 `screenshotError`。权限、锁屏、窗口失效及传输错误不作为成功观察。操作后的自动截图在客户端同一排队任务内完成，仍为独立 RPC；若仅截图失败，保留 `action` 及错误，不重复输入。

`getCapabilities` 额外返回 `serverVersion` 和 `features`。`listWindows`、`getState.windows` 补充窗口类名、所属窗口 ID 和工具窗口/浮层属性。`launchIfMissing`、`newInstance` 是 Pi 端策略，不改变原生 `launchApp` 请求。`paste` 返回 `clipboardRestored`，不返回剪贴板数据。
