# DeepSeek CUA 来源

本目录为 [DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness) 的精选源码，保留其 [MIT 许可证](LICENSE)。

- 基线：[`5cbf6b8d614020bb10f4c1343b0f26c61a40767f`](https://github.com/deepseek-ai/deepseek-harness/tree/5cbf6b8d614020bb10f4c1343b0f26c61a40767f/packages/computer-use/cua-windows/native) 的 `packages/computer-use/cua-windows/native/`。保留 `protocol.schema.json`、`protocol` 的请求和辅助功能代码，以及 `entry` 的桌面执行器和 Windows 实现。未引入旧宿主、命名管道、测试项目、构建配置、兼容补丁等不需要的部分。
- `entry/WindowCapture.cs` 采用上游迁移到 .NET Framework 之前的 [.NET 10 版 WinRT 投影](https://github.com/deepseek-ai/deepseek-harness/blob/a2aab10a3623aa90d702b6d506b40e829ad2d223/packages/experimental/cua-windows/native/entry/WindowCapture.cs)，使用 `WindowState.Geometry` 的可见窗口尺寸创建帧池，并以它校验内容帧和回读位图。Windows 10 上 `GraphicsCaptureItem.Size` 可能包含透明缩放边框，不能用来确定帧池大小（[复现数据](https://github.com/deepseek-ai/deepseek-harness/discussions/15631)）。编码时等比缩小至最长边 1600，返回编码后像素尺寸。窗口几何和原生输入仍使用原始像素。
- `../server/app.manifest` 由上游清单改名并调整前台管理员运行要求。`../server` 和 `../../transport` 替代上游进程及管道宿主，复用 `DesktopExecutor`、`ClientState`、`NativeRequest.Parse`、`ReleaseConnection`。项目编译时直接链接源文件，不用额外拉取仓库。
- 0.2.0 增补：`ApplicationCatalog.cs` 复用目录与窗口的身份匹配规则，`ApplicationResolver.cs` / `DesktopWindows.cs` 补充路径来源；`WindowTraits.cs` / `Windows.cs` / `Win32.cs` / `Applications.cs` 处理所属关系和可见性，`Input.cs` 区分前台键盘和命中所属弹窗的鼠标。`CaptureLayout.cs` / `DialogCapture.cs` 负责独立弹窗绘制和可见边框裁剪。`ClipboardPaste.cs` 改为本机备份、条件恢复；`DesktopExecutor.cs` 提供能力标记和粘贴结果，独立宿主不再生成未使用的 DSH 审批卡片数据。
- 更新时同时比对原生请求 schema、`transport/Rpc.cs` 的公开方法和资源字段、`WindowsSession.cs` 的连接生命周期以及 Pi 端工具参数。发布前在 Windows 真机复核截图和输入。

随附的服务端依赖包括 .NET / ASP.NET Core、Windows Desktop、Windows SDK 投影、WindowsAPICodePack、Humanizer、JsonSchema.Net、JsonPointer.Net 和 Json.More.Net。json-everything 的 NuGet 二进制包附带 OSMF 维护费协议，涉及营收用途时请核对相应条款。发布包中包含许可说明。
