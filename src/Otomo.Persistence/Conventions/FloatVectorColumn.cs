using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Otomo.Persistence.Conventions;

/// <summary>
/// Stores a <c>float[]</c> as little-endian bytes (<c>BLOB</c> on SQLite, <c>bytea</c> on PostgreSQL), so both providers
/// share one schema without a vector extension. Vectors are compared in memory, never in SQL (spec 31 §6.3).
/// </summary>
public sealed class FloatVectorConverter() : ValueConverter<float[], byte[]>(
    v => ToBytes(v),
    b => FromBytes(b))
{
    private static byte[] ToBytes(float[] vector)
    {
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("Vectors are stored little-endian.");
        }
        return MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();
    }

    private static float[] FromBytes(byte[] bytes)
    {
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("Vectors are stored little-endian.");
        }
        return MemoryMarshal.Cast<byte, float>(bytes).ToArray();
    }
}

/// <summary>Compares vectors element by element, so a changed vector is saved.</summary>
public sealed class FloatVectorComparer() : ValueComparer<float[]>(
    (a, b) => Same(a, b),
    v => Hash(v),
    v => v.ToArray())
{
    private static bool Same(float[]? a, float[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    private static int Hash(float[] v) => v.Length == 0 ? 0 : HashCode.Combine(v.Length, v[0], v[^1]);
}
