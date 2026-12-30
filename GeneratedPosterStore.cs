using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanguageSort;

/// <summary>
/// Remembers which posters this plugin generated, so that they can be redrawn when their
/// label changes while images supplied by the user are left alone.
/// </summary>
internal sealed class GeneratedPosterStore
{
    /// <summary>
    /// Name of the file that holds the records between runs.
    /// </summary>
    internal const string FileName = "generated-posters.json";

    private readonly ILogger _logger;
    private readonly Dictionary<string, PosterRecord> _records;

    /// <summary>
    /// Initializes a new instance of the <see cref="GeneratedPosterStore"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public GeneratedPosterStore(ILogger logger)
    {
        _logger = logger;
        _records = JsonStateFile.Load<PosterRecord>(FileName, logger);
    }

    /// <summary>
    /// Returns where the collection's current primary image came from.
    /// </summary>
    /// <param name="collection">The collection.</param>
    /// <returns>The origin of the image.</returns>
    public PosterOrigin GetOrigin(BoxSet collection)
    {
        if (!collection.HasImage(ImageType.Primary, 0))
        {
            return PosterOrigin.None;
        }

        var path = collection.GetImagePath(ImageType.Primary, 0);
        try
        {
            if (_records.TryGetValue(GetKey(collection.Id), out var record))
            {
                return string.Equals(ComputeHash(path), record.ImageHash, StringComparison.Ordinal)
                    ? PosterOrigin.Generated
                    : PosterOrigin.User;
            }

            // Versions up to 1.0.8 kept no record of the posters they generated.
            return CollectionImageGenerator.HasPosterFormat(path) ? PosterOrigin.Unknown : PosterOrigin.User;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "LanguageSort: could not read the image of collection {Name}.", collection.Name);
            return PosterOrigin.Unknown;
        }
    }

    /// <summary>
    /// Returns whether the collection's image is an unchanged generated poster with another label.
    /// </summary>
    /// <param name="collection">The collection.</param>
    /// <param name="label">The label its poster should show.</param>
    /// <returns><c>true</c> when the poster should be redrawn.</returns>
    public bool IsOutdated(BoxSet collection, string label)
        => _records.TryGetValue(GetKey(collection.Id), out var record)
           && !string.Equals(record.Label, label, StringComparison.Ordinal)
           && GetOrigin(collection) == PosterOrigin.Generated;

    /// <summary>
    /// Records that the collection's current primary image was generated with the given label.
    /// </summary>
    /// <param name="collection">The collection.</param>
    /// <param name="label">The label on the poster.</param>
    public void Add(BoxSet collection, string label)
    {
        var hash = ComputeHash(collection.GetImagePath(ImageType.Primary, 0));
        _records[GetKey(collection.Id)] = new PosterRecord(label, hash);
        JsonStateFile.Save(FileName, _records, _logger);
    }

    /// <summary>
    /// Drops the records of collections that no longer exist.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    public void RemoveDeletedCollections(ILibraryManager libraryManager)
    {
        var deleted = _records.Keys
            .Where(key => !Guid.TryParse(key, out var id) || id == Guid.Empty || libraryManager.GetItemById(id) is null)
            .ToList();
        if (deleted.Count == 0)
        {
            return;
        }

        deleted.ForEach(key => _records.Remove(key));
        JsonStateFile.Save(FileName, _records, _logger);
    }

    private static string GetKey(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    private static string ComputeHash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>
    /// What is known about one generated poster.
    /// </summary>
    /// <param name="Label">The label drawn on it.</param>
    /// <param name="ImageHash">SHA-256 of the saved image file.</param>
    private sealed record PosterRecord(string Label, string ImageHash);
}

/// <summary>
/// Where a collection's primary image came from, ordered by how much it would matter to lose it.
/// </summary>
internal enum PosterOrigin
{
    /// <summary>There is no image.</summary>
    None,

    /// <summary>This plugin generated it, and it has not been changed since.</summary>
    Generated,

    /// <summary>It looks generated, but there is no record of it.</summary>
    Unknown,

    /// <summary>The user supplied it.</summary>
    User
}
