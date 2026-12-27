using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>
/// Постраничная загрузка длинных списков в «Аудиопати» (плейлисты VK, любимые
/// треки VK и Яндекс Музыки). Сервисы отдают не больше 100 треков за запрос,
/// поэтому страницы догружаются подряд, пока список не закончится полностью.
/// </summary>
public static class AudioPartyPaging
{
    public sealed record PageLoadResult(int NextOffset, bool HasMore);

    /// <summary>
    /// Загружает страницы подряд, пока список не закончится, не сработает отмена
    /// или не будет достигнут лимит страниц. После каждой страницы вызывается
    /// <paramref name="onPage"/> с новым offset, числом добавленных треков и
    /// признаком «есть ещё». Если <paramref name="fetchPage"/> бросает исключение,
    /// исключение пробрасывается наружу, а offset остаётся на последней удачной
    /// странице — загрузку можно продолжить с того же места.
    /// <para>
    /// Конец списка определяется по пустой странице, а не по размеру страницы:
    /// сервис может вернуть меньше 100 треков (например, 99), даже если дальше
    /// ещё есть треки. Если известен <paramref name="expectedTotal"/> и мы уже
    /// дошли до него короткой страницей — загрузка тоже завершается.
    /// </para>
    /// </summary>
    public static async Task<PageLoadResult> LoadAllPagesAsync(
        int startOffset,
        int pageSize,
        int maxPages,
        Func<int, Task<IReadOnlyList<VkAudioTrack>>> fetchPage,
        Func<IReadOnlyList<VkAudioTrack>, int> appendPage,
        Action<int, int, bool>? onPage,
        Func<bool> isCancelled,
        int expectedTotal = 0)
    {
        var offset = Math.Max(0, startOffset);
        var hasMore = true;
        var effectivePageSize = Math.Max(1, pageSize);
        var effectiveMaxPages = Math.Max(1, maxPages);
        for (var pageIndex = 0; pageIndex < effectiveMaxPages; pageIndex++)
        {
            if (isCancelled())
            {
                return new PageLoadResult(offset, hasMore);
            }

            var page = await fetchPage(offset).ConfigureAwait(true);
            if (isCancelled())
            {
                return new PageLoadResult(offset, hasMore);
            }

            if (page is null || page.Count == 0)
            {
                hasMore = false;
                break;
            }

            var added = appendPage(page);
            offset += page.Count;
            // Грузим до конца списка: короткая страница (меньше 100) не означает конец.
            hasMore = page.Count > 0
                      && !(expectedTotal > 0 && offset >= expectedTotal && page.Count < effectivePageSize);
            if (added == 0)
            {
                // Сервис вернул уже известные треки — дальше листать бессмысленно.
                hasMore = false;
            }

            onPage?.Invoke(offset, added, hasMore);
            if (!hasMore)
            {
                break;
            }
        }

        return new PageLoadResult(offset, hasMore);
    }

    /// <summary>
    /// Вычисляет offset и признак «есть ещё» для следующей страницы любимых треков.
    /// <paramref name="total"/> — общее число любимых (для Яндекс Музыки, где offset
    /// считается по списку лайков); 0 — неизвестно (VK): тогда грузим, пока сервис
    /// не вернёт пустую страницу.
    /// </summary>
    public static (int NextOffset, bool HasMore) ComputeFavoritesNextPage(
        int currentOffset,
        int pageCount,
        int addedCount,
        int total,
        int pageSize)
    {
        var safeOffset = Math.Max(0, currentOffset);
        var effectivePageSize = Math.Max(1, pageSize);
        if (total > 0)
        {
            var consumed = Math.Max(1, Math.Min(effectivePageSize, total - safeOffset));
            var nextOffset = Math.Min(total, safeOffset + consumed);
            return (nextOffset, nextOffset < total);
        }

        var next = safeOffset + Math.Max(0, pageCount);
        return (next, pageCount > 0 && addedCount > 0);
    }
}
