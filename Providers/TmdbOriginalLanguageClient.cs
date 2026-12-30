using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanguageSort.Providers;

/// <summary>
/// Fetches an item's original language from the TMDb API, using the TMDb id
/// that Jellyfin stored when the item was matched. Answers are kept on disk and
/// reused for <see cref="AnswerLifetime"/>.
/// </summary>
public class TmdbOriginalLanguageClient
{
    /// <summary>
    /// Name of the file that holds TMDb's answers between runs.
    /// </summary>
    internal const string CacheFileName = "tmdb-languages.json";

    /// <summary>
    /// Stop calling TMDb for the rest of the run after this many consecutive failures
    /// (server error, network down), so an outage doesn't produce hundreds of errors.
    /// </summary>
    private const int MaxConsecutiveFailures = 3;

    /// <summary>
    /// How many times a rate-limited (HTTP 429) request is retried before giving up.
    /// </summary>
    private const int MaxRateLimitRetries = 3;

    /// <summary>
    /// How long an answer is used before asking TMDb again, so corrections made there are picked up.
    /// </summary>
    private static readonly TimeSpan AnswerLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// Upper bound on how long to honour a Retry-After header.
    /// </summary>
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<TmdbOriginalLanguageClient> _logger;
    private readonly Lazy<ConcurrentDictionary<string, TmdbAnswer>> _cache;
    private volatile bool _cacheChanged;

    /// <summary>
    /// Initializes a new instance of the <see cref="TmdbOriginalLanguageClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{TmdbOriginalLanguageClient}"/> interface.</param>
    public TmdbOriginalLanguageClient(
        IHttpClientFactory httpClientFactory,
        ILogger<TmdbOriginalLanguageClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _cache = new Lazy<ConcurrentDictionary<string, TmdbAnswer>>(
            () => new ConcurrentDictionary<string, TmdbAnswer>(
                JsonStateFile.Load<TmdbAnswer>(CacheFileName, _logger),
                StringComparer.Ordinal));
    }

    /// <summary>
    /// Returns the original language stored by an earlier lookup, without calling TMDb.
    /// </summary>
    /// <param name="item">The library item.</param>
    /// <returns>The original language code, or <c>null</c> when none is stored.</returns>
    public string? GetStoredLanguage(BaseItem item)
        => GetCacheKey(item) is { } key && _cache.Value.TryGetValue(key, out var answer) ? answer.Language : null;

    /// <summary>
    /// Looks up the ISO 639 original language of the item according to TMDb.
    /// An answer older than <see cref="AnswerLifetime"/> is still used when it can't be refreshed.
    /// </summary>
    /// <param name="item">The library item.</param>
    /// <param name="apiKey">TMDb API key (v3).</param>
    /// <param name="run">State of the current grouping run.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The outcome of the lookup.</returns>
    public async Task<TmdbLookup> LookUpAsync(BaseItem item, string apiKey, TmdbLookupRun run, CancellationToken cancellationToken)
    {
        var cacheKey = GetCacheKey(item);
        if (cacheKey is null)
        {
            return TmdbLookup.NoLanguage;
        }

        _cache.Value.TryGetValue(cacheKey, out var stored);
        if (stored is not null && DateTime.UtcNow - stored.CheckedAt < AnswerLifetime)
        {
            return new TmdbLookup(stored.Language, false);
        }

        var answer = run.IsStopped
            ? null
            : await RequestAsync(cacheKey, apiKey, run, cancellationToken).ConfigureAwait(false);
        if (answer is null)
        {
            return stored is null ? TmdbLookup.Failure : new TmdbLookup(stored.Language, false);
        }

        _cache.Value[cacheKey] = answer;
        _cacheChanged = true;
        return new TmdbLookup(answer.Language, false);
    }

    /// <summary>
    /// Writes new answers to disk, so they survive a server restart.
    /// </summary>
    public void SaveCache()
    {
        if (_cacheChanged)
        {
            _cacheChanged = !JsonStateFile.Save(CacheFileName, _cache.Value, _logger);
        }
    }

    /// <summary>
    /// Maps TMDb's language values onto ISO 639. TMDb is ISO 639-1 except for
    /// two non-standard codes: "cn" (Cantonese) and "xx" (no language).
    /// </summary>
    /// <param name="language">The raw <c>original_language</c> value.</param>
    /// <returns>An ISO 639 code, or <c>null</c> when TMDb gives no usable language.</returns>
    internal static string? NormalizeTmdbLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        return language.Trim().ToLowerInvariant() switch
        {
            "cn" => "yue",
            "xx" => null,
            var code => code
        };
    }

    /// <summary>
    /// Returns the item's cache key, which is also its TMDb API path ("movie/603"),
    /// or <c>null</c> when it has no valid TMDb id. TMDb ids are numbers; asking for anything
    /// else could fail in every run, and a run with failures never removes outdated collections.
    /// </summary>
    private static string? GetCacheKey(BaseItem item)
        => int.TryParse(item.GetProviderId(MetadataProvider.Tmdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmdbId) && tmdbId > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{(item is Series ? "tv" : "movie")}/{tmdbId}")
            : null;

    /// <summary>
    /// Asks TMDb for one title.
    /// </summary>
    /// <returns>TMDb's answer, or <c>null</c> when the lookup failed.</returns>
    private async Task<TmdbAnswer?> RequestAsync(string path, string apiKey, TmdbLookupRun run, CancellationToken cancellationToken)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(NamedClient.Default);
            var url = new Uri($"https://api.themoviedb.org/3/{path}?api_key={Uri.EscapeDataString(apiKey)}");

            for (var attempt = 0; ; attempt++)
            {
                using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRateLimitRetries)
                {
                    var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 << attempt);
                    if (delay > MaxRetryDelay)
                    {
                        delay = MaxRetryDelay;
                    }

                    _logger.LogDebug("LanguageSort: TMDb rate limit hit, retrying in {Delay}.", delay);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    // Every other lookup would be refused as well.
                    run.IsStopped = true;
                    _logger.LogError(
                        "LanguageSort: TMDb rejected the API key ({Status}). Correct or clear it under Dashboard > Plugins > Language Sort. No further TMDb lookups are made in this run.",
                        response.StatusCode);
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // The id no longer exists on TMDb. The key and network are fine, so this
                    // is not a failure; remember the miss and fall back to local detection.
                    run.ConsecutiveFailures = 0;
                    _logger.LogDebug("LanguageSort: TMDb has no title at {Path}.", path);
                    return new TmdbAnswer(null, DateTime.UtcNow);
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("LanguageSort: TMDb lookup for {Path} failed with {Status}.", path, response.StatusCode);
                    CountFailure(run);
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

                string? language = null;
                if (doc.RootElement.TryGetProperty("original_language", out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    language = NormalizeTmdbLanguage(prop.GetString());
                }

                run.ConsecutiveFailures = 0;
                return new TmdbAnswer(language, DateTime.UtcNow);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LanguageSort: TMDb lookup for {Path} failed.", path);
            CountFailure(run);
            return null;
        }
    }

    private void CountFailure(TmdbLookupRun run)
    {
        run.ConsecutiveFailures++;
        if (run.ConsecutiveFailures >= MaxConsecutiveFailures)
        {
            run.IsStopped = true;
            _logger.LogWarning(
                "LanguageSort: {Count} TMDb lookups failed in a row. No further TMDb lookups are made in this run.",
                run.ConsecutiveFailures);
        }
    }

    /// <summary>
    /// What TMDb said about one title.
    /// </summary>
    /// <param name="Language">The original language, or <c>null</c> when TMDb has none.</param>
    /// <param name="CheckedAt">When TMDb was asked (UTC).</param>
    private sealed record TmdbAnswer(string? Language, DateTime CheckedAt);
}

/// <summary>
/// Failure state of one grouping run. Each run starts with a new instance, so an
/// earlier outage never disables TMDb for later runs.
/// </summary>
public sealed class TmdbLookupRun
{
    /// <summary>Gets or sets the number of lookups that failed since the last success.</summary>
    internal int ConsecutiveFailures { get; set; }

    /// <summary>Gets or sets a value indicating whether TMDb is no longer called in this run.</summary>
    internal bool IsStopped { get; set; }
}

/// <summary>
/// Outcome of a TMDb lookup: a language, no language (not matched to TMDb, or TMDb has none), or a failure.
/// </summary>
/// <param name="Language">The original language code, if TMDb gave one.</param>
/// <param name="Failed">Whether TMDb couldn't be asked, so the item's language is not known for certain.</param>
public readonly record struct TmdbLookup(string? Language, bool Failed)
{
    /// <summary>Gets the outcome for an item that TMDb has no language for.</summary>
    public static TmdbLookup NoLanguage => new(null, false);

    /// <summary>Gets the outcome of a lookup that failed.</summary>
    public static TmdbLookup Failure => new(null, true);
}
