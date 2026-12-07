# BasaltDesk

English · [简体中文](README.zh-CN.md)

BasaltDesk is a Windows desktop console for running Qwen4-35B-A3B NVFP4 with the Basalt inference engine. Start a local API, watch model loading and generation, and monitor GPU memory, system RAM, temperature, and power in one window.

![BasaltDesk Overview showing the Qwen4 model, service controls, context window, GPU metrics, and system memory](docs/images/overview-en.png)

The interface opens in **English** by default. Select **中文** in the top-right corner to switch to Simplified Chinese, or **English** to switch back. Your choice takes effect immediately and is remembered for your Windows account.

## Run on Windows

1. Install the [.NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0).
2. Download and extract the Windows x64 ZIP from the [latest release](https://github.com/soulken329-sudo/BasaltDesk/releases/latest).
3. If your Basalt installation follows the layout below, place `BasaltDesk.exe` next to `basalt_config.json` and open it. To keep the console in another folder, start it from PowerShell with the model directory set explicitly.

```powershell
$env:BASALTDESK_HOME = 'D:\Basalt'
.\BasaltDesk.exe
```

4. On **Overview**, select **Start service**. The example configuration serves an OpenAI-compatible API at `http://127.0.0.1:8094/v1` with model ID `qwen4-35b-a3b`. Use **Copy API URL** to connect a client such as OpenCode. Once requests finish, select **Stop service** to release the model's resources. A service started elsewhere appears in monitoring mode.

## Prepare a first installation

BasaltDesk uses a local engine, its Python environment, and model weights. The example below uses Basalt v0.7.1.

1. Check the engine's Windows requirements, including a compatible NVIDIA GPU and driver, CUDA 13 runtime libraries, and Python 3.12 or later. [Basalt platform guide](https://github.com/jesdga95/basalt/blob/v0.7.1/docs/platforms.md)
2. Download the Windows x64 engine archive and extract its version directory under `engine\`. Download `Qwen4-35B-A3B-NVFP4.basalt` into `models\`. [Engine releases](https://github.com/jesdga95/basalt/releases) · [Model weights](https://huggingface.co/jesdga/Qwen4-35B-A3B-Basalt)
3. From the model directory, create the version's Python environment and select the engine.

```powershell
$tag = 'v0.7.1'
$engine = ".\engine\basalt-$tag-windows-x64"
py -3.12 -m venv "$engine\.venv"
& "$engine\.venv\Scripts\python.exe" -m pip install -r "$engine\requirements.txt"
Set-Content -LiteralPath '.\engine\active-version.txt' -Value $tag -Encoding ascii
```

4. For a new installation, copy [the example configuration](examples/basalt_config.json) into the model directory. It was tested with an RTX 5080 (16 GB VRAM) and 32 GB system RAM. The example sets a 196,608-token context and reserves 5 GiB of system RAM. Basalt v0.7.1 completed a 131,178-token input on this setup. Available memory at startup and the model version affect the usable context.

```text
Basalt/
  basalt_config.json
  models/Qwen4-35B-A3B-NVFP4.basalt
  engine/active-version.txt
  engine/basalt-v0.7.1-windows-x64/
    bin/basalt.exe
    .venv/Scripts/python.exe
```

## Settings and updates

- **Settings** controls the context window, thinking budget, memory reserves, and idle unload delay. Save the settings and restart the service to apply them. Clients can supply thinking parameters per request.
- **Updates** checks for engine and model updates at startup and every 24 hours while the app remains open. Set your HTTP, HTTPS, or SOCKS5 proxy and select **Save and check**. The initial proxy is `http://127.0.0.1:7897`. Downloads default to 20 MB/s. Enter a decimal value to change the limit or 0 for unlimited.
- After an engine download completes, stop the service and select **Install**. BasaltDesk verifies the archive against the publisher's SHA-256, prepares the Python environment, and checks the installed engine version before switching. The previous engine directory stays available. Model packages download separately.

## Build from source

Install the .NET 10 SDK on Windows x64 and run this command from the repository root.

```powershell
dotnet publish .\desktop\BasaltDesk.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o .\artifacts\publish
```

The executable is written to `artifacts\publish\BasaltDesk.exe`. Application source, translations, and the engine installer are under [desktop](desktop/). To regenerate the icon, install Pillow and run `python tools\make_icon.py`.

## License

BasaltDesk and its original icon use the [MIT license](LICENSE). The Basalt engine, model weights, and their runtime dependencies are distributed separately under their respective licenses. [Basalt](https://github.com/jesdga95/basalt) · [Model card](https://huggingface.co/jesdga/Qwen4-35B-A3B-Basalt)
