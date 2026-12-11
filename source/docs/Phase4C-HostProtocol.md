# 第四阶段 C：独立 RuntimeHost 与 TCP 协议

RuntimeHost 为独立 .NET 8 Console 程序，不引用 WPF/Nodify；Hosting 库仅依赖 Contracts、原 Runtime 和既有 Communication。所有算法仍由原 `RuntimeExecutor` 调用，`ProjectStore` 校验 Schema1、连接、参数、插件版本、算法版本和模板资源。没有第二套执行引擎。

## 启动与独立运行

```powershell
VisionPlatform.RuntimeHost.exe --address 127.0.0.1 --port 8766
VisionPlatform.RuntimeHost.exe --project Examples/runtime-host/project.json --once
VisionPlatform.RuntimeHost.exe --project project.json --once --target blob --timeout 60000
```

`--once` 是明确的执行动作，运行完成输出结构化真实结果后退出。普通服务器启动不加载或运行工程，客户端必须显式 `load` 和 `run`。`--project` 仅与 `--once` 配合；不在服务启动/工程加载时采集、推理或发送通信数据。Ctrl+C 停止服务，取消并等待活动任务、释放会话。

默认仅Loopback。监听非Loopback地址必须显式提供 `--allow-lan`；不自动配置防火墙、不监听公网。第一版无认证/TLS，仅适用于可信本机或主动配置的可信局域网，不能视为公网服务或插件沙箱。

## 可信算法插件

```powershell
VisionPlatform.RuntimeHost.exe --plugin C:/absolute/path/HostingFixturePlugin.dll --project plugin-project.json --once
```

只在启动时接受显式绝对 DLL 路径，交给现有 `NodeRegistry.Discover` 发现 public 无参算法节点；版本契约与主程序必须一致。不会扫描用户目录自动执行未知 DLL，不热加载或卸载。插件是受信任的进程内代码；本批提供 `tools/HostingFixturePlugin`，真实加载 `HostingFixtureEcho` 节点输出42进行验证。该固定测试节点不是视觉算法结果或生产示例，不进入默认内置注册表。第三方插件须独立审核来源、依赖及许可。

## 协议 v1

使用既有 `FrameCodec` / `FramedMessageReader`：4字节无符号**大端字节长度**，后接UTF8 JSON。长度不包含前缀。请求/响应上限1MiB；未知版本、畸形JSON、未知字段、超限报明确错误。帧拆包和粘包可正确读取；不是逐TCP包或按字符串长度分割。

```json
{"ProtocolVersion":1,"RequestId":"unique-1","Operation":"load","Payload":{"ProjectPath":"C:/projects/inspection/project.json"}}
```

```json
{"ProtocolVersion":1,"RequestId":"unique-1","Success":true,"ErrorCode":"","Message":"Project validated; no algorithm has executed.","Payload":{"ProjectId":"...","ProjectName":"...","SchemaVersion":1,"NodeCount":6,"SessionId":"..."}}
```

字段使用PascalCase；RequestId为1..64个非控制字符。客户端每个新命令使用新ID。最近128个成功变更命令（load/run/cancel/close）缓存原响应：同ID及相同Operation/Payload重放原响应，避免丢失响应后的立即重试重复执行通信；冲突内容拒绝 `INVALID_REQUEST`。缓存有界并非持久 exactly-once 保证；窗口外或重连后不得自动重试有副作用的运行。官方示例客户端不自动重试。

| Operation | Payload | 行为 |
|---|---|---|
| load | ProjectPath | 完整校验后替换工程/服务；成功清除旧结果；加载失败保留原工程身份，不执行任何算法 |
| run | 可空；TargetNodeId可选，TimeoutMilliseconds默认60000 | 立即返回 `{RunId,SessionId}`，后台调用原Executor；Target只执行其祖先与本节点 |
| status | 无执行时可空；有当前执行必须RunId | 当前状态及取消请求标志、工程名、错误 |
| result | RunId | 当前完成执行的数据快照；运行中NOT_READY；旧/错误ID RUN_NOT_FOUND |
| cancel | RunId | 请求合作取消；返回时可能仍Running，不能假装已经释放native资源 |
| close | 可空 | 取消、等待、释放结果及服务，返回Closed后关闭当前连接；不停止整个监听程序 |

服务器每个连接独立工程/执行会话，默认最多8个连接，每连接同一时间只执行一个图。运行中另一个load/run返回BUSY。Host接受时分配的RunId与原引擎生成的EngineRunId明确分开；两者均可在最终结果中查看。新run立即使旧run结果失效，旧ID不可取回旧缓存。读取超时默认30秒、写入5秒，均可经库选项设置；.NET测试/应用客户端默认每次连接/命令10秒超时，可在构造时配置。读写中断后客户端关闭失去帧同步的连接，不自动重试。畸形UTF8返回INVALID_REQUEST后关闭会话。

状态为 Empty / Ready / Running / Completed / Failed / Cancelled / Closed。用户取消、执行超时、断线和服务关闭均取消原执行token，并等待当前执行完成后释放会话服务。OCR等native同步调用不能立即抢占；状态在实际完成前保持Running，关闭也会等待，不宣称硬截止时间。持续相机和TCP/串口属于项目会话，跨run保持状态，load/close/断线后关闭。

错误码：INVALID_REQUEST、UNSUPPORTED_VERSION、UNKNOWN_OPERATION、BUSY、NOT_LOADED、PROJECT_INVALID、RUN_NOT_FOUND、NOT_READY、RESULT_TOO_LARGE、CANCELLED、INTERNAL_ERROR。节点Failed/Skipped/Cancelled状态来自原Runtime，检测NG与算法执行失败应由调用者分别读取，不能混为一项。

## 结果与内存

`result.Payload` 为 `HostResultSnapshot`，包含RunId、EngineRunId、原Status/Success/ExecutionMilliseconds/ErrorMessage，以及各节点状态/SkipReason/耗时/错误和Outputs。输出采用 `{Type,Value,Truncated}`，支持数值、Boolean、字符串、图像元数据、Blob几何、检测判定、模板姿态、几何测量、OCR/码/YOLO结果及采集FrameInfo。FrameInfo保留Sequence、FrameId、Timestamp、尺寸、Stride、像素格式和有界SourceName。

图像只返回Width/Height/Stride/PixelFormat/FrameId/Timestamp/CoordinateSpace；不返回像素、裸指针、FrameHandle、Mat。TemplateModel仅返回标识和尺寸。BlobResult.PixelRuns不序列化；未知插件对象明确Supported=false，不反射属性或调用ToString。当前协议不提供图像下载或任意对象远程序列化。

字符串上限16384字符、集合通常最多1000项、Overlay最多256项（测量64项）、坐标点有界，截取标记Truncated。完整投影最多保留700000字节，wire仍限制1MiB；超限结果返回RESULT_TOO_LARGE，不截断成无效JSON。Host在投影后立即Dispose原RunResult释放图像，只保留数据快照；原相机会话可以保持下一帧索引，但不能持有消费者已经释放的帧。

## 外部客户端

```powershell
python tools/runtimehost_client.py --host 127.0.0.1 --port 8766 --project C:/projects/inspection/project.json
python tools/runtimehost_client.py --project C:/projects/inspection/project.json --target blob
python tools/runtimehost_client.py --project C:/projects/slow/project.json --cancel-after-ms 100
```

客户端仅用Python标准库。依次load→run→轮询status→result→close，输出实际JSON；无自动发送检测字段、无硬编码OK/NG、无自动重试。图像与算法/模型路径按主机文件系统解析，路径必须为主机可读的可信工程。端口超时或异常退出会关闭连接，服务器随后取消并回收。

自动化测试在 `VisionPlatform.Hosting.Tests`：真实TCP分片/粘包、协议与预算、真实旧Schema图像/Blob流程、独立结果一致性、目标节点执行、忙状态、真实取消/超时/断线清理、每连接隔离、真实可信插件DLL加载、未知对象防反射、Blob像素排除与端口占用。无真实工业相机或外部产线硬件验证。

## 本轮实际验证记录

2026-11-12，`dotnet test tests/VisionPlatform.Hosting.Tests -c Release` **19/19通过，无跳过**。除正常生命周期，还实际验证了UTF8无效帧错误、客户端自身超时/取消，以及插件清理抛异常时仍取消引擎、释放图像并关闭连接。构建0警告0错误。原始TRX：test-results/phase4c/development-host/phase4c-host.trx。

独立exe以`--once`执行原BlobFilter示例；另启动真实Loopback服务，由Python标准库客户端执行相同图，节点状态、检测字段和图像元数据一致（各次新FrameId/InspectionId、时间戳与耗时按预期不同）。真实`--plugin`加载独立HostingFixturePlugin.dll亦成功。证据：test-results/phase4c/host-external/summary.json和原始stdout/stderr。外部TCP进程在客户端close后由测试脚本结束；服务本身的StopAsync和活动任务取消/资源释放由实际socket自动化测试验证，不将强制结束监听进程宣称为优雅停止验收。
