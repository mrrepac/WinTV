using System.IO;
using System.Net.Http;

namespace WinTV;

public static class PlaylistLoader
{
    public static bool IsWebUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0;

    public static (List<Channel> Channels, string? EpgUrl) ParseValid(string text)
    {
        if (!text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t').StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Ответ не является плейлистом M3U.");
        var result = M3uParser.Parse(text.TrimStart('\uFEFF'));
        if (result.Channels.Count == 0)
            throw new InvalidDataException("В плейлисте нет каналов.");
        return result;
    }

    static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);

    public static async Task<(List<Channel> Channels, string? EpgUrl, string? Warning)> LoadAsync(
        string url, string cache, HttpClient http, CancellationToken ct, bool forceRefresh = false,
        Action<List<Channel>>? showStale = null)
    {
        ct.ThrowIfCancellationRequested();
        string? saved = null;
        (List<Channel> Channels, string? EpgUrl)? cached = null;
        if (File.Exists(cache))
        {
            try
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(cache);
                saved = await File.ReadAllTextAsync(cache, ct);
                cached = await Task.Run(() => ParseValid(saved), ct);
                ct.ThrowIfCancellationRequested();
                if (!forceRefresh && age >= TimeSpan.Zero && age < MaxAge)
                    return (cached.Value.Channels, cached.Value.EpgUrl, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Повреждённая или недоступная копия не должна блокировать загрузку с сервера.
                AppLog.Error("Playlist cache", ex);
            }
        }

        ct.ThrowIfCancellationRequested();
        // До первого ConfigureAwait(false) остаёмся на диспетчере вызывающего окна.
        if (!forceRefresh && cached is { } old) showStale?.Invoke(old.Channels);
        string text;
        (List<Channel> Channels, string? EpgUrl) parsed;
        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
            request.CancelAfter(TimeSpan.FromSeconds(20));
            text = await http.GetStringAsync(url, request.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            parsed = cached.HasValue && text == saved
                ? cached.Value
                : await Task.Run(() => ParseValid(text), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (cached.HasValue && ex is HttpRequestException or OperationCanceledException or InvalidDataException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return (cached.Value.Channels, cached.Value.EpgUrl, "Не удалось обновить плейлист · открыта копия с диска");
        }
        ct.ThrowIfCancellationRequested();
        string? warning = null;
        try { AtomicFile.Write(cache, text); }
        catch (Exception ex) { warning = "Не удалось сохранить кэш: " + ex.Message; }
        return (parsed.Channels, parsed.EpgUrl, warning);
    }
}
