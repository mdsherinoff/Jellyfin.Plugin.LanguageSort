using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanguageSort.Providers;

/// <summary>
/// Builds virtual language-based groupings from the Jellyfin library.
/// </summary>
public class LanguageCollectionProvider
{
    /// <summary>
    /// Group code used for items whose language could not be determined.
    /// </summary>
    public const string UnknownLanguageCode = "unknown";

    /// <summary>
    /// Display name of the unknown-language group.
    /// </summary>
    public const string UnknownLanguageName = "Unknown Language";

    /// <summary>
    /// How many episodes of a series to inspect before giving up on language detection.
    /// </summary>
    private const int EpisodeSampleSize = 5;

    private readonly ILibraryManager _libraryManager;
    private readonly TmdbOriginalLanguageClient _tmdbClient;
    private readonly ILogger<LanguageCollectionProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LanguageCollectionProvider"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="tmdbClient">Client for TMDb original-language lookups.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{LanguageCollectionProvider}"/> interface.</param>
    public LanguageCollectionProvider(
        ILibraryManager libraryManager,
        TmdbOriginalLanguageClient tmdbClient,
        ILogger<LanguageCollectionProvider> logger)
    {
        _libraryManager = libraryManager;
        _tmdbClient = tmdbClient;
        _logger = logger;
    }

    /// <summary>
    /// Groups the library by language, looking up unknown original languages on TMDb.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The language groups, and the items whose TMDb lookup failed.</returns>
    public async Task<LanguageGrouping> GetGroupsAsync(CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return new LanguageGrouping(Array.Empty<LanguageGroup>(), Array.Empty<BaseItem>());
        }

        var items = GetItems(config, null);
        _logger.LogInformation("LanguageSort: found {Count} items to group.", items.Count);

        var apiKey = config.TmdbApiKey?.Trim();
        var run = new TmdbLookupRun();
        var languages = new List<(BaseItem Item, string? Language)>(items.Count);
        var failedLookups = new List<BaseItem>();

        try
        {
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var lookup = string.IsNullOrEmpty(apiKey)
                    ? TmdbLookup.NoLanguage
                    : await _tmdbClient.LookUpAsync(item, apiKey, run, cancellationToken).ConfigureAwait(false);
                if (lookup.Failed)
                {
                    failedLookups.Add(item);
                }

                languages.Add((item, lookup.Language ?? DetectLocally(item, config)));
            }
        }
        finally
        {
            // Also after a cancelled or failed run, so the next one doesn't start over.
            _tmdbClient.SaveCache();
        }

        return new LanguageGrouping(BuildGroups(languages, config), failedLookups);
    }

    /// <summary>
    /// Groups the items one user may see, using only what is already known:
    /// TMDb is never called, so this is safe to run for any API request.
    /// </summary>
    /// <param name="user">The user whose library access and parental controls apply, or <c>null</c> for every item.</param>
    /// <returns>The language groups that contain at least one visible item.</returns>
    public IReadOnlyList<LanguageGroup> GetKnownGroups(User? user)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return Array.Empty<LanguageGroup>();
        }

        var useTmdb = !string.IsNullOrWhiteSpace(config.TmdbApiKey);
        var languages = GetItems(config, user)
            .Select(item => (item, (useTmdb ? _tmdbClient.GetStoredLanguage(item) : null) ?? DetectLocally(item, config)));

        return BuildGroups(languages, config);
    }

    /// <summary>
    /// Returns the display name for a canonical language code in the given format.
    /// </summary>
    /// <param name="code">Canonical code from <see cref="LanguageHelper.Normalize"/>, or <see cref="UnknownLanguageCode"/>.</param>
    /// <param name="format">"EnglishName", "NativeName", or "IsoCode".</param>
    /// <returns>The display name.</returns>
    public static string GetDisplayName(string code, string format)
        => code == UnknownLanguageCode ? UnknownLanguageName : LanguageHelper.Resolve(code, format);

    // ── helpers ──────────────────────────────────────────────────────────────

    private IReadOnlyList<BaseItem> GetItems(Configuration.PluginConfiguration config, User? user)
    {
        var includeItemTypes = BuildIncludeTypes(config);
        if (includeItemTypes.Length == 0)
        {
            return Array.Empty<BaseItem>();
        }

        return _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = includeItemTypes,
            Recursive = true,
            IsVirtualItem = false
        });
    }

    /// <summary>
    /// Builds the groups, ordered with pinned languages first (in the order the user
    /// listed them), then alphabetically by display name.
    /// </summary>
    private static List<LanguageGroup> BuildGroups(
        IEnumerable<(BaseItem Item, string? Language)> languages,
        Configuration.PluginConfiguration config)
    {
        // Keyed by canonical language code, so "ml" and "mal" land in one group.
        var grouped = new Dictionary<string, List<BaseItem>>(StringComparer.Ordinal);

        foreach (var (item, language) in languages)
        {
            var key = LanguageHelper.Normalize(language);
            if (key is null)
            {
                if (!config.ShowUnknownLanguage)
                {
                    continue;
                }

                key = UnknownLanguageCode;
            }

            if (!grouped.TryGetValue(key, out var list))
            {
                list = new List<BaseItem>();
                grouped[key] = list;
            }

            list.Add(item);
        }

        var pinnedCodes = (config.PinnedLanguages ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(LanguageHelper.Normalize)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return grouped
            .Select(kvp => new LanguageGroup(
                kvp.Key,
                GetDisplayName(kvp.Key, config.LanguageDisplayFormat),
                kvp.Value,
                pinnedCodes.IndexOf(kvp.Key) is var i && i >= 0 ? i + 1 : null))
            .OrderBy(g => g.PinPosition ?? int.MaxValue)
            .ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static BaseItemKind[] BuildIncludeTypes(Configuration.PluginConfiguration config)
    {
        var types = new List<BaseItemKind>(2);
        if (config.IncludeMovies)
        {
            types.Add(BaseItemKind.Movie);
        }

        if (config.IncludeTvShows)
        {
            types.Add(BaseItemKind.Series);
        }

        return types.ToArray();
    }

    /// <summary>
    /// Detects an item's language without TMDb. The script of the original title comes first,
    /// because the audio track may be a dub. Where several languages share that script, an
    /// audio track in one of them decides. Otherwise the first tagged audio track is used.
    /// </summary>
    private static string? DetectLocally(BaseItem item, Configuration.PluginConfiguration config)
    {
        IReadOnlySet<string>? plausible = null;
        var guess = config.UseOriginalTitleFallback ? ScriptLanguageDetector.Detect(item.OriginalTitle) : null;
        if (guess is not null && !ScriptLanguageDetector.IsSharedScript(guess, out plausible))
        {
            return guess;
        }

        var audioLanguages = item switch
        {
            Video video => GetAudioLanguages(video),
            Series series => GetSeriesAudioLanguages(series),
            _ => Enumerable.Empty<string>()
        };

        return audioLanguages.FirstOrDefault(language => plausible?.Contains(language) ?? true) ?? guess;
    }

    /// <summary>
    /// Returns the audio languages of the first few episodes, regular seasons before specials.
    /// Episodes are only inspected as far as the caller enumerates.
    /// </summary>
    private static IEnumerable<string> GetSeriesAudioLanguages(Series series)
        => series.GetRecursiveChildren(i => i is Episode && !i.IsVirtualItem)
            .OfType<Episode>()
            .OrderBy(e => e.ParentIndexNumber is null or 0)
            .ThenBy(e => e.ParentIndexNumber)
            .ThenBy(e => e.IndexNumber ?? int.MaxValue)
            .Take(EpisodeSampleSize)
            .SelectMany(GetAudioLanguages);

    /// <summary>
    /// Returns the canonical language of each audio track that is tagged with a real language.
    /// </summary>
    private static IEnumerable<string> GetAudioLanguages(Video video)
        => video.GetMediaStreams()
            .Where(s => s.Type == MediaStreamType.Audio)
            .Select(s => LanguageHelper.Normalize(s.Language))
            .OfType<string>()
            // und = undetermined, zxx = no linguistic content, mul/mis = multiple/uncoded
            .Where(language => language is not ("und" or "zxx" or "mul" or "mis"));
}

/// <summary>
/// The result of grouping the library.
/// </summary>
/// <param name="Groups">The language groups.</param>
/// <param name="FailedLookups">
/// Items whose TMDb lookup failed. They are grouped by local detection, or missing from
/// <paramref name="Groups"/> when that finds nothing and the unknown group is turned off.
/// </param>
public sealed record LanguageGrouping(IReadOnlyList<LanguageGroup> Groups, IReadOnlyList<BaseItem> FailedLookups);

/// <summary>
/// One language group: its canonical code, display name and items.
/// </summary>
/// <param name="Code">Canonical language code (stable across display formats), or "unknown".</param>
/// <param name="DisplayName">Display name in the configured format.</param>
/// <param name="Items">The items in this group.</param>
/// <param name="PinPosition">1-based position in the pinned languages setting, or <c>null</c> when not pinned.</param>
public sealed record LanguageGroup(string Code, string DisplayName, IReadOnlyList<BaseItem> Items, int? PinPosition);
