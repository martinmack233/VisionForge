# VisionForge 0.7.10 · 内置算子索引

仓库快照共 142 个节点。实际使用前以目标程序导出的清单为准。

先按任务或数据类型搜索，再到 NativeOperators.json 按 NodeTypeId 查参数和端口。
问号代表可选输入或可能缺失的输出。接线时去掉问号。参数和子流程可能另有约束。


## AI 推理

- YOLO 目标检测 `YoloInference`  Image ImageFrame、ROI? RotatedRectRoi → Result YoloInferenceResult、Count Int32、Success Boolean

## ROI 工具

- ROI 跟随 `ROITransform`  Pose2D Pose2D、Image ImageFrame → ROI RotatedRectRoi
- AI目标转ROI `YoloDetectionRoi`  Result YoloInferenceResult、CoordinateTransform? CoordinateTransform2D → ROI? RotatedRectRoi、Found Boolean、Count Int32、ClassId? Int32、Label? String、Confidence? Double

## 几何测量

- 夹角测量 `AngleMeasure`  LineA? LineGeometry、LineB? LineGeometry、FitA? LineFitOutput、FitB? LineFitOutput → Result MeasurementResult、Valid Boolean、Angle Double、ErrorReason String
- 卡尺边缘测量 `Caliper`  Image ImageFrame → Points EdgePointSet、Result MeasurementResult、Valid Boolean
- 圆形边缘点提取 `CircleEdgePoints`  Image ImageFrame → Points EdgePointSet、Result MeasurementResult、Valid Boolean
- 圆形拟合 `CircleFit`  Points EdgePointSet → Result MeasurementResult、Circle? CircleGeometry、Center? Point2D、Radius Double、Diameter Double、Error Double、Valid Boolean、Fit CircleFitOutput
- 匹配中心闭合轮廓 `CloseMarkerContour`  Image ImageFrame、标志01? TemplateMatchResult、标志02? TemplateMatchResult、标志03? TemplateMatchResult、标志04? TemplateMatchResult、标志05? TemplateMatchResult、标志06? TemplateMatchResult、标志07? TemplateMatchResult、标志08? TemplateMatchResult、标志09? TemplateMatchResult、标志10? TemplateMatchResult、标志11? TemplateMatchResult、标志12? TemplateMatchResult、标志13? TemplateMatchResult、标志14? TemplateMatchResult、标志15? TemplateMatchResult、标志16? TemplateMatchResult → Result MeasurementResult、Collection VisionCollection、Centers EdgePointSet、Matches MarkerRingMatch[]、PointCount Int32、Valid Boolean
- 轮廓包围几何 `ContourEnvelope`  Collection VisionCollection、Mask? ImageFrame → Collection VisionCollection、Rectangles VisionCollection、Circles VisionCollection、Count Int32、ValidCount Int32
- 距离测量 `DistanceMeasure`  PointA? Point2D、PointB? Point2D、LineA? LineGeometry、LineB? LineGeometry、FitA? LineFitOutput、FitB? LineFitOutput、CircleFitA? CircleFitOutput、CircleFitB? CircleFitOutput → Result MeasurementResult、Valid Boolean、Distance Double、ErrorReason String
- CSV 局部弧拟合与闭合 `FitCsvContour`  Csv FileReadResult、Image? ImageFrame → Collection VisionCollection、InputPointCount Int32、FitRmsPx Double、ChordDeviationPx Double
- 直线拟合 `LineFit`  Points EdgePointSet → Result MeasurementResult、Line? LineGeometry、Angle Double、Error Double、PointCount Int32、Valid Boolean、Fit LineFitOutput
- 两直线求交 `LineIntersection`  LineA? LineGeometry、LineB? LineGeometry、FitA? LineFitOutput、FitB? LineFitOutput → Points EdgePointSet、Result MeasurementResult、Valid Boolean、ErrorReason String、Point? Point2D、X? Double、Y? Double、Angle? Double
- 测量有效性检查 `MeasurementValidity`  Measurement? MeasurementResult、LineFit? LineFitOutput、CircleFit? CircleFitOutput、MatchResult? TemplateMatchResult、MatchSuccess? Boolean、Points? EdgePointSet → Valid Boolean、Reason String
- 点到直线投影 `PointLineProjection`  Point? Point2D、Points? EdgePointSet、Line? LineGeometry、Fit? LineFitOutput → Points EdgePointSet、Result MeasurementResult、Valid Boolean、ErrorReason String、Point? Point2D、X? Double、Y? Double、Distance? Double、SignedOffset? Double
- 点集合并 `PointSetCombine`  PointA? Point2D、PointsA? EdgePointSet、PointB? Point2D、PointsB? EdgePointSet、PointC? Point2D、PointsC? EdgePointSet、PointD? Point2D、PointsD? EdgePointSet → Points EdgePointSet、Result MeasurementResult、Valid Boolean、ErrorReason String、PointCount Int32
- 点集取点 `PointSetSelect`  Points EdgePointSet → Points EdgePointSet、Result MeasurementResult、Valid Boolean、ErrorReason String、Point? Point2D、X? Double、Y? Double
- 四线求角点和矩形中心 `RectangleFromLines`  Top LineFitOutput、Right LineFitOutput、Bottom LineFitOutput、Left LineFitOutput → Corners EdgePointSet、ROI? RotatedRectRoi、Found Boolean、Reason? String、MaxRmsPx? Double
- 矩形轮廓四边分组 `RectangleSides`  Collection VisionCollection、Image ImageFrame → Top EdgePointSet、Right EdgePointSet、Bottom EdgePointSet、Left EdgePointSet、Found Boolean、Reason? String

## 图像分割

- 自适应阈值 `AdaptiveThreshold`  Image ImageFrame → BinaryImage ImageFrame
- 颜色多通道范围分割 `ColorInRange`  ColorData ColorPlaneFrame → BinaryImage ImageFrame
- Otsu 自动阈值 `OtsuThreshold`  Image ImageFrame → BinaryImage ImageFrame、CalculatedThreshold Double
- 固定阈值分割 `Threshold`  Image ImageFrame → ProcessedImage ImageFrame、ForegroundPixelCount Int32

## 图像变换

- 图像裁切 `CropImage`  Image ImageFrame、CropRectangle? RectRoi → CroppedImage ImageFrame、CoordinateTransform CoordinateTransform2D
- 对应点求仿射或透视 `EstimateTransform`  SourcePoints? EdgePointSet、TargetPoints? EdgePointSet → Transform ProjectiveTransform2D、Matrix NumericMatrix、Residual Double、PairCount Int32
- 图像翻转 `FlipImage`  Image ImageFrame → FlippedImage ImageFrame、CoordinateTransform CoordinateTransform2D
- 图像缩放 `ResizeImage`  Image ImageFrame → ResizedImage ImageFrame、CoordinateTransform CoordinateTransform2D
- 图像旋转 `RotateImage`  Image ImageFrame → RotatedImage ImageFrame、CoordinateTransform CoordinateTransform2D
- 旋转裁切 `RotatedCrop`  Image ImageFrame、ROI? RotatedRectRoi、Pose2D? Pose2D → CroppedImage ImageFrame、CoordinateTransform CoordinateTransform2D
- 构造图像变换矩阵 `TransformCreate`  Matrix? NumericMatrix、Affine? CoordinateTransform2D → Transform ProjectiveTransform2D、InverseTransform ProjectiveTransform2D、Matrix NumericMatrix
- 仿射与透视图像变换 `WarpImage`  Image ImageFrame、Transform ProjectiveTransform2D、ROI? RotatedRectRoi → TransformedImage ImageFrame、Transform ProjectiveTransform2D、InverseTransform ProjectiveTransform2D

## 图像输入

- 工业相机采集 `CameraInput`  无 → Image ImageFrame、FrameInfo CameraFrameInfo
- 生成图像 `GenerateImage`  无 → Image ImageFrame
- 图像输入 `ImageInput`  Image? ImageFrame、FilePath? String → Image ImageFrame、Width Int32、Height Int32、PixelFormat PixelFormat、Source ImageSourceInfo、SourcePath? String
- 虚拟相机采集 `VirtualCamera`  无 → Image ImageFrame、FrameInfo CameraFrameInfo

## 图像预处理

- 应用掩膜 `ApplyMask`  Image ImageFrame、Mask ImageFrame、ROI? RotatedRectRoi → ProcessedImage ImageFrame
- 局部直方图均衡化 `CLAHE`  Image ImageFrame、ROI? RectRoi → ProcessedImage ImageFrame、Statistics EnhancementStatistics
- Canny边缘 `Canny`  Image ImageFrame、ROI? RotatedRectRoi → Edges ImageFrame
- 工作颜色通道提取 `ColorChannel`  ColorData ColorPlaneFrame → ChannelImage ImageFrame
- HSV/Lab工作颜色转换 `ColorSpaceConvert`  Image ImageFrame、ROI? RotatedRectRoi → ColorData ColorPlaneFrame、Preview ImageFrame
- 灰度直方图均衡化 `EqualizeHist`  Image ImageFrame、ROI? RectRoi → ProcessedImage ImageFrame、Statistics EnhancementStatistics
- Gamma校正 `GammaCorrection`  Image ImageFrame、ROI? RotatedRectRoi → ProcessedImage ImageFrame、Statistics EnhancementStatistics
- 高斯滤波 `GaussianBlur`  Image ImageFrame、ROI? RectRoi → ProcessedImage ImageFrame
- 梯度幅值与方向 `GradientMagnitudeDirection`  GradientX FloatPlaneFrame、GradientY FloatPlaneFrame → Magnitude FloatPlaneFrame、Direction FloatPlaneFrame、Preview ImageFrame、DirectionValidMask ImageFrame、ZeroMagnitudeCount Int32
- 图像差分与算术 `ImageArithmetic`  ImageA ImageFrame、ImageB ImageFrame、ROI? RotatedRectRoi → ProcessedImage ImageFrame、ReferenceFrameId Guid
- 图像滤波 `ImageFilter`  Image ImageFrame、ROI? RotatedRectRoi → ProcessedImage? ImageFrame、NeighborhoodSum? FloatPlaneFrame
- 图像反相 `Invert`  Image ImageFrame、ROI? RotatedRectRoi → ProcessedImage ImageFrame、Statistics EnhancementStatistics
- Laplacian真实浮点导数 `Laplacian`  Image ImageFrame、ROI? RotatedRectRoi → Derivative FloatPlaneFrame、Preview ImageFrame
- 线性亮度与对比度 `LinearContrast`  Image ImageFrame、ROI? RotatedRectRoi → ProcessedImage ImageFrame、Statistics EnhancementStatistics
- 中值滤波 `MedianBlur`  Image ImageFrame → ProcessedImage ImageFrame
- 形态学处理 `Morphology`  Image ImageFrame → ProcessedImage ImageFrame
- 图像归一化 `Normalize`  Image ImageFrame、ROI? RectRoi → ProcessedImage ImageFrame、Statistics EnhancementStatistics
- 百分位对比度拉伸 `PercentileStretch`  Image ImageFrame、ROI? RotatedRectRoi → ProcessedImage ImageFrame、Statistics EnhancementStatistics
- 像素格式转换 `PixelFormatConvert`  Image ImageFrame → ConvertedImage ImageFrame、AllocatedNewBuffer Boolean
- 灰度范围拉伸 `RangeStretch`  Image ImageFrame、ROI? RotatedRectRoi → ProcessedImage ImageFrame、Statistics EnhancementStatistics
- Scharr真实浮点导数 `Scharr`  Image ImageFrame、ROI? RotatedRectRoi → Derivative FloatPlaneFrame、Preview ImageFrame
- Sobel真实浮点导数 `Sobel`  Image ImageFrame、ROI? RotatedRectRoi → Derivative FloatPlaneFrame、Preview ImageFrame

## 字符与条码

- 一维条码识别 `BarcodeReader`  Image ImageFrame、ROI? RotatedRectRoi → Result CodeReadResult、Text String、Format String、Success Boolean、Count Int32
- OCR 字符识别 `OCR`  Image ImageFrame、ROI? RotatedRectRoi → Result OcrResult、Text String、Confidence Double、Success Boolean
- 二维码识别 `QRCodeReader`  Image ImageFrame、ROI? RotatedRectRoi → Result CodeReadResult、Text String、Format String、Success Boolean、Count Int32

## 数据与文件

- 本地文件读取 `FileRead`  无 → Result FileReadResult、Text? String、Bytes? BinaryData
- 文件字段与单元格 `FileValue`  Result FileReadResult → Text? String、Number? Double、Boolean? Boolean、Bytes? BinaryData
- 生成 Excel `GenerateExcel`  OCR? OcrResult、Measurement? MeasurementResult、Decision? InspectionDecision、Collection? VisionCollection、Item? VisionItem、Text? String、Identifier? String、ImagePath? String、IsOk? Boolean → Path String、RowCount Int32、Saved Boolean、MissingFields String
- 随机数（可复现） `RandomNumber`  IterationIndex? Int32 → Value? Double、Collection VisionCollection、Count Int32、Sequence Int64
- 保存图像 `SaveImage`  Image ImageFrame → Path String、Saved Boolean

## 机器人

- ROS 2 断开机械臂会话 `Ros2Disconnect`  无 → Closed Boolean
- ROS 2 读取机械臂状态 `Ros2ReadState`  无 → State RobotState、JointState RobotJointState、ToolPose RobotToolPose、Available Boolean
- ROS 2 发布仿真候选 `Ros2SimulationCandidate`  Image ImageFrame、TargetItem? VisionItem、MetricCandidate? RobotSimulationTarget → Candidate RobotSimulationTarget、Receipt RobotSimulationReceipt、Accepted Boolean
- ROS 2 等待机械臂状态 `Ros2WaitState`  PreviousState? RobotState → State RobotState、JointState RobotJointState、ToolPose RobotToolPose、Available Boolean

## 模板匹配

- 多标志定位与轮廓闭合 `MarkerRing`  Image ImageFrame → Result MeasurementResult、Collection VisionCollection、Centers EdgePointSet、Matches MarkerRingMatch[]、PointCount Int32、Valid Boolean
- 模板匹配 `TemplateMatching`  Image ImageFrame、Template? TemplateModel、SearchROI? RectRoi、SearchAnchor? TemplateMatchResult → MatchResult TemplateMatchResult、Pose2D? Pose2D、Success Boolean

## 目标检测

- Blob 检测 `BlobDetection`  Image ImageFrame、ROI? RotatedRectRoi → BlobResults BlobResults、BlobCount Int32
- Blob 筛选 `BlobFilter`  BlobResults BlobResults → FilteredBlobs BlobResults、BlobCount Int32、FilteredMask ImageFrame、BoundingBoxes RectRoi[]、Centroids Point2D[]
- 全部轮廓形状分析 `ContourAnalysis`  Collection VisionCollection → Collection VisionCollection、ConvexHulls VisionCollection、Approximations VisionCollection、Rectangles VisionCollection、Count Int32
- 提取全部轮廓 `FindContours`  Image ImageFrame、ROI? RotatedRectRoi → Collection VisionCollection、Count Int32
- 霍夫圆检测 `HoughCircles`  Image ImageFrame、ROI? RotatedRectRoi → Collection VisionCollection、Count Int32
- 概率霍夫线段 `HoughLinesP`  Image ImageFrame、ROI? RotatedRectRoi → Collection VisionCollection、Count Int32
- 区域灰度统计 `RegionStatistics`  Image ImageFrame、Mask? ImageFrame、ROI? RotatedRectRoi → Statistics RegionStatistics、Valid Boolean、PixelCount Int32、NonZeroCount Int32、Mean? Double、StandardDeviation? Double、ForegroundRatio? Double

## 矩阵与坐标

- 映射点集与四边形 `MapGeometry`  Transform ProjectiveTransform2D、Point? Point2D、Points? EdgePointSet、ROI? RotatedRectRoi、Collection? VisionCollection → MappedPoint? Point2D、MappedPoints? EdgePointSet、Collection VisionCollection
- 构造数值矩阵 `MatrixCreate`  无 → Matrix NumericMatrix
- 矩阵元素查看 `MatrixElement`  Matrix NumericMatrix → Value Double
- 矩阵运算 `MatrixMath`  A NumericMatrix、B? NumericMatrix → Matrix NumericMatrix

## 结果显示

- 几何标注 `GeometryOverlay`  Image ImageFrame、Points? EdgePointSet、Point? Point2D、Line? LineGeometry、Circle? CircleGeometry、ROI? RotatedRectRoi、LineFit? LineFitOutput、CircleFit? CircleFitOutput、Measurement? MeasurementResult、Text? String、Value? Object、Valid? Boolean → Image ImageFrame
- 图像显示 `ImageDisplay`  Image ImageFrame、Blobs? BlobResults、ROI? RotatedRectRoi、Corners? EdgePointSet、Arrow? EdgePointSet → Image ImageFrame、Blobs? BlobResults、ROI? RotatedRectRoi
- 检测结果显示 `ResultDisplay`  Decision? InspectionDecision、IsOk? Boolean、BlobCount? Int32、MatchResult? TemplateMatchResult、Pose? Pose2D、ElapsedMilliseconds? Double、Communication? CommunicationStatus、Measurement? MeasurementResult → Result InspectionReport、Message String、IsOk Boolean
- 检测结果格式化 `ResultFormatter`  Result InspectionReport → Message String
- 文本显示 `TextDisplay`  String? String、Number? Double、Integer? Int32、Boolean? Boolean → Text String

## 通信

- Modbus通信 `ModbusCommunication`  Connection? ModbusConnectionReference、Coils? ModbusBitValues、Registers? ModbusRegisterValues、DeliveryKey? String、Port? Int32 → Connection? ModbusConnectionReference、Result? ModbusResult、Coils? ModbusBitValues、Registers? ModbusRegisterValues、Collection? VisionCollection、Status CommunicationStatus、Success Boolean
- Modbus寄存器解码 `ModbusDecode`  Registers ModbusRegisterValues → Collection VisionCollection、Count Int32、Number? Double
- 串口关闭 `SerialClose`  Port? SerialPortReference → Status CommunicationStatus、Success Boolean
- 串口打开 `SerialOpen`  无 → Port SerialPortReference、Status CommunicationStatus、Success Boolean
- 串口接收 `SerialReceive`  Port SerialPortReference → Message String、Status CommunicationStatus、Success Boolean
- 串口发送 `SerialSend`  Port SerialPortReference、Message? String、Result? InspectionReport、DeliveryKey? String → Status CommunicationStatus、Success Boolean
- TCP通信（统一入口） `TcpCommunication`  Connection? TcpConnectionReference、Server? TcpServerReference、Message? String、Bytes? BinaryData、DeliveryKey? String、Port? Int32 → Connection? TcpConnectionReference、Server? TcpServerReference、BoundPort? Int32、Message? String、Bytes? BinaryData、Status CommunicationStatus、Success Boolean、ResponseReceived Boolean
- TCP 建立连接（旧入口） `TcpConnect`  Port? Int32 → Connection TcpConnectionReference、Status CommunicationStatus、Success Boolean
- TCP 断开连接（旧入口） `TcpDisconnect`  Connection TcpConnectionReference → Status CommunicationStatus、Success Boolean
- TCP 接收（旧入口） `TcpReceive`  Connection TcpConnectionReference → Message String、Status CommunicationStatus、Success Boolean
- TCP 发送（旧入口） `TcpSend`  Connection TcpConnectionReference、Message? String、Result? InspectionReport、DeliveryKey? String → Status CommunicationStatus、Success Boolean、BytesSent Int32
- TCP 接受客户端（旧入口） `TcpServerAccept`  Server TcpServerReference → Connection TcpConnectionReference、Status CommunicationStatus、Success Boolean
- TCP 服务端接收（旧入口） `TcpServerReceive`  Connection TcpConnectionReference → Message String、Status CommunicationStatus、Success Boolean
- TCP 服务端响应（旧入口） `TcpServerSend`  Connection TcpConnectionReference、Message? String、Result? InspectionReport、DeliveryKey? String → Status CommunicationStatus、Success Boolean、BytesSent Int32
- TCP 启动监听（旧入口） `TcpServerStart`  无 → Server TcpServerReference、BoundPort Int32、Status CommunicationStatus、Success Boolean
- TCP 停止监听（旧入口） `TcpServerStop`  Server TcpServerReference → Status CommunicationStatus、Success Boolean

## 逻辑控制

- 布尔运算 `BooleanOperation`  A Boolean、B? Boolean → Result Boolean
- 数值比较 `Compare`  ValueA Object、ValueB? Object、Operator? CompareOperator → Result Boolean
- 条件分支 `IfElse`  Condition Boolean → True? ControlSignal、False? ControlSignal
- 布尔与 `LogicAnd`  ValueA? Boolean、ValueB? Boolean → Result Boolean
- 布尔非 `LogicNot`  Value? Boolean → Result Boolean
- 布尔或 `LogicOr`  ValueA? Boolean、ValueB? Boolean → Result Boolean
- 分支合并 `Merge`  TrueControl ControlSignal、TrueValue Object、FalseControl ControlSignal、FalseValue Object → Value Object、ActiveBranch String、Text? String、Number? Double、Boolean? Boolean、Image? ImageFrame、Result? InspectionReport、Communication? CommunicationStatus
- 多条件综合判定 `MultiConditionDecision`  Valid? Boolean、ConditionA? Boolean、ConditionB? Boolean、ConditionC? Boolean、MeasurementA? MeasurementResult、MeasurementB? MeasurementResult、MeasurementC? MeasurementResult → Decision InspectionDecision、IsOk Boolean、Valid Boolean、Reason String
- 结果判定 `ResultDecision`  BlobCount Int32、MatchSuccess? Boolean → Decision InspectionDecision、IsOk Boolean

## 集合与子流程

- 结果转集合 `CollectionAdapter`  Blobs? BlobResults、Detections? YoloInferenceResult、OCR? OcrResult、Codes? CodeReadResult、ROI? RotatedRectRoi、Points? EdgePointSet、Line? LineGeometry、Circle? CircleGeometry、Measurement? MeasurementResult、Contour? RecognitionOverlay、Image? ImageFrame → Collection VisionCollection
- 集合数量 `CollectionCount`  Collection VisionCollection → Count Int32
- 集合结果显示 `CollectionDisplay`  Collection VisionCollection、Image? ImageFrame → Display CollectionDisplayResult、Collection VisionCollection、Image? ImageFrame、Summary String
- 集合字段筛选 `CollectionFilter`  Collection VisionCollection → Collection VisionCollection
- 集合按索引选择 `CollectionSelect`  Collection VisionCollection → Item VisionItem
- 集合范围选择 `CollectionSlice`  Collection VisionCollection → Collection VisionCollection
- 集合稳定排序 `CollectionSort`  Collection VisionCollection → Collection VisionCollection
- 集合转ROI集合 `CollectionToRois`  Collection VisionCollection、Transform? CoordinateTransform2D、TargetImage? ImageFrame → Collection VisionCollection
- 逐项子流程 `ForEach`  Collection VisionCollection、Image? ImageFrame → Results VisionCollection、Batch IterationBatch、CompletedCount Int32、Complete Boolean、Debug IterationTraceStore
- 当前几何转测量输入 `ItemGeometry`  Item VisionItem → Line? LineGeometry、Circle? CircleGeometry、PointA Point2D、PointB Point2D
- 当前项转ROI `ItemToRoi`  Item VisionItem、Transform? CoordinateTransform2D、TargetImage? ImageFrame → ROI RotatedRectRoi、Item VisionItem、Center Point2D、Right Point2D
- 集合项字段值 `ItemValue`  Item VisionItem → Number? Double、Boolean? Boolean、Text? String
- 子流程当前项 `IterationInput`  无 → Item VisionItem、Index Int32、Image? ImageFrame
- 收集当前项结果 `IterationOutput`  OCR? OcrResult、Measurement? MeasurementResult、Decision? InspectionDecision、Text? String、Number? Double、Confidence? Double、IsOk? Boolean、ROI? RotatedRectRoi → Result ItemComputation
- ROI集合 `RoiCollection`  Image? ImageFrame → Collection VisionCollection

## 颜色与相机标定

- 相机三维点转基座 `CameraPointToBase`  Extrinsics EyeToHandCalibration、CameraX Double、CameraY Double、CameraZ Double、Image? ImageFrame、BaseFromEnd? FrameRobotPose → BaseXmm Double、BaseYmm Double、BaseZmm Double、CalibrationWarning? String
- 颜色校正 `ColorCorrection`  Image ImageFrame、Calibration ColorCalibrationResource、ROI? RotatedRectRoi → CorrectedImage ImageFrame
- 标定板检测 `DetectCalibrationBoard`  Image ImageFrame → Observation BoardObservation、Corners EdgePointSet、Found Boolean
- 手机膜排线判向与夹具 XYR `FilmCablePose`  Image ImageFrame、Corners EdgePointSet、BaseCorners EdgePointSet → Found Boolean、Reason? String、BaseXmm? Double、BaseYmm? Double、BaseRDegrees? Double、LengthMm? Double、WidthMm? Double、CableArrow EdgePointSet
- 手机膜四吸盘定位（3072×2048） `FourCupFilm`  Image ImageFrame、Calibration CameraCalibrationResource、Extrinsics EyeToHandCalibration、TargetRoi? RotatedRectRoi、InnerMask? ImageFrame → Found Boolean、Reason? String、BaseXmm? Double、BaseYmm? Double、BaseRDegrees? Double、LengthMm? Double、WidthMm? Double、MaxEdgeRmsMm? Double、Preview? ImageFrame
- 加载相机标定 `LoadCameraCalibration`  无 → Calibration CameraCalibrationResource、CalibrationWarning? String
- 加载颜色校准 `LoadColorCalibration`  无 → Calibration ColorCalibrationResource
- 加载相机外参 `LoadEyeToHandCalibration`  无 → Extrinsics EyeToHandCalibration、CalibrationWarning? String
- 按照片读取实际位姿 `LoadFrameRobotPose`  Source ImageSourceInfo → BaseFromEnd FrameRobotPose
- 加载四轴平面标定 `LoadPlanarCalibration`  无 → PlaneCalibration PlanarCalibration、CalibrationWarning? String
- 像素投影到基座工作平面 `PixelToBasePlane`  Image ImageFrame、Calibration CameraCalibrationResource、Extrinsics EyeToHandCalibration、TargetRoi? RotatedRectRoi、PixelU? Double、PixelV? Double、TargetPoints? EdgePointSet → Found Boolean、BaseXmm? Double、BaseYmm? Double、BaseZmm? Double、CalibrationWarning? String
- 像素转四轴基座 XY `PixelToCalibratedPlane`  Image ImageFrame、PlaneCalibration PlanarCalibration、TargetRoi? RotatedRectRoi、PixelU? Double、PixelV? Double、MatchResult? TemplateMatchResult、TargetPoints? EdgePointSet → Found Boolean、BaseXmm? Double、BaseYmm? Double、BaseZmm? Double、Reason? String、BaseRDegrees? Double、CalibrationWarning? String
- 固定相机工作平面对应点 `PlaneReferences`  Geometry CameraUndistortionGeometry、Extrinsics EyeToHandCalibration → Corrected EdgePointSet、TopView EdgePointSet、BaseMm EdgePointSet
- 图像去畸变 `UndistortImage`  Image ImageFrame、Calibration CameraCalibrationResource → CorrectedImage ImageFrame、Geometry CameraUndistortionGeometry
- 点集去畸变 `UndistortPoints`  Points EdgePointSet、Geometry CameraUndistortionGeometry → Points EdgePointSet
