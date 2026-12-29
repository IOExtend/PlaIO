using System.Text.Json.Serialization;

namespace PlaIO.Model;

/// <summary>A saved straight or circular grid axis in project plan coordinates.</summary>
/// <param name="Guid">The GUID of the placed grid object.</param>
/// <param name="Label">The saved label of the start marker.</param>
/// <param name="Start">The start point in project XY coordinates, in metres.</param>
/// <param name="End">The end point in project XY coordinates, in metres.</param>
/// <param name="HomeStoryIndex">The signed home story index when available.</param>
public sealed record PlaGridAxis(Guid Guid, string Label, PlaPlanPoint Start, PlaPlanPoint End, int? HomeStoryIndex)
{
    /// <summary>The saved elevation offset from the home story in metres, when available.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ElevationToHomeStory { get; internal init; }

    /// <summary>The elevation relative to project zero in metres, when the home story elevation is known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ElevationToProjectZero { get; internal init; }

    /// <summary>The circular geometry, when the axis follows an arc. Start and end follow its counterclockwise order.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlaGridArc? Arc { get; internal init; }

    // The decoded phase is not recoverable from endpoints rounded to project coordinates.
    internal double? ArcStartAngle { get; init; }
    internal double ArcStartAngleError { get; init; }

    /// <summary>The configured floor plan segment length in metres when the line is shown in segments.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FloorPlanSegmentLength { get; internal init; }

    /// <summary>Whether the saved floor plan display hides the axis line.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsFloorPlanLineHidden { get; internal init; }

    /// <summary>Samples the full reference axis as a polyline, with a maximum arc-to-chord error in metres.</summary>
    /// <param name="maxError">The positive, finite maximum error in metres.</param>
    /// <returns>Points in order, or null if no path within the tolerance can be verified with at most 65,536 representable points.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxError"/> is nonfinite or not positive.</exception>
    public IReadOnlyList<PlaPlanPoint>? Tessellate(double maxError)
    {
        if (!double.IsFinite(maxError) || maxError <= 0) throw new ArgumentOutOfRangeException(nameof(maxError));
        if (Arc is not { } arc) return [Start, End];

        double startAngle = ArcStartAngle ?? Math.Atan2(Start.Y - arc.Center.Y, Start.X - arc.Center.X);
        const int maxChords = 65_535;
        const double machineEpsilon = 2.220446049250313e-16;
        double maxStep = 4 * Math.Asin(Math.Sqrt(Math.Min(0.5, maxError / arc.Radius / 2)));
        double required = Math.Ceiling(arc.SweepRadians / Math.Min(Math.PI / 2, maxStep));
        if (!(required >= 1 && required <= maxChords)) return null;

        double startError = EndpointError(Start, 0, 0);
        double endError = arc.SweepRadians == Math.Tau ? startError : EndpointError(End, arc.SweepRadians, 0);
        if (!(startError <= maxError && endError <= maxError)) return null;

        // The initial chord count may use nearly all of the tolerance. Refine until rounded endpoints
        // also fit, including when halving the nominal sagitta would still select the same count.
        for (int count = (int)required; ; count = Math.Min(maxChords, count * 2))
        {
            if (Sample(count) is { } points) return points;
            if (count == maxChords) return null;
        }

        IReadOnlyList<PlaPlanPoint>? Sample(int count)
        {
            double quarterStepSine = Math.Sin(arc.SweepRadians / count / 4);
            double sagitta = arc.Radius * (2 * quarterStepSine * quarterStepSine);
            double remainingError = maxError - sagitta * (1 + 8 * machineEpsilon);
            if (!(startError <= remainingError && endError <= remainingError)) return null;

            var points = new PlaPlanPoint[count + 1];
            points[0] = Start;
            points[^1] = End;
            for (int i = 1; i < count; i++)
            {
                double offset = arc.SweepRadians * i / count;
                var (sin, cos) = Math.SinCos(startAngle + offset);
                var point = new PlaPlanPoint(arc.Center.X + arc.Radius * cos, arc.Center.Y + arc.Radius * sin);
                // Account for the multiply/divide rounding in the sample's parameter.
                double error = EndpointError(point, offset, 2 * machineEpsilon * Math.Abs(offset));
                if (!(error <= remainingError) || point == points[i - 1]) return null;
                points[i] = point;
            }
            if (points[^1] == points[^2]) return null;
            return Array.AsReadOnly(points);
        }

        double EndpointError(PlaPlanPoint point, double offset, double offsetError)
        {
            double angle = startAngle + offset;
            var (sin, cos) = Math.SinCos(angle);
            double angularError = ArcStartAngleError + offsetError + Math.Abs(SumTail(startAngle, offset, angle));
            // Use the smaller trigonometric component directly. Reconstruct the dominant component's
            // correction from the identity cos² + sin² = 1, avoiding a lost 1-cos(theta) near an axis.
            bool xDominant = Math.Abs(cos) >= Math.Abs(sin);
            double small = xDominant ? sin : cos, big = xDominant ? cos : sin;
            double bigCenter = xDominant ? arc.Center.X : arc.Center.Y;
            double smallCenter = xDominant ? arc.Center.Y : arc.Center.X;
            double bigPoint = xDominant ? point.X : point.Y;
            double smallPoint = xDominant ? point.Y : point.X;
            double radius = arc.Radius;
            double smallOffset = radius * small;
            double smallError = PositionError(smallCenter, smallOffset, smallPoint)
                + Math.FusedMultiplyAdd(radius, small, -smallOffset);

            double bigOffset = radius * big;
            double sign = Math.CopySign(1, big);
            double correction = smallOffset * (small / (1 + Math.Abs(big)));
            double bigCorrection = Math.FusedMultiplyAdd(radius, sign - big, -sign * correction);
            double bigError = PositionError(bigCenter, bigOffset, bigPoint)
                + Math.FusedMultiplyAdd(radius, big, -bigOffset) + bigCorrection;

            // Retain a roundoff budget for the trig values and the small correction's arithmetic;
            // near a cardinal axis it scales with the small component, not the whole radius.
            double roundoff = 8 * machineEpsilon * (Math.Abs(smallOffset) + Math.Abs(correction) + radius * Math.Abs(sign - big));
            return double.Hypot(bigError, smallError) + radius * angularError + roundoff;
        }

        // Error-free transform of a floating-point sum. In particular, a large local offset must not
        // erase a small project translation as it does in (point - center) - offset.
        static double SumTail(double a, double b, double sum)
        {
            double virtualB = sum - a;
            return (a - (sum - virtualB)) + (b - virtualB);
        }

        static double PositionError(double center, double offset, double point)
        {
            double sum = center + offset;
            return (sum - point) + SumTail(center, offset, sum);
        }
    }
}

/// <summary>The analytic geometry of a circular grid axis.</summary>
/// <param name="Center">The center in project XY coordinates, in metres.</param>
/// <param name="Radius">The radius in metres.</param>
/// <param name="SweepRadians">The positive counterclockwise sweep in radians.</param>
public readonly record struct PlaGridArc(PlaPlanPoint Center, double Radius, double SweepRadians);
