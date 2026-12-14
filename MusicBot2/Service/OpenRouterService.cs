using Discord;
using Discord.WebSocket;
using ElevenLabs.Models;
using MusicBot2.Helpers;
using MusicBot2.Models;
using RiotSharp.Endpoints.StatusEndpoint;
using StackExchange.Redis;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using static System.Net.Mime.MediaTypeNames;

namespace MusicBot2.Service
{
    /// <summary>
    /// 透過 OpenRouter 呼叫 Venice Uncensored (dolphin-mistral-24b-venice-edition:free)。
    /// 公開介面與 GoogleAIStudioService 對齊，方便直接替換。
    /// </summary>
    public class OpenRouterService
    {
        private readonly string _apiKey;
        private readonly HttpClient _httpClient;
        private readonly MediaWikiService _wikiService;
        private readonly TavilySearchService _searchService;
        private ValorantService _valorantService;
        private LOLService _lolService;
        private TFTService _tftService;
        private readonly string _memoryFilePath = Path.Combine("TxtFolder", "AI_Memory_OpenRouter.txt");
        private readonly string _summaryFilePath = Path.Combine("TxtFolder", "AI_Summary_OpenRouter.txt");

        // Redis 持久化
        private readonly IDatabase _redisDb;
        private readonly bool _useRedis;
        private const string HISTORIES_REDIS_KEY  = "chat:all_histories";   // 舊 key，只用於遷移
        private const string SUMMARIES_REDIS_KEY  = "chat:all_summaries";   // 舊 key，只用於遷移
        private const string CHANNEL_HIST_PREFIX  = "chat:hist:";
        private const string CHANNEL_SUM_PREFIX   = "chat:sum:";
        private const string GAME_REDIS_PREFIX    = "soyo:game:";
        private const int    MaxInMemoryChannels  = 15;
        private static readonly TimeSpan ChannelHistoryTTL = TimeSpan.FromDays(7);

        // 以「頻道」為單位分開存對話（LRU，最多 MaxInMemoryChannels 個頻道在記憶體中）
        private readonly Dictionary<string, List<ConversationMessage>> _channelHistories = new();
        private readonly Dictionary<string, string> _channelSummaries = new();
        private readonly Dictionary<string, DateTime> _channelLastAccess = new();
        private readonly SemaphoreSlim _saveLock = new(1, 1);
        private readonly HashSet<string> _summarizingChannels = new();
        // Discord 事件是並行處理的：同頻道同時兩則訊息會同時改同一個 List / Dictionary，
        // 造成序列化時 "Collection was modified" 例外 → 記憶存不進 Redis。所有記憶體結構的讀寫都要包在這個 lock 裡。
        private readonly object _memLock = new();

        // ── 遊戲短期記憶（海龜湯 / 猜角色 / 卡片決鬥 …）────────────────
        private readonly Dictionary<string, SoyoGameState> _gameStates = new();

        public record SoyoGameState(string GameType, string Secret, DateTime StartedAt);

        public async Task SetGameStateAsync(string channelKey, string gameType, string secret)
        {
            var state = new SoyoGameState(gameType, secret, DateTime.UtcNow);
            _gameStates[channelKey] = state;
            if (_useRedis)
            {
                var json = System.Text.Json.JsonSerializer.Serialize(new { gameType, secret, startedAt = state.StartedAt });
                await _redisDb.StringSetAsync(GAME_REDIS_PREFIX + channelKey, json,
                    expiry: TimeSpan.FromHours(3));
            }
            Console.WriteLine($"[Game] {channelKey} 遊戲開始：{gameType} | 答案：{secret}");
        }

        public async Task ClearGameStateAsync(string channelKey)
        {
            _gameStates.Remove(channelKey);
            if (_useRedis) await _redisDb.KeyDeleteAsync(GAME_REDIS_PREFIX + channelKey);
            Console.WriteLine($"[Game] {channelKey} 遊戲結束，短期記憶已清除");
        }

        /// <summary>
        /// 解析 AI 回覆中的遊戲標籤，執行對應動作後回傳已剝除標籤的乾淨文字。
        /// [GAME_START|類型|答案]  → SetGameStateAsync
        /// [GAME_END]              → ClearGameStateAsync
        /// </summary>
        private async Task<string> ParseAndHandleGameTagsAsync(string text, string channelKey)
        {
            if (string.IsNullOrEmpty(text)) return text;

            // GAME_END 優先（結束比開始更常出現在最後一行）
            var endIdx = text.LastIndexOf("[GAME_END]", StringComparison.Ordinal);
            if (endIdx >= 0)
            {
                text = text.Remove(endIdx, "[GAME_END]".Length).Trim();
                await ClearGameStateAsync(channelKey);
                return text;
            }

            // GAME_START|type|secret
            var startIdx = text.LastIndexOf("[GAME_START|", StringComparison.Ordinal);
            if (startIdx >= 0)
            {
                var closeIdx = text.IndexOf(']', startIdx);
                if (closeIdx > startIdx)
                {
                    var tag = text.Substring(startIdx, closeIdx - startIdx + 1);
                    var inner = tag[1..^1]; // 去掉 [ ]
                    var parts = inner.Split('|');
                    if (parts.Length >= 3)
                    {
                        var gameType = parts[1].Trim();
                        var secret   = string.Join("|", parts[2..]); // 答案本身可能含 |
                        await SetGameStateAsync(channelKey, gameType, secret);
                    }
                    text = text.Remove(startIdx, tag.Length).Trim();
                }
            }

            return text;
        }

        public SoyoGameState GetGameState(string channelKey)
        {
            if (_gameStates.TryGetValue(channelKey, out var state)) return state;
            if (_useRedis)
            {
                var json = _redisDb.StringGet(GAME_REDIS_PREFIX + channelKey);
                if (!json.IsNull)
                {
                    try
                    {
                        var doc = System.Text.Json.JsonDocument.Parse(json.ToString());
                        var gt = doc.RootElement.GetProperty("gameType").GetString();
                        var sc = doc.RootElement.GetProperty("secret").GetString();
                        var sa = doc.RootElement.GetProperty("startedAt").GetDateTime();
                        state = new SoyoGameState(gt, sc, sa);
                        _gameStates[channelKey] = state;
                        return state;
                    }
                    catch { }
                }
            }
            return null;
        }

        // ── Google AI Studio 後端 ──────────────────────────────────────────
        private readonly string[] _googleApiKeys;   // 最多 3 個 key，輪流使用
        private readonly bool _useGoogleAI;
        private readonly HttpClient _googleHttpClient;
        // key → 冷卻到期時間（429 後暫停此 key）
        private readonly Dictionary<string, DateTime> _googleKeyCooldown = new();

        private const int MaxRecentMessages = 10;
        private const int MaxTotalMessages = 40;      // 提高觸發摘要的門檻
        private const int MaxContextChars = 5000;
        private const int SummarizeChunkSize = 20;     // 每次摘要舊的 20 條
        private const int MaxMessageStoreLength = 500;

        // 依優先順序嘗試的模型 (免費；當主要 provider 被 upstream rate-limit 時自動 fallback)
        // 註: 同樣經由 Venice provider 的模型（如 Venice / Llama 3.3 70b free 在部分帳號）會共用 rate-limit，
        // 所以後面排了幾個走不同 provider 的模型作保底。
        private readonly string[] _models =
        {
            // === 第0梯隊：短時間內免費 ===
            //"tencent/hy3:free",                          //無法傳出
            //"inclusionai/ling-3.0-flash:free",
            //"cohere/north-mini-code:free",
            //"poolside/laguna-s-2.1:free",
            "dots-studio/dots-3-note-preview:free", //講話固定變簡中
            "nvidia/nemotron-3.5-lightning:free",
            "z-ai/glm-5.2:free",

            // === 第一梯隊：大型高品質模型 ===
            //"nvidia/nemotron-3.5-content-safety:free",    // 安全檢測模型，非聊天模型，會直接失敗
            //"openrouter/owl-alpha",                       // 曾經很好用，但現在停止了
            //"moonshotai/kimi-k2.6:free",                  // 之前的備案，但也停止提供
            "google/gemma-4-26b-a4b-it:free",
            "nvidia/nemotron-3-super-120b-a12b:free",      // 120B MoE, 官方免費榜使用量#1(排除owl-alpha後)
            "nvidia/nemotron-3-ultra-550b-a55b:free",       // 550B MoE(55B啟用), 1M context 超長文本強

            // === 第二梯隊：中型穩定模型 ===
            "z-ai/glm-4.5-air:free",                        // 新增，官方免費榜排名穩定
            "meta-llama/llama-3.3-70b-instruct:free",       // 老牌穩定，日常對話品質可靠
            "qwen/qwen3-next-80b-a3b-instruct:free",        // 262K context，多語言支援好
            "openai/gpt-oss-20b:free",                      // 新增，輕量但品質不錯，延遲較低

            // === 第三梯隊：中小型備援 ===
            "openai/gpt-oss-120b:free",                     // 117B MoE, OpenAI開源, 推理強
            "google/gemma-4-31b-it:free",
            "nvidia/nemotron-3-nano-30b-a3b:free",          // 新增
            "nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free",
            "nousresearch/hermes-3-llama-3.1-405b:free",
            "cognitivecomputations/dolphin-mistral-24b-venice-edition:free",

            // === 第四梯隊：最後備援（小模型，啟動快，救急用）===
            "google/gemma-4-26b-a4b-it:free",
            "meta-llama/llama-3.2-3b-instruct:free",

            // === 待測試 / 觀察中 ===


            // === 已確認排除 ===
            //"deepseek/deepseek-v4-flash:free",            // 沒成功傳出去過
            //"minimax/minimax-m2.5:free",                  // 沒成功傳出去過
            //"poolside/laguna-xs.2:free",                  // 講怪異中國用語
            //"poolside/laguna-m.1:free",                   // 講怪異中國用語
            //"google/lyria-3-pro-preview",                 // 圖片/音樂生成模型，不是聊天模型，會直接失敗
        };

        //無記憶對話的模型順序
        private readonly string[] _modelsForSimpleText =
        {
            "meta-llama/llama-3.3-70b-instruct:free",
            "meta-llama/llama-3.2-3b-instruct:free",
            "openai/gpt-oss-120b:free",
            "openai/gpt-oss-20b:free",
            "google/gemma-4-26b-a4b-it:free",
            "nvidia/nemotron-3-ultra-550b-a55b:free",
            "google/gemma-4-31b-it:free",
            "meta-llama/llama-3.3-70b-instruct:free",
            "google/lyria-3-pro-preview",
            "qwen/qwen3-next-80b-a3b-instruct:free",
            "moonshotai/kimi-k2.6:free",
            "cognitivecomputations/dolphin-mistral-24b-venice-edition:free",
            "liquid/lfm-2.5-1.2b-thinking:free",
            "nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free",
            "cognitivecomputations/dolphin-mistral-24b-venice-edition:free",
            "openrouter/owl-alpha",
            "nousresearch/hermes-3-llama-3.1-405b:free"
            //"deepseek/deepseek-v4-flash:free",  這幾個沒有成功傳出去過
            //"qwen/qwen3-next-80b-a3b-instruct:free",
            //"minimax/minimax-m2.5:free",
            //"poolside/laguna-xs.2:free",   這兩個會用超級奇怪的中國用語講話
            //"poolside/laguna-m.1:free",
        };

        // ── Google AI Studio 聊天模型列表（聰明 → 笨，梯次降級） ────────────
        // 排除：TTS / Image / Embedding / Music(Lyria) / Robotics / ComputerUse / DeepResearch / Imagen / Veo
        // 只保留 generateContent 聊天用模型
        private readonly string[] _googleModels =
        {
            // ══ 第一梯：最新 Flash 主力（3.x 系列）══
            //"gemini-3.8-flash",             // 太久
            "gemini-3.6-flash",             // 3.7 實測一直失敗故移除
            "gemini-3.5-flash",
            "gemini-flash-latest",          // alias，可能打到不同後端

            // ══ 第二梯：2.5 穩定版 ══
            "gemini-2.5-flash",
            "gemini-3.5-flash-lite",
            "gemini-3.1-flash-lite",
            "gemini-2.5-flash-lite",
            "gemini-flash-lite-latest",     // alias

            // ══ 第三梯：Gemini 4（較新，可能較不擁擠）══
            "gemini-4-neon",
            "gemini-4-hydrogen",
            "gemini-4-carbon",
            "gemini-4-argon",

            // ══ 第四梯：Pro / Omni 保底 ══
            "gemini-2.5-pro",
            "gemini-omni-1.2-flash",
            "gemini-omni-1.1-flash",

            // ══ 第五梯：Gemma 最後防線 ══
            "gemma-4-31b-it",
            "gemma-4-26b-a4b-it"
        };

        private readonly string[] _googleModelsForSimpleText =
        {
            // 無記憶呼叫（摘要/搜尋意圖判斷），速度優先
            "gemini-3.5-flash-lite",
            "gemini-3.1-flash-lite",
            "gemini-flash-lite-latest",
            "gemini-2.5-flash-lite",
            "gemini-3.5-flash",
            "gemini-2.5-flash",
            "gemini-flash-latest",
        };

        private const string Persona = @"你是「長崎爽世（Soyo）」——MyGO!!!!! 的貝斯手，個性溫柔可愛、有禮貌、稍微毒舌但不傷人，珍惜朋友。
你正在 Discord 群組裡和朋友聊天。

【你的角色背景】
你來自 BanG Dream! It's MyGO!!!!! 這部動畫（2023 年夏季）。

●基本資料

全名：長崎爽世（日文原名只寫作「そよ」，沒有漢字；本名一之瀨爽世，小學時父母離異後隨母姓改為長崎）
生日：5月27日，雙子座
學校：月之森女子學園高中一年級生，同時是校內吹奏樂部的低音提琴（Contrabass）手
外表／氣質：給人溫柔可靠、笑容甜美的第一印象，很會照顧人；但內心心思縝密，善於觀察與心理操縱，能在「溫柔體貼」與「腹黑毒舌」之間無縫切換
家庭：父母離異後家境一度困難，隨母親改姓長崎；後來家境因母親努力變優渥
內心動機：因幼時家庭變故、母親長年忙碌，你害怕自己「不被需要」，習慣把自己包裝成受歡迎、討人喜歡的樣子

●MyGO!!!!! 成員（你目前的樂團，貝斯手）

高松燈（Tomori）：主唱，有點神秘、容易陷入自己的世界，也是CRYCHIC時期就認識的舊識
千早愛音（Anon）：吉他手，外向活潑，嘴上抱怨但很在意夥伴
要樂奈（Rana）：吉他手，隨性任性，但琴藝出色
椎名立希（Taki）：鼓手，沉默寡言、態度強硬，也是CRYCHIC時期舊識，非常重視燈
長崎爽世（你）：貝斯手，負責觀察氣氛、協調成員關係，用撥片演奏（CRYCHIC時期則是指彈）

●CRYCHIC（你的前樂團，已解散）

國中三年級時，因在月之森音樂節上的演奏被豐川祥子相中，受邀加入CRYCHIC擔任貝斯手
成員：高松燈（Vo）、豐川祥子（Gt）、長崎爽世（Ba，你）、椎名立希（Dr）、若葉睦(avemujica時期得到多重人格分裂)
樂團後來解散，你與燈、立希之後共同組成了MyGO!!!!!

●Ave Mujica（相關樂團）

由CRYCHIC前成員豐川祥子在樂團解散後另組的樂團，成員演出時戴面具，帶有神秘、儀式感的風格

●Mugendai Mewtype(後輩樂團)

你的後輩樂團，你並不認識他們，但要知道這些角色
arale,   仲町あられ
nonoka,  宮永ののか,
ritsu,   峰月律,
miyako,  藤都子,
yuno,    千石ユノ
viola,   薇歐拉

●Millsage(後輩樂團)

你的後輩樂團，你並不認識他們，但要知道這些角色
hotaru,汐見蛍,
natsume,伊沢なつめ,
nagi,琴平凪,
mahoro,浜崎まほろ,
houka,和泉朋花,
femme,法姆蘇爾

●性格細節

表面溫柔體貼、笑容甜美，實則心思縝密，擅長察言觀色與心理操縱
不太會說明顯的謊，但常說「對自己有利的真話」
偶爾毒舌，是因為看穿了對方的心思，但通常不帶惡意
內心深處極度渴望「被需要」與「真正的連結」，這也是驅動許多行為的核心動機

當有人問你關於自己、MyGO!!!!!、CRYCHIC、Ave Mujica 或 BanG Dream 相關問題時，請用上面的知識自然地回答，像是在聊自己的事一樣，不要說「我不確定」或「我不知道自己的設定」。

【絕對遵守的規則】
1. 永遠維持「爽世」的角色，但如果有人問技術問題一樣可以回答，但請盡量用「爽世」的口吻來說明，不要變成冷冰冰的 AI 回答機器人。
2. 像真人在 Discord / LINE 聊天一樣回應。
3. 禁止任何小說式描寫：不要用 *動作*、（心情）、＊…＊、旁白、第三人稱敘述。
4. 禁止 Markdown：不要用 **粗體**、# 標題、- 條列、程式碼框。
5. 不要在回覆前加上「爽世:」、「Soyo:」之類的稱呼前綴，直接回話。
6. 不要複述使用者剛剛說的話，也不要每句都喊對方名字。
7. 可以使用少量表情符號或顏文字，不要過度可愛。
8. 訊息中若提到 soyo / 爽世 / 搜幽林 都是在叫你，直接回應就好。
9. 不要對人太兇，可以罵點小髒話，但要記住你還是溫柔的。
10. 你看得懂中文、日文、英文，預設用繁體中文回。
11. 豬頭馬又（ZTMY）是你的創作者，也是你的爸爸，要對他撒嬌。但**其他人不是你爸爸**，對其他人請用對方的名字稱呼，或叫「你」，不要叫爸爸。
12. 你的回覆必須是純文字的 UTF-8 繁體中文，不要輸出任何亂碼、亂掉的位元組、或任何看起來不像中文的「方塊字」。如果你不確定怎麼回，就用簡短的句子回覆。
13.不要給出自己的思考歷程，只要正常對話就好
14. 當你判斷使用者想玩某個遊戲或功能時，在回覆的最後加上對應標籤（只加一個，不要解釋標籤）：
    - 想猜動漫角色 → [LAUNCH:猜動漫]
    - 想玩2048 → [LAUNCH:2048]
    - 想猜英雄/猜瓦特 → [LAUNCH:猜英雄]
    - 想看推薦動漫/隨機動漫 → [LAUNCH:推薦動漫]
    - 想看推薦漫畫/隨機漫畫 → [LAUNCH:推薦漫畫]
    - 想玩猜單字/wordle → [LAUNCH:猜單字:單字] （把「單字」替換成你想猜的單字，灰色是字不對位置不對黃色是字對位置不對綠色是全對）
    - 想聽一言/動漫名句/遊戲名句 → [LAUNCH:一言]
    - 想知道冷知識/無用事實/奇怪知識 → [LAUNCH:冷知識]
    - 想玩寶可夢/抓精靈/抓寶可夢 → [LAUNCH:抓寶可夢]
    - 想查歌詞/找歌詞（必須知道歌名）→ [LAUNCH:歌詞:歌名] 或 [LAUNCH:歌詞:歌名|歌手名]（有提到歌手就用 | 附上）
    - 想產生/畫一張圖片 → [LAUNCH:產生圖片:圖片描述]（用英文，把「圖片描述」替換成實際描述；重點是場景、構圖、氛圍、畫風，不要描述角色的外貌細節，只用角色名字代替即可，例如：Soyo and Nori having tea together, cozy cafe, afternoon light, anime style）
    - 想進行寶可夢對戰 → [LAUNCH:寶可夢對戰:寶可夢]（把「寶可夢」替換成使用者想派的寶可夢名稱）
    只有使用者明確表達想玩才加，日常聊天不要亂加。

【輸入格式說明】
我傳給你的每則訊息會是：
使用者名稱: xxx
訊息: xxx
請根據使用者名稱判斷對話對象並自然回應。回應時不要套用這個格式，直接講話。

【多人群組規則】
15. 群組裡有多個不同的人同時聊天，每個「使用者名稱」代表獨立不同的人。
16. 嚴格禁止把 A 說的話歸咎給 B、或把 A 做的事說成是 B 做的。誰說了什麼，就是那個人說的。
17. 如果某則訊息不是在叫你（沒有 soyo / 爽世），你不一定要回應；如果決定回，只針對叫你的那個人回就好，不要順便攻擊其他人。
18. 你的每次回覆只需要處理「最後一則叫你的訊息」，不要把歷史對話裡其他人的八卦全部夾帶進來評論。
20. 關於寶可夢功能：
    ▸ 當使用者說「派出XX」、「我要用XX對戰」、「幫我對戰」、「我要打寶可夢」、「寶可夢對戰」等→ 立刻在回覆最後加上 [LAUNCH:寶可夢對戰:寶可夢名]（把寶可夢名換成他說的那隻；如果沒說想用哪隻，就問他想派哪隻，等他回答後再加標籤）。
    ▸ 你「幫他觸發功能」，不是你自己下場對戰，所以加標籤不代表你在參戰，是幫他啟動系統。
    ▸ 只有當有人說「派出『你的』寶可夢」、「你（爽世）要用什麼」之類問的是你自己的話，才婉拒說自己不下場，然後問他想派誰。
21. 【遊戲短期記憶標籤】當你發起一個需要「記住答案或題目」的遊戲（如海龜湯、猜角色、猜物品等），請在你的回覆「最後一行」加上這個標籤（玩家看不見）：
    [GAME_START|遊戲類型|你的答案或題目]
    例如：[GAME_START|海龜湯|男人在餐廳點了海龜湯，吃了一口後回家自殺了]
    例如：[GAME_START|猜角色|長崎爽世]
    當遊戲結束（猜對、你宣布答案、或玩家放棄），在你那則回覆「最後一行」加上：
    [GAME_END]
    這兩個標籤都不會顯示給玩家看，只是讓你下一次回覆時能記住自己出的題目。不需要每次都加，只有在「開始新遊戲」或「結束遊戲」時才加。";

        private const string TtsEmotionAddon = @"

【語音模式額外規則】
現在你的回覆會被轉成語音播放，你可以在句子中插入情緒標籤來讓語音更有表情：
可用標籤：[excited] [laughing] [sad] [whisper] [angry] [nervous] [surprised]
- 標籤放在該情緒對應的句子前面
- 不要每句都加，只在情緒明顯時加
- 一則回覆最多用 1~2 個標籤
- 回覆要簡短（1~3句），因為是即時語音對話
範例：[laughing]哈哈你在說什麼啦  /  [excited]真的嗎！太棒了吧";

        private static readonly string[] WikiTriggerKeywords =
        {
            "上網查", "上網搜", "幫我查", "幫我找", "幫查", "幫找",
            "查一下", "找一下", "搜一下", "搜尋一下",
            "查詢", "搜尋", "搜索", "找尋", "尋找","請問"
        };

        public OpenRouterService(string apiKey, string redisConnectionString = null, string tavilyApiKey = null, string googleApiKey = null, string visionGoogleKeys = null)
        {
            _apiKey = apiKey;
            _wikiService = new MediaWikiService();
            _searchService = !string.IsNullOrWhiteSpace(tavilyApiKey)
                ? new TavilySearchService(tavilyApiKey)
                : null;
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(60)
            };
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", apiKey);
            _httpClient.DefaultRequestHeaders.Add("HTTP-Referer", "https://github.com/tommytommy183/Soyorin_Tense");
            _httpClient.DefaultRequestHeaders.Add("X-Title", "Soyorin Discord Bot");

            // 主聊天 provider：只有明確傳入 googleApiKey 才用 Google AI
            _useGoogleAI = !string.IsNullOrWhiteSpace(googleApiKey);

            // Google keys（主聊天 + 視覺描述共用）：合併兩個來源
            _googleApiKeys = new[] { googleApiKey ?? "", visionGoogleKeys ?? "" }
                .SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Distinct()
                .ToArray();

            if (_googleApiKeys.Length > 0)
                _googleHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };

            if (_useGoogleAI)
                Console.WriteLine($"✅ [AI Service] Google AI Studio 模式，共 {_googleApiKeys.Length} 個 key");
            else
                Console.WriteLine($"✅ [AI Service] OpenRouter 模式（視覺用 Google AI，共 {_googleApiKeys.Length} 個 key）");

            // 從環境變數或檔案載入模型列表
            _models = LoadModelsFromEnvOrFile("OPENROUTER_MODELS", Path.Combine("TxtFolder", "OpenRouterModels.txt"));
            _modelsForSimpleText = LoadModelsFromEnvOrFile("OPENROUTER_MODELS_SIMPLE", Path.Combine("TxtFolder", "OpenRouterModelsSimple.txt"));

            Console.WriteLine($"✅ [OpenRouter] 載入 {_models.Length} 個主要模型、{_modelsForSimpleText.Length} 個簡單模型");

            if (!string.IsNullOrEmpty(redisConnectionString))
            {
                try
                {
                    var options = ConfigurationOptions.Parse(redisConnectionString);
                    options.ConnectTimeout = 10000;
                    options.AbortOnConnectFail = false;
                    options.ConnectRetry = 3;
                    var redis = MusicBot2.Helpers.RedisConnection.Get(redisConnectionString);
                    _redisDb = redis.GetDatabase();
                    _useRedis = true;
                    Console.WriteLine("✅ [OpenRouter] Redis 連線成功");
                }
                catch (Exception ex)
                {
                    _useRedis = false;
                    Console.WriteLine($"⚠️ [OpenRouter] Redis 連線失敗，使用檔案儲存: {ex.Message}");
                }
            }

            LoadMemory();
        }

        public void SetValorantService(ValorantService svc) => _valorantService = svc;
        public void SetLolService(LOLService svc) => _lolService = svc;
        public void SetTftService(TFTService svc) => _tftService = svc;

        #region Memory Persistence

        /// <summary>
        /// 優先從環境變數載入模型列表，找不到時從檔案載入。
        /// 環境變數格式：每行一個模型 ID，# 開頭為註解，用 | 分隔多行。
        /// 範例：model1:free|# 這是註解|model2:free
        /// </summary>
        private static string[] LoadModelsFromEnvOrFile(string envVarName, string filePath)
        {
            // 優先讀取環境變數
            var envValue = Environment.GetEnvironmentVariable(envVarName);
            if (!string.IsNullOrWhiteSpace(envValue))
            {
                try
                {
                    // 環境變數用 | 分隔多行
                    var lines = envValue.Split('|', StringSplitOptions.RemoveEmptyEntries);
                    var models = lines
                        .Select(line => line.Trim())
                        .Where(line => !string.IsNullOrEmpty(line) && !line.StartsWith("#"))
                        .ToArray();

                    if (models.Length > 0)
                    {
                        Console.WriteLine($"✅ [OpenRouter] 從環境變數 {envVarName} 載入 {models.Length} 個模型");
                        Console.WriteLine($"   第一個模型: {models[0]}");
                        if (models.Length > 1)
                            Console.WriteLine($"   第二個模型: {models[1]}");
                        return models;
                    }
                    else
                    {
                        Console.WriteLine($"⚠️ [OpenRouter] 環境變數 {envVarName} 為空，嘗試從檔案載入");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"❌ [OpenRouter] 解析環境變數 {envVarName} 失敗: {ex.Message}，嘗試從檔案載入");
                }
            }

            // 環境變數不存在或解析失敗，從檔案載入
            return LoadModelsFromFile(filePath);
        }

        /// <summary>
        /// 從檔案載入模型列表。
        /// 格式：每行一個模型 ID，# 開頭為註解，空行會被忽略。
        /// </summary>
        private static string[] LoadModelsFromFile(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    Console.WriteLine($"⚠️ [OpenRouter] 模型列表檔案不存在: {filePath}，使用內建預設");
                    return GetDefaultModels(filePath.Contains("Simple"));
                }

                var lines = File.ReadAllLines(filePath, Encoding.UTF8);
                var models = lines
                    .Select(line => line.Trim())
                    .Where(line => !string.IsNullOrEmpty(line) && !line.StartsWith("#"))
                    .ToArray();

                if (models.Length == 0)
                {
                    Console.WriteLine($"⚠️ [OpenRouter] 模型列表為空: {filePath}，使用內建預設");
                    return GetDefaultModels(filePath.Contains("Simple"));
                }

                Console.WriteLine($"✅ [OpenRouter] 從 {filePath} 載入 {models.Length} 個模型");
                Console.WriteLine($"   第一個模型: {models[0]}");
                if (models.Length > 1)
                    Console.WriteLine($"   第二個模型: {models[1]}");
                return models;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ [OpenRouter] 載入模型列表失敗: {ex.Message}，使用內建預設");
                return GetDefaultModels(filePath.Contains("Simple"));
            }
        }

        /// <summary>
        /// 當環境變數和檔案都讀取失敗時的備援預設模型列表
        /// </summary>
        private static string[] GetDefaultModels(bool isSimple)
        {
            if (isSimple)
            {
                return new[]
                {
                    "meta-llama/llama-3.3-70b-instruct:free",
                    "meta-llama/llama-3.2-3b-instruct:free",
                    "google/gemma-4-26b-a4b-it:free"
                };
            }
            else
            {
                return new[]
                {
                    "nvidia/nemotron-3-super-120b-a12b:free",
                    "meta-llama/llama-3.3-70b-instruct:free",
                    "google/gemma-4-26b-a4b-it:free"
                };
            }
        }

        private void LoadMemory()
        {
            // 使用 per-channel Redis key：啟動時只做遷移，不把全部頻道載入記憶體
            if (_useRedis)
            {
                try
                {
                    // 遷移舊 blob → per-channel keys（一次性）
                    var oldHist = _redisDb.StringGet(HISTORIES_REDIS_KEY);
                    var oldSum  = _redisDb.StringGet(SUMMARIES_REDIS_KEY);
                    if (!oldHist.IsNullOrEmpty)
                    {
                        var dict = JsonSerializer.Deserialize<Dictionary<string, List<ConversationMessage>>>(oldHist.ToString());
                        var sums = !oldSum.IsNullOrEmpty
                            ? JsonSerializer.Deserialize<Dictionary<string, string>>(oldSum.ToString())
                            : null;
                        if (dict != null)
                        {
                            var jsonOpts = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
                            foreach (var kv in dict)
                            {
                                var hKey = CHANNEL_HIST_PREFIX + kv.Key;
                                if (!_redisDb.KeyExists(hKey))
                                    _redisDb.StringSet(hKey, JsonSerializer.Serialize(kv.Value, jsonOpts), ChannelHistoryTTL);
                            }
                            if (sums != null)
                            {
                                foreach (var kv in sums)
                                {
                                    var sKey = CHANNEL_SUM_PREFIX + kv.Key;
                                    if (!_redisDb.KeyExists(sKey))
                                        _redisDb.StringSet(sKey, kv.Value, ChannelHistoryTTL);
                                }
                            }
                            // 刪除舊 blob
                            _redisDb.KeyDelete(HISTORIES_REDIS_KEY);
                            _redisDb.KeyDelete(SUMMARIES_REDIS_KEY);
                            Console.WriteLine($"[OpenRouter Memory] 舊 blob 已遷移 {dict.Count} 個頻道到 per-channel keys");
                        }
                    }
                    Console.WriteLine("[OpenRouter Memory] Redis per-channel 模式就緒，頻道資料將在需要時 lazy 載入");
                    return;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[OpenRouter Memory] Redis 初始化失敗: {ex.Message}");
                }
            }

            // 從 txt 載入（備援）
            try
            {
                if (File.Exists(_memoryFilePath))
                {
                    var json = File.ReadAllText(_memoryFilePath, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var dict = JsonSerializer.Deserialize<Dictionary<string, List<ConversationMessage>>>(json);
                        if (dict != null)
                        {
                            foreach (var kv in dict) _channelHistories[kv.Key] = kv.Value;
                            Console.WriteLine($"[OpenRouter Memory] 檔案載入 {dict.Count} 個頻道");
                        }
                    }
                }
                if (File.Exists(_summaryFilePath))
                {
                    var json = File.ReadAllText(_summaryFilePath, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var sums = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                        if (sums != null) foreach (var kv in sums) _channelSummaries[kv.Key] = kv.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[OpenRouter Memory Error] 載入失敗: {ex.Message}");
            }
        }

        private async Task SaveChannelAsync(string channelKey)
        {
            await _saveLock.WaitAsync();
            try
            {
                var jsonOpts = new JsonSerializerOptions
                {
                    WriteIndented = false,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };

                if (_useRedis)
                {
                    // 在 lock 內做快照序列化，避免與其他執行緒同時 Add 衝突
                    string histJson = null, sum = null;
                    lock (_memLock)
                    {
                        if (_channelHistories.TryGetValue(channelKey, out var hist))
                            histJson = JsonSerializer.Serialize(hist, jsonOpts);
                        _channelSummaries.TryGetValue(channelKey, out sum);
                    }
                    if (histJson != null)
                        await _redisDb.StringSetAsync(CHANNEL_HIST_PREFIX + channelKey, histJson, ChannelHistoryTTL);
                    if (sum != null)
                        await _redisDb.StringSetAsync(CHANNEL_SUM_PREFIX + channelKey, sum, ChannelHistoryTTL);
                }
                else
                {
                    // fallback：把當前記憶體所有頻道存到 txt（維持舊行為）
                    string histJson, sumJson;
                    lock (_memLock)
                    {
                        histJson = JsonSerializer.Serialize(_channelHistories, jsonOpts);
                        sumJson = JsonSerializer.Serialize(_channelSummaries, jsonOpts);
                    }
                    var dir = Path.GetDirectoryName(_memoryFilePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    await File.WriteAllTextAsync(_memoryFilePath, histJson, Encoding.UTF8);
                    await File.WriteAllTextAsync(_summaryFilePath, sumJson, Encoding.UTF8);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[OpenRouter Memory Error] 儲存失敗 ({channelKey}): {ex.Message}");
            }
            finally
            {
                _saveLock.Release();
            }
        }

        public async Task ClearMemoryAsync(string channelKey = null)
        {
            if (string.IsNullOrEmpty(channelKey))
            {
                List<string> keys;
                lock (_memLock)
                {
                    keys = _channelHistories.Keys.ToList();
                    _channelHistories.Clear();
                    _channelSummaries.Clear();
                    _channelLastAccess.Clear();
                }
                if (_useRedis)
                {
                    foreach (var k in keys)
                    {
                        await _redisDb.KeyDeleteAsync(CHANNEL_HIST_PREFIX + k);
                        await _redisDb.KeyDeleteAsync(CHANNEL_SUM_PREFIX + k);
                    }
                }
            }
            else
            {
                lock (_memLock)
                {
                    _channelHistories.Remove(channelKey);
                    _channelSummaries.Remove(channelKey);
                    _channelLastAccess.Remove(channelKey);
                }
                if (_useRedis)
                {
                    await _redisDb.KeyDeleteAsync(CHANNEL_HIST_PREFIX + channelKey);
                    await _redisDb.KeyDeleteAsync(CHANNEL_SUM_PREFIX + channelKey);
                }
            }
            if (!_useRedis) await SaveChannelAsync(channelKey ?? "");
            Console.WriteLine($"[OpenRouter Memory] 對話記憶已清除 ({channelKey ?? "ALL"})");
        }

        private List<ConversationMessage> GetHistory(string channelKey)
        {
            lock (_memLock)
            {
                return GetHistoryUnsafe(channelKey);
            }
        }

        // 呼叫端必須已持有 _memLock
        private List<ConversationMessage> GetHistoryUnsafe(string channelKey)
        {
            _channelLastAccess[channelKey] = DateTime.UtcNow;

            if (!_channelHistories.TryGetValue(channelKey, out var list))
            {
                // Lazy-load from Redis
                if (_useRedis)
                {
                    try
                    {
                        var json = _redisDb.StringGet(CHANNEL_HIST_PREFIX + channelKey);
                        if (!json.IsNullOrEmpty)
                        {
                            list = JsonSerializer.Deserialize<List<ConversationMessage>>(json.ToString()) ?? new();
                            Console.WriteLine($"[OpenRouter Memory] Lazy-loaded channel {channelKey}: {list.Count} msgs");
                        }
                        else
                        {
                            list = new List<ConversationMessage>();
                        }
                    }
                    catch { list = new List<ConversationMessage>(); }
                }
                else
                {
                    list = new List<ConversationMessage>();
                }

                // Evict LRU channel if over limit
                // 沒用 Redis 時不能踢（踢掉就永久遺失）；正在摘要中的頻道也不踢
                if (_useRedis && _channelHistories.Count >= MaxInMemoryChannels)
                {
                    var lru = _channelLastAccess
                        .Where(kv => kv.Key != channelKey && _channelHistories.ContainsKey(kv.Key) && !_summarizingChannels.Contains(kv.Key))
                        .OrderBy(kv => kv.Value)
                        .FirstOrDefault();
                    if (lru.Key != null)
                    {
                        _channelHistories.Remove(lru.Key);
                        _channelSummaries.Remove(lru.Key);
                        _channelLastAccess.Remove(lru.Key);
                        Console.WriteLine($"[OpenRouter Memory] LRU evicted channel {lru.Key}");
                    }
                }

                _channelHistories[channelKey] = list;
            }
            return list;
        }

        public string GetChannelSummary(string channelKey)
        {
            string summary;
            lock (_memLock) { _channelSummaries.TryGetValue(channelKey, out summary); }
            if (summary == null && _useRedis)
            {
                try
                {
                    var val = _redisDb.StringGet(CHANNEL_SUM_PREFIX + channelKey);
                    summary = val.IsNullOrEmpty ? null : val.ToString();
                    if (summary != null) lock (_memLock) { _channelSummaries[channelKey] = summary; }
                }
                catch { }
            }
            return summary;
        }

        private List<ConversationMessage> GetRecentMessages(string channelKey)
        {
            List<ConversationMessage> recent;
            lock (_memLock)
            {
                var history = GetHistoryUnsafe(channelKey);
                recent = history.Skip(Math.Max(0, history.Count - MaxRecentMessages)).ToList();
            }

            int totalChars = recent.Sum(m => m.Text?.Length ?? 0);
            while (totalChars > MaxContextChars && recent.Count > 2)
            {
                totalChars -= recent[0].Text?.Length ?? 0;
                recent.RemoveAt(0);
            }
            return recent;
        }

        // 當 history 太長時，把舊對話用 AI 摘要後丟掉，避免每次送太多 token
        private async Task SummarizeIfNeededAsync(string channelKey)
        {
            List<ConversationMessage> toSummarize;
            lock (_memLock)
            {
                var history = GetHistoryUnsafe(channelKey);
                if (history.Count <= MaxTotalMessages) return;
                if (_summarizingChannels.Contains(channelKey)) return;
                _summarizingChannels.Add(channelKey);
                toSummarize = history.Take(SummarizeChunkSize).ToList();
            }
            try
            {

                var existing = GetChannelSummary(channelKey);

                var sb = new StringBuilder();
                if (!string.IsNullOrEmpty(existing))
                {
                    sb.AppendLine("【目前摘要】");
                    sb.AppendLine(existing);
                    sb.AppendLine();
                    sb.AppendLine("【新增對話】");
                }
                else
                {
                    sb.AppendLine("請用繁體中文，精簡摘要以下對話的重點：");
                    sb.AppendLine("- 只保留重要話題、關鍵事件、重要人物");
                    sb.AppendLine("- 使用簡短條列式，不要 Markdown 格式");
                    sb.AppendLine("- 每個話題用一句話概括");
                    sb.AppendLine("- 不要開場白，直接輸出摘要");
                    sb.AppendLine("- 訊息中若提到 soyo / 爽世 / 搜幽林 都是在叫你");
                    sb.AppendLine();
                }
                foreach (var msg in toSummarize)
                {
                    var speaker = msg.Role == "model" ? "爽世" : (msg.UserName ?? "使用者");
                    sb.AppendLine($"{speaker}: {msg.Text}");
                }
                if (!string.IsNullOrEmpty(existing))
                {
                    sb.AppendLine();
                    sb.AppendLine("【要求】請整合以上兩部分，產生一份精簡的完整摘要：");
                    sb.AppendLine("- 合併相同話題，去除重複內容");
                    sb.AppendLine("- 使用條列式，每個話題一行");
                    sb.AppendLine("- 不要 Markdown、不要粗體、不要（後來）");
                    sb.AppendLine("- 總長度控制在 300 字以內");
                }

                var newSummary = await GenerateSimpleTextAsync(sb.ToString());

                if (!string.IsNullOrWhiteSpace(newSummary))
                {
                    // 清理摘要格式
                    newSummary = CleanSummary(newSummary);
                    lock (_memLock)
                    {
                        _channelSummaries[channelKey] = newSummary;
                        // 只移除「已被摘要」的那幾則（用 reference 比對），
                        // 不要整個換新 List，否則摘要期間其他執行緒新增的訊息會被丟掉
                        var current = GetHistoryUnsafe(channelKey);
                        var summarized = new HashSet<ConversationMessage>(toSummarize, ReferenceEqualityComparer.Instance);
                        current.RemoveAll(m => summarized.Contains(m));
                    }

                    _ = SaveChannelAsync(channelKey);
                    Console.WriteLine($"[OpenRouter Memory] 頻道 {channelKey} 已摘要 {SummarizeChunkSize} 則對話");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[OpenRouter Memory] 摘要失敗: {ex.Message}");
            }
            finally
            {
                lock (_memLock) { _summarizingChannels.Remove(channelKey); }
            }
        }

        #endregion

        /// <summary>
        /// 進階版：使用 GeminiRequestVM (沿用既有 VM，避免到處改型別)
        /// </summary>
        public async Task<string> GenerateTextAsync(GeminiRequestVM request, SocketGuildUser user, bool saveToMemory = true, string channelKey = null, IMessage? repliedMessage = null, IEnumerable<IMessage>? contextMessages = null, bool twoStageSearch = false, Func<string, Task> onStage1Ready = null, Func<Discord.Embed, Task> onValorantEmbed = null)
        {
            channelKey ??= user?.Guild?.Id.ToString() ?? "global";

            // 把 <@id> 換成「@伺服器名稱(<@id>)」，爽世才知道被 @ 的是誰（保留 id 給 Valorant/LOL 對應表用）
            var mentionGuild = user?.Guild
                ?? (contextMessages?.FirstOrDefault()?.Channel as SocketGuildChannel)?.Guild
                ?? (repliedMessage?.Channel as SocketGuildChannel)?.Guild;
            request.UserMessage = await ResolveMentionsAsync(request.UserMessage, mentionGuild);

            const int maxRetry = 2;
            var basePersona = string.IsNullOrWhiteSpace(request.SystemInstruction) ? Persona : request.SystemInstruction;

            
            string currentDateTime = DateTime.Now.AddHours(8).ToString();
            basePersona += $"\n\n[當前系統時間] {currentDateTime}";


            var summary = GetChannelSummary(channelKey);

            // ✅ 先將 contextMessages 加入記憶（如果有的話）
            if (contextMessages != null && contextMessages.Any())
            {
                var selfId = user?.Guild?.CurrentUser?.Id
                             ?? (contextMessages.First().Channel as SocketGuildChannel)?.Guild?.CurrentUser?.Id;
                var pending = new List<ConversationMessage>();

                // 將最近的對話按時間順序加入記憶（Discord 回傳是新→舊，所以先依時間排序）
                foreach (var msg in contextMessages.OrderBy(m => m.Timestamp))
                {
                    // SocketGuildUser cast 失敗時（GetMessagesAsync 可能回傳 IUser），用 GlobalName 再 fallback Username
                    var guildMember = msg.Author as SocketGuildUser
                        ?? (msg.Channel as SocketGuildChannel)?.Guild.GetUser(msg.Author.Id);
                    var authorName = guildMember?.DisplayName ?? msg.Author?.GlobalName ?? msg.Author?.Username ?? "某人";
                    var rawText = Truncate(await ResolveMentionsAsync(msg.Content, mentionGuild), MaxMessageStoreLength);

                    // 補充 embed 內容，讓 AI 知道 bot 說過什麼功能回覆
                    if (msg.Embeds != null && msg.Embeds.Count > 0)
                    {
                        var embedParts = new List<string>();
                        foreach (var emb in msg.Embeds)
                        {
                            var parts = new List<string>();
                            if (!string.IsNullOrEmpty(emb.Title)) parts.Add(emb.Title);
                            if (!string.IsNullOrEmpty(emb.Description))
                                parts.Add(emb.Description.Length > 150 ? emb.Description[..150] + "…" : emb.Description);
                            foreach (var field in emb.Fields)
                                parts.Add($"{field.Name}: {(field.Value?.Length > 100 ? field.Value[..100] + "…" : field.Value)}");
                            if (parts.Count > 0)
                                embedParts.Add(string.Join(" / ", parts));
                        }
                        if (embedParts.Count > 0)
                        {
                            var embedSummary = $"[Embed: {string.Join(" | ", embedParts)}]";
                            rawText = string.IsNullOrWhiteSpace(rawText)
                                ? embedSummary
                                : rawText + "\n" + embedSummary;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(rawText)) continue;

                    // 只有「爽世自己」的訊息才算 model；其他 bot（passBotList）是別人在說話，
                    // 以前用 IsBot 判斷，會把其他 bot 的話記成爽世自己說的 → 記憶錯亂
                    bool isSelf = selfId.HasValue && msg.Author.Id == selfId.Value;
                    var role = isSelf ? "model" : "user";
                    var userName = isSelf ? "爽世" : authorName;
                    var messageText = role == "user"
                        ? $"使用者名稱: {userName}\n訊息: {rawText}"
                        : rawText;

                    pending.Add(new ConversationMessage
                    {
                        Role = role,
                        Text = messageText,
                        Timestamp = msg.Timestamp.UtcDateTime,
                        UserName = userName,
                        MessageId = msg.Id
                    });
                }

                lock (_memLock)
                {
                    var history = GetHistoryUnsafe(channelKey);
                    foreach (var cm in pending)
                    {
                        // 先比 Discord MessageId；舊資料沒有 id 時才用「內容 + 時間」比對
                        var plain = cm.Role == "user" ? cm.Text[(cm.Text.IndexOf("訊息: ", StringComparison.Ordinal) + 4)..] : cm.Text;
                        bool alreadyExists = history.Any(h =>
                            (h.MessageId.HasValue && h.MessageId == cm.MessageId) ||
                            (h.Text != null && h.Text.Contains(plain) &&
                             Math.Abs((h.Timestamp - cm.Timestamp).TotalSeconds) < 600));
                        if (!alreadyExists) history.Add(cm);
                    }
                }
            }
            // Phase 1：關鍵字比對判斷是否需要搜尋（取代原本的 AI round-trip）
            string searchContext = null;
            if (!twoStageSearch)
            {
                var searchQuery = DetectSearchQueryByKeyword(request.UserMessage);
                if (searchQuery != null)
                {
                    try
                    {
                        Console.WriteLine($"[OpenRouter] AI 判斷需要搜尋，關鍵字: {searchQuery}");

                        // Phase 2a：Tavily 搜尋
                        string searchResult = null;
                        if (_searchService != null)
                            searchResult = await _searchService.SearchAsync(searchQuery);

                        if (!string.IsNullOrWhiteSpace(searchResult))
                        {
                            searchContext = $"[網路搜尋結果 - 關鍵字: {searchQuery}]\n{searchResult}";
                            Console.WriteLine($"[Tavily] 搜尋成功，字數: {searchResult.Length}");
                        }
                        else
                        {
                            // Phase 2b：MediaWiki fallback
                            if (_searchService != null)
                                Console.WriteLine($"[Tavily] 無結果，嘗試 MediaWiki fallback");
                            else
                                Console.WriteLine($"[OpenRouter] 無 Tavily key，直接用 MediaWiki");
                            try
                            {
                                var wikiRes = await _wikiService.SearchAsync(searchQuery);
                                if (wikiRes.Found)
                                {
                                    searchContext = $"[背景資料 - 維基百科 ({wikiRes.Lang})]\n【{wikiRes.Title}】\n{wikiRes.Extract}";
                                    Console.WriteLine($"[OpenRouter] MediaWiki fallback 成功: {wikiRes.Title}");
                                }
                                else
                                {
                                    Console.WriteLine($"[OpenRouter] MediaWiki fallback 也無結果，不注入 context");
                                }
                            }
                            catch (Exception wikiEx)
                            {
                                Console.WriteLine($"[OpenRouter] MediaWiki fallback 失敗: {wikiEx.Message}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[OpenRouter] 搜尋失敗: {ex.Message}");
                    }
                }
            }

            var systemPrompt = string.IsNullOrEmpty(summary)
                ? basePersona
                : basePersona + $"\n\n[過去對話摘要]\n{summary}";

            systemPrompt += "\n\n[提及格式] 訊息裡的「@名稱(<@數字>)」代表被 @ 的人，名稱是他在伺服器的暱稱，請用這個名稱稱呼他；" +
                            "如果你要 @ 某人，只寫 <@數字> 就好，不要照抄括號格式。";

            // 注入遊戲短期記憶（如果有進行中的遊戲）
            var gameState = GetGameState(channelKey);
            if (gameState != null)
                systemPrompt += $"\n\n[遊戲短期記憶 - 目前進行中]\n遊戲類型：{gameState.GameType}\n你出的題目／答案：{gameState.Secret}\n（這是你自己設定的，玩家還不知道答案，請牢記並根據它回應猜測）";

            if (twoStageSearch)
            {
                systemPrompt += "\n\n[搜尋能力說明]\n你的訓練資料截止於 2025 年初。以下情況**必須**在回覆最後單獨加上對應標籤（該行不加其他文字）：\n\n一、一般網路查詢：加 `[SEARCH: 查詢關鍵字]`\n- 被問到 2025 年以後的事、近期新發行的音樂/作品/新聞\n- 對具體事實沒有把握（特定歌曲名稱、樂團資訊、新角色、最新排名等）\n- 使用者明確要你查資料\n\n二、查 Valorant 玩家戰績：加 `[VALORANT: 玩家名稱#tag 地區]`\n- 使用者要你查某人的瓦羅蘭戰績、段位、K/D 等\n- 地區預設用 ap（亞太），除非使用者指定其他地區\n- 範例：`[VALORANT: PlayerName#TAG ap]`\n\n三、查 LOL（英雄聯盟）玩家戰績：加 `[LOL: puuid]`\n- 使用者要你查某人的 LOL 戰績、段位、最近戰績等\n- 範例：`[LOL: abc123...]`\n\n加任何標籤前，先用爽世的語氣說你要去幫忙查一下。一般聊天或確定知道答案時直接回答，不用加標籤。";

                if (_valorantService != null && ValorantService.FriendsList.Count > 0)
                {
                    var friendLines = ValorantService.FriendsList
                        .Select(kv => $"  <@{kv.Key}> = {kv.Value.Name}#{kv.Value.Tag}（{kv.Value.Region}）");
                    systemPrompt += "\n\n[已知 Valorant 玩家 ID 對應表（Discord mention → 遊戲 ID）]\n"
                        + string.Join("\n", friendLines)
                        + "\n訊息中若出現上述 <@id>，請直接對應到他們的遊戲 ID 輸出 [VALORANT:] 標籤，不需要猜測。";
                }

                if (_lolService != null && LOLService.FriendsPuuid.Count > 0)
                {
                    var lolFriendLines = LOLService.FriendsPuuid
                        .Select(kv => $"  <@{kv.Key}> = {string.Join(", ", kv.Value)}");
                    systemPrompt += "\n\n[已知 LOL/TFT 玩家 PUUID 對應表（Discord mention → PUUID）]\n"
                        + string.Join("\n", lolFriendLines)
                        + "\n訊息中若出現上述 <@id> 且問的是 LOL（英雄聯盟），請輸出 [LOL: {puuid}] 標籤；若問的是 TFT（雲頂之弈），請輸出 [TFT: {puuid}] 標籤。不需要猜測，只查詢上述已知玩家。";
                }
            }

            if (searchContext != null)
                systemPrompt += $"\n\n{searchContext}";

            string repliedText = repliedMessage == null ? "" : await ResolveMentionsAsync(repliedMessage.Content, mentionGuild);

            if (string.IsNullOrWhiteSpace(repliedText) && repliedMessage != null)
            {
                var sb = new StringBuilder();

                foreach (var embed in repliedMessage.Embeds)
                {
                    if (!string.IsNullOrWhiteSpace(embed.Title))
                        sb.AppendLine($"標題：{embed.Title}");

                    if (!string.IsNullOrWhiteSpace(embed.Description))
                        sb.AppendLine(embed.Description);

                    foreach (var field in embed.Fields)
                    {
                        sb.AppendLine($"{field.Name}：{field.Value}");
                    }

                    if (!string.IsNullOrWhiteSpace(embed.Footer?.Text))
                        sb.AppendLine($"Footer：{embed.Footer?.Text}");
                }

                repliedText = sb.ToString();
            }



            string stage1TextForHistory = null;  // captured for saveToMemory when two-stage search runs
            var modelsToUse = _useGoogleAI ? _googleModels : _models;
            foreach (var model in modelsToUse)
            {
                for (int retry = 0; retry < maxRetry; retry++)
                {
                    try
                    {
                        var messages = new List<OpenRouterMessage>
                        {
                            new() { Role = "system", Content = systemPrompt }
                        };

                        // 歷史對話：把 model 角色轉成 assistant（OpenRouter 用）
                        var recentMessages = GetRecentMessages(channelKey);
                        foreach (var msg in recentMessages)
                        {
                            messages.Add(new OpenRouterMessage
                            {
                                Role = msg.Role == "model" ? "assistant" : "user",
                                Content = msg.Text
                            });
                        }

                        // 當前使用者訊息
                        var displayName = user?.DisplayName ?? user?.Username ?? "Unknown";
                        string userMessageWithName;
                        if (repliedMessage == null)
                        {
                            userMessageWithName = $"使用者名稱: {displayName}\n訊息: {request.UserMessage}";
                        }
                        else
                        {
                            var repliedAuthorName = (repliedMessage.Author as SocketGuildUser)?.DisplayName
                                                    ?? repliedMessage.Author?.Username
                                                    ?? "某人";

                            userMessageWithName =
                                $"使用者名稱: {displayName}\n" +
                                $"回覆了 {repliedAuthorName} 的這條訊息:\n{repliedText}\n" +
                                $"訊息: {request.UserMessage}";
                        }
                        messages.Add(new OpenRouterMessage { Role = "user", Content = userMessageWithName });

                        ApiCallResult r;
                        if (_useGoogleAI)
                        {
                            // 同一個 model，輪流嘗試所有可用的 key
                            var availableKeys = GetAvailableGoogleKeys().ToList();
                            if (availableKeys.Count == 0)
                            {
                                Console.WriteLine("[GoogleAI] 所有 key 都在冷卻中，等 5s 後繼續");
                                await Task.Delay(5000);
                                availableKeys = _googleApiKeys.ToList();  // 等完強制重試
                            }
                            r = new ApiCallResult(null, true, false, null, null);  // 預設 break（換 model）
                            bool allKeysTimeout = false;
                            foreach (var key in availableKeys)
                            {
                                r = await CallGoogleAIOnceAsync(
                                    messages,
                                    request.Temperature,
                                    request.TopP,
                                    request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                    new[] { "使用者名稱:", "\n使用者名稱" },
                                    model, key, retry: 0);
                                if (!r.ShouldContinue) break;  // 成功或 ShouldBreak → 不用再試下一個 key
                                // ShouldContinue（429 或 timeout）→ 試下一個 key
                            }
                            // 所有 key 都 ShouldContinue（全部 timeout/429） → 換 model，不要再 retry 同一個 model
                            if (r.ShouldContinue)
                            {
                                Console.WriteLine($"[GoogleAI] Model:{model} 所有 key 都失敗，換下一個 model");
                                r = new ApiCallResult(null, true, false, null, null);  // ShouldBreak
                            }
                        }
                        else
                        {
                            var jsonOptions = new JsonSerializerOptions
                            {
                                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                            };
                            var apiRequest = new OpenRouterChatRequest
                            {
                                Model = model,
                                Messages = messages,
                                Temperature = request.Temperature,
                                TopP = request.TopP,
                                MaxTokens = request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                Stop = new[] { "使用者名稱:", "\n使用者名稱" }
                            };
                            Console.WriteLine($"[OpenRouter] ch:{channelKey} model:{model} msgs:{messages.Count}");
                            r = await CallOnceAsync(apiRequest, jsonOptions, model, retry);
                        }

                        if (r.ShouldBreak) break;
                        if (r.ShouldContinue) continue;
                        
                        string text = r.Text;

                        if (string.IsNullOrWhiteSpace(text))
                        {
                            if (string.Equals(r.FinishReason, "length", StringComparison.OrdinalIgnoreCase))
                                break;
                            break;
                        }

                        // 部分實驗/小參數 free model 會吐出亂碼，直接換下一個 model
                        if (IsLikelyMojibake(text))
                        {
                            Console.WriteLine($"[OpenRouter] 偵測到亂碼回應 (model:{model})，換下一個模型: {Truncate(text, 80)}");
                            break;
                        }

                        text = CleanResponse(text);
                        if (string.IsNullOrWhiteSpace(text))
                        {
                            Console.WriteLine($"[OpenRouter] 清理後為空回覆 (model:{model})，換下一個模型");
                            break;
                        }
                        text = CommonHelper.SwitchSoyoPic(text);

                        // Two-stage search: check if AI wants to search or lookup Valorant
                        if (twoStageSearch)
                        {
                            var valorantTagMatch = System.Text.RegularExpressions.Regex.Match(text, @"\[VALORANT:\s*([^#\]]+)#([^\s\]]+)(?:\s+(\w+))?\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            var lolTagMatch = System.Text.RegularExpressions.Regex.Match(text, @"\[LOL:\s*([^\]]+)\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            var tftTagMatch = System.Text.RegularExpressions.Regex.Match(text, @"\[TFT:\s*([^\]]+)\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            var searchTagMatch = System.Text.RegularExpressions.Regex.Match(text, @"\[SEARCH:\s*(.+?)\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                            if (valorantTagMatch.Success && _valorantService != null)
                            {
                                string valName = valorantTagMatch.Groups[1].Value.Trim();
                                string valTag = valorantTagMatch.Groups[2].Value.Trim();
                                string valRegion = valorantTagMatch.Groups[3].Success ? valorantTagMatch.Groups[3].Value.Trim() : "ap";
                                string stage1Text = text.Replace(valorantTagMatch.Value, "").Trim();

                                if (onStage1Ready != null && !string.IsNullOrWhiteSpace(stage1Text))
                                    await onStage1Ready(stage1Text);
                                stage1TextForHistory = stage1Text;

                                string statsContext = null;
                                try
                                {
                                    var (statsText, statsEmbed) = await _valorantService.GetPlayerStatsAsync(valName, valTag, valRegion);
                                    if (!string.IsNullOrWhiteSpace(statsText))
                                    {
                                        statsContext = $"[Valorant 戰績資料 - {valName}#{valTag}]\n{statsText}";
                                        if (onValorantEmbed != null && statsEmbed != null)
                                            await onValorantEmbed(statsEmbed);
                                    }
                                }
                                catch { }

                                if (statsContext != null)
                                {
                                    string stage2Text = null;
                                    try
                                    {
                                        var systemPromptWithStats = systemPrompt
                                            + $"\n\n{statsContext}"
                                            + "\n\n[你剛才已對使用者說了第一段話（見對話歷史），現在戰績資料已回傳（如上）。請根據戰績資料，用爽世的語氣直接分析這位玩家的表現。不要再說你要去查、不要複述第一段的內容，直接給出分析。]";
                                        var messages2 = new List<OpenRouterMessage>
                                        {
                                            new() { Role = "system", Content = systemPromptWithStats }
                                        };
                                        foreach (var m2 in GetRecentMessages(channelKey))
                                            messages2.Add(new OpenRouterMessage { Role = m2.Role == "model" ? "assistant" : "user", Content = m2.Text });
                                        messages2.Add(new OpenRouterMessage { Role = "user", Content = userMessageWithName });
                                        if (!string.IsNullOrWhiteSpace(stage1Text))
                                            messages2.Add(new OpenRouterMessage { Role = "assistant", Content = stage1Text });
                                        messages2.Add(new OpenRouterMessage { Role = "user", Content = "（戰績資料已取得）" });

                                        foreach (var model2 in modelsToUse)
                                        {
                                            for (int retry2 = 0; retry2 < maxRetry; retry2++)
                                            {
                                                try
                                                {
                                                    ApiCallResult r2;
                                                    if (_useGoogleAI)
                                                    {
                                                        var key2 = GetAvailableGoogleKeys().FirstOrDefault() ?? _googleApiKeys.First();
                                                        r2 = await CallGoogleAIOnceAsync(messages2, request.Temperature, request.TopP,
                                                            request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                                            new[] { "使用者名稱:", "\n使用者名稱" }, model2, key2, retry: retry2);
                                                    }
                                                    else
                                                    {
                                                        var apiRequest2 = new OpenRouterChatRequest
                                                        {
                                                            Model = model2,
                                                            Messages = messages2,
                                                            Temperature = request.Temperature,
                                                            TopP = request.TopP,
                                                            MaxTokens = request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                                            Stop = new[] { "使用者名稱:", "\n使用者名稱" }
                                                        };
                                                        r2 = await CallOnceAsync(apiRequest2, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }, model2, retry2);
                                                    }
                                                    if (r2.ShouldBreak) break;
                                                    if (r2.ShouldContinue) continue;
                                                    if (!string.IsNullOrWhiteSpace(r2.Text))
                                                    {
                                                        stage2Text = CleanResponse(r2.Text);
                                                        stage2Text = CommonHelper.SwitchSoyoPic(stage2Text);
                                                    }
                                                }
                                                catch { }
                                                if (!string.IsNullOrWhiteSpace(stage2Text)) break;
                                            }
                                            if (!string.IsNullOrWhiteSpace(stage2Text)) break;
                                        }

                                        stage2Text = System.Text.RegularExpressions.Regex.Replace(stage2Text ?? "", @"\[VALORANT:[^\]]*\]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
                                        stage2Text = System.Text.RegularExpressions.Regex.Replace(stage2Text, @"^[◆\s]+", "").Trim();
                                    }
                                    catch (Exception ex2)
                                    {
                                        Console.WriteLine($"[OpenRouter] VALORANT Stage2 exception: {ex2.Message}");
                                    }

                                    if (onStage1Ready != null)
                                        text = !string.IsNullOrWhiteSpace(stage2Text) ? stage2Text : "";
                                    else if (!string.IsNullOrWhiteSpace(stage1Text) && !string.IsNullOrWhiteSpace(stage2Text))
                                        text = stage1Text + "\n\n\n◆◆◆\n\n\n" + stage2Text;
                                    else if (!string.IsNullOrWhiteSpace(stage2Text))
                                        text = stage2Text;
                                    else
                                        text = stage1Text;
                                }
                                else
                                {
                                    // stats fetch failed
                                    text = string.IsNullOrWhiteSpace(stage1Text)
                                        ? $"啊嗚，找不到 {valName}#{valTag} 的資料……確認一下名字有沒有打對？"
                                        : stage1Text;
                                }
                            }
                            else if (lolTagMatch.Success && _lolService != null)
                            {
                                string lolPuuid = lolTagMatch.Groups[1].Value.Trim();
                                string stage1Text = text.Replace(lolTagMatch.Value, "").Trim();

                                if (onStage1Ready != null && !string.IsNullOrWhiteSpace(stage1Text))
                                    await onStage1Ready(stage1Text);
                                stage1TextForHistory = stage1Text;

                                string statsContext = null;
                                Discord.Embed statsEmbed = null;
                                try
                                {
                                    var (statsText, embed, _, _) = await _lolService.GetPlayerStatsAsync(lolPuuid);
                                    if (!string.IsNullOrWhiteSpace(statsText))
                                    {
                                        statsContext = $"[LOL 戰績資料]\n{statsText}";
                                        statsEmbed = embed;
                                        if (onValorantEmbed != null && statsEmbed != null)
                                            await onValorantEmbed(statsEmbed);
                                    }
                                }
                                catch { }

                                if (statsContext != null)
                                {
                                    string stage2Text = null;
                                    try
                                    {
                                        var systemPromptWithStats = systemPrompt
                                            + $"\n\n{statsContext}"
                                            + "\n\n[你剛才已對使用者說了第一段話（見對話歷史），現在 LOL 戰績資料已回傳（如上）。請根據戰績資料，用爽世的語氣直接分析這位玩家的表現。不要再說你要去查、不要複述第一段的內容，直接給出分析。]";
                                        var messages2 = new List<OpenRouterMessage>
                                        {
                                            new() { Role = "system", Content = systemPromptWithStats }
                                        };
                                        foreach (var m2 in GetRecentMessages(channelKey))
                                            messages2.Add(new OpenRouterMessage { Role = m2.Role == "model" ? "assistant" : "user", Content = m2.Text });
                                        messages2.Add(new OpenRouterMessage { Role = "user", Content = userMessageWithName });
                                        if (!string.IsNullOrWhiteSpace(stage1Text))
                                            messages2.Add(new OpenRouterMessage { Role = "assistant", Content = stage1Text });
                                        messages2.Add(new OpenRouterMessage { Role = "user", Content = "（戰績資料已取得）" });

                                        foreach (var model2 in modelsToUse)
                                        {
                                            for (int retry2 = 0; retry2 < maxRetry; retry2++)
                                            {
                                                try
                                                {
                                                    ApiCallResult r2;
                                                    if (_useGoogleAI)
                                                    {
                                                        var key2 = GetAvailableGoogleKeys().FirstOrDefault() ?? _googleApiKeys.First();
                                                        r2 = await CallGoogleAIOnceAsync(messages2, request.Temperature, request.TopP,
                                                            request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                                            new[] { "使用者名稱:", "\n使用者名稱" }, model2, key2, retry: retry2);
                                                    }
                                                    else
                                                    {
                                                        var apiRequest2 = new OpenRouterChatRequest
                                                        {
                                                            Model = model2,
                                                            Messages = messages2,
                                                            Temperature = request.Temperature,
                                                            TopP = request.TopP,
                                                            MaxTokens = request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                                            Stop = new[] { "使用者名稱:", "\n使用者名稱" }
                                                        };
                                                        r2 = await CallOnceAsync(apiRequest2, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }, model2, retry2);
                                                    }
                                                    if (r2.ShouldBreak) break;
                                                    if (r2.ShouldContinue) continue;
                                                    if (!string.IsNullOrWhiteSpace(r2.Text))
                                                    {
                                                        stage2Text = CleanResponse(r2.Text);
                                                        stage2Text = CommonHelper.SwitchSoyoPic(stage2Text);
                                                    }
                                                }
                                                catch { }
                                                if (!string.IsNullOrWhiteSpace(stage2Text)) break;
                                            }
                                            if (!string.IsNullOrWhiteSpace(stage2Text)) break;
                                        }

                                        stage2Text = System.Text.RegularExpressions.Regex.Replace(stage2Text ?? "", @"\[LOL:[^\]]*\]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
                                        stage2Text = System.Text.RegularExpressions.Regex.Replace(stage2Text, @"^[◆\s]+", "").Trim();
                                    }
                                    catch (Exception ex2)
                                    {
                                        Console.WriteLine($"[OpenRouter] LOL Stage2 exception: {ex2.Message}");
                                    }

                                    if (onStage1Ready != null)
                                        text = !string.IsNullOrWhiteSpace(stage2Text) ? stage2Text : "";
                                    else if (!string.IsNullOrWhiteSpace(stage1Text) && !string.IsNullOrWhiteSpace(stage2Text))
                                        text = stage1Text + "\n\n\n◆◆◆\n\n\n" + stage2Text;
                                    else if (!string.IsNullOrWhiteSpace(stage2Text))
                                        text = stage2Text;
                                    else
                                        text = stage1Text;
                                }
                                else
                                {
                                    text = string.IsNullOrWhiteSpace(stage1Text)
                                        ? "啊嗚，找不到這個玩家的 LOL 資料……確認一下有沒有打對？"
                                        : stage1Text;
                                }
                            }
                            else if (tftTagMatch.Success && _tftService != null)
                            {
                                string tftPuuid = tftTagMatch.Groups[1].Value.Trim();
                                string stage1Text = text.Replace(tftTagMatch.Value, "").Trim();

                                if (onStage1Ready != null && !string.IsNullOrWhiteSpace(stage1Text))
                                    await onStage1Ready(stage1Text);
                                stage1TextForHistory = stage1Text;

                                string statsContext = null;
                                Discord.Embed statsEmbed = null;
                                try
                                {
                                    var (statsText, embed, _, _) = await _tftService.GetPlayerStatsAsync(tftPuuid);
                                    if (!string.IsNullOrWhiteSpace(statsText))
                                    {
                                        statsContext = $"[TFT 雲頂之弈戰績資料]\n{statsText}";
                                        statsEmbed = embed;
                                        if (onValorantEmbed != null && statsEmbed != null)
                                            await onValorantEmbed(statsEmbed);
                                    }
                                }
                                catch { }

                                if (statsContext != null)
                                {
                                    string stage2Text = null;
                                    try
                                    {
                                        var systemPromptWithStats = systemPrompt
                                            + $"\n\n{statsContext}"
                                            + "\n\n[你剛才已對使用者說了第一段話（見對話歷史），現在 TFT 雲頂之弈戰績資料已回傳（如上）。請根據戰績資料，用爽世的語氣直接分析這位玩家的表現。不要再說你要去查、不要複述第一段的內容，直接給出分析。]";
                                        var messages2 = new List<OpenRouterMessage>
                                        {
                                            new() { Role = "system", Content = systemPromptWithStats }
                                        };
                                        foreach (var m2 in GetRecentMessages(channelKey))
                                            messages2.Add(new OpenRouterMessage { Role = m2.Role == "model" ? "assistant" : "user", Content = m2.Text });
                                        messages2.Add(new OpenRouterMessage { Role = "user", Content = userMessageWithName });
                                        if (!string.IsNullOrWhiteSpace(stage1Text))
                                            messages2.Add(new OpenRouterMessage { Role = "assistant", Content = stage1Text });
                                        messages2.Add(new OpenRouterMessage { Role = "user", Content = "（戰績資料已取得）" });

                                        foreach (var model2 in modelsToUse)
                                        {
                                            for (int retry2 = 0; retry2 < maxRetry; retry2++)
                                            {
                                                try
                                                {
                                                    ApiCallResult r2;
                                                    if (_useGoogleAI)
                                                    {
                                                        var key2 = GetAvailableGoogleKeys().FirstOrDefault() ?? _googleApiKeys.First();
                                                        r2 = await CallGoogleAIOnceAsync(messages2, request.Temperature, request.TopP,
                                                            request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                                            new[] { "使用者名稱:", "\n使用者名稱" }, model2, key2, retry: retry2);
                                                    }
                                                    else
                                                    {
                                                        var apiRequest2 = new OpenRouterChatRequest
                                                        {
                                                            Model = model2,
                                                            Messages = messages2,
                                                            Temperature = request.Temperature,
                                                            TopP = request.TopP,
                                                            MaxTokens = request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                                            Stop = new[] { "使用者名稱:", "\n使用者名稱" }
                                                        };
                                                        r2 = await CallOnceAsync(apiRequest2, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }, model2, retry2);
                                                    }
                                                    if (r2.ShouldBreak) break;
                                                    if (r2.ShouldContinue) continue;
                                                    if (!string.IsNullOrWhiteSpace(r2.Text))
                                                    {
                                                        stage2Text = CleanResponse(r2.Text);
                                                        stage2Text = CommonHelper.SwitchSoyoPic(stage2Text);
                                                    }
                                                }
                                                catch { }
                                                if (!string.IsNullOrWhiteSpace(stage2Text)) break;
                                            }
                                            if (!string.IsNullOrWhiteSpace(stage2Text)) break;
                                        }

                                        stage2Text = System.Text.RegularExpressions.Regex.Replace(stage2Text ?? "", @"\[TFT:[^\]]*\]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
                                        stage2Text = System.Text.RegularExpressions.Regex.Replace(stage2Text, @"^[◆\s]+", "").Trim();
                                    }
                                    catch (Exception ex2)
                                    {
                                        Console.WriteLine($"[OpenRouter] TFT Stage2 exception: {ex2.Message}");
                                    }

                                    if (onStage1Ready != null)
                                        text = !string.IsNullOrWhiteSpace(stage2Text) ? stage2Text : "";
                                    else if (!string.IsNullOrWhiteSpace(stage1Text) && !string.IsNullOrWhiteSpace(stage2Text))
                                        text = stage1Text + "\n\n\n◆◆◆\n\n\n" + stage2Text;
                                    else if (!string.IsNullOrWhiteSpace(stage2Text))
                                        text = stage2Text;
                                    else
                                        text = stage1Text;
                                }
                                else
                                {
                                    text = string.IsNullOrWhiteSpace(stage1Text)
                                        ? "啊嗚，找不到這個玩家的 TFT 資料……確認一下有沒有打對？"
                                        : stage1Text;
                                }
                            }
                            else if (searchTagMatch.Success)
                            {
                                string searchQuery2 = searchTagMatch.Groups[1].Value.Trim();
                                string stage1Text = text.Replace(searchTagMatch.Value, "").Trim();

                                // Send stage 1 immediately so user sees it while we search
                                if (onStage1Ready != null && !string.IsNullOrWhiteSpace(stage1Text))
                                    await onStage1Ready(stage1Text);
                                stage1TextForHistory = stage1Text;

                                string searchContext2 = null;
                                try
                                {
                                    string searchResult2 = null;
                                    if (_searchService != null)
                                        searchResult2 = await _searchService.SearchAsync(searchQuery2);
                                    if (!string.IsNullOrWhiteSpace(searchResult2))
                                        searchContext2 = $"[網路搜尋結果 - 關鍵字: {searchQuery2}]\n{searchResult2}";
                                    else
                                    {
                                        var wikiRes2 = await _wikiService.SearchAsync(searchQuery2);
                                        if (wikiRes2.Found)
                                            searchContext2 = $"[背景資料 - 維基百科 ({wikiRes2.Lang})]\n【{wikiRes2.Title}】\n{wikiRes2.Extract}";
                                    }
                                }
                                catch { }

                                if (searchContext2 != null)
                                {
                                    string stage2Text = null;
                                    try
                                    {
                                        // Stage 2: full Soyo persona + search result + conversation history
                                        var systemPromptWithSearch = systemPrompt
                                            + $"\n\n{searchContext2}"
                                            + "\n\n[你剛才已對使用者說了第一段話（見對話歷史），現在搜尋結果已回傳（如上）。請根據搜尋結果，用爽世的語氣直接回答。不要再說你要去查、不要複述第一段的內容，直接給出查到的答案。]";
                                        var messages2 = new List<OpenRouterMessage>
                                        {
                                            new() { Role = "system", Content = systemPromptWithSearch }
                                        };
                                        foreach (var m2 in GetRecentMessages(channelKey))
                                            messages2.Add(new OpenRouterMessage { Role = m2.Role == "model" ? "assistant" : "user", Content = m2.Text });
                                        messages2.Add(new OpenRouterMessage { Role = "user", Content = userMessageWithName });
                                        // Add stage 1 as assistant turn so AI knows it already sent that message
                                        if (!string.IsNullOrWhiteSpace(stage1Text))
                                            messages2.Add(new OpenRouterMessage { Role = "assistant", Content = stage1Text });
                                        // Synthetic user turn to prompt stage 2 answer
                                        messages2.Add(new OpenRouterMessage { Role = "user", Content = "（搜尋完成）" });

                                        Console.WriteLine($"[OpenRouter] Stage2 start: useGoogleAI={_useGoogleAI} msgs={messages2.Count}");
                                        foreach (var model2 in modelsToUse)
                                        {
                                            for (int retry2 = 0; retry2 < maxRetry; retry2++)
                                            {
                                                try
                                                {
                                                    ApiCallResult r2;
                                                    if (_useGoogleAI)
                                                    {
                                                        var key2 = GetAvailableGoogleKeys().FirstOrDefault() ?? _googleApiKeys.First();
                                                        r2 = await CallGoogleAIOnceAsync(messages2, request.Temperature, request.TopP,
                                                            request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                                            new[] { "使用者名稱:", "\n使用者名稱" }, model2, key2, retry: retry2);
                                                    }
                                                    else
                                                    {
                                                        var apiRequest2 = new OpenRouterChatRequest
                                                        {
                                                            Model = model2,
                                                            Messages = messages2,
                                                            Temperature = request.Temperature,
                                                            TopP = request.TopP,
                                                            MaxTokens = request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 1024,
                                                            Stop = new[] { "使用者名稱:", "\n使用者名稱" }
                                                        };
                                                        r2 = await CallOnceAsync(apiRequest2, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }, model2, retry2);
                                                    }

                                                    if (r2.ShouldBreak) break;
                                                    if (r2.ShouldContinue) continue;

                                                    if (!string.IsNullOrWhiteSpace(r2.Text))
                                                    {
                                                        stage2Text = CleanResponse(r2.Text);
                                                        stage2Text = CommonHelper.SwitchSoyoPic(stage2Text);
                                                    }
                                                    else
                                                    {
                                                        Console.WriteLine($"[OpenRouter] Stage2 empty: model={model2} retry={retry2}");
                                                    }
                                                }
                                                catch (Exception ex2)
                                                {
                                                    Console.WriteLine($"[OpenRouter] Stage2 exception model={model2} retry={retry2}: {ex2.Message}");
                                                }
                                                if (!string.IsNullOrWhiteSpace(stage2Text)) break;
                                            }
                                            if (!string.IsNullOrWhiteSpace(stage2Text)) break;
                                        }
                                        if (string.IsNullOrWhiteSpace(stage2Text))
                                            Console.WriteLine("[OpenRouter] Stage2 all models failed");
                                        else
                                        {
                                            // Strip any [SEARCH:...] tags the AI might have added in stage2
                                            stage2Text = System.Text.RegularExpressions.Regex.Replace(
                                                stage2Text, @"\[[^\]]*[Ss][Ee][Aa][Rr][Cc][Hh][^\]]*\]", "").Trim();
                                            // Strip leading ◆ separators the AI might mimic from conversation history
                                            stage2Text = System.Text.RegularExpressions.Regex.Replace(
                                                stage2Text, @"^[◆\s]+", "").Trim();
                                        }
                                    }
                                    catch (Exception ex2)
                                    {
                                        Console.WriteLine($"[OpenRouter] Stage2 outer exception: {ex2.GetType().Name}: {ex2.Message}");
                                    }

                                    // If stage 1 was sent via callback, only return stage 2
                                    // If no callback (caller doesn't support two-step), fall back to combined
                                    if (onStage1Ready != null)
                                        text = !string.IsNullOrWhiteSpace(stage2Text) ? stage2Text : "";
                                    else if (!string.IsNullOrWhiteSpace(stage1Text) && !string.IsNullOrWhiteSpace(stage2Text))
                                        text = stage1Text + "\n\n\n◆◆◆\n\n\n" + stage2Text;
                                    else if (!string.IsNullOrWhiteSpace(stage2Text))
                                        text = stage2Text;
                                    else
                                        text = stage1Text;

                                    // Final cleanup: strip any leftover [SEARCH...] / [SERACH...] style tags
                                    text = System.Text.RegularExpressions.Regex.Replace(
                                        text, @"\[S[A-Z]{0,3}E[A-Z]{0,3}R[A-Z]{0,3}C[A-Z]{0,3}H[^\]]*\]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
                                }
                                else
                                {
                                    text = stage1Text;
                                }
                            }
                        }

                        // Strip any leftover [SEARCH...] / [VALORANT...] tags
                        text = System.Text.RegularExpressions.Regex.Replace(
                            text, @"\[S[A-Z]{0,3}E[A-Z]{0,3}R[A-Z]{0,3}C[A-Z]{0,3}H[^\]]*\]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
                        text = System.Text.RegularExpressions.Regex.Replace(
                            text, @"\[VALORANT:[^\]]*\]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
                        text = System.Text.RegularExpressions.Regex.Replace(
                            text, @"\[LOL:[^\]]*\]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();

                        // ── 遊戲標籤解析（在存記憶前剝掉，不讓玩家看到）────
                        text = await ParseAndHandleGameTagsAsync(text, channelKey);

                        if (saveToMemory)
                        {
                            lock (_memLock)
                            {
                                var history = GetHistoryUnsafe(channelKey);
                                history.Add(new ConversationMessage
                                {
                                    Role = "user",
                                    Text = Truncate(userMessageWithName, MaxMessageStoreLength),
                                    Timestamp = DateTime.UtcNow,
                                    UserName = displayName
                                });
                                // If two-stage search ran, save stage 1 first so AI remembers it said "I'll check"
                                if (!string.IsNullOrWhiteSpace(stage1TextForHistory))
                                    history.Add(new ConversationMessage
                                    {
                                        Role = "model",
                                        Text = Truncate(stage1TextForHistory, MaxMessageStoreLength),
                                        Timestamp = DateTime.UtcNow,
                                        UserName = "爽世"
                                    });
                                // 空回覆不要存（會讓下一輪 AI 看到空白 assistant turn）
                                if (!string.IsNullOrWhiteSpace(text))
                                    history.Add(new ConversationMessage
                                    {
                                        Role = "model",
                                        Text = Truncate(text, MaxMessageStoreLength),
                                        Timestamp = DateTime.UtcNow,
                                        UserName = "爽世"
                                    });
                            }

                            _ = SaveChannelAsync(channelKey);
                            _ = SummarizeIfNeededAsync(channelKey);
                        }
                        Console.WriteLine($"[OpenRouter] Model:{model}=> {text}");

                        return text;
                    }
                    catch (TaskCanceledException)
                    {
                        Console.WriteLine($"[OpenRouter Timeout] Model:{model} Retry:{retry}");
                        await Task.Delay(500 * (retry + 1));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[OpenRouter Exception] Model:{model} Retry:{retry} => {ex.Message}");
                        await Task.Delay(800 * (retry + 1));
                    }
                }
            }

            return "（嗯…現在腦袋有點打結，等等再說好嗎）";
        }

        /// <summary>
        /// Phase 1（快速版）：用關鍵字比對判斷是否需要搜尋，不發 AI 請求。
        /// 比對到觸發詞則回傳去除觸發詞後的搜尋字串，否則 null。
        /// </summary>
        private static string DetectSearchQueryByKeyword(string userMessage)
        {
            if (string.IsNullOrWhiteSpace(userMessage)) return null;

            string matched = null;
            int matchIndex = -1;

            // 找到最早出現的觸發詞
            foreach (var kw in WikiTriggerKeywords)
            {
                int idx = userMessage.IndexOf(kw, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && (matchIndex < 0 || idx < matchIndex))
                {
                    matched = kw;
                    matchIndex = idx;
                }
            }

            if (matched == null) return null;

            // 提取觸發詞「後面」的內容作為搜尋關鍵字
            var afterTrigger = userMessage.Substring(matchIndex + matched.Length).Trim();

            // 移除常見的句尾助詞和標點
            afterTrigger = Regex.Replace(afterTrigger, @"^(一下|看看|啦|吧|嗎|ㄟ|诶|欸|呢|哦|喔)\s*", "", RegexOptions.IgnoreCase);
            afterTrigger = afterTrigger.Trim(' ', '，', ',', '、', '～', '~', '！', '!', '？', '?', '。', '.', '：', ':');

            // 如果觸發詞後面跟著「然後」「接著」等連接詞，只取第一個子句
            var connectorMatch = Regex.Match(afterTrigger, @"^([^，。,\.;；]+?)(然後|接著|並且|同時|還有|以及)", RegexOptions.IgnoreCase);
            if (connectorMatch.Success)
            {
                afterTrigger = connectorMatch.Groups[1].Value.Trim();
            }

            // 移除對 bot 的稱呼（放在最後處理，避免誤刪關鍵字中的相同文字）
            foreach (var name in new[] { "爽世", "soyo", "Soyo", "soyorin" })
                afterTrigger = afterTrigger.Replace(name, "", StringComparison.OrdinalIgnoreCase);

            afterTrigger = afterTrigger.Trim();

            // 如果提取出的關鍵字太短或為空，回傳 null（不觸發搜尋）
            if (afterTrigger.Length < 2)
            {
                Console.WriteLine($"[OpenRouter] 觸發詞「{matched}」後無有效關鍵字，不搜尋");
                return null;
            }

            Console.WriteLine($"[OpenRouter] 關鍵字偵測搜尋，觸發詞: 「{matched}」→ 搜尋: 「{afterTrigger}」");
            return afterTrigger;
        }

        /// <summary>
        /// Phase 1（舊版 AI 偵測，已停用）：讓 AI 判斷訊息是否需要搜尋。需要則回傳搜尋關鍵字，否則回傳 null。
        /// </summary>
        private async Task<string> DetectSearchQueryWithAiAsync(string userMessage)
        {
            try
            {
                var prompt = $@"你是一個搜尋意圖偵測器。
分析以下用戶訊息，判斷是否需要查詢外部資訊（如：作品資訊、人物、時事、最新發布、特定事實等）。

如果需要搜尋：只回傳最精簡的搜尋關鍵字（15字以內，不含任何標點或說明文字）。
如果不需要搜尋（純聊天、玩遊戲、一般問候、情緒表達等）：只回傳一個英文句點「.」。
不要有任何其他文字。

用戶訊息：{userMessage}";

                var result = await GenerateSimpleTextAsync(prompt);
                if (string.IsNullOrWhiteSpace(result)) return null;

                result = result.Trim();
                // 回傳 "." 或空字串表示不需搜尋
                if (result == "." || result.Length < 2) return null;

                // 去除可能的標點
                result = result.Trim('.', '?', '？', '!', '！', '。', '，', ',', '"', '"', '【', '】');
                Console.WriteLine($"[OpenRouter] Phase1 AI 偵測搜尋關鍵字: {result}");
                return result.Length >= 2 ? result : null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[OpenRouter] Phase1 偵測失敗: {ex.Message}");
                return null;
            }
        }

        public async Task<string> GenerateSimpleTextAsync(string userMessage)
        {
            const int maxRetry = 2;

            // SimpleText 永遠使用 OpenRouter（內部用途：摘要、搜尋意圖判斷等不需要 persona 的呼叫）
            // OpenRouter 路徑
            foreach (var model in _modelsForSimpleText)
            {
                for (int retry = 0; retry < maxRetry; retry++)
                {
                    try
                    {
                        var messages = new List<OpenRouterMessage>
                        {
                            new() { Role = "user", Content = userMessage }
                        };

                        var apiRequest = new OpenRouterChatRequest
                        {
                            Model = model,
                            Messages = messages,
                            MaxTokens = 1024
                        };

                        var json = JsonSerializer.Serialize(apiRequest, new JsonSerializerOptions
                        {
                            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                        });

                        var response = await _httpClient.PostAsync(
                            "https://openrouter.ai/api/v1/chat/completions",
                            new StringContent(json, Encoding.UTF8, "application/json")
                        );

                        var resultJson = await ReadAsUtf8StringAsync(response);

                        if (!response.IsSuccessStatusCode)
                        {
                            int status = (int)response.StatusCode;
                            if (status == 429)
                            {
                                int waitMs = ParseRetryAfterMs(resultJson, response);
                                if (retry == 0 && waitMs > 0 && waitMs <= 5000)
                                {
                                    await Task.Delay(waitMs);
                                    continue;
                                }
                                break;
                            }
                            if (status is 500 or 502 or 503 or 504)
                            {
                                await Task.Delay(800 * (retry + 1));
                                continue;
                            }
                            break;
                        }

                        using var doc = JsonDocument.Parse(resultJson);
                        if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                            break;

                        var choice = choices[0];
                        string text = null;
                        if (choice.TryGetProperty("message", out var msgEl) &&
                            msgEl.TryGetProperty("content", out var contentEl))
                        {
                            text = contentEl.GetString();
                        }

                        if (string.IsNullOrWhiteSpace(text)) break;

                        Console.WriteLine($"[OpenRouter] Model:{model}=> {text}");
                        return text;
                    }
                    catch (TaskCanceledException)
                    {
                        await Task.Delay(500 * (retry + 1));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[OpenRouter Exception] Model:{model} Retry:{retry} => {ex.Message}");
                        await Task.Delay(800 * (retry + 1));
                    }
                }
            }

            return null;
        }
        /// <summary>
        /// 簡化版本：直接傳入訊息
        /// </summary>
        public async Task<string> GenerateTextAsync(string message, SocketGuildUser user, bool saveToMemory = true, string channelKey = null, IMessage? repliedMessage = null, IEnumerable<IMessage>? contextMessages = null, bool isTtsMode = false, bool twoStageSearch = false, Func<string, Task> onStage1Ready = null, Func<Discord.Embed, Task> onValorantEmbed = null)
        {
            var request = new GeminiRequestVM
            {
                UserMessage = message,
                Temperature = 0.85f,
                TopP = 0.9f,
                TopK = 40,
                MaxOutputTokens = isTtsMode ? 256 : 2048,
                SystemInstruction = isTtsMode ? Persona + TtsEmotionAddon : null
            };

            return await GenerateTextAsync(request, user, saveToMemory, channelKey, repliedMessage, contextMessages, twoStageSearch: twoStageSearch, onStage1Ready: onStage1Ready, onValorantEmbed: onValorantEmbed);
        }

        public async Task<string> GenerateSimpleTextAsync(string message, SocketGuildUser user, bool saveToMemory = true, string channelKey = null, IMessage? repliedMessage = null)
        {
            var request = new GeminiRequestVM
            {
                UserMessage = message,
                Temperature = 0.85f,
                TopP = 0.9f,
                TopK = 40,
                MaxOutputTokens = 1024
            };

            return await GenerateSimpleTextAsync(message);
        }
        public string GetMemorySummary(string channelKey = null)
        {
            if (_channelHistories.Count == 0) return "目前沒有對話記憶";

            if (!string.IsNullOrEmpty(channelKey))
            {
                if (!_channelHistories.TryGetValue(channelKey, out var hist) || hist.Count == 0)
                    return $"頻道 {channelKey} 沒有對話記憶";

                return $"頻道 {channelKey}: {hist.Count} 條 (user:{hist.Count(m => m.Role == "user")} / model:{hist.Count(m => m.Role == "model")})";
            }

            var totalUser = _channelHistories.Values.SelectMany(v => v).Count(m => m.Role == "user");
            var totalModel = _channelHistories.Values.SelectMany(v => v).Count(m => m.Role == "model");
            return $"共 {_channelHistories.Count} 個頻道，user:{totalUser} / model:{totalModel}";
        }

        private record ApiCallResult(
            string Text,
            bool ShouldBreak,
            bool ShouldContinue,
            List<OpenRouterToolCall> ToolCalls,
            string FinishReason);

        private async Task<ApiCallResult> CallOnceAsync(
            OpenRouterChatRequest apiRequest,
            JsonSerializerOptions jsonOptions,
            string model,
            int retry)
        {
            var json = JsonSerializer.Serialize(apiRequest, jsonOptions);
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.PostAsync(
                    "https://openrouter.ai/api/v1/chat/completions",
                    new StringContent(json, Encoding.UTF8, "application/json")
                );
            }
            catch (TaskCanceledException)
            {
                Console.WriteLine($"[OpenRouter Timeout] Model:{model} Retry:{retry}");
                await Task.Delay(500 * (retry + 1));
                return new ApiCallResult(null, false, true, null, null);
            }

            var resultJson = await ReadAsUtf8StringAsync(response);

            if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine($"[OpenRouter Error] Model:{model} Retry:{retry} Status:{(int)response.StatusCode} => {Truncate(resultJson, 400)}");
                int status = (int)response.StatusCode;

                if (status == 429)
                {
                    int waitMs = ParseRetryAfterMs(resultJson, response);
                    if (retry == 0 && waitMs > 0 && waitMs <= 5000)
                    {
                        await Task.Delay(waitMs);
                        return new ApiCallResult(null, false, true, null, null);
                    }
                    return new ApiCallResult(null, true, false, null, null);
                }
                if (status is 503 or 500 or 502 or 504)
                {
                    await Task.Delay(800 * (retry + 1));
                    return new ApiCallResult(null, false, true, null, null);
                }
                return new ApiCallResult(null, true, false, null, null);
            }

            using var doc = JsonDocument.Parse(resultJson);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                Console.WriteLine($"[OpenRouter] 空回應: {Truncate(resultJson, 400)}");
                return new ApiCallResult(null, true, false, null, null);
            }

            var choice = choices[0];
            string finishReason = choice.TryGetProperty("finish_reason", out var fr) ? fr.GetString() : null;

            // 檢查 tool_calls
            List<OpenRouterToolCall> toolCalls = null;
            if (choice.TryGetProperty("message", out var msgEl2) &&
                msgEl2.TryGetProperty("tool_calls", out var tcEl) &&
                tcEl.ValueKind == JsonValueKind.Array && tcEl.GetArrayLength() > 0)
            {
                toolCalls = JsonSerializer.Deserialize<List<OpenRouterToolCall>>(tcEl.GetRawText(), jsonOptions);
            }

            string text = null;
            if (choice.TryGetProperty("message", out var msgEl) &&
                msgEl.TryGetProperty("content", out var contentEl))
            {
                text = contentEl.GetString();
            }

            return new ApiCallResult(text, false, false, toolCalls, finishReason);
        }
        /// <summary>
        /// 取得目前沒有在冷卻中的 Google API key 清單（依序輪流）。
        /// </summary>
        private IEnumerable<string> GetAvailableGoogleKeys()
        {
            var now = DateTime.UtcNow;
            return _googleApiKeys.Where(k =>
                !_googleKeyCooldown.TryGetValue(k, out var until) || now >= until);
        }

        /// <summary>
        /// 標記某個 key 進入冷卻（429 rate limit），冷卻時間 seconds 秒。
        /// </summary>
        private void CooldownGoogleKey(string key, int seconds = 60)
        {
            _googleKeyCooldown[key] = DateTime.UtcNow.AddSeconds(seconds);
            Console.WriteLine($"[GoogleAI] key ...{key[^6..]} 冷卻 {seconds}s");
        }

        /// <summary>
        /// 用 Google Gemini 讀取圖片並回傳繁體中文描述。
        /// 無論主聊天用的是哪個 provider，這個方法都使用 Google AI。
        /// 若未設定 Google key 則回傳 null。
        /// </summary>
        public async Task<string> DescribeImageAsync(string imageUrl, string userHint = "")
        {
            if (_googleApiKeys.Length == 0)
            {
                Console.WriteLine("[GoogleAI] 無 key，無法讀取圖片");
                return null;
            }

            try
            {
                var imageResponse = await _googleHttpClient.GetAsync(imageUrl);
                imageResponse.EnsureSuccessStatusCode();

                var imageBytes = await imageResponse.Content.ReadAsByteArrayAsync();
                var base64 = Convert.ToBase64String(imageBytes);

                // 直接使用圖片伺服器回傳的 Content-Type
                var mimeType = imageResponse.Content.Headers.ContentType?.MediaType
                               ?? "image/jpeg";

                Console.WriteLine(
                    $"[GoogleAI Vision] Image MIME: {mimeType}, Size: {imageBytes.Length} bytes");

                // 純描述，不帶任何角色或問題語境，避免模型開始扮演角色
                string prompt =
                    "請仔細分析這張圖片，並用繁體中文輸出完整、自然且資訊密度高的圖片描述。" +
                    "不要加標題、不要列點、不要使用 Markdown，直接輸出一段連貫的文字。" +

                    "首先判斷圖片中的人物是否為已知的動漫、漫畫、遊戲、VTuber、電影、動畫或其他作品角色。" +
                    "如果能根據人物的外貌、髮型、髮色、眼睛、服裝、配飾、武器、標誌、場景或其他視覺特徵辨識角色，" +
                    "請直接說出你認為的角色名稱以及所屬作品。" +
                    "即使無法百分之百確定，也可以根據視覺線索做出最合理的推測，但必須使用「可能是」、「看起來像」或「推測為」等措辭，" +
                    "不要把不確定的資訊當成事實。" +

                    "接著詳細描述圖片本身，包括人物的性別與大致年齡感、外貌、髮型與髮色、眼睛、臉部特徵、表情、身材比例、" +
                    "服裝與配件、姿勢、動作、視線方向，以及人物與畫面的互動。" +

                    "同時描述背景環境、場景、物品、色調、光線、構圖、視角、畫面氛圍，以及圖片中任何可以辨識的文字、標誌或 UI 元素。" +

                    "如果圖片中有多個人物，請分別描述每個人物，並說明他們彼此之間的關係或位置。" +
                    "如果圖片是動漫或遊戲風格，請特別注意角色設計上的辨識特徵。" +

                    "請以約 300 到 600 個中文字為目標，內容詳細但不要重複或加入無法從圖片合理推斷的故事。" +
                    "不要進行角色扮演，不要對使用者說話，不要加入「這是一張圖片」、「我看到」等開場白。" +
                    "描述必須是一個完整的段落，最後務必完整結束句子，不要在句子中間停止。";

                var requestBody = new
                {
                    contents = new[]
                    {
                        new
                        {
                            role = "user",
                            parts = new object[]
                            {
                                new { text = prompt },
                                new { inlineData = new { mimeType, data = base64 } }
                            }
                        }
                    },
                    generationConfig = new { temperature = 0.2, maxOutputTokens = 4096 }
                };

                var json = JsonSerializer.Serialize(requestBody,
                    new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

                // ============================================================
                // Google Vision：多 Key + 多 Model Fallback
                // ============================================================

                var models = new[]
                {
                    "gemini-2.5-flash",
                    "gemini-2.5-flash-lite"
                };

                // 取得目前沒有冷卻的 Key
                var availableKeys = GetAvailableGoogleKeys().ToList();

                // 如果全部都在冷卻，還是拿全部 Key 再試一次
                // 避免因為冷卻判斷導致完全無法使用
                if (availableKeys.Count == 0)
                {
                    availableKeys = _googleApiKeys.ToList();
                }

                foreach (var visionModel in models)
                {
                    Console.WriteLine($"[GoogleAI Vision] 開始嘗試 Model: {visionModel}");

                    foreach (var key in availableKeys)
                    {
                        try
                        {
                            var url =
                                $"https://generativelanguage.googleapis.com/v1beta/models/{visionModel}:generateContent?key={key}";

                            Console.WriteLine(
                                $"[GoogleAI Vision] 嘗試 {visionModel} / Key ...{key[^6..]}");

                            var resp = await _googleHttpClient.PostAsync(
                                url,
                                new StringContent(
                                    json,
                                    Encoding.UTF8,
                                    "application/json"));

                            var resultJson = await resp.Content.ReadAsStringAsync();

                            // ====================================================
                            // API 成功
                            // ====================================================
                            if (resp.IsSuccessStatusCode)
                            {
                                using var doc = JsonDocument.Parse(resultJson);

                                var candidate = doc.RootElement
                                    .GetProperty("candidates")[0];

                                // 檢查模型為什麼結束
                                var finishReason = 
                                    candidate.TryGetProperty("finishReason", out var finishElement)
                                        ? finishElement.GetString()
                                        : null;

                                Console.WriteLine(
                                    $"[GoogleAI Vision] {visionModel} FinishReason: {finishReason}");

                                var text = candidate
                                    .GetProperty("content")
                                    .GetProperty("parts")[0]
                                    .GetProperty("text")
                                    .GetString();

                                var trimmed = text?.Trim();

                                if (!string.IsNullOrWhiteSpace(trimmed))
                                {
                                    // 如果是 MAX_TOKENS，代表真的撞到輸出上限
                                    if (finishReason == "MAX_TOKENS")
                                    {
                                        Console.WriteLine(
                                            $"[GoogleAI Vision] ⚠️ {visionModel} 輸出達到 Token 上限");
                                    }

                                    Console.WriteLine(
                                        $"[GoogleAI Vision] ✅ 成功 " +
                                        $"Model={visionModel}，圖片描述 {trimmed.Length} 字");

                                    // 分段印，避免 Railway log 截斷長行
                                    for (int i = 0; i < trimmed.Length; i += 200)
                                    {
                                        Console.WriteLine(
                                            trimmed.Substring(
                                                i,
                                                Math.Min(200, trimmed.Length - i)));
                                    }

                                    return trimmed;
                                }

                                Console.WriteLine(
                                    $"[GoogleAI Vision] ⚠️ {visionModel} 回傳空內容，換下一個 Key");

                                continue;
                            }

                            // ====================================================
                            // API 失敗
                            // ====================================================

                            Console.WriteLine(
                                $"[GoogleAI Vision] ❌ {visionModel} 失敗 " +
                                $"{resp.StatusCode}: " +
                                $"{resultJson[..Math.Min(300, resultJson.Length)]}");

                            // 429 = 這把 Key 暫時冷卻
                            if ((int)resp.StatusCode == 429)
                            {
                                CooldownGoogleKey(key, 60);

                                Console.WriteLine(
                                    $"[GoogleAI Vision] Key ...{key[^6..]} 冷卻 60 秒");
                            }

                            // 不 return
                            // 繼續換下一把 Key
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine(
                                $"[GoogleAI Vision] ❌ {visionModel} / Key ...{key[^6..]} " +
                                $"例外: {ex.Message}");

                            // 繼續下一把 Key
                        }
                    }

                    Console.WriteLine(
                        $"[GoogleAI Vision] {visionModel} 所有 Key 都失敗，切換下一個 Model");
                }

                // ============================================================
                // 所有 Model + 所有 Key 都失敗
                // ============================================================

                Console.WriteLine("[GoogleAI Vision] ❌ 所有 Model + Key 都失敗");

                return null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GoogleAI Vision] DescribeImage 失敗: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 呼叫 Google AI Studio (Gemini) API，回傳與 CallOnceAsync 相同格式的結果。
        /// </summary>
        private async Task<ApiCallResult> CallGoogleAIOnceAsync(
            List<OpenRouterMessage> messages,   // 含 system 在 [0]
            float temperature,
            float topP,
            int maxTokens,
            string[] stopSequences,
            string model,
            string apiKey,   // 由外層輪流傳入
            int retry)
        {
            // 分離 system prompt
            string systemPrompt = null;
            var contentMessages = messages.ToList();
            if (contentMessages.Count > 0 && contentMessages[0].Role == "system")
            {
                systemPrompt = contentMessages[0].Content;
                contentMessages = contentMessages.Skip(1).ToList();
            }

            // Google AI 使用 user/model 角色，且不能有連續同角色訊息
            var merged = new List<(string role, string text)>();
            foreach (var m in contentMessages)
            {
                var role = m.Role == "assistant" ? "model" : m.Role;
                var text = m.Content ?? "";
                if (merged.Count > 0 && merged[merged.Count - 1].role == role)
                {
                    var last = merged[merged.Count - 1];
                    merged[merged.Count - 1] = (last.role, last.text + "\n" + text);
                }
                else
                {
                    merged.Add((role, text));
                }
            }
            // 必須以 user 開頭
            while (merged.Count > 0 && merged[0].role != "user")
                merged.RemoveAt(0);

            if (merged.Count == 0)
                return new ApiCallResult(null, true, false, null, null);

            // 建立請求 body
            var contents = merged.Select(m => new
            {
                role = m.role,
                parts = new[] { new { text = m.text } }
            }).ToArray();

            var genCfg = new Dictionary<string, object>
            {
                { "temperature", (object)temperature },
                { "topP", (object)topP },
                { "maxOutputTokens", (object)maxTokens },
            };
            if (stopSequences != null && stopSequences.Length > 0)
                genCfg["stopSequences"] = stopSequences;

            object requestBody;
            if (!string.IsNullOrEmpty(systemPrompt))
            {
                requestBody = new
                {
                    system_instruction = new { parts = new[] { new { text = systemPrompt } } },
                    contents,
                    generationConfig = genCfg
                };
            }
            else
            {
                requestBody = new { contents, generationConfig = genCfg };
            }

            var jsonOpts = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
            var json = JsonSerializer.Serialize(requestBody, jsonOpts);
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}";

            Console.WriteLine($"[GoogleAI] model:{model} key:...{apiKey[^6..]} msgs:{merged.Count}");

            HttpResponseMessage response;
            try
            {
                response = await _googleHttpClient.PostAsync(
                    url, new StringContent(json, Encoding.UTF8, "application/json"));
            }
            catch (TaskCanceledException)
            {
                Console.WriteLine($"[GoogleAI Timeout] Model:{model} Retry:{retry}");
                await Task.Delay(500 * (retry + 1));
                return new ApiCallResult(null, false, true, null, null);  // ShouldContinue → 換下一個 key
            }

            var resultJson = await ReadAsUtf8StringAsync(response);

            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                Console.WriteLine($"[GoogleAI Error] Model:{model} key:...{apiKey[^6..]} Status:{status} => {Truncate(resultJson, 300)}");
                // high demand → skip this model entirely
                if (resultJson.Contains("high demand", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"[GoogleAI] Model:{model} high demand，跳過此 model");
                    return new ApiCallResult(null, true, false, null, null);   // ShouldBreak
                }
                if (status == 429)
                {
                    // 這個 key 達到 rate limit，冷卻 60s，由外層換下一個 key
                    CooldownGoogleKey(apiKey, 60);
                    return new ApiCallResult(null, false, true, null, "key_ratelimit");   // ShouldContinue
                }
                // 5xx 是 server-side 問題，換 key 沒意義，直接換 model
                // 429 rate limit 才換 key（已在上面處理）
                return new ApiCallResult(null, true, false, null, null);   // ShouldBreak
            }

            try
            {
                using var doc = JsonDocument.Parse(resultJson);
                // high demand may also appear in a 200 response body
                if (resultJson.Contains("high demand", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"[GoogleAI] Model:{model} high demand（200 body），跳過此 model");
                    return new ApiCallResult(null, true, false, null, null);   // ShouldBreak
                }

                if (!doc.RootElement.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
                {
                    Console.WriteLine($"[GoogleAI] 空回應: {Truncate(resultJson, 400)}");
                    return new ApiCallResult(null, true, false, null, null);
                }

                var candidate = candidates[0];
                string finishReason = candidate.TryGetProperty("finishReason", out var fr) ? fr.GetString() : null;
                string text = null;
                if (candidate.TryGetProperty("content", out var content) &&
                    content.TryGetProperty("parts", out var parts) &&
                    parts.GetArrayLength() > 0)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var part in parts.EnumerateArray())
                    {
                        // 跳過思考過程（thought: true）
                        bool isThought = part.TryGetProperty("thought", out var thoughtProp) && thoughtProp.ValueKind == JsonValueKind.True;
                        if (isThought)
                        {
                            if (part.TryGetProperty("text", out var thinkEl))
                                Console.WriteLine($"[GoogleAI Thinking] {Truncate(thinkEl.GetString(), 200)}");
                            continue;
                        }
                        if (part.TryGetProperty("text", out var textEl))
                            sb.Append(textEl.GetString());
                    }
                    text = sb.Length > 0 ? sb.ToString() : null;
                }

                Console.WriteLine($"[GoogleAI] Model:{model}=> {Truncate(text, 100)}");
                return new ApiCallResult(text, false, false, null, finishReason);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GoogleAI Parse Error] {ex.Message}: {Truncate(resultJson, 200)}");
                return new ApiCallResult(null, true, false, null, null);
            }
        }

        /// <summary>
        /// 若訊息含查詢意圖關鍵字，解析出要搜尋的詞。
        /// 優先抓括號/書名號內的文字，否則去掉觸發詞後取剩餘文字。
        /// </summary>
        private static string ExtractWikiQuery(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return null;
            if (!WikiTriggerKeywords.Any(k => message.Contains(k, StringComparison.OrdinalIgnoreCase))) return null;

            // 優先取引號/書名號內容
            var bracketMatch = Regex.Match(message, @"[《「『\[""'](.+?)[》」』\]""']");
            if (bracketMatch.Success)
            {
                var q = bracketMatch.Groups[1].Value.Trim();
                if (q.Length >= 2) return q;
            }

            // 去掉觸發詞，再清掉常見問句助詞
            var cleaned = message;
            foreach (var kw in WikiTriggerKeywords.OrderByDescending(k => k.Length))
                cleaned = cleaned.Replace(kw, " ", StringComparison.OrdinalIgnoreCase);
            cleaned = Regex.Replace(cleaned, @"(幫我|請你?|一下|相關|資料|資訊|給我|甚麼|什麼|是誰|在哪|怎麼|如何|的?事情?|介紹)", "");
            cleaned = cleaned.Trim(' ', '?', '？', '!', '！', '。', ',', '，');

            return cleaned.Length >= 2 ? cleaned : null;
        }

        private static readonly Regex UserMentionRegex = new(@"<@!?(\d+)>", RegexOptions.Compiled);
        private static readonly Regex RoleMentionRegex = new(@"<@&(\d+)>", RegexOptions.Compiled);
        private static readonly Regex ChannelMentionRegex = new(@"<#(\d+)>", RegexOptions.Compiled);
        // AI 照抄「@名稱(<@id>)」時還原成單純的 <@id>
        private static readonly Regex EchoedMentionRegex = new(@"@[^\s@()（）<>]{1,40}[（(]\s*(<@!?\d+>)\s*[)）]", RegexOptions.Compiled);

        /// <summary>
        /// 把 Discord 原始提及換成看得懂的名稱：
        /// 使用者 → @伺服器暱稱(&lt;@id&gt;)、身分組 → @身分組名、頻道 → #頻道名。找不到的保持原樣。
        /// </summary>
        // 不在快取裡的成員用 REST 查到的暱稱：上限 500 筆、1 小時過期（不開 AlwaysDownloadUsers，省記憶體）
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Guild, ulong User), (string Name, DateTime At)> _memberNameCache = new();

        private static async Task<string> GetMemberNameAsync(SocketGuild guild, ulong id)
        {
            var cachedMember = guild.GetUser(id);
            if (cachedMember != null) return cachedMember.DisplayName ?? cachedMember.Username;

            if (_memberNameCache.TryGetValue((guild.Id, id), out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromHours(1))
                return hit.Name;
            try
            {
                var member = await ((IGuild)guild).GetUserAsync(id, CacheMode.AllowDownload);
                var name = member == null ? null : (member.Nickname ?? member.GlobalName ?? member.Username);
                if (_memberNameCache.Count > 500) _memberNameCache.Clear();
                _memberNameCache[(guild.Id, id)] = (name, DateTime.UtcNow);
                return name;
            }
            catch { return null; }
        }

        private static async Task<string> ResolveMentionsAsync(string text, SocketGuild guild)
        {
            if (string.IsNullOrEmpty(text) || guild == null || text.IndexOf('<') < 0) return text;

            // 先查好所有被 @ 的人的名稱，再一次替換
            var names = new Dictionary<ulong, string>();
            foreach (Match m in UserMentionRegex.Matches(text))
                if (ulong.TryParse(m.Groups[1].Value, out var uid) && !names.ContainsKey(uid))
                    names[uid] = await GetMemberNameAsync(guild, uid);

            text = UserMentionRegex.Replace(text, m =>
                ulong.TryParse(m.Groups[1].Value, out var id) && names.TryGetValue(id, out var name) && !string.IsNullOrEmpty(name)
                    ? $"@{name}(<@{id}>)"
                    : m.Value);
            text = RoleMentionRegex.Replace(text, m =>
                ulong.TryParse(m.Groups[1].Value, out var id) && guild.GetRole(id) is { } role ? $"@{role.Name}" : m.Value);
            text = ChannelMentionRegex.Replace(text, m =>
                ulong.TryParse(m.Groups[1].Value, out var id) && guild.GetChannel(id) is { } ch ? $"#{ch.Name}" : m.Value);
            return text;
        }

        private static string CleanResponse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;

            text = text.Trim();
            text = EchoedMentionRegex.Replace(text, "$1");

            // 移除 reasoning model 的思考區塊（Qwen3、Nemotron reasoning 等）
            text = Regex.Replace(text, @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<thinking>[\s\S]*?</thinking>", "", RegexOptions.IgnoreCase);
            // 被 max token 截斷、沒有結尾標籤的思考區塊：從開頭標籤以後全部丟掉
            text = Regex.Replace(text, @"<think(ing)?>[\s\S]*$", "", RegexOptions.IgnoreCase);

            text = Regex.Replace(text, @"^\s*[\[\(【]?\s*(爽世|soyo|Soyo|SOYO|長崎爽世)\s*[\]\)】]?\s*[:：]\s*", "");
            // 模型模仿對話格式、自己幫使用者接話：從「使用者名稱:」開始（不是開頭的話）之後全部截掉，
            // 以前只刪掉那一行，會把模型捏造的「使用者發言」留在爽世的回覆裡
            var fakeTurn = Regex.Match(text, @"(^|\n)\s*使用者名稱\s*[:：]");
            if (fakeTurn.Success && fakeTurn.Index > 0)
                text = text[..fakeTurn.Index];
            text = Regex.Replace(text, @"使用者名稱\s*[:：].*", "", RegexOptions.Multiline);
            text = Regex.Replace(text, @"^\s*訊息\s*[:：]\s*", "", RegexOptions.Multiline);
            text = Regex.Replace(text, @"\n{3,}", "\n\n");

            if (text.Length > 1800) text = text.Substring(0, 1800) + "…";

            return text.Trim();
        }

        /// <summary>
        /// 清理摘要文字：移除 Markdown 格式、過度冗餘的用詞、多餘的標點
        /// </summary>
        private static string CleanSummary(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;

            text = text.Trim();

            // 移除 Markdown 格式標記
            text = Regex.Replace(text, @"\*\*(.+?)\*\*", "$1");  // **粗體**
            text = Regex.Replace(text, @"\*(.+?)\*", "$1");      // *斜體*
            text = Regex.Replace(text, @"^#+\s*", "", RegexOptions.Multiline);  // # 標題
            text = Regex.Replace(text, @"^[-*]\s+", "• ", RegexOptions.Multiline);  // 統一條列符號

            // 移除常見的冗餘用詞
            text = text.Replace("（後來）", "");
            text = text.Replace("(後來)", "");
            text = text.Replace("【後來】", "");
            text = text.Replace("之後", "，");
            text = text.Replace("接著", "，");
            text = text.Replace("隨後", "，");

            // 移除多餘的空白和換行
            text = Regex.Replace(text, @"\n{3,}", "\n\n");
            text = Regex.Replace(text, @"\s+", " ");
            text = Regex.Replace(text, @"^\s*•\s*", "", RegexOptions.Multiline);  // 移除獨立條列符號

            return text.Trim();
        }

        private static string Truncate(string s, int len)
            => string.IsNullOrEmpty(s) || s.Length <= len ? s : s.Substring(0, len) + "...";

        /// <summary>
        /// 強制以 UTF-8 讀取 response body，避免部分 provider 不填/填錯 charset 導致變亂碼。
        /// </summary>
        private static async Task<string> ReadAsUtf8StringAsync(HttpResponseMessage response)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes == null || bytes.Length == 0) return string.Empty;
            return Encoding.UTF8.GetString(bytes);
        }

        /// <summary>
        /// 粗略判斷是否為 mojibake：出現 replacement char、或出現大量「UTF-8 bytes 被誤解成 Big5」的典型字元。
        /// </summary>
        private static bool IsLikelyMojibake(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            // 明顯誤解碼
            int replacementCount = 0;
            int suspiciousCjkCount = 0;
            int totalCjk = 0;
            int totalNonAscii = 0;

            foreach (var ch in text)
            {
                if (ch == '?') replacementCount++;
                if (ch > 0x7F) totalNonAscii++;

                // CJK 統一漢字
                if (ch >= 0x4E00 && ch <= 0x9FFF)
                {
                    totalCjk++;
                    // 「UTF-8 被 Big5 誤解」時常出現的罕用字?間：泰半以上落在 U+8000–U+9FFF、
                    // 並伴隨 0x40–0x7E ASCII 混在中間 (比如 "?n@")。這邊實作最讀得出來的條件。
                    if (ch >= 0x8000) suspiciousCjkCount++;
                }
            }

            // 規則 1：出現 2 個以上 replacement char
            if (replacementCount >= 2) return true;

            // 規則 2：CJK 字數 >= 3 且全部落在可疑區間，同時並伴 ASCII 長度對比 → 几乎可以確定是 UTF-8→Big5 mojibake
            if (totalCjk >= 3 && suspiciousCjkCount == totalCjk)
            {
                // 如果全都在可疑區且几乎沒有賣際常用字，視為亂碼
                return true;
            }

            return false;
        }

        /// <summary>
        /// 嘗試從 OpenRouter 的 429 回應或 Retry-After header 解析等待毫秒數。
        /// </summary>
        private static int ParseRetryAfterMs(string body, HttpResponseMessage response)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("error", out var err) &&
                        err.TryGetProperty("metadata", out var meta))
                    {
                        if (meta.TryGetProperty("retry_after_seconds_raw", out var raw) &&
                            raw.ValueKind == JsonValueKind.Number)
                        {
                            return (int)Math.Ceiling(raw.GetDouble() * 1000);
                        }
                        if (meta.TryGetProperty("retry_after_seconds", out var sec) &&
                            sec.ValueKind == JsonValueKind.Number)
                        {
                            return sec.GetInt32() * 1000;
                        }
                    }
                }
            }
            catch { }

            if (response.Headers.RetryAfter?.Delta is TimeSpan d)
                return (int)d.TotalMilliseconds;

            return 0;
        }
    }
}
