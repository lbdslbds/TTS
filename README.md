# TTS

[![Windows 便携版构建](https://github.com/lbdslbds/TTS/actions/workflows/portable.yml/badge.svg)](https://github.com/lbdslbds/TTS/actions/workflows/portable.yml)
[![真实模型测试](https://github.com/lbdslbds/TTS/actions/workflows/model-check.yml/badge.svg)](https://github.com/lbdslbds/TTS/actions/workflows/model-check.yml)

在 Windows 上使用 Qwen3-TTS 将文字转换为语音。选择音色和语言，试听生成结果，或导出 24 kHz、16 位单声道 WAV。文字和音频由本机处理。

**[下载最新便携版](https://github.com/lbdslbds/TTS/releases/latest)**

| 设备 | 下载文件 |
| --- | --- |
| Intel 或 AMD 64 位电脑 | [TTS-win-x64-portable.zip](https://github.com/lbdslbds/TTS/releases/latest/download/TTS-win-x64-portable.zip) |
| Windows on Arm 电脑 | [TTS-win-arm64-portable.zip](https://github.com/lbdslbds/TTS/releases/latest/download/TTS-win-arm64-portable.zip) |

## 第一次使用

1. 解压整个 ZIP，保留目录结构，双击 `TTS.exe`。程序采用 WinUI 3 和 .NET 11 Native AOT，无需安装 Python 或单独安装 .NET。
2. 进入 **设置 → 语音模型 → 下载模型**。便携包不含权重或分词文件。首次下载约 **4.10 GB**，建议为模型预留 6 GB。Windows ML 还会尝试获取与本机匹配的加速组件。
3. 下载完成后返回编辑器，输入文字或点击 **填入示例**。选择音色、语言，再点击 **生成语音**。长文本会分段处理，合成期间可以取消。
4. 用播放按钮试听，拖动进度条定位。点击 **保存 WAV** 选择文件位置。关闭应用前请保存需要保留的结果。

在同一 Windows 会话里再次启动时，程序会唤回原窗口并显示“应用已在运行”，编辑内容会保留。

## 外观

在 **设置 → 外观** 中选择 **跟随系统**（默认）、**浅色** 或 **深色**。切换后立即生效，编辑中的文字会保留。主题偏好保存在 `%LOCALAPPDATA%\lbdslbds\TTS\theme.txt`，重启应用或更换便携版目录后仍然有效。

## 模型与设备

- 首版使用 [Qwen3-TTS-12Hz-0.6B-CustomVoice](https://huggingface.co/Qwen/Qwen3-TTS-12Hz-0.6B-CustomVoice) 的[社区 ONNX 转换版](https://huggingface.co/elbruno/Qwen3-TTS-12Hz-0.6B-CustomVoice-ONNX/tree/bbf4181ac201ef617b35158113e21ab7f42e9731)。支持 9 种预设音色与 10 种语言。中文可以先试 Vivian、Serena 或 Uncle Fu。
- 下载位置在 `%LOCALAPPDATA%\lbdslbds\TTS\Models`，和便携目录分开。更新应用时可以复用同一版本的模型。在设置中可继续未完成的下载、校验修复或移除文件。
- 下载器使用固定版本和 [SHA-256 清单](TTS.Core/Qwen3/files.txt)，校验通过后再启用。两份相同的权重只下载一次。支持硬链接的文件系统可共用同一份磁盘数据。
- [Windows ML](https://learn.microsoft.com/windows/ai/new-windows-ml/select-execution-providers) 按 **NPU → GPU → CPU** 的顺序分配计算。支持范围由设备、驱动和模型算子决定。不同计算图可分别回退，界面显示选用的优先顺序。它无法表示各设备的实际利用率。
- 推荐使用更新到最新版本的 Windows 11。设备驱动更新后，可在设置中重新检测加速组件。模型已经就绪时，可离线合成。CPU 合成速度取决于机器性能。

## 构建与验证

[Portable Windows](.github/workflows/portable.yml) 由主分支代码推送、拉取请求或手动操作触发。GitHub Actions 在 Windows 上生成 x64 和 ARM64 自包含 ZIP，检查 PE 架构、Native AOT、依赖文件和模型排除规则。可以从 [Actions](https://github.com/lbdslbds/TTS/actions/workflows/portable.yml) 下载未发布的构建。

[Qwen3 speech check](.github/workflows/model-check.yml) 手动触发。它在临时 Windows 运行器中使用 Native AOT 测试程序下载并校验模型，用 CPU 合成一句中文，检查 WAV 时长与非静音波形。测试不会发布权重或音频。

本地开发使用 Windows、.NET 11 SDK 和 PowerShell 7。Native AOT 发布还需 Visual Studio 2026 的 C++ 桌面开发工具以及相应的目标架构工具链。

```powershell
dotnet run --project TTS.Tests -p:Platform=x64
dotnet run --project TTS -p:Platform=x64
./build/Portable.ps1 -Arch x64
```

依赖版本记录在各项目的 `packages.lock.json` 中。使用 `dotnet package list --project TTS/TTS.csproj --outdated --include-transitive` 查询可用更新。

## 更换模型

推理入口为 [ISpeechEngine](TTS.Core/Speech.cs)，下载器使用独立的 `ModelInfo`。当前 [Qwen3 适配代码](TTS.Core/Qwen3) 绑定了该版本的分词、嵌入和 ONNX 张量格式。后续接入 Qwen4-TTS 时，需要按公开模型的实际接口提供适配器、文件清单与合成测试。当前版本仅提供 Qwen3-TTS。

模型和依赖的来源见 [第三方说明](THIRD-PARTY-NOTICES.md)。
