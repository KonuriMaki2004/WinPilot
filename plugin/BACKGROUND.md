# 保护前台的后台操作 · Window-bound background sessions

**v0.4.0-rc.3 · Windows x64 · MCP stdio**

前台继续写文档，两个 Agent 分别在已打开的窗口中填表、按按钮、读结果。每个受保护的 MCP 进程只绑定一个顶层窗口。它使用控件提供的 UI Automation 接口，不移动系统指针，不合成键盘输入，不写剪贴板，也不申请前台焦点。虚拟光标只负责显示。应用自身仍可能打开对话框或切到前台。

## 选择窗口

1. 使用同一版本的 `winpilot.exe`、`WinPilot.Core.dll` 和 `WinPilot.Hud.exe`。依赖运行时的包需要 .NET 9 Windows Desktop x64，自包含包可直接解压使用。默认安装配置开启普通模式。
2. 用户先打开并确认两个目标窗口。用 `bin\winpilot.exe windows --visible-only` 在本地核对 `processName`、`title`、`processId`、`hwndHex`。标题或进程名可能重名。绑定需使用当次的十六进制句柄。
3. 为每个 Agent 分配单独的 MCP 启动配置，只提供它获准使用的那一项。下面的路径、句柄均为示意。每次重启客户端前重新核对，Windows 可能重新分配句柄。不要把旧句柄当成长期授权。

```json
{
  "mcpServers": {
    "editor-a": {
      "command": "C:\\Tools\\WinPilot\\bin\\winpilot.exe",
      "args": ["mcp", "--background-window", "0x00012345", "--agent-name", "白序", "--cursor-theme", "dragon"]
    },
    "editor-b": {
      "command": "C:\\Tools\\WinPilot\\bin\\winpilot.exe",
      "args": ["mcp", "--background-window", "0x00023456", "--agent-name", "Gemini", "--cursor-theme", "gemini"]
    }
  }
}
```

启动后核对 MCP `initialize.instructions`、`winpilot_hud` 的 `protectedWindow` 和 HUD 胶囊上的窗口号。两端必须一致。显式 `--no-hud` 或冲突的 `--mode` 会被拒绝。旧 HUD 返回 `broker_upgrade_required` 时，先结束原会话并按用户安排切换到配套版本，切勿降级到普通模式。普通 `--mode background` 仍有定向窗口消息等路径，保护范围不同。

## 哪些动作可用

| 工具 | 保护范围 |
| --- | --- |
| `winpilot_list_windows` | 只返回绑定窗口。 |
| `winpilot_snapshot` | 只读本窗 UIA 或 PrintWindow / WGC 图像。无桌面矩形截取兜底。取图失败可改为纯 UIA。 |
| `winpilot_type` | 只允许已识别的可写、非密码 Edit。给出 `text` 和 `textMode`，可选 `replace` 或 `append`。`clearFirst=true` 表示替换。显式空字符串配合替换会清空字段。 |
| `winpilot_click` | 只允许已识别的 Button 的 Invoke。无法核验时保留 `verification.status="unknown"`。 |
| `winpilot_wait` | 等待窗口内指定 UIA 文本或窗内画面稳定。 |
| `winpilot_batch` | 同一窗口按序执行 type、click、wait。先检查整批权限。无断言的 click 只能放在最后一次写入处。默认 `snapshotAfter=true`，会请求目标窗口图像。 |
| `winpilot_hud` | 仅 `status`、`pause`、`stop`。无法从此会话修改模式、更换目标、隐藏胶囊或解除用户暂停。 |

保护模式按控件的 UIA 提供程序判断。标准 WPF TextBox / Button、WinForms Button 和 Win32 EDIT 已通过实测。窗口内的每个控件分别判定，包括同一个窗口中的不同文本框。

| 暂停支持的操作 | 原因 |
| --- | --- |
| 写 WinForms TextBox | .NET 9 测试程序中一次设值触发了两次 `TextChanged`。业务可能执行两次。投递前返回 `provider_may_repeat`。 |
| 触发原生 Win32 BUTTON | 应用可能被激活。投递前返回 `provider_may_focus`。 |

以上拒绝覆盖单步与整批预检。不要换用普通模式重放。未验证的提供程序、OCR 引用、坐标、拖拽、滚动、快捷键、自动回车、窗口管理以及自动恢复最小化均不开放。应用逻辑、插件与定制控件可能有额外副作用，首次使用请在可丢弃的文档测试。

## 一次可核验的操作

先调用 `winpilot_snapshot`，下方是工具参数。省略 `window` 即使用授权目标。

```json
{"includeScreenshot": false, "includeOcr": "never"}
```

确认字段和按钮的用途后，替换示例中的快照、引用与回执。下例是 `winpilot_batch` 的参数。只在用户授权时提交。为了验证按钮确实产生了预期效果，选择操作前不存在、与这次业务相关的回执。

```json
{
  "snapshotId": "<current-snapshot-id>",
  "snapshotAfter": false,
  "steps": [
    {"action": "type", "refId": "e2", "text": "样表 A", "textMode": "replace"},
    {"action": "click", "refId": "e5",
     "expect": {"kind": "window_title_contains", "text": "样表 A 已保存", "timeoutMs": 1000}}
  ]
}
```

- 每次写入需引用本 MCP 会话的快照和 UIA 控件。最近 6 份快照用于定位，写入引用最长保留 120 秒。用户进入目标、其他会话写入同一应用、暂停、未核验的点击等均可能提前使引用失效。
- `type` 逐次核对完整值。可额外指定 `value_equals` 或 `value_contains`。两种写操作都可用 `text_appears` 或 `window_title_contains`。断言只证明读到了匹配状态，远端保存或交易完成需要业务回执。
- 同一 PID 或相同进程名按一个应用处理。后台写入租约最长 3000 ms，包含整批的等待、延迟与核验。独立应用可并发。同一应用允许并行观察，写冲突返回 `target_busy`，调用方稍后重新观察。涉及跨应用共享文件或同一云端记录时，请在任务层分配唯一写入者。
- 保留普通与前台入口以兼容原有工作流。受保护的约束只作用于绑定会话。不要向需要保护的 Agent 同时提供普通 MCP、CLI 或其他输入工具。旧版客户端无法参与新的应用级写入仲裁。

## 判断结果和恢复

| 结果 | 下一步 |
| --- | --- |
| `delivery`、`verification`、`foregroundImpact` | 分别核对投递方式、实际可见效果、前台影响。即使回读成功，前台也可能发生变化。`unchanged` 仅代表本次观察未见变化。 |
| `mayHaveApplied=true`、`unknown`、`uia_delivery_unknown` | 有可能已经生效。先只读检查业务结果，禁止自动重放。批量调用还要逐项检查 `steps` 和 `completedSteps`。 |
| `target_in_use`、`foreground_changed`、`target_dialog` | 让用户处理。不会抢回焦点、回拉指针或代按确认。已进入程序的操作无法撤回。 |
| `foreground_unknown` | 切换其他窗口时若暂时读不到一致的前台状态，会短暂复查。恢复后仍须通过原租约和目标检查。如果状态持续不明，等前台稳定后重新观察。先核对 `mayHaveApplied`，不得自动重放。 |
| `needs_observation`、`stale_element`、`snapshot_expired` | 重新读取并核实内容。若窗口关闭、重建或身份已变，由用户重新绑定。 |
| `paused_by_user`、`stopped_by_user`、`hud_unavailable`、`broker_unavailable`、`lease_invalidated` | 停止当前写入流程。确认用户控制与 HUD 状态。断开的绑定会话需重新启动，旧授权不可继续使用。 |

保护会话只在胶囊显示绑定窗口和操作状态。审计文件 `%LOCALAPPDATA%\WinPilot\audit.jsonl` 记录事件标识、Agent 名、目标进程与句柄、路径、结果和耗时。请用不敏感的 Agent 名。快照和工具回执可能含有目标窗口内容，调用端也应妥善处理。

若从沙箱终端启动时出现 `hud_unavailable`，请在出错的执行环境核对 `WinPilot.Hud.v1` 和 `WinPilot.Broker.v2` 两条本机命名管道是否都可连接。宿主上的 HUD 正常运行也不能保证沙箱有访问权限。管道连通后还要完成注册、校验实例和绑定窗口。保留用户控制与沙箱限制，未完成这些检查时停止操作。

## English quick reference

Launch one stdio server per user-approved window with `winpilot mcp --background-window 0xHWND`. Resolve an up-to-date `hwndHex` with `winpilot windows --visible-only`. Give each agent only its own entry from the configuration example. Verify the bound handle in the initialization response and the HUD before use. A matching HUD is required. Keep the default ordinary server and unrestricted input tools out of the protected workflow.

Use the snapshot and batch arguments above. The protected tools support observation, waiting, literal replacement or append for approved Edit providers and Invoke for approved Buttons. No foreground fallback, physical input, clipboard writes or desktop capture is available. The tested controls are WPF TextBox and Button, WinForms Button and native Win32 EDIT. Win32 BUTTON is refused for focus risk. WinForms TextBox writes are refused because one setter triggered two TextChanged callbacks in a .NET 9 application. Applications can still activate themselves.

Separate applications can write concurrently. A shared PID or executable name serializes writes. The 3-second grant covers the entire batch. Assign a single writer for a shared document across different apps. Stop on interference or an uncertain result. Read `delivery`, `verification`, `mayHaveApplied` and `foregroundImpact` independently. Observe before deciding what remains. Never replay a possibly delivered action. Respect pauses and stops. Rebind only with user approval after losing a window or a Broker connection.

During an unrelated foreground switch the client briefly resamples inconsistent foreground readings. It rechecks the original grant before dispatch. If `foreground_unknown` persists, wait for a stable desktop and observe again. A sandboxed host reporting `hud_unavailable` must be able to reach both local pipes, `WinPilot.Hud.v1` and `WinPilot.Broker.v2`, and pass registration and binding checks.
