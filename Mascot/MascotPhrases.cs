using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fukumieki;

internal enum MascotScenario
{
    Greeting,
    Idle,
    HideConfirmation,
    AutoClosePosition,
    TrailingStopPosition,
    ClosePositionConfirmation,
    CloseAccountPositionConfirmation,
    CloseAllPositionsConfirmation,
    DailyProfitTarget,
    DailyProfitProtection,
    DailyLossWarning,
    DailyLossLimit,
    FatalLossLimit
}

internal static class MascotPhrases
{
    private const string ResourceName = "Fukumieki.Mascot.Phrases.ru.json";
    private static readonly Lazy<Dictionary<MascotScenario, string[]>> Catalog = new(LoadCatalog);

    internal static string Pick(MascotScenario scenario, string? previous = null)
    {
        var phrases = Catalog.Value[scenario];
        var previousIndex = previous is null ? -1 : Array.IndexOf(phrases, previous);
        if (previousIndex < 0 || phrases.Length == 1)
            return phrases[Random.Shared.Next(phrases.Length)];

        var index = Random.Shared.Next(phrases.Length - 1);
        return phrases[index < previousIndex ? index : index + 1];
    }

    private static Dictionary<MascotScenario, string[]> LoadCatalog()
    {
        using var stream = typeof(MascotPhrases).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException($"Missing mascot phrases resource '{ResourceName}'.");
        var options = new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter<MascotScenario>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };
        var catalog = JsonSerializer.Deserialize<Dictionary<MascotScenario, string[]>>(stream, options)
            ?? throw new InvalidDataException("The mascot phrase catalog is empty.");
        foreach (var scenario in Enum.GetValues<MascotScenario>())
        {
            if (!catalog.TryGetValue(scenario, out var phrases) || phrases is not { Length: > 0 } ||
                phrases.Any(string.IsNullOrWhiteSpace) || phrases.Distinct(StringComparer.Ordinal).Count() != phrases.Length)
                throw new InvalidDataException($"Mascot scenario '{scenario}' requires non-empty, unique phrases.");
        }
        return catalog;
    }
}
