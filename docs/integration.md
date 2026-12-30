# 开发者接入 | Developer integration

| 入口 | 运行方式 |
|---|---|
| Console | 子进程执行已保存的工程并输出节点摘要。适合批处理或离线验证。 |
| RuntimeHost | 单次执行返回 JSON，也可作为 TCP 服务管理工程会话。 |
| .NET | 从同版本发行目录引用所需程序集和配套依赖，使用 `NodeRegistry`、`ProjectStore`、`RuntimeExecutor` 集成。 |
| 自定义节点 | 实现 `IExecutableNode`，编译 .NET 10 x64 兼容 DLL，由 RuntimeHost 使用绝对路径显式加载。 |

The bundled Windows hosts and .NET assemblies form the integration surface. Keep the executable, assemblies, and native dependencies from the same release.

## 离线命令 | Offline commands

在 PowerShell 中进入完整解压目录，使用内置且无需硬件的示例。

```powershell
$project = (Resolve-Path '.\Examples\beginner-05-loop\project.json').Path
.\VisionPlatform.Console.exe --version
.\VisionPlatform.Console.exe run $project
.\VisionPlatform.RuntimeHost.exe --project $project --once
```

Console 摘要显示节点状态和业务结果。使用 run 时，NG 或 UNKNOWN 对应退出码 2。--repeat 会累计整轮判定，最后一帧 OK 也无法抵消前面的异常。--to 用于调试局部流程。RuntimeHost 的 `--once` 将执行成功状态和业务结果分别放在 JSON 中。单次 Host 调用不会开启 TCP 监听。

For an existing packaged project, use `package-inspect` to check dependencies, then import it into a new directory with `package-import`.

```powershell
.\VisionPlatform.Console.exe package-inspect '.\ProjectPackages\beginner-05-loop.vspkg'
.\VisionPlatform.Console.exe package-import '.\ProjectPackages\beginner-05-loop.vspkg' '.\MyLoopProject'
```

## .NET 开发和自定义算子

[亮像素统计示例](../examples/dotnet-brightness/)包含 C# 源码、项目文件和可由 RuntimeHost 加载的演示工程。使用 .NET 10 SDK 编译后，从发行目录加载算子。示例只读取本地灰度图，返回亮像素数量、总像素数和占比。

RuntimeHost loads managed plugins through the `IExecutableNode` contract. Provide typed ports through `NodeDescriptor`, validate parameters, honor cancellation, and release output resources according to the runtime ownership contract. Use an explicit DLL path for trusted plugins. The loader executes plugin code in the host process, so review the code and its dependencies before loading it.

## Communication

**工程内通信**支持 TCP 客户端/服务端、串口以及 Modbus TCP/RTU。运行前在节点中配置端点、串口参数、单元地址、消息边界和超时。Modbus 可读写线圈和寄存器，解码时可指定数据类型、字节序和字序。建议先用自带的本机通信示例或 RTU 协议模拟核对配置。

**上位机工程控制**由独立 RuntimeHost 提供。每个连接管理独立会话。消息为 4 字节大端长度前缀加 UTF-8 JSON。常用操作依次为 `load`、`run`、`status`、`result`、`close`，运行中可请求 `cancel`。工程路径由 Host 本机访问，图像结果通过元数据描述。默认使用本机地址 `127.0.0.1`。部署到网络时应通过受控访问边界使用。

```powershell
.\VisionPlatform.RuntimeHost.exe --address 127.0.0.1 --port 8766
```

Workflow communication and host control are separate interfaces. Workflow nodes exchange messages with a device or service. RuntimeHost controls projects and returns structured execution results. Review each flow before running it against a production endpoint.

## 上位机内存传图 | Shared memory

如果上位机已经采集了图像，可以让工位常驻并直接接收内存帧。先在编辑器中选好输出字段和最终判定，使用标准图预热，再换图测试。下图为 160 px 双孔间距练习。用命令行也能复现三个结果。

![工位输出、预热和换图结果](../source/docs/images/Station/host-integration.png)

```powershell
$sample = '.\Samples\HostOutputs\HoleSpacing'
foreach ($image in 'good.png', 'wide.png', 'missing.png') {
    .\VisionPlatform.Console.exe run "$sample\project.json" --image "$sample\$image"
    Write-Output "$image exit=$LASTEXITCODE"
}
```

| 图片 | 孔距 | 判定 | 退出码 |
| --- | --- | --- | --- |
| good.png | 160 px | OK | 0 |
| wide.png | 约 168 px | NG | 2 |
| missing.png | 无有效孔距 | UNKNOWN | 2 |

缺孔时即使数值端口显示零，也要先检查有效位，再读取距离。工位可开启 `GuardFrames`，校验正式帧的递增序号、宽高和像素格式。默认关闭以兼容变尺寸图像。切换规格或重置序号前，重新加载并预热工位。

Check field validity and the final decision before using a measurement. Enable `GuardFrames` for fixed-size frames with increasing sequence numbers. Reload and warm up after changes to the frame specification or a sequence reset.

[上位机接入](../source/docs/上位机内存传图.md) · [工位 SDK 示例](../source/samples/StationKit/) · [双孔和读码样例](../source/samples/HostOutputs/README.md)

## YOLO

已有兼容的 ONNX 检测模型时，选择内置 ONNX CPU 后端，核对输入尺寸、类别和输出格式。该路径无需 Python。连接已有 YOLOStudio 和匹配的 Python 环境后，可进行标注、切片、训练、导出和评估。使用独立测试集核对误判与漏检，保留模型指纹和配置。

Use the built-in ONNX CPU backend for compatible local detection models without Python. Annotation, training and external inference use a separately configured environment. Review false positives and misses on independent samples before deployment.

[从零配置 YOLO](../source/docs/YOLO/从零配置YOLO.md) · [工件复查与流程回放](../source/docs/YOLO/工件复查与流程回放.md)
