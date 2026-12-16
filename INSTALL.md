# 从 GitHub 安装独立 AI 虚拟键鼠

在你要操作的 **Windows x64** 电脑上完成下面三步。下载包已经编译好，无需安装 Git、Python 或开发环境。AI 客户端需要支持在同一 Windows 桌面会话中启动本地 MCP 服务（stdio）。

## 第一步：下载安装包

1. 点击 **[下载 Windows x64 安装包（1.0.10）](https://raw.githubusercontent.com/Yck0701/independent-input/05600b52d25882cdcbef8a103c854343ec049a3a/release/1.0.10/independent-input-windows-x64.zip)**。文件名是 `independent-input-windows-x64.zip`。仓库绿色 **Code → Download ZIP** 下载的是源码。
2. 右键下载的文件，选择 **全部解压**。选一个会长期保留的位置，例如个人文件夹里的 `AI工具\independent-input`。
3. 进入解压目录下的 `native` 文件夹，找到 `IndependentInputMcp.exe`。按住 Shift 右键单击它，选择 **复制文件地址** 或 **复制为路径**。下一步由 AI 客户端用这个路径启动服务。

<details>
<summary>也可以用 PowerShell 下载、校验并解压</summary>

在普通 Windows PowerShell 中粘贴下面整段。它会将 1.0.10 安装到当前用户的本地应用目录，并在最后输出 EXE 的完整路径。

```powershell
$ErrorActionPreference = 'Stop'
$url = 'https://raw.githubusercontent.com/Yck0701/independent-input/05600b52d25882cdcbef8a103c854343ec049a3a/release/1.0.10/independent-input-windows-x64.zip'
$zip = Join-Path $env:TEMP "independent-input-$([guid]::NewGuid()).zip"
$dir = Join-Path $env:LOCALAPPDATA 'IndependentInput\1.0.10'
try {
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip
    $expected = '3e22ea294d0e4d011e74ad2003368108a4fd06f1a792e2bc0c2026f703f098a2'
    if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $expected) {
        throw 'ZIP checksum mismatch.'
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $dir -Force
    (Get-Item -LiteralPath (Join-Path $dir 'native\IndependentInputMcp.exe')).FullName
} finally {
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
}
```

</details>

## 第二步：连接你的 AI 客户端

只需选择你正在使用的客户端。下面的 `C:\AI\independent-input\native\IndependentInputMcp.exe` 是示例，请换成第一步得到的实际路径。

### Claude Desktop

1. 打开 **设置 → 开发者 → 编辑配置**。
2. 如果是空配置，可粘贴下面的 JSON。如果已有其他服务，只把 `independent-input` 这一项加到已有的 `mcpServers` 对象中。JSON 路径可以使用正斜杠 `/`，有空格也可以。
3. 保存，完全退出并重新打开 Claude Desktop，在新对话的工具列表中查找 `independent-input`。[官方配置说明](https://modelcontextprotocol.io/quickstart/user)

```json
{
  "mcpServers": {
    "independent-input": {
      "command": "C:/AI/independent-input/native/IndependentInputMcp.exe",
      "args": []
    }
  }
}
```

### Codex CLI

在已安装 Codex CLI 的 Windows PowerShell 中执行下面两行。第一行注册服务，第二行显示保存的配置。核对其中的命令路径，然后打开新的 Codex 会话。

```powershell
codex mcp add independent-input -- "C:\AI\independent-input\native\IndependentInputMcp.exe"
codex mcp get independent-input
```

### VS Code / GitHub Copilot

1. 在本机 Windows 的 VS Code 中按 `Ctrl+Shift+P`，运行 **MCP: Add Server**。
2. 选择启动命令类型 **Command (stdio)**，填入 EXE 的完整路径，名称填 `independent-input`，参数留空。若界面询问保存范围，选择个人或用户配置即可跨项目使用。
3. 在 Copilot 聊天中打开工具列表，启用该服务，然后试下一步的演示。[官方配置说明](https://code.visualstudio.com/docs/agent-customization/mcp-servers)

其他支持本地 MCP 的客户端也使用同一组值：传输方式 `stdio`、命令为 EXE 的完整路径、参数为空。纯网页客户端需要能连接这台 Windows 电脑的本地组件。

## 第三步：确认安装成功

在 AI 客户端的新对话里发送：

> 请调用 independent-input 的 demo 工具，打开独立键鼠演示窗口。

成功时，桌面会出现一个小窗口。青蓝色 AI 光标会自动移动、点击计数标记，并在演示框中逐字输入。你可以同时在其他窗口使用自己的鼠标。关闭小窗口即可结束演示。

要在实际窗口里试用，先打开一个空白记事本，再回到 AI 客户端发送「请用 independent-input 列出记事本窗口，等我指定目标」。确认后再发送「在这个窗口的正文末尾输入『测试完成』并读回核对」。AI 可用 `list_editors` 选择可写的原生编辑框。部分自绘输入框需要应用自己的编辑接口。

## 遇到问题

| 看到的情况 | 可以这样处理 |
| --- | --- |
| 解压后看到很多 `.cs` 文件 | 回到第一步下载指定的 Windows x64 安装包。 |
| 客户端提示找不到文件、`ENOENT` | 在资源管理器中重新复制解压后的 EXE 路径。确认路径包含 `native`，并且没有指向 ZIP 内部。 |
| 双击 EXE 后出现黑窗，没有光标 | 关闭手动打开的窗口，让客户端用 stdio 启动服务，再发送上面的演示指令。只读查询也不会点亮光标。 |
| 已注册，但聊天里找不到工具 | 确认服务已启用，启动新会话。如使用 WSL、SSH 或开发容器，请在目标 Windows 桌面上的本地客户端配置并运行它。 |
