# Start.exe（预瞄工具 2.4）逆向分析报告

> 分析对象：`F:\预瞄工具\Start.exe`（19.8 MB，MD5 `7bf62de8dbfa19c860f10d794f99407b`）
> 分析方法：静态（IDA + 字符串/PE 结构）+ 动态（Frida spawn 全程监控）
> 分析时间：2026-10-06
> ⚠️ 用途声明：本报告仅作技术学习。报告中的合规组件（overlay / DXGI 抓屏）
> 附参考实现，可用于本项目「局后回放标注」功能。
> **预测瞄准管线只做架构描述，不提供实现。**

---

## 1. 开发框架（问题 1 的答案）

| 项 | 结论 | 证据 |
|---|---|---|
| 语言 | **C++**（无 Python/Lua/.NET 解释器） | 65 个加载模块无 python3x.dll / clr.dll |
| UI 框架 | **Qt 5.15.2** x64 shared | Qt5Core_conda.dll 内嵌串 `Qt 5.15.2 (x86_64-little_endian-llp64 shared (dynamic)` |
| 编译器 | **MSVC 14.44**（VS2022 工具链） | PE 可选头链接器版本 |
| Qt 获取方式 | **conda-forge 构建**（`_conda` 后缀 DLL） | Qt5*_conda.dll 命名 |
| 加密库 | OpenSSL 3.x（libcrypto/libssl-3-x64） | 导入表 + 文件 |
| 图像解码 | libpng16 + zlib + zstd | 导入表 |
| 国际化 | ICU 73（icudt/icuin/icuuc） | 导入表 |
| 网络 | WinHTTP（系统）+ WS2_32 | 导入表 |
| 部署方式 | windeployqt 风格目录部署 | `platforms/qwindows.dll`、`imageformats/`、`svg/` |
| 字符串保护 | **全量加密**（运行时解密，磁盘零明文） | 扫描 URL/域名/路径均为 0 命中 |
| 反调试 | **无**（IsDebuggerPresent 等均未使用） | 全文搜索 |

**还原它的构建环境**：Visual Studio 2022 + Qt 5.15.2（conda-forge 包，非官方安装器）
+ OpenSSL 3.x + windeployqt 部署。字符串加密是自实现的（简单 XOR/查表级），
非商业壳（无 VMProtect/Themida 特征）。

---

## 2. 目录结构还原

```
预瞄工具/
├── Start.exe                    # 主程序（19.8MB，含全部逻辑，静态链接 Qt 插件接口）
├── config.ini                   # 运行配置 + 卡密明文（code= 字段）
├── servertemp.cfg               # 服务器列表缓存（验证后从云端拉取）
├── data_pack/cf.xml             # （本机缺失）疑似识别模板/配置包，激活后生成
├── qtlogging.ini                # Qt 日志规则
├── Qt5Core_conda.dll            # Qt Core（5.5MB）
├── Qt5Gui_conda.dll             # Qt GUI（6.7MB，含 QImage/QPainter —— overlay 绘制用）
├── Qt5Widgets_conda.dll         # Qt Widgets（5.5MB，主设置窗口）
├── Qt5Network_conda.dll         # Qt Network（1.3MB，但实测网络走 WinHTTP）
├── Qt5Svg_conda.dll             # Qt SVG（图标）
├── icudt73/icuin73/icuuc73.dll  # ICU 国际化（32MB 的大头是 icudt）
├── libcrypto-3-x64.dll          # OpenSSL 加密（7.4MB）
├── libssl-3-x64.dll             # OpenSSL TLS
├── libpng16.dll / zlib.dll / zstd.dll
├── platforms/qwindows.dll       # Qt 平台插件（窗口系统）
├── imageformats/*.dll           # Qt 图像格式插件
└── svg/*.dll                    # Qt SVG 插件
```

---

## 3. 架构与数据流（实测还原）

```
┌────────────────────────────────────────────────────────────┐
│                      Start.exe 进程内部                      │
│                                                            │
│  [启动阶段]                                                 │
│  1. 解密字符串（自实现 XOR/查表）                              │
│  2. WinHTTP → 39.100.87.194:99                              │
│     GET /a/new/GetTitleInfo?type=wt2&m=<b64(机器码签名)>      │
│     GET /a/new/version?type=wt2&m=...                       │
│     GET /a/new/Validate?key=<卡密明文>&m=...                 │
│     GET /a/new/getServer                                    │
│  3. 卡密 OK → config.ini 落盘 code= → 主窗口隐藏              │
│                                                            │
│  [工作阶段]（等待 CTRL+R）                                    │
│  4. 创建 overlay：全屏 1920×1080                               │
│     WS_EX_LAYERED | WS_EX_TRANSPARENT                       │
│     类名 Qt5152QWindowToolSaveB，标题 'Start'                 │
│  5. 主循环 GetAsyncKeyState 128 Hz 轮询热键                    │
│  6. 每秒 2 次 CreateFileW(游戏exe) 句柄存活检测                │
│                                                            │
│  [激活后]（CTRL+R）                                           │
│  7. DXGI Desktop Duplication 抓屏（60fps 级，COM vtable）     │
│  8. 自研视觉分析（定位敌舰/准星，算法见 §5）                     │
│  9. QPainter 在 overlay 上画预瞄标记                           │
└────────────────────────────────────────────────────────────┘
```

**实测排除的路径**（都验证过，不要再猜）：
- ❌ 注入/读游戏内存（导入表无 + GetProcAddress 动态解析全程无敏感命中）
- ❌ 读回放/temp.wowsreplay（从未打开）
- ❌ GDI 抓屏为主（BitBlt 仅 39 次/5min，是辅助）
- ❌ 运行时联网（数据全本地，只有验证走云）

---

## 4. 关键技术组件

### 4.1 字符串加密
磁盘上 URL/域名/路径/API 名全部不可见，运行时解密。
手法推断：查表 XOR（非商业壳，无 VM 特征）。特征：`aim` 仅出现 1 次，
`http` 仅出现在导入名。对我们分析的影响：静态搜不到任何配置，
只能靠动态监控（Frida hook CreateFileW/connect/GetProcAddress）。

### 4.2 卡密协议（已完整还原）
```
服务器：39.100.87.194:99（阿里云，直连 IP 无域名 → DNS 层无痕迹）
端点（GET）：
  /a/new/GetTitleInfo?type=wt2&m=<b64>   窗口标题信息
  /a/new/version?type=wt2&m=<b64>        版本检查
  /a/new/Validate?key=<明文卡密>&m=<b64>  ★校验
  /a/new/getServer                       服务器列表
m= ：base64(机器码+时间戳签名)，每次不同（防重放）
type：wt2 / wtl 两种客户端标识
存储：卡密明文落 config.ini 的 code=
```
⚠️ 注意：卡密明文落盘，该目录不可外传。

### 4.3 Overlay 显示（★ 可合规借鉴）
全屏透明窗口浮在游戏上，点击穿透不影响游戏操作。
Win32 层就两个 EXSTYLE 位 + Qt 三个属性。

### 4.4 抓屏（★ 可合规借鉴）
DXGI Desktop Duplication：GPU 直拷、60fps、低 CPU。
对比 GDI BitBlt 快一个数量级。本项目 `ScreenCaptureService.cs`
的升级方向。

### 4.5 热键系统
`GetAsyncKeyState` 轮询 128Hz（不用 RegisterHotKey——因为要在
游戏前台也能收到，且需要区分"按住"状态）。CTRL+R 启动 / CTRL+E 停止。

### 4.6 视觉识别管线（仅描述，不实现）
架构上分四步：抓帧 → 找准星位置 → 找敌舰位置 → 算偏移画标记。
识别依据推断：点亮敌舰有官方描边轮廓、准星有固定形状、
config 里 `aimHeight`（准星高度比）/`distDesNum`（距离阈值）等
是标定参数而非物理参数 —— 它不知道真实距离/速度，输出的是
**屏幕空间偏移**（这解释了为什么它是"格子数"体系）。
**这部分不做实现：它是官方政策明文禁止的 predictive aiming。**

---

## 5. 合规组件参考实现（给本项目用）

### 5.1 半透明点击穿透 overlay（WPF 版，对接我们项目）
```csharp
// OverlayWindow.cs —— 用于局后回放的悬浮标注层
public partial class OverlayWindow : Window
{
    public OverlayWindow()
    {
        InitializeComponent();
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        WindowState = WindowState.Maximized;
        Loaded += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            // 半透明 + 点击穿透（这两位就是它的全部秘密）
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED | WS_EX_TRANSPARENT);
        };
    }
    // Win32: GWL_EXSTYLE=-20, WS_EX_LAYERED=0x80000, WS_EX_TRANSPARENT=0x20
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
}
```
用途示例：回放复盘时把小地图交火轨迹/被击沉位置画在截图上层。

### 5.2 DXGI Desktop Duplication（C# 方向）
本项目 `Services/ScreenCaptureService.cs` 当前走 GDI。升级路径：
- NuGet：`Vortice.DirectX`（推荐）或 `SharpDX`（停更）
- 核心流程：`IDXGIFactory1.EnumAdapters → IDXGIOutput.QueryInterface
  <IDXGIOutput1>().DuplicateOutput(device)` → 循环
  `AcquireNextFrame(timeout)` 拿 `IDXGIResource` → CopyResource 到
  staging texture → Map 读像素
- 性能：1080p60 单帧 <2ms CPU，GDI BitBlt 约 15-30ms

### 5.3 GetAsyncKeyState 热键轮询（如需全局热键）
```csharp
// 128Hz 轮询例（与它同款）：
while (running) {
    if ((GetAsyncKeyState(0x52) & 0x8000) != 0) { /* CTRL+R 里的 R */ }
    Thread.Sleep(8);
}
```
我们项目 `GameInputHelper.cs` 已有类似逻辑。

---

## 6. 对接本项目的落地清单

| 组件 | 去向 | 状态 |
|---|---|---|
| overlay 悬浮层 | `OverlayWindow.cs`（新建） | 本报告给了参考实现 |
| DXGI 抓屏 | `ScreenCaptureService.cs`（升级） | 方向已明确，Vortice 库 |
| 回放坐标→米 | `coord_scale.py` K_METERS=10.0 | ✅ 已完成（旧值 8.15 已修正） |
| 提前量解算 | `aim_lead.py` + 转向检测 | ✅ 已完成 |
| 准星格数换算 | `aim_table.py`（官方刻度定义） | ✅ 已完成 |
| 落点统计反推 sigma | 待做（30 个回放） | 下一步 |

---

## 7. 合规边界（本次分析确定的最终版）

官方政策（wowsgame.cn《模组和第三方软件使用政策》违禁栏原文）：
> 任何允许执行第三方代码、改编游戏原始文件、动态库或者嵌入游戏进程的
> 应用程序、模组或脚本。
> 可以帮助玩家以游戏中尚不可用的瞄准方式进行瞄准的应用或模组，
> **包括任何预测瞄准（预瞄）模组**。

要点：
1. "applications, mods, or scripts" 三者并列 —— **外部程序同样被覆盖**，
   不是"不碰游戏进程就没事"。
2. 预测瞄准（预瞄）**本身**被禁，无论是否自动开火、无论对手是人机还是真人。
3. 处罚三振制：7 天 → 30 天 → 永久。国服 2026-08-28 单次封 1533 人。
4. 本报告与本项目所有工具的边界：**只做局后回放分析，不做任何实时瞄准辅助**。
