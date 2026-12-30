using System.Text.Json;
using VisionPlatform.Contracts.Data;
using VisionPlatform.Contracts.Numerics;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Communication.Tcp;
using VisionPlatform.Communication.Modbus;
using VisionPlatform.Communication.Serial;
using VisionPlatform.Communication.Ros2;
using VisionPlatform.Runtime.Execution;

namespace VisionPlatform.Hosting;

/// <summary>Only bounded data snapshots cross the host boundary; never reflect unknown plugin objects.</summary>
public static class HostResultProjector
{
    private const int MaximumItems = 1000, MaximumText = 16384;
    private const int MaximumRobotJoints = 128;
    private static string? Text(string? value) => value is null || value.Length <= MaximumText ? value : value[..MaximumText];
    public static HostResultSnapshot Project(Guid hostRunId, RunResult result)
    {
        var nodes = new List<HostNodeSnapshot>(); var bytes = 0;
        foreach (var node in result.Nodes.Values.Take(1000))
        {
            var outputs = new Dictionary<string, HostOutputSnapshot>();
            foreach (var pair in node.Outputs.Take(64))
            {
                var output = ProjectValue(pair.Value);
                bytes += System.Text.Encoding.UTF8.GetByteCount(output.Value.GetRawText()) + 512;
                if (bytes > 700000) throw new HostCommandException(VisionPlatform.Contracts.Hosting.HostErrorCodes.ResultTooLarge, "Projected outputs exceed the 700000-byte retained-result budget; narrow the graph/ROI or execute to a target node.");
                outputs[pair.Key] = output;
            }
            var row = new HostNodeSnapshot(node.NodeId, node.Status, node.SkipReason, node.ExecutionTime.TotalMilliseconds, Text(node.ErrorMessage), outputs);
            bytes += node.NodeId.Length * 3 + (node.ErrorMessage?.Length ?? 0) * 3 + 256;
            if (bytes > 700000) throw new HostCommandException(VisionPlatform.Contracts.Hosting.HostErrorCodes.ResultTooLarge, "Projected node data exceeds the retained-result budget.");
            nodes.Add(row);
        }
        return new(hostRunId, result.RunId, result.Status, result.Success, result.ExecutionTime.TotalMilliseconds, Text(result.ErrorMessage), nodes);
    }
    public static HostOutputSnapshot ProjectValue(object value)
    {
        object projected; var truncated = false;
        var limits = new ProjectionLimits();
        switch (value)
        {
            case RobotState robot:
                projected = robot with { Mode = limits.Cell(robot.Mode), JointState = RobotJoints(robot.JointState, limits), ToolPose = RobotPose(robot.ToolPose, limits) }; break;
            case RobotJointState joints:
                projected = RobotJoints(joints, limits); break;
            case RobotToolPose pose:
                projected = RobotPose(pose, limits); break;
            case RobotSimulationReceipt receipt:
                projected = receipt with { Kind = limits.Cell(receipt.Kind), Destination = limits.Cell(receipt.Destination) }; break;
            case ModbusConnectionReference reference:projected=reference;break;
            case ModbusResult modbus:projected=new{modbus.RequestId,modbus.Operation,modbus.UnitId,modbus.Address,modbus.TransactionId,Coils=modbus.Coils.ToArray(),Registers=modbus.Registers.ToArray(),modbus.Milliseconds,modbus.ResponseReceived,modbus.DuplicateSuppressed};break;
            case ModbusBitValues bits:projected=new{bits.Count,Values=bits.ToArray()};break;
            case ModbusRegisterValues words:projected=new{words.Count,Values=words.ToArray()};break;
            case BinaryData binary:truncated=binary.Count>1024;projected=new{binary.Count,Bytes=Enumerable.Range(0,Math.Min(binary.Count,1024)).Select(i=>(int)binary[i]).ToArray(),Encoding="raw bytes (JSON integer array)"};break;
            case TabularData table:projected=Table(table,limits);break;
            case FileReadResult file:truncated=(file.Bytes?.Count??0)>1024;projected=new{file.Path,file.Sha256,file.Format,file.Encoding,file.ByteCount,Text=limits.Text(file.Text),Table=file.Table is null?null:Table(file.Table,limits),BinaryCount=file.Bytes?.Count};break;
            case NumericMatrix matrix:
                truncated=matrix.Values.Count>1000;projected=new{matrix.Rows,matrix.Columns,Precision="Float64",Values=matrix.Values.Take(1000).ToArray()};break;
            case ProjectiveTransform2D transform:
                projected=new{transform.SourceSpaceId,transform.TargetSpaceId,transform.IsAffine,Matrix=new{transform.Matrix.Rows,transform.Matrix.Columns,transform.Matrix.Values},Direction="forward source pixel centers -> target pixel centers"};break;
            case FloatPlaneFrame plane:
                using(var lease=plane.Lease()){var samples=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(lease.GetRowSpan(0))[..Math.Min(plane.Width,64)].ToArray();projected=new{plane.Width,plane.Height,plane.Stride,plane.FrameId,plane.CoordinateSpace,plane.Quantity,plane.Unit,Type="Float32",FirstRowSamples=samples,PreviewPort="Preview (8-bit display only)"};truncated=(long)plane.Width*plane.Height>samples.Length;}break;
            case EnhancementStatistics statistics:projected=statistics;break;
            case VisionCollection collection:
                projected = Collection(collection, limits); break;
            case VisionItem item:
                projected = Item(item, limits); break;
            case CollectionDisplayResult display:
                projected = new { Collection = Collection(display.Collection, limits), display.Options, Summary = limits.Text(display.Summary) }; break;
            case IterationBatch batch:
                projected = new { Results = Collection(batch.Results, limits), batch.Complete, batch.Cancelled, batch.CompletedCount, Error = limits.Text(batch.Error) }; break;
            case IterationTraceStore trace:
                projected = new { RetainedIterations = trace.Traces.Select(t => new { t.Index, t.RunId, NodeCount = t.Nodes.Count }), trace.RetainedBytes, Message = "Intermediate images are local bounded leases, never native pointers in host protocol." }; break;
            case ImageFrame f:
                projected = new { f.Width, f.Height, f.Stride, f.PixelFormat, f.FrameId, f.Timestamp, f.CoordinateSpace }; break;
            case ImageSourceInfo image:
                projected = image with { Path = limits.Text(image.Path) }; break;
            case PixelFormat pixelFormat: projected = pixelFormat; break;
            case ColorPlaneFrame f:
                projected = new { f.Width, f.Height, f.Stride, f.ColorSpace, f.FrameId, f.Timestamp, f.CoordinateSpace, f.StorageBytes, PreviewPort = "Preview (explicit BGR8 conversion)" }; break;
            case RegionStatistics statistics:
                projected = statistics; break;
            case CameraFrameInfo frame: projected = frame with { SourceName = limits.Text(frame.SourceName)! }; break;
            case TemplateModel t:
                projected = new { t.ModelId, t.ReferenceX, t.ReferenceY, t.Image.Width, t.Image.Height, t.Image.PixelFormat }; break;
            case string text: projected = limits.Text(text)!; break;
            case bool or byte or sbyte or short or ushort or int or uint or long or ulong or decimal or Guid: projected = value; break;
            case double d when double.IsFinite(d): projected = d; break;
            case float f when float.IsFinite(f): projected = f; break;
            case RectRoi or RotatedRectRoi or Pose2D or Point2D or CoordinateTransform2D or ControlSignal or InspectionDecision or CommunicationStatus or TemplateMatchResult or LineGeometry or CircleGeometry or TcpConnectionReference or TcpServerReference or SerialPortReference:
                projected = value; break;
            case RectRoi[] rectangles: projected = rectangles.Take(MaximumItems).ToArray(); truncated = rectangles.Length > MaximumItems; break;
            case Point2D[] points: projected = points.Take(MaximumItems).ToArray(); truncated = points.Length > MaximumItems; break;
            case InspectionReport report:
                projected = report with { Measurement = report.Measurement is null ? null : Summary(report.Measurement, limits) }; break;
            case BlobResults b:
                truncated = b.Count > MaximumItems;
                projected = new { b.Count, b.CoordinateSpaceId, b.RasterWidth, b.RasterHeight, b.RasterOriginX, b.RasterOriginY,
                    Items = b.Items.Take(MaximumItems).Select(i => new { i.Label, i.Area, i.CenterX, i.CenterY, i.Bounds, i.Perimeter, i.Circularity }).ToArray() }; break;
            case ILineFitResult line:
                var lineResult = ProjectValue(line.Result);
                projected = new { line.Line, Result = lineResult.Value };
                truncated = lineResult.Truncated;
                break;
            case ICircleFitResult circle:
                var circleResult = ProjectValue(circle.Result);
                projected = new { circle.Circle, Result = circleResult.Value };
                truncated = circleResult.Truncated;
                break;
            case MeasurementResult m:
                projected = new { m.Valid, m.Kind, m.CoordinateSpaceId, m.Unit, Values = limits.Take(m.Values, MaximumItems).ToDictionary(p => p.Key, p => p.Value), ErrorReason = limits.Text(m.ErrorReason),
                    Overlays = limits.Take(m.Overlays, 64).Select(o => o with { Label = limits.Text(o.Label)!, Points = limits.Take(o.Points, 64).ToArray() }).ToArray() }; break;
            case MeasurementSummary m: projected = Summary(m, limits); break;
            case EdgePointSet p: projected = p with { Points = p.Points.Take(MaximumItems).ToArray() }; truncated = p.Points.Count > MaximumItems; break;
            case OcrResult o:
                projected = o with { Text = limits.Text(o.Text)!, Words = limits.Take(o.Words, MaximumItems).Select(w => w with { Text = limits.Text(w.Text)! }).ToArray(), Overlays = Overlays(o.Overlays, limits), FailureReason = limits.Text(o.FailureReason) }; break;
            case CodeReadResult c:
                projected = c with { Codes = limits.Take(c.Codes, MaximumItems).Select(x => x with { Text = limits.Text(x.Text)!, Points = limits.Take(x.Points, 64).ToArray() }).ToArray(), Overlays = Overlays(c.Overlays, limits), FailureReason = limits.Text(c.FailureReason) }; break;
            case YoloInferenceResult y:
                projected = y with { Detections = limits.Take(y.Detections, MaximumItems).Select(x => x with { Label = limits.Text(x.Label)! }).ToArray(), Overlays = Overlays(y.Overlays, limits), FailureReason = limits.Text(y.FailureReason) }; break;
            default:
                projected = new { Supported = false, Reason = "This plugin output type is not exposed by protocol v1." }; break;
        }
        try { return new(value.GetType().Name, JsonSerializer.SerializeToElement(projected, JsonDefaults.Options), truncated || limits.Truncated); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        { return new(value.GetType().Name, JsonDefaults.Element(new { Supported = false, Reason = "Output could not be represented as finite protocol data." })); }
    }
    private sealed class ProjectionLimits
    {
        public bool Truncated { get; private set; }
        public string? Text(string? value, int limit = MaximumText)
        {
            if (value is null || value.Length <= limit) return value;
            Truncated = true;
            return value[..limit];
        }
        public string Cell(string value) => Text(value, 128)!;
        public IEnumerable<T> Take<T>(IReadOnlyCollection<T> values, int limit)
        {
            if (values.Count > limit) Truncated = true;
            return values.Take(limit);
        }
    }
    private static RobotJointState RobotJoints(RobotJointState state, ProjectionLimits limits) => state with
    {
        Topic = limits.Cell(state.Topic),
        Reason = limits.Text(state.Reason)!,
        Joints = limits.Take(state.Joints, MaximumRobotJoints).Select(joint => joint with
        {
            Name = limits.Cell(joint.Name),
            PositionUnit = limits.Cell(joint.PositionUnit),
            VelocityUnit = limits.Cell(joint.VelocityUnit),
            EffortUnit = limits.Cell(joint.EffortUnit)
        }).ToArray()
    };
    private static RobotToolPose RobotPose(RobotToolPose pose, ProjectionLimits limits) => pose with
    {
        BaseFrame = limits.Cell(pose.BaseFrame), ToolFrame = limits.Cell(pose.ToolFrame), Reason = limits.Text(pose.Reason)!
    };
    private static object Table(TabularData table, ProjectionLimits limits) => new { table.RowCount, table.ColumnCount,
        Headers = limits.Take(table.Headers, 20).Select(limits.Cell).ToArray(),
        Rows = limits.Take(table.Rows, 20).Select(r => limits.Take(r, 20).Select(limits.Cell).ToArray()).ToArray() };
    private static MeasurementSummary Summary(MeasurementSummary m, ProjectionLimits limits) => m with
        { Values = limits.Take(m.Values, MaximumItems).ToDictionary(p => p.Key, p => p.Value), ErrorReason = limits.Text(m.ErrorReason) };
    private static object Collection(VisionCollection c, ProjectionLimits limits) =>
        new { c.Kind, c.Count, Items = limits.Take(c.Items, MaximumItems).Select(i => Item(i, limits)).ToArray() };
    private static object Item(VisionItem i, ProjectionLimits limits) => new { i.Kind, i.Origin, i.State, i.Region,
        Fields = limits.Take(i.Fields, 128).ToDictionary(p => p.Key, p => p.Value with { Text = limits.Text(p.Value.Text) }),
        Contour = i is ContourItem contour ? new { Points=limits.Take(contour.Points,128).ToArray(), contour.Closed, contour.ParentIndex, contour.IsHole, Ellipse=contour.Analysis?.Ellipse } : null,
        Line = i is LineItem line ? new { line.Line, line.EndPoint } : null,
        Circle = i switch { CircleItem circle => circle.Circle, ContourEnvelopeItem envelope => envelope.Circle, _ => null },
        Envelope = i is ContourEnvelopeItem bounds ? new { bounds.Mode, bounds.Status, bounds.AxisAlignedBounds, bounds.Corners, Reason = limits.Text(bounds.Reason) } : null,
        Iteration = i is IterationItem iteration ? new { iteration.Index, iteration.IterationRunId, iteration.Status, Milliseconds = iteration.ExecutionTime.TotalMilliseconds, Error = limits.Text(iteration.Error) } : null };
    private static IReadOnlyList<RecognitionOverlay> Overlays(IReadOnlyList<RecognitionOverlay> overlays, ProjectionLimits limits) => limits.Take(overlays, 256)
        .Select(o => o with { Label = limits.Text(o.Label)!, Points = limits.Take(o.Points, 64).ToArray() }).ToArray();
}
