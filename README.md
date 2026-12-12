# LumaDock

轻量级 Windows 10 / 11 明暗与显示快捷控制条，自动吸附在系统「快速设置」面板上方。

单文件仅约 **88 KB**，直接基于系统内置 `.NET Framework 4` 运行，**零第三方依赖、无需安装运行库、无需管理员权限**。

## 核心功能

- **自动吸附系统「快速设置」面板**
  - 打开 Windows 11「快速设置」（`Win + A` 或点击任务栏右下角网络/音量图标）时，紧贴卡片（含媒体控制卡片）顶部像素级等宽弹出。
  - 使用 `WS_EX_NOACTIVATE` 无焦点窗口设计，点击开关、拖动滑块或滚轮调亮度时**不会抢焦点**，系统面板不会关闭。
  - Windows 10 全高操作中心自动识别并吸附到左侧；也可在托盘右键自由切换「面板上方 / 面板左侧 / 关闭吸附」。
- **浅色 / 深色模式一键秒切**
  - 默认同时切换系统（任务栏、开始菜单）与应用主题，支持在托盘右键选择「系统与应用 / 仅应用 / 仅系统」。
  - 系统托盘太阳/月亮矢量图标随任务栏主题自动反色，**左键单击直接秒切**，支持全局快捷键 `Win + Shift + D`。
- **显示器硬件 & HDR 亮度调节**
  - **台式机外接显示器**：原生 **DDC/CI (`dxva2.dll`)** 调节真实硬件背光，后台线程防抖发送，拖动丝滑不卡顿。
  - **笔记本内置屏幕**：原生 **WMI (`WmiMonitorBrightness`)** 调节。
  - **外接 HDR 显示器**：通过 Windows DisplayConfig API 自动识别 HDR 状态（兼容 Win11 24H2+ 自动色彩管理 ACM），自动映射为 Windows 原生 **「SDR 内容亮度」**（80–480 nits）调节。
  - 支持点击、拖动与**鼠标滚轮微调（±5%）**；多显示器自动提供切换胶囊；遇到未开启 DDC/CI 的显示器可一键启用**软件 Gamma 回退模式**（退出自动还原）。
- **一键开关 HDR**
  - 检测到支持 HDR 的显示器时，亮度条左侧自动显示可点击的 **`HDR` 开关按钮**（开启时以系统强调色高亮），托盘右键菜单同步提供快捷开关，切换后自动在「HDR SDR 亮度」与「SDR 硬件 DDC/CI」间无缝衔接。

## 使用方法

1. 从 [Releases](https://github.com/felixqu/LumaDock/releases) 下载或本地编译得到 `LumaDock.exe` / `LumaDock-v1.5.0.exe`。
2. 直接双击运行（建议放到固定工具目录后，在托盘右键勾选「开机自动启动」）。
3. 建议将任务栏右下角隐藏图标中的太阳/月亮图标拖到任务栏常显，方便随时单击切深浅色。
4. 按 `Win + A` 或点击右下角网络/音量区域，悬浮控制条会自动紧贴在面板上方弹出。

## 本地编译

只需 Windows 自带的 PowerShell 与内置 `.NET Framework 4` 编译器，无需安装 Visual Studio 或 .NET SDK：

```powershell
.\build.ps1
```

编译产物会输出到 `dist\LumaDock.exe` 与带版本号的 `dist\LumaDock-v1.5.0.exe`。

## 项目结构

```text
LumaDock/
├── build.ps1                    # 一键编译脚本（生成图标与单文件 exe）
├── LICENSE                      # MIT License
├── README.md
└── src/
    ├── AssemblyInfo.cs          # 版本号与程序集元数据
    ├── app.manifest             # PerMonitorV2 DPI 感知与 Win10/11 兼容清单
    ├── Program.cs               # 单实例入口与版本号读取
    ├── NativeMethods.cs         # Win32 / DWM / DDC/CI / DisplayConfig P/Invoke
    ├── AppConfig.cs             # 配置文件读写（%AppData%\LumaDock\config.ini）
    ├── ThemeManager.cs          # 浅色/深色主题切换、强调色读取、开机自启
    ├── BrightnessManager.cs     # 后台异步 DDC/CI + WMI + HDR SDR 亮度 & HDR 开关
    ├── QuickSettingsWatcher.cs  # WinEventHook + UIA 快速设置面板边界检测
    ├── DockBarForm.cs           # Fluent 风格无焦点悬浮控制条与 Z-Order 守护
    ├── TrayIconGenerator.cs     # 动态高 DPI 矢量太阳/月亮托盘图标
    └── TrayAppContext.cs        # 系统托盘交互、自适配深浅右键菜单与全局热键
```

## License

[MIT](LICENSE)
