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

    /// <summary>Vectorised form of <see cref="ToComponents(float, float)"/> for whole fields.</summary>
    public static void ToComponents(ReadOnlySpan<float> speed, ReadOnlySpan<float> fromDirectionDeg, Span<float> u, Span<float> v)
    {
        var n = speed.Length;
        if (fromDirectionDeg.Length != n || u.Length != n || v.Length != n)
        {
            throw new ArgumentException("Speed, direction, u and v must have the same length.");
        }

        var buffer = ArrayPool<float>.Shared.Rent(n);
        try
        {
            var radians = buffer.AsSpan(0, n);
            TensorPrimitives.Multiply(fromDirectionDeg, MathF.PI / 180f, radians);
            TensorPrimitives.SinCos(radians, u, v);
            TensorPrimitives.Multiply(u, speed, u);
            TensorPrimitives.Negate(u, u);
            TensorPrimitives.Multiply(v, speed, v);
            TensorPrimitives.Negate(v, v);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    public static (double Speed, double FromDirectionDeg) FromComponents(double u, double v)
    {
        var speed = Math.Sqrt(u * u + v * v);
        var dir = Math.Atan2(-u, -v) * 180.0 / Math.PI;
        return (speed, (dir + 360.0) % 360.0);
    }
}
