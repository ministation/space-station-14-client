using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Content.Android.Launcher.Models;

public sealed record EngineManifestEntry(string Version, string Url, string Sha256, long Size);

/// <summary>
/// Android engine bundles published at https://cdn.ministation.ru/android/engine/manifest.json.
/// Shape: {"engines":{"300.0.0":{"url":"...","sha256":"64 hex chars","size":123}}}. Unknown fields are ignored.
/// </summary>
public sealed class EngineManifest
{
    public IReadOnlyDictionary<string, EngineManifestEntry> Engines { get; }

    private EngineManifest(Dictionary<string, EngineManifestEntry> engines)
    {
        Engines = engines;
    }

    public bool TryGet(string? version, out EngineManifestEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(version) && Engines.TryGetValue(version.Trim(), out var found))
        {
            entry = found;
            return true;
        }

        entry = null!;
        return false;
    }

    public static EngineManifest? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (!TryGetProperty(root, "engines", out var enginesElement) ||
                enginesElement.ValueKind != JsonValueKind.Object)
                return null;

            var engines = new Dictionary<string, EngineManifestEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in enginesElement.EnumerateObject())
            {
                var version = property.Name?.Trim();
                if (string.IsNullOrEmpty(version) || property.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var url = GetString(property.Value, "url");
                if (string.IsNullOrWhiteSpace(url))
                    continue;

                var sha256 = GetString(property.Value, "sha256")?.Trim() ?? string.Empty;
                var size = GetInt64(property.Value, "size");
                engines[version] = new EngineManifestEntry(version, url.Trim(), sha256, size < 0 ? 0 : size);
            }

            return engines.Count > 0 ? new EngineManifest(engines) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string name)
    {
        return TryGetProperty(obj, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static long GetInt64(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return number;
        return 0;
    }
}
