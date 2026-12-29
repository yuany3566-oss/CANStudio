# CANStudio

Windows CAN 总线调试工具，支持 Ginkgo、虚拟总线、报文记录与命令行自动化。

[![Windows](https://img.shields.io/badge/Windows-x64-0078D4)](https://github.com/yuany3566-oss/CANStudio/releases/latest) ![C#](https://img.shields.io/badge/C%23-NET_8-3949ab) [![Release](https://img.shields.io/github/v/release/yuany3566-oss/CANStudio)](https://github.com/yuany3566-oss/CANStudio/releases/latest)

**[下载 Windows 版](https://github.com/yuany3566-oss/CANStudio/releases/latest/download/CANStudio-win-x64.zip)** · [版本记录](https://github.com/yuany3566-oss/CANStudio/releases) · [反馈问题](https://github.com/yuany3566-oss/CANStudio/issues) · [参与开发](CONTRIBUTING.md)

## 高级筛选

在“高级筛选”中勾选报文缓存或已加载 DBC 中的帧 ID，点击“应用筛选”。勾选条件之间为“或”，区分标准帧、扩展帧、数据帧和远程帧。点击“+”可补充手动条件，启用空 ID 会匹配该格式和类型的所有帧。清除筛选可恢复显示。

## 桌面自动更新

主窗口启动时在后台检查 yuany3566-oss/CANStudio 的最新正式 Release。有新版本时右上角显示“更新至 v…”。点击按钮可手动检查，右键可关闭启动检查。未发布、离线或检查失败不影响采集。更新检查只查询版本，不上传报文、DBC、配置或设备信息。

优先通过 GitHub Releases 的 /releases/latest 链接识别正式标签，从同一个标签读取 SHA256SUMS.txt 和安装包长度。发布页访问失败时才回退到 REST API，不需要令牌或独立服务器。校验清单格式错误时停止更新。确认没有新版后，6 小时内启动会跳过重复检查，手动检查不受影响。

1. 先导出需要保留的报文，停止发送并断开设备。点击更新按钮确认下载。下载结束时如果设备已经重新连接，安装会取消。
2. 程序校验同一版本的 SHA-256 摘要、文件长度和程序集版本，然后保存设置、退出、替换 win-x86 目录并重新启动。哈希用于检查文件完整性，不代替发布者签名。更新源的发布权限应严格管理。
3. 原目录保留为同级的 `.canstudio-<随机编号>.previous`。如果新进程在确认启动之前退出，安装组件会尝试恢复旧目录。若启动超过 30 秒仍未确认，不强制结束进程，请检查同级 .log 文件。手动恢复前请退出所有相关进程，先将当前 win-x86 改名保留，再将备份改名为 win-x86。

更新范围仅为桌面端及 driver-host。请将自定义文件放在 win-x86 之外。设置位于 %LOCALAPPDATA%\CanStudio，外部 DBC、发送列表和命令行工具不随桌面包替换。仅当维护者发布配套的桌面升级包时才可自动安装。[发布步骤](CONTRIBUTING.md#桌面升级包)。

## Agent API 快速上手

**通过本机 HTTP API，Codex、Claude Code 等可执行本地命令的 Agent 可以直接控制 CANStudio**，支持CAN 报文采集、单帧发送、实时订阅和 CSV 导出。桌面端负责设备通信，Agent 用 HTTP 请求执行操作并读取 JSON 结果。普通脚本也可使用同一接口。

1. 下载并完整解压 Windows 发布包，运行 `start-canstudio.cmd`，保持桌面端开启。首次配置见[安装](#安装)。
2. 让 Agent 在解压目录中打开 PowerShell 7。仅查询服务状态无需先操作硬件。
3. 复制下面的提示词给本机 Agent，或直接运行后面的命令。

> 按本仓库 README 的 Agent API 鉴权示例操作，只访问本机回环地址，不输出令牌。请读取 CANStudio 状态，报告驱动、通道、波特率和收发计数。读取最近 30 帧，按 ID 统计出现次数。不要连接设备、发送或清空记录。

### 连接与鉴权

启动后读取`%LOCALAPPDATA%\CanStudio\endpoint.json`。使用文件中的 `baseUrl`，把 `token` 放入 `X-CanStudio-Token` 请求头。重启后重新读取，避免沿用旧端口或令牌。

```powershell
$file = Join-Path $env:LOCALAPPDATA 'CanStudio\endpoint.json'
$ep = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
$base = $ep.baseUrl
if ($base -notmatch '^http://127\.0\.0\.1:[0-9]+$') { throw '请检查本机服务地址' }
$api = @{
    Headers = @{ 'X-CanStudio-Token' = $ep.token }
    NoProxy = $true
    TimeoutSec = 50
    ErrorAction = 'Stop'
}
$status = Invoke-RestMethod @api -Uri "$base/api/status"
$status | ConvertTo-Json -Depth 8
```

先看 `connected`、`running`、`driver`、`channel` 和 `bitrate`，再核对 `sent`、`received` 计数。能读到状态说明本地 API 可用，硬件连接还需单独确认。

找不到文件时先检查桌面端是否已启动、当前 Windows 用户和目录是否正确。遇到 401 或连接失败时重新运行上面的鉴权代码。请勿将 `endpoint.json`、令牌或完整请求头贴进聊天、日志或 Issue。

## 安装

下载 `CANStudio-win-x64.zip`，GitHub 自动生成的 Source code 压缩包仅供源码开发。解压后双击 `start-canstudio.cmd`。桌面端和驱动进程使用 x86，命令行使用 x64，保留 `publish` 下的目录结构。

可用 PowerShell 执行 `Get-FileHash .\CANStudio-win-x64.zip -Algorithm SHA256`，与同一版本的 `SHA256SUMS.txt` 核对。

## 第一次使用

1. 先选择 **仿真设备（Simulation）**，连接虚拟通道并启动接收。无需接入硬件。
2. 在报文列表中观察 ID 和数据变化。使用高级发送列表可保存一组帧并通过 TXT 交换，采集结果可导出为 CSV。
3. 使用真实适配器时，先安装 Ginkgo USB 驱动。将厂商提供的 x86 `Ginkgo_Driver.dll` 和 `libusb0.dll` 放入 `publish/win-x86/driver-host/drivers/`，再核对通道和总线波特率。发布包不附带这两个文件。

## Agent API 实战：在仿真总线上发一帧

先在桌面端选择 **仿真设备**，连接后启动接收。以下示例沿用上面的 `$api`，仅在仿真会话运行时发送一次标准数据帧。ID 为 `0x123`，负载为 `01 02 03`。执行期间请勿切换驱动。

```powershell
$before = Invoke-RestMethod @api -Uri "$base/api/status"
if (!$before.connected -or !$before.running -or $before.driver -ne '仿真设备') {
    throw '请先连接仿真设备并启动接收'
}
$body = @{
    id = 0x123
    data = [Convert]::ToBase64String([byte[]](1, 2, 3))
    extended = $false
    remote = $false
} | ConvertTo-Json
Invoke-RestMethod @api -Method Post -Uri "$base/api/send" -ContentType 'application/json' -Body $body
$after = Invoke-RestMethod @api -Uri "$base/api/status"
$after.sent - $before.sent
Invoke-RestMethod @api -Uri "$base/api/frames?count=30"
```

只有这一次发送时，预期返回 `sent: true`，计数增加 1。再查 TX 记录中的 ID 和数据。真实总线还需用对端应答或接收端日志确认。JSON 的 `id` 是整数，`data` 是 Base64 字符串，本例分别为 `291` 和 `AQID`。

| 操作 | HTTP 请求 | 参数与结果 |
| --- | --- | --- |
| 发现设备 | `GET /api/devices?driver=Simulation` | 真机驱动填 `Ginkgo` |
| 连接 | `POST /api/connect` | `{"driver":"Simulation","deviceIndex":0,"channel":0,"bitrate":500000}` |
| 控制会话 | `POST /api/start`、`POST /api/stop`、`POST /api/disconnect` | 分别启动、停止和断开 |
| 读取 | `GET /api/frames?count=30`、`GET /api/frames/stream` | 最近记录或 SSE 持续事件流 |
| 导出 | `POST /api/export` | `{"path":"C:/Temp/capture.csv","count":5000}`，用新路径防止覆盖 |
| 查看接口 | `GET /openapi.json` | [服务端路由](src/CanStudio.App/Services/AiApiServer.cs) |

## 随包命令行示例

启动桌面端后，在解压目录打开 PowerShell 7。

```powershell
./canstudio-cli.cmd status
./canstudio-cli.cmd frames --count 20
./canstudio-cli.cmd export --path "$PWD\capture.csv"
```

`status` 查看当前驱动与连接状态。命令行与图形界面共享会话，若报连接失败，请先启动桌面端。TX 记录只能说明本机提交了发送请求。

## 从源码构建

安装 .NET 8 SDK 和 PowerShell 7。`src/CanStudio.App` 包含 WPF 界面和本地 API，`CanStudio.DriverHost` 隔离厂商驱动，`CanStudio.Cli` 负责命令行。

```powershell
./build.ps1
dotnet run --project tests/CanStudio.CoreTests -c Release
```

核心测试验证高级列表的 TXT 导入导出。`tests/CanStudio.GinkgoContender` 是硬件占用测试工具，请在独立测试环境使用。

## 相关工具

- [BLEStudio](https://github.com/yuany3566-oss/BLEStudio) — Windows 低功耗蓝牙调试工具，支持 GATT 浏览、通知订阅、数据收发与周期任务
- [JlinkWatch](https://github.com/yuany3566-oss/JlinkWatch) — 通过 J-Link 观察嵌入式变量、波形、内存与外设寄存器，支持 Keil 联动

## 依赖与许可

桌面端依赖 [.NET 8](https://github.com/dotnet/runtime) 和 [WPF](https://github.com/dotnet/wpf)。第三方组件沿用各自的许可。项目当前未另行指定开源许可证。
