# SolidWorks 从图纸到简单零件（建模计划）

你的活是：读图纸 → 写一份建模计划（纯文本，毫米）→ 调一次 `solidworks_build` → 按返回的 JSON 判断成功。
不要截图，不要点 UI，不要写 COM 脚本，不要把 SolidWorks 日志或报错原文转给用户。

## 硬规则

1. 一次建模尽量**一条计划、一次工具调用**。`solidworks_build` 会自己启动 SolidWorks。
2. **一个零件只用一份文档**：计划开头写 `closeall` 再 `new` 一次，之后所有特征都在这一个文档里做完。整份计划里只允许出现一个 `new`（驱动会直接报 `one-document-per-plan`）。要原地重画用 `reset`，**不要**为了重来再 `new` 一个。
2. 失败只报告一次。看 `error` 改计划再调**一次**；同一个错不要连着试三次。
3. 告诉用户的结果只有一句 + 关键尺寸（bbox、孔半径），不贴 JSON、不贴日志。
4. 尺寸单位一律**毫米**，计划里写图纸上的数；插件内部换算成米。
5. 能一次拉伸出来的轮廓就画在一个草图里，不要拆成好几个草图（每多一个特征就多一次失败机会）。
6. **整个零件当一份计划画完**：先把主体轮廓拉伸出来，再统一打孔/开槽；不要改一行就调一次工具，也不要每画一个特征开一个新文档。
7. 孔一律 `cut both`（完全贯穿-两侧）。要求精确建模不是目的，工程师会在此基础上改，轮廓对、孔通、尺寸对就够了。

## 工作流

1. 读图纸，先拆几何：底板（轮廓 + 厚度）→ 凸台/圆环 → 通孔 → 斜孔/筋等。
2. 写出计划，用 `verify` 结尾（需要细节时再加 `dump`）。
3. 调 `solidworks_build`。`ok:true` 且 `checks` 里的 bbox/半径对得上 → 告诉用户完成。
4. 对不上就改计划里对应的那一行，只改一次。

## 计划命令

坐标都是毫米；草图坐标是**草图平面内**的坐标，不是世界坐标。

| 命令 | 作用 |
| --- | --- |
| `closeall` | 关掉所有打开的文档（不保存），让桌面只剩接下来要建的那一个（计划开头写它） |
| `new` | 用 gb_part 模板新建零件（一份计划只允许一次） |
| `reset` | 把当前文档清回默认三个基准面，然后可以原地重画 |
| `plane top` / `plane front` / `plane right` / `plane 基准面1` | 选中基准面（中文名、英文别名、名字片段都行） |
| `face x y z dx dy dz` | 从点 (x,y,z) 沿方向 (dx,dy,dz) 打线选面（最常用） |
| `top` | 选当前实体最高处朝上的面 |
| `sketch` | 在选中的面/基准面上开始草图 |
| `line x1 y1 z1 x2 y2 z2 [c]` | 直线 |
| `arc3 x1 y1 z1 x2 y2 z2 x3 y3 z3 [c]` | 三点圆弧：起、终、弧上一点（**不要**用圆心弧，那种弧拉伸不出来） |
| `circle x y z r [c]` | 画圆 |
| `circle-w x y z r` | 按**世界坐标**画圆，自动换算到当前草图平面（斜孔必用） |
| `rect x1 y1 x2 y2` | 矩形 |
| `edge` | 转换实体引用（引用的边自动设成构造线，不会混进轮廓） |
| `close` | 结束草图 |
| `extrude depth [flip]` | 拉伸凸台（方向错了加 flip） |
| `cut through` | 拉伸切除，完全贯穿（单方向） |
| `cut both` | 拉伸切除，完全贯穿-两侧 |
| `cut depth d` | 拉伸切除到指定深度 |
| `refplane angleDeg [base]` | 建基准面：绕基准轴（世界 Y）相对 base（默认 right，可选 front/top）转 angleDeg 度 |
| `delete 特征名` | 删一个特征 |
| `verify` | 记录 bbox、面数、圆柱半径到 checks |
| `dump` | 把每个面的平面/圆柱参数也写进 checks（调试用） |
| `focus` | 把 SolidWorks 窗口切到前台（想让用户看时用） |

## 已验证的完整例子（带 37° 斜孔的连杆）

```
closeall
new
plane top
sketch
line 5.33 40.65 0 103.64 27.76 0
arc3 103.64 27.76 0 103.64 -27.76 0 128 0 0
line 103.64 -27.76 0 5.33 -40.65 0
arc3 5.33 -40.65 0 5.33 40.65 0 -41 0 0
close
extrude 10
face 0 20 0 0 -1 0
sketch
edge
circle 0 0 0 26
circle 0 0 0 15.5
close
extrude 40
face 100 20 0 0 -1 0
sketch
edge
circle 100 0 0 8
close
cut both
refplane 37
plane 基准面1
sketch
circle-w 0 29 0 5
close
cut both
verify
```

要点：
- `face 0 20 0 0 -1 0` = 从原点正上方 20mm 往下打线，命中零件上表面（不会切到别的面）。
- 在面上画的草图，原点就是世界原点在该面上的投影，所以顶面孔直接写 `circle 0 0 0 26`、`circle 100 0 0 8`。
- 斜孔：`refplane 37` 建出绕 Y 轴转 37° 的基准面，`plane 基准面1` 选它，`circle-w` 用世界坐标定位孔心，`cut both` 两侧贯穿。
- 老套路：先 `extrude` 底板，再选顶面画环，再打孔。每一步只加一个特征。

## 常见失败码

- `no-face-under-ray`：射线点打空了。孔/面位置换了就改 `face` 的起点坐标（一般写目标面正上方 10~20mm）。
- `circle-not-created` / `line-not-created`：不在草图里，检查 `sketch` 有没有先执行。
- `cut` 失败：方向问题，`cut through` 换成 `cut both`，或计划里补 `flip`。
- `refplane-angle-not-applied`：基准面没转起来；确认 SolidWorks 版本支持绕基准轴的角度基准面，或者改 `refplane 37 front`。
- `no-solid-body`：实体还没拉伸出来，回头查 `extrude` 那一步。

## 图纸常识（做简单零件时够用）

- 圆 `Ø` 数字是直径；半径 `R` 是半径。
- 俯视图里的槽形/轮廓就是第一个拉伸草图；厚度在侧视图。
- 孔一律用 `cut both`（完全贯穿-两侧）；单向 `cut through` 只在确实需要时用。
- 对称件可以先画一半再镜像，但简单件直接整圈画更省事。
