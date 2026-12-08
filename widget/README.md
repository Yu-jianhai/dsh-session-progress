# DSH 进度小窗（Windows 专用）

侧栏进度条的桌面版：一个常驻小窗，读同一份 `session-progress.log.json`，把跑着的会话摊在桌面上。不依赖插件进程也能自己跑，但正常用法是由插件在启动时拉起、在退出时结束。

## 它长什么样

- 展开态逐会话一行：状态点、标题、副标题（第 N 轮 · 在干什么）、百分比、进度色带；卡住/打转的会话额外带一个 chip。
- 没有会话在跑时收成一行「没有会话在跑 · HH:mm 更新」。
- 悬停右上角出现「− / ×」：`−` 收起，`×` 收进托盘（不是退出）。
- 托盘菜单：缩放、收起、最小化到托盘、置顶、显示、打开 DSH、退出。
- 颜色跟随 DSH 的主题偏好（`cordis.patch.yml` 里 `ui-theme` 的 `preference`），设为 `system` 时才回落到系统深/浅色。
- 全屏游戏/视频时自动隐藏。

## 构建

只需要 Windows 自带的 .NET Framework 编译器，不需要 SDK、不需要 Visual Studio：

```
widget\build.cmd
```

产物是 `widget\DSHProgressWidget.exe`（约 102 KB，`/target:winexe`，C# 5）。源码是 GDI+ 手绘的 Win32 分层窗口，没有 WPF、没有 WinForms。

## 命令行

| 参数 | 作用 |
| --- | --- |
| `--data <path>` | 读哪份日志（默认 `%USERPROFILE%\.dsh\session-progress.log.json`） |
| `--config <path>` | 读哪份插件配置 |
| `--parent-pid <pid>` | 父进程退出时自己退出（插件拉起时传自己的 pid） |
| `--dsh-settings <path>` | 指定 `cordis.patch.yml`，换 profile 时用 |
| `--dump` | 打印当前几何与主题来源，然后退出（排错用） |
| `--render-png <path>` | 离屏渲染一张 PNG（验收用） |
| `--demo` | 假数据，不碰真实日志 |

## 插件怎么找到它

`lib/index.js` 的 `resolveWidgetExe()` 按顺序试：

1. 配置里的 `widgetPath`
2. 环境变量 `DSP_WIDGET_EXE`
3. `%USERPROFILE%\.dsh\widgets\DSHProgressWidget.exe`（用户自己放的，优先于包内）
4. **包内 `widget/DSHProgressWidget.exe`**（npm 包自带，装完即用）
5. 开发目录 `..\..\ds-progress-widget\app\DSHProgressWidget.exe`

任何一项不存在就跳过，全都不存在时插件不启小窗、也不报错。设 `DSP_NO_WIDGET=1` 可以整个关掉。

## 已知限制

- 只支持 Windows（用到了分层窗口、DWM、托盘）。
- 需要 .NET Framework 4.x，Win10/11 自带；Win7 未验证。
- 托盘图标在接管了任务栏的第三方外壳（如 MyDockFinder）下位置探测会失败，但点击路径本身可用。
