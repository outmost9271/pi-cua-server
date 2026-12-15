# pi-cua-server

[pi-cua](https://github.com/outmost9271/pi-cua) 的 Windows 桌面执行端。通过 WSS 提供结构化的窗口观察与输入操作。桌面核心基于 [DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness) 的 Windows CUA，独立运行，不需要额外的模型、MCP 服务器或远程脚本解释器。

**仅用于已获授权的电脑。** 程序在交互式桌面中以管理员身份运行。通过密钥认证即拥有全部桌面操作权限，可能操作管理员窗口。仅在可信私网或 VPN 使用，并通过防火墙限制客户端来源。不要将监听端口暴露到公网。

## 从源码构建

需要 .NET SDK 10 或 11。可在 Windows 或 Linux 上为 Windows x64 交叉发布。程序要求 Windows 10 内部版本 19041 或更高版本，桌面应处于登录且解锁状态。

```sh
dotnet publish windows/server -c Release -o dist/win-x64
```

生成 `dist/win-x64/cua-server.exe`，已包含运行时。优先使用标准版。某些未更新的 Windows 10 系统在 .NET 启动时会报告 CET 支持不完整，建议先安装系统累积更新。确有兼容需求时，可单独为此程序构建不主动启用硬件影子栈的版本，不修改全局系统设置：

```sh
dotnet publish windows/server -c Release -p:CetCompat=false --artifacts-path dist/compat-build -o dist/win10-x64
```

在 Linux 上使用 `bash scripts/package.sh` 可生成两种 ZIP 和 `dist/SHA256SUMS`，需要 `dotnet`、`jq`、`zip` 和 `sha256sum`。打包仅使用构建输出、许可、文档和示例，不包含本机配置、密钥或证书。

## 运行

1. 将程序放入其他普通用户不能修改的专用目录。复制 [server.example.json](config/server.example.json) 为该目录中的 `config.json`。限制该配置文件的访问权限。
2. 将 `listen` 设为明确的本机私网 IP。示例的 `127.0.0.1` 只能本机访问。服务端不接受通配地址。
3. 在可信环境中用 `openssl rand -hex 32` 等方式生成随机密钥，替换 `CHANGE_ME`，在客户端填入同一密钥。每台设备单独生成，切勿将真实密钥提交到仓库。

```json
{
  "listen": "127.0.0.1",
  "port": 9210,
  "psk": "CHANGE_ME",
  "certificate": null
}
```

在目标用户的交互式桌面上打开管理员 PowerShell，切换到上述目录，运行：

```powershell
.\cua-server.exe
```

配置与证书均相对**当前工作目录**解析。`certificate` 省略或为 `null` 时，读取 `server.pfx`，仅在文件不存在时自动生成自签名证书。若显式指定路径，文件必须是包含私钥的有效 PFX；有密码时设置进程环境变量 `CUA_PFX_PASSWORD`。程序不覆盖损坏或过期的证书。

在 Linux 上安装客户端：

```sh
pi install git:github.com/outmost9271/pi-cua
```

按[客户端说明](https://github.com/outmost9271/pi-cua#readme)填写端点并核对控制台显示的 SHA-256 指纹。每次只接纳一个控制会话，按 `Ctrl+C` 停止。更换程序请保留原 `config.json` 和 `server.pfx`。如怀疑密钥泄露，停止服务并更换两端密钥。

## 运行限制

- 普通窗口优先用 Windows Graphics Capture；部分对话框、菜单和工具窗口使用 `PrintWindow`。窗口不支持绘制、受保护或已最小化时可能无法返回图像。不会改为截取整个桌面。
- 窗口 ID、控件快照和应用句柄仅在当前连接及目标仍有效时可用。断线、超时后不要重放输入；先重新观察。
- 剪贴板粘贴会临时替换原数据，遇到不能安全备份的格式则拒绝。检测到其他写入时保留新内容。强制结束进程可能阻断输入释放或剪贴板恢复。
- 工具返回 `dispatched` 只代表已派发，不能替代对执行结果的验证。

## 测试和维护

```sh
dotnet run --project tests/fixture -c Release -- --policies
```

上述测试链接原生策略和剪贴板代码，用模拟边界验证应用身份、窗口类型、裁边和剪贴板恢复，不操作真实桌面。`tests/fixture` 也为[插件集成测试](https://github.com/outmost9271/pi-cua#readme)提供仅监听回环的模拟服务端。

- [通信约定](docs/protocol.md) · [Windows 验收清单](docs/windows-checklist.md)
- [上游版本和本地修改](windows/native/UPSTREAM.md) · [DeepSeek 许可证](windows/native/LICENSE) · [本项目许可证](LICENSE)

分发编译产物时请保留相应许可。json-everything 的 NuGet 二进制包附带 OSMF 维护费协议，涉及营收用途时请核对依赖的适用条款。
