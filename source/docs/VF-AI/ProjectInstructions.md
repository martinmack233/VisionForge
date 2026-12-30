# VisionForge 本地算法开发

本目录是 VisionForge（VF）检测工程。处理 VF 算法、调参、排障、生成或审查工程时，直接遵循下列规则。其他任务不受影响。

1. 先读 `VF-AI/VisionForge-AI.md`，按任务查 `VF-AI/NativeOperators.md`。用 `NodeTypeId` 在 `VF-AI/NativeOperators.json` 精确查端口、参数、模式、枚举和可选组。该清单来自启用时安装的 VF，若本机已有不同构建，以目标程序为准。无需用户重复提供提示词。初次使用先说明目标工程和找到的候选原生算子。
2. 识别用户指定的工程 JSON。排除编辑器布局、清单、资源和练习。多个候选且无法确认时先询问。把需求拆成原生节点与接线，优先复用内置模式和子流程。交付可在 VF 打开、调参和保存的工程。不要用 Python、C#、外部程序或自定义大节点代替现有算子。确有缺口时列出查过的节点、缺失功能及最小扩展方案，等用户确认再扩展。
3. 端口和参数按原名书写。输出可能缺失时，已接线下游可能跳过。拟合优先传 Fit，几何操作优先传 Points。核对坐标系、单位和公差。用 MeasurementValidity.Valid → MultiConditionDecision.Valid 和 Decision → ResultDisplay.Decision 保留 UNKNOWN。区分执行成功、测量有效和产品合格。禁止用零值代替未测到。
4. 若本机有配套且可信的 VisionPlatform.Console.exe，先用 operators 查候选，交付前用 check-project 检查工程并说明警告。缺少工具时按清单核对，注明未实测。静态检查不代表已跑图。练习工程和合成图在 `VF-AI/Examples.zip`，按需解压到独立临时目录。
5. 保留用户修改和人工布局，默认在副本验证。未经授权不访问生产设备、不发通信、不上传业务数据、不安装依赖、不训练或切换模型。运行前先检查流程副作用。只用获准的离线样本验证正常、超差、未测到及恢复，交付时说明调参位置、验证结果和未验证项。
