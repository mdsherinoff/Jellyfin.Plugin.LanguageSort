using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanguageSort;

/// <summary>
/// Loads and saves the small JSON dictionaries the plugin keeps between runs.
/// The data can always be rebuilt, so problems are logged and never thrown.
/// </summary>
internal static class JsonStateFile
{
    /// <summary>
    /// Reads a dictionary from the plugin's state folder.
    /// </summary>
    /// <typeparam name="T">The entry type.</typeparam>
    /// <param name="fileName">File name within the state folder.</param>
    /// <param name="logger">Logger for read problems.</param>
    /// <returns>The stored entries, or an empty dictionary when the file is missing or unreadable.</returns>
    public static Dictionary<string, T> Load<T>(string fileName, ILogger logger)
        where T : class
    {
        var path = GetPath(fileName);
        if (path is null || !File.Exists(path))
        {
            return new Dictionary<string, T>(StringComparer.Ordinal);
        }

        try
        {
            using var stream = File.OpenRead(path);
            var entries = JsonSerializer.Deserialize<Dictionary<string, T?>>(stream);
            return (entries ?? new Dictionary<string, T?>())
                .Where(e => e.Value is not null)
                .ToDictionary(e => e.Key, e => e.Value!, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "LanguageSort: could not read {Path}; starting with an empty file.", path);
            return new Dictionary<string, T>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Writes a dictionary to the plugin's state folder. The file is replaced in one step,
    /// so an interrupted write never leaves a half-written file behind.
    /// </summary>
    /// <typeparam name="T">The entry type.</typeparam>
    /// <param name="fileName">File name within the state folder.</param>
    /// <param name="entries">The entries to store.</param>
    /// <param name="logger">Logger for write problems.</param>
    /// <returns><c>true</c> when the file was written.</returns>
    public static bool Save<T>(string fileName, IReadOnlyDictionary<string, T> entries, ILogger logger)
        where T : class
    {
        var path = GetPath(fileName);
        if (path is null)
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tempPath = path + ".tmp";
            File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(entries));
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "LanguageSort: could not write {Path}.", path);
            return false;
        }
    }

    private static string? GetPath(string fileName)
        => Plugin.Instance is { } plugin ? Path.Combine(plugin.StateFolderPath, fileName) : null;
}
