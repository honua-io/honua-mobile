// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers.Binary;
using System.Text.Json;
using Honua.Sdk.Geometry;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Parsed OGC GeoPackage Standard Binary header metadata (<c>GP</c> v1).
/// </summary>
internal readonly record struct GeoPackageBinaryHeader(
    byte Magic0,
    byte Magic1,
    byte Version,
    byte Flags,
    int SrsId,
    double[] Envelope,
    int HeaderByteLength)
{
    public bool IsStandardBinary => ((Flags >> 5) & 0x01) == 0;

    public bool IsEmpty => ((Flags >> 4) & 0x01) == 1;

    public int EnvelopeIndicator => (Flags >> 1) & 0x07;

    public bool IsLittleEndian => (Flags & 0x01) == 1;
}

/// <summary>
/// Encodes and decodes OGC GeoPackage Standard Binary geometry blobs (<c>GeoPackageBinaryHeader</c> + ISO WKB)
/// using <c>Honua.Sdk.Geometry</c> and <c>NetTopologySuite</c>.
/// </summary>
internal static class GeoPackageBinaryGeometry
{
    public const byte MagicByte0 = 0x47; // 'G'
    public const byte MagicByte1 = 0x50; // 'P'
    public const byte HeaderVersion = 0x00;

    public static Geometry? TryParseGeometry(JsonElement root)
    {
        if (!root.TryGetProperty("geometry", out var geometryElement) ||
            geometryElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            if (geometryElement.TryGetProperty("type", out var typeElement) &&
                typeElement.ValueKind == JsonValueKind.String)
            {
                return GeoJsonGeometryConverter.ReadGeometry(geometryElement);
            }

            return GeoServicesGeometryConverter.ReadGeometry(geometryElement);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    public static string GetOgcGeometryTypeName(Geometry? geometry)
        => geometry switch
        {
            Point => "POINT",
            LineString => "LINESTRING",
            Polygon => "POLYGON",
            MultiPoint => "MULTIPOINT",
            MultiLineString => "MULTILINESTRING",
            MultiPolygon => "MULTIPOLYGON",
            GeometryCollection => "GEOMETRYCOLLECTION",
            _ => "GEOMETRY",
        };

    public static byte[] Encode(Geometry geometry, int srsId)
    {
        ArgumentNullException.ThrowIfNull(geometry);

        var isEmpty = geometry.IsEmpty;
        var hasZ = !isEmpty && HasFiniteZ(geometry);
        var hasM = !isEmpty && HasFiniteM(geometry);

        var wkbWriter = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: hasZ, emitM: hasM)
        {
            Strict = true,
        };
        var wkb = wkbWriter.Write(geometry);

        int envelopeIndicator;
        int envelopeDoubles;
        if (isEmpty)
        {
            envelopeIndicator = 0;
            envelopeDoubles = 0;
        }
        else if (hasZ && hasM)
        {
            envelopeIndicator = 4;
            envelopeDoubles = 8;
        }
        else if (hasZ)
        {
            envelopeIndicator = 2;
            envelopeDoubles = 6;
        }
        else if (hasM)
        {
            envelopeIndicator = 3;
            envelopeDoubles = 6;
        }
        else
        {
            envelopeIndicator = 1;
            envelopeDoubles = 4;
        }

        var flags = (byte)(((isEmpty ? 1 : 0) << 4) | (envelopeIndicator << 1) | 0x01);
        var headerLength = 8 + (envelopeDoubles * sizeof(double));
        var output = new byte[headerLength + wkb.Length];
        var span = output.AsSpan();

        span[0] = MagicByte0;
        span[1] = MagicByte1;
        span[2] = HeaderVersion;
        span[3] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), srsId);

        if (!isEmpty)
        {
            var env = geometry.EnvelopeInternal;
            var offset = 8;
            BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset, 8), env.MinX);
            offset += 8;
            BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset, 8), env.MaxX);
            offset += 8;
            BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset, 8), env.MinY);
            offset += 8;
            BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset, 8), env.MaxY);
            offset += 8;

            if (hasZ)
            {
                ComputeZRange(geometry, out var minZ, out var maxZ);
                BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset, 8), minZ);
                offset += 8;
                BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset, 8), maxZ);
                offset += 8;
            }

            if (hasM)
            {
                ComputeMRange(geometry, out var minM, out var maxM);
                BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset, 8), minM);
                offset += 8;
                BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset, 8), maxM);
            }
        }

        wkb.CopyTo(span[headerLength..]);
        return output;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> blob,
        out GeoPackageBinaryHeader header,
        out Geometry? geometry)
    {
        header = default;
        geometry = null;

        if (blob.Length < 8 || blob[0] != MagicByte0 || blob[1] != MagicByte1)
        {
            return false;
        }

        var version = blob[2];
        var flags = blob[3];
        if (version != HeaderVersion || ((flags >> 5) & 0x01) != 0)
        {
            return false;
        }

        var isLittleEndian = (flags & 0x01) == 1;
        var envelopeIndicator = (flags >> 1) & 0x07;

        var envelopeCount = envelopeIndicator switch
        {
            0 => 0,
            1 => 4,
            2 or 3 => 6,
            4 => 8,
            _ => -1,
        };
        if (envelopeCount < 0)
        {
            return false;
        }

        var headerLength = 8 + (envelopeCount * sizeof(double));
        if (blob.Length < headerLength)
        {
            return false;
        }

        var srsId = isLittleEndian
            ? BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(4, 4))
            : BinaryPrimitives.ReadInt32BigEndian(blob.Slice(4, 4));

        var envelope = new double[envelopeCount];
        for (var i = 0; i < envelopeCount; i++)
        {
            var slice = blob.Slice(8 + (i * sizeof(double)), sizeof(double));
            envelope[i] = isLittleEndian
                ? BinaryPrimitives.ReadDoubleLittleEndian(slice)
                : BinaryPrimitives.ReadDoubleBigEndian(slice);
        }

        var parsedHeader = new GeoPackageBinaryHeader(
            blob[0],
            blob[1],
            version,
            flags,
            srsId,
            envelope,
            headerLength);

        var wkbBytes = blob[headerLength..].ToArray();
        if (wkbBytes.Length > 0)
        {
            try
            {
                var reader = new WKBReader();
                geometry = reader.Read(wkbBytes);
            }
            catch (Exception ex) when (ex is ParseException or IOException or ArgumentException or IndexOutOfRangeException or EndOfStreamException or NotSupportedException or InvalidOperationException)
            {
                geometry = null;
                return false;
            }
        }

        header = parsedHeader;
        return true;
    }

    private static bool HasFiniteZ(Geometry geometry)
    {
        foreach (var coord in geometry.Coordinates)
        {
            if (double.IsFinite(coord.Z))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasFiniteM(Geometry geometry)
    {
        foreach (var coord in geometry.Coordinates)
        {
            if (double.IsFinite(coord.M))
            {
                return true;
            }
        }

        return false;
    }

    private static void ComputeZRange(Geometry geometry, out double minZ, out double maxZ)
    {
        minZ = double.PositiveInfinity;
        maxZ = double.NegativeInfinity;
        foreach (var coord in geometry.Coordinates)
        {
            if (double.IsFinite(coord.Z))
            {
                minZ = Math.Min(minZ, coord.Z);
                maxZ = Math.Max(maxZ, coord.Z);
            }
        }
    }

    private static void ComputeMRange(Geometry geometry, out double minM, out double maxM)
    {
        minM = double.PositiveInfinity;
        maxM = double.NegativeInfinity;
        foreach (var coord in geometry.Coordinates)
        {
            if (double.IsFinite(coord.M))
            {
                minM = Math.Min(minM, coord.M);
                maxM = Math.Max(maxM, coord.M);
            }
        }
    }
}
