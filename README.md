# GeminiLiveSubtitles

极简、轻量的 Windows 11 实时多语种悬浮字幕翻译器，基于 **Gemini Live (`gemini-4-live-translate`)** 与 Windows 原生 **WASAPI Loopback** 音频捕获构建，单文件可执行程序不到 **1 MB**。

## 核心特性

- **双模式自由切换（极速同传 / 精准混说）**：
  - **同传模式（默认，单管道）**：`gemini-4-live-translate` 每 1 秒逐词滚动同声传译，支持带背景音乐（BGM）或不停顿的视频流畅出字幕；
  - **混说模式（双管道）**：`gemini-transcribe-live-1` + `gemini-2.5-flash-lite` 带上下文队列翻译，适合无吵闹 BGM、说话有停顿的中/英/日/韩句内混说访谈或教程。
- **极简悬停交互 UI**：平时自动隐藏工具栏与边框，屏幕上仅保留干净的字幕文字；鼠标移入时淡入单色控制栏，支持随时调整目标语言、音源、双语/单语、字号与底色透明度。
- **整行排版自动翻页**：按窗口尺寸和行高动态排版，满行时整行向上翻页，不会出现文字上半截被裁切的现象。
- **内置本地代理与自定义端点支持**：支持在设置中直接填写 HTTP 代理地址（如 `http://127.0.0.1:10808`，无需开启全局 TUN）或自定义 Gemini 反向代理端点地址（需同时支持 WebSocket 转发）。
- **原生屏幕共享防捕获**：支持 Windows 10/11 原生 `SetWindowDisplayAffinity (WDA_EXCLUDEFROMCAPTURE)`，在常规会议屏幕共享或录屏时可选择隐藏字幕窗（本机正常可见）。
- **静音门控与断线自动重连**：持续静音自动停止发送空音频帧节省配额，网络抖动或会话超时自动带 `sessionResumption` 无感重连。

## 快速开始（直接下载 Release）

1. 确保系统为 **Windows 10 (2004+) / Windows 11**，且已安装 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)。
2. 从 [Releases](../../releases) 下载 `GeminiLiveSubtitles-v1.0.0-win-x64.zip` 并解压（或直接下载单文件 `GeminiLiveSubtitles-win-x64.exe`）。
3. 双击运行 `GeminiLiveSubtitles.exe`：
   - 鼠标移到悬浮字幕区域，点击右上角 **设置**；
   - 填入你的 **Gemini API Key**（以及本地代理地址，直连可留空），点击 **保存** 即可开始实时翻译。
   - 也可以将 `config.example.json` 复制为同目录下的 `config.json` 手动配置。

## 界面说明

鼠标移入字幕区域即可唤出顶部控制栏：

| 按钮 | 说明 |
| --- | --- |
| `暂停` / `开始` | 启停实时音频捕获与翻译连接 |
| `简体中文 ▾` | 切换输出目标语言（简体中文 / 繁體中文 / English / 日本語 / 한국어） |
| `混说` / `同传` | 切换「双管道混说精准模式」与「单管道极速同传模式」 |
| `系统` / `麦克风` / `系统+麦` | 切换捕获仅系统播放音频、仅麦克风说话或两者混音（可在设置中指定麦克风设备并测试音量） |
| `双语` / `单语` | 显示原文 + 译文，或仅显示译文 |
| `隐身` / `可见` | 开关屏幕共享 / 录屏防捕获（`WDA_EXCLUDEFROMCAPTURE`） |
| `设置` | 配置 API Key、代理地址、模型名、字号、译文/原文字体颜色与字幕底色透明度 |

## 从源码编译

需要安装 **.NET 8 SDK**：

```powershell
dotnet publish GeminiLiveSubtitles.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

## License

MIT
