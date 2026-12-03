namespace RvmSharp.XRSlicing.IO;

using System.Globalization;
using System.Text;

/// <summary>
/// The compact native instance CSV (<c>RvmCompactInstances</c>, schema version 1) that rvmConvert writes
/// and every later stage reads: column layout, a quote-aware field splitter for UTF-8 lines and the
/// number formatting of the Python stages (<c>format(x, ".9g")</c>).
/// </summary>
public static class CompactCsv
{
    public static readonly string[] Columns =
    [
        "instanceId", "templateId", "kind", "converterRepresentation",
        "colorR", "colorG", "colorB", "colorA",
        "m11", "m12", "m13", "m14", "m21", "m22", "m23", "m24",
        "m31", "m32", "m33", "m34", "m41", "m42", "m43", "m44",
        "translationX", "translationY", "translationZ", "rotationX", "rotationY", "rotationZ", "rotationW",
        "scaleX", "scaleY", "scaleZ", "transformDecomposable",
        "localMinX", "localMinY", "localMinZ", "localMaxX", "localMaxY", "localMaxZ",
        "worldMinX", "worldMinY", "worldMinZ", "worldMaxX", "worldMaxY", "worldMaxZ",
        "sourceId", "sourceObjectId", "processingAttributesJson", "Area", "Discipline",
    ];

    public const string DeformVariantColumn = "deformVariant";

    public const int InstanceId = 0;
    public const int TemplateId = 1;
    public const int Kind = 2;
    public const int ConverterRepresentation = 3;
    public const int ColorFirst = 4;
    public const int MatrixFirst = 8;
    public const int TranslationFirst = 24;
    public const int RotationFirst = 27;
    public const int ScaleFirst = 31;
    public const int TransformDecomposable = 34;
    public const int LocalFirst = 35;
    public const int WorldFirst = 41;
    public const int SourceId = 47;
    public const int SourceObjectId = 48;
    public const int ProcessingAttributes = 49;
    public const int Area = 50;
    public const int Discipline = 51;

    public static string HeaderLine(bool withVariant) =>
        string.Join(',', withVariant ? [.. Columns, DeformVariantColumn] : Columns);

    /// <summary>Splits one CSV line into field ranges (quotes kept in the ranges, like the source text).</summary>
    public static int Split(ReadOnlySpan<byte> line, Span<Range> fields)
    {
        var count = 0;
        var start = 0;
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == (byte)'"')
                quoted = !quoted;
            else if (c == (byte)',' && !quoted)
            {
                if (count == fields.Length)
                    throw new InvalidDataException("Too many CSV fields");
                fields[count++] = start..i;
                start = i + 1;
            }
        }
        if (count == fields.Length)
            throw new InvalidDataException("Too many CSV fields");
        fields[count++] = start..line.Length;
        return count;
    }

    /// <summary>The unquoted text of a field.</summary>
    public static string Text(ReadOnlySpan<byte> field)
    {
        if (field.Length >= 2 && field[0] == (byte)'"' && field[^1] == (byte)'"')
            return Encoding.UTF8.GetString(field[1..^1]).Replace("\"\"", "\"");
        return Encoding.UTF8.GetString(field);
    }

    public static double Number(ReadOnlySpan<byte> field)
    {
        if (!double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException($"Invalid number '{Encoding.UTF8.GetString(field)}'");
        return value;
    }

    /// <summary>Like Python's <c>format(value, ".9g")</c>.</summary>
    public static string Format(double value)
    {
        Span<byte> buffer = stackalloc byte[32];
        var written = FormatTo(value, buffer);
        return Encoding.ASCII.GetString(buffer[..written]);
    }

    /// <summary><see cref="Format"/> as ASCII into <paramref name="destination"/>; returns the bytes written.</summary>
    public static int FormatTo(double value, Span<byte> destination)
    {
        if (!value.TryFormat(destination, out var written, "G9", CultureInfo.InvariantCulture))
            throw new ArgumentException("Destination too small");
        var exponent = destination[..written].IndexOf((byte)'E');
        if (exponent < 0)
            return written;
        // G9 writes E+NN / E-NN with at least two digits; Python writes e+NN / e-NN the same way
        destination[exponent] = (byte)'e';
        var digits = exponent + 2;
        var firstNonZero = digits;
        while (firstNonZero < written - 2 && destination[firstNonZero] == (byte)'0')
            firstNonZero++;
        if (firstNonZero > digits)
        {
            destination[firstNonZero..written].CopyTo(destination[digits..]);
            written -= firstNonZero - digits;
        }
        return written;
    }

    /// <summary>Like Python's <c>format(value, ".6g")</c>.</summary>
    public static string Format6(double value)
    {
        var text = value.ToString("G6", CultureInfo.InvariantCulture);
        var exponent = text.IndexOf('E');
        if (exponent < 0)
            return text;
        var mantissa = text[..exponent];
        var sign = text[exponent + 1];
        var digits = text[(exponent + 2)..].TrimStart('0');
        if (digits.Length < 2)
            digits = digits.PadLeft(2, '0');
        return $"{mantissa}e{sign}{digits}";
    }

    /// <summary>A field value written as CSV, quoted when it needs to be.</summary>
    public static string Quote(string value) =>
        value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
}
