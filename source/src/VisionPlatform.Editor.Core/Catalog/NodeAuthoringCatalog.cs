using System.Text.Json;
using VisionPlatform.Algorithms.Utilities;
using VisionPlatform.Algorithms.Blob;
using VisionPlatform.Algorithms.ImageProcessing;
using VisionPlatform.Algorithms.Transforms;
using VisionPlatform.Algorithms.Logic;
using VisionPlatform.Algorithms.Results;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Algorithms.Recognition;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Communication.Serial;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Graph;

namespace VisionPlatform.Editor.Core.Catalog;

public sealed record NodeAuthoringDefinition(string TypeId, string DisplayName, string Category,
    Type ParameterType, JsonElement DefaultParameters)
{
    public string? EnglishDisplayName { get; init; }
    public IReadOnlyList<string> SearchAliases { get; init; } = [];
    public IReadOnlyList<NodeSearchOperation> SearchOperations { get; init; } = [];
}

/// <summary>An actual selectable parameter value and its common search terms.</summary>
public sealed record NodeSearchOperation(string ParameterPath, string Value, params string[] Aliases);

/// <summary>Editor-only metadata. Runtime registration and serialization contracts stay unchanged.</summary>
public sealed partial class NodeAuthoringCatalog
{
    private readonly Dictionary<string, NodeAuthoringDefinition> _items = new(StringComparer.Ordinal);
    private readonly NodeRegistry? _registry;
    private event EventHandler? CatalogChanged;
    public event EventHandler? Changed
    {
        add { CatalogChanged += value; if (_registry is not null) _registry.Changed += value; }
        remove { CatalogChanged -= value; if (_registry is not null) _registry.Changed -= value; }
    }
    public IReadOnlyList<NodeAuthoringDefinition> Items => _items.Keys
        .Concat((_registry?.RegisteredTypeIds ?? []).Where(id => !_items.ContainsKey(id))).Select(Get).ToArray();
    public NodeAuthoringCatalog() : this(null) { }
    public NodeAuthoringCatalog(NodeRegistry? registry)
    {
        _registry = registry;
        Register<LoadColorCalibrationOptions>("LoadColorCalibration", "加载颜色校准", "颜色与相机标定");
        Register<ColorCorrectionOptions>("ColorCorrection", "颜色校正", "颜色与相机标定");
        Register<BoardDetectionOptions>("DetectCalibrationBoard", "标定板检测", "颜色与相机标定");
        Register<CameraCalibrationResourceOptions>("LoadCameraCalibration", "加载相机标定", "颜色与相机标定");
        Register<EyeToHandResourceOptions>("LoadEyeToHandCalibration", "加载相机外参", "颜色与相机标定");
        Register<PlanarCalibrationResourceOptions>("LoadPlanarCalibration", "加载四轴平面标定", "颜色与相机标定");
        Register<PlanarProjectionOptions>("PixelToCalibratedPlane", "像素转四轴基座 XY", "颜色与相机标定");
        Register<FrameRobotPoseOptions>("LoadFrameRobotPose", "按照片读取实际位姿", "颜色与相机标定");
        Register<CameraPointToBaseOptions>("CameraPointToBase", "相机三维点转基座", "颜色与相机标定");
        Register<PixelToBasePlaneOptions>("PixelToBasePlane", "像素投影到基座工作平面", "颜色与相机标定");
        Register<PlaneReferenceOptions>("PlaneReferences", "固定相机工作平面对应点", "颜色与相机标定");
        Register<RectangleSideOptions>("RectangleSides", "矩形轮廓四边分组", "几何测量", "矩形分边", "内框取边", "轮廓拆边");
        Register<RectangleLinesOptions>("RectangleFromLines", "四线求角点和矩形中心", "几何测量", "四线求交", "相邻边交点", "内框中心");
        Register<FilmCablePoseOptions>("FilmCablePose", "手机膜排线判向与夹具 XYR", "颜色与相机标定");
        Register<FourCupFilmOptions>("FourCupFilm", "手机膜四吸盘定位（3072×2048）", "颜色与相机标定");
        Register<CameraUndistortionOptions>("UndistortImage", "图像去畸变", "颜色与相机标定");
        Register<CameraPointUndistortionOptions>("UndistortPoints", "点集去畸变", "颜色与相机标定");
        Register<Ros2SessionParameters>("Ros2ReadState", "ROS 2 读取机械臂状态", "机器人");
        Register<Ros2WaitParameters>("Ros2WaitState", "ROS 2 等待机械臂状态", "机器人");
        Register<Ros2CandidateParameters>("Ros2SimulationCandidate", "ROS 2 发布仿真候选", "机器人");
        Register<Ros2DisconnectParameters>("Ros2Disconnect", "ROS 2 断开机械臂会话", "机器人");
        Register<TcpCommunicationOptions>("TcpCommunication", "TCP通信（统一入口）", "通信");
        Register<ModbusCommunicationOptions>("ModbusCommunication", "Modbus通信", "通信");
        Register<ModbusDecodeOptions>("ModbusDecode", "Modbus寄存器解码", "通信");
        Register<RandomNumberOptions>("RandomNumber", "随机数（可复现）", "数据与文件");
        Register<FileReadOptions>("FileRead", "本地文件读取", "数据与文件");
        Register<FileValueOptions>("FileValue", "文件字段与单元格", "数据与文件");
        Register<FitCsvContourOptions>("FitCsvContour", "CSV 局部弧拟合与闭合", "几何测量");
        Register<BooleanOperationOptions>("BooleanOperation", "布尔运算", "逻辑控制");
        Register<ItemValueOptions>("ItemValue", "集合项字段值", "集合与子流程");
        Register<LinearContrastOptions>("LinearContrast", "线性亮度与对比度", "图像预处理");
        Register<RangeStretchOptions>("RangeStretch", "灰度范围拉伸", "图像预处理");
        Register<PercentileStretchOptions>("PercentileStretch", "百分位对比度拉伸", "图像预处理");
        Register<GammaCorrectionOptions>("GammaCorrection", "Gamma校正", "图像预处理");
        Register<EnhancementBudgetOptions>("Invert", "图像反相", "图像预处理");
        Register<SobelOptions>("Sobel", "Sobel真实浮点导数", "图像预处理");
        Register<ScharrOptions>("Scharr", "Scharr真实浮点导数", "图像预处理");
        Register<LaplacianOptions>("Laplacian", "Laplacian真实浮点导数", "图像预处理");
        Register<GradientMagnitudeDirectionOptions>("GradientMagnitudeDirection", "梯度幅值与方向", "图像预处理");
        Register<MatrixCreateOptions>("MatrixCreate", "构造数值矩阵", "矩阵与坐标");
        Register<MatrixMathOptions>("MatrixMath", "矩阵运算", "矩阵与坐标");
        Register<MatrixElementOptions>("MatrixElement", "矩阵元素查看", "矩阵与坐标");
        Register<TransformCreateOptions>("TransformCreate", "构造图像变换矩阵", "图像变换");
        Register<EstimateTransformOptions>("EstimateTransform", "对应点求仿射或透视", "图像变换");
        Register<WarpImageOptions>("WarpImage", "仿射与透视图像变换", "图像变换");
        Register<MapGeometryOptions>("MapGeometry", "映射点集与四边形", "矩阵与坐标");
        Register<ImageArithmeticOptions>("ImageArithmetic", "图像差分与算术", "图像预处理");
        Register<InspectionEmptyOptions>("ApplyMask", "应用掩膜", "图像预处理");
        Register<RegionStatisticsOptions>("RegionStatistics", "区域灰度统计", "目标检测");
        Register<ColorConversionOptions>("ColorSpaceConvert", "HSV/Lab工作颜色转换", "图像预处理");
        Register<ColorRangeOptions>("ColorInRange", "颜色多通道范围分割", "图像分割");
        Register<ColorChannelOptions>("ColorChannel", "工作颜色通道提取", "图像预处理");
        Register<FindContoursOptions>("FindContours", "提取全部轮廓", "目标检测");
        Register<ShapeAnalysisOptions>("ContourAnalysis", "全部轮廓形状分析", "目标检测");
        Register<ContourEnvelopeOptions>("ContourEnvelope", "轮廓包围几何", "几何测量");
        Register<ImageFilterOptions>("ImageFilter", "图像滤波", "图像预处理");
        Register<HoughLinesOptions>("HoughLinesP", "概率霍夫线段", "目标检测");
        Register<HoughCirclesOptions>("HoughCircles", "霍夫圆检测", "目标检测");
        Register<CannyOptions>("Canny", "Canny边缘", "图像预处理");
        Register<ItemGeometryOptions>("ItemGeometry", "当前几何转测量输入", "集合与子流程");

        Register<CollectionAdapterOptions>("CollectionAdapter", "结果转集合", "集合与子流程");
        Register<RoiCollectionOptions>("RoiCollection", "ROI集合", "集合与子流程");
        Register<CollectionCountOptions>("CollectionCount", "集合数量", "集合与子流程");
        Register<CollectionIndexOptions>("CollectionSelect", "集合按索引选择", "集合与子流程");
        Register<CollectionSliceOptions>("CollectionSlice", "集合范围选择", "集合与子流程");
        Register<CollectionFilterOptions>("CollectionFilter", "集合字段筛选", "集合与子流程");
        Register<CollectionSortOptions>("CollectionSort", "集合稳定排序", "集合与子流程");
        Register<ItemRoiOptions>("ItemToRoi", "当前项转ROI", "集合与子流程");
        Register<ItemRoiOptions>("CollectionToRois", "集合转ROI集合", "集合与子流程");
        Register<VisionPlatform.Contracts.Collections.ForEachOptions>("ForEach", "逐项子流程", "集合与子流程");
        _items["ForEach"] = _items["ForEach"] with { DefaultParameters = JsonDefaults.Element(new VisionPlatform.Contracts.Collections.ForEachOptions { Body = VisionPlatform.Plugins.Samples.CollectionSubflows.Measure() }) };
        Register<IterationInputOptions>("IterationInput", "子流程当前项", "集合与子流程");
        Register<IterationOutputOptions>("IterationOutput", "收集当前项结果", "集合与子流程");
        Register<VisionPlatform.Contracts.Collections.CollectionDisplayOptions>("CollectionDisplay", "集合结果显示", "集合与子流程");
        Register<VirtualCameraParameters>("VirtualCamera", "虚拟相机采集", "图像输入");
        Register<CameraInputParameters>("CameraInput", "工业相机采集", "图像输入");
        Register<ImageInputParameters>("ImageInput", "图像输入", "图像输入", "读取图像", "Read image");
        Register<GenerateImageOptions>("GenerateImage", "生成图像", "图像输入");
        Register<SaveImageOptions>("SaveImage", "保存图像", "数据与文件");
        Register<GenerateExcelOptions>("GenerateExcel", "生成 Excel", "数据与文件", "生成Excel", "导出 Excel");
        Register<PixelFormatConvertParameters>("PixelFormatConvert", "像素格式转换", "图像预处理");
        Register<GaussianBlurParameters>("GaussianBlur", "高斯滤波", "图像预处理", "高斯", "高斯模糊", "高滤", "Gaussian", "Gaussian filter");
        Register<MedianBlurOptions>("MedianBlur", "中值滤波", "图像预处理", "中值", "中值模糊", "Median", "Median filter");
        Register<ThresholdOptions>("Threshold", "固定阈值分割", "图像分割", "二值化", "binarize", "binarization", "binary threshold");
        Register<MorphologyOptions>("Morphology", "形态学处理", "图像预处理", "形态学", "morph", "开闭运算");
        Register<CropImageOptions>("CropImage", "图像裁切", "图像变换");
        Register<RotatedCropOptions>("RotatedCrop", "旋转裁切", "图像变换");
        Register<TemplateMatchingParameters>("TemplateMatching", "模板匹配", "模板匹配");
        Register<MarkerRingOptions>("MarkerRing", "多标志定位与轮廓闭合", "模板匹配");
        Register<CloseMarkerContourOptions>("CloseMarkerContour", "匹配中心闭合轮廓", "几何测量");
        Register<ROITransformParameters>("ROITransform", "ROI 跟随", "ROI 工具");
        Register<BlobOptions>("BlobDetection", "Blob 检测", "目标检测");
        Register<BlobFilterOptions>("BlobFilter", "Blob 筛选", "目标检测");
        Register<ResultDecisionParameters>("ResultDecision", "结果判定", "逻辑控制");
        Register<MultiConditionDecisionOptions>("MultiConditionDecision", "多条件综合判定", "逻辑控制", "尺寸公差", "多条件判定", "合格判定", "上下限", "AND", "OR");
        Register<ImageDisplayParameters>("ImageDisplay", "图像显示", "结果显示", "中心十字", "标注交点", "画四角");
        Register<GeometryOverlayOptions>("GeometryOverlay", "几何标注", "结果显示", "画线", "画圆", "画点", "尺寸标注", "画文字");
        Register<TextDisplayParameters>("TextDisplay", "文本显示", "结果显示");
        Register<CompareOptions>("Compare", "数值比较", "逻辑控制");
        Register<LogicBinaryOptions>("LogicAnd", "布尔与", "逻辑控制");
        Register<LogicBinaryOptions>("LogicOr", "布尔或", "逻辑控制");
        Register<LogicNotOptions>("LogicNot", "布尔非", "逻辑控制");
        Register<IfElseParameters>("IfElse", "条件分支", "逻辑控制");
        Register<MergeParameters>("Merge", "分支合并", "逻辑控制");
        Register<TcpConnectParameters>("TcpConnect", "TCP 建立连接（旧入口）", "通信");
        Register<TcpSendParameters>("TcpSend", "TCP 发送（旧入口）", "通信");
        Register<TcpReceiveParameters>("TcpReceive", "TCP 接收（旧入口）", "通信");
        Register<TcpCloseParameters>("TcpDisconnect", "TCP 断开连接（旧入口）", "通信");
        Register<TcpServerStartParameters>("TcpServerStart", "TCP 启动监听（旧入口）", "通信");
        Register<TcpServerAcceptParameters>("TcpServerAccept", "TCP 接受客户端（旧入口）", "通信");
        Register<TcpReceiveParameters>("TcpServerReceive", "TCP 服务端接收（旧入口）", "通信");
        Register<TcpSendParameters>("TcpServerSend", "TCP 服务端响应（旧入口）", "通信");
        Register<TcpCloseParameters>("TcpServerStop", "TCP 停止监听（旧入口）", "通信");
        Register<SerialOpenOptions>("SerialOpen", "串口打开", "通信");
        Register<SerialSendOptions>("SerialSend", "串口发送", "通信");
        Register<SerialReceiveOptions>("SerialReceive", "串口接收", "通信");
        Register<SerialCloseOptions>("SerialClose", "串口关闭", "通信");
        Register<ResultDisplayParameters>("ResultDisplay", "检测结果显示", "结果显示");
        Register<ResultFormatOptions>("ResultFormatter", "检测结果格式化", "结果显示");
        Register<OtsuThresholdOptions>("OtsuThreshold", "Otsu 自动阈值", "图像分割");
        Register<AdaptiveThresholdOptions>("AdaptiveThreshold", "自适应阈值", "图像分割");
        Register<NormalizeOptions>("Normalize", "图像归一化", "图像预处理");
        Register<EqualizeHistOptions>("EqualizeHist", "灰度直方图均衡化", "图像预处理");
        Register<ClaheOptions>("CLAHE", "局部直方图均衡化", "图像预处理");
        Register<RotateImageOptions>("RotateImage", "图像旋转", "图像变换");
        Register<ResizeImageOptions>("ResizeImage", "图像缩放", "图像变换");
        Register<FlipImageOptions>("FlipImage", "图像翻转", "图像变换");
        Register<OcrOptions>("OCR", "OCR 字符识别", "字符与条码");
        Register<BarcodeReadOptions>("BarcodeReader", "一维条码识别", "字符与条码");
        Register<QrCodeReadOptions>("QRCodeReader", "二维码识别", "字符与条码");
        Register<YoloInferenceOptions>("YoloInference", "YOLO 目标检测", "AI 推理");
        Register<YoloDetectionRoiOptions>("YoloDetectionRoi", "AI目标转ROI", "ROI 工具");
        Register<CaliperOptions>("Caliper", "卡尺边缘测量", "几何测量", "找边", "取边点");
        Register<CircleEdgePointsOptions>("CircleEdgePoints", "圆形边缘点提取", "几何测量");
        Register<LineFitOptions>("LineFit", "直线拟合", "几何测量", "拟合直线", "拟合边", "缺线", "fit line");
        Register<CircleFitOptions>("CircleFit", "圆形拟合", "几何测量", "拟合圆", "缺圆", "圆心半径");
        Register<LineIntersectionOptions>("LineIntersection", "两直线求交", "几何测量", "交点", "平行", "直线相交");
        Register<PointLineProjectionOptions>("PointLineProjection", "点到直线投影", "几何测量", "垂足", "垂距", "有向偏移", "点线距离");
        Register<PointSetSelectOptions>("PointSetSelect", "点集取点", "几何测量", "点集拆分", "提取角点", "按索引取点");
        Register<PointSetCombineOptions>("PointSetCombine", "点集合并", "几何测量", "点集组合", "点集拼接", "组合角点");
        Register<MeasurementValidityOptions>("MeasurementValidity", "测量有效性检查", "几何测量", "缺线", "缺圆", "定位失败", "空点集");
        Register<DistanceMeasureOptions>("DistanceMeasure", "距离测量", "几何测量");
        Register<AngleMeasureOptions>("AngleMeasure", "夹角测量", "几何测量");
        AddSearchOperations();
    }
    public void Register<T>(string typeId, string name, string category, params string[] searchAliases) where T : new()
        => Register(new NodeAuthoringDefinition(typeId, name, category, typeof(T), JsonDefaults.Element(new T()))
        { SearchAliases = Array.AsReadOnly(searchAliases.ToArray()) });

    public void Register(NodeAuthoringDefinition definition)
    {
        _items.Add(definition.TypeId, definition);
        CatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    public NodeAuthoringDefinition Get(string id)
    {
        var descriptor = _registry?.FindDescriptor(id);
        if (_items.TryGetValue(id, out var value))
            return descriptor is null || (descriptor.SearchAliases.Count == 0 && descriptor.EnglishDisplayName is null) ? value : value with
            {
                EnglishDisplayName = value.EnglishDisplayName ?? descriptor.EnglishDisplayName,
                SearchAliases = [.. value.SearchAliases, .. descriptor.SearchAliases]
            };
        if (descriptor is null) throw new KeyNotFoundException("没有参数元数据: " + id);
        return new(id, descriptor.DisplayName ?? id, "插件", typeof(object), JsonDefaults.Element(new { }))
        {
            EnglishDisplayName = descriptor.EnglishDisplayName,
            SearchAliases = descriptor.SearchAliases
        };
    }
}
