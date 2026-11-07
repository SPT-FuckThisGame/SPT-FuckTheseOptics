using System.Globalization;
using System.Text;
using UnityEngine;

namespace FuckTheseOptics.Diagnostics;

// capture.json value writers (docs/research/temporal-capture-format.md): invariant culture, round-trip floats, JSON null for non-finite values.
internal static class TemporalCaptureJson
{
    internal static void Float(StringBuilder sb, float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value)) sb.Append("null");
        else sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
    }

    internal static void Double(StringBuilder sb, double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) sb.Append("null");
        else sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
    }

    internal static void Doubles(StringBuilder sb, double a, double b, double c)
    {
        sb.Append('[');
        Double(sb, a);
        sb.Append(", ");
        Double(sb, b);
        sb.Append(", ");
        Double(sb, c);
        sb.Append(']');
    }

    internal static void Floats(StringBuilder sb, float a, float b)
    {
        sb.Append('[');
        Float(sb, a);
        sb.Append(", ");
        Float(sb, b);
        sb.Append(']');
    }

    internal static void Floats(StringBuilder sb, float a, float b, float c)
    {
        sb.Append('[');
        Float(sb, a);
        sb.Append(", ");
        Float(sb, b);
        sb.Append(", ");
        Float(sb, c);
        sb.Append(']');
    }

    internal static void Floats(StringBuilder sb, float a, float b, float c, float d)
    {
        sb.Append('[');
        Float(sb, a);
        sb.Append(", ");
        Float(sb, b);
        sb.Append(", ");
        Float(sb, c);
        sb.Append(", ");
        Float(sb, d);
        sb.Append(']');
    }

    internal static void Floats(StringBuilder sb, Vector2 value) => Floats(sb, value.x, value.y);

    internal static void Floats(StringBuilder sb, Vector3 value) => Floats(sb, value.x, value.y, value.z);

    internal static void Floats(StringBuilder sb, Vector4 value) => Floats(sb, value.x, value.y, value.z, value.w);

    // Row-major: m00, m01, m02, m03, m10, ... m33.
    internal static void Matrix(StringBuilder sb, in Matrix4x4 matrix)
    {
        sb.Append('[');
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
            {
                if (row + column > 0) sb.Append(", ");
                Float(sb, matrix[row, column]);
            }
        }

        sb.Append(']');
    }

    internal static void Bool(StringBuilder sb, bool value) => sb.Append(value ? "true" : "false");

    internal static void Integer(StringBuilder sb, long value) => sb.Append(value.ToString(CultureInfo.InvariantCulture));

    internal static void String(StringBuilder sb, string value)
    {
        if (value == null)
        {
            sb.Append("null");
            return;
        }

        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }

        sb.Append('"');
    }
}
