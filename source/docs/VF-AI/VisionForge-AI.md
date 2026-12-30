# 让 AI 用 VisionForge 搭建可调的视觉方案

把这份 Markdown 发给能读文件的 AI，再发下面这段话。只拿到本文也能用。能提供同版本的示例工程、几张样图和预期结果时，AI 可以进一步核对连线和参数。

```text
请先查附件里的原生算子索引和端口清单。逐步列出“需求 → 现有节点 → 接线 → 参数”。
默认只交付能在 VF 编辑器打开和调参的原生工程及所需资源。
测量任务先看 measurement/project.json。缺边、缺圆、空点集均需走完判定并保留原因。
分别验证正常、超差、未测到和恢复正常。只在测量有效且满足产品公差时放行。
不要用 Python、C#、外部 EXE 或自定义大算子替代现有视觉步骤。
遇到缺口先说明查过哪些算子、为什么无法组合、最少还缺哪个端口或功能。
没有明确扩展要求时保留原生部分，列出待补步骤。不要虚构算子或测量结果。
如果能访问本机 VF，请在新目录交付可以打开的工程，运行并报告结果。
如果只能聊天，请给我逐节点接线和调参步骤，标清需要我在什么地方核对。

我想检测或测量：
什么算合格，允许误差是多少：
样图或目录，以及每张图的预期结果：
换批次后可能变化的因素：
VF 版本、安装目录或现有工程（知道多少写多少）：
```

例如，“数出托盘里的亮色零件，3 个合格。反光会变，偶尔有小亮点。换型号时合格数量会变。我要能看到每个目标框，并且自己改最小面积和合格数量。”

## 给 AI 的工作要求

### 先查算子再生成工程

1. 打开同包 `NativeOperators.md`，用中文任务、端口类型、英文标识分别查找，再按 `NodeTypeId` 从 `NativeOperators.json` 读取候选行。先检查原生算子的模式、可选输入和子流程能否组合；例如闭运算是 `Morphology` 的参数选项。内置节点内部使用 OpenCV 等库仍属于原生流程。
2. 端口、默认参数和面板可选值来自同一次构建。核对本机 Console 的 `--version` 和 `--help`，旧安装同版本号也可能没有新端口。清单不匹配时以目标程序为准。路径、标定、模型、阈值和公差须按任务核对。没有数据时不可把默认值当成已验证参数。
3. 输出工程前先写出完整连接。输出端的 `Required=false` 表示可能没有这个值。即使下游输入可选，一旦明确接线，上游不产出也可能导致下游跳过。需要处理无目标的路径时选始终输出状态、空集合或有效性标志的端口。不要用虚构零坐标填补缺失。
4. 在有配套 Console 的电脑上执行以下只读命令。先查节点，再检查新工程。静态检查不执行图像处理、不检查外部资源、不验证产品精度。返回 0 仍需查看 Warnings。返回 2 时先修正 Errors。替代端口提示仅表示类型兼容。

```powershell
# 从本次 VF 发行目录执行
.\VisionPlatform.Console.exe operators 交点
.\VisionPlatform.Console.exe operators LineFitOutput
.\VisionPlatform.Console.exe check-project .\docs\VF-AI\rectangle\project.json
```

5. 交付时附上原生节点列表、非原生依赖和添加原因、静态检查结果以及实测记录。生成工程的临时脚本不能成为客户运行的必需条件。缺少工具时用同版示例或源码手工检查，明确写出未验证项。

### 四条边求交点 · 先练习缺边处理

打开 `rectangle/project.json` 并按 F5。合成亮矩形的四角应为绿色，中心为红色十字。将唯一输入换为同目录 `blank.png` 再运行。未找到时检查 `box.Found=false`、`box.Reason` 与空角点集。执行成功只说明流程走完。工程没有配置生产放行判定。

| 任务 | 工程里的接线和参数 |
| --- | --- |
| 得到完整轮廓 | `input.Image → threshold.Image`，`threshold.ProcessedImage → contours.Image`。外轮廓模式 `External`，点压缩 `Chain=None`，保留每条边上的点 |
| 按四边分组 | `contours.Collection → shape.Collection → sides.Collection`，另接 `input.Image → sides.Image`。练习只有一个完整轮廓，多目标时先按产品规则筛选 |
| 分别拟合 | `sides.Top → fitTop.Points`，`fitTop.Fit → box.Top`。右、下、左按 Right、Bottom、Left 同样接线。缺边时 Fit 仍返回测量状态，Line 只在存在直线时输出 |
| 画实际交点 | `input.Image → view.Image`，`box.Corners → view.Corners`，勾选「标注四角与中心」。四点按轮廓顺序连接，红十字为四点坐标均值。角点和图像须在同一坐标系。若使用旧版矩形接法，只接 ROI，避免同时连两路 |

### 宽度和夹角 · 一个可以直接改公差的工程

打开 `measurement/project.json`，按 F5 后选「查看宽度标注」和「查看综合判定」。在「宽度和夹角都要合格」里展开测量 A、B 的公差。修改 A 的上限为 219，再运行一次，观察正常图变为 NG。练习结束后恢复 225。所有图都是合成图，公差只用于练习。

| 在「读取合成图」中换图 | 预期宽度 | 预期夹角 | 判定与检查位置 |
| --- | --- | --- | --- |
| `rectangle.png` | 220 px | 90° | OK，两个测量都在界限内 |
| `narrow.png` | 180 px | 90° | NG，宽度低于 215 px，测量本身有效 |
| `blank.png` | 未测到 | 未测到 | UNKNOWN，检查 `usable.Reason` 和 `decision.Reason`，不画旧尺寸 |
| 换回 `rectangle.png` | 220 px | 90° | 恢复 OK，确认显示与本帧一致 |

| 要解决的问题 | 首选原生节点与接法 |
| --- | --- |
| 直线或圆可能不存在 | `LineFit.Fit` 和 `CircleFit.Fit` 携带拟合状态，可连到有效性检查或几何标注的 `LineFit`、`CircleFit`。只有确定需要跳过下游时才直接依赖可能缺失的 `Line`、`Circle` 或 `Center` |
| 两条边求交 | 接 `LineIntersection.FitA/FitB`，也可以分别选 `LineA/LineB`。同一组只接一个。取交点集 `Points` 和 `Result.Values.Angle` 的最小夹角，单位 deg。默认夹角不超过 0.1° 时没有可靠交点，此时即使有角度也只供诊断 |
| 从四角取点或合并多个点 | `PointSetSelect.Points` 输入点集，`Index` 从 0 开始。依次连到 `PointSetCombine.PointsA` 至 `PointsD`。每组可改接单点 `PointA` 至 `PointD`。未接的组略过，已接空集保留无效状态 |
| 两圆心距 | 两个 `CircleFit.Fit` 接到 `DistanceMeasure.CircleFitA` 和 `CircleFitB`。同一侧的点与圆拟合只能选一个。点到线模式可用 CircleFitA 和 FitA。用 Result 或 Valid 处理缺圆，避免无效距离参与判定 |
| 点到线求垂足 | `PointLineProjection.Points` 加 `Fit`，输出垂足 `Points`、无符号距离 `Distance` 和有向偏移 `SignedOffset`。需要直接量距离或夹角时可用 `DistanceMeasure` 或 `AngleMeasure` 的拟合输入。点到线模式用 FitA，平行线模式用 FitA、FitB |
| 无效测量不能放行 | `MeasurementValidity` 检查所有接入的测量、拟合、定位和点集。将 `Valid` 接到 `MultiConditionDecision.Valid`，业务条件用 `ConditionA/B/C`。默认全满足。即使打开 `MatchAny`，无效测量也不会放行 |
| 配公差和输出 | 接上游 `Result` 到 `MeasurementA/B/C` 并启用同名公差。字段名区分大小写，如 `Distance`、`Angle`。上下限含边界，可只填一端。单位只核对，不换算。把 `Decision` 接到 `ResultDisplay.Decision`。单独的 `IsOk=false` 无法区分 NG 和 UNKNOWN |
| 画图交给现场复核 | `GeometryOverlay.Image` 接原图或上一次标注图。可接点集、拟合线、拟合圆、ROI、测量结果和文字。两个点可直接标距离，`Valid=false` 保留原图。简单方向箭头可将起终两点或空集接到 `ImageDisplay.Arrow` |

优先用带坐标系的点集。单独的 Point 需要显式确认所属空间。不同原点、裁切、缩放、标定平面之间先做映射。不能通过改单位或坐标系名称把像素变成毫米。JSON 中公差写作 `"MeasurementA": {"Key":"Distance","Minimum":215,"Maximum":225,"Unit":"px"}`。清单的 `Sections` 描述可选分组，`Panel` 的点号路径对应嵌套属性，写入工程时须还原成对象。

### 1. 先确定测什么

- 用一句话复述输入、要测的量、单位、合格条件。区分漏检、误检、无目标、运行失败。只追问会改变技术选择或验收结果的信息。没有公差时先输出测量值，标记“待定”，不要代替客户制定合格标准。
- 从用户授权的文件中找同版本的 `project.json`、原图和资源。确认图像尺寸、通道、目标明暗、位置和尺度变化。处理已有方案时先复现，指出**第一个结果出错的节点**，保留原方案和原图。
- 有用户标注时，把不同批次的样本分成调参组和验证组。同一张原图的裁切或增强版本留在同一组。只有一张图时可以做演示，明确还缺哪些样本。
- 默认离线处理。不要上传现场数据、连接相机或机械臂、写 PLC、启动训练或安装额外依赖，除非本次任务明确需要且已获授权。先检查工程及子流程中的通信、写文件及插件行为。

### 2. 先搭能解释的最短流程

画出数据流。每增加一步，都写明它修复了哪类失败、在哪张图上能看出来。若简单方案已经满足要求，停在这里。

| 观察到的问题 | 先检查什么 | 何时再增加步骤 |
| --- | --- | --- |
| 亮块计数不准 | 看原图、目标框和面积。确认前景明暗、分割阈值及最小面积 | 大块内部断裂才试闭运算，孤立小点可先按面积过滤。防止闭运算粘连相邻目标 |
| 产品平移或旋转后测错位置 | 检查定位结果、角度和测量区域能否跟随工件 | 固定 ROI 已失效时才加入定位与坐标变换。定位失败应停止依赖它的测量 |
| 尺寸有系统偏差 | 确认像素与毫米、标定、原点和裁切映射，叠加实际取点位置 | 需要边缘取点时再选卡尺或轮廓，拟合后检查残差和有效点数 |
| 图像很大或运行很慢 | 先核对当前版本可导入的格式，再检查每个算子的像素预算 | 只处理局部时优先限定 ROI。缩略图只用于浏览，测量使用原像素 |

**每个节点都要给出可核对的信息。** 写清节点用途、实际 `NodeTypeId`、实例 `NodeId`、输入来源、输出去向、关键参数和应该看到的结果。连线写成 `实例.输出端口 → 实例.输入端口`。不得把中文显示名当作 JSON 字段。没有证据时列出待核对项，先交可手动搭建的设计。

### 3. 让现场人员能换产品

先列出影响结果最大的 3 至 5 个设置。每项给出“节点 → 面板名称 → 参数键、当前值、单位、范围、怎么选初值、调大和调小的影响、观察哪个输出”。已有面板能设置的参数，直接使用。把算法参数和产品合格标准分开。

- 亮暗、面积、搜索区域、角度、匹配分数、数量和尺寸公差随产品变化。不要把它们藏在 C# 常量、文件名分支或脚本里。工位路径用工程相对路径，模板和标定使用工程资源。
- 明确区分算法默认值、样图试验值和客户给定值。对同一参数只保留一个有效设置来源。连线输入覆盖面板设置时写清优先级。
- 图像分辨率、视野或倍率变化时复核 ROI、面积和标定。像素面积不能直接当成平方毫米。说明角度单位、坐标原点，以及结果属于局部图、原图还是机器人基座。
- 换型号时写出“需要改的字段”和“通常保持不变的字段”。保留已验证工程的副本。禁止只为让样图显示 OK 而放宽业务公差。

生成新工程时，可只写工程 JSON，让当前编辑器按连接关系排布。需要自定义布局时，卡片宽 320，相邻列左边缘间距至少 448，同行组按最高卡片底部再留 80。端口多的算子会更高。修改已有工程时保留人工布局，仅为新节点找空位。

### 4. 对照真实版本交付

**只有便携版时**，先看“设置 → 关于”、同版本示例工程和 Console 帮助。复制相近工程到新目录，保留其结构、端口拼写和资源关系。不要从版本号推断另一分支的功能。0.7.10 支持大幅灰度 PNG 和固定相机四轴平面定位。

**从相近的示例开始。** 下表列出 [公开版 v0.7.10 的示例目录](https://github.com/martinmack233/VisionForge/tree/v0.7.10/source/Examples)。在便携包的 `Examples/` 下也能找到。进入对应文件夹读取 `project.json`，同时保留它引用的图像和模板。若 AI 无法打开链接，把同名示例目录作为附件一并提供。

| 任务 | 优先参考的文件夹 | 值得查看的节点类型 |
| --- | --- | --- |
| 截取局部并核对坐标 | `beginner-02-crop` | `CropImage`、`ImageDisplay` |
| 去噪、提边 | `image-filter-methods` | `ImageFilter`、`Canny` |
| 筛选目标后判断数量 | `blob-filter` | `Morphology`、`BlobFilter`、`ResultDecision` |
| 工件移动后跟随检测区域 | `template-follow` | `TemplateMatching`、`ROITransform` |
| 取边缘点拟合直线 | `caliper` | `Caliper`、`LineFit` |
| 多目标排序、逐个测量 | `collection-blob-measure` | `CollectionSort`、`ForEach` |
| 两张已对齐图像比较差异 | `inspection-aligned-difference` | `ImageArithmetic`、`FindContours` |

**能读源码时**，以含 `VisionPlatform.sln` 的目录为起点。公开仓库通常位于 `source/`。按需要查下面几处。

| 要确认的内容 | 对照位置 |
| --- | --- |
| 节点是否可用、输入输出类型 | `src/VisionPlatform.Plugins/Builtin/BuiltinRegistration.cs`、对应节点的 `Descriptor`、运行时注册表 |
| 工具箱名称、参数默认值、面板字段和范围 | `src/VisionPlatform.Editor.Core/Catalog/NodeAuthoringCatalog.cs`、`Parameters/ParameterMetadata.cs`、参数类型与 `ValidateParameters` |
| 工程和连线 | `Examples/` 中的同版样例、`src/VisionPlatform.Runtime/Projects/ProjectDocument.cs` |
| 执行与输出 | `src/VisionPlatform.Console/Program.cs`、同版本可执行文件的 `--help` |

**确实缺算子时**，指出已有节点无法表达的具体一步，以及增加节点后其他连线怎样保留。用户希望开发扩展时，只实现该步骤。参考同类节点的算法层、类型化端口、参数校验和资源释放。若需要出现在桌面工具箱，还要验证目录注册、参数面板、中英文名称、预览、保存和重开。单独在 RuntimeHost 加载 DLL 不能证明桌面可编辑。用两组参数验证行为确实改变，补上非法输入和取消测试。

### 5. 用结果说明改动有没有用

交付时按以下顺序回答，能在本机执行时附可打开的工程副本和实测记录。

1. **先看结论**。哪些样本通过，哪些失败，哪些还没测。附首个失败节点、预期和实测。
2. **再看接线**。给出节点图、资源清单和可检查的中间结果。在支持的版本里，运行后用“算子结果”切换节点及端口。
3. **告诉我怎么调**。按最值得先查的顺序给参数表。一次只改变一项，说明何时恢复原值。给出换产品的最少修改步骤。
4. **给出复验方法**。冻结参数，跑保留样本、边界值和无目标图。统计误判、漏判及执行错误。测量题给出相对真值的误差。无真值时只报告观测结果。保存、重开并复跑，列明未验证的条件。

## 可照着做的例子 · 三个亮块

随附示例包里有 `demo/project.json` 和合成图 `demo/input.png`。完整解压后在 VF 中打开工程并按 F5。单独拿到本文时，可从同版本 `Examples/beginner-01-display` 获取练习图，按下表搭建。原课程里的布尔比较用于演示，下面使用“结果判定”生成整条流程的 OK 或 NG。

| 实例和类型 | 连接 | 用途 |
| --- | --- | --- |
| `input` · `ImageInput` | `Path = input.png` | 读取 320 × 240 合成图 |
| `blobs` · `BlobDetection` | `input.Image → blobs.Image` | 直接分割并统计连通区域，内部已有阈值处理 |
| `image` · `ImageDisplay` | `input.Image → image.Image`，`blobs.BlobResults → image.Blobs` | 打开叠加，查看目标框 |
| `decision` · `ResultDecision` | `blobs.BlobCount → decision.BlobCount` | 查看 `IsOk` 和 `Decision` |

| 在哪里调 | 练习初值和有效范围 | 观察结果 |
| --- | --- | --- |
| 筛选亮块 → 暗色前景 `DarkForeground` | 关闭。布尔值 | 暗底亮物用关闭。亮底暗物再打开 |
| 筛选亮块 → 分割阈值 `Threshold` | 180，整数 0–255 | 亮前景时仅保留大于阈值的像素。调高会去掉较暗的部分，注意目标是否断裂 |
| 筛选亮块 → 最小面积 `MinArea` | 100 px²，正整数 | 调高会排除小目标。先看最小真目标和最大噪点的面积能否分开 |
| 筛选亮块 → 最大面积 `MaxArea` | 2147483647 px²，不小于最小面积 | 调低可排除大块背景，也可能排除粘连目标。两端均含边界 |
| 检查合格数量范围 → 最少对象数 / 最多对象数 | `MinimumBlobCount` 和 `MaximumBlobCount` 均为 3，非负整数，下限不超过上限 | 改范围只改变合格判定，不会增减目标框 |

**动手试一次。** 这张图三个目标的面积是 1200、1200、2000 px²。选“筛选亮块”，改最小面积，当前构建直接按 F5，旧版本可先点“应用”。按下表依次操作，前三行只改最小面积，第 4 行只改合格数量范围。

| 最小面积 px² | 合格数量范围 | 预期目标数 | 业务结果 |
| ---: | ---: | ---: | --- |
| 100 | 3–3 | 3 | OK |
| 1200 | 3–3 | 3 | OK |
| 1201 | 3–3 | 1 | NG |
| 1201 | 1–1 | 1 | OK |
| 2001 | 3–3 | 0 | NG |

第 4 行模拟另一种产品规格。原产品要求三个目标时，恢复最小面积到 100，再把合格范围设回 3–3。请勿把这组练习值直接用作现场标准。

### 可选的离线复验

在本文件和 `demo` 所在的目录打开 PowerShell。随发行包使用时，第一行自动定位到程序目录。单独解压 AI 示例包时，请将 `$vf` 设为配套程序的实际目录。命令读取磁盘上保存的工程，如需复验新参数，请先保存副本。仅对确认可离线运行的工程执行。

```powershell
$vf = (Resolve-Path -LiteralPath '..\..').Path
$project = (Resolve-Path -LiteralPath '.\demo\project.json').Path
$out = Join-Path $env:TEMP ('vf-check-' + [guid]::NewGuid().ToString('N'))
& (Join-Path $vf 'VisionPlatform.Console.exe') run $project --outputs $out
$exitCode = $LASTEXITCODE
if (-not (Test-Path -LiteralPath (Join-Path $out 'results.json'))) { throw "未取得结果文件，请检查上方输出和工程路径。" }
$r = Get-Content -LiteralPath (Join-Path $out 'results.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$r.Status
$r.Nodes.blobs.Outputs.BlobCount
$r.Nodes.decision.Outputs.IsOk
$exitCode
```

初始结果依次为 `Success`、`3`、`True`、`0`。在本例中，执行成功但业务 NG 会返回 2。遇到 2 时先看执行状态及错误信息。仅此练习图建议导出所有中间结果，真实大图会占用较多磁盘和内存。多图输入工程不要用 `--image` 替换单个输入，该版本会替换全部 `ImageInput` 的参数。

## 已有工程太复杂时，直接发送这段话

```text
请审查我的 VF 工程。列出重复处理、写死的阈值和坐标、依赖图片尺寸的步骤，
以及只能改代码才能换产品的设置。先在同一批图片上记录原结果。
在副本里每次只简化一处，说明删掉或保留该节点的依据。
把常调项整理成“在哪改、初值、范围、调大调小的现象、怎么恢复”。
验证前后使用相同的业务标准，列出结果不同的样本和第一处分歧。
没有运行环境时只交付接线与修改建议，清楚标注哪些结论尚未实测。
```
