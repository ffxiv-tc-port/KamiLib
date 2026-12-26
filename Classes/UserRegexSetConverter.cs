using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KamiLib.Classes;

/// <summary>
/// 讀 <c>HashSet&lt;UserRegex&gt;</c> 時，同一段文字在整個插件生命週期共用同一個已建好的 Regex。
/// 角色設定每次登入都整份重讀，而預設反序列化每讀一條就建一次 NonBacktracking Regex（每條約 0.2 MB 暫存）。
/// 用法：在屬性上標 <c>[JsonConverter(typeof(UserRegexSetConverter))]</c>。
/// </summary>
/// <remarks>
/// 結果與預設反序列化相同：Regex 由同一個 <see cref="UserRegex(string, RegexOptions)"/> 建出、不可變且可跨執行緒比對，
/// <see cref="Regex.ToString"/> 就是原文字。只有 <c>{"Text": 字串}</c> 一種形狀走快取，其餘逐筆交回預設反序列化。
/// 預設做法每條都是不同的 Regex 物件，同一份清單裡重複的文字不會被 HashSet 合併；快取物件會相等，所以重複時改建新的。
/// 寫出＝逐筆預設序列化的陣列（不支援 ReferenceHandler）；快取只在讀檔時填，設定介面打字走 UpdateText、不進快取。
/// </remarks>
public sealed class UserRegexSetConverter : JsonConverter<HashSet<UserRegex>> {
    private static readonly ConcurrentDictionary<string, Regex> Built = new(StringComparer.Ordinal);

    public override HashSet<UserRegex> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        // 不委派回 HashSet 的預設反序列化：本轉換器若被加進 options.Converters，委派會無限遞迴。
        if (root.ValueKind is not JsonValueKind.Array) throw new JsonException($"The JSON value could not be converted to {typeToConvert}.");

        var set = new HashSet<UserRegex>();
        foreach (var element in root.EnumerateArray()) {
            if (TryGetText(element, options) is not { } text) {
                set.Add(element.Deserialize<UserRegex>(options));
                continue;
            }

            if (!set.Add(FromText(text))) set.Add(new UserRegex(text));
        }

        return set;
    }

    public override void Write(Utf8JsonWriter writer, HashSet<UserRegex> value, JsonSerializerOptions options) {
        writer.WriteStartArray();
        foreach (var regex in value) JsonSerializer.Serialize(writer, regex, options);
        writer.WriteEndArray();
    }

    private static UserRegex FromText(string text) {
        if (Built.TryGetValue(text, out var regex)) return new UserRegex(regex);

        var built = new UserRegex(text);
        if (built.Regex is not null) Built.TryAdd(text, built.Regex);
        return built;
    }

    // 預設反序列化屬性名區分大小寫；有命名策略、或不是剛好一個 "Text" 字串屬性就回 null（交給預設路徑）。
    private static string? TryGetText(JsonElement element, JsonSerializerOptions options) {
        if (options.PropertyNamingPolicy is not null || element.ValueKind is not JsonValueKind.Object) return null;

        string? text = null;
        var count = 0;
        foreach (var property in element.EnumerateObject()) {
            if (++count > 1 || property.Name != nameof(UserRegex.Text) || property.Value.ValueKind is not JsonValueKind.String) return null;
            text = property.Value.GetString();
        }

        return text;
    }
}
