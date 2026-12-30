using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Extensions;
using Jellyfin.Plugin.LanguageSort.Configuration;
using Jellyfin.Plugin.LanguageSort.Providers;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanguageSort.Tasks;

/// <summary>
/// Scheduled task that creates and maintains one Jellyfin collection per language group,
/// so the groups are browsable from any Jellyfin client under Collections.
/// Collections created by this task are tagged with a provider id, so user-created
/// collections are never touched.
/// </summary>
public class LanguageCollectionsTask : IScheduledTask
{
    /// <summary>
    /// Provider id key used to mark collections owned by this plugin.
    /// </summary>
    public const string ProviderIdKey = "LanguageSort";

    private readonly LanguageCollectionProvider _provider;
    private readonly ICollectionManager _collectionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly IServerConfigurationManager _serverConfiguration;
    private readonly ILogger<LanguageCollectionsTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LanguageCollectionsTask"/> class.
    /// </summary>
    /// <param name="provider">The language grouping provider.</param>
    /// <param name="collectionManager">Instance of the <see cref="ICollectionManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="providerManager">Instance of the <see cref="IProviderManager"/> interface.</param>
    /// <param name="fileSystem">Instance of the <see cref="IFileSystem"/> interface.</param>
    /// <param name="serverConfiguration">Instance of the <see cref="IServerConfigurationManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{LanguageCollectionsTask}"/> interface.</param>
    public LanguageCollectionsTask(
        LanguageCollectionProvider provider,
        ICollectionManager collectionManager,
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        IServerConfigurationManager serverConfiguration,
        ILogger<LanguageCollectionsTask> logger)
    {
        _provider = provider;
        _collectionManager = collectionManager;
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _serverConfiguration = serverConfiguration;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Update Language Collections";

    /// <inheritdoc />
    public string Key => "LanguageSortUpdateCollections";

    /// <inheritdoc />
    public string Description => "Creates and updates collections that group movies and TV shows by original language.";

    /// <inheritdoc />
    public string Category => "Library";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
        };
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return;
        }

        WarnAboutGroupedLibraryViews(config);

        var grouping = await _provider.GetGroupsAsync(cancellationToken).ConfigureAwait(false);
        var posters = new GeneratedPosterStore(_logger);

        // Every group claims its collections before anything is changed, so that a group
        // that fails later can never have its collection mistaken for a stale one.
        var ownedCollections = GetOwnedCollections();
        var syncs = grouping.Groups
            .Select(group => new GroupSync(group, TakeCollections(ownedCollections, group.Code)))
            .ToList();

        KeepFailedLookupsInPlace(syncs, ownedCollections, grouping.FailedLookups);

        // Whatever was not claimed no longer corresponds to a language group
        // (e.g. media removed, or "Unknown Language" was turned off).
        var staleCollections = ownedCollections.ToList();
        var problems = new List<string>();

        for (var i = 0; i < syncs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sync = syncs[i];
            try
            {
                var duplicates = await SyncGroupAsync(sync, config, posters, cancellationToken).ConfigureAwait(false);
                staleCollections.AddRange(duplicates);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "LanguageSort: could not update the {Name} collection; continuing with the others.", sync.Group.DisplayName);
                problems.Add(sync.Group.DisplayName);
            }

            progress.Report((i + 1) * 100.0 / syncs.Count);
        }

        if (grouping.FailedLookups.Count > 0)
        {
            _logger.LogWarning(
                "LanguageSort: the TMDb lookup of {Items} items failed. They stay in their current language collection, and {Stale} outdated collections are kept until a run without failed lookups.",
                grouping.FailedLookups.Count,
                staleCollections.Count);
        }
        else
        {
            DeleteCollections(staleCollections, problems, cancellationToken);
        }

        posters.RemoveDeletedCollections(_libraryManager);

        if (problems.Count > 0)
        {
            _logger.LogError(
                "LanguageSort: finished, but {Count} collections could not be processed: {Names}. They are retried on the next run; see the errors above.",
                problems.Count,
                string.Join(", ", problems));
        }

        progress.Report(100);
    }

    /// <summary>
    /// Warns when the server replaces the movies or shows in library views with the collections
    /// they are in, because language collections contain nearly every item.
    /// </summary>
    private void WarnAboutGroupedLibraryViews(PluginConfiguration config)
    {
        var serverConfig = _serverConfiguration.Configuration;

        if (config.IncludeMovies && serverConfig.EnableGroupingMoviesIntoCollections)
        {
            _logger.LogWarning("LanguageSort: the server option \"Group movies into collections\" is on, so movie libraries show language collections instead of movies. Turn it off under Dashboard > Libraries > Display.");
        }

        if (config.IncludeTvShows && serverConfig.EnableGroupingShowsIntoCollections)
        {
            _logger.LogWarning("LanguageSort: the server option \"Group shows into collections\" is on, so show libraries show language collections instead of shows. Turn it off under Dashboard > Libraries > Display.");
        }
    }

    /// <summary>
    /// Returns all collections this plugin created previously, recognised by their tag.
    /// </summary>
    private List<BoxSet> GetOwnedCollections()
        => _libraryManager
            .GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.BoxSet },
                Recursive = true
            })
            .OfType<BoxSet>()
            .Where(boxSet => !string.IsNullOrEmpty(boxSet.GetProviderId(ProviderIdKey)))
            .ToList();

    /// <summary>
    /// Finds and removes the existing collections for a language from <paramref name="owned"/>.
    /// Usually there is one at most. There can be more after an interrupted run, or when older
    /// versions kept separate collections for codes that now share one, such as "nb" and "no".
    /// </summary>
    private static List<BoxSet> TakeCollections(List<BoxSet> owned, string code)
    {
        var tags = LanguageHelper.GetKnownTags(code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (code == LanguageCollectionProvider.UnknownLanguageCode)
        {
            // Tag used for the unknown-language group before v1.0.7.
            tags.Add(LanguageCollectionProvider.UnknownLanguageName);
        }

        var taken = owned.Where(boxSet => tags.Contains(boxSet.GetProviderId(ProviderIdKey)!)).ToList();
        owned.RemoveAll(taken.Contains);
        return taken;
    }

    /// <summary>
    /// Puts items whose TMDb lookup failed back into the language collections they are in now,
    /// whatever local detection made of them. New items keep their locally detected group.
    /// </summary>
    private static void KeepFailedLookupsInPlace(
        List<GroupSync> syncs,
        List<BoxSet> unclaimedCollections,
        IReadOnlyList<BaseItem> failedLookups)
    {
        if (failedLookups.Count == 0)
        {
            return;
        }

        // Items in unclaimed collections stay there: those are not deleted in a run with failures.
        var placedIds = unclaimedCollections.SelectMany(GetMemberIds).ToHashSet();
        var currentIds = new Dictionary<GroupSync, HashSet<Guid>>();
        foreach (var sync in syncs)
        {
            currentIds[sync] = sync.Collections.SelectMany(GetMemberIds).ToHashSet();
            placedIds.UnionWith(currentIds[sync]);
        }

        var failedIds = failedLookups.Select(i => i.Id).Where(placedIds.Contains).ToHashSet();
        foreach (var sync in syncs)
        {
            sync.ItemIds.ExceptWith(failedIds);
            sync.ItemIds.UnionWith(failedIds.Where(currentIds[sync].Contains));
        }
    }

    private static IEnumerable<Guid> GetMemberIds(BoxSet collection) => collection.GetLinkedChildren().Select(i => i.Id);

    /// <summary>
    /// Brings the collection of one language group up to date, creating it if necessary.
    /// </summary>
    /// <returns>Other collections of the same language, which the updated one replaces.</returns>
    private async Task<IReadOnlyList<BoxSet>> SyncGroupAsync(
        GroupSync sync,
        PluginConfiguration config,
        GeneratedPosterStore posters,
        CancellationToken cancellationToken)
    {
        var group = sync.Group;
        var duplicates = new List<BoxSet>();
        Guid collectionId;

        if (sync.Collections.Count > 0)
        {
            // Keep the collection with the artwork that matters most, then the one that has the right tag.
            var ranked = sync.Collections.Count == 1
                ? sync.Collections
                : sync.Collections
                    .OrderByDescending(posters.GetOrigin)
                    .ThenByDescending(c => string.Equals(c.GetProviderId(ProviderIdKey), group.Code, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            collectionId = ranked[0].Id;
            duplicates.AddRange(ranked.Skip(1));
            await UpdateCollectionAsync(GetCollection(collectionId), group.Code, sync.ItemIds, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var itemIds = GetExistingIds(sync.ItemIds);
            if (itemIds.Count == 0)
            {
                return duplicates;
            }

            var created = await CreateCollectionAsync(group, itemIds).ConfigureAwait(false);
            if (created is null)
            {
                return duplicates;
            }

            collectionId = created.Id;
        }

        // Jellyfin changes the members on its own cached instance. Saving any other instance
        // would write the old members back, so continue with that one.
        var collection = GetCollection(collectionId);
        await ApplyNamingAsync(collection, group, config, cancellationToken).ConfigureAwait(false);
        await EnsureImageAsync(collection, group.DisplayName, config, posters, cancellationToken).ConfigureAwait(false);

        return duplicates;
    }

    private BoxSet GetCollection(Guid id)
        => _libraryManager.GetItemById(id) as BoxSet
           ?? throw new InvalidOperationException($"Collection {id} no longer exists.");

    /// <summary>
    /// Leaves out items that were deleted since the library was read; Jellyfin rejects
    /// the whole update when one of them is missing.
    /// </summary>
    private List<Guid> GetExistingIds(IEnumerable<Guid> itemIds)
        => itemIds.Where(id => _libraryManager.GetItemById(id) is not null).ToList();

    /// <summary>
    /// Creates the collection for a group. Jellyfin derives a collection's id from its folder,
    /// which it names after the collection, so creating "French" would overwrite a "French"
    /// collection made by the user. The name used here is unique to this plugin and the
    /// language; <see cref="ApplyNamingAsync"/> sets the visible one afterwards.
    /// </summary>
    /// <returns>The new collection, or <c>null</c> when another one is in the way.</returns>
    private async Task<BoxSet?> CreateCollectionAsync(LanguageGroup group, List<Guid> itemIds)
    {
        var name = $"{group.DisplayName} (LanguageSort {group.Code})";

        var parent = await _collectionManager.GetCollectionsFolder(true).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("The server has no collections folder.");
        var path = Path.Combine(parent.Path, _fileSystem.GetValidFilename(name) + " [boxset]");
        if (_libraryManager.GetItemById(_libraryManager.GetNewItemId(path, typeof(BoxSet))) is { } existing)
        {
            _logger.LogWarning(
                "LanguageSort: skipping {Name}, because the collection {Existing} at {Path} is not managed by this plugin. Delete it to have the language collection created again.",
                group.DisplayName,
                existing.Name,
                path);
            return null;
        }

        _logger.LogInformation("LanguageSort: creating collection {Name} with {Count} items.", group.DisplayName, itemIds.Count);

        return await _collectionManager.CreateCollectionAsync(new CollectionCreationOptions
        {
            Name = name,
            IsLocked = true,
            ProviderIds = new Dictionary<string, string> { [ProviderIdKey] = group.Code },
            ItemIdList = itemIds.Select(id => id.ToString("N")).ToArray()
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes the collection carry the group's code as its tag and contain exactly the wanted items.
    /// Collections tagged by an older version (display name or alias code) are re-tagged, so they
    /// keep their id, image and favorites.
    /// </summary>
    private async Task UpdateCollectionAsync(
        BoxSet collection,
        string code,
        IReadOnlySet<Guid> wantedIds,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(collection.GetProviderId(ProviderIdKey), code, StringComparison.Ordinal))
        {
            collection.SetProviderId(ProviderIdKey, code);
            await collection.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }

        var currentIds = GetMemberIds(collection).ToHashSet();
        var toAdd = GetExistingIds(wantedIds.Except(currentIds));
        var toRemove = currentIds.Except(wantedIds).ToList();

        if (toAdd.Count == 0 && toRemove.Count == 0)
        {
            return;
        }

        _logger.LogInformation(
            "LanguageSort: updating collection {Name} (+{Added}/-{Removed} items).",
            collection.Name,
            toAdd.Count,
            toRemove.Count);

        if (toAdd.Count > 0)
        {
            await _collectionManager.AddToCollectionAsync(collection.Id, toAdd).ConfigureAwait(false);
        }

        if (toRemove.Count > 0)
        {
            await _collectionManager.RemoveFromCollectionAsync(collection.Id, toRemove).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Keeps the collection's display name and sort title in line with the settings:
    /// an optional visible prefix, and a forced sort title starting with "!" that puts
    /// language collections before other collections when sorting by name. Pinned languages
    /// get their position after the "!", and digits sort before letters.
    /// </summary>
    private static async Task ApplyNamingAsync(
        BoxSet collection,
        LanguageGroup group,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var prefix = config.CollectionNamePrefix?.Trim();
        var desiredName = string.IsNullOrEmpty(prefix) ? group.DisplayName : $"{prefix} {group.DisplayName}";
        var desiredSortName = config.SortLanguageCollectionsFirst ? GetSortTitle(group) : null;

        var changed = false;
        if (!string.Equals(collection.Name, desiredName, StringComparison.Ordinal))
        {
            collection.Name = desiredName;
            changed = true;
        }

        if (!string.Equals(collection.ForcedSortName, desiredSortName, StringComparison.Ordinal))
        {
            collection.ForcedSortName = desiredSortName;
            changed = true;
        }

        if (changed)
        {
            await collection.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds the forced sort title. Jellyfin pads its digits, but transliterates titles that
    /// aren't ASCII once diacritics are removed, and that strips the "!". So languages with such
    /// a display name (e.g. "العربية") are sorted by their English name instead.
    /// </summary>
    private static string GetSortTitle(LanguageGroup group)
    {
        var names = new[] { group.DisplayName, LanguageCollectionProvider.GetDisplayName(group.Code, "EnglishName") };
        var name = names.FirstOrDefault(n => n.RemoveDiacritics().All(char.IsAscii)) ?? group.Code;

        return group.PinPosition is { } position
            ? string.Create(CultureInfo.InvariantCulture, $"!{position:D3} {name}")
            : "!" + name;
    }

    /// <summary>
    /// Generates and saves a poster for the collection if it has none, or if its generated
    /// poster shows another label (a user-provided image is never overwritten). The poster
    /// shows the plain language name, without any configured name prefix.
    /// </summary>
    private async Task EnsureImageAsync(
        BoxSet collection,
        string label,
        PluginConfiguration config,
        GeneratedPosterStore posters,
        CancellationToken cancellationToken)
    {
        if (!config.GenerateCollectionImages
            || (collection.HasImage(ImageType.Primary, 0) && !posters.IsOutdated(collection, label)))
        {
            return;
        }

        try
        {
            using var poster = CollectionImageGenerator.GeneratePoster(label, _logger);
            await _providerManager
                .SaveImage(collection, poster, "image/png", ImageType.Primary, null, cancellationToken)
                .ConfigureAwait(false);
            posters.Add(collection, label);
            await collection
                .UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Image generation must never fail the sync itself.
            _logger.LogWarning(ex, "LanguageSort: could not generate image for collection {Name}.", collection.Name);
        }
    }

    private void DeleteCollections(List<BoxSet> collections, List<string> problems, CancellationToken cancellationToken)
    {
        foreach (var collection in collections)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                _logger.LogInformation("LanguageSort: removing stale collection {Name}.", collection.Name);
                _libraryManager.DeleteItem(collection, new DeleteOptions { DeleteFileLocation = true }, true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "LanguageSort: could not remove stale collection {Name}.", collection.Name);
                problems.Add(collection.Name);
            }
        }
    }

    /// <summary>
    /// The work for one language group: the collections it already has and the items it should contain.
    /// </summary>
    private sealed class GroupSync
    {
        public GroupSync(LanguageGroup group, List<BoxSet> collections)
        {
            Group = group;
            Collections = collections;
            ItemIds = group.Items.Select(i => i.Id).ToHashSet();
        }

        public LanguageGroup Group { get; }

        public List<BoxSet> Collections { get; }

        public HashSet<Guid> ItemIds { get; }
    }
}
