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
        // The first and last vertices are fixed. Checking only distance from the arc to its
        // chord can accept a chord which extends past the saved endpoints.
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
            double remainingError = maxError - SagittaBound(arc.SweepRadians / count);
            var previous = Start;
            double previousError = startError;
            PlaPlanPoint[]? points = null;
            for (int i = 1; i <= count; i++)
            {
                double offset = arc.SweepRadians * i / count;
                PlaPlanPoint point;
                double error;
                if (i == count)
                {
                    point = End;
                    error = endError;
                }
                else
                {
                    var (sin, cos) = Math.SinCos(startAngle + offset);
                    point = new(arc.Center.X + arc.Radius * cos, arc.Center.Y + arc.Radius * sin);
                    error = EndpointError(point, offset, 2 * machineEpsilon * Math.Abs(offset));
                }
                if (point == previous || !double.IsFinite(point.X) || !double.IsFinite(point.Y)
                    || !(error <= maxError)) return null;

                // The worst endpoint displacement is a cheap sufficient bound, not the actual distance
                // to the rounded segment. Once its individual vertices are within tolerance of their
                // corresponding arc points, try to verify that segment before adding more vertices.
                if (!(Math.Max(previousError, error) <= remainingError)
                    && !VerifyRoundedChord(previous, point, i - 1, count)) return null;

                // Do not allocate a large path if its first chord already fails verification.
                points ??= new PlaPlanPoint[count + 1];
                points[i - 1] = previous;
                points[i] = point;
                previous = point;
                previousError = error;
            }
            return Array.AsReadOnly(points!);
        }

        double SagittaBound(double step)
        {
            double sine = Math.Sin(step / 4);
            return (arc.Radius * sine) * (2 * sine) * (1 + 8 * machineEpsilon);
        }

        bool VerifyRoundedChord(PlaPlanPoint first, PlaPlanPoint last, int index, int count)
        {
            // Bound the curve against the same rounded segment, using ideal sub-chords only for
            // verification. Distance to a segment is convex, so the largest endpoint distance plus
            // the ideal sub-chord's sagitta bounds the entire corresponding circular arc.
            int remainingChecks = 128;
            double left = DistanceAt(index, count);
            double right = DistanceAt(index + 1, count);
            return VerifyInterval(index, count, left, right, depth: 0);

            bool VerifyInterval(long numerator, long denominator, double leftDistance, double rightDistance, int depth)
            {
                double worst = Math.Max(leftDistance, rightDistance);
                if (!(worst <= maxError)) return false;
                if (worst <= maxError - SagittaBound(arc.SweepRadians / denominator)) return true;
                if (depth == 16 || remainingChecks-- <= 0) return false;

                long twiceNumerator = numerator * 2, twiceDenominator = denominator * 2;
                double middle = DistanceAt(twiceNumerator + 1, twiceDenominator);
                return VerifyInterval(twiceNumerator, twiceDenominator, leftDistance, middle, depth + 1)
                    && VerifyInterval(twiceNumerator + 1, twiceDenominator, middle, rightDistance, depth + 1);
            }

            double DistanceAt(long numerator, long denominator)
            {
                // Each rational subdivision is evaluated directly; no accumulation of angle increments.
                double offset = numerator == denominator ? arc.SweepRadians : arc.SweepRadians * numerator / denominator;
                double offsetError = numerator == 0 || numerator == denominator ? 0 : 2 * machineEpsilon * Math.Abs(offset);
                if (numerator == denominator && arc.SweepRadians == Math.Tau) offset = 0;

                double dx = last.X - first.X, dy = last.Y - first.Y;
                double length = double.Hypot(dx, dy);
                if (!(length > 0 && double.IsFinite(length))) return double.PositiveInfinity;
                var (x, y, uncertainty) = EndpointDifference(first, offset, offsetError);
                double fraction = Math.Clamp(Math.FusedMultiplyAdd(x, dx / length, y * (dy / length)) / length, 0, 1);
                double tailX = SumTail(last.X, -first.X, dx), tailY = SumTail(last.Y, -first.Y, dy);

                // Express the chosen affine point of the actual segment relative to the nearer end.
                // Any finite fraction in [0,1] is a valid witness; projection rounding cannot
                // underestimate distance because we evaluate that witness with compensation.
                if (fraction > 0.5)
                {
                    (x, y, uncertainty) = EndpointDifference(last, offset, offsetError);
                    fraction = 1 - fraction;
                    dx = -dx; dy = -dy;
                    tailX = -tailX; tailY = -tailY;
                }
                double rx = Math.FusedMultiplyAdd(-fraction, dx, x) - fraction * tailX;
                double ry = Math.FusedMultiplyAdd(-fraction, dy, y) - fraction * tailY;
                double rounding = 8 * machineEpsilon * (Math.Abs(x) + Math.Abs(y)
                    + fraction * Math.Abs(dx) + fraction * Math.Abs(dy) + Math.Abs(rx) + Math.Abs(ry));
                return double.Hypot(rx, ry) + uncertainty + rounding;
            }
        }

        double EndpointError(PlaPlanPoint point, double offset, double offsetError)
        {
            var (x, y, uncertainty) = EndpointDifference(point, offset, offsetError);
            return double.Hypot(x, y) + uncertainty;
        }

        (double X, double Y, double Uncertainty) EndpointDifference(PlaPlanPoint point, double offset, double offsetError)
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
            double uncertainty = radius * angularError + roundoff;
            return xDominant ? (bigError, smallError, uncertainty) : (smallError, bigError, uncertainty);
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
