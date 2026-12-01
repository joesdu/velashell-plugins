using System.Globalization;
using MongoDB.Bson;
using VelaShell.Plugin.Mongo.Bson;

namespace VelaShell.Plugin.Mongo.Transfer;

/// <summary>
/// BSON 值 → CSV / Excel 单元格文本。与网格的 <see cref="BsonText.Cell" /> 不同:
/// 这里的文本是**给下游程序读的**,所以数值不带千分位、字符串不截断不压行、容器写完整的 JSON。
/// </summary>
internal static class CellFormatter
{
    /// <summary>本地时间格式。</summary>
    public const string LocalFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>格式化一个单元格。</summary>
    /// <param name="value">值;<see langword="null" /> = 字段缺失。</param>
    /// <param name="conversion">换算。</param>
    /// <param name="nullAsEmpty">null 写成空(否则写 <c>null</c>)。</param>
    public static string Format(BsonValue? value, CellConversion conversion, bool nullAsEmpty)
    {
        return BsonKinds.Of(value) switch
        {
            BsonKind.Missing => "",
            BsonKind.Null => nullAsEmpty ? "" : "null",
            BsonKind.ObjectId => value!.AsObjectId.ToString(),
            BsonKind.String => value!.AsString,
            BsonKind.Int32 => conversion == CellConversion.Fixed2
                                ? value!.AsInt32.ToString("0.00", CultureInfo.InvariantCulture)
                                : value!.AsInt32.ToString(CultureInfo.InvariantCulture),
            BsonKind.Int64 => conversion == CellConversion.Fixed2
                                ? value!.AsInt64.ToString("0.00", CultureInfo.InvariantCulture)
                                : value!.AsInt64.ToString(CultureInfo.InvariantCulture),
            BsonKind.Double => conversion == CellConversion.Fixed2 && double.IsFinite(value!.AsDouble)
                                ? value.AsDouble.ToString("0.00", CultureInfo.InvariantCulture)
                                : BsonText.FormatDouble(value!.AsDouble, forceDecimalPoint: false),
            BsonKind.Decimal128 => FormatDecimal(value!.AsDecimal128, conversion == CellConversion.Fixed2),
            BsonKind.Boolean => value!.AsBoolean ? "true" : "false",
            BsonKind.Date => conversion == CellConversion.IsoTime ? BsonText.IsoDate(value!) : LocalDate(value!),
            BsonKind.Object or BsonKind.Array => BsonText.Compact(value!, EjsonMode.Relaxed),
            BsonKind.Uuid => value!.AsBsonBinaryData.ToGuid().ToString(),
            BsonKind.Binary => Convert.ToBase64String(value!.AsBsonBinaryData.Bytes),
            BsonKind.Regex => value!.AsBsonRegularExpression.ToString(),
            BsonKind.Timestamp => $"Timestamp({value!.AsBsonTimestamp.Timestamp}, {value.AsBsonTimestamp.Increment})",
            _ => BsonText.Literal(value!),
        };
    }

    /// <summary>Decimal128 → 文本;<paramref name="fixed2" /> 时四舍五入到两位(远离零)。</summary>
    public static string FormatDecimal(Decimal128 value, bool fixed2)
    {
        string raw = value.ToString();
        if (!fixed2)
        {
            return raw;
        }
        return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsed)
            ? Math.Round(parsed, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture)
            : raw;
    }

    /// <summary>本地时间;超出 .NET 可表示范围的毫秒值给 ISO 串。</summary>
    public static string LocalDate(BsonValue value)
    {
        long ms = value.AsBsonDateTime.MillisecondsSinceEpoch;
        if (ms is < -62135596800000L or > 253402300799999L)
        {
            return ms.ToString(CultureInfo.InvariantCulture);
        }
        return DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString(LocalFormat, CultureInfo.InvariantCulture);
    }

    /// <summary>double 能精确表示的最大整数(2^53);再大 Excel 里就变了样(9007199254740993 → …992)。</summary>
    private const long MaxExactInteger = 1L << 53;

    /// <summary>
    /// 数值单元格(Excel 里写成数字而不是文本,才能求和排序)。不是数值或换算成文本时返回 <see langword="null" />。
    /// Excel 的数字就是 double:超过 2^53 的 Int64、有效位数超过 double 的 Decimal128 写成数字会被悄悄改值,
    /// 这些返回 <see langword="null" />,由调用方写成文本(原样的全精度)。
    /// </summary>
    public static double? Number(BsonValue? value, CellConversion conversion) => BsonKinds.Of(value) switch
    {
        BsonKind.Int32 => value!.AsInt32,
        BsonKind.Int64 when value!.AsInt64 is >= -MaxExactInteger and <= MaxExactInteger => value.AsInt64,
        BsonKind.Double when double.IsFinite(value!.AsDouble) => conversion == CellConversion.Fixed2
            ? Math.Round(value.AsDouble, 2, MidpointRounding.AwayFromZero)
            : value.AsDouble,
        BsonKind.Decimal128 when decimal.TryParse(value!.AsDecimal128.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal d) =>
            ExactDouble(conversion == CellConversion.Fixed2 ? Math.Round(d, 2, MidpointRounding.AwayFromZero) : d),
        _ => null
    };

    /// <summary>decimal → double,往返不变才给(<c>0.0035</c> 可以;<c>1234567890.123456789</c> 不行)。</summary>
    private static double? ExactDouble(decimal value)
    {
        // 比较最短往返文本(Excel 显示的也是它):(decimal)double 会带出二进制尾数,0.0035 都对不上。
        double converted = (double)value;
        return decimal.TryParse(converted.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal back)
               && back == value
            ? converted
            : null;
    }
}
