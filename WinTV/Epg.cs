using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace WinTV;

/// <summary>Загрузка и разбор XMLTV (в том числе .gz).</summary>
public static class Epg
{
    static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

    public static string CacheFile(string url, string? cacheDirectory = null)
    {
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..10];
        return Path.Combine(cacheDirectory ?? Settings.Dir, $"epg_{hash}.xml");
    }

    public static bool IsFresh(string file)
    {
        var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(file);
        return age >= TimeSpan.Zero && age < MaxAge;
    }

    public static async Task<string> EnsureFileAsync(string url, HttpClient http, CancellationToken ct = default,
        string? cacheDirectory = null, bool forceRefresh = false)
    {
        ct.ThrowIfCancellationRequested();
        var file = CacheFile(url, cacheDirectory);
        if (!forceRefresh && IsFresh(file)) return file;

        Directory.CreateDirectory(cacheDirectory ?? Settings.Dir);
        var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
            request.CancelAfter(http.Timeout);
            using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, request.Token).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(request.Token);
                await using var dst = File.Create(tmp);
                await src.CopyToAsync(dst, request.Token);
            }
            await Task.Run(() => ValidateFile(tmp, ct), ct);
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, file, true);
        }
        catch when (!forceRefresh && !ct.IsCancellationRequested && File.Exists(file))
        {
            // Нет сети — используем старую программу.
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
        return file;
    }

    static void ValidateFile(string file, CancellationToken ct)
    {
        using var fs = File.OpenRead(file);
        bool compressed = fs.ReadByte() == 0x1f && fs.ReadByte() == 0x8b;
        fs.Position = 0;
        using var gzip = compressed ? new GZipStream(fs, CompressionMode.Decompress) : null;
        using var reader = XmlReader.Create(gzip ?? (Stream)fs, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
        });
        if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "tv")
            throw new InvalidDataException("Ответ не является программой XMLTV.");
        while (reader.Read()) ct.ThrowIfCancellationRequested();
    }

    public static Dictionary<Channel, List<Programme>> Load(string file, IList<Channel> channels, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var now = DateTime.Now;
        var minStop = now.AddDays(-(Math.Max(channels.Select(c => c.ArchiveDays).DefaultIfEmpty(0).Max(), 1) + 1));
        var maxStart = now.AddDays(3);
        var descFrom = now.AddDays(-1);
        var descTo = now.AddDays(1);

        var byId = channels.Where(c => c.TvgId.Length > 0)
            .GroupBy(c => c.TvgId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var epgChannelNames = new Dictionary<string, List<string>>();
        Dictionary<string, List<Channel>>? map = null;
        var result = new Dictionary<Channel, List<Programme>>();
        var lists = new Dictionary<string, List<Programme>>();
        var titlePool = new Dictionary<string, string>();

        using var fs = File.OpenRead(file);
        Stream? gzip = null;
        if (fs.ReadByte() == 0x1f && fs.ReadByte() == 0x8b) { fs.Position = 0; gzip = new GZipStream(fs, CompressionMode.Decompress); }
        else fs.Position = 0;
        using var _ = gzip;
        Stream stream = gzip ?? (Stream)fs;

        using var r = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        });

        while (!r.EOF)
        {
            ct.ThrowIfCancellationRequested();
            if (r.NodeType != XmlNodeType.Element) { r.Read(); continue; }

            if (r.Name == "channel")
            {
                var id = r.GetAttribute("id") ?? "";
                var names = new List<string>();
                ReadChildren(r, sub =>
                {
                    if (sub.Name == "display-name") names.Add(sub.ReadElementContentAsString());
                    else sub.Skip();
                });
                epgChannelNames[id] = names;
                r.Read();
            }
            else if (r.Name == "programme")
            {
                map ??= BuildMap(byId, epgChannelNames, channels);
                var chId = r.GetAttribute("channel") ?? "";
                if (!map.ContainsKey(chId)
                    || !TryParseTime(r.GetAttribute("start"), out var start)
                    || !TryParseTime(r.GetAttribute("stop"), out var stop)
                    || stop <= start || stop < minStop || start > maxStart)
                {
                    r.Skip();
                    continue;
                }

                string? title = null, desc = null;
                ReadChildren(r, sub =>
                {
                    if (sub.Name == "title" && title == null) title = sub.ReadElementContentAsString();
                    else if (sub.Name == "desc" && desc == null) desc = sub.ReadElementContentAsString();
                    else sub.Skip();
                });
                r.Read();

                title = (title ?? "").Trim();
                if (!titlePool.TryGetValue(title, out var pooled)) titlePool[title] = pooled = title;
                if (desc != null && (stop < descFrom || start > descTo)) desc = null;
                if (desc is { Length: > 600 }) desc = desc[..600] + "…";

                if (!lists.TryGetValue(chId, out var list)) lists[chId] = list = new List<Programme>();
                list.Add(new Programme { Start = start, Stop = stop, Title = pooled, Desc = desc?.Trim() });
            }
            else r.Read();
        }

        if (map == null) return result;
        foreach (var (id, list) in lists)
        {
            list.Sort((a, b) => a.Start.CompareTo(b.Start));
            foreach (var ch in map[id]) result.TryAdd(ch, list);
        }
        return result;
    }

    /// <summary>Соответствие id из EPG каналам: сначала по tvg-id, затем по названию.</summary>
    static Dictionary<string, List<Channel>> BuildMap(Dictionary<string, List<Channel>> byId,
        Dictionary<string, List<string>> epgChannels, IList<Channel> channels)
    {
        var map = new Dictionary<string, List<Channel>>();
        var matched = new HashSet<Channel>();
        foreach (var id in epgChannels.Keys)
            if (byId.TryGetValue(id, out var chs)) { map[id] = chs; matched.UnionWith(chs); }
        // Каналы из плейлиста, у которых нет id в EPG — пробуем найти по имени.
        var byName = new Dictionary<string, List<Channel>>();
        foreach (var c in channels.Where(c => !matched.Contains(c)))
            foreach (var n in new[] { c.Name, c.TvgName }.Where(n => n.Length > 0).Select(Normalize).Distinct())
            {
                if (!byName.TryGetValue(n, out var l)) byName[n] = l = new List<Channel>();
                l.Add(c);
            }
        foreach (var (id, names) in epgChannels)
        {
            if (map.ContainsKey(id)) continue;
            foreach (var n in names)
                if (byName.TryGetValue(Normalize(n), out var l)) { map[id] = l; byName.Remove(Normalize(n)); break; }
        }
        // Если в EPG нет списка каналов — используем tvg-id как есть.
        if (epgChannels.Count == 0) foreach (var (id, chs) in byId) map[id] = chs;
        return map;
    }

    static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToLowerInvariant()) if (char.IsLetterOrDigit(ch) || ch == '+') sb.Append(ch);
        return sb.ToString();
    }

    static void ReadChildren(XmlReader r, Action<XmlReader> onElement)
    {
        using var sub = r.ReadSubtree();
        sub.Read();
        sub.Read();
        while (!sub.EOF)
        {
            if (sub.NodeType == XmlNodeType.Element && sub.Depth == 1) onElement(sub);
            else sub.Read();
        }
    }

    /// <summary>Формат XMLTV: "20261030120000 +0300".</summary>
    static bool TryParseTime(string? s, out DateTime local)
    {
        local = default;
        if (s == null || s.Length < 14) return false;
        if (!DateTime.TryParseExact(s[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return false;
        var offset = TimeSpan.Zero;
        var tz = s[14..].Trim();
        if (tz.Length >= 5 && (tz[0] == '+' || tz[0] == '-')
            && int.TryParse(tz.AsSpan(1, 2), out var hh) && int.TryParse(tz.AsSpan(3, 2), out var mm))
        {
            if (hh is < 0 or > 14 || mm is < 0 or > 59 || (hh == 14 && mm != 0)) return false;
            offset = new TimeSpan(hh, mm, 0);
            if (tz[0] == '-') offset = -offset;
        }
        if (dt.Ticks - offset.Ticks < 0 || dt.Ticks - offset.Ticks > DateTime.MaxValue.Ticks) return false;
        local = new DateTimeOffset(dt, offset).LocalDateTime;
        return true;
    }
}
