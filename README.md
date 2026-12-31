# dsh-session-bar

在 Windows 桌面顶部居中显示一个置顶的小状态条，只列出 DeepSeek Harness 当前正在进行的会话（名称简写）和状态灯：

- 绿灯：会话正在进行（agent running）。
- 黄灯：会话正在等待你交互（审批请求 / 提问），黄灯每秒闪烁一次。

已停止（idle）或已结束（disposed）的会话不会显示；当没有任何进行中或交互中的会话时，顶部浮条自动隐藏。

当有待交互的会话时，整条浮条会从屏幕顶部移动到屏幕垂直中央，待交互确认（审批 / 回答提问）后自动回到顶部。浮条始终置顶、不抢焦点，不会遮挡 DSH 窗口的输入操作。

## 安装

本插件面向 Windows（需要 .NET Framework 4.x 运行 WinForms 浮条程序）。

在 DSH 中安装本插件的目录作为 bundle：

```powershell
dsh plugin add <本插件目录>
```

或者在 DSH 的插件管理器中添加本地 bundle（`plugin_manager install_bundle`，目标为本插件目录）。

安装后，浮条会在 DSH 启动时自动随当前 profile 加载，无需手动启动。

## 手动启动 / 排查

正常情况下不需要手动启动。如果浮条没有出现，可以先检查插件是否加载：

1. 确认 DSH profile 的 `package.json` 中依赖 `"dsh-session-bar": "link:<本插件目录>"`，且 `dsh.profile.bundles` 中包含 `"dsh-session-bar"`。
2. 确认 `~/.dsh/session-bar/state-<pid>.json` 仍在持续更新（每 500ms 刷新一次）。
3. 确认 `bar\\DshSessionBar.exe` 存在；插件会在发现状态目录后自动拉起它。
4. 如果浮条进程异常退出，插件会自动重新拉起；也可手动运行：

```powershell
Start-Process "<本插件目录>\\bar\\DshSessionBar.exe" -ArgumentList "$env:USERPROFILE\\.dsh\\session-bar"
```

注意：DSH 应用目录（例如 `D:\Myself\DeepSeekharness`）被升级或重装时可能被整体覆盖，请把本插件放在 DSH 应用目录之外的持久位置（例如 `D:\Myself\dsh-plugins\dsh-session-bar`）。

## 状态数据格式

宿主插件每 500ms 写入一次 `%USERPROFILE%\.dsh\session-bar\state-<pid>.json`：

```json
{
  "version": 1,
  "hostPid": 12345,
  "updatedAt": 1760000000000,
  "sessions": [
    { "id": "s1", "title": "确认数据库连接配置", "short": "确认数据库连接…", "state": "interactive", "order": 0 },
    { "id": "s2", "title": "生成周报草稿", "short": "生成周报草稿…", "state": "running", "order": 1 }
  ]
}
```

`state` 只包含 `running`（绿）与 `interactive`（黄）；停用/结束的会话由宿主插件过滤掉。
子代理（subagent）会话默认不显示。

浮条程序每 400ms 读取状态文件：超过 5 秒未更新的状态文件会被忽略；超过 4 秒没有新鲜状态则隐藏浮条，超过 15 秒则退出进程（下次有会话时由宿主插件重新拉起）。

## 配置

在 profile 的 `cordis.patch.yml` 中覆盖：

```yaml
- id: session-bar
  config:
    enabled: true
    intervalMs: 500
    maxTitleChars: 8
```

- `enabled`：默认 `true`。
- `intervalMs`：刷新周期，默认 `500`。
- `maxTitleChars`：简写保留的字符数，默认 `8`。

## 重新编译浮条程序

源码在 `bar/SessionBar.cs`，使用 Windows 自带的 .NET Framework 4 C# 编译器：

```powershell
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /out:bar\DshSessionBar.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Web.Extensions.dll" bar\SessionBar.cs
```

编译前请先停用插件并结束正在运行的 `DshSessionBar.exe`，否则输出文件被占用无法覆盖。
