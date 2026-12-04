using System.Buffers;
using System.Numerics.Tensors;

namespace Weather.Core;

/// <summary>
/// Wind is stored as eastward (u) and northward (v) components because direction cannot be
/// interpolated directly (averaging 350 and 10 degrees would give 180).
/// Met Office direction is meteorological: the direction the wind blows FROM, clockwise from north.
/// </summary>
public static class Wind
{
    public static (float U, float V) ToComponents(float speed, float fromDirectionDeg)
    {
        var rad = fromDirectionDeg * Math.PI / 180.0;
        return ((float)(-speed * Math.Sin(rad)), (float)(-speed * Math.Cos(rad)));
    }

    /// <summary>
    /// Vectorised form of <see cref="ToComponents(float, float)"/> for whole fields.
    /// Outputs <paramref name="u"/> and <paramref name="v"/> must not overlap each other, but either may overlap the inputs.
    /// </summary>
    public static void ToComponents(ReadOnlySpan<float> speed, ReadOnlySpan<float> fromDirectionDeg, Span<float> u, Span<float> v)
    {
        var n = speed.Length;
        if (fromDirectionDeg.Length != n || u.Length != n || v.Length != n)
        {
            throw new ArgumentException("Speed, direction, u and v must have the same length.");
        }

        if (n == 0)
        {
            return;
        }

        if (u.Overlaps(v))
        {
            throw new ArgumentException("u and v buffers must not overlap.");
        }

        // After converting fromDirectionDeg into radians (pooled scratch), speed is the only live input
        // and u/v are disjoint. Stage sin/cos into scratch only for outputs that overlap speed.
        var stageU = u.Overlaps(speed);
        var stageV = v.Overlaps(speed);
        var scratch = ArrayPool<float>.Shared.Rent(checked((1 + (stageU ? 1 : 0) + (stageV ? 1 : 0)) * n));
        try
        {
            var radians = scratch.AsSpan(0, n);
            var offset = n;
            var sin = stageU ? scratch.AsSpan(offset, n) : u;
            if (stageU)
            {
                offset += n;
            }

            var cos = stageV ? scratch.AsSpan(offset, n) : v;

            TensorPrimitives.Multiply(fromDirectionDeg, MathF.PI / 180f, radians);
            TensorPrimitives.SinCos(radians, sin, cos);
            TensorPrimitives.Multiply(sin, speed, sin);
            TensorPrimitives.Multiply(cos, speed, cos);
            TensorPrimitives.Negate(sin, u);
            TensorPrimitives.Negate(cos, v);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(scratch);
        }
    }

    /// <summary>
    /// Converts speed and meteorological direction to u (eastward) and v (northward) components in place,
    /// overwriting <paramref name="speedToU"/> with u and <paramref name="directionToV"/> with v.
    /// </summary>
    public static void ToComponentsInPlace(Span<float> speedToU, Span<float> directionToV) =>
        ToComponents(speedToU, directionToV, speedToU, directionToV);

    public static (double Speed, double FromDirectionDeg) FromComponents(double u, double v)
    {
        var speed = Math.Sqrt(u * u + v * v);
        var dir = Math.Atan2(-u, -v) * 180.0 / Math.PI;
        return (speed, (dir + 360.0) % 360.0);
    }
}
