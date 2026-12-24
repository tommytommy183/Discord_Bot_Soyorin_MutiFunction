using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StackExchange.Redis;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MusicBot2.Service
{
    public class LyricsGameService
    {
        private readonly HttpClient _http;
        private readonly IDatabase _redisDb;
        private readonly bool _useRedis;

        private readonly string _youtubeApiKey;

        private readonly Dictionary<ulong, LyricsGameState> _activeGames = new();
        // 接歌詞：只在記憶體保留 CTS；狀態存 Redis (TTL 15 min) + 記憶體 fallback
        private readonly Dictionary<ulong, CancellationTokenSource> _completeCts = new();
        private static readonly Dictionary<ulong, LyricsCompleteState> _completeMemory = new();

        // 指定歌手模式：記錄每個頻道的歌手資訊 & 已猜過的歌曲
        private readonly Dictionary<ulong, (string display, string search)> _lastCustomArtist = new();
        private readonly Dictionary<ulong, string> _lastCustomCountry = new();
        private readonly Dictionary<string, HashSet<string>> _playedSongsMemory = new();

        // Redis key 格式：lyricsgame:artists:{lang}
        // 值：JSON array of ArtistEntry → [{"display":"周杰倫","lfm":"Jay Chou"}, ...]
        private const string RedisArtistKeyPrefix = "lyricsgame:artists:";
        private const string RedisSeedKey = "lyricsgame:artists:seeded:v1";

        // 預設歌手清單，僅用於首次 seed。之後改從 Redis 讀取。
        private static readonly Dictionary<string, ArtistEntry[]> DefaultArtistPools = new()
        {
            ["english"] = new[]
            {
                new ArtistEntry("The Beatles",      "The Beatles"),
                new ArtistEntry("Michael Jackson",  "Michael Jackson"),
                new ArtistEntry("Taylor Swift",     "Taylor Swift"),
                new ArtistEntry("Ed Sheeran",       "Ed Sheeran"),
                new ArtistEntry("Adele",            "Adele"),
                new ArtistEntry("Coldplay",         "Coldplay"),
                new ArtistEntry("Queen",            "Queen"),
                new ArtistEntry("Beyoncé",          "Beyoncé"),
                new ArtistEntry("Eminem",           "Eminem"),
                new ArtistEntry("Bruno Mars",       "Bruno Mars"),
                new ArtistEntry("Lady Gaga",        "Lady Gaga"),
                new ArtistEntry("Maroon 5",         "Maroon 5"),
                new ArtistEntry("Justin Bieber",    "Justin Bieber"),
                new ArtistEntry("Imagine Dragons",  "Imagine Dragons"),
                new ArtistEntry("Billie Eilish",    "Billie Eilish"),
                new ArtistEntry("The Weeknd",       "The Weeknd"),
                new ArtistEntry("Rihanna",          "Rihanna"),
                new ArtistEntry("Whitney Houston",  "Whitney Houston"),
                new ArtistEntry("Eagles",           "Eagles"),
                new ArtistEntry("ABBA",             "ABBA"),
                new ArtistEntry("Fleetwood Mac",    "Fleetwood Mac"),
                new ArtistEntry("Bon Jovi",         "Bon Jovi"),
                new ArtistEntry("Guns N' Roses",    "Guns N' Roses"),
                new ArtistEntry("Nirvana",          "Nirvana"),
                new ArtistEntry("U2",               "U2"),
                new ArtistEntry("Oasis",            "Oasis"),
                new ArtistEntry("Backstreet Boys",  "Backstreet Boys"),
                new ArtistEntry("Madonna",          "Madonna"),
                new ArtistEntry("Post Malone",      "Post Malone"),
                new ArtistEntry("Katy Perry",       "Katy Perry"),
                new ArtistEntry("OneRepublic",      "OneRepublic"),
                new ArtistEntry("Drake",            "Drake"),
                new ArtistEntry("Olivia Rodrigo",   "Olivia Rodrigo"),
                new ArtistEntry("Harry Styles",     "Harry Styles"),
                new ArtistEntry("Sam Smith",        "Sam Smith"),
            },
            ["jpop"] = new[]
            {
                new ArtistEntry("米津玄師",           "Kenshi Yonezu"),
                new ArtistEntry("YOASOBI",           "YOASOBI"),
                new ArtistEntry("King Gnu",          "King Gnu"),
                new ArtistEntry("Official髭男dism",  "Official HIGE DANdism"),
                new ArtistEntry("Ado",               "Ado"),
                new ArtistEntry("Mrs. GREEN APPLE",  "Mrs. GREEN APPLE"),
                new ArtistEntry("LiSA",              "LiSA"),
                new ArtistEntry("ONE OK ROCK",       "ONE OK ROCK"),
                new ArtistEntry("Mr.Children",       "Mr.Children"),
                new ArtistEntry("宇多田ヒカル",        "Hikaru Utada"),
                new ArtistEntry("Perfume",           "Perfume"),
                new ArtistEntry("RADWIMPS",          "RADWIMPS"),
                new ArtistEntry("あいみょん",          "Aimyon"),
                new ArtistEntry("藤井風",             "Fujii Kaze"),
                new ArtistEntry("星野源",             "Gen Hoshino"),
                new ArtistEntry("Creepy Nuts",       "Creepy Nuts"),
                new ArtistEntry("B'z",               "B'z"),
                new ArtistEntry("安室奈美恵",         "Namie Amuro"),
                new ArtistEntry("ZARD",              "ZARD"),
                new ArtistEntry("スピッツ",            "Spitz"),
                new ArtistEntry("BUMP OF CHICKEN",   "BUMP OF CHICKEN"),
                new ArtistEntry("嵐",                "Arashi"),
                new ArtistEntry("Dreams Come True",  "Dreams Come True"),
                new ArtistEntry("サザンオールスターズ",  "Southern All Stars"),
                new ArtistEntry("back number",       "back number"),
                new ArtistEntry("緑黄色社会",          "Ryokuoushoku Shakai"),
                new ArtistEntry("ずっと真夜中でいいのに。", "Zutomayo"),
            },
            ["mandarin"] = new[]
            {
                new ArtistEntry("周杰倫",    "Jay Chou"),
                new ArtistEntry("五月天",    "Mayday"),
                new ArtistEntry("鄧紫棋",    "G.E.M."),
                new ArtistEntry("林俊傑",    "JJ Lin"),
                new ArtistEntry("孫燕姿",    "Stefanie Sun"),
                new ArtistEntry("蔡依林",    "Jolin Tsai"),
                new ArtistEntry("王菲",     "Faye Wong"),
                new ArtistEntry("張學友",    "Jacky Cheung"),
                new ArtistEntry("劉德華",    "Andy Lau"),
                new ArtistEntry("周興哲",    "Eric Chou"),
                new ArtistEntry("盧廣仲",    "Crowd Lu"),
                new ArtistEntry("梁靜茹",    "Fish Leong"),
                new ArtistEntry("陳奕迅",    "Eason Chan"),
                new ArtistEntry("鄧麗君",    "Teresa Teng"),
                new ArtistEntry("那英",     "Na Ying"),
                new ArtistEntry("告五人",    "Accusefive"),
                new ArtistEntry("草東沒有派對", "No Party for Cao Dong"),
                new ArtistEntry("羅大佑",    "Lo Ta-yu"),
                new ArtistEntry("伍佰",     "Wu Bai"),
                new ArtistEntry("光良",     "Michael Wong"),
            },
        };

        public LyricsGameService(IConfiguration config, ConnectionMultiplexer redisConn = null)
        {
            _http = new HttpClient();
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DiscordBot-Soyo/1.0");
            _youtubeApiKey = config["YouTube:ApiKey"] ?? "";

            if (redisConn != null)
            {
                try { _redisDb = redisConn.GetDatabase(); _useRedis = true; }
                catch { _useRedis = false; }
            }
        }

        // ── 啟動 seed（只跑一次） ─────────────────────────────────────
        public async Task SeedArtistPoolsAsync()
        {
            Console.WriteLine($"[LyricsGame] SeedArtistPoolsAsync 開始, _useRedis={_useRedis}");
            if (!_useRedis)
            {
                Console.WriteLine("[LyricsGame] Redis 未連接，跳過 seed");
                return;
            }

            bool exists = await _redisDb.KeyExistsAsync(RedisSeedKey);
            Console.WriteLine($"[LyricsGame] Seed key '{RedisSeedKey}' 存在: {exists}");
            if (exists) return;

            foreach (var (lang, artists) in DefaultArtistPools)
            {
                await _redisDb.StringSetAsync(
                    RedisArtistKeyPrefix + lang,
                    JsonConvert.SerializeObject(artists));
                Console.WriteLine($"[LyricsGame] 已寫入 {lang}: {artists.Length} 位歌手");
            }

            await _redisDb.StringSetAsync(RedisSeedKey, "1");
            Console.WriteLine("[LyricsGame] 歌手清單 seed 完成");
        }

        // 強制重新 seed（用於 seed key 已存在但資料不完整的情況）
        public async Task ForceSeedArtistPoolsAsync()
        {
            if (!_useRedis) { Console.WriteLine("[LyricsGame] Redis 未連接"); return; }
            await _redisDb.KeyDeleteAsync(RedisSeedKey);
            await SeedArtistPoolsAsync();
        }

        // 取得某語言的歌手清單（Redis → 內建 fallback）
        public async Task<List<ArtistEntry>> GetArtistListAsync(string lang)
        {
            if (_useRedis)
            {
                try
                {
                    var val = await _redisDb.StringGetAsync(RedisArtistKeyPrefix + lang);
                    if (val.HasValue)
                        return JsonConvert.DeserializeObject<List<ArtistEntry>>(val);
                }
                catch { }
            }
            return DefaultArtistPools.TryGetValue(lang, out var p)
                ? p.ToList()
                : DefaultArtistPools.Values.SelectMany(a => a).ToList();
        }

        // 新增歌手到 Redis（供外部呼叫）
        public async Task<bool> AddArtistAsync(string lang, string display, string lfm)
        {
            if (!_useRedis) return false;
            var list = await GetArtistListAsync(lang);
            if (list.Any(a => a.Lfm.Equals(lfm, StringComparison.OrdinalIgnoreCase))) return false; // 已存在
            list.Add(new ArtistEntry(display, lfm));
            await _redisDb.StringSetAsync(RedisArtistKeyPrefix + lang, JsonConvert.SerializeObject(list));
            return true;
        }

        public bool HasActiveGame(ulong channelId) => _activeGames.ContainsKey(channelId);
        public ulong GetGameMessageId(ulong channelId) =>
            _activeGames.TryGetValue(channelId, out var s) ? s.GameMessageId : 0;

        // ── 指定歌手模式 ─────────────────────────────────────────────
        public async Task<(Embed embed, ComponentBuilder comp, string error)> PrepareCustomGameAsync(
            ulong channelId, string displayName, string searchName = "", string country = "")
        {
            var (cleanDisplay, _) = ParseArtistValue(displayName); // 去掉 "|artistId" 部分用於顯示
            if (string.IsNullOrWhiteSpace(searchName))
                searchName = _artistAlias.TryGetValue(cleanDisplay, out var aliased) ? aliased : displayName; // searchName 保留 id 以利過濾
            displayName = cleanDisplay; // embed 顯示用純名稱
            _lastCustomArtist[channelId] = (displayName, searchName);
            _lastCustomCountry[channelId] = country;
            return await PrepareCustomNextAsync(channelId);
        }

        public async Task<(Embed embed, ComponentBuilder comp, string error)> PrepareCustomNextAsync(ulong channelId)
        {
            if (!_lastCustomArtist.TryGetValue(channelId, out var artist))
                return (null, null, "找不到歌手資訊，請重新使用 /猜指定歌手 指令");

            var (displayName, searchName) = artist;
            var country = _lastCustomCountry.TryGetValue(channelId, out var c) ? c : "";
            Console.WriteLine($"[LyricsGame] PrepareCustomNextAsync display={displayName} search={searchName} country={country}");

            // 用搜尋名與顯示名各查一次，合併去重
            var songs1 = await GetArtistTopSongsAsync(searchName, preferCountry: country);
            var songs2 = !searchName.Equals(displayName, StringComparison.OrdinalIgnoreCase)
                ? await GetArtistTopSongsAsync(displayName, preferCountry: country)
                : new List<string>();
            var allSongs = songs1.Union(songs2, StringComparer.OrdinalIgnoreCase).ToList();

            Console.WriteLine($"[LyricsGame] custom total songs={allSongs.Count}");
            if (allSongs.Count == 0)
                return (null, null, $"找不到 {displayName} 的歌曲，請確認搜尋名稱是否正確");

            var played = await GetPlayedSongsAsync(channelId, searchName);
            var unplayed = allSongs.Where(t => !played.Contains(t)).ToList();
            Console.WriteLine($"[LyricsGame] custom played={played.Count} unplayed={unplayed.Count}");

            if (unplayed.Count == 0)
                return (null, null, $"**{displayName}** 的歌都猜完了！請按 🗑️ 清除紀錄 重新開始");

            var rng = new Random();
            foreach (var title in unplayed.OrderBy(_ => rng.Next()))
            {
                var (lyrics, canonTitle) = await FetchLyricsAsync(searchName, title);
                if (string.IsNullOrWhiteSpace(lyrics)) { Console.WriteLine($"[LyricsGame]   → {title}: no lyrics"); continue; }

                var lines = lyrics
                    .Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('['))
                    .ToList();
                if (lines.Count < 6) { Console.WriteLine($"[LyricsGame]   → {title}: too short"); continue; }

                var finalTitle = canonTitle ?? title;
                await AddPlayedSongAsync(channelId, searchName, title); // 以 iTunes title 記錄（避免重複查同首歌）
                Console.WriteLine($"[LyricsGame] custom success: {displayName} - {finalTitle} ({lines.Count} lines)");

                var state = new LyricsGameState
                {
                    ChannelId        = channelId,
                    GameMessageId    = 0,
                    ArtistDisplay    = displayName,
                    ArtistLfm        = searchName,
                    Title            = finalTitle,
                    LyricsLines      = lines,
                    CurrentHintLevel = 0,
                    StartTime        = DateTime.UtcNow,
                    IsActive         = true,
                    Lang             = "random",
                    Difficulty       = "normal",
                    Mode             = "custom",
                    TimerCts         = new CancellationTokenSource(),
                };
                _activeGames[channelId] = state;
                var (emb, comp) = BuildGameEmbed(state);
                return (emb, comp, null);
            }

            return (null, null, "這次找不到合適的歌詞，請再試一次");
        }

        public async Task ClearCustomHistoryAsync(ulong channelId)
        {
            if (!_lastCustomArtist.TryGetValue(channelId, out var artist)) return;
            var memKey = $"{channelId}:{artist.search}";
            _playedSongsMemory.Remove(memKey);
            if (_useRedis)
            {
                try { await _redisDb.KeyDeleteAsync($"lyricsgame:played:{channelId}:{artist.search}"); }
                catch { }
            }
            Console.WriteLine($"[LyricsGame] ClearCustomHistoryAsync channel={channelId} search={artist.search}");
        }

        public (string displayName, int playedCount) GetCustomStatus(ulong channelId)
        {
            if (!_lastCustomArtist.TryGetValue(channelId, out var artist)) return (null, 0);
            var memKey = $"{channelId}:{artist.search}";
            var count = _playedSongsMemory.TryGetValue(memKey, out var set) ? set.Count : 0;
            return (artist.display, count);
        }

        private async Task<HashSet<string>> GetPlayedSongsAsync(ulong channelId, string searchName)
        {
            if (_useRedis)
            {
                try
                {
                    var members = await _redisDb.SetMembersAsync($"lyricsgame:played:{channelId}:{searchName}");
                    return new HashSet<string>(members.Select(m => m.ToString()), StringComparer.OrdinalIgnoreCase);
                }
                catch { }
            }
            var memKey = $"{channelId}:{searchName}";
            return _playedSongsMemory.TryGetValue(memKey, out var set)
                ? new HashSet<string>(set, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private async Task AddPlayedSongAsync(ulong channelId, string searchName, string title)
        {
            var memKey = $"{channelId}:{searchName}";
            if (!_playedSongsMemory.ContainsKey(memKey))
                _playedSongsMemory[memKey] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _playedSongsMemory[memKey].Add(title);
            if (_useRedis)
            {
                try { await _redisDb.SetAddAsync($"lyricsgame:played:{channelId}:{searchName}", title); }
                catch { }
            }
        }

        // ── 開始遊戲 ─────────────────────────────────────────────────
        public async Task<(Embed embed, ComponentBuilder comp, string error)> PrepareGameAsync(
            ulong channelId, string lang, string difficulty = "normal", string mode = "artist")
        {
            var effectiveLang = lang == "random"
                ? DefaultArtistPools.Keys.ElementAt(new Random().Next(DefaultArtistPools.Count))
                : lang;

            var rng = new Random();

            Console.WriteLine($"[LyricsGame] PrepareGameAsync start | mode={mode} lang={lang} effectiveLang={effectiveLang} difficulty={difficulty}");

            if (mode == "chart")
            {
                var chartSongs = await GetChartTopSongsAsync(difficulty, effectiveLang);
                Console.WriteLine($"[LyricsGame] chart tag songs fetched: {chartSongs.Count}");
                var chartCandidates = chartSongs.OrderBy(_ => rng.Next()).Take(20).ToList();
                foreach (var (chartArtist, chartTitle) in chartCandidates)
                {
                    Console.WriteLine($"[LyricsGame] chart try: {chartArtist} - {chartTitle}");
                    var (lyrics, canonTitle) = await FetchLyricsAsync(chartArtist, chartTitle, effectiveLang);
                    if (string.IsNullOrWhiteSpace(lyrics)) { Console.WriteLine($"[LyricsGame]   → no lyrics"); continue; }

                    var lines = lyrics
                        .Split('\n')
                        .Select(l => l.Trim())
                        .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('['))
                        .ToList();
                    if (lines.Count < 6) { Console.WriteLine($"[LyricsGame]   → lyrics too short ({lines.Count} lines)"); continue; }
                    if (!IsLyricsLangMatch(lyrics, effectiveLang)) { Console.WriteLine($"[LyricsGame]   → lyrics language mismatch, skip"); continue; }

                    var finalTitle = canonTitle ?? chartTitle;
                    Console.WriteLine($"[LyricsGame] chart success: {chartArtist} - {finalTitle} ({lines.Count} lines)");
                    var state = new LyricsGameState
                    {
                        ChannelId        = channelId,
                        GameMessageId    = 0,
                        ArtistDisplay    = chartArtist,
                        ArtistLfm        = chartArtist,
                        Title            = finalTitle,
                        LyricsLines      = lines,
                        CurrentHintLevel = 0,
                        StartTime        = DateTime.UtcNow,
                        IsActive         = true,
                        Lang             = lang,
                        Difficulty       = difficulty,
                        Mode             = mode,
                        TimerCts         = new CancellationTokenSource(),
                    };
                    _activeGames[channelId] = state;
                    var (emb, comp) = BuildGameEmbed(state);
                    return (emb, comp, null);
                }
                Console.WriteLine($"[LyricsGame] chart mode failed after trying {chartCandidates.Count} songs");
                return (null, null, "這次找不到合適的歌詞，請再試一次");
            }

            // ── 依歌手模式（預設）──
            var pool = await GetArtistListAsync(effectiveLang);
            Console.WriteLine($"[LyricsGame] artist pool size: {pool.Count} (lang={effectiveLang})");
            var shuffled = pool.OrderBy(_ => rng.Next()).Take(5).ToList();

            foreach (var artist in shuffled)
            {
                var songs = await GetArtistTopSongsAsync(artist.Lfm, difficulty);
                Console.WriteLine($"[LyricsGame] artist={artist.Lfm} songs={songs.Count}");
                if (songs.Count == 0) continue;

                foreach (var title in songs.OrderBy(_ => rng.Next()))
                {
                    var (lyrics, canonTitle) = await FetchLyricsAsync(artist.Lfm, title, effectiveLang);
                    if (string.IsNullOrWhiteSpace(lyrics)) { Console.WriteLine($"[LyricsGame]   → {title}: no lyrics"); continue; }

                    var lines = lyrics
                        .Split('\n')
                        .Select(l => l.Trim())
                        .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('['))
                        .ToList();
                    if (lines.Count < 6) { Console.WriteLine($"[LyricsGame]   → {title}: too short ({lines.Count} lines)"); continue; }
                    if (!IsLyricsLangMatch(lyrics, effectiveLang)) { Console.WriteLine($"[LyricsGame]   → {title}: lyrics language mismatch, skip"); continue; }

                    var finalTitle = canonTitle ?? title;
                    Console.WriteLine($"[LyricsGame] artist success: {artist.Lfm} - {finalTitle} ({lines.Count} lines)");
                    var state = new LyricsGameState
                    {
                        ChannelId        = channelId,
                        GameMessageId    = 0,
                        ArtistDisplay    = artist.Display,
                        ArtistLfm        = artist.Lfm,
                        Title            = finalTitle,
                        LyricsLines      = lines,
                        CurrentHintLevel = 0,
                        StartTime        = DateTime.UtcNow,
                        IsActive         = true,
                        Lang             = lang,
                        Difficulty       = difficulty,
                        Mode             = mode,
                        TimerCts         = new CancellationTokenSource(),
                    };
                    _activeGames[channelId] = state;
                    var (emb, comp) = BuildGameEmbed(state);
                    return (emb, comp, null);
                }
            }
            Console.WriteLine($"[LyricsGame] artist mode failed after trying {shuffled.Count} artists");
            return (null, null, "這次找不到合適的歌詞，請再試一次");
        }

        public void StartTimer(ulong channelId, ulong messageId, ISocketMessageChannel channel)
        {
            if (!_activeGames.TryGetValue(channelId, out var state)) return;
            state.GameMessageId = messageId;
            _ = Task.Run(() => RunTimerAsync(state, channel));
        }

        public (bool correct, Embed embed, ComponentBuilder comp) CheckAnswer(ulong channelId, string answer)
        {
            if (!_activeGames.TryGetValue(channelId, out var state) || !state.IsActive)
                return (false, null, null);
            if (!IsCorrectAnswer(answer, state.Title))
                return (false, null, null);

            state.IsActive = false;
            state.TimerCts.Cancel();
            _activeGames.Remove(channelId);
            var nextComp = state.Mode == "custom"
                ? BuildCustomNextComp(channelId)
                : BuildNextComp(channelId, state.Lang, state.Difficulty, state.Mode);
            return (true, BuildRevealEmbed(state, "🎉 答對了！"), nextComp);
        }

        public (Embed embed, ComponentBuilder comp) AdvanceHint(ulong channelId)
        {
            if (!_activeGames.TryGetValue(channelId, out var state) || !state.IsActive) return (null, null);
            if (state.CurrentHintLevel < 3) state.CurrentHintLevel++;
            return BuildGameEmbed(state);
        }

        public (Embed embed, ComponentBuilder comp) GiveUp(ulong channelId)
        {
            if (!_activeGames.TryGetValue(channelId, out var state)) return (null, null);
            state.IsActive = false;
            state.TimerCts.Cancel();
            _activeGames.Remove(channelId);
            var nextComp = state.Mode == "custom"
                ? BuildCustomNextComp(channelId)
                : BuildNextComp(channelId, state.Lang, state.Difficulty, state.Mode);
            return (BuildRevealEmbed(state, "🏳️ 放棄"), nextComp);
        }

        public void EndGame(ulong channelId)
        {
            if (!_activeGames.TryGetValue(channelId, out var state)) return;
            state.IsActive = false;
            state.TimerCts.Cancel();
            _activeGames.Remove(channelId);
        }

        // ── 接歌詞遊戲（給兩句猜下一句）────────────────────────────────
        private const string RedisCompleteKeyPrefix = "lyricsgame:complete:";
        private const string RedisCompleteCfgPrefix = "lyricsgame:complete:cfg:"; // 存 mode/params，遊戲結束後仍保留
        private static readonly TimeSpan CompleteGameTtl = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan CompleteCfgTtl  = TimeSpan.FromHours(2);
        private static readonly Dictionary<ulong, LyricsCompleteState> _completeCfgMemory = new();

        private async Task<LyricsCompleteState> GetCompleteStateAsync(ulong channelId)
        {
            var key = RedisCompleteKeyPrefix + channelId;
            if (_useRedis)
            {
                try
                {
                    var val = await _redisDb.StringGetAsync(key);
                    if (!val.IsNullOrEmpty) return JsonConvert.DeserializeObject<LyricsCompleteState>(val);
                }
                catch { }
            }
            _completeMemory.TryGetValue(channelId, out var s);
            return s;
        }

        private async Task SaveCompleteStateAsync(LyricsCompleteState state)
        {
            var key = RedisCompleteKeyPrefix + state.ChannelId;
            if (_useRedis)
            {
                try { await _redisDb.StringSetAsync(key, JsonConvert.SerializeObject(state), CompleteGameTtl); return; }
                catch { }
            }
            _completeMemory[state.ChannelId] = state;
        }

        private async Task DeleteCompleteStateAsync(ulong channelId)
        {
            if (_useRedis)
            {
                try { await _redisDb.KeyDeleteAsync(RedisCompleteKeyPrefix + channelId); }
                catch { }
            }
            _completeMemory.Remove(channelId);
        }

        // 儲存 session 參數（mode/lang/difficulty/artist），TTL 2 小時，遊戲結束後保留供「繼續下一題」使用
        private async Task SaveCompleteCfgAsync(LyricsCompleteState state)
        {
            var key = RedisCompleteCfgPrefix + state.ChannelId;
            if (_useRedis)
            {
                try { await _redisDb.StringSetAsync(key, JsonConvert.SerializeObject(state), CompleteCfgTtl); return; }
                catch { }
            }
            _completeCfgMemory[state.ChannelId] = state;
        }

        public async Task<LyricsCompleteState> GetCompleteCfgAsync(ulong channelId)
        {
            var key = RedisCompleteCfgPrefix + channelId;
            if (_useRedis)
            {
                try
                {
                    var val = await _redisDb.StringGetAsync(key);
                    if (!val.IsNullOrEmpty) return JsonConvert.DeserializeObject<LyricsCompleteState>(val);
                }
                catch { }
            }
            _completeCfgMemory.TryGetValue(channelId, out var s);
            return s;
        }

        public async Task<bool> HasActiveCompleteGameAsync(ulong channelId) =>
            await GetCompleteStateAsync(channelId) != null;

        public async Task<ulong> GetCompleteGameMessageIdAsync(ulong channelId)
        {
            var s = await GetCompleteStateAsync(channelId);
            return s?.GameMessageId ?? 0;
        }

        public async Task<(Embed embed, ComponentBuilder comp, string error)> PrepareCompleteGameAsync(
            ulong channelId, string lang, string difficulty = "normal")
        {
            var effectiveLang = lang == "random"
                ? DefaultArtistPools.Keys.ElementAt(new Random().Next(DefaultArtistPools.Count))
                : lang;
            var rng = new Random();
            Console.WriteLine($"[LyricsComplete] PrepareCompleteGameAsync lang={lang} effectiveLang={effectiveLang} difficulty={difficulty}");

            // 取消舊遊戲
            if (_completeCts.TryGetValue(channelId, out var oldCts)) { oldCts.Cancel(); _completeCts.Remove(channelId); }
            await DeleteCompleteStateAsync(channelId);

            // 讀取本次已出過的歌曲清單
            var cfg = await GetCompleteCfgAsync(channelId);
            var played = cfg?.PlayedTitles ?? new List<string>();

            var pool = await GetArtistListAsync(effectiveLang);
            var shuffled = pool.OrderBy(_ => rng.Next()).Take(8).ToList();

            foreach (var artist in shuffled)
            {
                var songs = await GetArtistTopSongsAsync(artist.Lfm, difficulty);
                if (songs.Count == 0) continue;

                foreach (var title in songs.OrderBy(_ => rng.Next()))
                {
                    // 跳過已出過的歌
                    if (played.Any(p => string.Equals(CleanTitle(p), CleanTitle(title), StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var (lyrics, canonTitle) = await FetchLyricsAsync(artist.Lfm, title, effectiveLang);
                    if (string.IsNullOrWhiteSpace(lyrics)) continue;

                    var finalTitle = canonTitle ?? title;
                    // 二次確認 canonical title 也沒出過
                    if (played.Any(p => string.Equals(CleanTitle(p), CleanTitle(finalTitle), StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var lines = lyrics
                        .Split('\n')
                        .Select(l => l.Trim())
                        .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('['))
                        .ToList();
                    if (lines.Count < 10) continue;
                    if (!IsLyricsLangMatch(lyrics, effectiveLang)) continue;

                    // ansPos = 答案句位置，需要前4句後4句
                    var valid = new List<int>();
                    for (int ansPos = 4; ansPos < lines.Count - 4; ansPos++)
                    {
                        var normAns = Regex.Replace(lines[ansPos].ToLowerInvariant(), @"[\s\p{P}　，。！？、♪]+", "");
                        if (normAns.Length >= 3
                            && lines.GetRange(ansPos - 4, 4).All(l => l.Length >= 2)
                            && lines.GetRange(ansPos + 1, 4).All(l => l.Length >= 2))
                            valid.Add(ansPos);
                    }
                    if (valid.Count == 0) continue;

                    var pos = valid[rng.Next(valid.Count)];
                    Console.WriteLine($"[LyricsComplete] success: {artist.Lfm} - {finalTitle} ansPos={pos}");

                    played.Add(finalTitle);
                    var cstate = new LyricsCompleteState
                    {
                        ChannelId     = channelId,
                        GameMessageId = 0,
                        ArtistDisplay = artist.Display,
                        ArtistLfm     = artist.Lfm,
                        Title         = finalTitle,
                        LinesAbove    = lines.GetRange(pos - 4, 4),
                        AnswerLine    = lines[pos],
                        LinesBelow    = lines.GetRange(pos + 1, 4),
                        HintLevel     = 0,
                        StartTime     = DateTime.UtcNow,
                        Mode          = "pool",
                        Lang          = lang,
                        Difficulty    = difficulty,
                        PlayedTitles  = played,
                    };
                    _completeCts[channelId] = new CancellationTokenSource();
                    await SaveCompleteStateAsync(cstate);
                    await SaveCompleteCfgAsync(cstate);
                    var (emb, comp) = BuildCompleteGameEmbed(cstate);
                    return (emb, comp, null);
                }
            }
            return (null, null, "這次找不到合適的歌詞，請再試一次");
        }

        public async Task<(Embed embed, ComponentBuilder comp, string error)> PrepareCompleteCustomGameAsync(
            ulong channelId, string displayName, string searchName = "", string country = "")
        {
            var (cleanDisplay, _) = ParseArtistValue(displayName);
            // 若 searchName 為空，先查 alias map，否則直接用 displayName（含 id）以利過濾
            if (string.IsNullOrWhiteSpace(searchName))
                searchName = _artistAlias.TryGetValue(cleanDisplay, out var aliased) ? aliased : displayName;
            displayName = cleanDisplay; // embed 顯示用純名稱

            Console.WriteLine($"[LyricsComplete] PrepareCompleteCustomGameAsync display={displayName} search={searchName}");

            if (_completeCts.TryGetValue(channelId, out var oldCts)) { oldCts.Cancel(); _completeCts.Remove(channelId); }
            await DeleteCompleteStateAsync(channelId);

            // 讀取本次已出過的歌曲清單
            var cfg = await GetCompleteCfgAsync(channelId);
            var played = cfg?.PlayedTitles ?? new List<string>();

            var rng = new Random();
            var songs = await GetArtistTopSongsAsync(searchName, "normal", country);
            // 若搜尋名找不到足夠歌曲，嘗試 displayName 補充
            if (songs.Count < 5)
            {
                var extra = await GetArtistTopSongsAsync(displayName, "normal", country);
                foreach (var s in extra)
                    if (!songs.Contains(s)) songs.Add(s);
            }
            if (songs.Count == 0)
                return (null, null, $"找不到 {displayName} 的歌曲，請確認名稱是否正確");

            int lyricsNotFound = 0;
            foreach (var title in songs.OrderBy(_ => rng.Next()))
            {
                // 跳過已出過的歌
                if (played.Any(p => string.Equals(CleanTitle(p), CleanTitle(title), StringComparison.OrdinalIgnoreCase)))
                    continue;

                // lrclib: 依序嘗試 searchName（可能英文）→ displayName（中文）
                var (lyrics, canonTitle) = await FetchLyricsAsync(searchName, title, "");
                if (string.IsNullOrWhiteSpace(lyrics) && searchName != displayName)
                    (lyrics, canonTitle) = await FetchLyricsAsync(displayName, title, "");
                if (string.IsNullOrWhiteSpace(lyrics)) { lyricsNotFound++; continue; }

                var finalTitle = canonTitle ?? title;
                // 二次確認 canonical title 也沒出過
                if (played.Any(p => string.Equals(CleanTitle(p), CleanTitle(finalTitle), StringComparison.OrdinalIgnoreCase)))
                    continue;

                var lines = lyrics
                    .Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('['))
                    .ToList();
                if (lines.Count < 10) continue;

                var valid = new List<int>();
                for (int ansPos = 4; ansPos < lines.Count - 4; ansPos++)
                {
                    var normAns = Regex.Replace(lines[ansPos].ToLowerInvariant(), @"[\s\p{P}　，。！？、♪]+", "");
                    if (normAns.Length >= 3
                        && lines.GetRange(ansPos - 4, 4).All(l => l.Length >= 2)
                        && lines.GetRange(ansPos + 1, 4).All(l => l.Length >= 2))
                        valid.Add(ansPos);
                }
                if (valid.Count == 0) continue;

                var pos = valid[rng.Next(valid.Count)];
                Console.WriteLine($"[LyricsComplete] custom success: {displayName} - {finalTitle} ansPos={pos}");

                played.Add(finalTitle);
                var cstate = new LyricsCompleteState
                {
                    ChannelId     = channelId,
                    GameMessageId = 0,
                    ArtistDisplay = displayName,
                    ArtistLfm     = searchName,
                    Title         = finalTitle,
                    LinesAbove    = lines.GetRange(pos - 4, 4),
                    AnswerLine    = lines[pos],
                    LinesBelow    = lines.GetRange(pos + 1, 4),
                    HintLevel     = 0,
                    StartTime     = DateTime.UtcNow,
                    Mode          = "custom",
                    CustomDisplay = displayName,
                    CustomSearch  = searchName,
                    CustomCountry = country,
                    PlayedTitles  = played,
                };
                _completeCts[channelId] = new CancellationTokenSource();
                await SaveCompleteStateAsync(cstate);
                await SaveCompleteCfgAsync(cstate);
                var (emb, comp) = BuildCompleteGameEmbed(cstate);
                return (emb, comp, null);
            }
            var msg = lyricsNotFound > 0
                ? $"找到 {songs.Count} 首 {displayName} 的歌，但歌詞資料庫（lrclib）都查不到歌詞，可能是較冷門的歌手"
                : $"找到 {songs.Count} 首 {displayName} 的歌，但都已經出過題了，請按「結束遊戲」重置";
            return (null, null, msg);
        }

        // 繼續下一題：從 cfg（遊戲結束後仍存在）讀取 mode 和參數
        public async Task<(Embed embed, ComponentBuilder comp, string error)> PrepareCompleteNextAsync(ulong channelId)
        {
            var cfg = await GetCompleteCfgAsync(channelId);
            if (cfg == null) return (null, null, "找不到上一局的設定，請用指令重新開始");
            if (cfg.Mode == "playlist")
                return await PrepareCompletePlaylistNextAsync(channelId, cfg);
            if (cfg.Mode == "custom")
                return await PrepareCompleteCustomGameAsync(channelId, cfg.CustomDisplay, cfg.CustomSearch, cfg.CustomCountry ?? "");
            return await PrepareCompleteGameAsync(channelId, cfg.Lang ?? "random", cfg.Difficulty ?? "normal");
        }

        // ── YouTube 播放清單模式 ──────────────────────────────────────

        // 從播放清單開新局（猜歌名模式）
        public async Task<(Embed embed, ComponentBuilder comp, string error)> PreparePlaylistGameAsync(
            ulong channelId, string playlistUrl)
        {
            if (string.IsNullOrEmpty(_youtubeApiKey))
                return (null, null, "尚未設定 YouTube API Key，請聯絡管理員");

            var candidates = await GetYouTubePlaylistSongsAsync(playlistUrl);
            if (candidates.Count == 0)
                return (null, null, "找不到播放清單，請確認網址是否正確（需為公開播放清單）");

            Console.WriteLine($"[LyricsGame] playlist 猜歌名 candidates={candidates.Count}");
            var rng = new Random();
            foreach (var (artist, title) in candidates.OrderBy(_ => rng.Next()))
            {
                var (lyrics, canonTitle) = await FetchLyricsAsync(artist, title, "");
                if (string.IsNullOrWhiteSpace(lyrics)) continue;
                var lines = lyrics.Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('['))
                    .ToList();
                if (lines.Count < 6) continue;

                var state = new LyricsGameState
                {
                    ChannelId = channelId, GameMessageId = 0,
                    ArtistDisplay = string.IsNullOrWhiteSpace(artist) ? "Unknown" : artist,
                    ArtistLfm = artist,
                    Title = canonTitle ?? title,
                    LyricsLines = lines,
                    CurrentHintLevel = 0, StartTime = DateTime.UtcNow,
                    IsActive = true, Lang = "random", Difficulty = "normal",
                    Mode = "playlist", TimerCts = new CancellationTokenSource(),
                };
                _activeGames[channelId] = state;
                var (emb, comp) = BuildGameEmbed(state);
                return (emb, comp, null);
            }
            return (null, null, "播放清單中找不到有歌詞的歌曲，請確認清單內容");
        }

        // 從播放清單開新局（接歌詞模式）
        public async Task<(Embed embed, ComponentBuilder comp, string error)> PrepareCompletePlaylistGameAsync(
            ulong channelId, string playlistUrl)
        {
            if (string.IsNullOrEmpty(_youtubeApiKey))
                return (null, null, "尚未設定 YouTube API Key，請聯絡管理員");

            var candidates = await GetYouTubePlaylistSongsAsync(playlistUrl);
            if (candidates.Count == 0)
                return (null, null, "找不到播放清單，請確認網址是否正確（需為公開播放清單）");

            Console.WriteLine($"[LyricsComplete] playlist 接歌詞 candidates={candidates.Count}");

            if (_completeCts.TryGetValue(channelId, out var oldCts)) { oldCts.Cancel(); _completeCts.Remove(channelId); }
            await DeleteCompleteStateAsync(channelId);

            var cfg = await GetCompleteCfgAsync(channelId);
            var played = new List<string>(); // 新播放清單遊戲 → 重置 played list
            var playlistSongs = candidates.Select(c => new PlaylistSong { Artist = c.artist, Title = c.title }).ToList();

            return await TryNextPlaylistSongAsync(channelId, playlistSongs, played, playlistUrl);
        }

        // 繼續播放清單遊戲的下一題
        private async Task<(Embed embed, ComponentBuilder comp, string error)> PrepareCompletePlaylistNextAsync(
            ulong channelId, LyricsCompleteState cfg)
        {
            var playlistSongs = cfg.PlaylistSongs ?? new List<PlaylistSong>();
            var played = cfg.PlayedTitles ?? new List<string>();
            return await TryNextPlaylistSongAsync(channelId, playlistSongs, played, cfg.PlaylistUrl ?? "");
        }

        private async Task<(Embed embed, ComponentBuilder comp, string error)> TryNextPlaylistSongAsync(
            ulong channelId, List<PlaylistSong> songs, List<string> played, string playlistUrl)
        {
            var rng = new Random();
            foreach (var song in songs.OrderBy(_ => rng.Next()))
            {
                if (played.Any(p => string.Equals(CleanTitle(p), CleanTitle(song.Title), StringComparison.OrdinalIgnoreCase)))
                    continue;

                var (lyrics, canonTitle) = await FetchLyricsAsync(song.Artist, song.Title, "");
                if (string.IsNullOrWhiteSpace(lyrics)) continue;

                var finalTitle = canonTitle ?? song.Title;
                if (played.Any(p => string.Equals(CleanTitle(p), CleanTitle(finalTitle), StringComparison.OrdinalIgnoreCase)))
                    continue;

                var lines = lyrics.Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('['))
                    .ToList();
                if (lines.Count < 10) continue;

                var valid = new List<int>();
                for (int ansPos = 4; ansPos < lines.Count - 4; ansPos++)
                {
                    var normAns = Regex.Replace(lines[ansPos].ToLowerInvariant(), @"[\s\p{P}　，。！？、♪]+", "");
                    if (normAns.Length >= 3
                        && lines.GetRange(ansPos - 4, 4).All(l => l.Length >= 2)
                        && lines.GetRange(ansPos + 1, 4).All(l => l.Length >= 2))
                        valid.Add(ansPos);
                }
                if (valid.Count == 0) continue;

                var pos = valid[rng.Next(valid.Count)];
                Console.WriteLine($"[LyricsComplete] playlist success: {song.Artist} - {finalTitle} ansPos={pos}");

                played.Add(finalTitle);
                var cstate = new LyricsCompleteState
                {
                    ChannelId = channelId, GameMessageId = 0,
                    ArtistDisplay = string.IsNullOrWhiteSpace(song.Artist) ? "Unknown" : song.Artist,
                    ArtistLfm = song.Artist,
                    Title = finalTitle,
                    LinesAbove = lines.GetRange(pos - 4, 4),
                    AnswerLine = lines[pos],
                    LinesBelow = lines.GetRange(pos + 1, 4),
                    HintLevel = 0, StartTime = DateTime.UtcNow,
                    Mode = "playlist",
                    PlaylistSongs = songs,
                    PlaylistUrl = playlistUrl,
                    PlayedTitles = played,
                };
                _completeCts[channelId] = new CancellationTokenSource();
                await SaveCompleteStateAsync(cstate);
                await SaveCompleteCfgAsync(cstate);
                var (emb, comp) = BuildCompleteGameEmbed(cstate);
                return (emb, comp, null);
            }
            return (null, null, $"播放清單中的歌都出過了！共完成 {played.Count} 首，請重新使用指令開始");
        }

        // ── YouTube Helper ────────────────────────────────────────────

        private async Task<List<(string artist, string title)>> GetYouTubePlaylistSongsAsync(string playlistUrl)
        {
            var playlistId = ExtractPlaylistId(playlistUrl);
            if (string.IsNullOrEmpty(playlistId)) return new List<(string, string)>();

            var all = new List<(string artist, string title)>();
            string pageToken = null;
            do
            {
                var url = $"https://www.googleapis.com/youtube/v3/playlistItems?part=snippet&maxResults=50&playlistId={Uri.EscapeDataString(playlistId)}&key={Uri.EscapeDataString(_youtubeApiKey)}";
                if (pageToken != null) url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

                string respStr;
                try { respStr = await _http.GetStringAsync(url); }
                catch (Exception ex) { Console.WriteLine($"[YouTube] API error: {ex.Message}"); break; }

                var json = JObject.Parse(respStr);
                if (json["error"] != null) { Console.WriteLine($"[YouTube] API returned error: {json["error"]["message"]}"); break; }

                foreach (var item in json["items"] ?? new JArray())
                {
                    var videoTitle = item["snippet"]?["title"]?.ToString();
                    if (string.IsNullOrWhiteSpace(videoTitle) || videoTitle == "Deleted video" || videoTitle == "Private video")
                        continue;
                    all.AddRange(ParseVideoTitle(videoTitle));
                }
                pageToken = json["nextPageToken"]?.ToString();
            } while (pageToken != null && all.Count < 300);

            Console.WriteLine($"[YouTube] playlist={playlistId} total raw candidates={all.Count}");
            return all;
        }

        private static string ExtractPlaylistId(string url)
        {
            var m = Regex.Match(url ?? "", @"[?&]list=([A-Za-z0-9_\-]+)");
            return m.Success ? m.Groups[1].Value : null;
        }

        private static List<(string artist, string title)> ParseVideoTitle(string raw)
        {
            // 去除常見雜訊
            var cleaned = raw;

            // 括號類雜訊（官方、MV、HD、歌詞版 等）
            cleaned = Regex.Replace(cleaned, @"[\(\[（【〔](?:Official|MV|M/V|PV|Lyric|Audio|Live|Full\s*Ver\.?|Short\s*Ver\.?|Music\s*Video|Lyrics?|高畫質|高清|HD|HQ|4K|Full\s*HD|完整版|歌[詞词][版]?)[^\)\]）】〕]*[\)\]）】〕]", "", RegexOptions.IgnoreCase).Trim();

            // 中文版本標籤：(華納官方中字版) (官方中字版) (中文字幕) (中日歌詞) 等
            cleaned = Regex.Replace(cleaned, @"[\(\（][^(（)）]*(?:官方中字|中字版|中文字幕|中日歌詞|字幕版)[^)）]*[\)\）]", "", RegexOptions.IgnoreCase).Trim();

            // [CJK text] 括號（如 [愛繆]、[MAD/AMV]）：去掉含 CJK 或已知標籤的方括號
            cleaned = Regex.Replace(cleaned, @"\[[^\[\]]*(?:[\u3000-\u9FFF\u3040-\u30FF]|MAD|AMV)[^\[\]]*\]", "", RegexOptions.IgnoreCase).Trim();

            // 結尾雜訊（依順序，從最長到最短）
            var suffixPatterns = new[]
            {
                @"\s*[\+＋]\s*歌[詞词][版]?\s*$",           // +歌詞 / +歌詞版
                @"\s*[/／]\s*歌[詞词][版]?\s*$",             // / 歌詞
                @"\s*[\+＋]強化低音.*$",                      // +強化低音...
                @"\s*歌[詞词][版]?\s*$",                      // 結尾純 歌詞 / 歌詞版
                @"\s*官方版?\s*(?:MV|PV|Music\s*Video|Video)?\s*$", // 官方MV
                @"\s*Official\s*(?:MV|PV|Music\s*Video|Video|Audio)?\s*$",
                @"\s*Music\s*Video\s*$",
                @"\s*M/V\s*$",
                @"\s*\bMV\b\s*$",
                @"\s*\bHD\b\s*完整版\s*$",
                @"\s*\bHD\b\s*$",
                @"\s*\bHQ\b\s*$",
                @"\s*高畫質.*$",
                @"\s*[\(\（]\s*\d{4}\s*[\)\）]\s*$",          // (2023)
                @"\s*\d{4}年\s*$",
                @"\s*(?:台視|三立|華視|東森|衛視|中視|民視|TVBS|三立華劇|緯來|GTV).*$",
                @"\s*,\s*[A-Za-z][A-Za-z\s]{1,30}$",          // , Kenshi Yonezu (結尾逗號英文名)
                @"\s*[\(\（]原唱[：:]?\s*[^\)）]+[\)\）]\s*$",   // (原唱: 李聖傑)
                @"\s*[\(\（]Cover[：:\s]?[^\)）]+[\)\）]\s*$",   // (Cover: X)
            };
            foreach (var p in suffixPatterns)
                cleaned = Regex.Replace(cleaned, p, "", RegexOptions.IgnoreCase).Trim();

            // 開頭編號: "1. " "1、"
            cleaned = Regex.Replace(cleaned, @"^\d+[\.、\s]+", "").Trim();

            // 拆分後若某段是純雜訊（歌詞、HD 等），視為找不到分隔符
            static bool IsNoisyToken(string s) =>
                Regex.IsMatch(s, @"^(?:歌[詞词][版]?|歌[词]版|HD|HQ|MV|M/V|PV|Official|Audio|Lyric|Lyrics|歌)$", RegexOptions.IgnoreCase);

            // 清掉 split 後片段尾端多餘的 / - 等符號
            static string TrimSplitPart(string s) =>
                s.Trim().TrimEnd('/', '\\', '-', '–', '—', '.', ' ', '　').Trim();

            // 嘗試 Artist「Title」 或 Artist『Title』
            var bracketMatch = Regex.Match(cleaned, @"^(.+?)\s*[「『](.*?)[」』]");
            if (bracketMatch.Success)
            {
                var a = bracketMatch.Groups[1].Value.Trim();
                var t = bracketMatch.Groups[2].Value.Trim();
                if (!string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(t))
                    return new List<(string, string)> { (a, t), (t, a) };
            }

            // 嘗試 Artist【Title】
            var angleA = Regex.Match(cleaned, @"^(.+?)【(.*?)】");
            if (angleA.Success)
            {
                var a = angleA.Groups[1].Value.Trim();
                var t = angleA.Groups[2].Value.Trim();
                if (!string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(t))
                    return new List<(string, string)> { (a, t), (t, a) };
            }

            // 嘗試 【Title】Artist
            var angleB = Regex.Match(cleaned, @"^【(.*?)】\s*(.+)");
            if (angleB.Success)
            {
                var t = angleB.Groups[1].Value.Trim();
                var a = angleB.Groups[2].Value.Trim();
                if (!string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(t))
                    return new List<(string, string)> { (a, t), (t, a) };
            }

            // 嘗試 " - " / " – " / " — " 分割
            foreach (var sep in new[] { " - ", " – ", " — " })
            {
                var idx = cleaned.IndexOf(sep, StringComparison.Ordinal);
                if (idx > 0)
                {
                    var p1 = cleaned[..idx].Trim();
                    var p2 = cleaned[(idx + sep.Length)..].Trim();
                    if (!string.IsNullOrWhiteSpace(p1) && !string.IsNullOrWhiteSpace(p2)
                        && !IsNoisyToken(p1) && !IsNoisyToken(p2))
                        return new List<(string, string)> { (p1, p2), (p2, p1) };
                }
            }

            // 嘗試 " / " 分割（取最後一個 / 前後，避免多段格式）
            var allSlash = Regex.Matches(cleaned, @" / ");
            if (allSlash.Count > 0)
            {
                var lastSlash = allSlash[allSlash.Count - 1];
                var p1 = cleaned[..lastSlash.Index].Trim();
                var p2 = cleaned[(lastSlash.Index + 3)..].Trim();
                if (!string.IsNullOrWhiteSpace(p1) && !string.IsNullOrWhiteSpace(p2)
                    && !IsNoisyToken(p1) && !IsNoisyToken(p2))
                    return new List<(string, string)> { (p1, p2), (p2, p1) };
            }

            // 找不到分隔符，只能用標題搜尋
            return new List<(string, string)> { ("", cleaned.Trim()) };
        }

        public async Task StartCompleteTimerAsync(ulong channelId, ulong messageId, ISocketMessageChannel channel)
        {
            var state = await GetCompleteStateAsync(channelId);
            if (state == null || !_completeCts.ContainsKey(channelId)) return;
            state.GameMessageId = messageId;
            await SaveCompleteStateAsync(state);
            _ = Task.Run(() => RunCompleteTimerAsync(channelId, channel));
        }

        public async Task<(bool correct, Embed embed, ComponentBuilder comp)> CheckCompleteAnswerAsync(ulong channelId, string input)
        {
            var state = await GetCompleteStateAsync(channelId);
            if (state == null) return (false, null, null);
            if (!IsLineMatch(input, state.AnswerLine)) return (false, null, null);

            if (_completeCts.TryGetValue(channelId, out var cts)) { cts.Cancel(); _completeCts.Remove(channelId); }
            await DeleteCompleteStateAsync(channelId);
            return (true, BuildCompleteRevealEmbed(state, "🎉 答對了！"),
                    BuildCompleteNextComp(state));
        }

        public async Task<(Embed embed, ComponentBuilder comp)> AdvanceCompleteHintAsync(ulong channelId)
        {
            var state = await GetCompleteStateAsync(channelId);
            if (state == null) return (null, null);
            if (state.HintLevel < 2) state.HintLevel++;
            await SaveCompleteStateAsync(state);
            return BuildCompleteGameEmbed(state);
        }

        public async Task<(Embed embed, ComponentBuilder comp)> GiveUpCompleteAsync(ulong channelId)
        {
            var state = await GetCompleteStateAsync(channelId);
            if (state == null) return (null, null);
            if (_completeCts.TryGetValue(channelId, out var cts)) { cts.Cancel(); _completeCts.Remove(channelId); }
            await DeleteCompleteStateAsync(channelId);
            return (BuildCompleteRevealEmbed(state, "🏳️ 放棄"),
                    BuildCompleteNextComp(state));
        }

        public async Task EndCompleteGameAsync(ulong channelId)
        {
            if (_completeCts.TryGetValue(channelId, out var cts)) { cts.Cancel(); _completeCts.Remove(channelId); }
            await DeleteCompleteStateAsync(channelId);
            // 清除 session config，讓下一局 PlayedTitles 重置
            if (_useRedis)
                await _redisDb.KeyDeleteAsync(RedisCompleteCfgPrefix + channelId);
            _completeCfgMemory.Remove(channelId);
        }

        private async Task RunCompleteTimerAsync(ulong channelId, ISocketMessageChannel channel)
        {
            if (!_completeCts.TryGetValue(channelId, out var cts)) return;
            var ct = cts.Token;
            // 2min→hint1, 2min→hint2, 4min→time out (共8分鐘)
            var schedule = new[] { (2, 1), (2, 2), (4, -1) };
            try
            {
                foreach (var (delayMin, hintLevel) in schedule)
                {
                    await Task.Delay(TimeSpan.FromMinutes(delayMin), ct);
                    var state = await GetCompleteStateAsync(channelId);
                    if (state == null) return;

                    if (hintLevel == -1)
                    {
                        _completeCts.Remove(channelId);
                        await DeleteCompleteStateAsync(channelId);
                        await UpdateMessageAsync(channel, state.GameMessageId,
                            BuildCompleteRevealEmbed(state, "⏰ 時間到！"),
                            BuildCompleteNextComp(state));
                    }
                    else
                    {
                        if (state.HintLevel < hintLevel) state.HintLevel = hintLevel;
                        await SaveCompleteStateAsync(state);
                        var (emb, comp) = BuildCompleteGameEmbed(state);
                        await UpdateMessageAsync(channel, state.GameMessageId, emb, comp);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private static (Embed embed, ComponentBuilder comp) BuildCompleteGameEmbed(LyricsCompleteState state)
        {
            string hintText;
            if (state.HintLevel == 0)
            {
                // 每個字元顯示一個底線（空白保留），再附字數
                var sb = new StringBuilder();
                foreach (var ch in state.AnswerLine)
                    sb.Append(ch == ' ' ? ' ' : '＿');
                var charCount = state.AnswerLine.Count(c => c != ' ');
                hintText = $"{sb}  （{charCount}字）";
            }
            else
            {
                var masked = MaskAnswerLine(state.AnswerLine, state.HintLevel);
                var charCount = state.AnswerLine.Count(c => c != ' ');
                hintText = $"{masked}  （{charCount}字）";
            }
            var elapsed = (int)(DateTime.UtcNow - state.StartTime).TotalMinutes;

            var above = string.Join("\n", state.LinesAbove ?? new List<string>());
            var below = string.Join("\n", state.LinesBelow ?? new List<string>());
            var desc = $"```\n{above}\n\n▶  {hintText}\n\n{below}\n```";

            var eb = new EmbedBuilder()
                .WithColor(new Color(0x5865F2))
                .WithTitle("🎵 空白處填什麼？")
                .WithDescription(desc);

            switch (state.HintLevel)
            {
                case 0: eb.WithFooter("直接在頻道輸入空白處的歌詞 · 2 分後提示 1"); break;
                case 1: eb.WithFooter($"已過 {elapsed} 分 · 提示 1：部分歌詞 · 再 2 分後提示 2"); break;
                case 2: eb.WithFooter($"已過 {elapsed} 分 · 提示 2：更多歌詞 · 再 4 分後時間到"); break;
            }

            var comp = new ComponentBuilder()
                .WithButton("⬆️ 下一個提示", $"lyricscomplete_hint_{state.ChannelId}",
                    ButtonStyle.Primary, disabled: state.HintLevel >= 2)
                .WithButton("🏳️ 放棄", $"lyricscomplete_giveup_{state.ChannelId}", ButtonStyle.Danger);
            return (eb.Build(), comp);
        }

        private static Embed BuildCompleteRevealEmbed(LyricsCompleteState state, string header)
        {
            bool isSuccess = header.StartsWith("🎉");
            var color = isSuccess ? new Color(0x57F287) : new Color(0xED4245);
            var above = string.Join("\n", state.LinesAbove ?? new List<string>());
            var below = string.Join("\n", state.LinesBelow ?? new List<string>());
            return new EmbedBuilder()
                .WithColor(color)
                .WithTitle(header)
                .WithDescription($"```\n{above}\n\n▶  {state.AnswerLine}\n\n{below}\n```")
                .AddField("🎵 歌曲", $"{state.ArtistDisplay} ‧ {state.Title}")
                .Build();
        }

        private static ComponentBuilder BuildCompleteNextComp(LyricsCompleteState state) =>
            new ComponentBuilder()
                .WithButton("▶️ 繼續下一題", $"lyricscomplete_next_{state.ChannelId}", ButtonStyle.Success)
                .WithButton("⏹️ 結束遊戲", $"lyricscomplete_end_{state.ChannelId}", ButtonStyle.Secondary);

        // 用 answer 本身當 seed，讓同一題每次揭露位置固定但分散在各處
        private static string MaskAnswerLine(string answer, int hintLevel)
        {
            var rng = new Random(answer.GetHashCode());
            var nonSpaceIdx = Enumerable.Range(0, answer.Length)
                .Where(i => answer[i] != ' ')
                .OrderBy(_ => rng.Next())
                .ToList();

            int reveal = hintLevel switch
            {
                1 => Math.Max(2, nonSpaceIdx.Count / 4),
                _ => Math.Max(3, nonSpaceIdx.Count / 2),
            };
            var revealSet = nonSpaceIdx.Take(reveal).ToHashSet();

            var sb = new StringBuilder();
            for (int i = 0; i < answer.Length; i++)
                sb.Append(answer[i] == ' ' || revealSet.Contains(i) ? answer[i] : '＿');
            return sb.ToString();
        }

        // 去除標點/空白後比較，允許輸入含有答案的 70% 以上，或 Levenshtein ≤ 2
        private static bool IsLineMatch(string input, string answer)
        {
            static string Norm(string s) =>
                NormalizeChinese(Regex.Replace(
                    s.Trim().Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant(),
                    @"[\s\p{P}　，。！？、…·•・ー～♪『』「」【】《》〈〉♩]+", ""));
            var ni = Norm(input);
            var na = Norm(answer);
            if (ni.Length < 1 || na.Length < 1) return false;
            if (ni == na) return true;
            if (na.Contains(ni) && ni.Length >= (int)(na.Length * 0.70)) return true;
            if (ni.Contains(na)) return true;
            // 允許 1-2 字誤差
            int fuzzy = na.Length <= 5 ? 1 : 2;
            if (LevenshteinDistance(ni, na) <= fuzzy) return true;
            return false;
        }

        // 接歌詞：答案很接近但不完全對（差 3-4 字）
        public async Task<bool> IsCloseLineAsync(ulong channelId, string input)
        {
            var state = await GetCompleteStateAsync(channelId);
            if (state == null) return false;
            static string Norm(string s) =>
                NormalizeChinese(Regex.Replace(
                    s.Trim().Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant(),
                    @"[\s\p{P}　，。！？、…·•・ー～♪『』「」【】《》〈〉♩]+", ""));
            var ni = Norm(input);
            var na = Norm(state.AnswerLine);
            if (ni.Length < 1 || na.Length < 1) return false;
            if (IsLineMatch(input, state.AnswerLine)) return false; // 已算對，不用 🔥
            int closeThreshold = na.Length <= 5 ? 2 : (na.Length <= 10 ? 3 : 4);
            return LevenshteinDistance(ni, na) <= closeThreshold;
        }

        // ── 計時器 ───────────────────────────────────────────────────
        private async Task RunTimerAsync(LyricsGameState state, ISocketMessageChannel channel)
        {
            var ct = state.TimerCts.Token;
            var schedule = new[] { (3, 1), (2, 2), (2, 3), (3, -1) };
            try
            {
                foreach (var (delayMin, hintLevel) in schedule)
                {
                    await Task.Delay(TimeSpan.FromMinutes(delayMin), ct);
                    if (!state.IsActive) return;

                    if (hintLevel == -1)
                    {
                        state.IsActive = false;
                        _activeGames.Remove(state.ChannelId);
                        var timeoutComp = state.Mode == "custom"
                            ? BuildCustomNextComp(state.ChannelId)
                            : BuildNextComp(state.ChannelId, state.Lang, state.Difficulty, state.Mode);
                        await UpdateMessageAsync(channel, state.GameMessageId,
                            BuildRevealEmbed(state, "⏰ 時間到！"),
                            timeoutComp);
                    }
                    else
                    {
                        if (state.CurrentHintLevel < hintLevel) state.CurrentHintLevel = hintLevel;
                        var (emb, comp) = BuildGameEmbed(state);
                        await UpdateMessageAsync(channel, state.GameMessageId, emb, comp);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task UpdateMessageAsync(ISocketMessageChannel ch, ulong msgId, Embed emb, ComponentBuilder comp)
        {
            try
            {
                var msg = await ch.GetMessageAsync(msgId) as IUserMessage;
                if (msg != null) await msg.ModifyAsync(m => { m.Embed = emb; m.Components = comp?.Build(); });
            }
            catch { }
        }

        // ── iTunes 歌手搜尋（autocomplete 用）────────────────────────────
        // 回傳 (displayLabel, value) — value 格式："{artistName}|{artistId}"
        public async Task<List<(string label, string value)>> SearchArtistNamesAsync(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return new();
            try
            {
                var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(query)}&entity=musicArtist&limit=25&media=music";
                var json = await _http.GetStringAsync(url);
                var root = JObject.Parse(json);
                return (root["results"] as JArray ?? new JArray())
                    .Select(r => new
                    {
                        name  = r["artistName"]?.ToString() ?? "",
                        id    = r["artistId"]?.ToString() ?? "",
                        genre = r["primaryGenreName"]?.ToString() ?? "",
                    })
                    .Where(x => !string.IsNullOrWhiteSpace(x.name) && !string.IsNullOrWhiteSpace(x.id))
                    .GroupBy(x => x.id)
                    .Select(g => g.First())
                    .Take(25)
                    .Select(x =>
                    {
                        // 顯示名稱：有 genre 就附上（方便區分同名歌手）
                        var label = string.IsNullOrWhiteSpace(x.genre) ? x.name : $"{x.name} ({x.genre})";
                        var value = $"{x.name}|{x.id}";
                        return (label, value);
                    })
                    .ToList();
            }
            catch { return new(); }
        }

        // ── iTunes RSS 排行榜（依國家對應語言）────────────────────────────
        private static readonly Dictionary<string, string[]> CountryPools = new()
        {
            ["english"]  = new[] { "us", "gb" },
            ["jpop"]     = new[] { "jp" },
            ["mandarin"] = new[] { "tw", "hk" },
        };

        private async Task<List<(string artist, string title)>> GetChartTopSongsAsync(string difficulty = "normal", string lang = "english")
        {
            int limit = difficulty switch { "easy" => 25, "hard" => 100, _ => 50 };
            var countries = CountryPools.TryGetValue(lang, out var c) ? c : CountryPools["english"];
            var country = countries[new Random().Next(countries.Length)];
            Console.WriteLine($"[LyricsGame] GetChartTopSongsAsync country={country} limit={limit}");
            try
            {
                var url = $"https://itunes.apple.com/{country}/rss/topsongs/limit=200/json";
                var json = await _http.GetStringAsync(url);
                var root = JObject.Parse(json);
                var entries = root["feed"]?["entry"] as JArray;
                if (entries == null || entries.Count == 0)
                {
                    Console.WriteLine($"[LyricsGame] GetChartTopSongsAsync: no entries for country={country}");
                    return new List<(string, string)>();
                }

                var result = entries
                    .Take(limit)
                    .Select(e => (
                        artist: e["im:artist"]?["label"]?.ToString() ?? "",
                        title: CleanTitle(e["im:name"]?["label"]?.ToString() ?? "")))
                    .Where(x => !string.IsNullOrWhiteSpace(x.artist) && !string.IsNullOrWhiteSpace(x.title))
                    .ToList();
                Console.WriteLine($"[LyricsGame] GetChartTopSongsAsync: {result.Count} tracks for country={country}");
                return result;
            }
            catch (Exception ex) { Console.WriteLine($"[LyricsGame] GetChartTopSongsAsync exception: {ex.Message}"); return new List<(string, string)>(); }
        }

        // ── 中文/日文歌手名稱對應表（iTunes 搜尋用）────────────────────────
        private static readonly Dictionary<string, string> _artistAlias = new(StringComparer.OrdinalIgnoreCase)
        {
            // 台灣/香港
            ["周杰倫"] = "Jay Chou",    ["周杰伦"] = "Jay Chou",
            ["五月天"]  = "Mayday",
            ["蔡依林"] = "Jolin Tsai",
            ["林俊傑"] = "JJ Lin",      ["林俊杰"] = "JJ Lin",
            ["張惠妹"] = "A-Mei",       ["张惠妹"] = "A-Mei",
            ["王力宏"] = "Leehom Wang",
            ["孫燕姿"] = "Stefanie Sun", ["孙燕姿"] = "Stefanie Sun",
            ["陶喆"]   = "David Tao",
            ["張學友"] = "Jacky Cheung", ["张学友"] = "Jacky Cheung",
            ["周華健"] = "Wakin Chau",   ["周华健"] = "Wakin Chau",
            ["伍佰"]   = "Wu Bai",
            ["盧廣仲"] = "Crowd Lu",     ["卢广仲"] = "Crowd Lu",
            ["魏如萱"] = "waa wei",
            ["謝和弦"] = "R-chord",
            ["陳奕迅"] = "Eason Chan",   ["陈奕迅"] = "Eason Chan",
            ["鄧紫棋"] = "G.E.M.",       ["邓紫棋"] = "G.E.M.",
            ["方大同"] = "Khalil Fong",
            ["蕭敬騰"] = "Jam Hsiao",    ["萧敬腾"] = "Jam Hsiao",
            ["楊丞琳"] = "Rainie Yang",  ["杨丞琳"] = "Rainie Yang",
            ["張韶涵"] = "Angela Chang", ["张韶涵"] = "Angela Chang",
            ["謝安琪"] = "Kay Tse",
            // 日本
            ["米津玄師"] = "Kenshi Yonezu",
            ["あいみょん"] = "Aimyon",
            ["ヨルシカ"] = "Yorushika",
            ["優里"]   = "Yuri",
            ["藤井風"] = "Fujii Kaze",
            ["official髭男dism"] = "Official HIGE DANdism",
            ["髭男"]   = "Official HIGE DANdism",
        };

        private static bool ContainsCjk(string s) =>
            s.Any(c => (c >= '\u3000' && c <= '\u9FFF') || (c >= '\uF900' && c <= '\uFAFF') || (c >= '\u3040' && c <= '\u30FF'));

        // ── iTunes Search API（依歌手搜歌）───────────────────────────────
        // difficulty: easy=25, normal=50, hard=100
        // 解析 autocomplete value 格式："artistName|artistId" → (name, id)
        private static (string name, string id) ParseArtistValue(string raw)
        {
            var sep = raw.LastIndexOf('|');
            if (sep > 0 && sep < raw.Length - 1 && long.TryParse(raw[(sep + 1)..], out _))
                return (raw[..sep], raw[(sep + 1)..]);
            return (raw, "");
        }

        private async Task<List<string>> GetArtistTopSongsAsync(string artistLfm, string difficulty = "normal", string preferCountry = "")
        {
            var (artistName, artistId) = ParseArtistValue(artistLfm);
            artistLfm = artistName; // 後續用純名稱

            int limit = difficulty switch { "easy" => 25, "hard" => 100, _ => 50 };
            // 若有中文/日文對應，改用 iTunes 認識的英文名搜尋
            bool isCjk = ContainsCjk(artistLfm);
            string searchTerm = isCjk && _artistAlias.TryGetValue(artistLfm, out var mapped) ? mapped : artistLfm;
            Console.WriteLine($"[LyricsGame] GetArtistTopSongsAsync artist={artistLfm} searchTerm={searchTerm} prefer={preferCountry} limit={limit}");

            // 若指定地區，優先用該地區；再 fallback 其他地區補足
            var countriesToTry = string.IsNullOrEmpty(preferCountry)
                ? new[] { "", "jp", "tw" }
                : new[] { preferCountry, "", "jp", "tw" }.Distinct().ToArray();
            List<string> titles = new();
            foreach (var country in countriesToTry)
            {
                try
                {
                    var countryParam = string.IsNullOrEmpty(country) ? "" : $"&country={country}";
                    var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(searchTerm)}&entity=song&limit=100&media=music{countryParam}";
                    var json = await _http.GetStringAsync(url);
                    var root = JObject.Parse(json);
                    var results = root["results"] as JArray;
                    if (results == null || results.Count == 0) continue;

                    // 有 artistId 時精確比對；CJK 名稱放寬；否則比對 artistName 關鍵字
                    var artistWords = searchTerm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var found = results
                        .Where(r =>
                        {
                            if (!string.IsNullOrEmpty(artistId))
                                return r["artistId"]?.ToString() == artistId;
                            if (isCjk) return true;
                            var rArtistName = r["artistName"]?.ToString() ?? "";
                            return artistWords.Any(w => rArtistName.Contains(w, StringComparison.OrdinalIgnoreCase));
                        })
                        .Select(r => CleanTitle(r["trackName"]?.ToString() ?? ""))
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(limit)
                        .ToList();

                    // 把新找到的歌合併進去
                    foreach (var t in found)
                        if (!titles.Contains(t, StringComparer.OrdinalIgnoreCase))
                            titles.Add(t);

                    Console.WriteLine($"[LyricsGame] GetArtistTopSongsAsync: country={country} found={found.Count} total={titles.Count}");
                    if (titles.Count >= 10) break; // 足夠就不再查其他地區
                }
                catch (Exception ex) { Console.WriteLine($"[LyricsGame] GetArtistTopSongsAsync exception ({searchTerm} country={country}): {ex.Message}"); }
            }
            return titles.Take(limit).ToList();
        }

        // ── lrclib.net ───────────────────────────────────────────────
        // 回傳 (歌詞, lrclib 的正規 trackName)；找不到時兩者都是 null
        // 從「芒果醬 Mango Jump」這種混合名取出純英文部分「Mango Jump」
        private static string ExtractLatinPart(string s)
        {
            var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                         .Where(p => !p.Any(c => (c >= '\u3000' && c <= '\u9FFF') || (c >= '\u3040' && c <= '\u30FF')));
            return string.Join(" ", parts).Trim();
        }

        private static string ExtractCjkPart(string s)
        {
            // 只取純 CJK 字符片段，避免把 (MyGO!!!!! 等 ASCII 帶進去
            var matches = Regex.Matches(s, @"[\u3000-\u9FFF\u3040-\u30FF\uF900-\uFAFF]+");
            return string.Join(" ", matches.Select(m => m.Value)).Trim();
        }

        private async Task<(string lyrics, string canonTitle)> FetchLyricsAsync(string artist, string title, string lang = "")
        {
            try
            {
                var url = $"https://lrclib.net/api/search" +
                          $"?artist_name={Uri.EscapeDataString(artist)}" +
                          $"&track_name={Uri.EscapeDataString(title)}";
                var json = await _http.GetStringAsync(url);
                var allCandidates = JArray.Parse(json);
                Console.WriteLine($"[LyricsGame] FetchLyricsAsync artist={artist} title={title} → {allCandidates.Count} candidates");

                // 中英混合名（如「芒果醬 Mango Jump」）找不到時，先試純英文部分再試一次
                var artistLatin = ContainsCjk(artist) ? ExtractLatinPart(artist) : artist;
                var titleCjk    = ContainsCjk(title)  ? ExtractCjkPart(title)    : "";
                var titleLatin  = ContainsCjk(title)  ? ExtractLatinPart(title)  : "";

                if (allCandidates.Count == 0 && !string.IsNullOrWhiteSpace(artistLatin) && artistLatin != artist)
                {
                    // Latin(artist) + full title
                    var json2 = await _http.GetStringAsync(
                        $"https://lrclib.net/api/search?artist_name={Uri.EscapeDataString(artistLatin)}&track_name={Uri.EscapeDataString(title)}");
                    allCandidates = JArray.Parse(json2);
                    Console.WriteLine($"[LyricsGame] FetchLyricsAsync latin artist={artistLatin} → {allCandidates.Count}");
                }

                // Latin(artist) + CJK(title)：最有效的組合（Jay Chou + 稻香）
                if (allCandidates.Count == 0 && !string.IsNullOrWhiteSpace(artistLatin) && artistLatin != artist && !string.IsNullOrWhiteSpace(titleCjk))
                {
                    var json3 = await _http.GetStringAsync(
                        $"https://lrclib.net/api/search?artist_name={Uri.EscapeDataString(artistLatin)}&track_name={Uri.EscapeDataString(titleCjk)}");
                    allCandidates = JArray.Parse(json3);
                    Console.WriteLine($"[LyricsGame] FetchLyricsAsync latin artist={artistLatin} + cjk title={titleCjk} → {allCandidates.Count}");
                }

                // 純 CJK 組合：CJK(artist) + CJK(title)
                if (allCandidates.Count == 0 && ContainsCjk(artist) && !string.IsNullOrWhiteSpace(titleCjk))
                {
                    var cjkArtist = ExtractCjkPart(artist);
                    if (!string.IsNullOrWhiteSpace(cjkArtist))
                    {
                        var json4 = await _http.GetStringAsync(
                            $"https://lrclib.net/api/search?artist_name={Uri.EscapeDataString(cjkArtist)}&track_name={Uri.EscapeDataString(titleCjk)}");
                        allCandidates = JArray.Parse(json4);
                        Console.WriteLine($"[LyricsGame] FetchLyricsAsync cjk artist={cjkArtist} + cjk title={titleCjk} → {allCandidates.Count}");
                    }
                }

                // full artist + CJK(title)
                if (allCandidates.Count == 0 && !string.IsNullOrWhiteSpace(titleCjk) && titleCjk != title)
                {
                    var json5 = await _http.GetStringAsync(
                        $"https://lrclib.net/api/search?artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(titleCjk)}");
                    allCandidates = JArray.Parse(json5);
                    Console.WriteLine($"[LyricsGame] FetchLyricsAsync cjk title={titleCjk} → {allCandidates.Count}");
                }

                // 仍然找不到時：純用 track_name 搜（CJK 部分優先，再 fallback 完整 title）
                if (allCandidates.Count == 0 && !string.IsNullOrWhiteSpace(titleCjk) && titleCjk != title)
                {
                    var jsonC = await _http.GetStringAsync(
                        $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(titleCjk)}");
                    allCandidates = JArray.Parse(jsonC);
                    Console.WriteLine($"[LyricsGame] FetchLyricsAsync title-only cjk={titleCjk} → {allCandidates.Count}");
                }

                if (allCandidates.Count == 0)
                {
                    var urlQ = $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(title)}";
                    var jsonQ = await _http.GetStringAsync(urlQ);
                    allCandidates = JArray.Parse(jsonQ);
                    Console.WriteLine($"[LyricsGame] FetchLyricsAsync title-only fallback title={title} → {allCandidates.Count} candidates");
                }

                var candidates = allCandidates.Take(8).ToList();

                // 依語言排序：jpop/mandarin 優先選含 CJK 字符的歌詞，english 優先選無 CJK
                // 同時：有 CJK 的 candidate 優先選繁體（非簡體）
                bool preferCjk = lang == "jpop" || lang == "mandarin";
                bool preferLatin = lang == "english";
                candidates = candidates
                    .OrderByDescending(r =>
                    {
                        var text = r["plainLyrics"]?.ToString() ?? r["syncedLyrics"]?.ToString() ?? "";
                        bool hasCjk = text.Any(c => c >= 0x3040 && c <= 0x9FFF);
                        bool isSimp = IsSimplifiedChinese(text);
                        int score = 0;
                        if (preferCjk) score += hasCjk ? 2 : 0;
                        else if (preferLatin) score += hasCjk ? 0 : 2;
                        // 有 CJK 且是繁體/日文，bonus +1；是簡體則 -1
                        if (hasCjk) score += isSimp ? -1 : 1;
                        return score;
                    })
                    .ToList();

                foreach (var r in candidates)
                {
                    var canonTitle = CleanTitle(r["trackName"]?.ToString() ?? "");
                    var plain = r["plainLyrics"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(plain))
                        return (plain, string.IsNullOrWhiteSpace(canonTitle) ? null : canonTitle);

                    var synced = r["syncedLyrics"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(synced))
                        return (Regex.Replace(synced, @"\[\d{2}:\d{2}\.\d+\]\s*", "").Trim(),
                                string.IsNullOrWhiteSpace(canonTitle) ? null : canonTitle);
                }
                return (null, null);
            }
            catch { return (null, null); }
        }

        // 驗證歌詞語言與模式相符：jpop/mandarin 要求 CJK 比例 >= 10%，english 不限
        private static bool IsLyricsLangMatch(string lyrics, string lang)
        {
            if (lang != "jpop" && lang != "mandarin") return true;
            var nonSpace = lyrics.Where(c => !char.IsWhiteSpace(c)).ToList();
            if (nonSpace.Count == 0) return false;
            int cjk = nonSpace.Count(c => c >= 0x3040 && c <= 0x9FFF);
            return (double)cjk / nonSpace.Count >= 0.10;
        }

        // 明確的「簡體專用字」集合（這些字在繁體中文、日文中不使用）
        private static readonly HashSet<char> SimplifiedOnlyChars = new(new[]
        {
            '这','们','么','说','来','还','让','过','对','给',
            '时','实','国','现','东','话','变','结','节','长',
            '传','续','总','单','声','谁','远','语','红','头',
            '间','样','边','动','梦','难','终','离','爱','乐',
            '发','见','连','带','关','两','词','树','觉','门',
            '问','随','断','该','错','热','欢','钟','镜','队',
            '纯','电','买','将','联','坏','坚','练','扰','惯',
            '运','阶','较','张','脸','继','达','际','极',
        });

        // 若文字中簡體專用字佔 CJK 字符的比例 >= 1.5% 則判定為簡體中文
        private static bool IsSimplifiedChinese(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            int cjkCount = 0, simpCount = 0;
            foreach (var c in text)
            {
                if (c >= 0x4E00 && c <= 0x9FFF) // 漢字範圍
                {
                    cjkCount++;
                    if (SimplifiedOnlyChars.Contains(c)) simpCount++;
                }
            }
            if (cjkCount < 10) return false; // 漢字太少，不判定
            return (double)simpCount / cjkCount >= 0.015;
        }

        // ── Embed ────────────────────────────────────────────────────
        private static (Embed embed, ComponentBuilder comp) BuildGameEmbed(LyricsGameState state)
        {
            var snippet4 = ExtractSnippet(state.LyricsLines, 4);
            var snippet8 = ExtractSnippet(state.LyricsLines, 8);
            var elapsed = (int)(DateTime.UtcNow - state.StartTime).TotalMinutes;

            var eb = new EmbedBuilder().WithColor(new Color(0x5865F2));
            switch (state.CurrentHintLevel)
            {
                case 0:
                    eb.WithTitle("🎵 猜猜這是哪首歌？")
                      .WithDescription($"```\n{snippet4}\n```")
                      .WithFooter("直接在頻道輸入歌名作答 · 可輸入漢字、拼音、日文或英文 · 3 分後提示 1");
                    break;
                case 1:
                    eb.WithTitle("🎵 猜猜這是哪首歌？")
                      .WithDescription($"```\n{snippet8}\n```")
                      .WithFooter($"已過 {elapsed} 分 · 提示 1：更多歌詞 · 5 分後提示 2");
                    break;
                case 2:
                    eb.WithTitle("🎵 猜猜這是哪首歌？")
                      .WithDescription($"```\n{snippet8}\n```")
                      .AddField("🎤 歌手", state.ArtistDisplay, inline: true)
                      .WithFooter($"已過 {elapsed} 分 · 提示 2：歌手名 · 7 分後提示 3");
                    break;
                default:
                    eb.WithTitle("🎵 猜猜這是哪首歌？")
                      .WithDescription($"```\n{snippet8}\n```")
                      .AddField("🎤 歌手", state.ArtistDisplay, inline: true)
                      .AddField("🎵 歌名", MaskTitle(state.Title), inline: true)
                      .WithFooter($"已過 {elapsed} 分 · 提示 3：歌名挖空 · 10 分後揭曉");
                    break;
            }

            var comp = new ComponentBuilder()
                .WithButton("⬆️ 下一個提示", $"lyricsgame_hint_{state.ChannelId}",
                    ButtonStyle.Primary, disabled: state.CurrentHintLevel >= 3, row: 0)
                .WithButton("🏳️ 放棄", $"lyricsgame_giveup_{state.ChannelId}",
                    ButtonStyle.Danger, row: 0);
            return (eb.Build(), comp);
        }

        private static Embed BuildRevealEmbed(LyricsGameState state, string header)
        {
            var snippet4 = ExtractSnippet(state.LyricsLines, 4);
            var snippet8 = ExtractSnippet(state.LyricsLines, 8);
            bool isSuccess = header.StartsWith("🎉");
            var color = isSuccess ? new Color(0x57F287) : new Color(0xED4245);

            // 保留當下顯示的歌詞段落：hint 0 顯示 4 行，其餘顯示 8 行
            var snippet = state.CurrentHintLevel >= 1 ? snippet8 : snippet4;

            var eb = new EmbedBuilder()
                .WithColor(color)
                .WithTitle(header)
                .WithDescription($"```\n{snippet}\n```");

            // 若提示 2+ 已揭露歌手，保留
            if (state.CurrentHintLevel >= 2)
                eb.AddField("🎤 歌手", state.ArtistDisplay, inline: true);

            // 揭曉答案
            eb.AddField("🎵 答案", state.Title, inline: true);

            return eb.Build();
        }

        private static ComponentBuilder BuildNextComp(ulong channelId, string lang, string difficulty, string mode = "artist") =>
            new ComponentBuilder()
                .WithButton("▶️ 繼續下一題", $"lyricsgame_next_{channelId}_{lang}_{difficulty}_{mode}", ButtonStyle.Success)
                .WithButton("⏹️ 結束遊戲", $"lyricsgame_end_{channelId}", ButtonStyle.Secondary);

        private static ComponentBuilder BuildCustomNextComp(ulong channelId) =>
            new ComponentBuilder()
                .WithButton("▶️ 繼續下一題", $"lyricsgame_custom_next_{channelId}", ButtonStyle.Success)
                .WithButton("🗑️ 清除紀錄", $"lyricsgame_custom_clear_{channelId}", ButtonStyle.Secondary)
                .WithButton("⏹️ 結束遊戲", $"lyricsgame_end_{channelId}", ButtonStyle.Secondary);

        private static string ExtractSnippet(List<string> lines, int count)
        {
            if (lines.Count <= count) return string.Join("\n", lines);
            int start = Math.Min(Math.Max(0, lines.Count / 3), lines.Count - count);
            return string.Join("\n", lines.Skip(start).Take(count));
        }

        private static string MaskTitle(string title)
        {
            var sb = new StringBuilder();
            bool hasCjk = title.Any(c => c >= 0x4E00 && c <= 0x9FFF || c >= 0x3040 && c <= 0x30FF);
            if (hasCjk)
            {
                bool mask = false;
                foreach (char c in title)
                {
                    bool isCjk = c >= 0x4E00 && c <= 0x9FFF || c >= 0x3040 && c <= 0x30FF;
                    sb.Append(isCjk && mask ? '＿' : c);
                    if (isCjk) mask = !mask;
                }
            }
            else
            {
                bool first = true;
                foreach (var word in title.Split(' '))
                {
                    if (!first) sb.Append(' ');
                    first = false;
                    if (word.Length == 0) continue;
                    sb.Append(word[0]);
                    if (word.Length > 1) sb.Append(new string('_', word.Length - 1));
                }
            }
            return sb.ToString();
        }

        // 移除版本後綴、OST 備註等多餘資訊
        private static string CleanTitle(string title)
        {
            // 移除 OST / 劇集備註，如 "(TVBS連續劇【遺憾拼圖】片尾曲)" "(From 電影XXX)" "(Original Soundtrack)"
            title = Regex.Replace(title,
                @"\s*[\(（][^)）]*(?:連續劇|電視劇|電影|片尾曲|片頭曲|主題曲|插曲|配樂|O\.?S\.?T\.?|soundtrack|motion\s+picture|from\s+[""「《\w]|theme\s+from)[^)）]*[\)）]",
                "", RegexOptions.IgnoreCase).Trim();
            // 移除中文演唱版本備註，如 "(無與倫比演唱會對唱版)" "(日語版)" "(現場版)"；凡括號內含演唱會或以「版」結尾
            title = Regex.Replace(title,
                @"\s*[\(（][^)）]*(?:演唱會|現場|翻唱|改編|對唱|合唱)[^)）]*[\)）]",
                "", RegexOptions.IgnoreCase).Trim();
            title = Regex.Replace(title,
                @"\s*[\(（][^)）]*版[\)）]",
                "").Trim();
            // 移除 " - <含關鍵字>" 後綴（可重複），如 "Song - Remix" "Song - Spotify Singles"
            title = Regex.Replace(title,
                @"\s*[-–]\s*[^-–]*(?:remix|mix|edit|live|acoustic|version|remaster|spotify|radio|feat\.?|cover)[^\-–]*.*$",
                "", RegexOptions.IgnoreCase).Trim();
            // 移除括號版本後綴，例如 "(Taylor's Version)" "(feat. ...)"
            title = Regex.Replace(title,
                @"\s*[\(（][^)）]*(?:remix|mix|edit|live|acoustic|version|remaster|feat\.?)[\（）]*[^)）]*[\)）]",
                "", RegexOptions.IgnoreCase).Trim();
            return title;
        }

        // 簡體→繁體常用字對照（用於答題比對，讓玩家輸入兩種都能算對）
        // 簡→繁，同時處理常見同義異體字（你/妳、他/她 等）
        private static readonly (char s, char t)[] S2T =
        {
            // 原有字組
            ('双','雙'),('爱','愛'),('来','來'),('过','過'),('给','給'),('时','時'),
            ('长','長'),('东','東'),('离','離'),('忆','憶'),('乐','樂'),('语','語'),
            ('号','號'),('场','場'),('万','萬'),('儿','兒'),('实','實'),('话','話'),
            ('变','變'),('结','結'),('节','節'),('传','傳'),('续','續'),('总','總'),
            ('单','單'),('无','無'),('还','還'),('声','聲'),('谁','誰'),('远','遠'),
            ('阳','陽'),('风','風'),('丽','麗'),('华','華'),('让','讓'),('这','這'),
            ('们','們'),('么','麼'),('为','為'),('说','說'),('从','從'),('红','紅'),
            ('绿','綠'),('蓝','藍'),('头','頭'),('里','裡'),('间','間'),('样','樣'),
            ('边','邊'),('动','動'),('梦','夢'),('难','難'),('终','終'),
            // 補充高頻歌詞字
            ('对','對'),('国','國'),('发','發'),('妈','媽'),('爷','爺'),('见','見'),
            ('买','買'),('连','連'),('带','帶'),('关','關'),('现','現'),('两','兩'),
            ('电','電'),('词','詞'),('树','樹'),('觉','覺'),('尽','盡'),('类','類'),
            ('门','門'),('问','問'),('开','開'),('问','問'),('晒','曬'),('风','風'),
            ('随','隨'),('断','斷'),('该','該'),('误','誤'),('试','試'),('错','錯'),
            ('赶','趕'),('尝','嘗'),('温','溫'),('泪','淚'),('痴','痴'),('扑','撲'),
            ('隐','隱'),('显','顯'),('岁','歲'),('尽','盡'),('尝','嘗'),('杂','雜'),
            ('摆','擺'),('弃','棄'),('宝','寶'),('纪','紀'),('细','細'),('丝','絲'),
            ('张','張'),('脸','臉'),('继','繼'),('达','達'),('际','際'),('极','極'),
            ('赤','赤'),('热','熱'),('虽','雖'),('荣','榮'),('优','優'),('尽','盡'),
            ('将','將'),('刚','剛'),('运','運'),('阶','階'),('联','聯'),('较','較'),
            ('练','練'),('痛','痛'),('惯','慣'),('欢','歡'),('扰','擾'),('坏','壞'),
            ('坚','堅'),('钟','鐘'),('钱','錢'),('银','銀'),('锁','鎖'),('锋','鋒'),
            ('镜','鏡'),('队','隊'),('纯','純'),('细','細'),('结','結'),('绕','繞'),
            ('错','錯'),('丢','丟'),('宽','寬'),('径','徑'),('触','觸'),
            // 同義異體字（你/妳、他/她 等）— 統一成常用形
            ('妳','你'),('您','你'),
            ('她','他'),('牠','他'),('祂','他'),
            ('妳','你'),
        };

        private static string NormalizeChinese(string s)
        {
            var sb = new System.Text.StringBuilder(s);
            foreach (var (simp, trad) in S2T) sb.Replace(simp, trad);
            return sb.ToString();
        }

        private static bool IsCorrectAnswer(string input, string title)
        {
            static string Norm(string s) =>
                Regex.Replace(NormalizeChinese(s.ToLowerInvariant()),
                    @"[\s\p{P}　，。！？、…·•・ー～『』「」【】《》〈〉]+", "");

            var ni = Norm(input);
            if (ni.Length < 1) return false;

            var titlesToCheck = new List<string> { title };
            if (title.Contains(" - "))
                titlesToCheck.Add(title[..title.IndexOf(" - ")]);

            return titlesToCheck.Any(t =>
            {
                var nt = Norm(t);
                if (nt.Length == 0) return false;
                if (ni.Contains(nt) || (nt.Contains(ni) && ni.Length >= Math.Max(2, nt.Length / 2)))
                    return true;
                // 允許 1-2 字誤差
                int fuzzy = nt.Length <= 4 ? 1 : 2;
                return LevenshteinDistance(ni, nt) <= fuzzy;
            });
        }

        // 猜歌名：答案很接近但不完全對（差 3-4 字）
        public bool IsCloseAnswer(ulong channelId, string input)
        {
            if (!_activeGames.TryGetValue(channelId, out var state) || !state.IsActive) return false;
            if (IsCorrectAnswer(input, state.Title)) return false; // 已算對
            static string Norm(string s) =>
                Regex.Replace(NormalizeChinese(s.ToLowerInvariant()),
                    @"[\s\p{P}　，。！？、…·•・ー～『』「」【】《》〈〉]+", "");
            var ni = Norm(input);
            var titlesToCheck = new List<string> { state.Title };
            if (state.Title.Contains(" - "))
                titlesToCheck.Add(state.Title[..state.Title.IndexOf(" - ")]);
            return titlesToCheck.Any(t =>
            {
                var nt = Norm(t);
                if (nt.Length == 0) return false;
                int closeThreshold = nt.Length <= 4 ? 2 : (nt.Length <= 8 ? 3 : 4);
                return LevenshteinDistance(ni, nt) <= closeThreshold;
            });
        }

        private static int LevenshteinDistance(string a, string b)
        {
            if (a.Length == 0) return b.Length;
            if (b.Length == 0) return a.Length;
            var d = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++) d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1; j <= b.Length; j++)
                    d[i, j] = a[i - 1] == b[j - 1] ? d[i - 1, j - 1]
                        : 1 + Math.Min(d[i - 1, j], Math.Min(d[i, j - 1], d[i - 1, j - 1]));
            return d[a.Length, b.Length];
        }
    }

    public class ArtistEntry
    {
        public string Display { get; set; }
        public string Lfm { get; set; }
        public ArtistEntry() { }
        public ArtistEntry(string display, string lfm) { Display = display; Lfm = lfm; }
    }

    public class LyricsGameState
    {
        public ulong ChannelId { get; set; }
        public ulong GameMessageId { get; set; }
        public string ArtistDisplay { get; set; }
        public string ArtistLfm { get; set; }
        public string Title { get; set; }
        public List<string> LyricsLines { get; set; }
        public int CurrentHintLevel { get; set; }
        public DateTime StartTime { get; set; }
        public bool IsActive { get; set; }
        public string Lang { get; set; }
        public string Difficulty { get; set; }
        public string Mode { get; set; }
        public CancellationTokenSource TimerCts { get; set; }
    }

    // 接歌詞遊戲狀態（可序列化存 Redis）
    public class LyricsCompleteState
    {
        public ulong ChannelId { get; set; }
        public ulong GameMessageId { get; set; }
        public string ArtistDisplay { get; set; }
        public string ArtistLfm { get; set; }
        public string Title { get; set; }
        public List<string> LinesAbove { get; set; }  // 答案句前 4 句
        public string AnswerLine { get; set; }
        public List<string> LinesBelow { get; set; }  // 答案句後 4 句
        public int HintLevel { get; set; }
        public DateTime StartTime { get; set; }
        // "pool" = 語言池, "custom" = 指定歌手, "playlist" = YouTube 播放清單
        public string Mode { get; set; }
        // pool 模式用
        public string Lang { get; set; }
        public string Difficulty { get; set; }
        // custom 模式用
        public string CustomDisplay { get; set; }
        public string CustomSearch { get; set; }
        public string CustomCountry { get; set; }
        // playlist 模式用
        public List<PlaylistSong> PlaylistSongs { get; set; }
        public string PlaylistUrl { get; set; }
        // 本次遊戲已出過的歌曲（存在 cfg，EndGame 時清除）
        public List<string> PlayedTitles { get; set; } = new();
    }

    public class PlaylistSong
    {
        public string Artist { get; set; }
        public string Title { get; set; }
    }
}
