# SolidWorks 启动与新建零件

用户要你操作 SolidWorks（启动它、开一个零件、看看现在什么状态）时，按这里做。这份文档存在的唯一目的，是让你不要在截图上和重试循环里烧掉用户的 token。

## 三条硬规则

1. **状态只用文本判定**：进程在不在 + 主窗口标题字符串。永远不要用截图判断"加载好了没有"——全屏截图经常被别的窗口挡住，等于没截，还贵。
2. **失败只报告一次**：同一条路走不通就别换着花样再试。三次 COM 失败花掉两分钟，一条命令就能判定接不上。
3. **先启动软件，再读图纸**：SolidWorks 冷启动要 20~40 秒，这段时间正好用来读图纸/看需求，两条线并行。反过来会白等。

## 优先用工具

本插件带两个工具，直接调，不要自己拼命令：

- `solidworks_status` — 只读，<1 秒，返回一行 JSON：`state` / `process` / `title` / `pid` / `dialog` / `detail`。任何"现在是啥情况"的问题都用它回答。
- `solidworks_ready` — 一步到位：没启动就用 WMI 拉起进程并等窗口标题、自动回答启动期的弹窗提示、用 WM_COMMAND 打开新建对话框、用 MSAA 按名字点模板、最后校验标题。参数只有 `template`（默认 `gb_part`）。返回最终 JSON。

工具返回 `state: "error"` 时，把 `detail` 原样告诉用户并停下。**不要**连续调用它三次。

## 状态表（标题就是状态，跟界面语言无关）

| 主窗口标题 | state | 含义 / 下一步 |
| --- | --- | --- |
| 空 / `splash` | `starting` | 还在加载。等，不要点，不要截图。 |
| 以 `SOLIDWORKS` 开头（如 `SOLIDWORKS Premium 2025 SP5.0`） | `shell-only` | 界面起来了但没有文档 → 打开新建对话框。 |
| `... - [零件1]` / `... - [零件1 *]` | `document-open` | 已经有零件了。别重复新建，除非用户明确要新文档。 |
| 含 `SOLIDWORKS` 但带文件名后缀 | `dialog-open` | 新建文档对话框已开。 |
| 进程不存在 | `not-started` | 没启动或已经崩了（看事件日志是否 libcef）。 |

判定用结构而不是中文关键词：标题以 `- [` 结尾的方括号段 = 有文档。这样英文版/中文版都成立。

## 底层流程（工具不可用时才手动做）

1. **启动**：`Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine='"E:\sw2025\SOLIDWORKS\SLDWORKS.exe"'; CurrentDirectory='E:\sw2025\SOLIDWORKS'}`。
   - 必须用 WMI，**不要用 `Start-Process`**：工具调用结束时 DSH 会杀掉本次调用的整个进程树，`Start-Process` 起的 SolidWorks 会跟着死；CreateProcess + `CREATE_BREAKAWAY_FROM_JOB` 会被拒绝（error 5）。WMI 的子进程挂在 WmiPrvSE 下，能活下来。
   - 冷启动可能弹 `SOLIDWORKS PDM` 加载提示（是/否）。选"否/禁用"：不选会卡在 splash 一百多秒。
2. **等加载**：每 800ms 读一次主窗口标题，直到非空。**不要**用 `Process.MainWindowHandle` 判就绪——欢迎页存在时它指向一个空标题的 `SysShadow` 窗口，看着永远像没加载完。要自己枚举顶层窗口，取类名 `Afx:` 且标题以 `SOLIDWORKS` 开头的那个。欢迎页本身是另一个窗口（类名 `swWelcomeScreen`），可以 WM_CLOSE 掉。
3. **新建文档**：向主窗口 `PostMessage(hwnd, 0x0111, 0xE100, 0)`（WM_COMMAND / ID_FILE_NEW）。约 1 秒弹出 `新建 SOLIDWORKS 文件` 对话框，不需要窗口在前台，不受别的窗口遮挡影响。`Ctrl+N` 键路径很脆，只在 WM_COMMAND 失败时兜底一次。
4. **选模板**：对话框里模板列表是标准 `SysListView32`（窗口文字 `List2`）。用 MSAA：`AccessibleObjectFromWindow(listHwnd, OBJID_CLIENT=0xFFFFFFFC, IID_IAccessible)`，读 `accChildCount`/`accName(i)` 找到 `gb_part`，`accSelect(SELFLAG_TAKEFOCUS,$i)` + `accDoDefaultAction($i)`。这是"双击"的语义，不用坐标、不用管 DPI、不用管窗口被谁挡着。
   - 坐标点击的坑：对话框是通过消息打开的，不抢前台，经常被别的窗口（比如 IDE 或 DSH 自己的界面）压住，`SetCursorPos` + `mouse_event` 会点到别的程序上。只有确认对话框在前台时才考虑坐标。
5. **校验**：标题变成 `... - [零件N]`（`N` 可能带 ` *` 表示未保存）= 成功。

## 已知坑（都是实测踩过的）

- **COM 接不上**：`GetActiveObject('SldWorks.Application')` 抛 `TYPE_E_ELEMENTNOTFOUND`，带版本号的 ProgID 也一样。SolidWorks 2025 不把自己注册进 ROT，就是接不上。**不要试第二次**，直接走 UI。
- **libcef 崩溃**：进程秒退、事件日志有 `0x80000003` + `libcef.dll` = 沙箱挡住了 Chromium 子进程。需要完整权限的桌面会话，不是命令写错了。
- **`SetCursorPos` 点了没反应**：没做 DPI 感知。150% 缩放时逻辑坐标和物理坐标差 1.5 倍，先 `SetProcessDPIAware()` 再做坐标运算。
- **`.\脚本.ps1` 被执行策略拦**：用 `powershell -NoProfile -ExecutionPolicy Bypass -File 脚本.ps1`。
- **`.ps1` 文件必须是纯 ASCII**：Windows PowerShell 5.1 无 BOM 时按 ANSI 读脚本，中文会变乱码。中文只放 `.md` / `.json`。
- **别用 `schtasks` / `explorer` 中转**：沙箱环境下这些路直接不通，试一次就是浪费一轮。

## 常量

- 可执行文件：`E:\sw2025\SOLIDWORKS\SLDWORKS.exe`（2025 SP5.0；`D:\Program Files\...` 那个是 2020）
- 默认模板：`gb_part`（模板名，不是路径；本机模板目录 `C:\ProgramData\SOLIDWORKS\SOLIDWORKS 2020\templates\gb_part.prtdot`）
- 超时预算：启动 180 秒，新建 120 秒，状态 60 秒
- 轮询间隔：800ms
- 显示缩放：150%

## 报告方式

一句话说结论，带上工具返回的 JSON 里关键字段：成功了就说"已打开新零件（gb_part，7.6 秒）"；失败了就把 `detail` 给用户，并说明卡在哪一步。不要贴整个 JSON，除非用户要。

## 启动加速（可选，用户同意才做）

想再省十几秒可以关掉这些无用的冷启动负担：欢迎页（`swWelcomeScreen` 直接 WM_CLOSE）、任务窗格、Toolbox 加载项、3DEXPERIENCE 加载项。关加载项属于改用户配置，先说清楚再动。

## COM 建模速查（2026-11 实测，画这个零件时踩全了）

- 编译：`csc.exe`（Framework64 v4.0.30319），把 `SolidWorks.Interop.sldworks.dll` / `SolidWorks.Interop.swconst.dll` 复制到 exe 同目录；缺 DLL 进程直接 0xE0434352、无任何输出。只用类型化 interop，PowerShell 晚绑定（RevisionNumber）会 TYPE_E_ELEMENTNOTFOUND。
- 附加：`Marshal.GetActiveObject("SldWorks.Application")`；SW 没进 ROT 时报 MK_E_UNAVAILABLE(0x800401E3)，先等窗口 shell-only 再连。
- 模板一律 `sw.NewDocument(@"...\gb_part.prtdot",0,0,0)`；默认模板偏好可能是带几何的"零件2修改.prtdot"，坑。
- 基准面名是中文：遍历 `GetTypeName2()=="RefPlane"` 拿 前视/上视/右视基准面，选中用 `SelectByID2(name,"PLANE",...)`。
- 草图：`skm.InsertSketch(true)` 进/出；`CreateLine` / `CreateCircleByRadius` / `Create3PointArc(起点,终点,弧上一点)`。`CreateArc` 生成的草图无法拉伸（FeatureExtrusion3 返回 NULL），别用。
- 拉伸凸台：`FeatureExtrusion3(true,false,false,0,0,深度,0,false,false,false,false,0,0,false,false,false,false,true,true,true,0,0,false)`。
- 拉伸切除（完全贯穿）：`FeatureCut4(true,false,false,swEndCondThroughAll,swEndCondThroughAll,0,0,false,false,false,false,0,0,false,false,false,false,false,true,true,false,false,false,0,0,false,true)`；两侧贯穿时 sd/flip/dir 组合要试，单方向成功即可。
- 转换实体引用：`skm.SketchUseEdge2(true)` 后把每条 `SketchSegment.ConstructionGeometry=true`，否则外轮廓会并进拉伸轮廓。
- 参考基准面（最大的坑）：先 `参考面.Select2(false,0)`、再 `参考轴.Select2(true,1)`，mark 必须 0/1 区分；然后 `FM.InsertRefPlane(16,角度弧度,4,0,0,0)`（Angle+Coincident）。轴用 `doc.InsertAxis2(true)`（选两个基准面）造。
- MathTransform：`IGetData` 的 4 个 out 都是 MathVector（第 4 个不是 MathPoint，强转 E_NOINTERFACE）；返回的 X/Y/Z 是矩阵的行，sketch→model 要用列：`world = O + u*col1 + v*col2`。
- 校验形状用实体面参数比射线可靠：`Body2.GetFaces()` → `Face2.GetSurface()` → `Surface.CylinderParams` / `PlaneParams`，圆柱面的半径和轴向能直接证明孔画对没有（射线会在穿过孔口时给出假命中）。
- 别反复新建/保存零件（token 黑洞）：始终在同一个 ActiveDoc 上增量建模；删特征用 `SelectByID2(name,"BODYFEATURE")+EditDelete`，每次只删一个再复查树。
