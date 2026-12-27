using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Services;

/// <summary>
/// W09.6: reads the developer-only <c>Config/MetadataKeys.json</c>
/// embedded at build time and exposes it through
/// <see cref="IBuiltInMetadataKeys"/>. Singleton. Malformed JSON or
/// missing resource degrades to an empty dictionary (no exception,
/// no log dependency at composition time); providers resolve as
/// not-configured and the user can still configure them via the
/// DPAPI Settings card.
/// </summary>
internal sealed class BuiltInMetadataKeys : IBuiltInMetadataKeys
{
    // Must match the LogicalName in TorrServe.Windows.csproj's
    // <EmbeddedResource> item.
    private const string ResourceName = "TorrServe.Windows.BuiltIn.MetadataKeys.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly IReadOnlyDictionary<MetadataProvider, string> _keys;

    public BuiltInMetadataKeys() => _keys = Load();

    public string? GetApiKey(MetadataProvider provider)
        => _keys.TryGetValue(provider, out var key) && !string.IsNullOrWhiteSpace(key)
            ? key
            : null;

    private static IReadOnlyDictionary<MetadataProvider, string> Load()
    {
        try
        {
            var asm = typeof(BuiltInMetadataKeys).Assembly;
            using var stream = asm.GetManifestResourceStream(ResourceName);
            if (stream is null) return ImmutableDictionary<MetadataProvider, string>.Empty;
            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            if (string.IsNullOrWhiteSpace(json))
                return ImmutableDictionary<MetadataProvider, string>.Empty;
            var dto = JsonSerializer.Deserialize<BuiltInKeysDto>(json, JsonOptions);
            if (dto is null)
                return ImmutableDictionary<MetadataProvider, string>.Empty;

            var builder = ImmutableDictionary.CreateBuilder<MetadataProvider, string>();
            AddNonEmpty(builder, MetadataProvider.Tmdb, dto.TMDB);
            AddNonEmpty(builder, MetadataProvider.Omdb, dto.OMDb);
            AddNonEmpty(builder, MetadataProvider.Kinopoisk, dto.Kinopoisk);
            return builder.ToImmutable();
        }
        catch (JsonException)
        {
            // Malformed embedded resource — degrade to empty. The user can
            // still configure providers via the DPAPI Settings card.
            return ImmutableDictionary<MetadataProvider, string>.Empty;
        }
    }

    private static void AddNonEmpty(
        ImmutableDictionary<MetadataProvider, string>.Builder builder,
        MetadataProvider provider,
        string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) builder.Add(provider, value);
    }

    private sealed class BuiltInKeysDto
    {
        [JsonPropertyName("TMDB")] public string? TMDB { get; set; }
        [JsonPropertyName("OMDB")] public string? OMDb { get; set; }
        [JsonPropertyName("Kinopoisk")] public string? Kinopoisk { get; set; }
    }
}
