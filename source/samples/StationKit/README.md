# 上位机接入与现场验收

## 先验证交付包

1. 把整个文件夹解压在 Windows x64 本机短路径下，保留 `Runtime`、`Project` 和 `station.json` 的相对位置。把旧定位工程的运行库留在原目录。
2. 双击 `StationTest.exe`。选与当前产品同标定尺度、标志齐全的标准图预热。就绪后换一张图检测，核对判定、位置和帧号。测试窗口与生产客户端使用同一套传帧接口。
3. 给上位机接入 `CuttingWorker.exe`。无参数启动它会等待上位机命令，直接双击这个程序看不到检测界面。每工位一份常驻子进程。上位机不需要链接 VisionPlatform 的旧 DLL，也不需要 VF 源码或安装全局 .NET。
4. 切换产品、关机或异常时释放工位。超时、断流、帧号不符和无判定都不得当作 OK。重新加载后必须重新预热。未经人工确认不要自动重发工件。

## 前端选哪一种

| 环境 | 入口 |
| --- | --- |
| .NET 10 x64 | 只引用根目录的 `VisionForge.SDK.dll`。如需图形控件，再引用 `VisionForge.Viewer.dll`。见 `Examples/Wpf`、`Examples/WinForms` |
| 其他 .NET 版本或现有定位程序 | 启动独立子进程，按下文发送 UTF-8 命令和共享内存名称。保留原程序的依赖版本 |
| 原生 C++ | 见 `Examples/Cpp/Station.cpp`，在 VS x64 开发者命令行按文件头说明编译 |
| Python | 见 `Examples/Python/Station.py`，仅依赖 Windows 版 Python 标准库 |

### C# 最小调用

```csharp
using VisionForge.SDK;

await using var vf = new StationClient();
vf.StateChanged += state => Console.WriteLine(state);
vf.WarmUpProgress += n => Console.WriteLine($"预热 {n}");
// reference 和 part 来自上位机各自持有的像素 Buffer，示例为 Mono8
var standard = new CameraFrame(reference, refWidth, refHeight, refStride);
var report = await vf.InitializePackageAsync(packageDirectory, standard, ct);

// 每件调用一次，在后台处理。每次从相机读取实际宽高与每行字节数。
var frame = new CameraFrame(part, width, height, stride);
var result = await vf.InspectAsync(sequence, frame, ct);
if (result.Sequence != sequence || !result.Success)
    throw new InvalidOperationException(result.Error ?? "本帧执行失败");

// 可选的具名字段。新增字段无需改动这段遍历代码。
if (result.Outputs != null)
    foreach (var (key, field) in result.Outputs)
        Console.WriteLine($"{key} = {(field.Valid ? field.FormatValue() : field.Reason)}");

// 有放行要求的工位只接受明确判定。纯读码时改为核对下文的读码状态。
if (result.IsOk == null) throw new InvalidOperationException(result.Reason ?? "无有效判定");
Console.WriteLine(result.Status);
```

相机回调返回即复用 Buffer 时，应持有像素租约或先复制到自有内存。直到调用结束前不得修改像素。SDK 接受一帧检测和一帧准备，第三帧会明确报忙。用工件编号关联结果，按顺序触发，勿在 UI 或 SDK 回调线程等待。状态事件在后台触发，更新 UI 时请切回界面线程。

单次试跑用 `TestAsync`，节拍验证用 `BenchmarkAsync`。它们不会写入 `GetResult()` 的生产结果。建议在切到生产前完成测试。控件通过 `ShowFrame(frame, sequence)` 与 `TryShowResult(result)` 关联当前图像，显示期间保持像素有效。清空后等待 `PreviewReady` 再复用外部缓冲。

## 可选返回字段

保留当前传帧方法和工件编号。启用具名字段时，整包使用配套的 SDK 和进程。旧 .NET 客户端若严格反序列化 station.json，需要更新引用或替换可兼容的同名 DLL。未启用的包没有 Outputs 和 ReleaseId。

- `station.json` 中的 `Outputs` 是字段定义数组，包含来源节点、端口、字段名、类型和单位。结果中的 `Outputs` 是按字段名取值的对象。字段名区分大小写。应核对结果的 `ReleaseId` 与加载的版本一致。
- 0.7.6 新增 `AffectsDecision`。为 false 时该字段仅提供数据。缺省或为 true 时，字段无效会将 OK 改为 UNKNOWN，NG 保留。新包使用配套 SDK，严格解析 JSON 的客户端需接受该可选属性。
- 对每个字段检查 `Valid`。无效时 `Value=null`，详见 `Reason`。零、false 都可能是有效值。`FormatValue()` 仅用于摘要显示，计算请读取原始值。
- 只取数据的工程允许 `Success=true`、`IsOk=null`、`Status=UNKNOWN`。此时检查业务字段，不能把无判定解释为 OK。运行异常、超时或帧号不符时丢弃本次数据。

以下示例在核对帧号和执行成功后使用。根据工位选择对应分支。

```csharp
// 孔距，单位为像素
if (result.Outputs?.TryGetValue("holeDistance", out var distance) == true &&
    distance is { Valid: true, Type: "Number", Unit: "px", Value: { } number })
    Console.WriteLine(number.GetDouble());

// 纯读码，未读到时清空本帧文本
string? serial = null;
if (result.Outputs is { } fields &&
    fields.TryGetValue("readOk", out var read) && read.Valid && read.Value?.GetBoolean() == true &&
    fields.TryGetValue("serialNumber", out var code) && code.Valid)
    serial = code.Value?.GetString();
```

Python 和 C++ 进程客户端继续原样传递整份 station.json。Python 示例的 inspect 返回值可直接读取 `result["Outputs"]["serialNumber"]`。有字段白名单的客户端需接受新增属性。

## 进程协议 VFStation1

启动包根目录的 `CuttingWorker.exe`，重定向标准输入、输出、错误。标准输入输出每行一个 UTF-8 JSON 对象，不带 BOM，写完换行并刷新，标准错误单独读取。命令与应答一一对应，预热另有进度行。运行库随包提供，保留原定位程序及其 DLL。旧 `demo.exe --headless` 和 `run-buffer` 使用 VFB1 二进制流，两种协议分开使用。

1. 读包根目录的 `station.json`，作为 `Options` 对象发送 `{"Action":"load","Options":...}`。等待 `State=WarmingUp`。禁止把旧产品的参数套到新工程。
2. 用 `CreateFileMappingW(INVALID_HANDLE_VALUE, ...)` 创建本机会话内的匿名页映射。名称为 `Local\VFStation-` 加 32 个随机十六进制字符。把原始像素从偏移 0 连续写入。不要发送进程内指针、文件名、PNG 或 Base64。
3. 首次发送 `warm`，每次收到 `WarmingUp` 读取 `Completed`。仅在最终应答为 `Ready` 且 `WarmUp.Stable=true` 后开始正式生产。预热无生产判定，图像需走完关键计算路径。默认 5 次，最近 3 次内部耗时的极差不得超过中位数的 35% 或 20 ms 中的较大者。允许再试 3 次，仍不稳定会要求重新加载。该判据不是最大节拍保证。
4. 生产命令为 `inspect`。每次发送后等完整应答，再写入同一块共享内存。也可在等待期间准备另一个独立槽。名称在发送和处理期间有效。关闭输入表示正常退出。

下面是一条演示消息，宽高、行间距、帧号和映射名称都应按现场替换。预热时只把 Action 改为 warm。

```json
{"Action":"inspect","Sequence":1,"Mapping":"Local\\VFStation-1234567890abcdef1234567890abcdef","Width":16384,"Height":50000,"Stride":16384,"Format":"Mono8"}
```

- 每帧从上向下排列。单边不超过 65536，行间距为正且不超过 1 MiB。帧长等于 Stride × Height，含行尾填充不超过 1 GiB。Mono8 一像素一字节。常规项目还支持 BayerRG8、BayerGB8、RGB8、BGR8，非 Mono8 上限 1 亿像素。分段检测只接收 Mono8。
- 应答先检查 `Protocol`、`State`、`Error`，再取 `Result`。核对 Sequence、Width、Height，保留 FrameId 与 RunId。只有 Success=true 并有 IsOk 布尔值才是正式 OK/NG。无判定为 UNKNOWN，异常为 ERROR。业务 NG 仍是一次成功执行。
- 结果按原图像素坐标，原点左上，向右为 X 正向，向下为 Y 正向。Graphics 给出几何点和标签，GraphicsTruncated 表示截断。SegmentInspection 工程另有 Rms、Count、Boxes。每个 Box 的 X/Y 是中心，W/H 为尺寸，Angle 为顺时针角度。Index 从 0 起，Side 与 Zone 取自分段表，Alarm 表示越界。Count 为报警段数，同一处异常可能占多个段。
- EngineMs 是引擎执行时间。SDK 测量的 TotalMs 另含传帧、等待和结果解析，TransferMs 仅统计写共享内存的部分。直接使用协议时自行测量调用总时间。目标节拍用于统计超限次数，超时用于中断工位。
- 上位机负责相机、PLC、归档和生产计数。工位只运行审核过的计算节点，遇到动作、写盘、未支持的外部推理或未知节点会拒绝加载。虚拟相机仅允许单张循环参考图。换工程或更新资源后重新加载，不在检测期间改模板或模型。
