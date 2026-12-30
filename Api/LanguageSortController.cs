using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net.Mime;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.LanguageSort.Providers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.LanguageSort.Api;

/// <summary>
/// API controller for Language Sort.
/// </summary>
[ApiController]
[Authorize]
[Route("LanguageSort")]
[Produces(MediaTypeNames.Application.Json)]
public class LanguageSortController : ControllerBase
{
    /// <summary>
    /// Longest accepted language value; the longest language name is well below this.
    /// </summary>
    private const int MaxLanguageLength = 100;

    /// <summary>
    /// Claim that holds the signed-in user's id, as set by Jellyfin's authentication handler.
    /// </summary>
    private const string UserIdClaim = "Jellyfin-UserId";

    /// <summary>
    /// Role Jellyfin gives to administrators and to API keys.
    /// </summary>
    private const string AdministratorRole = "Administrator";

    private readonly LanguageCollectionProvider _provider;
    private readonly IUserManager _userManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="LanguageSortController"/> class.
    /// </summary>
    /// <param name="provider">The language grouping provider.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    public LanguageSortController(LanguageCollectionProvider provider, IUserManager userManager)
    {
        _provider = provider;
        _userManager = userManager;
    }

    /// <summary>
    /// Returns the language groups with item counts, limited to what the caller may see.
    /// GET /LanguageSort/Groups
    /// </summary>
    [HttpGet("Groups")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult<IEnumerable<LanguageGroupDto>> GetGroups()
    {
        if (!TryGetCaller(out var user))
        {
            return Forbid();
        }

        var result = _provider.GetKnownGroups(user).Select(g => new LanguageGroupDto
        {
            Language = g.DisplayName,
            Code = g.Code,
            ItemCount = g.Items.Count
        }).ToList();

        return Ok(result);
    }

    /// <summary>
    /// Returns the items the caller may see in a specific language group, matched by display name or code.
    /// GET /LanguageSort/Items?language=French (or ?language=fr)
    /// </summary>
    [HttpGet("Items")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<IEnumerable<LanguageItemDto>> GetItemsForLanguage([Required][FromQuery] string language)
    {
        if (string.IsNullOrWhiteSpace(language) || language.Length > MaxLanguageLength)
        {
            return BadRequest($"The language must be 1 to {MaxLanguageLength} characters long.");
        }

        if (!TryGetCaller(out var user))
        {
            return Forbid();
        }

        var groups = _provider.GetKnownGroups(user);
        var code = LanguageHelper.Normalize(language);
        var group = groups.FirstOrDefault(g => string.Equals(g.DisplayName, language, StringComparison.OrdinalIgnoreCase))
                    ?? groups.FirstOrDefault(g => string.Equals(g.Code, code, StringComparison.Ordinal));
        if (group is null)
        {
            return NotFound($"No group found for language: {language}");
        }

        var result = group.Items.Select(item => MapToDto(item, group.DisplayName)).ToList();
        return Ok(result);
    }

    /// <summary>
    /// Finds out whose library access applies to this request.
    /// </summary>
    /// <param name="user">The signed-in user, or <c>null</c> when the caller may see every item.</param>
    /// <returns><c>false</c> when the caller is neither a known user nor an administrator or API key.</returns>
    private bool TryGetCaller(out User? user)
    {
        // API keys carry an all-zero user id, which GetUserById rejects.
        user = Guid.TryParse(User.FindFirst(UserIdClaim)?.Value, out var userId) && userId != Guid.Empty
            ? _userManager.GetUserById(userId)
            : null;

        return user is not null || User.IsInRole(AdministratorRole);
    }

    // ── DTO mapping ──────────────────────────────────────────────────────────

    private static LanguageItemDto MapToDto(BaseItem item, string language) => new()
    {
        Id              = item.Id,
        Name            = item.Name,
        Year            = item.ProductionYear,
        Type            = item.GetType().Name,
        Language        = language,
        HasPrimaryImage = item.HasImage(MediaBrowser.Model.Entities.ImageType.Primary, 0)
    };
}

/// <summary>DTO for a language group summary.</summary>
public class LanguageGroupDto
{
    /// <summary>Gets or sets the display name of the language.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets the canonical language code (e.g. "fr"), or "unknown".</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of items in this group.</summary>
    public int ItemCount { get; set; }
}

/// <summary>DTO for a single media item.</summary>
public class LanguageItemDto
{
    /// <summary>Gets or sets item ID.</summary>
    public System.Guid Id { get; set; }

    /// <summary>Gets or sets title.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets production year.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets media type (Movie / Series).</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Gets or sets the language group's display name.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the item has a primary image
    /// (fetch it via /Items/{Id}/Images/Primary).</summary>
    public bool HasPrimaryImage { get; set; }
}
