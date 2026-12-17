using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.NativeLanguage.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NativeLanguage;

/// <summary>
/// Gives movies and series in the configured original languages their original title, and locks it.
/// Optionally also fetches their metadata in the original language.
/// </summary>
public class NativeTitleService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly IServerConfigurationManager _serverConfiguration;
    private readonly TmdbLanguageClient _tmdb;
    private readonly ILogger<NativeTitleService> _logger;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private string? _jellyfinKey;

    /// <summary>
    /// Initializes a new instance of the <see cref="NativeTitleService"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="providerManager">Provider manager, to refresh metadata.</param>
    /// <param name="fileSystem">File system.</param>
    /// <param name="serverConfiguration">Server configuration, for the default metadata language.</param>
    /// <param name="tmdb">TMDb client.</param>
    /// <param name="logger">Logger.</param>
    public NativeTitleService(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        IServerConfigurationManager serverConfiguration,
        TmdbLanguageClient tmdb,
        ILogger<NativeTitleService> logger)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _serverConfiguration = serverConfiguration;
        _tmdb = tmdb;
        _logger = logger;
    }

    /// <summary>
    /// Checks every movie and series in the library.
    /// </summary>
    /// <param name="progress">Progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ProcessAllAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        if (!IsUsable(config))
        {
            progress.Report(100);
            return;
        }

        var kinds = new List<BaseItemKind>();
        if (config.IncludeMovies)
        {
            kinds.Add(BaseItemKind.Movie);
        }

        if (config.IncludeSeries)
        {
            kinds.Add(BaseItemKind.Series);
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = kinds.ToArray(),
            IsVirtualItem = false,
            Recursive = true
        });

        await _runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var changed = 0;
            for (var i = 0; i < items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await ProcessItemCoreAsync(items[i], cancellationToken).ConfigureAwait(false))
                {
                    changed++;
                }

                progress.Report(100.0 * (i + 1) / items.Count);
            }

            _logger.LogInformation(
                "Native Language checked {Count} items, {Changed} {Verb}",
                items.Count,
                changed,
                config.DryRun ? "would change (dry run)" : "changed");
        }
        finally
        {
            _runLock.Release();
        }
    }

    /// <summary>
    /// Checks a single item, e.g. right after its metadata was downloaded.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ProcessItemAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if (!IsUsable(Plugin.Instance!.Configuration))
        {
            return;
        }

        await _runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ProcessItemCoreAsync(item, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _runLock.Release();
        }
    }

    private async Task<bool> ProcessItemCoreAsync(BaseItem item, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var isSeries = item is Series;
        if ((isSeries && !config.IncludeSeries) || (item is Movie && !config.IncludeMovies) || (!isSeries && item is not Movie))
        {
            return false;
        }

        TmdbTitleInfo? info;
        try
        {
            info = await _tmdb.GetAsync(
                isSeries,
                item.GetProviderId(MetadataProvider.Tmdb),
                item.GetProviderId(MetadataProvider.Tvdb),
                item.GetProviderId(MetadataProvider.Imdb),
                config.RomanizeTitles,
                ResolveApiKey(config)!,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "TMDb lookup failed for {Name}", item.Name);
            return false;
        }

        if (info is null || string.IsNullOrEmpty(info.Language))
        {
            return false;
        }

        var language = NormalizeLanguage(info.Language);
        var listed = ParseLanguages(config.Languages).Contains(language);
        var applies = config.Mode == LanguageMode.OnlyListed ? listed : !listed;

        if (!applies)
        {
            return false;
        }

        // Prefer Jellyfin's own original title; fall back to TMDb's.
        var original = !string.IsNullOrWhiteSpace(item.OriginalTitle) ? item.OriginalTitle.Trim() : info.OriginalTitle.Trim();
        var locked = item.LockedFields.Contains(MetadataField.Name);

        // A library in the original language is for someone who reads its script. "cn" is TMDb's code for Cantonese.
        var libraryLanguage = GetLibraryLanguage(item);
        var romanize = config.RomanizeTitles
            && RomanizedTitle.IsOtherScript(original)
            && (language == "cn" ? "zh" : language) != NormalizeLanguage(libraryLanguage);

        // Titles set while romanizing was on go back to the original title when it is turned off.
        var setByRomanizing = IsSame(item.Name, info.RomanizedTitle) || IsSame(item.Name, info.LibraryTitle);

        // Items whose metadata language is their original language (the library's language, or set by us earlier)
        // normally have the original title already. It can still be a translation if they were fetched before the
        // library's language was changed, so correct it when the language is listed, unless the title is locked.
        // They are never locked or refreshed here, which also ends the refresh we queue below.
        var inOriginalLanguage = language == NormalizeLanguage(item.GetPreferredMetadataLanguage());
        if (inOriginalLanguage
            && !romanize
            && !(locked && setByRomanizing && RomanizedTitle.IsOtherScript(original))
            && (config.Mode != LanguageMode.OnlyListed || locked))
        {
            return false;
        }

        var target = original;
        var wantsLock = !inOriginalLanguage;
        var needsUnlock = false;
        if (romanize)
        {
            var isOriginal = IsSame(item.Name, original);
            if (locked && !isOriginal && !setByRomanizing)
            {
                // Locked by hand.
                target = item.Name;
            }
            else if (!string.IsNullOrEmpty(info.RomanizedTitle))
            {
                target = info.RomanizedTitle;
                wantsLock = true;
            }
            else
            {
                // No romanized title: keep the library's title. It only needs a lock if the metadata is in the
                // original language, as a refresh would then bring the original title back.
                target = isOriginal
                    ? await GetLibraryTitleAsync(item, isSeries, original, libraryLanguage, config, cancellationToken).ConfigureAwait(false)
                    : item.Name;
                var hasLibraryTitle = !IsSame(target, original);
                wantsLock = hasLibraryTitle && (inOriginalLanguage || config.MetadataInOriginalLanguage);
                needsUnlock = hasLibraryTitle && isOriginal && locked && !wantsLock;
                if (wantsLock && config.LockName && !config.DryRun && !IsSame(target, info.LibraryTitle))
                {
                    info.LibraryTitle = target;
                    await _tmdb.SaveCacheAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var hasTarget = !string.IsNullOrEmpty(target);
        var needsRename = hasTarget && !string.Equals(item.Name, target, StringComparison.Ordinal);
        var needsLock = hasTarget && wantsLock && config.LockName && !locked;

        // TMDb's own code ("no", not "nb"): that is the code TMDb keeps the translations under.
        var metadataLanguage = config.MetadataInOriginalLanguage && !inOriginalLanguage ? info.Language.Trim().ToLowerInvariant() : null;
        if (!needsRename && !needsLock && !needsUnlock && metadataLanguage is null)
        {
            return false;
        }

        if (config.DryRun)
        {
            if (needsRename)
            {
                _logger.LogInformation("Native Language (dry run): {Old} -> {New}", item.Name, target);
            }

            if (metadataLanguage is not null)
            {
                _logger.LogInformation("Native Language (dry run): would fetch metadata for {Name} in {Language}", item.Name, metadataLanguage);
            }

            return true;
        }

        if (needsRename)
        {
            _logger.LogInformation("Native Language: {Old} -> {New}", item.Name, target);
            item.Name = target;
            item.SortName = null!;
        }

        if (needsLock)
        {
            item.LockedFields = item.LockedFields.Append(MetadataField.Name).ToArray();
        }
        else if (needsUnlock)
        {
            item.LockedFields = item.LockedFields.Where(f => f != MetadataField.Name).ToArray();
        }

        if (metadataLanguage is not null)
        {
            _logger.LogInformation("Native Language: fetching metadata for {Name} in {Language}", item.Name, metadataLanguage);
            item.PreferredMetadataLanguage = metadataLanguage;
        }

        await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);

        if (metadataLanguage is not null)
        {
            // Same as "Refresh metadata → Replace all metadata": seasons and episodes inherit the series'
            // language and are refreshed with it. The locked title stays. Images are only filled in.
            _providerManager.QueueRefresh(
                item.Id,
                new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                {
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    ImageRefreshMode = MetadataRefreshMode.Default,
                    ReplaceAllMetadata = true,
                    ReplaceAllImages = false
                },
                RefreshPriority.Normal);
        }

        return true;
    }

    // The library's own language, not the item's: that one may have been set to the original language by us.
    private string GetLibraryLanguage(BaseItem item)
    {
        var language = _libraryManager.GetLibraryOptions(item)?.PreferredMetadataLanguage;
        if (string.IsNullOrEmpty(language))
        {
            language = _serverConfiguration.Configuration.PreferredMetadataLanguage;
        }

        return string.IsNullOrEmpty(language) ? "en" : language;
    }

    // The title in the library's language, else in English; the original title if TMDb has neither.
    private async Task<string> GetLibraryTitleAsync(
        BaseItem item,
        bool isSeries,
        string original,
        string libraryLanguage,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        // TMDb keeps Norwegian translations under "no".
        var language = NormalizeLanguage(libraryLanguage) == "no" ? "no" : libraryLanguage;
        try
        {
            foreach (var candidate in new[] { language, "en" }.Distinct())
            {
                var title = await _tmdb.GetTranslatedTitleAsync(
                    isSeries,
                    item.GetProviderId(MetadataProvider.Tmdb),
                    item.GetProviderId(MetadataProvider.Tvdb),
                    item.GetProviderId(MetadataProvider.Imdb),
                    candidate,
                    ResolveApiKey(config)!,
                    cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(title) && !IsSame(title, original))
                {
                    return title;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "TMDb lookup failed for {Name}", item.Name);
        }

        return original;
    }

    private static bool IsSame(string? title, string? other) =>
        !string.IsNullOrEmpty(title) && string.Equals(title, other, StringComparison.Ordinal);

    private bool IsUsable(PluginConfiguration config)
    {
        if (!config.Enabled)
        {
            return false;
        }

        if (ResolveApiKey(config) is null)
        {
            _logger.LogWarning("Native Language has no TMDb key: set one in its settings");
            return false;
        }

        return true;
    }

    private string? ResolveApiKey(PluginConfiguration config)
    {
        // An own key in the plugin settings wins; otherwise use the key Jellyfin's TMDb plugin uses.
        if (!string.IsNullOrWhiteSpace(config.TmdbApiKey))
        {
            return config.TmdbApiKey.Trim();
        }

        return _jellyfinKey ??= JellyfinTmdbKey.Find(_logger);
    }

    private static HashSet<string> ParseLanguages(string languages) =>
        languages
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeLanguage)
            .ToHashSet(StringComparer.Ordinal);

    // "en-US" -> "en"; Norwegian Bokmål and Nynorsk count as Norwegian, as TMDb mostly uses "no".
    private static string NormalizeLanguage(string? language)
    {
        var code = (language ?? string.Empty).Trim().Split('-', '_')[0].ToLowerInvariant();
        return code is "nb" or "nn" ? "no" : code;
    }
}
