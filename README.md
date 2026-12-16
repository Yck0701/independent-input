# 独立 AI 虚拟键鼠 · Independent AI Input

让 AI 在指定的 Windows 窗口点击、悬停或输入文字，同时你可以继续在另一个窗口工作。程序以本地 MCP 服务运行，向目标窗口或原生编辑框定向发送输入。青蓝色箭头会标出 AI 的操作位置，输入时整支箭头缓缓发光，点击时箭尖会扩散一圈柔光。

## 下载与连接

1. 在要操作的 **Windows x64** 电脑上[下载通用版 ZIP](https://raw.githubusercontent.com/Yck0701/independent-input/main/release/1.0.10/independent-input-windows-x64.zip) 并解压，例如解压到 `C:\AI\independent-input`。
2. 在同一 Windows 桌面会话的 AI 客户端中添加本地 MCP 服务，传输方式选 **stdio**。启动命令填解压目录中 `native\IndependentInputMcp.exe` 的绝对路径，参数留空。服务由客户端启动。
3. 连接后，先发送「用 independent-input 列出记事本窗口，只返回标题，等我指定要操作哪一个」。确认窗口后，可以说「在这个窗口的正文末尾输入『测试完成』，读回文字核对，让我继续在当前窗口打字」。

### Claude Desktop

在设置的开发者选项中编辑 MCP 配置，把下面的条目合并到已有的 `mcpServers` 中。改成实际解压路径，保存并重启客户端。[本地 MCP 配置说明](https://modelcontextprotocol.io/quickstart/user)

```json
{
  "mcpServers": {
    "independent-input": {
      "command": "C:\\AI\\independent-input\\native\\IndependentInputMcp.exe",
      "args": []
    }
  }
}
```

### Codex CLI

在本机 Windows 版 Codex 使用的 PowerShell 中运行，路径按实际位置填写。

```powershell
codex mcp add independent-input -- "C:\AI\independent-input\native\IndependentInputMcp.exe"
```

### VS Code / GitHub Copilot

在命令面板运行 `MCP: Add Server`，选择 **Command (stdio)**，填写 EXE 的绝对路径，服务名用 `independent-input`。其他能启动本地 stdio MCP 的 AI 客户端也可以使用同一个程序。仅提供云端连接的聊天页面需要支持本机进程的客户端或桥接工具。[VS Code 配置说明](https://code.visualstudio.com/docs/agent-customization/mcp-servers)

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
