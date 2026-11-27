# dsh-solidworks-plan
## 亮点

- **一份计划，一次调用。** AI 只写一份毫米级计划，插件用类型化 SolidWorks COM API 回放。9 个特征的连杆（底板、圆环、Ø16 通孔、37° 斜孔）在已打开 SolidWorks 时约 10 秒建完，冷启动约 30 秒（SolidWorks 2025 SP5.0 实测）。
- **天生省 token。** 两个紧凑工具 schema，回一行 JSON；不截图、不逐步来回、不重试，连 SolidWorks 窗口都不碰。
- **只做简单零件。** 拉伸、切除（完全贯穿两侧）、旋转、带角度的基准面——底板、支架、连杆、凸台。计划本身可读，工程师建完照样能在 SolidWorks 里接着改。


给 DSH agent 用的 SolidWorks 桌面自动化：把软件拉起来、开一个零件、说清现在什么状态——不截图、不重试 COM、不烧 token。

agent 平时驱动 SolidWorks 的方式很贵：试 COM、截图、等、再截图（被别的窗口挡住）、再点、再试 COM。这个 bundle 用一份 skill 和两个确定性工具替掉这套循环。

## 装进来的是什么

| 名字 | 类型 | 成本 |
| --- | --- | --- |
| `solidworks-startup` | skill | 目录里一行字；正文用到才加载 |
| `solidworks-modeling` | skill | 建模计划命令表、完整示例、失败码 |
| `solidworks_status` | 工具 | 只读快照，1 秒内 |
| `solidworks_ready` | 工具 | 启动 + 关启动弹窗 + 新建零件，一次调用 |
| `solidworks_build` | 工具 | 按一份毫米级建模计划一次建出零件（拉伸/切除/基准面），返回一行 JSON |

两个工具都只返回一行紧凑 JSON：

```json
{"state":"document-open","process":true,"title":"SOLIDWORKS Premium 2025 SP5.0 - [零件1 *]","pid":27916,"dialog":"none","detail":"a document is open","action":"created","template":"gb_part","elapsedSeconds":7.6}
```

`state` 取值：`not-started`、`starting`、`shell-only`、`document-open`、`template-dialog`、`blocked-dialog`、`error`。

## 为什么省

- **状态就是文本**：按结构判断窗口标题（`- [名称]` 就是有文档），中英文界面都成立，不需要像素。
- **等待在 PowerShell 里**：每 800ms 读一次标题直到超时，模型只读一行结果。
- **进程活得比工具调用长**：用 WMI（`Win32_Process.Create`）启动，不会被工具调用结束时的进程树清理带走。
- **不用坐标**：模板用 MSAA（对 `gb_part` 调 `accDoDefaultAction`）选中，跟窗口遮挡、DPI 缩放都无关。
- **知识做成 skill**：坑、常量、"只试一次"的规矩平时只占目录一行，真要用才加载全文。

## 要求

- Windows 10/11、装了 SolidWorks、PowerShell 5.1。
- 默认可执行文件 `E:\sw2025\SOLIDWORKS\SLDWORKS.exe`，换机器改 `assets/scripts/sw-common.ps1` 里的 `$script:SwDefaultExe`，或直接给 `sw-start.ps1` 传 `-ExePath`。

## 安装

```
/plugin install C:\path\to\dsh-solidworks-plugin
```

发布到 registry 之后也可以 `/plugin install dsh-solidworks-plan`。

bundle 只插入一行 Cordis 配置（`solidworks`），在这个 profile 的所有会话里注册 skill 和两个工具。

## 验证

问 agent "SolidWorks 现在什么状态"，它应该调 `solidworks_status` 并念出标题，而不是截图；再说"新建一个零件"，一次 `solidworks_ready`，热启动约 8 秒、冷启动约 40 秒。

## 说明

- skill 正文写中文是因为目标机器装的是中文版 SolidWorks；JSON 字段是英文，给机器读。
- 所有 `.ps1` 故意保持纯 ASCII：Windows PowerShell 5.1 读无 BOM 脚本按 ANSI 解析，中文会变乱码。
- 关欢迎页、任务窗格、加载项会改用户配置，skill 里明确要求先问用户。

## 上架

这个包本身就是完整的 DSH bundle，上架两步：

1. `npm publish`（包名 `dsh-solidworks-plan`，每次发版升版本号）。
2. 去 [awesome-dsh-plugin](https://github.com/awesome-dsh-plugin/awesome-dsh-plugin) 的精选列表提 PR 加一条。[dshmarket](https://dshmarket.com) 的市场目录和目录站会自动收录这份列表，通常一天内生效。别往市场应用本身的仓库提 PR——那不是插件目录。

图标（`icon.svg`）、中英文标题描述（`locale/en.json`、`locale/zh.json`）、详情页（`docs/DETAIL.md` + `docs/preview.svg`）都已经在包里，列表页不用额外准备素材。

## 许可

MIT

## 用建模计划建零件

`solidworks_build` 把一份毫米级的建模计划直接交给类型化的 SolidWorks COM 接口执行，返回一行紧凑 JSON：
一个简单零件一次工具调用就够，不用截图、不用反复试错。

```
closeall
new
plane top
sketch
rect -20 -10 20 10
close
extrude 10
face 0 20 0 0 -1 0
sketch
circle 0 0 0 8
close
cut both
verify
```

一份计划只开一个文档（`closeall` + 一次 `new`，驱动会拒绝第二个 `new`），`reset` 可以清空当前文档原地重画。
配套的 `solidworks-modeling` skill 里有完整命令表、一个验证过的完整例子（带 37° 斜孔的连杆）和常见失败码。

## 常见问题

如果 `dsh plugin add` 报 `schannel: next InitializeSecurityContext failed: CRYPT_E_NO_REVOCATION_CHECK`，说明网络连不上证书吊销列表。执行一次 `git config --global http.schannelCheckRevoke false`，再装即可。
