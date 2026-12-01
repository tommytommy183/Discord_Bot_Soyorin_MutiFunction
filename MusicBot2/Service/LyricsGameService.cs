using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using MusicBot2.Helpers;
using Newtonsoft.Json.Linq;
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
        private readonly string _lastFmKey;

        // 歌曲池快取：key = "lang|era"，24 小時有效
        private readonly Dictionary<string, (List<(string artist, string title)> songs, DateTime cachedAt)> _songCache = new();

        // 當前遊戲：key = channelId
        private readonly Dictionary<ulong, LyricsGameState> _activeGames = new();

        // Last.fm tag 對應表
        // 語言 tag：用 "top 40" / "chart" 確保是主流熱門曲目
        private static readonly Dictionary<string, string[]> LangTags = new()
        {
            ["english"]  = new[] { "top 40", "pop" },
            ["jpop"]     = new[] { "j-pop" },
            ["anime"]    = new[] { "anime" },
            ["mandarin"] = new[] { "mandopop" },
            ["random"]   = new[] { "top 40", "worldwide" },
        };

        // 年代 tag：每跨度 20 年
        private static readonly Dictionary<string, string[]> EraTags = new()
        {
            ["1960_1980"] = new[] { "60s", "70s" },
            ["1980_2000"] = new[] { "80s", "90s" },
            ["2000_2020"] = new[] { "2000s", "2010s" },
            ["2020_now"]  = new[] { "2020s" },
            ["random"]    = Array.Empty<string>(),
        };

        public LyricsGameService(IConfiguration config)
        {
            _http = new HttpClient();
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DiscordBot-Soyo/1.0");
            _lastFmKey = config["LastFm:ApiKey"] ?? "";
        }

        public bool HasActiveGame(ulong channelId) => _activeGames.ContainsKey(channelId);
        public ulong GetGameMessageId(ulong channelId) =>
            _activeGames.TryGetValue(channelId, out var s) ? s.GameMessageId : 0;

        // ── 開始遊戲（第一步：準備 embed，尚未啟動計時器） ──────────────
        public async Task<(Embed embed, ComponentBuilder comp, string error)> PrepareGameAsync(
            ulong channelId, string lang, string era)
        {
            if (string.IsNullOrEmpty(_lastFmKey))
                return (null, null, "Last.fm API Key 未設定，請在 appsettings.json 加入 LastFm:ApiKey");

            var pool = await GetSongPoolAsync(lang, era);
            if (pool.Count == 0)
                return (null, null, "找不到足夠的歌曲，請換個類型或時代試試");

            var rng = new Random();
            var candidates = pool.OrderBy(_ => rng.Next()).Take(40).ToList();

            (string artist, string title, List<string> lines) found = default;
            foreach (var (artist, title) in candidates)
            {
                var lyrics = await FetchLyricsAsync(artist, title);
                if (string.IsNullOrWhiteSpace(lyrics)) continue;

                var lines = lyrics
                    .Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('['))
                    .ToList();

                if (lines.Count >= 6)
                {
                    found = (artist, title, lines);
                    break;
                }
            }

            if (found == default)
                return (null, null, "這次找不到有完整歌詞的歌，請再試一次");

            var state = new LyricsGameState
            {
                ChannelId = channelId,
                GameMessageId = 0,
                Artist = found.artist,
                Title = found.title,
                LyricsLines = found.lines,
                CurrentHintLevel = 0,
                StartTime = DateTime.UtcNow,
                IsActive = true,
                Lang = lang,
                Era = era,
                TimerCts = new CancellationTokenSource(),
            };

            _activeGames[channelId] = state;
            var (embed, comp) = BuildGameEmbed(state);
            return (embed, comp, null);
        }

        // ── 第二步：訊息已送出，啟動計時器 ──────────────────────────────
        public void StartTimer(ulong channelId, ulong messageId, ISocketMessageChannel channel)
        {
            if (!_activeGames.TryGetValue(channelId, out var state)) return;
            state.GameMessageId = messageId;
            _ = Task.Run(() => RunTimerAsync(state, channel));
        }

        // ── 答題 ──────────────────────────────────────────────────────
        public (bool correct, Embed embed, ComponentBuilder comp) CheckAnswer(ulong channelId, string answer)
        {
            if (!_activeGames.TryGetValue(channelId, out var state) || !state.IsActive)
                return (false, null, null);

            if (!IsCorrectAnswer(answer, state.Title))
                return (false, null, null);

            state.IsActive = false;
            state.TimerCts.Cancel();
            _activeGames.Remove(channelId);

            var embed = BuildRevealEmbed(state, $"🎉 答對了！");
            var comp = BuildNextComp(channelId, state.Lang, state.Era);
            return (true, embed, comp);
        }

        // ── 下一個提示（按鈕） ────────────────────────────────────────
        public (Embed embed, ComponentBuilder comp) AdvanceHint(ulong channelId)
        {
            if (!_activeGames.TryGetValue(channelId, out var state) || !state.IsActive)
                return (null, null);
            if (state.CurrentHintLevel < 3)
                state.CurrentHintLevel++;
            return BuildGameEmbed(state);
        }

        // ── 放棄 ──────────────────────────────────────────────────────
        public (Embed embed, ComponentBuilder comp) GiveUp(ulong channelId)
        {
            if (!_activeGames.TryGetValue(channelId, out var state)) return (null, null);
            state.IsActive = false;
            state.TimerCts.Cancel();
            _activeGames.Remove(channelId);
            var embed = BuildRevealEmbed(state, "🏳️ 放棄");
            var comp = BuildNextComp(channelId, state.Lang, state.Era);
            return (embed, comp);
        }

        // ── 結束遊戲 ──────────────────────────────────────────────────
        public void EndGame(ulong channelId)
        {
            if (_activeGames.TryGetValue(channelId, out var state))
            {
                state.IsActive = false;
                state.TimerCts.Cancel();
                _activeGames.Remove(channelId);
            }
        }

        // ── 計時器背景任務 ────────────────────────────────────────────
        // 3 → 5 → 7 → 10 分鐘
        private async Task RunTimerAsync(LyricsGameState state, ISocketMessageChannel channel)
        {
            var ct = state.TimerCts.Token;
            // 各階段等待時間（分鐘）
            var schedule = new[] { (3, 1), (2, 2), (2, 3), (3, -1) }; // (delay, hintLevel); -1 = timeout
            try
            {
                foreach (var (delayMin, hintLevel) in schedule)
                {
                    await Task.Delay(TimeSpan.FromMinutes(delayMin), ct);
                    if (!state.IsActive) return;

                    if (hintLevel == -1)
                    {
                        // Timeout
                        state.IsActive = false;
                        _activeGames.Remove(state.ChannelId);
                        var timeoutEmbed = BuildRevealEmbed(state, "⏰ 時間到！");
                        var timeoutComp = BuildNextComp(state.ChannelId, state.Lang, state.Era);
                        await UpdateMessageAsync(channel, state.GameMessageId, timeoutEmbed, timeoutComp);
                    }
                    else
                    {
                        // 自動推進提示（若使用者還沒手動推進）
                        if (state.CurrentHintLevel < hintLevel)
                            state.CurrentHintLevel = hintLevel;
                        var (embed, comp) = BuildGameEmbed(state);
                        await UpdateMessageAsync(channel, state.GameMessageId, embed, comp);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task UpdateMessageAsync(ISocketMessageChannel channel, ulong msgId, Embed embed, ComponentBuilder comp)
        {
            try
            {
                var msg = await channel.GetMessageAsync(msgId) as IUserMessage;
                if (msg != null)
                    await msg.ModifyAsync(m => { m.Embed = embed; m.Components = comp?.Build(); });
            }
            catch { }
        }

        // ── 歌曲池：Last.fm tag.getTopTracks ──────────────────────────
        private async Task<List<(string artist, string title)>> GetSongPoolAsync(string lang, string era)
        {
            var cacheKey = $"{lang}|{era}";
            if (_songCache.TryGetValue(cacheKey, out var cached) &&
                DateTime.UtcNow - cached.cachedAt < TimeSpan.FromHours(24))
                return cached.songs;

            var langTagList = LangTags.GetValueOrDefault(lang, LangTags["random"]);
            var eraTagList = EraTags.GetValueOrDefault(era, Array.Empty<string>());

            // 語言 tag 前 200 首（2 頁 × 100）
            var langSongs = new List<(string, string)>();
            foreach (var tag in langTagList)
            {
                for (int page = 1; page <= 2; page++)
                {
                    var fetched = await FetchLastFmTopTracksAsync(tag, page);
                    langSongs.AddRange(fetched);
                    if (fetched.Count < 100) break;
                    await Task.Delay(220);
                }
            }

            List<(string, string)> songs;
            if (!eraTagList.Any())
            {
                songs = langSongs;
            }
            else
            {
                // 年代 tag 前 200 首，取 key set 做交集
                var eraSet = new HashSet<string>();
                foreach (var tag in eraTagList)
                {
                    for (int page = 1; page <= 2; page++)
                    {
                        var fetched = await FetchLastFmTopTracksAsync(tag, page);
                        foreach (var (a, t) in fetched)
                            eraSet.Add($"{a.ToLowerInvariant()}|||{t.ToLowerInvariant()}");
                        if (fetched.Count < 100) break;
                        await Task.Delay(220);
                    }
                }
                // 語言 top 200 與年代 top 200 的交集通常只有 10~30 首，已足夠

                var intersection = langSongs
                    .Where(s => eraSet.Contains($"{s.Item1.ToLowerInvariant()}|||{s.Item2.ToLowerInvariant()}"))
                    .ToList();

                // 交集太少就退回只用語言 tag
                songs = intersection.Count >= 10 ? intersection : langSongs;
            }

            _songCache[cacheKey] = (songs, DateTime.UtcNow);
            return songs;
        }

        private async Task<List<(string artist, string title)>> FetchLastFmTopTracksAsync(string tag, int page)
        {
            try
            {
                var url = $"https://ws.audioscrobbler.com/2.0/?method=tag.gettoptracks" +
                          $"&tag={Uri.EscapeDataString(tag)}&api_key={_lastFmKey}" +
                          $"&format=json&limit=100&page={page}";
                var resp = await _http.GetAsync(url);
                var json = await resp.Content.ReadAsStringAsync();
                var root = JObject.Parse(json);
                var tracks = root["tracks"]?["track"] as JArray;
                if (tracks == null) return new();
                return tracks
                    .Select(t => (
                        t["artist"]?["name"]?.ToString() ?? "",
                        t["name"]?.ToString() ?? ""))
                    .Where(t => !string.IsNullOrEmpty(t.Item1) && !string.IsNullOrEmpty(t.Item2))
                    .ToList();
            }
            catch { return new(); }
        }

        // ── lrclib.net 歌詞（嘗試最多 5 筆結果） ─────────────────────
        private async Task<string> FetchLyricsAsync(string artist, string title)
        {
            try
            {
                var url = $"https://lrclib.net/api/search" +
                          $"?artist_name={Uri.EscapeDataString(artist)}" +
                          $"&track_name={Uri.EscapeDataString(title)}";
                var resp = await _http.GetAsync(url);
                var json = await resp.Content.ReadAsStringAsync();
                var results = JArray.Parse(json);

                foreach (var r in results.Take(5))
                {
                    // 優先 plainLyrics，沒有才用 syncedLyrics（需去掉時間標記）
                    var plain = r["plainLyrics"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(plain)) return plain;

                    var synced = r["syncedLyrics"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(synced))
                        return Regex.Replace(synced, @"\[\d{2}:\d{2}\.\d+\]\s*", "").Trim();
                }
                return null;
            }
            catch { return null; }
        }

        // ── Embed 建構 ────────────────────────────────────────────────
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
                      .WithFooter($"直接在頻道輸入歌名作答 · 3 分鐘後自動顯示提示 1");
                    break;
                case 1:
                    eb.WithTitle("🎵 猜猜這是哪首歌？")
                      .WithDescription($"```\n{snippet8}\n```")
                      .WithFooter($"已過 {elapsed} 分鐘 · 提示 1：更多歌詞 · 5 分後顯示提示 2");
                    break;
                case 2:
                    eb.WithTitle("🎵 猜猜這是哪首歌？")
                      .WithDescription($"```\n{snippet8}\n```")
                      .AddField("🎤 歌手", state.Artist)
                      .WithFooter($"已過 {elapsed} 分鐘 · 提示 2：歌手名 · 7 分後顯示提示 3");
                    break;
                case 3:
                    eb.WithTitle("🎵 猜猜這是哪首歌？")
                      .WithDescription($"```\n{snippet8}\n```")
                      .AddField("🎤 歌手", state.Artist)
                      .AddField("🎵 歌名", MaskTitle(state.Title))
                      .WithFooter($"已過 {elapsed} 分鐘 · 提示 3：歌名挖空 · 10 分後揭曉答案");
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
            return new EmbedBuilder()
                .WithColor(new Color(0x57F287))
                .WithTitle(header)
                .AddField("🎵 歌曲", state.Title, inline: true)
                .AddField("🎤 歌手", state.Artist, inline: true)
                .Build();
        }

        private static ComponentBuilder BuildNextComp(ulong channelId, string lang, string era)
        {
            return new ComponentBuilder()
                .WithButton("▶️ 繼續下一題", $"lyricsgame_next_{channelId}_{lang}_{era}", ButtonStyle.Success, row: 0)
                .WithButton("⏹️ 結束遊戲", $"lyricsgame_end_{channelId}", ButtonStyle.Secondary, row: 0);
        }

        // ── 工具方法 ──────────────────────────────────────────────────
        private static string ExtractSnippet(List<string> lines, int count)
        {
            if (lines.Count <= count) return string.Join("\n", lines);
            int start = Math.Max(0, lines.Count / 3); // 從 1/3 處開始，避免前奏
            start = Math.Min(start, lines.Count - count);
            return string.Join("\n", lines.Skip(start).Take(count));
        }

        private static string MaskTitle(string title)
        {
            var sb = new StringBuilder();
            bool hasCjk = title.Any(c => c >= 0x4E00 && c <= 0x9FFF);

            if (hasCjk)
            {
                bool mask = false;
                foreach (char c in title)
                {
                    bool isCjk = c >= 0x4E00 && c <= 0x9FFF;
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

        private static bool IsCorrectAnswer(string input, string title)
        {
            static string Norm(string s) =>
                Regex.Replace(s, @"[\s\p{P}　，。！？、…·•]+", "").ToLowerInvariant();
            var ni = Norm(input);
            var nt = Norm(title);
            // 輸入包含歌名，或歌名包含輸入且輸入夠長
            return ni.Contains(nt) || (nt.Contains(ni) && ni.Length >= Math.Max(2, nt.Length / 2));
        }
    }

    public class LyricsGameState
    {
        public ulong ChannelId { get; set; }
        public ulong GameMessageId { get; set; }
        public string Artist { get; set; }
        public string Title { get; set; }
        public List<string> LyricsLines { get; set; }
        public int CurrentHintLevel { get; set; }
        public DateTime StartTime { get; set; }
        public bool IsActive { get; set; }
        public string Lang { get; set; }
        public string Era { get; set; }
        public CancellationTokenSource TimerCts { get; set; }
    }
}
