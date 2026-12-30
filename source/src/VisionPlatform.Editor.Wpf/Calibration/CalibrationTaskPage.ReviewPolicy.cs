using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Images;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private bool _manualGroups;

    private void ApplyAutomaticGroups()
    {
        if (!_external || IsPlane || _manualGroups) return;
        var samples = EffectiveSamples.Where(IsReadyForGrouping).ToArray();
        var validation = samples.Length >= 8 ? SelectValidationIndices(samples) : [];
        for (var i = 0; i < samples.Length; i++)
            samples[i].Group = validation.Contains(i) ? CalibrationGroup.Validation : CalibrationGroup.Fit;
    }

    private static int[] SelectValidationIndices(Sample[] samples)
    {
        var count = Math.Clamp(samples.Length / 4, 3, 5);
        var spread = Enumerable.Range(0, count).Select(i => (2 * i + 1) * samples.Length / (2 * count)).ToArray();
        // Pick a spread before solving, keeping two rotation axes in the fitting group when possible.
        for (var offset = 0; offset < count; offset++)
        {
            var held = spread.Select(i => (i + offset) % samples.Length).ToArray();
            var fit = samples.Where((_, i) => !held.Contains(i)).Select(s => s.Pair!.BaseFromEnd!).ToArray();
            if (HandEyeCalibrationSolver.HasDiverseRotation(fit)) return held;
        }
        return spread;
    }

    private string GroupingDescription(Sample[] samples)
    {
        var ready = samples.Where(IsReadyForGrouping).ToArray();
        if (!_manualGroups && ready.Length < 8)
            return T("CalAutoGroupPending");
        var fit = ready.Count(s => s.Group == CalibrationGroup.Fit);
        return T(_manualGroups ? "CalGroupCurrent" : "CalGroupAutomatic", fit, ready.Length - fit);
    }

    private static bool IsReadyForGrouping(Sample sample) => sample.Observation?.Found == true &&
        sample.ReferenceState == CalibrationReferenceState.Matched && sample.Pair?.BaseFromEnd is not null &&
        (sample.Capture is null || sample.MatchedManualPose?.SettledConfirmed == true);

    private static (BoardOrientation Orientation, bool Resolved) ChooseOrientation(ImageFrame image, BoardObservation observation, SampleFixture? fixture)
    {
        if (!observation.Found) return (BoardOrientation.Detected, false);
        var board = observation.Board;
        var points = observation.Corners.Points;
        if (fixture is not null)
            return (board.Orientations().MinBy(o => Distance(points[board.DetectionIndex(0, o)], fixture.Origin)), true);
        if (board.Orientations().Length == 1) return (BoardOrientation.Detected, true);
        if (board.Kind != CalibrationBoardKind.Chessboard || (board.Columns + board.Rows) % 2 == 0)
            return (BoardOrientation.Detected, false);

        // These two outer corner squares have opposite colors. Use the lighter corner as the origin
        // so a half-turn in the detector's point order does not change the board frame.
        using var pixels = image.Lease();
        var firstTile = OuterTileLuminance(0, 1, board.Columns);
        var lastTile = OuterTileLuminance(points.Count - 1, points.Count - 2, points.Count - board.Columns - 1);
        if (firstTile is not { } first || lastTile is not { } last || Math.Abs(last - first) < 35)
            return (BoardOrientation.Detected, false);
        return (last > first ? BoardOrientation.HalfTurn : BoardOrientation.Detected, true);

        double? OuterTileLuminance(int index, int across, int down)
        {
            var corner = points[index];
            var x = (int)Math.Round(2 * corner.X - (points[across].X + points[down].X) / 2);
            var y = (int)Math.Round(2 * corner.Y - (points[across].Y + points[down].Y) / 2);
            if (x < 1 || y < 1 || x >= image.Width - 1 || y >= image.Height - 1) return null;
            var channels = image.PixelFormat.BytesPerPixel();
            var sum = 0;
            for (var row = y - 1; row <= y + 1; row++)
                foreach (var pixel in pixels.GetRowSpan(row).Slice((x - 1) * channels, 3 * channels)) sum += pixel;
            return sum / (9.0 * channels);
        }
    }
}
