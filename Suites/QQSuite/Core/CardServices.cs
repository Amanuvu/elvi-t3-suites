using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elvi.QQSuite.Config;
using Elvi.QQSuite.OneBot;
using Microsoft.Extensions.Logging;

namespace Elvi.QQSuite.Core;

/// <summary>
/// 音乐检索、多平台直链解析、ARK / 公共签名、B站卡片、网页分享卡与 SSRF 防护服务。
/// </summary>
public sealed class CardServices(QQSuiteConfig config, ILogger logger)
{
    public const string BrowserUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private const string DefaultCover = "https://p1.music.126.net/6y-UleORITEDbvrOLV0Q8A==/5639395138885805.jpg";
    private const long BiliArkAppId = 100951776;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

    public static readonly JsonSerializerOptions CardJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public bool? PreferPluginSign { get; set; }
    public bool ArkBroken { get; set; }
    public bool LastArkServiceUnavailable { get; private set; }

    // ==================== SSRF 防护与网页 OG 抓取 ====================

    public static async Task<bool> IsPublicHttpUrlAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u))
            return false;
        if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)
            return false;
        try
        {
            IPAddress[] addrs = IPAddress.TryParse(u.Host, out IPAddress? literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(u.Host);
            if (addrs.Length == 0)
                return false;
            return addrs.All(ip => !IsPrivateAddress(ip));
        }
        catch
        {
            return false;
        }
    }

    public static bool IsPrivateAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
            return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.Equals(IPAddress.IPv6Any);
        byte[] b = ip.GetAddressBytes();
        if (b.Length != 4)
            return true;
        return b[0] switch
        {
            0 or 10 or 127 => true,
            169 when b[1] == 254 => true,
            172 when b[1] >= 16 && b[1] <= 31 => true,
            192 when b[1] == 168 => true,
            100 when b[1] >= 64 && b[1] <= 127 => true,
            >= 224 => true,
            _ => false
        };
    }

    public static bool FinalHopIsPublic(HttpResponseMessage resp)
    {
        Uri? final = resp.RequestMessage?.RequestUri;
        return final != null && !IsHostLikelyPrivate(final.Host);
    }

    public static bool IsHostLikelyPrivate(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return true;
        if (IPAddress.TryParse(host, out IPAddress? ip))
            return IsPrivateAddress(ip);
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || !host.Contains('.');
    }

    public async Task<(string title, string desc, string image)> FetchLinkMetaAsync(string url)
    {
        try
        {
            if (!await IsPublicHttpUrlAsync(url))
            {
                logger.LogWarning("分享卡：已拦截非公网地址的抓取请求（防 SSRF）");
                return ("", "", "");
            }

            using HttpRequestMessage req = new(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using HttpResponseMessage resp = await Http.SendAsync(req);
            if (!FinalHopIsPublic(resp))
            {
                logger.LogWarning("分享卡：跳转落点非公网，已放弃抓取");
                return ("", "", "");
            }
            if (!resp.IsSuccessStatusCode)
                return ("", "", "");

            long? len = resp.Content.Headers.ContentLength;
            if (len is > 2_000_000)
                return ("", "", "");

            string html = await resp.Content.ReadAsStringAsync();
            if (html.Length > 200_000)
                html = html[..200_000];

            static string Unescape(string v) => v.Replace("&amp;", "&").Replace("&quot;", "\"").Replace("&#39;", "'").Trim();

            string Og(string prop)
            {
                Match m = Regex.Match(html,
                    "<meta[^>]+(?:property|name)=[\"']" + prop + "[\"'][^>]*content=[\"']([^\"']*)[\"']",
                    RegexOptions.IgnoreCase);
                if (!m.Success)
                {
                    m = Regex.Match(html,
                        "<meta[^>]+content=[\"']([^\"']*)[\"'][^>]*(?:property|name)=[\"']" + prop + "[\"']",
                        RegexOptions.IgnoreCase);
                }
                return m.Success ? Unescape(m.Groups[1].Value) : "";
            }

            string title = Og("og:title");
            if (title.Length == 0)
            {
                Match mt = Regex.Match(html, "<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (mt.Success)
                    title = Unescape(mt.Groups[1].Value);
            }
            string desc = Og("og:description");
            if (desc.Length == 0)
                desc = Og("description");
            string image = Og("og:image");
            if (image.StartsWith("//"))
                image = "https:" + image;
            return (title, desc, image);
        }
        catch
        {
            return ("", "", "");
        }
    }

    // ==================== 音乐搜索与多平台直链 ====================

    public static string NeteaseOuterUrl(long id) => $"https://music.163.com/song/media/outer/url?id={id}.mp3";

    public async Task<long> SearchNetEaseIdAsync(string keyword)
    {
        try
        {
            string url = "https://163api.qijieya.cn/search?keywords=" + Uri.EscapeDataString(keyword);
            using HttpResponseMessage resp = await Http.GetAsync(url);
            if (resp.IsSuccessStatusCode)
            {
                using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("result", out JsonElement result) &&
                    result.TryGetProperty("songs", out JsonElement songs) &&
                    songs.GetArrayLength() > 0)
                {
                    return songs[0].GetProperty("id").GetInt64();
                }
            }
        }
        catch (Exception ex) { logger.LogDebug("音乐搜索 [163api] 异常：{Msg}", ex.Message); }

        try
        {
            string url = "https://music.163.com/api/search/get/web?s=" + Uri.EscapeDataString(keyword) + "&type=1&limit=1&offset=0";
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using HttpResponseMessage resp = await Http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("result", out JsonElement result) &&
                    result.TryGetProperty("songs", out JsonElement songs) &&
                    songs.GetArrayLength() > 0)
                {
                    return songs[0].GetProperty("id").GetInt64();
                }
            }
        }
        catch (Exception ex) { logger.LogDebug("音乐搜索 [官方web] 异常：{Msg}", ex.Message); }

        try
        {
            string url = "https://api.qijieya.cn/meting/?type=search&id=" + Uri.EscapeDataString(keyword) + "&limit=1";
            using HttpResponseMessage resp = await Http.GetAsync(url);
            if (resp.IsSuccessStatusCode)
            {
                using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    string urlField = doc.RootElement[0].TryGetProperty("url", out JsonElement uf) ? uf.GetString() ?? "" : "";
                    Match m = Regex.Match(urlField, @"id=(\d+)");
                    if (m.Success && long.TryParse(m.Groups[1].Value, out long id))
                        return id;
                }
            }
        }
        catch (Exception ex) { logger.LogDebug("音乐搜索 [meting] 异常：{Msg}", ex.Message); }

        return 0;
    }

    public async Task<long> ResolveNcmIdAsync(string platform, string musicId)
    {
        if (platform == "163" && long.TryParse(musicId.Trim(), out long directId))
            return directId;
        if (long.TryParse(musicId.Trim(), out long numeric) && platform == "search")
            return numeric;
        return await SearchNetEaseIdAsync(musicId);
    }

    public static async Task<(string title, string artist, string cover)> GetNcmSongDetailAsync(long ncmId)
    {
        try
        {
            string url = $"https://music.163.com/api/song/detail/?id={ncmId}&ids=%5B{ncmId}%5D";
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            using HttpResponseMessage resp = await Http.SendAsync(req);
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            JsonElement song = doc.RootElement.GetProperty("songs")[0];
            string title = song.GetProperty("name").GetString() ?? ncmId.ToString();
            string artist = song.TryGetProperty("artists", out JsonElement arts) && arts.GetArrayLength() > 0
                ? string.Join("/", arts.EnumerateArray().Select(a => a.GetProperty("name").GetString()))
                : "未知歌手";
            string cover = song.TryGetProperty("album", out JsonElement album) &&
                           album.TryGetProperty("picUrl", out JsonElement pic)
                ? pic.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(cover))
                cover = DefaultCover;
            return (title, artist, cover);
        }
        catch
        {
            return (ncmId.ToString(), "未知歌手", DefaultCover);
        }
    }

    public static async Task<string?> ResolveNcmUrlAsync(long id)
    {
        try
        {
            string url = $"https://api.qijieya.cn/meting/?server=netease&type=url&id={id}";
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using HttpResponseMessage resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if (resp.IsSuccessStatusCode)
            {
                string? mediaType = resp.Content.Headers.ContentType?.MediaType;
                if (mediaType is "audio/mpeg" or "audio/mp3" or "audio/x-mpeg")
                {
                    string? finalUrl = resp.RequestMessage?.RequestUri?.ToString();
                    if (!string.IsNullOrEmpty(finalUrl) && finalUrl.Contains("music.126.net"))
                        return finalUrl;
                }
            }
        }
        catch { }

        try
        {
            string url = $"https://api.vkeys.cn/v2/music/netease?id={id}&quality=4";
            using HttpResponseMessage resp = await Http.GetAsync(url);
            if (resp.IsSuccessStatusCode)
            {
                using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("data", out JsonElement data) &&
                    data.TryGetProperty("url", out JsonElement u) && u.ValueKind == JsonValueKind.String)
                {
                    string? s = u.GetString();
                    if (!string.IsNullOrEmpty(s))
                        return s;
                }
            }
        }
        catch { }

        return null;
    }

    public static async Task<bool> IsPlayableAudioAsync(string url)
    {
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using HttpResponseMessage resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode)
                return false;
            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            long? len = resp.Content.Headers.ContentLength;
            bool audio = mediaType != null && mediaType.StartsWith("audio", StringComparison.OrdinalIgnoreCase);
            return audio && (len == null || len > 100_000);
        }
        catch
        {
            return false;
        }
    }

    public async Task<(string title, string artist, string cover, string jump, string playUrl)> ResolveOtherPlatformInfoAsync(string platform, string id)
    {
        string title = id, artist = platform, cover = "", jump = "", play = "";
        try
        {
            if (platform == "qq")
            {
                jump = $"https://y.qq.com/n/ryqq/songDetail/{id}";
                string mid = id;
                if (long.TryParse(id, out _))
                {
                    string su = "https://c.y.qq.com/soso/fcgi-bin/client_search_cp?w=" + Uri.EscapeDataString(title) + "&format=json&n=1&p=1";
                    using HttpRequestMessage sreq = new(HttpMethod.Get, su);
                    sreq.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
                    sreq.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
                    using HttpResponseMessage sresp = await Http.SendAsync(sreq);
                    using JsonDocument sdoc = JsonDocument.Parse(await sresp.Content.ReadAsStringAsync());
                    mid = sdoc.RootElement.GetProperty("data").GetProperty("song").GetProperty("list")[0]
                        .GetProperty("songmid").GetString() ?? mid;
                    jump = $"https://y.qq.com/n/ryqq/songDetail/{mid}";
                }

                string u = "https://c.y.qq.com/v8/fcg-bin/fcg_play_single_song.fcg?songmid=" + mid +
                           "&platform=yqq&format=json&inCharset=utf8&outCharset=utf-8";
                using HttpRequestMessage req = new(HttpMethod.Get, u);
                req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
                req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
                using HttpResponseMessage resp = await Http.SendAsync(req);
                using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                JsonElement dd = doc.RootElement.GetProperty("data")[0];
                title = dd.GetProperty("title").GetString() ?? title;
                artist = string.Join("/", dd.GetProperty("singer").EnumerateArray().Select(a => a.GetProperty("name").GetString()));
                string albid = dd.GetProperty("album").GetProperty("mid").GetString() ?? "";
                if (albid.Length > 0)
                    cover = "https://y.qq.com/music/photo_new/T002R300x300M000" + albid + ".jpg";
                play = await ResolveQQPlayUrlAsync(mid);
            }
            else if (platform == "kugou")
            {
                jump = $"https://www.kugou.com/song/#hash={id}";
                string u = "https://wwwapi.kugou.com/yy/index.php?r=play/getdata&hash=" + Uri.EscapeDataString(id);
                using HttpRequestMessage req = new(HttpMethod.Get, u);
                req.Headers.TryAddWithoutValidation("Referer", "https://www.kugou.com/");
                req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
                req.Headers.TryAddWithoutValidation("Cookie", "kg_mid=1; kg_dfid=1");
                using HttpResponseMessage resp = await Http.SendAsync(req);
                using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("data", out JsonElement dd) && dd.ValueKind == JsonValueKind.Object)
                {
                    title = dd.TryGetProperty("audio_name", out JsonElement an) ? an.GetString() ?? title : title;
                    artist = dd.TryGetProperty("author_name", out JsonElement au) ? au.GetString() ?? artist : artist;
                    cover = dd.TryGetProperty("img", out JsonElement im) ? im.GetString() ?? "" : "";
                    play = dd.TryGetProperty("play_url", out JsonElement pu) ? pu.GetString() ?? "" : "";
                }
            }
            else if (platform == "migu")
            {
                jump = $"https://music.migu.cn/v3/music/song/{id}";
            }
            else
            {
                jump = id;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "获取 {Platform} 歌曲信息失败，使用 ID 兜底", platform);
        }

        if (string.IsNullOrWhiteSpace(title)) title = id;
        if (string.IsNullOrWhiteSpace(artist)) artist = platform;
        return (title, artist, cover, jump, play);
    }

    private async Task<string> ResolveQQPlayUrlAsync(string songMid)
    {
        try
        {
            string payload = "{\"req_0\":{\"module\":\"vkey.GetVkeyServer\",\"method\":\"CgiGetVkey\",\"param\":{" +
                             "\"guid\":\"10000\",\"songmid\":[\"" + songMid + "\"],\"songtype\":[0]," +
                             "\"uin\":\"0\",\"loginflag\":1,\"platform\":\"20\"}}," +
                             "\"comm\":{\"uin\":0,\"format\":\"json\",\"ct\":24,\"cv\":0}}";
            using HttpRequestMessage req = new(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
            req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await Http.SendAsync(req);
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("req_0", out JsonElement req0) ||
                !req0.TryGetProperty("data", out JsonElement data) ||
                !data.TryGetProperty("sip", out JsonElement sip) || sip.GetArrayLength() == 0 ||
                !data.TryGetProperty("midurlinfo", out JsonElement midInfo) || midInfo.GetArrayLength() == 0)
                return "";

            string sip0 = sip[0].GetString() ?? "";
            string purl = midInfo[0].TryGetProperty("purl", out JsonElement p) ? p.GetString() ?? "" : "";
            if (sip0.Length == 0 || purl.Length == 0)
                return "";
            string url = sip0 + purl;
            return await IsPlayableAudioAsync(url) ? url : "";
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "QQ 音乐直链解析失败");
            return "";
        }
    }

    // ==================== 卡片签名与套壳 ====================

    public static async Task<string?> SignMusicCardAsync(string signUrl, string type, string id)
    {
        return await PostSignAsync(signUrl, new { type, id });
    }

    public static async Task<string?> SignNcmCardAsync(
        string signUrl, string cardId, string title, string artist, string cover, string playUrl, string platformType = "163")
    {
        string songUrl = platformType switch
        {
            "qq" => $"https://y.qq.com/n/ryqq/songDetail/{cardId}",
            "kugou" => $"https://www.kugou.com/song/#hash={cardId}",
            "kuwo" => $"https://www.kuwo.cn/play_detail/{cardId}",
            "migu" => $"https://music.migu.cn/v3/music/song/{cardId}",
            "bilibili" => $"https://www.bilibili.com/video/{cardId}",
            "link" => cardId,
            _ => $"https://music.163.com/song?id={cardId}"
        };

        string? byFields = await PostSignAsync(signUrl, new
        {
            type = "custom",
            url = songUrl,
            audio = playUrl,
            title = string.IsNullOrWhiteSpace(title) ? "未知歌曲" : title,
            singer = string.IsNullOrWhiteSpace(artist) ? "未知" : artist,
            content = string.IsNullOrWhiteSpace(artist) ? "未知" : artist,
            image = string.IsNullOrWhiteSpace(cover) ? DefaultCover : cover
        });
        if (byFields != null)
            return byFields;

        return platformType is "163" or "search"
            ? await PostSignAsync(signUrl, new { type = "163", id = cardId })
            : null;
    }

    private static async Task<string?> PostSignAsync(string signUrl, object payload)
    {
        try
        {
            using StringContent content = new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await Http.PostAsync(signUrl, content);
            if (!resp.IsSuccessStatusCode)
                return null;
            string body = (await resp.Content.ReadAsStringAsync()).Trim();
            if (body.StartsWith('{'))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("data", out JsonElement d) && d.ValueKind == JsonValueKind.String)
                        return EnsureCardFields(d.GetString());
                }
                catch { }
            }
            return EnsureCardFields(body.Length > 10 ? body : null);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> SignMusicArkAsync(
        string arkUrl, string token, string platform, string cardId,
        string title, string artist, string cover, string playUrl, string jumpUrl)
    {
        try
        {
            string fmt = platform switch { "163" or "search" => "netease", _ => platform };
            string musicUrl = platform is "163" or "search"
                ? $"http://music.163.com/song/media/outer/url?id={cardId}.mp3"
                : playUrl;
            string jump = platform is "163" or "search" ? $"http://music.163.com/song?id={cardId}" : jumpUrl;

            List<string> q =
            [
                "key=" + Uri.EscapeDataString(token),
                "format=" + Uri.EscapeDataString(fmt),
                "song=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(title) ? "未知歌曲" : title),
                "singer=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(artist) ? "未知" : artist),
                "url=" + Uri.EscapeDataString(musicUrl ?? ""),
                "jump=" + Uri.EscapeDataString(jump ?? ""),
                "cover=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(cover) ? DefaultCover : cover)
            ];

            string arkBase = arkUrl;
            string arkQuery = "";
            int qi = arkUrl.IndexOf('?');
            if (qi >= 0)
            {
                arkBase = arkUrl[..qi];
                arkQuery = arkUrl[(qi + 1)..].TrimEnd('&');
                if (arkQuery.Contains("key=", StringComparison.OrdinalIgnoreCase))
                    q.RemoveAll(x => x.StartsWith("key=", StringComparison.OrdinalIgnoreCase));
            }
            if (arkQuery.Length > 0)
                q.Insert(0, arkQuery);

            string fullUrl = arkBase + "?" + string.Join("&", q);
            using HttpResponseMessage resp = await Http.GetAsync(fullUrl);
            if (!resp.IsSuccessStatusCode)
            {
                LastArkServiceUnavailable = true;
                return null;
            }
            string body = (await resp.Content.ReadAsStringAsync()).Trim();
            if (!body.StartsWith('{'))
            {
                LastArkServiceUnavailable = true;
                return null;
            }

            LastArkServiceUnavailable = false;
            using JsonDocument doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("code", out JsonElement codeEl) || OneBotSegment.ReadLong(codeEl) != 200)
            {
                string arkMsg = doc.RootElement.TryGetProperty("msg", out JsonElement mm) ? mm.GetString() ?? "" : "";
                logger.LogWarning("ARK 签名被拒（业务错误）：{Msg}", arkMsg);
                return null;
            }
            if (!doc.RootElement.TryGetProperty("data", out JsonElement dataEl))
                return null;

            string cardJson = dataEl.ValueKind == JsonValueKind.String ? dataEl.GetString() ?? "" : dataEl.GetRawText();
            return EnsureCardFields(cardJson);
        }
        catch (Exception ex)
        {
            LastArkServiceUnavailable = true;
            logger.LogDebug(ex, "ARK 签名失败");
            return null;
        }
    }

    public static string? ApplyCardShell(string? cardJson, string? template, long botUin)
    {
        if (string.IsNullOrWhiteSpace(cardJson) || !cardJson.TrimStart().StartsWith('{'))
            return cardJson;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(cardJson);
            JsonObject node = JsonNode.Parse(doc.RootElement.GetRawText())!.AsObject();

            long appid = 100495085;
            long uin = botUin;
            string tagIcon = "https://p.qpic.cn/qqconnect/0/app_100495085_1626060999/100?max-age=2592000&t=0";
            if (!string.IsNullOrWhiteSpace(template) && template.TrimStart().StartsWith('{'))
            {
                try
                {
                    using JsonDocument tdoc = JsonDocument.Parse(template);
                    if (tdoc.RootElement.TryGetProperty("meta", out JsonElement tmeta) &&
                        tmeta.TryGetProperty("music", out JsonElement tmusic))
                    {
                        if (tmusic.TryGetProperty("appid", out JsonElement ta) && ta.TryGetInt64(out long taVal) && taVal != 0)
                            appid = taVal;
                        else if (tdoc.RootElement.TryGetProperty("extra", out JsonElement tex) &&
                                 tex.TryGetProperty("appid", out JsonElement tea) && tea.TryGetInt64(out long teaVal) && teaVal != 0)
                            appid = teaVal;
                        if (tmusic.TryGetProperty("tagIcon", out JsonElement tti))
                            tagIcon = tti.GetString() ?? tagIcon;
                    }
                    if (tdoc.RootElement.TryGetProperty("extra", out JsonElement tex2) &&
                        tex2.TryGetProperty("uin", out JsonElement tu) && tu.TryGetInt64(out long tuVal) && tuVal != 0)
                        uin = tuVal;
                }
                catch { }
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!node.ContainsKey("extra"))
            {
                node["extra"] = new JsonObject
                {
                    ["app_type"] = 1,
                    ["appid"] = appid,
                    ["uin"] = uin
                };
            }

            if (node["config"] is not JsonObject cfg)
            {
                cfg = new JsonObject();
                node["config"] = cfg;
            }
            cfg["app_type"] = 1;
            cfg["appid"] = appid;
            cfg["uin"] = uin;
            if (!cfg.ContainsKey("ctime")) cfg["ctime"] = now;
            if (!cfg.ContainsKey("forward")) cfg["forward"] = 1;
            if (!cfg.ContainsKey("type")) cfg["type"] = "normal";
            if (!cfg.ContainsKey("autosize")) cfg["autosize"] = 1;
            if (!cfg.ContainsKey("token")) cfg["token"] = Guid.NewGuid().ToString("N");

            if (node["meta"]?["music"] is JsonObject music)
            {
                music["app_type"] = 1;
                if (!music.ContainsKey("appid")) music["appid"] = appid;
                if (!music.ContainsKey("ctime")) music["ctime"] = now;
                if (!music.ContainsKey("uin")) music["uin"] = uin;
                if (!music.ContainsKey("tagIcon")) music["tagIcon"] = tagIcon;
            }
            else if (node["meta"]?["news"] is JsonObject news)
            {
                news["app_type"] = 1;
                if (!news.ContainsKey("appid")) news["appid"] = appid;
                if (!news.ContainsKey("ctime")) news["ctime"] = now;
                if (!news.ContainsKey("uin")) news["uin"] = uin;
                if (!news.ContainsKey("tagIcon")) news["tagIcon"] = tagIcon;
            }

            return EnsureCardFields(node.ToJsonString(CardJsonOptions));
        }
        catch
        {
            return EnsureCardFields(cardJson);
        }
    }

    public static string? EnsureCardFields(string? cardJson)
    {
        if (string.IsNullOrWhiteSpace(cardJson) || !cardJson.TrimStart().StartsWith('{'))
            return cardJson;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(cardJson);
            JsonObject node = JsonNode.Parse(doc.RootElement.GetRawText())!.AsObject();
            bool changed = false;
            if (!node.ContainsKey("ver")) { node["ver"] = "0.0.0.1"; changed = true; }
            if (!node.ContainsKey("prompt"))
            {
                string title = node["meta"]?["music"]?["title"]?.GetValue<string>() ?? "";
                node["prompt"] = string.IsNullOrEmpty(title) ? "[分享]" : $"[分享]{title}";
                changed = true;
            }
            if (!node.ContainsKey("view"))
            {
                node["view"] = node["meta"]?.AsObject().ContainsKey("music") == true ? "music" : "news";
                changed = true;
            }
            return changed ? node.ToJsonString(CardJsonOptions) : cardJson;
        }
        catch
        {
            return cardJson;
        }
    }

    // ==================== B站视频卡片 ====================

    public async Task<string> NormalizeBiliInputAsync(string input)
    {
        string raw = (input ?? "").Trim();
        Match m = Regex.Match(raw, @"BV[0-9A-Za-z]{10}");
        if (m.Success)
            return m.Value;
        if (!raw.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return raw;
        try
        {
            if (!await IsPublicHttpUrlAsync(raw))
                return raw;
            using HttpRequestMessage req = new(HttpMethod.Get, raw);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using HttpResponseMessage resp = await Http.SendAsync(req);
            if (!FinalHopIsPublic(resp))
                return raw;
            string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
            Match m2 = Regex.Match(finalUrl, @"BV[0-9A-Za-z]{10}");
            if (m2.Success)
                return m2.Value;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "B站短链解析失败：{Input}", raw);
        }
        return raw;
    }

    public async Task<(bool ok, string title, string up, string cover, string? error)> FetchBiliVideoInfoAsync(string bv)
    {
        try
        {
            string url = $"https://api.bilibili.com/x/web-interface/view?bvid={Uri.EscapeDataString(bv)}";
            string biliCookie = "buvid3=1; b_nut=1";
            try
            {
                using HttpRequestMessage homeReq = new(HttpMethod.Get, "https://www.bilibili.com/");
                homeReq.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
                using HttpResponseMessage homeResp = await Http.SendAsync(homeReq);
                if (homeResp.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookies))
                {
                    List<string> parts = [];
                    foreach (string c in cookies)
                    {
                        string kv = c.Split(';')[0];
                        if (kv.StartsWith("buvid3=") || kv.StartsWith("b_nut=") || kv.StartsWith("buvid4="))
                            parts.Add(kv);
                    }
                    if (parts.Count > 0)
                        biliCookie = string.Join("; ", parts);
                }
            }
            catch { }

            async Task<string> FetchViewAsync()
            {
                using HttpRequestMessage req = new(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Referer", $"https://www.bilibili.com/video/{bv}");
                req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
                req.Headers.TryAddWithoutValidation("Cookie", biliCookie);
                using HttpResponseMessage resp = await Http.SendAsync(req);
                using MemoryStream ms = new();
                await resp.Content.CopyToAsync(ms);
                return Encoding.UTF8.GetString(ms.ToArray());
            }

            string body = await FetchViewAsync();
            if (body.Contains("\"code\":-412"))
            {
                logger.LogWarning("B站接口触发风控(-412)，1.5 秒后重试一次");
                await Task.Delay(1500);
                body = await FetchViewAsync();
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                return (false, "", "", "", $"B站接口返回异常（可能被风控或限流），请稍后重试；BV号：{bv}");
            }

            using (doc)
            {
                long code = doc.RootElement.TryGetProperty("code", out JsonElement codeEl) ? OneBotSegment.ReadLong(codeEl) : 0;
                if (code != 0)
                {
                    string msg = doc.RootElement.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? "" : "";
                    string friendly = code switch
                    {
                        -400 => "请求错误（BV号格式不对或参数有误）",
                        -404 => "视频不存在（可能已被删除或BV号有误）",
                        -352 => "触发风控（请稍后重试或降低频率）",
                        _ => msg.Length > 0 ? msg : "接口返回错误"
                    };
                    return (false, "", "", "", $"未找到该B站视频：{bv}（{friendly}，code={code}）");
                }

                if (!doc.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                    return (false, "", "", "", $"B站视频信息不完整（{bv}），请确认BV号是否正确或稍后重试");

                string title = data.TryGetProperty("title", out JsonElement t) ? t.GetString() ?? "" : "";
                string up = data.TryGetProperty("owner", out JsonElement owner) && owner.ValueKind == JsonValueKind.Object &&
                            owner.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                string cover = data.TryGetProperty("pic", out JsonElement p) ? p.GetString() ?? "" : "";
                if (cover.StartsWith("//"))
                    cover = "https:" + cover;
                if (string.IsNullOrWhiteSpace(title)) title = bv;
                if (string.IsNullOrWhiteSpace(cover)) cover = DefaultCover;
                return (true, title, up, cover, null);
            }
        }
        catch (Exception ex)
        {
            return (false, "", "", "", $"B站视频信息获取失败：{ex.Message}");
        }
    }

    public async Task<string?> TrySignBiliCardAsync(string bv, string title, string up, string cover, string jump)
    {
        QQEnhanceConfig cfg = config.QQEnhance;
        if (!cfg.BiliCardUseSign)
            return null;
        string t = string.IsNullOrWhiteSpace(title) ? bv : title;
        string a = string.IsNullOrWhiteSpace(up) ? "bilibili" : up;

        if (cfg.MusicArkEnabled && !string.IsNullOrWhiteSpace(cfg.MusicArkToken))
        {
            try
            {
                string? arkJson = await SignMusicArkAsync(
                    cfg.MusicArkUrl.Trim(), cfg.MusicArkToken.Trim(), "bilibili", bv, t, a, cover, jump, jump);
                if (arkJson != null)
                    return arkJson;
            }
            catch { }
        }

        List<string> signUrls = [cfg.MusicSignUrl?.Trim() ?? ""];
        if (cfg.MusicSignAutoFallback)
            signUrls.Add(cfg.MusicSignFallbackUrl?.Trim() ?? "");

        foreach (string signUrl in signUrls)
        {
            if (signUrl.Length == 0)
                continue;
            string? card = await SignNcmCardAsync(signUrl, bv, t, a, cover, jump, platformType: "bilibili");
            if (card != null)
                return card;
        }
        return null;
    }

    public static string BuildBiliFallbackCardJson(string title, string up, string cover, string jump, long botUin)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var card = new
        {
            app = "com.tencent.structmsg",
            view = "news",
            ver = "0.0.0.1",
            prompt = $"[分享]{title}",
            config = new { autosize = 1, ctime = now, forward = 1, type = "normal" },
            meta = new
            {
                news = new
                {
                    app_type = 1,
                    appid = BiliArkAppId,
                    ctime = now,
                    desc = up,
                    jumpUrl = jump,
                    preview = cover,
                    tag = "哔哩哔哩",
                    tagIcon = "https://www.bilibili.com/favicon.ico",
                    title,
                    uin = botUin
                }
            }
        };
        return JsonSerializer.Serialize(card, CardJsonOptions);
    }
}
