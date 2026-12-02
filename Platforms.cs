using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LudengMarker
{
    /// <summary>统一的直播状态。</summary>
    internal enum LiveState
    {
        Unknown = 0,
        Live = 1,
        Replay = 2,   // 轮播 / 放录像，主播本人不在播
        Offline = 3,
    }

    /// <summary>一次房间查询的结果。</summary>
    internal sealed class RoomInfo
    {
        public string Platform;      // bilibili / douyu / huya
        public string PlatformName;
        public string RoomId;        // 平台接口认的规范房间号
        public string InputId;       // 用户输入的原始号（可能是靓号）
        public LiveState State = LiveState.Unknown;
        public long? LiveStartMs;    // 本次（或上次）开播时刻，ms
        public bool LiveStartExact;  // false 表示这是"上次开播"，不是当前在播的开播时间
        public string Title;
        public string Anchor;
        public string Note;          // 给用户看的补充说明

        /// <summary>
        /// 平台报告"直播中"，但开播时间早得离谱时，这个时间多半是残留的旧值。
        /// 直播最长也就几十小时（超长连播/马拉松除外），超过 7 天基本可以断定不对。
        /// 用错了这个时间，整张表的时间轴会偏到十万八千里，所以宁可标成可疑让用户确认。
        /// </summary>
        public bool StartSuspect;
    }

    /// <summary>批量刷新时用的紧凑快照：只留界面上要显示、以及打点要用的字段。</summary>
    internal sealed class RoomSnapshot
    {
        public string Key;          // 前端给的本地 id，原样回传，前端据此对齐行
        public string Platform;
        public string PlatformName;
        public string RoomId;
        public string Title;
        public string Anchor;
        public string Note;
        public LiveState State = LiveState.Unknown;
        public long? LiveStartMs;
        public bool LiveStartExact;
        public bool StartSuspect;
        public string Error;        // 非空表示这次没刷成功，字段是给用户看的原因
    }

    /// <summary>
    /// 平台适配器。每个平台只做一件事：把「用户输入的号」变成 RoomInfo。
    /// 全部在宿主进程里发请求 —— 三家平台的接口都没有 CORS 头，
    /// 在网页里 fetch 一定被浏览器拦，这是本工具必须有桌面版的硬理由。
    /// </summary>
    internal static class Platforms
    {
        /// <summary>日志出口。宿主启动时接上 Program.Log；不接就是静默。</summary>
        public static Action<string> Logger;

        private static void Log(string msg)
        {
            try { Logger?.Invoke(msg); } catch { }
        }

        private static readonly HttpClient Http = Build();

        private static HttpClient Build()
        {
            var c = new HttpClient(new HttpClientHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip
                                       | System.Net.DecompressionMethods.Deflate
            })
            { Timeout = TimeSpan.FromSeconds(12) };
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language",
                "zh-CN,zh;q=0.9");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept",
                "application/json, text/plain, */*");
            return c;
        }

        public class PlatformDef
        {
            public string Key;
            public string Name;
            public string[] Hosts;
        }

        public static readonly PlatformDef[] All =
        {
            new PlatformDef { Key = "bilibili", Name = "哔哩哔哩",
                Hosts = new[] { "live.bilibili.com", "b23.tv" } },
            new PlatformDef { Key = "douyu", Name = "斗鱼",
                Hosts = new[] { "douyu.com" } },
            new PlatformDef { Key = "huya", Name = "虎牙",
                Hosts = new[] { "huya.com" } },
        };

        public static string NameOf(string key)
        {
            foreach (var p in All) if (p.Key == key) return p.Name;
            return key;
        }

        /// <summary>
        /// 从用户输入里拆出平台与房间号。支持：
        ///   21484828                         → 纯数字，平台待定（按候选顺序试）
        ///   https://live.bilibili.com/21484828
        ///   https://www.douyu.com/9999
        ///   https://www.huya.com/660000
        ///   live.bilibili.com/21484828
        ///   https://live.bilibili.com/h5/6   → 6（h5 只是播放器路径，不是房间号）
        ///   https://b23.tv/AbCdEf            → 短链，交给 QueryCoreAsync 跟跳转
        /// </summary>
        public static void ParseInput(string raw, out string platform, out string id)
        {
            platform = null;
            id = null;
            if (string.IsNullOrWhiteSpace(raw)) return;
            var s = raw.Trim();

            foreach (var p in All)
            {
                foreach (var host in p.Hosts)
                {
                    var at = s.IndexOf(host, StringComparison.OrdinalIgnoreCase);
                    if (at < 0) continue;

                    var tail = s.Substring(at + host.Length);

                    // b23.tv/xxxx 的尾巴是短码而不是房间号，得联网跟一次跳转才知道真号
                    if (host.EndsWith("b23.tv", StringComparison.OrdinalIgnoreCase))
                    {
                        var code = FirstPathSegment(tail);
                        if (!string.IsNullOrEmpty(code)) { platform = p.Key; id = code; return; }
                        continue;
                    }

                    var got = ExtractRoomId(tail);
                    if (!string.IsNullOrEmpty(got)) { platform = p.Key; id = got; return; }
                    // 域名对上了但尾巴里抠不出号（比如只粘了个站点首页）——当没认出来
                }
            }

            // 纯数字或纯字母数字（虎牙支持 amazingj 这类别名）
            var m2 = Regex.Match(s, @"^([A-Za-z0-9_]{1,20})$");
            if (m2.Success) id = m2.Groups[1].Value;
        }

        /// <summary>
        /// 从域名之后的部分里抠房间号。
        /// 为什么不能直接在整个串上抓第一段数字：live.bilibili.com/h5/6 会抓到 h5 里的 5。
        /// 正确做法是按路径分段、从后往前找「纯数字段」，因为房间号永远是路径的最后一段。
        /// </summary>
        private static string ExtractRoomId(string tail)
        {
            if (string.IsNullOrEmpty(tail)) return null;
            tail = tail.Trim();
            if (tail.Length == 0) return null;

            // 尾巴可能直接就是号（没写 http://，只写了 live.bilibili.com/6），也可能带 query
            var q = tail.IndexOf('?');
            var pathPart = q >= 0 ? tail.Substring(0, q) : tail;

            // query 里明确写了 room_id= / roomid= / rid= 的话优先信它
            if (q >= 0)
            {
                var mq = Regex.Match(tail.Substring(q + 1),
                    @"(?:^|&)(?:room_?id|rid)=(\d{1,12})(?:&|#|$)", RegexOptions.IgnoreCase);
                if (mq.Success) return mq.Groups[1].Value;
            }

            var segs = pathPart.Split(new[] { '/', '#', '&', ';' },
                                       StringSplitOptions.RemoveEmptyEntries);

            // 1) 从后往前找纯数字段
            for (int i = segs.Length - 1; i >= 0; i--)
                if (Regex.IsMatch(segs[i], @"^\d{1,12}$")) return segs[i];

            // 2) 没有纯数字段：虎牙支持字母别名，取最后一个合法别名
            for (int i = segs.Length - 1; i >= 0; i--)
            {
                var seg = segs[i];
                if (Regex.IsMatch(seg, @"^[A-Za-z][A-Za-z0-9_]{0,19}$") && !IsNoiseSegment(seg))
                    return seg;
            }
            return null;
        }

        private static string FirstPathSegment(string tail)
        {
            if (string.IsNullOrEmpty(tail)) return null;
            var segs = tail.Trim().Split(new[] { '/', '?', '#', '&' },
                                          StringSplitOptions.RemoveEmptyEntries);
            return segs.Length > 0 ? segs[0] : null;
        }

        // 站点功能路由名，绝不是房间号。虎牙会把 /lol、/directory 这类当栏目名。
        private static readonly HashSet<string> NoiseSegments = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase)
        {
            "h5", "h5player", "player", "room", "index", "home", "homepage",
            "directory", "game", "games", "topic", "category", "list", "search",
            "rank", "ranklist", "login", "signup", "config", "api", "mobile",
            "v", "video", "videos", "activity", "act", "gift", "follow",
        };

        private static bool IsNoiseSegment(string seg) => NoiseSegments.Contains(seg);

        /// <summary>猜平台：链接里有域名就直接定；否则返回 null 表示要逐个试。</summary>
        public static string GuessPlatform(string raw)
        {
            ParseInput(raw, out var p, out _);
            return p;
        }

        /// <summary>
        /// 查询房间。lite 参数是为「常用直播间」批量刷新预留的：
        /// 批量场景下对单个房间的容错要求更低，但实测发现 B站省掉主播名查询后
        /// 列表里就只剩一串数字（主播名对"常用直播间"来说是核心信息），
        /// 而 8 个房间 4 并发实测只要 250 ms，省这一趟并不划算，所以 B站不再跳过。
        /// 参数保留是为了将来接入更贵的步骤（比如需要登录态的接口）时有地方收口。
        /// </summary>
        public static async Task<RoomInfo> QueryAsync(string raw, string forcedPlatform, bool lite = false)
        {
            var info = await QueryCoreAsync(raw, forcedPlatform, lite);
            SanityCheck(info);
            return info;
        }

        /// <summary>
        /// 批量查一批房间（常用直播间面板用）。
        /// 并发度压到 4：B站对同一 IP 的短时间集中请求挺敏感，
        /// 十几个房间一把全推出去很容易吃 412。4 路并发刷 15 个房间约 2~4 秒，
        /// 比串行快得多，又不会触发风控。
        /// </summary>
        public static async Task<List<RoomSnapshot>> QueryManyAsync(
            IEnumerable<(string key, string room, string platform)> items, int concurrency = 4)
        {
            var list = items.ToList();
            var results = new RoomSnapshot[list.Count];
            using var gate = new System.Threading.SemaphoreSlim(Math.Max(1, concurrency));

            var tasks = list.Select(async (it, idx) =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var info = await QueryAsync(it.room, it.platform, lite: true).ConfigureAwait(false);
                    results[idx] = new RoomSnapshot
                    {
                        Key = it.key,
                        Platform = info.Platform,
                        PlatformName = info.PlatformName,
                        RoomId = info.RoomId ?? info.InputId,
                        Title = info.Title,
                        Anchor = info.Anchor,
                        Note = info.Note,
                        State = info.State,
                        LiveStartMs = info.LiveStartMs,
                        LiveStartExact = info.LiveStartExact,
                        StartSuspect = info.StartSuspect,
                    };
                }
                catch (Exception ex)
                {
                    results[idx] = new RoomSnapshot
                    {
                        Key = it.key,
                        Platform = it.platform,
                        PlatformName = NameOf(it.platform),
                        RoomId = it.room,
                        Error = ex.Message,
                    };
                }
                finally { gate.Release(); }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);

            // 保持前端给的原始顺序，界面上的行不会跳
            return results.Where(r => r != null).ToList();
        }

        /// <summary>查完之后统一做一次合理性检查，避免把平台的残留数据当成真的。</summary>
        private static void SanityCheck(RoomInfo info)
        {
            if (info == null) return;

            if (info.LiveStartMs.HasValue && info.State == LiveState.Live)
            {
                var liveSec = (DateTimeOffset.Now.ToUnixTimeMilliseconds() - info.LiveStartMs.Value) / 1000.0;
                if (liveSec > 7 * 86400)
                {
                    info.StartSuspect = true;
                    info.Note = Append(info.Note,
                        "开播时间距今已 " + (int)(liveSec / 86400) + " 天，多半是平台残留的旧值，请核对");
                }
                else if (liveSec < -120)
                {
                    info.StartSuspect = true;
                    info.Note = Append(info.Note, "开播时间在未来，平台数据异常，请手动填");
                }
            }
        }

        private static string Append(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a)) return b;
            return a + "；" + b;
        }

        private static async Task<RoomInfo> QueryCoreAsync(string raw, string forcedPlatform, bool lite)
        {
            ParseInput(raw, out var fromUrl, out var id);
            if (string.IsNullOrEmpty(id)) throw new Exception("房间号不合法：请填房间号或直播间链接");

            var plat = fromUrl ?? forcedPlatform;

            // b23.tv 短链拿到的只是短码，得联网跟一次跳转才能换成真房间号
            if (plat == "bilibili" && !Regex.IsMatch(id, @"^\d+$"))
            {
                var resolved = await ResolveB23Async(id);
                if (string.IsNullOrEmpty(resolved))
                    throw new Exception("b23.tv 短链跟不到房间号，请先浏览器打开一次再粘完整链接");
                id = resolved;
            }

            if (plat != null)
            {
                var r = await QueryOneAsync(plat, id, lite);
                if (r != null) return r;
                throw new Exception(NameOf(plat) + " 没查到该房间");
            }

            // 纯数字且没指定平台：按 B站 → 斗鱼 → 虎牙 依次试。
            // B站数字号最不容易误判（斗鱼/虎牙几乎不会和 B站撞号后还都存在的概率低），
            // 但三家都试一遍、取第一个成功的，失败信息汇总抛出。
            var errors = new List<string>();
            foreach (var p in new[] { "bilibili", "douyu", "huya" })
            {
                try
                {
                    var r = await QueryOneAsync(p, id, lite);
                    if (r != null) return r;
                }
                catch (Exception ex) { errors.Add(NameOf(p) + ": " + ex.Message); }
            }
            throw new Exception("三个平台都没查到这座房间（" + string.Join("；", errors) + "）");
        }

        /// <summary>b23.tv/xxxx → live.bilibili.com/6 这样的跳转，从中取数字房间号。</summary>
        private static async Task<string> ResolveB23Async(string code)
        {
            try
            {
                using var req = new HttpRequestMessage(
                    HttpMethod.Get, "https://b23.tv/" + Uri.EscapeDataString(code));
                // 不自动跟跳转，自己读 Location，省一次完整页面下载
                using var handler = new HttpClientHandler { AllowAutoRedirect = false };
                using var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
                c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                    "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                using var resp = await c.SendAsync(req);
                var loc = resp.Headers.Location?.ToString();
                Log("b23 短链 " + code + " → " + (loc ?? "(无跳转)"));
                if (string.IsNullOrEmpty(loc)) return null;
                return ExtractRoomId(loc);
            }
            catch (Exception ex)
            {
                Log("b23 短链解析失败: " + ex.Message);
                return null;
            }
        }

        private static async Task<RoomInfo> QueryOneAsync(string plat, string id, bool lite)
        {
            switch (plat)
            {
                case "bilibili": return await BilibiliAsync(id, lite);
                case "douyu": return await DouyuAsync(id);
                case "huya": return await HuyaAsync(id);
                default: throw new Exception("不支持的平台：" + plat);
            }
        }

        /* ================= 哔哩哔哩 ================= */

        private static async Task<RoomInfo> BilibiliAsync(string id, bool lite)
        {
            if (!long.TryParse(id, out var num) || num <= 0) return null;

            var root = await GetJsonAsync(
                "https://api.live.bilibili.com/room/v1/Room/room_init?id=" + num,
                "https://live.bilibili.com/");
            var d = RequireData(root, "B站 room_init");

            long realRoom = d.TryGetProperty("room_id", out var rid) ? rid.GetInt64() : num;
            int liveStatus = d.TryGetProperty("live_status", out var ls) ? ls.GetInt32() : -1;

            var info = new RoomInfo
            {
                Platform = "bilibili", PlatformName = "哔哩哔哩",
                RoomId = realRoom.ToString(), InputId = id,
                State = liveStatus == 1 ? LiveState.Live
                      : liveStatus == 2 ? LiveState.Replay
                      : liveStatus == 0 ? LiveState.Offline
                      : LiveState.Unknown,
            };

            // live_time 是 Unix 秒；未开播时是哨兵 -62170012800
            if (d.TryGetProperty("live_time", out var lt) && lt.ValueKind == JsonValueKind.Number)
            {
                var sec = lt.GetInt64();
                if (sec > 0 && sec < 4102444800L)  // 排除哨兵，且 < 2100 年
                {
                    info.LiveStartMs = sec * 1000L;
                    info.LiveStartExact = info.State == LiveState.Live;
                    if (!info.LiveStartExact) info.Note = "这是上次开播时间";
                }
            }

            try
            {
                var info2 = await GetJsonAsync(
                    "https://api.live.bilibili.com/room/v1/Room/get_info?room_id=" + realRoom,
                    "https://live.bilibili.com/");
                var dd = RequireData(info2, "B站 get_info");
                if (dd.TryGetProperty("title", out var t)) info.Title = t.GetString();
                if (dd.TryGetProperty("live_status", out var ls2) && ls2.ValueKind == JsonValueKind.Number)
                {
                    var s2 = ls2.GetInt32();
                    info.State = s2 == 1 ? LiveState.Live
                               : s2 == 2 ? LiveState.Replay
                               : s2 == 0 ? LiveState.Offline
                               : info.State;
                }
                // get_info 里的 live_time 是格式化的字符串（未开播时为 "0000-00-00 00:00:00"），
                // 精度只到秒且没有时区。只在 room_init 没给出数值时兜底用，
                // 并且只在确认在播时采用 —— 否则容易把开播时间设成 1970 或本机时区错位。
                if (info.LiveStartMs == null && info.State == LiveState.Live &&
                    dd.TryGetProperty("live_time", out var lt2) &&
                    lt2.ValueKind == JsonValueKind.String)
                {
                    var s = lt2.GetString();
                    if (!string.IsNullOrEmpty(s) && !s.StartsWith("0000") &&
                        DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                    {
                        info.LiveStartMs = new DateTimeOffset(
                            DateTime.SpecifyKind(dt, DateTimeKind.Local)).ToUnixTimeMilliseconds();
                        info.LiveStartExact = true;
                    }
                }
            }
            catch (Exception ex) { Log("B站 get_info 失败（可忽略）: " + ex.Message); }

            try
            {
                // short_id 为 0 时这个接口仍会返回主播信息
                var u = await GetJsonAsync(
                    "https://api.live.bilibili.com/live_user/v1/UserInfo/get_anchor_in_room?roomid=" + realRoom,
                    "https://live.bilibili.com/");
                if (u.TryGetProperty("data", out var ud) &&
                    ud.TryGetProperty("info", out var uf) &&
                    uf.TryGetProperty("uname", out var un))
                    info.Anchor = un.GetString();
            }
            catch (Exception ex) { Log("B站 主播信息失败（可忽略）: " + ex.Message); }

            return info;
        }

        /* ================= 斗鱼 ================= */

        // 斗鱼的「靓号」只是别名：www.douyu.com/82088 与 /507882 是同一间，
        // 但 betard/82088 返回的是「房间已被关闭」的 HTML，只有 betard/507882 才是 JSON。
        private static readonly Regex DouyuRealId = new Regex(@"window\.room_id\s*=\s*(\d+)",
            RegexOptions.Compiled);

        private static async Task<RoomInfo> DouyuAsync(string id)
        {
            // 虎牙允许字母别名，斗鱼只认数字
            if (!Regex.IsMatch(id, @"^\d{1,10}$"))
            {
                throw new Exception("斗鱼房间号必须是数字（靓号如 82088 也可以，程序会自动换成真实号）");
            }

            string body = null;
            var realId = id;

            // 先用 betard 直接试；不是 JSON 说明撞上了靓号或已关闭的房间
            for (int attempt = 0; attempt < 2; attempt++)
            {
                body = await GetStringAsync("https://www.douyu.com/betard/" + realId,
                                            "https://www.douyu.com/");
                if (LooksLikeJson(body)) break;

                if (attempt == 0)
                {
                    // 回退：抓房间页 HTML，从 window.room_id 里取规范号
                    var page = await GetStringAsync("https://www.douyu.com/" + realId,
                                                     "https://www.douyu.com/");
                    var m = DouyuRealId.Match(page ?? "");
                    if (!m.Success || m.Groups[1].Value == realId)
                        throw new Exception("斗鱼房间 " + realId + " 已关闭或不存在");
                    realId = m.Groups[1].Value;
                }
            }

            if (!LooksLikeJson(body)) throw new Exception("斗鱼接口返回了网页而不是数据，可能被风控");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("room", out var room))
                throw new Exception("斗鱼接口没有 room 字段");

            var info = new RoomInfo
            {
                Platform = "douyu", PlatformName = "斗鱼",
                RoomId = realId, InputId = id,
            };
            if (realId != id) info.Note = "已把靓号 " + id + " 换成真实房间号";

            int showStatus = IntOf(room, "show_status", -1);
            int videoLoop = 0;
            if (room.TryGetProperty("room_biz_all", out var biz) &&
                biz.ValueKind == JsonValueKind.Object)
                videoLoop = IntOf(biz, "videoLoop", 0);

            // 注意：room.status 无论开没开播都是 '1'，不能用它判断。
            info.State = showStatus == 1
                ? (videoLoop == 1 ? LiveState.Replay : LiveState.Live)
                : showStatus == 2 ? LiveState.Offline : LiveState.Unknown;

            // show_time 是本次（或上次）开播的时间戳（秒）
            var st = LongOf(room, "show_time", 0);
            if (st > 0 && st < 4102444800L)
            {
                info.LiveStartMs = st * 1000L;
                info.LiveStartExact = info.State == LiveState.Live;
                if (!info.LiveStartExact) info.Note = (info.Note ?? "") + " 这是上次开播时间";
            }

            info.Title = StrOf(room, "room_name");
            info.Anchor = StrOf(room, "nickname") ?? StrOf(room, "owner_name");
            return info;
        }

        /* ================= 虎牙 ================= */

        private static async Task<RoomInfo> HuyaAsync(string id)
        {
            // 注意域名：www.huya.com/cache.php 早就改成返回网页了，
            // 只有 mp.huya.com 这一个还在给 JSON。这是实测结论，别改回去。
            var body = await GetStringAsync(
                "https://mp.huya.com/cache.php?m=Live&do=profileRoom&roomid=" +
                Uri.EscapeDataString(id),
                "https://www.huya.com/");

            if (!LooksLikeJson(body))
                throw new Exception("虎牙接口返回了网页，可能房间号不对或被风控");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (IntOf(root, "status", 0) != 200)
                throw new Exception("虎牙接口 status=" + IntOf(root, "status", -1));
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new Exception("虎牙接口没有 data 字段");

            var info = new RoomInfo
            {
                Platform = "huya", PlatformName = "虎牙", InputId = id,
            };

            // liveStatus 是字符串：ON / REPLAY / OFF / CLOSED
            var ls = StrOf(data, "liveStatus") ?? StrOf(data, "realLiveStatus") ?? "";
            switch (ls.ToUpperInvariant())
            {
                case "ON": info.State = LiveState.Live; break;
                case "REPLAY": info.State = LiveState.Replay; break;
                case "OFF": case "OFFLINE": case "CLOSED": info.State = LiveState.Offline; break;
                default: info.State = LiveState.Unknown; break;
            }

            if (data.TryGetProperty("liveData", out var ld) && ld.ValueKind == JsonValueKind.Object)
            {
                var st = LongOf(ld, "startTime", 0);
                if (st > 0 && st < 4102444800L)
                {
                    info.LiveStartMs = st * 1000L;
                    info.LiveStartExact = info.State == LiveState.Live;
                    if (!info.LiveStartExact) info.Note = "这是上次开播时间";
                }
                // 虎牙的 roomName 常是空串，真正的标题在 introduction 里
                info.Title = StrOf(ld, "roomName");
                if (string.IsNullOrWhiteSpace(info.Title)) info.Title = StrOf(ld, "introduction");
                info.Anchor = StrOf(ld, "nick");
                var realRoom = StrOf(ld, "profileRoom");
                if (!string.IsNullOrEmpty(realRoom)) info.RoomId = realRoom;
            }

            // 「一起看」这类房间 liveData 里的 startTime 可能缺失，退回 profileInfo
            if (data.TryGetProperty("profileInfo", out var pi) && pi.ValueKind == JsonValueKind.Object)
            {
                if (string.IsNullOrEmpty(info.Anchor)) info.Anchor = StrOf(pi, "nick");
                if (string.IsNullOrEmpty(info.RoomId))
                {
                    var pr = StrOf(pi, "profileRoom");
                    if (!string.IsNullOrEmpty(pr)) info.RoomId = pr;
                }
            }

            if (string.IsNullOrEmpty(info.RoomId)) info.RoomId = id;
            if (info.LiveStartMs == null && info.State == LiveState.Live)
                info.Note = (info.Note ?? "") + " 该房间没给开播时间，请手动填";

            return info;
        }

        /* ================= 小工具 ================= */

        private static bool LooksLikeJson(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            var t = s.TrimStart();
            return t.Length > 1 && (t[0] == '{' || t[0] == '[');
        }

        private static async Task<string> GetStringAsync(string url, string referer)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (referer != null) req.Headers.TryAddWithoutValidation("Referer", referer);
            using var resp = await Http.SendAsync(req);
            return await resp.Content.ReadAsStringAsync();
        }

        private static async Task<JsonElement> GetJsonAsync(string url, string referer)
        {
            var body = await GetStringAsync(url, referer);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }

        private static JsonElement RequireData(JsonElement root, string api)
        {
            if (!root.TryGetProperty("code", out var code) || code.GetInt32() != 0)
            {
                var msg = root.TryGetProperty("message", out var m) ? m.GetString()
                        : root.TryGetProperty("msg", out var m2) ? m2.GetString() : "未知错误";
                throw new Exception(api + " 返回 code=" + code + " " + msg);
            }
            if (!root.TryGetProperty("data", out var data))
                throw new Exception(api + " 没有 data 字段");
            return data;
        }

        private static string StrOf(JsonElement o, string name)
        {
            if (!o.TryGetProperty(name, out var v)) return null;
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.ToString(),
                _ => null
            };
        }

        private static int IntOf(JsonElement o, string name, int dflt)
        {
            if (!o.TryGetProperty(name, out var v)) return dflt;
            switch (v.ValueKind)
            {
                case JsonValueKind.Number: return v.TryGetInt32(out var i) ? i : dflt;
                case JsonValueKind.String:
                    return int.TryParse(v.GetString(), out var s) ? s : dflt;
                default: return dflt;
            }
        }

        private static long LongOf(JsonElement o, string name, long dflt)
        {
            if (!o.TryGetProperty(name, out var v)) return dflt;
            switch (v.ValueKind)
            {
                case JsonValueKind.Number: return v.TryGetInt64(out var i) ? i : dflt;
                case JsonValueKind.String:
                    return long.TryParse(v.GetString(), out var s) ? s : dflt;
                default: return dflt;
            }
        }
    }
}