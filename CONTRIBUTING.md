# 参与 CANStudio

请从 main 创建分支，每次提交集中解决一个问题。在 PR 中说明复现步骤、变更原因和验证结果。

核心测试验证高级列表的 TXT 导入导出。`tests/CanStudio.GinkgoContender` 是硬件占用测试工具，请在独立测试环境使用。

报告问题请附 Windows 版本、软件版本、设备型号和最小复现步骤。请先脱敏，不要附带设备地址、项目路径、令牌、生产报文或固件。

## 发布流程

1. 在干净工作区按 README 构建并运行测试，记录未覆盖的硬件条件。
2. 仅提交源码、图标、脚本、文档和测试。不要提交构建目录、用户配置和厂商文件。
3. 从验证过的提交创建版本标签，压缩可执行目录并附上所需脚本。将 ZIP 与 SHA256SUMS.txt 上传到 GitHub Releases。

## 桌面升级包

1. 将 src/CanStudio.App/CanStudio.App.csproj 的 Version 改为更高的三段数字版本。正式标签为相同版本加小写 v，例如 v1.2.1。不要复用旧标签。
2. 在独立、干净的构建目录运行 build.ps1，确认 publish/win-x86/driver-host 包含有分发授权的 Ginkgo_Driver.dll，核对第三方声明及许可。打包工具收录发布目录内的 DLL、EXE、deps.json 和 runtimeconfig.json，请勿在目录中放置额外程序。
3. 运行以下 PowerShell 命令，将示例版本换为本次版本。脚本拒绝覆盖同版本已有 ZIP。项目使用本地 SDK 时先把 SDK 目录加入当前进程 PATH。

```powershell
.\tools\Pack-DesktopUpdate.ps1
dotnet run --project tests/CanStudio.CoreTests -c Release -- --package .\dist\v1.2.1\CANStudio-desktop-win-x86.zip
```

4. 由维护者在 https://github.com/yuany3566-oss/CANStudio/releases 发布对应标签的正式 Release，将 dist 下该版本的 CANStudio-desktop-win-x86.zip 和 SHA256SUMS.txt 原样作为附件，检查 GitHub API 返回的 digest 和本地值相符。确认设为 Latest。草稿、预发布、仅推送源码或没有正确附件均不会安装。客户端不使用 GitHub 令牌。
5. 在隔离设备上从低版本手动检查一次，验证更新提示、下载、重启、版本、设置保留及驱动加载。将需要保留的旧版备份归档，避免长期占用磁盘空间。
