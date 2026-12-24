using System.Text.Json;
using System.Text.Json.Serialization;

namespace MixLoom.Host.Contracts;

/// <summary>
/// 宿主与页面共用的序列化约定：camelCase 字段名，枚举用小驼峰字符串。
/// 界面只认这套 JSON，不感知任何 C# 类型。
/// </summary>
internal static class HostJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
