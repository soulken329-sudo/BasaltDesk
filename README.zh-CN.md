# BasaltDesk

[English](README.md) · 简体中文

在 Windows 上启动和停止 Basalt 本地推理服务，查看模型加载进度、活动请求、日志、显存和系统内存。这个社区桌面控制台使用 WPF / .NET 10，配有中文深色界面，目前针对 **Qwen4-35B-A3B NVFP4**。

![BasaltDesk 中文运行总览，包含服务状态、上下文和硬件监测](docs/images/overview-zh.png)

首次打开默认使用英文。点击右上角 **中文** 即可切换，点 **English** 可切回。切换立即生效，下次打开时会记住当前 Windows 用户的选择。

## 下载与运行

1. 安装 Windows x64 版 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)，选择 **.NET Desktop Runtime**。
2. 从 [Releases](https://github.com/soulken329-sudo/BasaltDesk/releases/latest) 下载 Windows x64 ZIP 并解压。
3. 已有 Basalt 模型目录的用户可把 `BasaltDesk.exe` 放到 `basalt_config.json` 旁。模型目录须符合下方结构。也可通过以下 PowerShell 命令指定目录，再从解压位置启动应用。

```powershell
$env:BASALTDESK_HOME = 'D:\Basalt'
.\BasaltDesk.exe
```

4. 在「运行总览」点击「启动服务」。示例配置提供 OpenAI 兼容接口 `http://127.0.0.1:8094/v1`，模型 ID 为 `qwen4-35b-a3b`。同一时间由一个入口管理服务；前台请求完成后即可用「停止服务」释放资源。

## 首次准备模型

应用使用本机已有的 Basalt 引擎、Python 环境和模型权重。下面以引擎 v0.7.1 为例。

1. 按 Basalt 的 Windows 预编译包要求准备兼容的 NVIDIA GPU、驱动、CUDA 13 运行库和 Python 3.12 或更高版本。[平台要求](https://github.com/jesdga95/basalt/blob/v0.7.1/docs/platforms.md)
2. 从[官方引擎发布页](https://github.com/jesdga95/basalt/releases)下载 Windows x64 ZIP，将其版本目录解压到模型根目录的 `engine` 下。从[模型主页](https://huggingface.co/jesdga/Qwen4-35B-A3B-Basalt)下载 `Qwen4-35B-A3B-NVFP4.basalt`，放入 `models`。
3. 在模型根目录打开 PowerShell，为这个版本创建服务环境，并记录版本号。

```powershell
$tag = 'v0.7.1'
$engine = ".\engine\basalt-$tag-windows-x64"
py -3.12 -m venv "$engine\.venv"
& "$engine\.venv\Scripts\python.exe" -m pip install -r "$engine\requirements.txt"
Set-Content -LiteralPath '.\engine\active-version.txt' -Value $tag -Encoding ascii
```

4. 首次配置时，将 `examples\basalt_config.json` 复制到模型根目录。已有配置可继续使用。示例取自 RTX 5080 16 GB 显存、32 GB 系统内存的实测配置，窗口为 196,608 tokens，系统内存预留为 5 GiB。在这种配置上，v0.7.1 实测完成过 131,178 tokens 输入。可用窗口和加载能力取决于模型版本、硬件和启动时的可用内存。

```text
Basalt/
  basalt_config.json
  models/Qwen4-35B-A3B-NVFP4.basalt
  engine/active-version.txt
  engine/basalt-v0.7.1-windows-x64/
    bin/basalt.exe
    .venv/Scripts/python.exe
```

## 更新与设置

- 在「版本更新」填写本机 HTTP、HTTPS 或 SOCKS5 代理，点击「保存并检查」。检查与下载都通过此代理进行，预填值是 `http://127.0.0.1:7897`。下载限速单位为 MB/s，默认 20，可输入小数，0 表示不限速。
- 新版引擎下载完毕后，先停止服务，再点「安装 v…」。安装器核验官方 SHA-256、准备独立运行环境并核对引擎版本，成功后才切换。旧引擎目录保留，模型文件可以继续使用。
- 在参数页调整上下文、思考预算、内存预留等设置，保存后重启服务生效。请求中显式指定的思考参数由引擎处理。

## 从源码构建

在 Windows x64 上安装 .NET 10 SDK，从仓库根目录执行以下命令。

```powershell
dotnet publish .\desktop\BasaltDesk.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o .\artifacts\publish
```

可执行文件在 `artifacts\publish\BasaltDesk.exe`。`desktop\` 包含完整应用源码和引擎安装助手。要重新生成项目图标，可安装 Pillow 后运行 `python tools\make_icon.py`。

## 许可证

BasaltDesk 的源码及原创图标采用 [MIT 许可证](LICENSE)。Basalt 引擎、模型权重和各自运行依赖由上游单独发布，使用时适用各自的许可。[Basalt 引擎](https://github.com/jesdga95/basalt) · [模型主页](https://huggingface.co/jesdga/Qwen4-35B-A3B-Basalt)
