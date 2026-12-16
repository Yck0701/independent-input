# 独立 AI 虚拟键鼠 · Independent AI Input

让 AI 在指定的 Windows 窗口点击、悬停或输入文字，同时你可以继续在另一个窗口工作。程序以本地 MCP 服务运行，向目标窗口或原生编辑框定向发送输入。青蓝色箭头会标出 AI 的操作位置，输入时整支箭头缓缓发光，点击时箭尖会扩散一圈柔光。

## 从 GitHub 安装

适用于 **Windows x64**，需要一个能启动本地 MCP 服务的 AI 客户端。下载预编译包、解压并连接客户端即可使用。

**[下载安装包（1.0.10，Windows x64）](https://raw.githubusercontent.com/Yck0701/independent-input/05600b52d25882cdcbef8a103c854343ec049a3a/release/1.0.10/independent-input-windows-x64.zip)** · **[新手安装教程](INSTALL.md)**

教程包含 Claude Desktop、Codex CLI 和 VS Code / GitHub Copilot 的配置步骤。连接后，发送「请调用 independent-input 的 demo 工具打开演示窗口」，就能看到 AI 光标移动、点击和打字。

## 输入与核对

- **同时打字**。用 `list_windows` 确定目标窗口，再用 `list_editors` 找到可写的原生编辑框。把返回的 `pid`、`hwnd`、`control` 传给 `type`，用 `read` 核对内容。这样无需点击输入框或切换用户焦点。网页、Electron 和其他自绘输入框的支持取决于应用。
- **按位置点击**。已知客户区像素时用 `move` 和 `click`。截图由客户端的观察工具提供。使用 `frame_pointer` 时需提供目标窗口的原始像素尺寸、屏幕边界和截图有效标记或捕获标识。操作自绘界面时，先确认对应控件出现悬停反馈，再点击并核对结果。
- **目标在前台时**。默认向后台窗口投递输入。用户允许操作当前前台窗口后，可传入 `allowForeground: true`。用 `hide` 可立即收起 AI 光标。

## 从源码构建和测试

在 Windows x64 上从仓库根目录运行。构建使用 .NET Framework 4.x 的 C# 编译器、Windows Forms 和 UI Automation。Python 用于运行验收测试。

```powershell
.\Build-Mcp.ps1 -Package
.\Build.ps1
python Test-Plugin.py
```

MCP 服务位于 `bin\IndependentInputMcp.exe`，分发包位于 `release\1.0.10\independent-input-windows-x64.zip`。若要手动观看演示，可启动 `bin\AiCursorDemo.exe`。独立命令行程序 `bin\IndependentInput.exe` 接受逐行 JSON 命令。

光标外形参考 [Sweezy 的 GTA VI Logo 光标](https://sweezy-cursors.com/cursor/gta-vi-logo/)。
