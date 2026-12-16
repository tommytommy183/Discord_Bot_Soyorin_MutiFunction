using Discord;
using Discord.Audio;
using Discord.Commands;
using Discord.Interactions;
using Discord.WebSocket;
using InstagramApiSharp.Classes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MusicBot2.Helpers;
using MusicBot2.Service;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using RiotSharp.Endpoints.StatusEndpoint;
using System;
using System.Globalization;
using System.Collections.Concurrent;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static System.Net.Mime.MediaTypeNames;

public class Program
{
    #region 變數
    // 配對狀態覆蓋：有人在找對戰時設為 true，阻止正常狀態循環覆蓋
    public static bool MatchmakingStatusOverride = false;
    public static string MatchmakingStatusText = "";

    private DiscordSocketClient? _client;
    private CommandService? _commands;
    private IAudioClient? _audioClient = null;
    private Queue<string> _songQueue = new Queue<string>();
    private bool _isPlaying = false;
    private String _NowPlayingSongUrl = "";
    private String _NowPlayingSongID = "";
    private String _NowPlayingSongName = "";
    private bool _isSkipRequest = false;
    private string _LoopingSongUrl = "";
    private List<string> _SongBeenPlayedList = new List<string>();
    GetChampService champService;
    private bool _isRelatedOn = false;
    private SocketGuildUser? _uuser;
    private bool _RelateSwitch = true;
    private bool _isEarRapeOn = false;
    private InteractionService? _interactionService;
    private IServiceProvider? _services;
    private GoogleAIStudioService _googleAIStudioService;
    private OpenRouterService _openRouterService;
    private SetTextService _setTextService;
    private FreeDuelService _freeDuelSvc;
    private TRPGService _trpgService;
    private FishAudioService _fishAudioService;
    private GroqWhisperService _groqWhisperService;
    private string _cookie;
    private bool _isTtsEnabled = false; // TTS 開關
    public bool IsTtsEnabled => _isTtsEnabled;
    public void ToggleTts() => _isTtsEnabled = !_isTtsEnabled;
    private List<ulong> passBotList = new List<ulong>
    {   1499768328586002473, //魚骨頭
        1531250143435948062,
        1536702526156443748,
        1314468861445410857,//我的新custom bot
        1286491383426711563, //soyo自己的，這樣才能讀到之前的訊息
    }; // 這裡放置要排除的 Bot ID
    #endregion

    #region 基礎設定
    public static Task Main(string[] args) => new Program().RunBotAsync();
    public async Task RunBotAsync()
    {
        var config = new DiscordSocketConfig
        {
            LogLevel = LogSeverity.Warning,
            EnableVoiceDaveEncryption = false, // Northflank build 環境無法連 GitHub，無法編譯 libdave；此 bot 不需要語音 E2E 加密
            GatewayIntents = GatewayIntents.GuildMessages |
                             GatewayIntents.MessageContent |
                             GatewayIntents.Guilds |
                             GatewayIntents.GuildVoiceStates |
                             GatewayIntents.GuildMessageReactions |
                             GatewayIntents.GuildMembers
        };

        var builder = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
            .AddEnvironmentVariables(); // 加這行

        IConfiguration configer = builder.Build();
        string token = configer["Discord:Token"];
        string googleAIStudioApiKey = configer["GoogleAIStudio:dcBotKey1"];
        string googleAIStudioApiKey2 = configer["GoogleAIStudio:dcBotKey2"];
        string openRouterApiKey = configer["Openrouter:ApiKey1"];
        string tavilyApiKey = configer["Tavily:ApiKey"];
        string fishAudioApiKey = configer["FishAudio:ApiKey"];
        string groqApiKey = configer["Groq:ApiKey"];
        _cookie = configer["YT_DLP_COOKIES"];

        string redisConn = configer["Redis:ConnectionString"];
        string googleAIStudioApiKey3 = configer["GoogleAIStudio:dcBotKey3"] ?? "";
        string allGoogleKeys = string.Join(",",
            new[] { googleAIStudioApiKey, googleAIStudioApiKey2, googleAIStudioApiKey3 }
            .Where(k => !string.IsNullOrWhiteSpace(k)));
        var setTextService = new SetTextService(redisConn);
        // 初始化 rewards list 到 Redis（若為空則自動 seed）
        _ = Task.Run(async () =>
        {
            try
            {
                var redisForRewards = MusicBot2.Helpers.RedisConnection.Get(redisConn);
                await MusicBot2.Helpers.RewardsHelpers.InitializeAsync(redisForRewards.GetDatabase());
                Console.WriteLine("[Rewards] Redis rewards list initialized.");
            }
            catch (Exception ex) { Console.WriteLine($"[Rewards] Redis init failed: {ex.Message}"); }
        });

        _client = new DiscordSocketClient(config);
        _commands = new CommandService();
        _interactionService = new InteractionService(_client);
        string elevenLabsApiKey = configer["ElevenLabs:ApiKey"];

        // 設置依賴注入
        _services = new ServiceCollection()
            .AddSingleton(_client)
            .AddSingleton(_interactionService)
            .AddSingleton(this)
            .AddSingleton<WordGuessingService>()
            .AddSingleton<MineGameService>()
            .AddSingleton<RubiksCubeService>()
            .AddSingleton<GetChampService>()
            .AddSingleton<OldMaidService>()
            .AddSingleton<Game1A2BService>()
            .AddSingleton<Game2048Service>()
            .AddSingleton<Pick2Service>()
            .AddSingleton<PokeService>()
            .AddSingleton<ValorantService>()
            .AddSingleton<AIImageService>()
            .AddSingleton<FgoGuessService>()
            .AddSingleton<UselessApiService>()
            .AddSingleton<NekoBotService>()
            .AddSingleton<WaifuImService>()
            .AddSingleton<WaifuPicsService>()
            .AddSingleton<RVC_Service>()
            .AddSingleton<SetTextService>(setTextService)
            .AddSingleton<ElevenLabsService>(sp =>
                new ElevenLabsService(
                    sp.GetRequiredService<DiscordSocketClient>(),
                    elevenLabsApiKey
                ))
            .AddSingleton<GoogleAIStudioService>(sp =>
                new GoogleAIStudioService(googleAIStudioApiKey, googleAIStudioApiKey2)
                )
            .AddSingleton<OpenRouterService>(sp =>
                {
                    // AI:Provider = "google" → 使用 Google AI Studio；其他/未設定 → OpenRouter
                    string aiProvider = configer["AI:Provider"] ?? "openrouter";
                    // 主聊天 provider：google → 傳 googleKey；否則傳 null（用 OpenRouter）
                    string googleKey = aiProvider.Equals("google", StringComparison.OrdinalIgnoreCase)
                        ? allGoogleKeys : null;
                    // visionGoogleKeys 固定傳入，供 DescribeImageAsync 讀圖，不影響主聊天 provider
                    return new OpenRouterService(openRouterApiKey, redisConn, tavilyApiKey, googleKey, allGoogleKeys);
                })
            .AddSingleton<TRPGService>(sp =>
                  new TRPGService(openRouterApiKey, redisConn)
                  )
            .AddSingleton<JikanAnimeService>()
            .AddSingleton<PokeGameService>(sp =>
                new PokeGameService(redisConn, sp.GetRequiredService<OpenRouterService>(), _client)
                )
            .AddSingleton<LyrisService>()
            .AddSingleton<LyricsDisplayService>()
            .AddSingleton<LyricsGameService>(sp => new LyricsGameService(configer, MusicBot2.Helpers.RedisConnection.Get(redisConn)))
            .AddSingleton<FishAudioService>(sp =>
                new FishAudioService(fishAudioApiKey))
            .AddSingleton<GroqWhisperService>(sp =>
                new GroqWhisperService(groqApiKey))
            .AddSingleton<PokeTowerService>(sp =>
                new PokeTowerService(redisConn, sp.GetService<OpenRouterService>(), sp.GetService<GetChampService>()))
              .AddSingleton<HolyGrailTowerService>(sp => new HolyGrailTowerService(redisConn))
              .AddSingleton<YgoDuelService>(sp => new YgoDuelService(redisConn, sp.GetRequiredService<OpenRouterService>(), _client))
              .AddSingleton<FreeDuelService>(sp => new FreeDuelService(redisConn, sp.GetRequiredService<OpenRouterService>(), _client, sp.GetRequiredService<YgoDuelService>()))
              .AddSingleton<LOLService>(sp => new LOLService(Environment.GetEnvironmentVariable("RIOT_APIKEY") ?? "", redisConn))
              .AddSingleton<TFTService>(sp => new TFTService(Environment.GetEnvironmentVariable("RIOT_APIKEY") ?? ""))
              .BuildServiceProvider();

        _googleAIStudioService = _services.GetRequiredService<GoogleAIStudioService>();
        _openRouterService = _services.GetRequiredService<OpenRouterService>();
        _openRouterService.SetValorantService(_services.GetRequiredService<ValorantService>());
        _openRouterService.SetLolService(_services.GetRequiredService<LOLService>());
        _openRouterService.SetTftService(_services.GetRequiredService<TFTService>());
        _setTextService = _services.GetRequiredService<SetTextService>();
        _freeDuelSvc = _services.GetRequiredService<FreeDuelService>();
        _trpgService = _services.GetRequiredService<TRPGService>();
        _fishAudioService = _services.GetRequiredService<FishAudioService>();
        _groqWhisperService = _services.GetRequiredService<GroqWhisperService>();

        _client.MessageReceived += MessageReceivedHandler;
        _client.Log += Log;
        _client.Ready += ClientReady;
        _client.InteractionCreated += InteractionCreated;

        _ = SetBotStatusAsync(_client);

        // ── Activity HTTP API（供 Discord Embedded Activity 前端呼叫）──
        int activityApiPort = int.TryParse(Environment.GetEnvironmentVariable("ACTIVITY_API_PORT"), out var p) ? p : 5000;
        _ = MusicBot2.ActivityApi.ActivityApiHost.StartAsync(_services, activityApiPort);

        await _client.LoginAsync(TokenType.Bot, token);
        await _client.StartAsync();
        await Task.Delay(-1);
    }


    #endregion

    #region 額外的handler
    private async Task InteractionCreated(SocketInteraction interaction)
    {
        try
        {
        if (interaction is SocketMessageComponent component)
        {
            // 處理踩地雷按鈕
            if (component.Data.CustomId.StartsWith("mine_"))
            {
                var parts = component.Data.CustomId.Split('_');
                if (parts.Length == 4)
                {
                    ulong userId = ulong.Parse(parts[1]);
                    int x = int.Parse(parts[2]);
                    int y = int.Parse(parts[3]);

                    // 只有開局的人能踩（以前別人點會用「點的人」的遊戲，沒有遊戲還會把整個盤面洗掉）
                    if (component.User.Id != userId)
                    {
                        await component.RespondAsync("❌ 這不是你的地圖，用 `/mine` 開一局自己的吧", ephemeral: true);
                        return;
                    }

                    var mineService = _services.GetService<MineGameService>();
                    var (newComponent, embed, gameOver) = await mineService.HandleButtonClick(component, x, y);
                    if (newComponent == null)
                    {
                        // 找不到遊戲 / 出錯：不要把盤面清掉，只回給自己看
                        await component.RespondAsync(embed: embed, ephemeral: true);
                        return;
                    }

                    await component.UpdateAsync(msg =>
                    {
                        msg.Embed = embed;
                        msg.Components = newComponent?.Build();
                    });
                }
            }
            // ✅ 新增魔術方塊按鈕處理
            else if (component.Data.CustomId.StartsWith("cube_"))
            {
                var parts = component.Data.CustomId.Split('_');
                if (parts.Length == 3)  // ✅ 改為3個部分
                {
                    // ❌ 移除這行: ulong userId = ulong.Parse(parts[1]);
                    string action = parts[1];      // ✅ action 在第二位
                    bool clockwise = parts[2] == "1"; // ✅ clockwise 在第三位

                    var cubeService = _services.GetService<RubiksCubeService>();

                    if (action == "RESET")
                    {
                        var (comp, emb) = cubeService.ResetGame(component.Channel.Id);
                        await component.UpdateAsync(msg =>
                        {
                            msg.Embed = emb;
                            msg.Components = comp.Build();
                        });
                    }
                    else if (action == "END")
                    {
                        var emb = cubeService.EndGame(component.Channel.Id);
                        await component.UpdateAsync(msg =>
                        {
                            msg.Embed = emb;
                            msg.Components = null;
                        });
                    }
                    else
                    {
                        var (comp, emb) = await cubeService.HandleRotation(component, action, clockwise);
                        await component.UpdateAsync(msg =>
                        {
                            msg.Embed = emb;
                            msg.Components = comp?.Build();
                        });
                    }
                }
            }
            // 處理 2048 遊戲按鈕
            else if (component.Data.CustomId.StartsWith("2048_"))
            {
                var parts = component.Data.CustomId.Split('_');
                if (parts.Length >= 2)
                {
                    string direction = parts[1];
                    var user = component.User as SocketGuildUser;
                    var game2048Service = _services.GetService<Game2048Service>();
                    var (newComponent, embed) = await game2048Service.HandleButtonClick(component, direction, user.DisplayName);

                    await component.UpdateAsync(msg =>
                    {
                        msg.Embed = embed;
                        msg.Components = newComponent?.Build();
                    });
                }
            }
            // 殘酷二選一題目查詢分頁
            else if (component.Data.CustomId.StartsWith("pick2_search_"))
            {
                await component.DeferAsync();
                var raw = component.Data.CustomId["pick2_search_".Length..];
                var sepIdx = raw.IndexOf('_');
                var page = int.Parse(raw[..sepIdx]);
                var keyword = raw[(sepIdx + 1)..];
                var pick2Service = _services.GetService<Pick2Service>();
                var (embeds, newComp) = await pick2Service.SearchPostsAsync(keyword, page);
                await component.Message.ModifyAsync(msg =>
                {
                    msg.Embeds = embeds;
                    msg.Components = newComp.Build();
                });
            }
            // 殘酷二選一：點「開始遊戲 ①~⑤」→ 彈出選人數 ephemeral
            else if (component.Data.CustomId.StartsWith("pick2_startmenu_"))
            {
                var raw = component.Data.CustomId["pick2_startmenu_".Length..];
                var lastU = raw.LastIndexOf('_');
                var serial = raw[..lastU];
                var maxCount = int.Parse(raw[(lastU + 1)..]);

                // 建立人數選項：8/16/32 若 <= maxCount，最後加全部
                var countOptions = new[] { 8, 16, 32 }.Where(c => c < maxCount).ToList();
                countOptions.Add(maxCount);

                var searchMsgId = component.Message.Id;
                var countComp = new ComponentBuilder();
                for (int i = 0; i < countOptions.Count && i < 5; i++)
                {
                    var c = countOptions[i];
                    var label = c == maxCount ? $"全部 ({c} 題)" : $"{c} 題";
                    countComp.WithButton(label, $"pick2_startgame_{serial}_{c}_{searchMsgId}", ButtonStyle.Primary, row: 0);
                }
                countComp.WithButton("取消", "pick2_cancel_count", ButtonStyle.Secondary, row: 1);

                await component.RespondAsync("選擇參賽選手數量：", components: countComp.Build(), ephemeral: true);
            }
            // 殘酷二選一：確認人數 → 開始遊戲
            else if (component.Data.CustomId.StartsWith("pick2_startgame_"))
            {
                await component.DeferAsync(ephemeral: true);

                // 解析 ID：pick2_startgame_{serial}_{count}_{searchMsgId}
                var raw = component.Data.CustomId["pick2_startgame_".Length..];
                var lastU = raw.LastIndexOf('_');
                var searchMsgId = ulong.Parse(raw[(lastU + 1)..]);
                var withoutMsg = raw[..lastU];
                var secondLastU = withoutMsg.LastIndexOf('_');
                var count = int.Parse(withoutMsg[(secondLastU + 1)..]);
                var serial = withoutMsg[..secondLastU];

                var pick2Service = _services.GetService<Pick2Service>();
                var parentChannelId = component.Channel.Id;
                var (imageMessage, gameComp, embed) = await pick2Service.StartGameAsync(parentChannelId, serial, count);

                // 取得搜尋訊息（作為 thread 起點）
                IUserMessage searchMsg = null;
                try { searchMsg = await component.Channel.GetMessageAsync(searchMsgId) as IUserMessage; } catch { }

                // 建立 thread：嘗試 OneWeek，失敗降為 OneDay
                IThreadChannel thread = null;
                if (component.Channel is ITextChannel textCh)
                {
                    async Task<IThreadChannel> TryCreate(ThreadArchiveDuration dur) =>
                        searchMsg != null
                            ? await textCh.CreateThreadAsync($"殘酷二選一 · {serial}", ThreadType.PublicThread, dur, searchMsg)
                            : await textCh.CreateThreadAsync($"殘酷二選一 · {serial}", ThreadType.PublicThread, dur);
                    try { thread = await TryCreate(ThreadArchiveDuration.OneWeek); }
                    catch { try { thread = await TryCreate(ThreadArchiveDuration.OneDay); } catch { } }
                }

                IMessageChannel targetCh = (IMessageChannel)thread ?? component.Channel;
                var imageMsg2 = await targetCh.SendMessageAsync(imageMessage);
                var voteMsg = await targetCh.SendMessageAsync(embed: embed, components: gameComp?.Build());

                pick2Service.SetMessageIds(parentChannelId, imageMsg2.Id, voteMsg.Id);
                if (thread != null) pick2Service.SetThreadId(parentChannelId, thread.Id);

                // 關閉搜尋訊息的按鈕，避免其他人再點
                try { await searchMsg?.ModifyAsync(msg => msg.Components = new ComponentBuilder().Build()); } catch { }

                // 更新 ephemeral
                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Content = "✅ 遊戲已在討論串開始！";
                    msg.Components = new ComponentBuilder().Build();
                });
            }
            // 殘酷二選一：取消選人數
            else if (component.Data.CustomId == "pick2_cancel_count")
            {
                await component.UpdateAsync(msg =>
                {
                    msg.Content = "已取消。";
                    msg.Components = new ComponentBuilder().Build();
                });
            }
            // 處理二選一遊戲按鈕
            else if (component.Data.CustomId.StartsWith("pick2_"))
            {
                // 立即延遲回應，避免 3 秒超時
                await component.DeferAsync();

                var parts = component.Data.CustomId.Split('_');
                if (parts.Length >= 2)
                {
                    string action = parts[1];
                    var pick2Service = _services.GetService<Pick2Service>();

                    if (action == "vote" && parts.Length >= 3)
                    {
                        int choice = int.Parse(parts[2]);
                        var (imageMessage, newComponent, embed, gameOver, autoAdvanced) = await pick2Service.HandleVoteAsync(component, choice);

                        // 先更新投票訊息（快）
                        await component.Message.ModifyAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = newComponent?.Build();
                        });

                        // 再更新圖片訊息（慢，但不影響互動）
                        var gameState = pick2Service.GetGameState(component.Channel.Id);
                        if (gameState != null && gameState.ImageMessageId != 0)
                        {
                            try
                            {
                                var imageMsg = await component.Channel.GetMessageAsync(gameState.ImageMessageId);
                                if (imageMsg is IUserMessage userMsg)
                                {
                                    await userMsg.ModifyAsync(msg => msg.Content = imageMessage);
                                }
                            }
                            catch { /* 忽略圖片訊息更新失敗 */ }
                        }
                    }
                    else if (action == "threshold")
                    {
                        // Select menu：component.Data.Values[0] 是選到的值
                        int threshold = int.Parse(component.Data.Values.FirstOrDefault() ?? "0");
                        pick2Service.SetThreshold(component.Channel.Id, threshold);

                        // 刷新 embed（顯示新門檻）
                        var gameState = pick2Service.GetGameState(component.Channel.Id);
                        if (gameState != null)
                        {
                            var newComponent2 = pick2Service.BuildVoteButtonsPublic(gameState);
                            var embed2 = pick2Service.BuildRoundEmbedPublic(gameState);
                            await component.Message.ModifyAsync(msg =>
                            {
                                msg.Embed = embed2;
                                msg.Components = newComponent2?.Build();
                            });
                        }
                    }
                    else if (action == "finish")
                    {
                        var (imageMessage, newComponent, embed) = await pick2Service.FinishRoundAsync(component.Channel.Id);

                        // 先更新投票訊息
                        await component.Message.ModifyAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = newComponent?.Build();
                        });

                        // 再更新圖片訊息
                        var gameState = pick2Service.GetGameState(component.Channel.Id);
                        if (gameState != null && gameState.ImageMessageId != 0)
                        {
                            try
                            {
                                var imageMsg = await component.Channel.GetMessageAsync(gameState.ImageMessageId);
                                if (imageMsg is IUserMessage userMsg)
                                {
                                    await userMsg.ModifyAsync(msg => msg.Content = imageMessage);
                                }
                            }
                            catch { /* 忽略圖片訊息更新失敗 */ }
                        }
                    }
                    else if (action == "reset")
                    {
                        pick2Service.ResetGame(component.Channel.Id);

                        var embed = new EmbedBuilder()
                        {
                            Title = "🔄 遊戲已重置",
                            Description = "請使用 `/pick2` 指令開始新的遊戲",
                            Color = Color.Green
                        }.Build();

                        await component.Message.ModifyAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = new ComponentBuilder().Build();
                        });
                    }
                }
            }
            else if (component.Data.CustomId.StartsWith("oldmaid_draw_"))
            {
                // 立即延遲回應
                await component.DeferAsync();

                var position = int.Parse(component.Data.CustomId.Split('_')[2]);
                var oldMaidService = _services.GetService<OldMaidService>();
                var (message, newComponent, needFollowup, followupMessage) = await oldMaidService.DrawCard(
                    component.Channel,
                    component.User as SocketGuildUser,
                    position
                );

                // 使用 ModifyOriginalResponseAsync 更新原訊息，而不是發新訊息
                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Content = message;
                    msg.Components = newComponent?.Build();
                });

                // 如果需要後續訊息（電腦玩家的回合）
                if (needFollowup && !string.IsNullOrEmpty(followupMessage))
                {
                    await Task.Delay(500); // 稍微延遲讓玩家看到上一個動作

                    var finalComponent = oldMaidService.GetDrawButtons(component.Channel);

                    // 再次更新同一個訊息
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = message + "\n\n" + followupMessage;
                        msg.Components = finalComponent?.Build();
                    });
                }
            }
            // 處理動畫猜謎按鈕（第一次：anime_guess_{sel}_{cor}_{name}；第二次：anime_guess_r2_{sel}_{cor}_{name}）
            else if (component.Data.CustomId.StartsWith("anime_guess_"))
            {
                await component.DeferAsync();

                bool isR2 = component.Data.CustomId.StartsWith("anime_guess_r2_");
                // r2 格式: anime_guess_r2_{sel}_{cor}_{name} → Split('_') → [anime,guess,r2,sel,cor,name]
                // 一般格式: anime_guess_{sel}_{cor}_{name}   → Split('_') → [anime,guess,sel,cor,name]
                var parts = component.Data.CustomId.Split('_');
                int offset = isR2 ? 3 : 2; // r2 多一個 "r2" segment
                if (parts.Length >= offset + 2)
                {
                    if (int.TryParse(parts[offset], out int selectedId)
                        && int.TryParse(parts[offset + 1], out int correctId))
                    {
                        // 新格式不帶名稱（由 service 從按鈕 label 反查）；舊訊息仍可能帶名稱
                        string correctName = parts.Length > offset + 2 ? string.Join("_", parts.Skip(offset + 2)) : null;

                        var jikanService = _services.GetService<JikanAnimeService>();
                        var (embed, newComponent) = await jikanService.HandleButtonClickAsync(
                            component, selectedId, correctId, correctName, isFirstAttempt: !isR2);

                        await component.ModifyOriginalResponseAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = newComponent?.Build();
                        });
                    }
                }
            }

            // 處理 FGO 猜謎按鈕（fgo_guess_{channelId}_{optionIndex}）
            else if (component.Data.CustomId.StartsWith("fgo_guess_"))
            {
                await component.DeferAsync();
                var parts = component.Data.CustomId.Split('_');
                // parts: ["fgo","guess",channelId,optionIndex]
                if (parts.Length == 4
                    && ulong.TryParse(parts[2], out ulong fgoChannelId)
                    && int.TryParse(parts[3], out int optionIdx))
                {
                    var fgoSvc = _services.GetRequiredService<FgoGuessService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var userName = guildUser?.DisplayName ?? component.User?.Username ?? "某人";
                    var (resultEmbed, resultComp) = await fgoSvc.HandleAnswerAsync(fgoChannelId, component.User.Id, userName, optionIdx);
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Embed = resultEmbed;
                        msg.Components = resultComp?.Build();
                    });
                }
            }
            // 遊戲王決鬥按鈕
            else if (component.Data.CustomId.StartsWith("ygo_"))
            {
                await component.DeferAsync();
                var ygoSvc = _services.GetRequiredService<YgoDuelService>();
                var cid    = component.ChannelId ?? 0;
                var uid    = component.User.Id;
                var parts  = component.Data.CustomId.Split('_');

                (Embed? embed, ComponentBuilder? comp) result = (null, null);

                if (component.Data.CustomId.StartsWith("ygo_draw_"))
                    result = await ygoSvc.DrawCardAsync(cid, uid);
                else if (component.Data.CustomId.StartsWith("ygo_phase_"))
                    result = await ygoSvc.AdvancePhaseAsync(cid, uid);
                else if (component.Data.CustomId.StartsWith("ygo_endturn_"))
                    result = await ygoSvc.EndTurnAsync(cid, uid);
                else if (component.Data.CustomId.StartsWith("ygo_board_"))
                    result = await ygoSvc.GetBoardAsync(cid);
                else if (component.Data.CustomId.StartsWith("ygo_hand_"))
                {
                    var (handEmbed, handComp) = await ygoSvc.GetHandEmbedAsync(cid, uid, 0);

                    // 若已有手牌訊息 → 直接 edit，不新增
                    var existingDuel = await ygoSvc.GetDuelStateAsync(cid);
                    if (existingDuel?.HandMessageId > 0 && _client.GetChannel(cid) is IMessageChannel hCh)
                    {
                        try
                        {
                            if (await hCh.GetMessageAsync(existingDuel.HandMessageId) is IUserMessage existMsg)
                            {
                                await existMsg.ModifyAsync(m => { m.Embed = handEmbed; m.Components = handComp.Build(); });
                                await component.DeferAsync();
                                return;
                            }
                        }
                        catch { }
                    }

                    // 第一次或舊訊息找不到 → 新建 followup 並儲存 ID
                    var newMsg = await component.FollowupAsync(embed: handEmbed, components: handComp.Build());
                    await ygoSvc.SetHandMessageIdAsync(cid, newMsg.Id);
                }
                else if (component.Data.CustomId.StartsWith("ygo_cardimg_"))
                {
                    // ygo_cardimg_{duelId}_{handIdx} — 更新手牌訊息以顯示所選卡圖
                    int idx = int.Parse(parts[^1]);
                    result = await ygoSvc.GetHandEmbedAsync(cid, uid, idx);
                }
                else if (component.Data.CustomId.StartsWith("ygo_stmenu_"))
                {
                    var menuResult = await ygoSvc.ShowSetSTMenuAsync(cid, uid);
                    if (menuResult.component.Build().Components.Count == 0)
                        await component.FollowupAsync(embed: menuResult.embed);
                    else
                        result = menuResult;
                }
                else if (component.Data.CustomId.StartsWith("ygo_stact_"))
                {
                    // ygo_stact_{duelId}_{stZone}
                    int zone = int.Parse(parts[^1]);
                    result = await ygoSvc.ActivateSetSTAsync(cid, uid, zone);
                }
                else if (component.Data.CustomId.StartsWith("ygo_costdown_"))
                {
                    // ygo_costdown_{duelId}_{discardIdx}
                    int idx = int.Parse(parts[^1]);
                    result = await ygoSvc.ConfirmCostDownDiscardAsync(cid, uid, idx);
                }
                else if (component.Data.CustomId.StartsWith("ygo_fdcardimg_"))
                {
                    // ygo_fdcardimg_{channelId}_{cardIdx}
                    int idx = int.Parse(parts[^1]);
                    var (fdImgEmbed, fdImgComp) = await _freeDuelSvc.GetFreeDuelHandEmbedAsync(cid, uid, idx);
                    result = (fdImgEmbed, fdImgComp);
                }
                else if (component.Data.CustomId.StartsWith("ygo_fdhand_"))
                {
                    // ygo_fdhand_{channelId} — edit-in-place 手牌訊息
                    var (fdHandEmbed, fdHandComp) = await _freeDuelSvc.GetFreeDuelHandEmbedAsync(cid, uid, 0);
                    var fdState = await _freeDuelSvc.GetStateAsync(cid);
                    if (fdState?.HandMessageId > 0 && _client.GetChannel(cid) is IMessageChannel fdHCh)
                    {
                        try
                        {
                            if (await fdHCh.GetMessageAsync(fdState.HandMessageId) is IUserMessage existFdMsg)
                            {
                                await existFdMsg.ModifyAsync(m => { m.Embed = fdHandEmbed; m.Components = fdHandComp.Build(); });
                                await component.DeferAsync();
                                return;
                            }
                        }
                        catch { }
                    }
                    var newFdMsg = await component.FollowupAsync(embed: fdHandEmbed, components: fdHandComp.Build());
                    await _freeDuelSvc.SetFreeDuelHandMessageIdAsync(cid, newFdMsg.Id);
                }
                else if (component.Data.CustomId.StartsWith("ygo_surrender_") && !component.Data.CustomId.Contains("confirm"))
                    result = await ygoSvc.SurrenderAsync(cid, uid);
                else if (component.Data.CustomId.StartsWith("ygo_atkselect_"))
                {
                    // ygo_atkselect_{duelId}_{zone}
                    int zone = int.Parse(parts[^1]);
                    result = await ygoSvc.SelectAttackerAsync(cid, uid, zone);
                }
                else if (component.Data.CustomId.StartsWith("ygo_atktarget_"))
                {
                    // ygo_atktarget_{duelId}_{zone|direct}
                    var zoneStr = parts[^1];
                    int? tZone = zoneStr == "direct" ? null : int.Parse(zoneStr);
                    result = await ygoSvc.ConfirmAttackAsync(cid, uid, tZone);
                }
                else if (component.Data.CustomId.StartsWith("ygo_tribute_"))
                {
                    // ygo_tribute_{duelId}_{zone}
                    int zone = int.Parse(parts[^1]);
                    result = await ygoSvc.SelectTributeAsync(cid, uid, zone);
                }
                else if (component.Data.CustomId.StartsWith("ygo_nssummon_"))
                {
                    // ygo_nssummon_{duelId}_{handIdx}  ← 正面召喚確認
                    int idx = int.Parse(parts[^1]);
                    result = await ygoSvc.NormalSummonAsync(cid, uid, idx);
                }
                else if (component.Data.CustomId.StartsWith("ygo_nsset_"))
                {
                    // ygo_nsset_{duelId}_{handIdx}  ← 守備覆蓋確認
                    int idx = int.Parse(parts[^1]);
                    result = await ygoSvc.SetMonsterFromMenuAsync(cid, uid, idx);
                }
                else if (component.Data.CustomId.StartsWith("ygo_ns_"))
                {
                    // ygo_ns_{duelId}_{handIdx}  ← 選牌後先選召喚模式
                    int idx = int.Parse(parts[^1]);
                    result = await ygoSvc.ShowSummonModeAsync(cid, uid, idx);
                }
                else if (component.Data.CustomId.StartsWith("ygo_sc_"))
                {
                    // ygo_sc_{duelId}_{handIdx}
                    int idx = int.Parse(parts[^1]);
                    result = await ygoSvc.SetCardAsync(cid, uid, idx);
                }
                else if (component.Data.CustomId.StartsWith("ygo_act_"))
                {
                    // ygo_act_{duelId}_{handIdx}
                    int idx = int.Parse(parts[^1]);
                    result = await ygoSvc.ActivateSpellAsync(cid, uid, idx);
                }
                // ── 選單類按鈕：成功時更新牌桌，失敗時 FollowupAsync（不砸掉牌桌）──
                else if (component.Data.CustomId.StartsWith("ygo_summonmenu_") ||
                         component.Data.CustomId.StartsWith("ygo_setmenu_")    ||
                         component.Data.CustomId.StartsWith("ygo_activatemenu_")||
                         component.Data.CustomId.StartsWith("ygo_atkselmenu_"))
                {
                    (Embed embed, ComponentBuilder comp) menuResult = component.Data.CustomId switch
                    {
                        var s when s.StartsWith("ygo_summonmenu_")  => await ygoSvc.ShowHandForSummonAsync(cid, uid),
                        var s when s.StartsWith("ygo_setmenu_")     => await ygoSvc.ShowHandForSetAsync(cid, uid),
                        var s when s.StartsWith("ygo_activatemenu_")=> await ygoSvc.ShowHandForActivateAsync(cid, uid),
                        _                                            => await ygoSvc.ShowMonstersForAttackAsync(cid, uid),
                    };
                    // 若是錯誤訊息（component 是空的），用 FollowupAsync 提示，不覆蓋牌桌
                    if (menuResult.comp.Build().Components.Count == 0)
                        await component.FollowupAsync(embed: menuResult.embed);
                    else
                        result = menuResult;
                }

                if (result.embed != null)
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Embed = result.embed;
                        msg.Components = result.comp?.Build();
                    });
                }
            }
            // 處理聖杯塔 Roguelike 按鈕
            else if (component.Data.CustomId.StartsWith("hgwt_"))
            {
                await component.DeferAsync();
                var hgwtSvc = _services.GetRequiredService<HolyGrailTowerService>();
                var (embed, comp) = await hgwtSvc.HandleButtonInteractionAsync(component.User.Id, component.Channel.Id, component.Data.CustomId);
                if (embed != null)
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Embed = embed;
                        msg.Components = comp?.Build();
                    });

                    var visuals = hgwtSvc.ConsumePendingVisuals(component.Channel.Id);
                    foreach (var visual in visuals)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var visualEmbed = new EmbedBuilder()
                                    .WithTitle(visual.Title)
                                    .WithDescription(visual.Description)
                                    .WithImageUrl(visual.ImageUrl)
                                    .WithColor(Color.DarkMagenta)
                                    .Build();

                                var tempMessage = await component.Channel.SendMessageAsync(embed: visualEmbed);
                                await Task.Delay(TimeSpan.FromSeconds(5));
                                await tempMessage.DeleteAsync();
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"[HolyGrailTower] 臨時圖片訊息發送/刪除失敗: {ex.Message}");
                            }
                        });
                    }
                }
            }

            else if (component.Data.CustomId.StartsWith("poke_guess_"))
            {
                await component.DeferAsync();

                var parts = component.Data.CustomId.Split('_');
                if (parts.Length == 5)
                {
                    int selectedId = int.Parse(parts[2]);
                    int correctId = int.Parse(parts[3]);
                    string correctName = parts[4];

                    var pokeService = _services.GetService<PokeService>();
                    var (embed, newComponent) = await pokeService.HandleButtonClickAsync(component, selectedId, correctId, correctName);

                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Embed = embed;
                        msg.Components = newComponent?.Build();
                    });
                }
            }
            else if (component.Data.CustomId.StartsWith("lol_match_") || component.Data.CustomId.StartsWith("lol_back_"))
            {
                await component.DeferAsync();
                var lolService = _services.GetService<LOLService>();
                var id = component.Data.CustomId;
                (Discord.Embed embed, ComponentBuilder comp) result;

                if (id.StartsWith("lol_back_"))
                {
                    var cacheKey = id["lol_back_".Length..];
                    result = lolService.GetOverviewEmbed(cacheKey);
                }
                else
                {
                    // lol_match_{cacheKey}_{index}
                    var rest = id["lol_match_".Length..];
                    var lastUnderscore = rest.LastIndexOf('_');
                    var cacheKey = rest[..lastUnderscore];
                    var index = int.TryParse(rest[(lastUnderscore + 1)..], out var idx) ? idx : 0;
                    result = lolService.GetMatchDetailEmbed(cacheKey, index);
                }

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.comp?.Build();
                });
            }
            else if (component.Data.CustomId.StartsWith("tft_match_") || component.Data.CustomId.StartsWith("tft_back_"))
            {
                await component.DeferAsync();
                var tftService = _services.GetService<TFTService>();
                var id = component.Data.CustomId;
                (Discord.Embed embed, ComponentBuilder comp) result;

                if (id.StartsWith("tft_back_"))
                {
                    var cacheKey = id["tft_back_".Length..];
                    result = tftService.GetOverviewEmbed(cacheKey);
                }
                else
                {
                    // tft_match_{cacheKey}_{index}
                    var rest = id["tft_match_".Length..];
                    var lastUnderscore = rest.LastIndexOf('_');
                    var cacheKey = rest[..lastUnderscore];
                    var index = int.TryParse(rest[(lastUnderscore + 1)..], out var idx) ? idx : 0;
                    result = tftService.GetMatchDetailEmbed(cacheKey, index);
                }

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.comp?.Build();
                });
            }
            else if (component.Data.CustomId.StartsWith("poke_exchange_"))
            {
                await component.DeferAsync();

                var pokeGameService = _services.GetService<PokeGameService>();

                if (component.Data.CustomId.StartsWith("poke_exchange_page_"))
                {
                    // 對方在選 pokemon 畫面換頁: poke_exchange_page_{exchangeKey}_{page}
                    var rest = component.Data.CustomId.Substring("poke_exchange_page_".Length);
                    int cut = rest.LastIndexOf('_');
                    if (cut > 0 && int.TryParse(rest[(cut + 1)..], out int exPage))
                    {
                        var (embed, newComponent) = await pokeGameService.ShowExchangeSelectPageAsync(component, rest[..cut], exPage);
                        if (embed != null)
                            await component.ModifyOriginalResponseAsync(msg =>
                            {
                                msg.Embed = embed;
                                msg.Components = newComponent?.Build();
                            });
                    }
                }
                else if (component.Data.CustomId.Contains("_accept_"))
                {
                    // 對方接受交換 - 顯示選擇Pokemon的按鈕
                    var parts = component.Data.CustomId.Split(new[] { "_accept_" }, StringSplitOptions.None);
                    if (parts.Length == 2)
                    {
                        string exchangeKey = parts[1];
                        var (embed, newComponent, _) = await pokeGameService.HandleExchangeResponseAsync(component, exchangeKey, true);

                        await component.ModifyOriginalResponseAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = newComponent?.Build();
                        });
                    }
                }
                else if (component.Data.CustomId.Contains("_reject_"))
                {
                    // 對方拒絕交換
                    var parts = component.Data.CustomId.Split(new[] { "_reject_" }, StringSplitOptions.None);
                    if (parts.Length == 2)
                    {
                        string exchangeKey = parts[1];
                        var (embed, newComponent, _) = await pokeGameService.HandleExchangeResponseAsync(component, exchangeKey, false);

                        await component.ModifyOriginalResponseAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = newComponent?.Build();
                        });
                    }
                }
                else if (component.Data.CustomId.Contains("_select_"))
                {
                    // 對方選擇Pokemon - 顯示給發起者確認
                    var parts = component.Data.CustomId.Replace("poke_exchange_select_", "").Split('_');
                    if (parts.Length >= 2)
                    {
                        string exchangeKey = string.Join("_", parts.Take(parts.Length - 1));
                        int pokemonIndex = int.Parse(parts[parts.Length - 1]);

                        var (embed, newComponent, _) = await pokeGameService.HandleExchangeResponseAsync(component, exchangeKey, true, pokemonIndex);

                        await component.ModifyOriginalResponseAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = newComponent?.Build();
                        });
                    }
                }
                else if (component.Data.CustomId.Contains("_confirm_"))
                {
                    // 發起者確認交換 - 執行交換
                    var parts = component.Data.CustomId.Split(new[] { "_confirm_" }, StringSplitOptions.None);
                    if (parts.Length == 2)
                    {
                        string exchangeKey = parts[1];
                        var (embed, newComponent, _) = await pokeGameService.HandleExchangeResponseAsync(component, exchangeKey, true);

                        await component.ModifyOriginalResponseAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = newComponent?.Build();
                        });
                    }
                }
                else if (component.Data.CustomId.Contains("_cancel_"))
                {
                    // 發起者取消交換
                    var parts = component.Data.CustomId.Split(new[] { "_cancel_" }, StringSplitOptions.None);
                    if (parts.Length == 2)
                    {
                        string exchangeKey = parts[1];
                        var (embed, newComponent, _) = await pokeGameService.HandleExchangeResponseAsync(component, exchangeKey, false);

                        await component.ModifyOriginalResponseAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = newComponent?.Build();
                        });
                    }
                }
            }
            // ── 撫摸翻頁 poke_pet_pg_{userId}_{page} ─────────────────────────
            else if (component.Data.CustomId.StartsWith("poke_pet_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, pet, pg, userId, page]
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong petPgOwnerId)
                    && int.TryParse(parts[4], out int petPg))
                {
                    if (component.User.Id != petPgOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ShowPetMenuAsync(petPgOwnerId, guildUser?.DisplayName ?? component.User.Username, petPg);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 撫摸 poke_pet_{userId}_{pokemonIdx} ──────────────────────────
            else if (component.Data.CustomId.StartsWith("poke_pet_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, pet, userId, idx]
                if (parts.Length == 4
                    && ulong.TryParse(parts[2], out ulong petOwnerId)
                    && int.TryParse(parts[3], out int petIdx))
                {
                    if (component.User.Id != petOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, _) = await pokeSvc.PetPokemonAsync(petOwnerId, guildUser?.DisplayName ?? component.User.Username, petIdx);
                    if (!embed.Title.StartsWith("❌") && !embed.Title.Contains("今天已經被摸過"))
                    {
                        await component.Channel.SendMessageAsync(embed: embed);
                        await component.ModifyOriginalResponseAsync(msg => { msg.Content = "✅"; msg.Embed = null; msg.Components = new ComponentBuilder().Build(); });
                    }
                    else
                    {
                        await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = new ComponentBuilder().Build(); });
                    }
                }
            }

            // ── 最好夥伴翻頁 poke_bestfriend_pg_{userId}_{page} ─────────────
            else if (component.Data.CustomId.StartsWith("poke_bestfriend_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, bestfriend, pg, userId, page]
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong bfPgOwnerId)
                    && int.TryParse(parts[4], out int bfPg))
                {
                    if (component.User.Id != bfPgOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ShowSetBestFriendMenuAsync(bfPgOwnerId, guildUser?.DisplayName ?? component.User.Username, bfPg);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 設定最好的夥伴 poke_bestfriend_{userId}_{pokemonIdx} ─────────
            else if (component.Data.CustomId.StartsWith("poke_bestfriend_"))
            {
                var parts = component.Data.CustomId.Split('_');
                if (parts.Length == 4
                    && ulong.TryParse(parts[2], out ulong bfOwnerId)
                    && int.TryParse(parts[3], out int bfIdx))
                {
                    if (component.User.Id != bfOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, _) = await pokeSvc.SetBestFriendAsync(bfOwnerId, guildUser?.DisplayName ?? component.User.Username, bfIdx);
                    if (!embed.Title.StartsWith("❌") && !embed.Title.Contains("今天已經被摸過"))
                    {
                        await component.Channel.SendMessageAsync(embed: embed);
                        await component.ModifyOriginalResponseAsync(msg => { msg.Content = "✅"; msg.Embed = null; msg.Components = new ComponentBuilder().Build(); });
                    }
                    else
                    {
                        await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = new ComponentBuilder().Build(); });
                    }
                }
            }

            // ── 造型:
            //   poke_skin_fsel_{userId}_{ticks}_{style}_{back}_{shiny}_{page}   選型態（值 = formId）
            //   poke_skin_ssel_{userId}_{ticks}_{formId}_{back}_{shiny}_{page}  選風格（值 = style）
            //   poke_skin_btn_{act}_{userId}_{ticks}_{formId}_{style}_{back}_{shiny}_{page}
            else if (component.Data.CustomId.StartsWith("poke_skin_"))
            {
                var parts = component.Data.CustomId.Split('_');
                string kind = parts.Length > 2 ? parts[2] : "";
                bool ok = (kind == "fsel" || kind == "ssel") ? parts.Length == 9 : kind == "btn" && parts.Length == 11;
                int o = kind == "btn" ? 4 : 3;
                if (ok && ulong.TryParse(parts[o], out ulong skinUserId) && long.TryParse(parts[o + 1], out long skinTicks))
                {
                    if (component.User.Id != skinUserId)
                    { await component.RespondAsync("❌ 這不是你的 pokemon！", ephemeral: true); return; }

                    int formId = 0, style = 0, page = 0;
                    string picked = component.Data.Values?.FirstOrDefault();
                    if (kind == "fsel") { int.TryParse(picked, out formId); int.TryParse(parts[5], out style); }
                    else if (kind == "ssel") { int.TryParse(parts[5], out formId); int.TryParse(picked, out style); }
                    else { int.TryParse(parts[6], out formId); int.TryParse(parts[7], out style); }
                    bool skinBack = parts[o + (kind == "btn" ? 4 : 3)] == "1";
                    bool skinShiny = parts[o + (kind == "btn" ? 5 : 4)] == "1";
                    int.TryParse(parts[parts.Length - 1], out page);

                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var skinName = (component.User as Discord.WebSocket.SocketGuildUser)?.DisplayName ?? component.User.Username;
                    var act = kind == "btn" ? parts[3] : "view";
                    if (act == "view")
                    {
                        var (embed, comp) = await pokeSvc.ShowSkinMenuAsync(skinUserId, skinName, skinTicks, formId, style, skinBack, skinShiny, page, null);
                        await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp.Build(); });
                    }
                    else
                    {
                        var (embed, comp, appliedNotice, showcase) = await pokeSvc.ApplySkinAsync(skinUserId, skinName, skinTicks, formId, style, skinBack, skinShiny, page, act);
                        await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp.Build(); });

                        // 套用成功：跳一則提示；全部套用則公開給頻道大家看
                        if (appliedNotice != null)
                        {
                            if (showcase != null)
                            {
                                try { await component.Channel.SendMessageAsync(embed: showcase); }
                                catch (Exception ex)
                                {
                                    Console.WriteLine($"[Skin] 公開造型訊息失敗: {ex.Message}");
                                    await component.FollowupAsync(embed: showcase, ephemeral: false);
                                }
                                await component.FollowupAsync($"{appliedNotice}，已經秀給大家看了！", ephemeral: true);
                            }
                            else
                            {
                                await component.FollowupAsync(appliedNotice, ephemeral: true);
                            }
                        }
                    }
                }
            }

            // ── 派工 SelectMenu: poke_work_sel_{userId}_{page} ─────────────
            else if (component.Data.CustomId.StartsWith("poke_work_sel_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, work, sel, userId, page]
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong workSelUserId)
                    && int.TryParse(parts[4], out int workSelPage))
                {
                    if (component.User.Id != workSelUserId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var selectedValues = (component as Discord.WebSocket.SocketMessageComponent)?.Data?.Values;
                    var selectedIndices = selectedValues?
                        .Select(v => int.TryParse(v, out int idx) ? idx : -1)
                        .Where(i => i >= 0).ToList() ?? new List<int>();
                    var (embed, comp) = await pokeSvc.HandleWorkSelectionAsync(workSelUserId, guildUser?.DisplayName ?? component.User.Username, workSelPage, selectedIndices);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp.Build(); });
                }
            }

            // ── 派工翻頁: poke_work_pg_{userId}_{page} ──────────────────────
            else if (component.Data.CustomId.StartsWith("poke_work_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, work, pg, userId, page]
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong workPgUserId)
                    && int.TryParse(parts[4], out int workPgPage))
                {
                    if (component.User.Id != workPgUserId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp) = await pokeSvc.ShowSendToWorkMenuAsync(workPgUserId, guildUser?.DisplayName ?? component.User.Username, workPgPage);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp.Build(); });
                }
            }

            // ── 派工確認: poke_work_confirm_{userId} ────────────────────────
            else if (component.Data.CustomId.StartsWith("poke_work_confirm_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, work, confirm, userId]
                if (parts.Length == 4 && ulong.TryParse(parts[3], out ulong workConfirmUserId))
                {
                    if (component.User.Id != workConfirmUserId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp) = await pokeSvc.ConfirmWorkDispatchAsync(workConfirmUserId, guildUser?.DisplayName ?? component.User.Username);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp.Build(); });
                }
            }

            // ── 合成取消 poke_craft_cancel_{userId} ───────────────────────────
            else if (component.Data.CustomId.StartsWith("poke_craft_cancel_"))
            {
                await component.DeferAsync(ephemeral: true);
                await component.ModifyOriginalResponseAsync(msg => { msg.Content = "已取消"; msg.Embed = null; msg.Components = new ComponentBuilder().Build(); });
            }

            // ── 合成道具 poke_craft_{userId}_{itemKey} ────────────────────────
            else if (component.Data.CustomId.StartsWith("poke_craft_"))
            {
                var parts = component.Data.CustomId.Split('_', 4);
                // parts: [poke, craft, userId, itemKey]（itemKey 本身可含底線）
                if (parts.Length == 4
                    && ulong.TryParse(parts[2], out ulong craftOwnerId))
                {
                    if (component.User.Id != craftOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, _) = await pokeSvc.CraftItemAsync(craftOwnerId, guildUser?.DisplayName ?? component.User.Username, parts[3]);
                    if (!embed.Title.StartsWith("❌") && !embed.Title.Contains("今天已經被摸過"))
                    {
                        await component.Channel.SendMessageAsync(embed: embed);
                        await component.ModifyOriginalResponseAsync(msg => { msg.Content = "✅"; msg.Embed = null; msg.Components = new ComponentBuilder().Build(); });
                    }
                    else
                    {
                        await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = new ComponentBuilder().Build(); });
                    }
                }
            }

            // ── 使用道具 — 選道具 poke_useitem_select_{userId}_{itemKey} ──────
            else if (component.Data.CustomId.StartsWith("poke_useitem_select_"))
            {
                var parts = component.Data.CustomId.Split('_', 5);
                // parts: [poke, useitem, select, userId, itemKey]（itemKey 可含底線）
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong useOwnerId))
                {
                    if (component.User.Id != useOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ShowUseItemOnPokemonMenuAsync(useOwnerId, guildUser?.DisplayName ?? component.User.Username, parts[4]);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }

            // ── 倉庫擴建 poke_warehouse_expand_{userId} ─────────────────────
            else if (component.Data.CustomId.StartsWith("poke_warehouse_expand_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, warehouse, expand, userId]
                if (parts.Length == 4 && ulong.TryParse(parts[3], out ulong whOwnerId))
                {
                    if (component.User.Id != whOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, _) = await pokeSvc.UseWarehouseExpandAsync(whOwnerId, guildUser?.DisplayName ?? component.User.Username);
                    bool expandOk = !embed.Title.StartsWith("❌");
                    if (expandOk)
                    {
                        await component.Channel.SendMessageAsync(embed: embed);
                        await component.ModifyOriginalResponseAsync(msg => { msg.Content = "✅"; msg.Embed = null; msg.Components = new ComponentBuilder().Build(); });
                    }
                    else
                    {
                        await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = new ComponentBuilder().Build(); });
                    }
                }
            }

            // ── 使用道具翻頁 poke_useitem_pg_{userId}_{itemKey}_{page} ─────────
            else if (component.Data.CustomId.StartsWith("poke_useitem_pg_"))
            {
                // poke_useitem_pg_{userId}_{...itemKey...}_{page}
                var raw = component.Data.CustomId["poke_useitem_pg_".Length..]; // userId_{itemKey}_{page}
                var rawParts = raw.Split('_');
                // rawParts[0]=userId, rawParts[^1]=page, middle=itemKey
                if (rawParts.Length >= 3
                    && ulong.TryParse(rawParts[0], out ulong uiPgOwnerId)
                    && int.TryParse(rawParts[^1], out int uiPg))
                {
                    string uiItemKey = string.Join("_", rawParts[1..^1]);
                    if (component.User.Id != uiPgOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ShowUseItemOnPokemonMenuAsync(uiPgOwnerId, guildUser?.DisplayName ?? component.User.Username, uiItemKey, uiPg);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 使用道具 — 選pokemon poke_useitem_use_{userId}_{itemKey}_{idx} ─
            else if (component.Data.CustomId.StartsWith("poke_useitem_use_"))
            {
                // 從尾巴取 idx，中間部分為 itemKey（可含底線）
                var parts = component.Data.CustomId.Split('_', 4); // [poke, useitem, use, {userId}_{itemKey}_{idx}]
                var lastParts = parts.Length == 4 ? parts[3].Split('_') : Array.Empty<string>();
                // lastParts: [userId, ...itemKey parts..., idx]
                if (lastParts.Length >= 3
                    && ulong.TryParse(lastParts[0], out ulong useOwnerId2)
                    && int.TryParse(lastParts[^1], out int usePokeIdx))
                {
                    string itemKey2 = string.Join("_", lastParts[1..^1]);
                    if (component.User.Id != useOwnerId2)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, _) = await pokeSvc.UseItemOnPokemonAsync(useOwnerId2, guildUser?.DisplayName ?? component.User.Username, itemKey2, usePokeIdx);
                    if (!embed.Title.StartsWith("❌") && !embed.Title.Contains("今天已經被摸過"))
                    {
                        await component.Channel.SendMessageAsync(embed: embed);
                        await component.ModifyOriginalResponseAsync(msg => { msg.Content = "✅"; msg.Embed = null; msg.Components = new ComponentBuilder().Build(); });
                    }
                    else
                    {
                        await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = new ComponentBuilder().Build(); });
                    }
                }
            }

            // ── 交配第一隻翻頁 poke_breed_1_pg_{userId}_{page} ──────────────
            else if (component.Data.CustomId.StartsWith("poke_breed_1_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, breed, 1, pg, userId, page]
                if (parts.Length == 6
                    && ulong.TryParse(parts[4], out ulong b1PgOwnerId)
                    && int.TryParse(parts[5], out int b1Pg))
                {
                    if (component.User.Id != b1PgOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ShowBreedParent1MenuAsync(b1PgOwnerId, guildUser?.DisplayName ?? component.User.Username, b1Pg);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 交配第一隻 poke_breed_1_{userId}_{parent1Idx} ────────────────
            else if (component.Data.CustomId.StartsWith("poke_breed_1_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, breed, 1, userId, p1Idx]
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong breedOwnerId)
                    && int.TryParse(parts[4], out int breedP1Idx))
                {
                    if (component.User.Id != breedOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ShowBreedParent2MenuAsync(breedOwnerId, guildUser?.DisplayName ?? component.User.Username, breedP1Idx);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }

            // ── 交配第二隻翻頁 poke_breed_2_pg_{userId}_{parent1Idx}_{page} ───
            else if (component.Data.CustomId.StartsWith("poke_breed_2_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, breed, 2, pg, userId, parent1Idx, page]
                if (parts.Length == 7
                    && ulong.TryParse(parts[4], out ulong b2PgOwnerId)
                    && int.TryParse(parts[5], out int b2PgP1)
                    && int.TryParse(parts[6], out int b2Pg))
                {
                    if (component.User.Id != b2PgOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ShowBreedParent2MenuAsync(b2PgOwnerId, guildUser?.DisplayName ?? component.User.Username, b2PgP1, b2Pg);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 交配第二隻 poke_breed_2_{userId}_{parent1Idx}_{parent2Idx} ────
            else if (component.Data.CustomId.StartsWith("poke_breed_2_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, breed, 2, userId, p1Idx, p2Idx]
                if (parts.Length == 6
                    && ulong.TryParse(parts[3], out ulong breedOwnerId2)
                    && int.TryParse(parts[4], out int breedP1Idx2)
                    && int.TryParse(parts[5], out int breedP2Idx))
                {
                    if (component.User.Id != breedOwnerId2)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, _) = await pokeSvc.BreedPokemonAsync(breedOwnerId2, guildUser?.DisplayName ?? component.User.Username, breedP1Idx2, breedP2Idx);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = new ComponentBuilder().Build(); });
                }
            }

            // ── 我的pokemon翻頁 poke_list_pg_{userId}_{page} ────────────────
            else if (component.Data.CustomId.StartsWith("poke_list_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, list, pg, userId, page]
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong listPgOwnerId)
                    && int.TryParse(parts[4], out int listPg))
                {
                    if (component.User.Id != listPgOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ListPokemonAsync(listPgOwnerId, guildUser?.DisplayName ?? component.User.Username, listPg);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 排行榜切換類別 poke_rank_{category} ─────────────────────────
            else if (component.Data.CustomId.StartsWith("poke_rank_"))
            {
                await component.DeferAsync();
                var category = component.Data.CustomId.Replace("poke_rank_", "");
                var pokeSvc = _services.GetService<PokeGameService>();
                var (embed, comp2) = await pokeSvc.ShowLeaderboardAsync(category);
                await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
            }

            // ── 蛋雕翻頁 poke_release_pg_{userId}_{page} ─────────────────────
            else if (component.Data.CustomId.StartsWith("poke_release_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, release, pg, userId, page]
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong relPgOwnerId)
                    && int.TryParse(parts[4], out int relPg))
                {
                    if (component.User.Id != relPgOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ShowReleasePokemonMenuAsync(relPgOwnerId, guildUser?.DisplayName ?? component.User.Username, relPg);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 蛋雕選擇按鈕 poke_release_{userId}_{pokemonIdx} ───────────────
            else if (component.Data.CustomId.StartsWith("poke_release_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, release, userId, pokemonIdx]
                if (parts.Length == 4
                    && ulong.TryParse(parts[2], out ulong releaseOwnerId)
                    && int.TryParse(parts[3], out int releaseIdx))
                {
                    if (component.User.Id != releaseOwnerId)
                    {
                        await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true);
                        return;
                    }
                    await component.DeferAsync();
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var userName = guildUser?.DisplayName ?? component.User.Username;
                    // index+1 因為 ReleasePokemonAsync 是 1-based
                    var (embed, newComp) = await pokeSvc.ReleasePokemonAsync(releaseOwnerId, userName, releaseIdx + 1);
                    // 把 ephemeral 選單改掉（隱藏），再公開發送結果
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Embed = null;
                        msg.Content = "✅";
                        msg.Components = new ComponentBuilder().Build();
                    });
                    await component.Channel.SendMessageAsync(embed: embed);
                }
            }

            // ── 對戰翻頁 poke_battle_pg_{userId}_{page} ──────────────────────
            else if (component.Data.CustomId.StartsWith("poke_battle_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, battle, pg, userId, page]
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong batPgOwnerId)
                    && int.TryParse(parts[4], out int batPg))
                {
                    if (component.User.Id != batPgOwnerId)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.ShowBattleSelectMenuAsync(batPgOwnerId, guildUser?.DisplayName ?? component.User.Username, batPg);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 1v1 對戰選擇 poke_battle_{userId}_{pokemonIdx} ──────────────
            else if (component.Data.CustomId.StartsWith("poke_battle_")
                && !component.Data.CustomId.StartsWith("poke_battle2v2_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, battle, userId, pokemonIdx]
                if (parts.Length == 4
                    && ulong.TryParse(parts[2], out ulong battleOwnerId)
                    && int.TryParse(parts[3], out int battleIdx))
                {
                    if (component.User.Id != battleOwnerId)
                    {
                        await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true);
                        return;
                    }
                    await component.DeferAsync();
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var userName = guildUser?.DisplayName ?? component.User.Username;
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Embed = null;
                        msg.Content = "✅";
                        msg.Components = new ComponentBuilder().Build();
                    });
                    var (embed, newComp) = await pokeSvc.StartBattleSearchAsync(battleOwnerId, userName, battleIdx + 1, component.Channel);
                    await component.Channel.SendMessageAsync(embed: embed, components: newComp?.Build());
                }
            }

            // ── 2v2 第一隻翻頁 poke_b2v2_1_pg_{userId}_{page} ───────────────
            else if (component.Data.CustomId.StartsWith("poke_b2v2_1_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, b2v2, 1, pg, userId, page]
                if (parts.Length == 6
                    && ulong.TryParse(parts[4], out ulong b1PgO)
                    && int.TryParse(parts[5], out int b1PgPage))
                {
                    if (component.User.Id != b1PgO)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.Show2v2Step1MenuAsync(b1PgO, guildUser?.DisplayName ?? component.User.Username, b1PgPage);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 2v2 第二隻翻頁 poke_b2v2_2_pg_{userId}_{firstIdx}_{page} ─────
            else if (component.Data.CustomId.StartsWith("poke_b2v2_2_pg_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, b2v2, 2, pg, userId, firstIdx, page]
                if (parts.Length == 7
                    && ulong.TryParse(parts[4], out ulong b2PgO)
                    && int.TryParse(parts[5], out int b2PgFirstIdx)
                    && int.TryParse(parts[6], out int b2PgPage))
                {
                    if (component.User.Id != b2PgO)
                    { await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true); return; }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var (embed, comp2) = await pokeSvc.Show2v2Step2MenuAsync(b2PgO, guildUser?.DisplayName ?? component.User.Username, b2PgFirstIdx, b2PgPage);
                    await component.ModifyOriginalResponseAsync(msg => { msg.Embed = embed; msg.Components = comp2.Build(); });
                }
            }
            // ── 2v2 第一隻選擇 poke_battle2v2_1_{userId}_{pokemonIdx} ────────
            else if (component.Data.CustomId.StartsWith("poke_battle2v2_1_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, battle2v2, 1, userId, pokemonIdx]
                if (parts.Length == 5
                    && ulong.TryParse(parts[3], out ulong b2v2OwnerId)
                    && int.TryParse(parts[4], out int b2v2Idx1))
                {
                    if (component.User.Id != b2v2OwnerId)
                    {
                        await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true);
                        return;
                    }
                    await component.DeferAsync(ephemeral: true);
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var userName = guildUser?.DisplayName ?? component.User.Username;
                    var (embed, newComp) = await pokeSvc.Show2v2Step2MenuAsync(b2v2OwnerId, userName, b2v2Idx1);
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Embed = embed;
                        msg.Components = newComp?.Build();
                    });
                }
            }

            // ── 2v2 第二隻選擇 poke_battle2v2_2_{userId}_{idx1}_{idx2} ───────
            else if (component.Data.CustomId.StartsWith("poke_battle2v2_2_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [poke, battle2v2, 2, userId, idx1, idx2]
                if (parts.Length == 6
                    && ulong.TryParse(parts[3], out ulong b2v2OwnerId2)
                    && int.TryParse(parts[4], out int b2v2Idx1b)
                    && int.TryParse(parts[5], out int b2v2Idx2))
                {
                    if (component.User.Id != b2v2OwnerId2)
                    {
                        await component.RespondAsync("❌ 這不是你的選單！", ephemeral: true);
                        return;
                    }
                    await component.DeferAsync();
                    var pokeSvc = _services.GetService<PokeGameService>();
                    var guildUser = component.User as Discord.WebSocket.SocketGuildUser;
                    var userName = guildUser?.DisplayName ?? component.User.Username;
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Embed = null;
                        msg.Content = "✅";
                        msg.Components = new ComponentBuilder().Build();
                    });
                    var (embed, newComp) = await pokeSvc.Start2v2BattleSearchAsync(
                        b2v2OwnerId2, userName, b2v2Idx1b + 1, b2v2Idx2 + 1, component.Channel);
                    await component.Channel.SendMessageAsync(embed: embed, components: newComp?.Build());
                }
            }

            // ── 聖杯塔：圖鑑翻頁 hgt_list_{userId}_{page} ────────────────
            else if (component.Data.CustomId.StartsWith("hgt_list_") && !component.Data.CustomId.StartsWith("hgt_list_noop"))
            {
                var parts = component.Data.CustomId.Split('_');
                if (parts.Length == 4 && ulong.TryParse(parts[2], out ulong listOwnerId) && int.TryParse(parts[3], out int listPage))
                {
                    if (component.User.Id != listOwnerId)
                    {
                        await component.RespondAsync("這不是你的選單！", ephemeral: true);
                    }
                    else
                    {
                        var holyGrailService = _services.GetRequiredService<HolyGrailTowerService>();
                        var (updEmbed, updComp) = holyGrailService.ListServants(listOwnerId, listPage);
                        await component.UpdateAsync(p =>
                        {
                            p.Embed = updEmbed;
                            p.Components = updComp.Build();
                        });
                    }
                }
            }
            // ── 聖杯塔批量丟棄：完成 ────────────────────────────────────
            else if (component.Data.CustomId.StartsWith("hgt_release_done_"))
            {
                var doneEmbed = new EmbedBuilder()
                    .WithTitle("✅ 完成")
                    .WithDescription("已結束批量丟棄流程。")
                    .WithColor(Color.Green)
                    .WithCurrentTimestamp()
                    .Build();
                await component.UpdateAsync(p =>
                {
                    p.Embed = doneEmbed;
                    p.Components = new ComponentBuilder().Build();
                });
            }
            // ── 聖杯塔批量丟棄：翻頁 hgt_rpage_{userId}_{page} ──────────
            else if (component.Data.CustomId.StartsWith("hgt_rpage_") && !component.Data.CustomId.StartsWith("hgt_rpage_noop"))
            {
                var parts = component.Data.CustomId.Split('_');
                if (parts.Length == 4 && ulong.TryParse(parts[2], out ulong rpOwner) && int.TryParse(parts[3], out int rpPage))
                {
                    if (component.User.Id != rpOwner)
                    {
                        await component.RespondAsync("這不是你的選單！", ephemeral: true);
                    }
                    else
                    {
                        var holyGrailService = _services.GetRequiredService<HolyGrailTowerService>();
                        var (updEmbed, updComp) = holyGrailService.ShowBatchReleaseMenuAsync(rpOwner, rpPage);
                        await component.UpdateAsync(p =>
                        {
                            p.Embed = updEmbed;
                            p.Components = updComp.Build();
                        });
                    }
                }
            }
            // ── 聖杯塔批量丟棄：丟棄單隻 hgt_release_{userId}_{collectionNo}_{page} ──
            else if (component.Data.CustomId.StartsWith("hgt_release_"))
            {
                var parts = component.Data.CustomId.Split('_');
                // parts: [hgt, release, userId, collectionNo, page]
                if (parts.Length == 5 && ulong.TryParse(parts[2], out ulong releaseOwner)
                    && int.TryParse(parts[3], out int releaseNo)
                    && int.TryParse(parts[4], out int releasePage))
                {
                    if (component.User.Id != releaseOwner)
                    {
                        await component.RespondAsync("這不是你的選單！", ephemeral: true);
                    }
                    else
                    {
                        var holyGrailService = _services.GetRequiredService<HolyGrailTowerService>();
                        var (updEmbed, updComp) = holyGrailService.HandleBatchRelease(releaseOwner, releaseNo, releasePage);
                        await component.UpdateAsync(p =>
                        {
                            p.Embed = updEmbed;
                            p.Components = updComp.Build();
                        });
                    }
                }
            }
            else if (component.Data.CustomId.StartsWith("1a2b_"))
            {
                var parts = component.Data.CustomId.Split('_');
                if (parts.Length == 3)
                {
                    string mode = parts[1];
                    ulong userId = ulong.Parse(parts[2]);

                    var game1A2BService = _services.GetService<Game1A2BService>();

                    // 如果是猜數字，需要彈出Modal（HandleButtonClickAsync會處理響應）
                    if (mode == "guess")
                    {
                        if (game1A2BService.GetSession(userId) == null)
                        {
                            await component.RespondAsync("⚠️ 這局已經結束了，請重新開始！", ephemeral: true);
                            return;
                        }
                        await game1A2BService.HandleButtonClickAsync(component, mode, userId);
                    }
                    else if (mode == "quit")
                    {
                        if (component.User.Id != userId)
                        {
                            await component.RespondAsync("❌ 只有開局的人可以放棄", ephemeral: true);
                            return;
                        }
                        // 放棄遊戲需要更新訊息
                        await component.DeferAsync();
                        var (newComponent, embed) = await game1A2BService.HandleButtonClickAsync(component, mode, userId);

                        await component.ModifyOriginalResponseAsync(msg =>
                        {
                            msg.Embed = embed;
                            msg.Components = newComponent?.Build();
                        });
                    }
                }
            }
            // ── 猜歌詞遊戲 ───────────────────────────────────────────
            else if (component.Data.CustomId.StartsWith("lyricsgame_"))
            {
                var lgSvc = _services.GetService<LyricsGameService>();
                var cid = component.Data.CustomId;
                await component.DeferAsync();

                if (cid.StartsWith("lyricsgame_hint_"))
                {
                    var channelId = ulong.Parse(cid["lyricsgame_hint_".Length..]);
                    var (emb, comp2) = lgSvc.AdvanceHint(channelId);
                    if (emb != null)
                        await component.Message.ModifyAsync(m => { m.Embed = emb; m.Components = comp2?.Build(); });
                }
                else if (cid.StartsWith("lyricsgame_giveup_"))
                {
                    var channelId = ulong.Parse(cid["lyricsgame_giveup_".Length..]);
                    var (emb, comp2) = lgSvc.GiveUp(channelId);
                    if (emb != null)
                        await component.Message.ModifyAsync(m => { m.Embed = emb; m.Components = comp2?.Build(); });
                }
                else if (cid.StartsWith("lyricsgame_next_"))
                {
                    // lyricsgame_next_{channelId}_{lang}_{difficulty}_{mode}
                    var raw = cid["lyricsgame_next_".Length..];
                    var parts = raw.Split('_');
                    var channelId = ulong.Parse(parts[0]);
                    var lang = parts[1];
                    var difficulty = parts.Length > 2 ? parts[2] : "normal";
                    var mode = parts.Length > 3 ? parts[3] : "artist";
                    var (emb, comp2, err) = await lgSvc.PrepareGameAsync(channelId, lang, difficulty, mode);
                    if (err != null)
                    {
                        await component.FollowupAsync($"❌ {err}", ephemeral: true);
                    }
                    else
                    {
                        // 移除舊訊息的按鈕，保留 embed 讓大家看到之前的猜題記錄
                        await component.Message.ModifyAsync(m => { m.Components = new ComponentBuilder().Build(); });
                        // 發新訊息作為下一題
                        var newMsg = await component.FollowupAsync(embed: emb, components: comp2?.Build());
                        lgSvc.StartTimer(channelId, newMsg.Id, component.Channel);
                    }
                }
                else if (cid.StartsWith("lyricsgame_custom_next_"))
                {
                    var channelId = ulong.Parse(cid["lyricsgame_custom_next_".Length..]);
                    var (emb, comp2, err) = await lgSvc.PrepareCustomNextAsync(channelId);
                    if (err != null)
                    {
                        await component.FollowupAsync($"❌ {err}", ephemeral: true);
                    }
                    else
                    {
                        await component.Message.ModifyAsync(m => { m.Components = new ComponentBuilder().Build(); });
                        var newMsg = await component.FollowupAsync(embed: emb, components: comp2?.Build());
                        lgSvc.StartTimer(channelId, newMsg.Id, component.Channel);
                    }
                }
                else if (cid.StartsWith("lyricsgame_custom_clear_"))
                {
                    var channelId = ulong.Parse(cid["lyricsgame_custom_clear_".Length..]);
                    await lgSvc.ClearCustomHistoryAsync(channelId);
                    await component.FollowupAsync("🗑️ 歌曲紀錄已清除！下一題將從頭開始", ephemeral: true);
                }
                else if (cid.StartsWith("lyricsgame_end_"))
                {
                    var channelId = ulong.Parse(cid["lyricsgame_end_".Length..]);
                    lgSvc.EndGame(channelId);
                    await component.Message.ModifyAsync(m =>
                    {
                        m.Components = new ComponentBuilder().Build();
                        m.Content = "⏹️ 遊戲結束";
                    });
                }
                // ── 接歌詞按鈕 ──────────────────────────────────────────
                else if (cid.StartsWith("lyricscomplete_hint_"))
                {
                    await component.DeferAsync();
                    var channelId = ulong.Parse(cid["lyricscomplete_hint_".Length..]);
                    var (emb, comp2) = await lgSvc.AdvanceCompleteHintAsync(channelId);
                    if (emb != null)
                        await component.Message.ModifyAsync(m => { m.Embed = emb; m.Components = comp2?.Build(); });
                }
                else if (cid.StartsWith("lyricscomplete_giveup_"))
                {
                    await component.DeferAsync();
                    var channelId = ulong.Parse(cid["lyricscomplete_giveup_".Length..]);
                    var (emb, comp2) = await lgSvc.GiveUpCompleteAsync(channelId);
                    if (emb != null)
                    {
                        // 保留舊訊息（去掉按鈕），然後傳新訊息含下一題按鈕
                        await component.Message.ModifyAsync(m => { m.Embed = emb; m.Components = new ComponentBuilder().Build(); });
                        await component.FollowupAsync(components: comp2?.Build());
                    }
                }
                else if (cid.StartsWith("lyricscomplete_next_"))
                {
                    // 格式：lyricscomplete_next_{channelId}_{lang}_{difficulty}
                    var parts = cid.Split('_');
                    var channelId = ulong.Parse(parts[2]);
                    var lang = parts.Length > 3 ? parts[3] : "random";
                    var difficulty = parts.Length > 4 ? parts[4] : "normal";
                    var (emb, comp2, err) = await lgSvc.PrepareCompleteGameAsync(channelId, lang, difficulty);
                    if (err != null)
                    {
                        await component.FollowupAsync($"❌ {err}", ephemeral: true);
                    }
                    else
                    {
                        // 移除上一題的按鈕
                        await component.Message.ModifyAsync(m => { m.Components = new ComponentBuilder().Build(); });
                        var newMsg = await component.FollowupAsync(embed: emb, components: comp2?.Build());
                        await lgSvc.StartCompleteTimerAsync(channelId, newMsg.Id, component.Channel);
                    }
                }
                else if (cid.StartsWith("lyricscomplete_end_"))
                {
                    var channelId = ulong.Parse(cid["lyricscomplete_end_".Length..]);
                    await lgSvc.EndCompleteGameAsync(channelId);
                    await component.Message.ModifyAsync(m => { m.Components = new ComponentBuilder().Build(); });
                    await component.RespondAsync("⏹️ 接歌詞遊戲結束！", ephemeral: true);
                }
            }
            // 處理歌詞控制按鈕
            else if (component.Data.CustomId.StartsWith("lyrics_"))
            {
                var lyricsDisplayService = _services.GetService<LyricsDisplayService>();
                await lyricsDisplayService.HandleButtonAsync(component);
            }
            // ── 寶可夢爬塔 ──────────────────────────────────────────
            else if (component.Data.CustomId.StartsWith("tower_"))
            {
                await component.DeferAsync();
                var towerSvc = _services.GetService<PokeTowerService>();
                var pokeSvc = _services.GetService<PokeGameService>();
                var id = component.Data.CustomId;
                Embed tEmbed = null;
                ComponentBuilder tCb = null;

                try
                {
                    // tower_select_{channelId}_{playerId}_{pokemonIndex}
                    if (id.StartsWith("tower_select_"))
                    {
                        var p = id.Split('_');
                        ulong ch = ulong.Parse(p[2]);
                        ulong pid = ulong.Parse(p[3]);
                        int idx = int.Parse(p[4]);
                        var player = await pokeSvc.GetPlayerAsync(pid, component.User.Username);
                        if (player?.CaughtPokemon != null && idx < player.CaughtPokemon.Count)
                            (tEmbed, tCb) = towerSvc.ShowPassiveSelectionAsync(ch, pid,
                                component.User.GlobalName ?? component.User.Username,
                                player.CaughtPokemon[idx]);
                    }
                    // tower_relic_{channelId}_{idx}
                    else if (id.StartsWith("tower_relic_"))
                    {
                        var rest = id["tower_relic_".Length..];
                        int under = rest.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        int ri = int.Parse(rest[(under + 1)..]);
                        (tEmbed, tCb) = await towerSvc.HandleRelicChoiceAsync(ch, ri);
                    }
                    // tower_path_{channelId}_{choice}
                    else if (id.StartsWith("tower_path_"))
                    {
                        // choice may contain underscores (e.g. "cursed_relic"), so use LastIndexOf on the part after "tower_path_"
                        var afterPrefix = id["tower_path_".Length..];
                        // channelId is digits, find first '_' that follows all digits
                        int sepIdx = afterPrefix.IndexOf('_');
                        ulong ch = ulong.Parse(afterPrefix[..sepIdx]);
                        string choice = afterPrefix[(sepIdx + 1)..];
                        var prevState = towerSvc.GetRun(ch)?.State;
                        (tEmbed, tCb) = await towerSvc.HandlePathChoiceAsync(ch, choice);
                        // 戰鬥開始 → 送兩張圖片
                        var run = towerSvc.GetRun(ch);
                        if (run?.State == TowerRunState.InBattle && prevState != TowerRunState.InBattle)
                        {
                            var (enemyUrl, playerUrl) = towerSvc.GetBattleImageUrls(ch);
                            ulong eMsgId = 0, pMsgId = 0;
                            if (!string.IsNullOrEmpty(enemyUrl))
                            {
                                var eMsg = await component.Channel.SendMessageAsync(enemyUrl);
                                eMsgId = eMsg.Id;
                            }
                            if (!string.IsNullOrEmpty(playerUrl))
                            {
                                var pMsg = await component.Channel.SendMessageAsync(playerUrl);
                                pMsgId = pMsg.Id;
                            }
                            towerSvc.SetBattleImageMsgIds(ch, eMsgId, pMsgId);
                        }
                    }
                    // tower_move_{channelId}_{moveIndex}
                    else if (id.StartsWith("tower_move_"))
                    {
                        var p = id.Split('_');
                        ulong ch = ulong.Parse(p[2]);
                        int mi = int.Parse(p[3]);
                        var prevState = towerSvc.GetRun(ch)?.State;
                        (tEmbed, tCb) = await towerSvc.HandleMoveAsync(ch, mi);
                        // 戰鬥結束 → 刪除圖片訊息
                        var newState = towerSvc.GetRun(ch)?.State;
                        bool battleEnded = prevState == TowerRunState.InBattle && newState != TowerRunState.InBattle;
                        if (battleEnded || newState == TowerRunState.Victory || newState == TowerRunState.Defeated)
                        {
                            var (eMsgId, pMsgId) = towerSvc.GetBattleImageMsgIds(ch);
                            if (eMsgId != 0) try { await component.Channel.DeleteMessageAsync(eMsgId); } catch { }
                            if (pMsgId != 0) try { await component.Channel.DeleteMessageAsync(pMsgId); } catch { }
                            towerSvc.ClearBattleImageMsgIds(ch);
                        }
                    }
                    // tower_shop_{channelId}_{itemKey}  (itemKey may contain _)
                    else if (id.StartsWith("tower_shop_"))
                    {
                        var rest = id["tower_shop_".Length..];
                        int under = rest.IndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        (tEmbed, tCb) = await towerSvc.HandleShopItemAsync(ch, rest[(under + 1)..]);
                    }
                    // tower_swap_request_{channelId}
                    else if (id.StartsWith("tower_swap_request_"))
                    {
                        ulong ch = ulong.Parse(id["tower_swap_request_".Length..]);
                        var run = towerSvc.GetRun(ch);
                        if (run != null)
                        {
                            (tEmbed, tCb) = towerSvc.ShowSwapSelection(ch);
                        }
                    }
                    // tower_swap_cancel_{channelId}
                    else if (id.StartsWith("tower_swap_cancel_"))
                    {
                        ulong ch = ulong.Parse(id["tower_swap_cancel_".Length..]);
                        (tEmbed, tCb) = towerSvc.BuildCurrentStateEmbed(ch);
                    }
                    // tower_powerup_{channelId}_{rest|shop}  (觸發強化介面)
                    else if (id.StartsWith("tower_powerup_") && !id.StartsWith("tower_powerup_select_") && !id.StartsWith("tower_powerup_switch_") && !id.StartsWith("tower_powerup_leadswap_"))
                    {
                        var rest2 = id["tower_powerup_".Length..];
                        int under2 = rest2.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest2[..under2]);
                        string src = rest2[(under2 + 1)..]; // "rest" or "shop"
                        (tEmbed, tCb) = await towerSvc.EnterPowerUpgradeAsync(ch, src);
                    }
                    // tower_powerup_switch_{channelId}  (切換到技能獎勵)
                    else if (id.StartsWith("tower_powerup_switch_"))
                    {
                        ulong ch = ulong.Parse(id["tower_powerup_switch_".Length..]);
                        (tEmbed, tCb) = await towerSvc.SwitchToMoveRewardAsync(ch);
                    }
                    // tower_powerup_leadswap_{channelId}_{open|cancel|idx}  (強化時換首發)
                    else if (id.StartsWith("tower_powerup_leadswap_"))
                    {
                        var rest2 = id["tower_powerup_leadswap_".Length..];
                        int under2 = rest2.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest2[..under2]);
                        string action = rest2[(under2 + 1)..];
                        (tEmbed, tCb) = await towerSvc.HandlePowerUpLeadSwapAsync(ch, action);
                    }
                    // tower_powerup_select_{channelId}_{moveIndex}
                    else if (id.StartsWith("tower_powerup_select_"))
                    {
                        var rest2 = id["tower_powerup_select_".Length..];
                        int under2 = rest2.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest2[..under2]);
                        int mi = int.Parse(rest2[(under2 + 1)..]);
                        (tEmbed, tCb) = await towerSvc.HandlePowerUpgradeAsync(ch, mi);
                    }
                    // tower_rest_continue_{channelId}
                    else if (id.StartsWith("tower_rest_continue_"))
                    {
                        ulong ch = ulong.Parse(id["tower_rest_continue_".Length..]);
                        (tEmbed, tCb) = await towerSvc.HandleRestContinueAsync(ch);
                    }
                    // tower_rest_swap_{channelId}
                    else if (id.StartsWith("tower_rest_swap_"))
                    {
                        ulong ch = ulong.Parse(id["tower_rest_swap_".Length..]);
                        (tEmbed, tCb) = await towerSvc.HandleRestMoveSwapAsync(ch);
                    }
                    // tower_swap_{channelId}_{partyIndex}
                    else if (id.StartsWith("tower_swap_"))
                    {
                        var rest = id["tower_swap_".Length..];
                        int under = rest.IndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        int si = int.Parse(rest[(under + 1)..]);
                        (tEmbed, tCb) = await towerSvc.HandleSwapConfirmAsync(ch, si);

                        // 如果仍在戰鬥中，刪除舊圖片並重發新上場的寶可夢圖
                        if (towerSvc.GetRun(ch)?.State == TowerRunState.InBattle)
                        {
                            var (oldE, oldP) = towerSvc.GetBattleImageMsgIds(ch);
                            if (oldE != 0) try { await component.Channel.DeleteMessageAsync(oldE); } catch { }
                            if (oldP != 0) try { await component.Channel.DeleteMessageAsync(oldP); } catch { }
                            towerSvc.ClearBattleImageMsgIds(ch);

                            var (enemyUrl, playerUrl) = towerSvc.GetBattleImageUrls(ch);
                            ulong eMsgId = 0, pMsgId = 0;
                            if (!string.IsNullOrEmpty(enemyUrl))
                            {
                                var eMsg = await component.Channel.SendMessageAsync(enemyUrl);
                                eMsgId = eMsg.Id;
                            }
                            if (!string.IsNullOrEmpty(playerUrl))
                            {
                                var pMsg = await component.Channel.SendMessageAsync(playerUrl);
                                pMsgId = pMsg.Id;
                            }
                            towerSvc.SetBattleImageMsgIds(ch, eMsgId, pMsgId);
                        }
                    }
                    // tower_addnew_{channelId}_{playerPokemonIndex}
                    else if (id.StartsWith("tower_addnew_"))
                    {
                        var rest = id["tower_addnew_".Length..];
                        int under = rest.IndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        int si = int.Parse(rest[(under + 1)..]);
                        var run = towerSvc.GetRun(ch);
                        if (run != null)
                        {
                            var player = await pokeSvc.GetPlayerAsync(run.PlayerId, run.PlayerName);
                            var newOnes = (player?.CaughtPokemon ?? new())
                                .Where(p => run.Party.All(tp => !(tp.PokeId == p.Id && tp.CaughtAt == p.CaughtDate)))
                                .ToList();
                            if (si < newOnes.Count)
                                (tEmbed, tCb) = await towerSvc.HandleAddNewPokemonAsync(ch, newOnes[si]);
                        }
                    }
                    // tower_event_{channelId}_{choiceIdx}
                    else if (id.StartsWith("tower_event_"))
                    {
                        var rest = id["tower_event_".Length..];
                        int under = rest.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        int choiceIdx = int.Parse(rest[(under + 1)..]);
                        (tEmbed, tCb) = await towerSvc.HandleEventChoiceAsync(ch, choiceIdx);
                    }
                    // tower_movereward_{channelId}_{idx|3=skip}
                    else if (id.StartsWith("tower_movereward_"))
                    {
                        var rest = id["tower_movereward_".Length..];
                        int under = rest.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        int idx = int.Parse(rest[(under + 1)..]);
                        (tEmbed, tCb) = await towerSvc.HandleMoveRewardAsync(ch, idx);
                    }
                    // tower_moveslot_{channelId}_{slot|4=cancel}
                    else if (id.StartsWith("tower_moveslot_"))
                    {
                        var rest = id["tower_moveslot_".Length..];
                        int under = rest.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        int slot = int.Parse(rest[(under + 1)..]);
                        (tEmbed, tCb) = await towerSvc.HandleMoveSlotAsync(ch, slot);
                    }
                    // tower_catch_{channelId}_{ballKey|pass}
                    else if (id.StartsWith("tower_catchswap_"))
                    {
                        var rest = id["tower_catchswap_".Length..];
                        int under = rest.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        string token = rest[(under + 1)..];
                        int partyIdx = token == "cancel" ? -1 : int.Parse(token);
                        (tEmbed, tCb) = await towerSvc.HandleCatchSwapAsync(ch, partyIdx);
                    }
                    else if (id.StartsWith("tower_catch_"))
                    {
                        var rest = id["tower_catch_".Length..];
                        int under = rest.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        string ballKey = rest[(under + 1)..];
                        (tEmbed, tCb) = await towerSvc.HandleCatchAsync(ch, ballKey);
                    }
                    // tower_passive_{channelId}_{idx}
                    else if (id.StartsWith("tower_passive_"))
                    {
                        var rest = id["tower_passive_".Length..];
                        int under = rest.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        int pi = int.Parse(rest[(under + 1)..]);
                        (tEmbed, tCb) = await towerSvc.HandlePassiveChoiceAsync(ch, pi);

                        // 遊戲開始後，發 Discord OAuth URL → Discord 會以 overlay 彈窗開啟
                        var discordClientId = Environment.GetEnvironmentVariable("DISCORD_CLIENT_ID") ?? "";
                        var webUrl = Environment.GetEnvironmentVariable("POKE_TOWER_WEB_URL") ?? "https://poketower-activity.pages.dev";
                        var redirectUri = Uri.EscapeDataString(webUrl);
                        var oauthUrl = $"https://discord.com/oauth2/authorize?client_id={discordClientId}&redirect_uri={redirectUri}&response_type=code&scope=identify&state={ch}";
                        var linkEmbed = new EmbedBuilder()
                            .WithTitle("🗼 Pokemon 爬塔 — 開始遊戲")
                            .WithDescription("點下方按鈕進入網頁遊戲介面！")
                            .WithColor(new Color(0x5865F2))
                            .Build();
                        var linkCb = new ComponentBuilder()
                            .WithButton("▶️ 開始遊戲", style: ButtonStyle.Link, url: oauthUrl, emote: new Emoji("🎮"))
                            .Build();
                        await component.Channel.SendMessageAsync(embed: linkEmbed, components: linkCb);
                    }
                    // tower_casino_{channelId}_{action}  (action 本身可能含 _ 如 bet_50)
                    else if (id.StartsWith("tower_casino_"))
                    {
                        var rest = id["tower_casino_".Length..];
                        int under = rest.IndexOf('_');  // 第一個 _ 分隔 channelId 和 action
                        ulong ch = ulong.Parse(rest[..under]);
                        string action = rest[(under + 1)..];
                        (tEmbed, tCb) = await towerSvc.HandleCasinoAsync(ch, action);
                    }
                    // tower_cursed_{channelId}_{idx}
                    else if (id.StartsWith("tower_cursed_"))
                    {
                        var rest = id["tower_cursed_".Length..];
                        int under = rest.LastIndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        int ci = int.Parse(rest[(under + 1)..]);
                        (tEmbed, tCb) = await towerSvc.HandleCursedRelicChoiceAsync(ch, ci);
                    }
                    // tower_2048_{channelId}_{direction}  (direction: up/down/left/right/give_up)
                    else if (id.StartsWith("tower_2048_"))
                    {
                        var rest = id["tower_2048_".Length..];
                        int under = rest.IndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        string dir = rest[(under + 1)..];
                        (tEmbed, tCb) = await towerSvc.Handle2048Async(ch, dir);
                    }
                    // tower_mine_{channelId}_{cellIdx or give_up}
                    else if (id.StartsWith("tower_mine_"))
                    {
                        var rest = id["tower_mine_".Length..];
                        int under = rest.IndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        string action = rest[(under + 1)..];
                        (tEmbed, tCb) = await towerSvc.HandleMinesweeperAsync(ch, action);
                    }
                    // tower_quiz_{channelId}_{choiceIdx or skip}
                    else if (id.StartsWith("tower_quiz_"))
                    {
                        var rest = id["tower_quiz_".Length..];
                        int under = rest.IndexOf('_');
                        ulong ch = ulong.Parse(rest[..under]);
                        string action = rest[(under + 1)..];
                        (tEmbed, tCb) = await towerSvc.HandleQuizAsync(ch, action);
                    }
                    // tower_reserve_swap_{ch}_{reserveIdx}_{partyIdx}
                    else if (id.StartsWith("tower_reserve_swap_"))
                    {
                        var rest2 = id["tower_reserve_swap_".Length..];
                        var parts = rest2.Split('_');
                        if (parts.Length >= 3 && ulong.TryParse(parts[0], out var ch)
                            && int.TryParse(parts[1], out int ri) && int.TryParse(parts[2], out int pi))
                        {
                            var errMsg = await towerSvc.HandleReserveSwapAsync(ch, ri, pi);
                            if (!string.IsNullOrEmpty(errMsg))
                                tEmbed = new EmbedBuilder().WithTitle("❌ 失敗").WithDescription(errMsg).WithColor(Color.Red).Build();
                            // 成功則不更新 Discord 訊息，前端 polling 自動刷新
                        }
                    }
                    // tower_reserve_dismantle_{ch}_{reserveIdx}
                    else if (id.StartsWith("tower_reserve_dismantle_"))
                    {
                        var rest2 = id["tower_reserve_dismantle_".Length..];
                        var parts = rest2.Split('_');
                        if (parts.Length >= 2 && ulong.TryParse(parts[0], out var ch) && int.TryParse(parts[1], out int ri))
                        {
                            var (ok, flavor, gold, pokeName) = await towerSvc.HandleReservedismantleAsync(ch, ri);
                            if (!ok)
                                tEmbed = new EmbedBuilder().WithTitle("❌ 失敗").WithDescription(flavor).WithColor(Color.Red).Build();
                            // 成功：前端負責顯示動畫與文字，polling 更新金幣
                        }
                    }
                    else if (id.StartsWith("tower_abandon_"))
                    {
                        // 玩家在遊戲內主動放棄爬塔
                        if (ulong.TryParse(id["tower_abandon_".Length..], out var abandonCh))
                        {
                            await towerSvc.CancelRunAsync(abandonCh);
                            // 不需要更新 Discord 訊息，前端自行重置
                        }
                    }
                    else if (id.StartsWith("tower_endrun_"))
                    {
                        if (ulong.TryParse(id["tower_endrun_".Length..], out var endCh))
                            await towerSvc.CancelRunAsync(endCh);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Tower Button Error] {ex.Message}");
                    tEmbed = new EmbedBuilder().WithTitle("❌ 爬塔操作失敗").WithDescription(ex.Message).WithColor(Color.Red).Build();
                    tCb = new ComponentBuilder();
                }

                if (tEmbed != null)
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Embed = tEmbed;
                        msg.Components = tCb?.Build();
                    });
            }
        }
        else if (interaction is SocketModal modal)
        {
            // 處理 1A2B Modal 提交
            if (modal.Data.CustomId.StartsWith("1a2b_modal_"))
            {
                var parts = modal.Data.CustomId.Split('_');
                if (parts.Length == 3)
                {
                    ulong userId = ulong.Parse(parts[2]);
                    var game1A2BService = _services.GetService<Game1A2BService>();
                    var session = game1A2BService.GetSession(userId);
                    if (session != null)
                    {
                        var result = await game1A2BService.HandleModalSubmitAsync(modal, userId);

                        if (result.isError)
                        {
                            // 驗證失敗 → ephemeral，只有自己看到
                            await modal.RespondAsync(embed: result.Item1.embed, ephemeral: true);
                        }
                        else
                        {
                            // 成功 → Defer，不產生任何新訊息
                            await modal.DeferAsync();

                            // 優先改 modal 所屬的那則訊息，沒有才用記下來的 MessageId
                            IUserMessage userMsg = modal.Message;
                            if (userMsg == null && session.MessageId != 0)
                                userMsg = await modal.Channel.GetMessageAsync(session.MessageId) as IUserMessage;
                            if (userMsg != null)
                            {
                                await userMsg.ModifyAsync(msg =>
                                {
                                    msg.Embed = result.Item1.embed;
                                    msg.Components = result.Item1.component?.Build();
                                });
                            }
                            else
                            {
                                await modal.Channel.SendMessageAsync(embed: result.Item1.embed, components: result.Item1.component?.Build());
                            }
                        }
                    }
                    else
                    {
                        var errorEmbed = new EmbedBuilder()
                            .WithTitle("⚠️ 提示")
                            .WithColor(Color.Orange)
                            .WithDescription("找不到遊戲，請重新開始！")
                            .Build();
                        await modal.RespondAsync(embed: errorEmbed, ephemeral: true);
                    }
                }
            }
        }
        else
        {
            var context = new SocketInteractionContext(_client, interaction);
            await _interactionService.ExecuteCommandAsync(context, _services);
        }
        }
        catch (Discord.Net.HttpException ex) when ((int)ex.DiscordCode == 10062 || (int)ex.DiscordCode == 40060)
        {
            // 10062 = Unknown interaction (token expired, >3s)
            // 40060 = Interaction has already been acknowledged
            Console.WriteLine($"[Interaction] Expired/duplicate interaction ignored: {ex.DiscordCode}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Interaction] Unhandled error: {ex.Message}");
        }
    }

    private bool _clientReadyExecuted = false;

    private async Task ClientReady()
    {
        // 防止重連時重複執行（AddModuleAsync 重複呼叫會拋 ArgumentException）
        if (_clientReadyExecuted) return;
        _clientReadyExecuted = true;

        // 猜歌詞遊戲：seed 歌手清單到 Redis（只跑一次）
        _ = Task.Run(async () =>
        {
            try { await _services.GetRequiredService<LyricsGameService>().SeedArtistPoolsAsync(); }
            catch (Exception ex) { Console.WriteLine($"[LyricsGame] Seed 失敗: {ex.Message}"); }
        });

        // 註冊 Slash Commands
        await _interactionService.AddModuleAsync<MusicBot2.SlahCommands.SlashCommandHandler>(_services);

        // 全域指令註冊，處理 Discord Activities Entry Point command (type 4) 相容問題：
        // - deleteMissing:true  → Discord API 50240（Entry Point 不能被 bulk overwrite 刪除）
        // - deleteMissing:false → Discord.Net LINQ 本地炸（type 4 無法轉換 properties）
        // → fallback 到對所有已加入 guild 個別註冊
        try
        {
            await _interactionService.RegisterCommandsGloballyAsync(deleteMissing: true);
            Console.WriteLine("[CommandReg] Global commands registered.");
        }
        catch (Discord.Net.HttpException ex) when ((int)ex.DiscordCode == 50240)
        {
            Console.WriteLine("[CommandReg] Entry Point detected (HTTP 50240), trying deleteMissing:false...");
            try
            {
                await _interactionService.RegisterCommandsGloballyAsync(deleteMissing: false);
                Console.WriteLine("[CommandReg] Global commands registered (deleteMissing:false).");
            }
            catch (InvalidOperationException ioEx) when (ioEx.Message.Contains("command type 4"))
            {
                Console.WriteLine("[CommandReg] Discord.Net type 4 bug, falling back to guild registration...");
                foreach (var guild in _client.Guilds)
                {
                    try
                    {
                        await _interactionService.RegisterCommandsToGuildAsync(guild.Id, deleteMissing: true);
                        Console.WriteLine($"[CommandReg] Guild {guild.Name} ({guild.Id}) registered.");
                    }
                    catch (Exception gEx)
                    {
                        Console.WriteLine($"[CommandReg] Guild {guild.Id} failed: {gEx.Message}");
                    }
                }
            }
        }

        // 啟動 LOL 段位監控背景任務
        _ = StartLolRankMonitorAsync();
    }

    private const ulong LolMonitorChannelId = 1516463187564822589UL;
    private const string LolMonitorRedisKey = "lol_monitor:enabled";

    private async Task<bool> IsLolMonitorEnabledAsync()
    {
        try
        {
            var lolService = _services.GetRequiredService<LOLService>();
            return await lolService.IsMonitorEnabledAsync();
        }
        catch { return true; }
    }

    private async Task StartLolRankMonitorAsync()
    {
        var lolService = _services.GetRequiredService<LOLService>();
        Console.WriteLine("[LOL Monitor] 背景監控啟動，每 60 秒檢查一次段位...");
        await Task.Delay(15000); // 等待 bot 完全就緒

        // 初始化：先快照一次當前 LP，避免 bot 重啟時誤判
        await lolService.CheckForLossesAsync();
        Console.WriteLine("[LOL Monitor] 初始快照完成");

        while (true)
        {
            try
            {
                await Task.Delay(60000);

                if (!await IsLolMonitorEnabledAsync())
                {
                    Console.WriteLine("[LOL Monitor] 已停用（Redis lol_monitor:enabled = 0）");
                    continue;
                }

                var losses = await lolService.CheckForLossesAsync();
                if (losses.Count == 0) continue;

                var channel = _client.GetChannel(LolMonitorChannelId) as Discord.IMessageChannel;
                if (channel == null)
                {
                    Console.WriteLine($"[LOL Monitor] 找不到頻道 {LolMonitorChannelId}");
                    continue;
                }

                foreach (var loss in losses)
                {
                    Console.WriteLine($"[LOL Monitor] 偵測到掉分：{loss.SummonerName} {loss.Queue} -{loss.LPLost}LP");
                    var champInfo = string.IsNullOrWhiteSpace(loss.ChampionName) ? "" : $"用 **{loss.ChampionName}** ";
                    var prompt = $"LOL 玩家 {loss.SummonerName} 剛剛在 {loss.Queue} {champInfo}輸了一局，掉了 {loss.LPLost} LP，現在是 {loss.RankFull}。笑他一下，不要超過三句話。";
                    var soyo = await _openRouterService.GenerateTextAsync(prompt, user: null, saveToMemory: false, channelKey: $"lol_monitor_{loss.DiscordId}");
                    var msg = $"<@{loss.DiscordId}> {soyo}";
                    await channel.SendMessageAsync(msg);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LOL Monitor] 迴圈錯誤: {ex.Message}");
            }
        }
    }

    public Task Log(LogMessage log)
    {
        Console.WriteLine(log);
        return Task.CompletedTask;
    }

    // 等待 ms 毫秒，但若中途 MatchmakingStatusOverride 變 true 就立即返回
    private static async Task DelayUnlessMatchmakingAsync(int ms)
    {
        int elapsed = 0;
        while (elapsed < ms)
        {
            if (MatchmakingStatusOverride) return;
            await Task.Delay(500);
            elapsed += 500;
        }
    }

    public static async Task SetBotStatusAsync(DiscordSocketClient _client)
    {
        while (true)
        {
            // 有人在配對時，先等它結束再繼續循環
            while (MatchmakingStatusOverride)
                await Task.Delay(2000);

            await _client.SetGameAsync("搜幽林轉生☆大★爆☆誕★", null, ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(20000);
            if (MatchmakingStatusOverride) continue;
            await _client.SetGameAsync("老娘soyo上雲端啦 在頻道輸入/可以看到老娘的一堆指令", null, ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(20000);
            if (MatchmakingStatusOverride) continue;
            await _client.SetGameAsync("傻逼DISCORD加密 不如我苦來溪苦一根", null, ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(20000);
            if (MatchmakingStatusOverride) continue;
            await _client.SetGameAsync("小祥辛酸打工畫面流出", "https://www.youtube.com/watch?v=_1xcBdtwEE4&ab_channel=supanasu", ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(10000);
            if (MatchmakingStatusOverride) continue;
            await _client.SetGameAsync("正在重組CRYCHIC", null, ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(10000);
            if (MatchmakingStatusOverride) continue;
            await _client.SetGameAsync("CRYCHIC新成員演唱", "https://www.youtube.com/watch?v=f9p0HWDQHxs&ab_channel=nlnl", ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(10000);
            if (MatchmakingStatusOverride) continue;
            await _client.SetGameAsync("有考慮當貝斯手嗎 我當然有考慮當貝斯手啊，那是我的夢想耶。我跟你說：當貝斯手比當工程師……我當……我當貝斯手，是……最想當的", null, ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(10000);
            if (MatchmakingStatusOverride) continue;
            await _client.SetGameAsync("寫程式真的很莫名其妙", null, ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(10000);
            if (MatchmakingStatusOverride) continue;
            await _client.SetGameAsync("那大家得多注意健康才行了", null, ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(10000);
            if (MatchmakingStatusOverride) continue;
            await _client.SetGameAsync("知ってたら止めたし😭セトリはもう終わってたのに急に演奏しだして😭みんなを止められなくてごめんね😭祥ちゃん、怒ってるよね😭怒るのも当然だと思う😭でも信じて欲しいの。春日影、本当に演奏する予定じゃなかったの😭本当にごめんね😭もう勝手に演奏したりしないって約束するよ😭ほかの子たちにも絶対にしないって約束させるから😭少しだけ話せないかな😭私、CRYCHICのこと本当に大切に思ってる😭だから、勝手に春日影演奏されたの祥ちゃんと同じくらい辛くて😭私の気持ちわかってほしいの😭お願い。どこても行くから😭バンドやらなきゃいけなかった理由もちゃんと話すから😭会って話せたら、きっとわかってもらえると思う😭私は祥ちゃんの味方だから😭会いたいの😭", null, ActivityType.CustomStatus);
            await DelayUnlessMatchmakingAsync(10000);
        }
    }
    #endregion

    #region MSreceive
    private static readonly System.Text.RegularExpressions.Regex _launchTagRegex =
        new(@"\[LAUNCH[：:]\s*(.+?)\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static string BuildUserMessageWithVision(string userText, List<string> descParts)
    {
        if (descParts == null || descParts.Count == 0) return userText;
        string imageDesc = string.Join("\n", descParts);
        // 把圖片描述以清楚的格式告知 Soyo，讓她自然地以這些資訊回應
        string prefix = $"使用者傳送的這張圖片的內容是：\n{imageDesc}";
        return string.IsNullOrWhiteSpace(userText)
            ? prefix
            : $"{prefix}\n\n使用者說：{userText}";
    }

    private async Task HandleSoyoResponseAsync(string result, SocketMessage message, SocketGuildUser talker)
    {
        if (string.IsNullOrWhiteSpace(result))
        {
            await message.Channel.SendMessageAsync(result);
            return;
        }

        var tagMatch = _launchTagRegex.Match(result);
        var cleanText = _launchTagRegex.Replace(result, "").Trim();

        // 先送出 Soyo 的文字回覆
        if (!string.IsNullOrWhiteSpace(cleanText))
            await message.Channel.SendMessageAsync(cleanText);

        // ✅ 新增：如果啟用 TTS 且用戶在語音頻道，就播放語音
        // ConnectAsync 不能在 gateway thread 上 await（會等不到 VOICE_SERVER_UPDATE 而 operation timeout），所以丟到背景執行
        if (_isTtsEnabled && talker?.VoiceChannel != null)
        {
            var voiceChannel = talker.VoiceChannel;
            _ = Task.Run(async () =>
            {
                try
                {
                    // 確保連接到語音頻道
                    if (_audioClient == null || _audioClient.ConnectionState != Discord.ConnectionState.Connected)
                    {
                        _audioClient = await voiceChannel.ConnectAsync(selfDeaf: false, selfMute: false);
                    }

                    // 播放 TTS，同時把語音檔傳到文字頻道
                    await _fishAudioService.SpeakInVoiceChannelAsync(cleanText, talker, _audioClient, message.Channel);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[TTS Error] {ex.Message}");
                }
            });
        }

        if (!tagMatch.Success) return;

        var feature = tagMatch.Groups[1].Value.Trim();
        var channel = message.Channel;
        var userId = talker?.Id ?? message.Author.Id;

        try
        {
            // 產生圖片帶 prompt 參數，獨立處理
            if (feature.StartsWith("產生圖片:") || feature.StartsWith("产生圖片:") || feature.StartsWith("产生图片:"))
            {
                var prompt = feature.Substring("產生圖片:".Length).Trim();
                prompt = feature.Substring("产生圖片:".Length).Trim();
                prompt = feature.Substring("产生图片:".Length).Trim();
                if (!string.IsNullOrWhiteSpace(prompt))
                {
                    var imgSvc = _services.GetRequiredService<AIImageService>();
                    // 偵測 prompt 裡提到的角色，用角色圖做參考
                    var charKeys = AIImageService.DetectCharacterKeys(prompt);
                    prompt = AIImageService.ReplaceCharacterKeysFromPrompt(prompt);
                    Stream stream;
                    if (charKeys.Count > 0)
                    {
                        Console.WriteLine($"[HandleSoyoResponse] 偵測到角色: {string.Join(", ", charKeys)}");
                        stream = await imgSvc.GenerateCharactersImageAsync(prompt, charKeys);
                    }
                    else
                    {
                        stream = await imgSvc.GenerateImageAsync(prompt);
                    }
                    if (stream != null)
                        await channel.SendFileAsync(stream, "image.png");
                    else
                        await channel.SendMessageAsync("圖片產生失敗，AI 服務暫時無法使用 orz");
                }
                return;
            }

            // 歌詞帶歌名（選填歌手）參數，獨立處理，格式：歌詞:歌名 或 歌詞:歌名|歌手
            if (feature.StartsWith("歌詞:"))
            {
                var param = feature.Substring("歌詞:".Length).Trim();
                if (!string.IsNullOrWhiteSpace(param))
                {
                    var parts = param.Split('|', 2);
                    var trackName = parts[0].Trim();
                    var artistName = parts.Length > 1 ? parts[1].Trim() : null;

                    var lyricsSvc = _services.GetRequiredService<LyrisService>();
                    var results = await lyricsSvc.SearchLyricsAsync(trackName, artistName);
                    if (results == null || results.Count == 0)
                    {
                        var notFound = artistName != null
                            ? $"❌ 找不到「{trackName}」（{artistName}）的歌詞"
                            : $"❌ 找不到「{trackName}」的歌詞";
                        await channel.SendMessageAsync(notFound);
                    }
                    else
                    {
                        var r = results[0];
                        var lyricsEmbed = new EmbedBuilder()
                            .WithTitle($"🎵 {r.trackName}")
                            .WithDescription(lyricsSvc.FormatLyrics(r.plainLyrics, 4000))
                            .WithColor(Color.Blue)
                            .AddField("歌手", r.artistName ?? "未知", true)
                            .AddField("專輯", r.albumName ?? "未知", true)
                            .Build();
                        await channel.SendMessageAsync(embed: lyricsEmbed);
                    }
                }
                return;
            }

            if (feature.StartsWith("寶可夢對戰:"))
            {
                var param = feature.Substring("寶可夢對戰:".Length).Trim();
                var svc = _services.GetRequiredService<PokeGameService>();
                
                var playerPokemonList = await svc.GetPlayerDataAsync(userId, talker?.DisplayName ?? talker?.Username ?? "訓練師");
                int pokemonIndex = 0;
                if(playerPokemonList.CaughtPokemon.Any(t => t.Name == param || t.CustomName == param))
                {
                    pokemonIndex = playerPokemonList.CaughtPokemon.FindIndex(t => t.Name == param || t.CustomName == param) + 1;
                }

                var (embed, comp) = await svc.StartBattleSearchAsync(userId, talker?.DisplayName ?? talker?.Username ?? "訓練師", pokemonIndex,channel);
                await channel.SendMessageAsync(embed: embed, components: comp.Build());
                return;
            }

            if (feature.StartsWith("猜單字:"))
            {
                var word = feature.Substring("猜單字:".Length).Trim();

                var svc = _services.GetRequiredService<WordGuessingService>();
                var txt = await svc.Guess(channel, word, talker, "");
                if (!string.IsNullOrWhiteSpace(txt))
                    await channel.SendMessageAsync(txt);
                return;
            }

            if (feature.StartsWith("抓寶可夢"))
            {
                var svc = _services.GetRequiredService<PokeGameService>();
                var (embed, comp) = await svc.CatchPokemonAsync(userId, talker?.DisplayName ?? talker?.Username ?? "訓練師", feature.Contains("幸運"));
                await channel.SendMessageAsync(embed: embed, components: comp.Build());
                return;
            }

            switch (feature) 
            {
                case "1a2b":
                    {
                        var svc = _services.GetRequiredService<Game1A2BService>();
                        var (comp, embed) = await svc.StartGameAsync(userId, "");
                        var sent1a2b = await channel.SendMessageAsync(embed: embed, components: comp.Build());
                        // 記住遊戲訊息，猜完才更新得到同一則（以前沒設 → 猜了畫面都不會動）
                        var s1a2b = svc.GetSession(userId);
                        if (s1a2b != null && s1a2b.MessageId == 0) s1a2b.MessageId = sent1a2b.Id;
                        break;
                    }
                case "猜動漫":
                    {
                        var svc = _services.GetRequiredService<JikanAnimeService>();
                        var (comp, embed) = await svc.StartGameAsync("ctc", false);
                        await channel.SendMessageAsync(embed: embed, components: comp.Build());
                        break;
                    }
                case "2048":
                    {
                        var svc = _services.GetRequiredService<Game2048Service>();
                        var (comp, embed) = await svc.StartGameAsync(channel.Id);
                        await channel.SendMessageAsync(embed: embed, components: comp.Build());
                        break;
                    }
                case "猜英雄":
                    {
                        var svc = _services.GetRequiredService<ValorantService>();
                        var ((comp, embed), silhouette) = await svc.StartGuessAgentImageAsync(channel.Id);
                        if (silhouette != null)
                            await channel.SendFileAsync(silhouette, "agent.png", embed: embed, components: comp.Build());
                        else
                            await channel.SendMessageAsync(embed: embed, components: comp.Build());
                        break;
                    }
                case "推薦動漫":
                    {
                        var svc = _services.GetRequiredService<JikanAnimeService>();
                        var ((comp, embed), _) = await svc.GetSomeRandomAnime("tv", "");
                        await channel.SendMessageAsync(embed: embed, components: comp.Build());
                        break;
                    }
                case "推薦漫畫":
                    {
                        var svc = _services.GetRequiredService<JikanAnimeService>();
                        var ((comp, embed), _) = await svc.GetSomeRandomManga("manga", "");
                        await channel.SendMessageAsync(embed: embed, components: comp.Build());
                        break;
                    }
                case "一言":
                    {
                        var svc = _services.GetRequiredService<UselessApiService>();
                        var pick = new Random().Next(2);
                        string txt = pick == 0
                            ? await svc.GetHitokotoAnimeAsync()
                            : await svc.GetHitokotoGameAsync();
                        if (!string.IsNullOrWhiteSpace(txt))
                            await channel.SendMessageAsync(txt);
                        break;
                    }
                case "冷知識":
                    {
                        var svc = _services.GetRequiredService<UselessApiService>();
                        var txt = await svc.GetUselessFactsAsync();
                        if (!string.IsNullOrWhiteSpace(txt))
                            await channel.SendMessageAsync(txt);
                        break;
                    }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HandleSoyoResponse] Launch '{feature}' 失敗: {ex.Message}");
        }
    }

    public async Task MessageReceivedHandler(SocketMessage message)
    {
        //bool ispassBot = passBotList.Contains(message.Author.Id);
        bool ispassBot = false;
        // 忽略非使用者訊息或機器人訊息（除非在 passBotList 中）還有自己
        if (message is not SocketUserMessage userMessage || (message.Author.IsBot && !ispassBot) || message.Author.Id == _client.CurrentUser.Id) return;

        // 🃏 自由決鬥模式攔截
        // 只有決鬥玩家本人的訊息算出牌；以前頻道裡任何人（含其他 bot）說話都會被丟給決鬥 AI
        if (_freeDuelSvc != null && await _freeDuelSvc.IsDuelPlayerAsync(message.Channel.Id, message.Author.Id))
        {
            if (!message.Content.StartsWith("/"))
            {
                var (fdEmbed, fdComponent, fdMsg) = await _freeDuelSvc.HandleMessageAsync(
                    message.Channel.Id, message.Author.Id, message.Content);
                if (fdMsg != null)
                    await message.Channel.SendMessageAsync(text: fdMsg, embed: fdEmbed, components: fdComponent?.Build());
                return;
            }
        }

        // 🎲 檢查是否在 TRPG 遊戲頻道中
        var trpgUser = message.Author as SocketGuildUser;
        if (trpgUser != null && !message.Author.IsBot && await _trpgService.IsAdventureActiveAsync(message.Channel.Id)) // 其他 bot 說話不算冒險行動
        {
            // 如果訊息不是指令，則視為冒險行動
            if (!message.Content.StartsWith("/"))
            {
                var (trpgText, trpgImagePrompt) = await _trpgService.ProcessAdventureActionAsync(message.Channel.Id, trpgUser, message.Content);
                if (!string.IsNullOrEmpty(trpgText))
                {
                    await message.Channel.SendMessageAsync(trpgText);
                    // 異步生成並發送場景圖片
                    if (!string.IsNullOrWhiteSpace(trpgImagePrompt))
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var imgSvc = _services.GetRequiredService<AIImageService>();
                                var stream = await imgSvc.GenerateImageAsync(trpgImagePrompt);
                                if (stream != null)
                                    await message.Channel.SendFileAsync(stream, "scene.png", $"🖼️ *{trpgImagePrompt}*");
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"[TRPG Image] 場景圖片生成失敗: {ex.Message}");
                            }
                        });
                    }
                }
                return;
            }
        }

        bool isMentioned = message.MentionedUsers.Any(u => u.Id == _client.CurrentUser.Id);
        bool isSelf = message.Author.Id == _client.CurrentUser.Id;

        // 遊戲王決鬥 NLP（頻道有決鬥中才偵測）
        var ygoSvc = _services?.GetService<YgoDuelService>();
        if (ygoSvc != null && ygoSvc.IsChannelInDuel(message.Channel.Id) && !isSelf)
        {
            var (ygoEmbed, ygoComp) = await ygoSvc.ProcessNlpAsync(message.Channel.Id, message.Author.Id, message.Content);
            if (ygoEmbed != null)
            {
                await message.Channel.SendMessageAsync(embed: ygoEmbed, components: ygoComp?.Build());
                return;
            }
        }

        // 🎵 猜歌詞遊戲答題偵測
        var lgSvc2 = _services?.GetService<LyricsGameService>();
        if (lgSvc2 != null && lgSvc2.HasActiveGame(message.Channel.Id) && !message.Content.StartsWith("/"))
        {
            var gameMsgId = lgSvc2.GetGameMessageId(message.Channel.Id);
            var (correct, revealEmb, nextComp) = lgSvc2.CheckAnswer(message.Channel.Id, message.Content);
            if (correct && revealEmb != null)
            {
                try { await userMessage.AddReactionAsync(new Emoji("✅")); } catch { }
                try
                {
                    var gameMsg = await message.Channel.GetMessageAsync(gameMsgId) as IUserMessage;
                    if (gameMsg != null)
                        await gameMsg.ModifyAsync(m => { m.Embed = revealEmb; m.Components = nextComp?.Build(); });
                }
                catch { }
            }
        }

        // 🎵 接歌詞遊戲答題偵測
        if (lgSvc2 != null && !message.Content.StartsWith("/"))
        {
            var channelId = message.Channel.Id;
            if (await lgSvc2.HasActiveCompleteGameAsync(channelId))
            {
                var gameMsgId = await lgSvc2.GetCompleteGameMessageIdAsync(channelId);
                var (correct, revealEmb, nextComp) = await lgSvc2.CheckCompleteAnswerAsync(channelId, message.Content);
                if (correct && revealEmb != null)
                {
                    try { await userMessage.AddReactionAsync(new Emoji("✅")); } catch { }
                    try
                    {
                        var gameMsg = await message.Channel.GetMessageAsync(gameMsgId) as IUserMessage;
                        if (gameMsg != null)
                            await gameMsg.ModifyAsync(m => { m.Embed = revealEmb; m.Components = new ComponentBuilder().Build(); });
                        await message.Channel.SendMessageAsync(components: nextComp?.Build());
                    }
                    catch { }
                }
            }
        }

        if (isMentioned ||
            message.Content.ToLower().Contains("soyo") ||
            message.Content.ToLower().Contains("搜幽林") ||
                message.Content.ToLower().Contains("crychic") ||
                message.Content.ToLower().Contains("長期") ||
                message.Content.ToLower().Contains("爽世") ||
                message.Content.ToLower().Contains("爽食") ||
                message.Content.ToLower().Contains("素食"))
        {
            var talker = message.Author as SocketGuildUser;
            // 用「伺服器 + 頻道」當記憶 key，避免不同頻道上下文互相污染
            var channelKey = $"{message.Channel.Id}";

            string result = string.Empty;

            // 取得最近 5 則對話歷史（不包含目前這則）
            var recentMessages = await message.Channel.GetMessagesAsync(message, Direction.Before, 5).FlattenAsync();
            var contextMessages = recentMessages.Where(m => !m.Author.IsBot || passBotList.Contains(m.Author.Id)).ToList();

            using (message.Channel.EnterTypingState())
            {
                // 收集所有圖片描述（當前訊息 + 被回覆訊息）
                var allDescParts = new List<string>();

                // 當前訊息的圖片
                foreach (var att in message.Attachments.Where(a => a.ContentType?.StartsWith("image/") == true))
                {
                    try
                    {
                        var desc = await _openRouterService.DescribeImageAsync(att.Url);
                        if (!string.IsNullOrWhiteSpace(desc)) allDescParts.Add(desc);
                    }
                    catch { }
                }

                if (message.Reference != null)
                {
                    var repliedMessage = await message.Channel.GetMessageAsync(message.Reference.MessageId.Value);
                    if (repliedMessage != null)
                    {
                        // 被回覆訊息的圖片
                        foreach (var att in repliedMessage.Attachments.Where(a => a.ContentType?.StartsWith("image/") == true))
                        {
                            try
                            {
                                var desc = await _openRouterService.DescribeImageAsync(att.Url);
                                if (!string.IsNullOrWhiteSpace(desc)) allDescParts.Add(desc);
                            }
                            catch { }
                        }

                        string userMsg = BuildUserMessageWithVision(message.Content, allDescParts);
                        var typingCts1 = new System.Threading.CancellationTokenSource();
                        result = await _openRouterService.GenerateTextAsync(userMsg, talker, true, channelKey, repliedMessage, contextMessages, twoStageSearch: true,
                            onStage1Ready: async s => {
                                await HandleSoyoResponseAsync(s, message, talker);
                                _ = Task.Run(async () => {
                                    try { while (!typingCts1.Token.IsCancellationRequested) { await message.Channel.TriggerTypingAsync(); await Task.Delay(9000, typingCts1.Token); } }
                                    catch (OperationCanceledException) { }
                                });
                            },
                            onValorantEmbed: async embed => {
                                await message.Channel.SendMessageAsync(embed: embed);
                            });
                        typingCts1.Cancel();
                        if (!string.IsNullOrWhiteSpace(result))
                            await HandleSoyoResponseAsync(result, message, talker);
                        return;
                    }
                }
                else
                {
                    string userMsg = BuildUserMessageWithVision(message.Content, allDescParts);
                    var typingCts2 = new System.Threading.CancellationTokenSource();
                    result = await _openRouterService.GenerateTextAsync(userMsg, talker, true, channelKey, null, contextMessages, twoStageSearch: true,
                        onStage1Ready: async s => {
                            await HandleSoyoResponseAsync(s, message, talker);
                            _ = Task.Run(async () => {
                                try { while (!typingCts2.Token.IsCancellationRequested) { await message.Channel.TriggerTypingAsync(); await Task.Delay(9000, typingCts2.Token); } }
                                catch (OperationCanceledException) { }
                            });
                        },
                        onValorantEmbed: async embed => {
                            await message.Channel.SendMessageAsync(embed: embed);
                        });
                    typingCts2.Cancel();
                    if (!string.IsNullOrWhiteSpace(result))
                        await HandleSoyoResponseAsync(result, message, talker);
                    return;
                }
            }
        }

        // Steam 連結重複偵測
        if (message.Content.Contains("https://store.steampowered.com/", StringComparison.OrdinalIgnoreCase))
        {
            var steamDup = await _setTextService.CheckSteamLinkAsync(
                message.Content, message.Channel.Id, message.Id, message.Author.Id);
            if (steamDup.HasValue)
            {
                var (origChId, origMsgId, origUserId) = steamDup.Value;
                if (origMsgId != 0)
                {
                    // 有記錄原始訊息 ID → 回覆原始訊息，@一開始傳訊息的人
                    try
                    {
                        var origChannel = _client.GetChannel(origChId) as IMessageChannel ?? message.Channel;
                        await origChannel.SendMessageAsync(
                            $"耖你媽，<@{origUserId}> 傳過了",
                            messageReference: new Discord.MessageReference(origMsgId, origChId));
                    }
                    catch
                    {
                        await message.Channel.SendMessageAsync($"耖你媽，<@{origUserId}> 傳過了");
                    }
                }
                else
                {
                    // 舊格式（沒有 messageId）→ 直接回傳
                    await message.Channel.SendMessageAsync("耖你媽，傳過了");
                }
            }
        }

        string match = await _setTextService.Match(message.Content.ToLower());
        if (!string.IsNullOrEmpty(match))
        {
            await message.Channel.SendMessageAsync(match);
        }

        if (!message.Content.StartsWith("$$")) return;
        string cmd = message.Content.Substring(2);
        var channel = message.Channel as IMessageChannel;
        var user = message.Author as SocketGuildUser;
        _uuser = user;
        champService = new GetChampService();

        if (user == null)
            return;

        //撥放
        if (cmd.StartsWith("play"))
        {
            var query = cmd.Substring(4).Trim();
            await PlayMusicAsync(channel, user, query);
        }
        else if (cmd.ToLower().StartsWith("skill"))
        {
            var champName = cmd.Substring(5).Trim();
            await champService.GetChampSkillsAsync(channel, champName);
        }
        else if (cmd.ToLower().StartsWith("mine"))
        {
            // $$mine 高 寬（Discord 按鈕最多 5x5；沒填或填錯就用 5x5）
            var mineArgs = cmd.Length > 4 ? cmd.Substring(4).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
            int height = mineArgs.Length > 0 && int.TryParse(mineArgs[0], out var mh) ? Math.Clamp(mh, 3, 5) : 5;
            int width = mineArgs.Length > 1 && int.TryParse(mineArgs[1], out var mw) ? Math.Clamp(mw, 3, 5) : 5;
            var mineService = _services.GetService<MineGameService>();
            var (component, embed) = await mineService.StartGameAsync(user.Id, height, width);
            await channel.SendMessageAsync(embed: embed, components: component.Build());
        }
        else if (cmd.ToLower().StartsWith("p"))
        {
            var query = cmd.Substring(1).Trim();
            await PlayMusicAsync(channel, user, query);
        }
        //bilibili
        else if (cmd.StartsWith("b"))
        {
            var url = cmd.Substring(1).Trim();
            await PlayBiblibiliMusicAsync(channel, user, url);
        }
        //停止監聽語音（必須放在 unloop 的 "u" 和列清單的 "li" 之前，避免前綴撞到）
        else if (cmd.ToLower().StartsWith("unlisten"))
        {
            if (user?.VoiceChannel != null)
            {
                var voiceChannelId = user.VoiceChannel.Id;
                // 語音連線操作不能在 gateway thread 上等待，否則會 operation timeout
                _ = Task.Run(async () =>
                {
                    await _groqWhisperService.StopListeningAsync(voiceChannelId);
                    await channel.SendMessageAsync($"🔇 已停止監聽語音頻道");
                });
            }
            else
            {
                await channel.SendMessageAsync("你不在語音頻道中");
            }
        }
        //開始監聽語音
        else if (cmd.ToLower().StartsWith("listen"))
        {
            if (user?.VoiceChannel != null)
            {
                var voiceChannelName = user.VoiceChannel.Name;
                _ = Task.Run(async () =>
                {
                    var started = await StartVoiceListeningAsync(user);
                    await channel.SendMessageAsync(started
                        ? $"👂 開始監聽語音頻道: {voiceChannelName}"
                        : "❌ 無法開始監聽（可能已在監聽中，或語音連線失敗）");
                });
            }
            else
            {
                await channel.SendMessageAsync("你不在語音頻道中");
            }
        }
        //跳過
        else if (cmd.ToLower().StartsWith("s") || cmd.StartsWith("skip"))
        {
            await SkipMusic(channel, user);
        }
        //循環和解除
        else if (cmd.ToLower().StartsWith("loop") || cmd.ToLower().StartsWith("lo"))
        {
            await LoopMusic(channel, user);
        }
        else if (cmd.ToLower().StartsWith("unloop") || cmd.ToLower().StartsWith("u"))
        {
            await UnLoopMusic(channel, user);
        }
        //推薦
        else if (cmd.ToLower().StartsWith("r"))
        {
            if (_RelateSwitch)
            {
                _RelateSwitch = false;
                await RelatedMusicAsync(channel, user);
            }
            else
            {
                _RelateSwitch = true;
                _isRelatedOn = false;
                _SongBeenPlayedList.Clear();
                await channel.SendMessageAsync("取消推薦");
            }
        }
        //查詢
        else if (cmd.ToLower().StartsWith("find"))
        {
            var query = cmd.Substring(4).Trim();
            string url = await GetYoutubeUrlByNameAsync(channel, query);
            if (url == "")
            {
                Console.WriteLine("空");
                return;
            }
            else
            {
                await PlayMusicAsync(channel, user, url);
            }
        }
        else if (cmd.ToLower().StartsWith("f"))
        {
            var query = cmd.Substring(1).Trim();
            string url = await GetYoutubeUrlByNameAsync(channel, query);
            if (url == "")
            {
                Console.WriteLine("空");
                return;
            }
            else
            {
                await PlayMusicAsync(channel, user, url);
            }
        }
        //列出清單
        else if (cmd.ToLower().StartsWith("li"))
        {
            await CalledPlayListAsync(channel, user);
        }
        //爆
        else if (cmd.ToLower().StartsWith("e") || cmd.StartsWith("爆"))
        {
            await EarRapeAsync(channel, user);
        }
        //TTS 開關
        else if (cmd.ToLower().StartsWith("tts"))
        {
            _isTtsEnabled = !_isTtsEnabled;
            await channel.SendMessageAsync(_isTtsEnabled ? "✅ TTS 已啟用" : "❌ TTS 已關閉");
        }
        else
        {
            await channel.SendMessageAsync("亂打一通");
        }
    }
    #endregion

    #region 撥放音樂事件
    public async Task PlayMusicAsync(IMessageChannel channel, SocketGuildUser user, string query)
    {
        if (user?.VoiceChannel == null)
        {
            await channel.SendMessageAsync("不進語音房是要撥個ㄐ8? 我去妳房間撥你衣服比較快 ");
            return;
        }

        // 檢查影片是否有效（非致命性檢查）
        var isVideoAlive = await CheckYoutubeUrlAliveAsync(query, channel);
        if (!isVideoAlive && !_isRelatedOn)
        {
            await channel.SendMessageAsync($"⚠️ 警告：無法驗證影片有效性，但仍會嘗試下載。如果這是地區限制問題，下載可能會失敗。");
            Console.WriteLine($"[PLAY WARNING] 影片檢查失敗，但仍繼續嘗試下載: {query}");
            // 不直接 return，給下載一次機會
        }


        var voiceChannel = user.VoiceChannel;
        _songQueue.Enqueue(query);



        if (!_isPlaying)
        {
            _isPlaying = true;
            await CalledPlayListAsync(channel, user);
            _ = Task.Run(async () =>
            {
                await PlayNextSongAsync(channel, voiceChannel);
            });
        }
        else
        {
            if (!_isRelatedOn)
            {
                await CalledPlayListAsync(channel, user);
            }

        }
    }
    public async Task PlayBiblibiliMusicAsync(IMessageChannel channel, SocketGuildUser user, string url)
    {
        try
        {
            if (user?.VoiceChannel == null)
            {
                await channel.SendMessageAsync("不進語音房是要撥個ㄐ8? 我去妳房間撥你衣服比較快 ");
                return;
            }

            var voiceChannel = user.VoiceChannel;
            _songQueue.Enqueue(url);

            if (!_isPlaying)
            {
                _isPlaying = true;
                await CalledPlayListForBBAsync(channel, user);
                _ = Task.Run(async () =>
                {
                    await PlayNextSongAsync(channel, voiceChannel);
                });
            }
            else
            {
                if (!_isRelatedOn)
                {
                    await CalledPlayListAsync(channel, user);
                }

            }
        }
        catch (Exception ex)
        {
            await channel.SendMessageAsync("下載失敗摟");
            await channel.SendMessageAsync(ex.ToString());
        }
    }
    public async Task SkipMusic(IMessageChannel channel, SocketGuildUser user)
    {
        if (user?.VoiceChannel == null)
        {
            await channel.SendMessageAsync("不進語音房是要跳ㄐㄐ");
            return;
        }
        if (_isPlaying)
        {
            await channel.SendMessageAsync($"你這個人滿腦子都只想到自己呢 ");
            _isSkipRequest = true;
        }
        else
        {
            await channel.SendMessageAsync("沒歌了是要跳什麼");
        }
    }
    public async Task LoopMusic(IMessageChannel channel, SocketGuildUser user)
    {
        if (user?.VoiceChannel == null)
        {
            return;
        }
        if (_isPlaying)
        {
            await channel.SendMessageAsync($"組一輩子Crychic");
            _LoopingSongUrl = _NowPlayingSongUrl;
        }
        else
        {
            await channel.SendMessageAsync("沒歌了是要循環甚麼 戀愛嗎");
        }
    }
    public async Task UnLoopMusic(IMessageChannel channel, SocketGuildUser user)
    {
        if (user?.VoiceChannel == null)
        {
            await channel.SendMessageAsync("你不進語音是結束不掉的");
            return;
        }
        if (_isPlaying)
        {
            await channel.SendMessageAsync($"要持續一輩子是很困難的");
            _LoopingSongUrl = "";
        }
        else
        {
            await channel.SendMessageAsync("沒歌了 已經維持不下去了..");
        }
    }
    public async Task CalledPlayListAsync(IMessageChannel channel, SocketGuildUser user)
    {

        if (_songQueue.Count == 0)
        {
            await channel.SendMessageAsync("沒歌你還想要清單?");
            return;
        }

        var random = RandomColor();

        // 创建一个新的 EmbedBuilder
        var embedBuilder = new EmbedBuilder()
        {
            Title = "目前歌單資訊",
            Color = random
        };

        if (_songQueue.Count != 0)
        {
            embedBuilder.AddField("目前歌單數量", $"{_songQueue.Count.ToString()}", true);
        }


        if (!string.IsNullOrEmpty(_NowPlayingSongUrl))
        {
            embedBuilder.AddField("目前正在撥放名稱", await GetVideoIDAsync(_NowPlayingSongUrl), true);
        }
        if (!string.IsNullOrEmpty(_NowPlayingSongUrl))
        {
            embedBuilder.AddField("歌曲網址", _NowPlayingSongUrl, true);
            embedBuilder.AddField($"目前待撥清單", "=======================================================================", true);
        }
        int count = 0;
        // 添加待播放的歌曲列表
        foreach (var song in _songQueue)
        {
            count++;
            string a = song;
            string b = await GetVideoIDAsync(a);
            embedBuilder.AddField($"第 {count} 首", b, false);

        }

        // 发送 Embed 消息
        await channel.SendMessageAsync(embed: embedBuilder.Build());

    }
    public async Task CalledPlayListForBBAsync(IMessageChannel channel, SocketGuildUser user)
    {

        if (_songQueue.Count == 0)
        {
            await channel.SendMessageAsync("沒歌你還想要清單?");
            return;
        }

        var random = RandomColor();

        // 创建一个新的 EmbedBuilder
        var embedBuilder = new EmbedBuilder()
        {
            Title = "目前歌單資訊",
            Color = random
        };

        if (_songQueue.Count != 0)
        {
            embedBuilder.AddField("目前歌單數量", $"{_songQueue.Count.ToString()}", true);
        }


        if (!string.IsNullOrEmpty(_NowPlayingSongUrl))
        {
            embedBuilder.AddField("目前正在撥放名稱", await GetVideoIDAsync(_NowPlayingSongUrl), true);
        }
        if (!string.IsNullOrEmpty(_NowPlayingSongUrl))
        {
            embedBuilder.AddField("歌曲網址", _NowPlayingSongUrl, true);
            embedBuilder.AddField($"目前待撥清單", "=======================================================================", true);
        }
        int count = 0;
        // 添加待播放的歌曲列表
        foreach (var song in _songQueue)
        {
            count++;
            string a = song;
            string b = await GetBilibiliTitleAsync(a);
            embedBuilder.AddField($"第 {count} 首", b, false);

        }

        // 发送 Embed 消息
        await channel.SendMessageAsync(embed: embedBuilder.Build());

    }
    public async Task RelatedMusicAsync(IMessageChannel channel, SocketGuildUser user)
    {
        if (user?.VoiceChannel == null)
        {
            return;
        }
        string url;
        if (_isPlaying)
        {
            if (_SongBeenPlayedList.Count == 0)
            {
                _SongBeenPlayedList.Add(_NowPlayingSongID);
            }
            url = await SearchRelateVideoAsync(channel, _NowPlayingSongName);
            if (string.IsNullOrEmpty(url))
            {
                return;
            }
        }
        else
        {
            await channel.SendMessageAsync("沒點歌還想要推薦 那就聽春日影吧");
            _NowPlayingSongID = "-kZBuzsZ7Ho";
            url = "https://www.youtube.com/watch?v=-kZBuzsZ7Ho&ab_channel=MyGO%21%21%21%21%21-Topic";
            _SongBeenPlayedList.Add(_NowPlayingSongID);
        }
        _isRelatedOn = true;

        await PlayMusicAsync(channel, user, url);
    }

    // 新增公開方法供 SlashCommandHandler 使用
    public async Task HandleRelatedMusicAsync(IMessageChannel channel, SocketGuildUser user)
    {
        if (_RelateSwitch)
        {
            _RelateSwitch = false;
            await RelatedMusicAsync(channel, user);
        }
        else
        {
            _RelateSwitch = true;
            _isRelatedOn = false;
            _SongBeenPlayedList.Clear();
            await channel.SendMessageAsync("取消推薦");
        }
    }
    public async Task EarRapeAsync(IMessageChannel channel, SocketGuildUser user)
    {
        if (user?.VoiceChannel == null)
        {
            await channel.SendMessageAsync("要進語音诶 還是你想不進語音偷偷ear rape別人？ 想要的話跟我講 我改");
            return;
        }
        _isEarRapeOn = !_isEarRapeOn;
    }
    #endregion

    #region 撥放音樂
    //1可2可3不可   why??  =====> delay時間不夠長 貌似取決於電腦效能&網路
    public async Task PlayNextSongAsync(IMessageChannel channel, SocketVoiceChannel voiceChannel)
    {
        //songqueue為空 ／loop沒啟動／沒有開推薦
        if (_songQueue.Count == 0 && _LoopingSongUrl == "" && _isRelatedOn == false)
        {
            _isPlaying = false;
            await channel.SendMessageAsync("沒歌ㄌ");
            _NowPlayingSongUrl = "";
            return;
        }
        //推薦開啟／且歌單只剩一首歌時
        if (_isRelatedOn && _songQueue.Count == 1)
        {
            await RelatedMusicAsync(channel, _uuser);
        }
        _isPlaying = true;
        string songUrl;
        //正常情況
        if (_LoopingSongUrl == "")
        {
            songUrl = _songQueue.Dequeue(); // 取出下一首歌
        }
        //開啟loop時
        else
        {
            songUrl = _LoopingSongUrl;
        }
        _NowPlayingSongUrl = songUrl;
        string filepath = "";
        if (_isRelatedOn)
        {
            await CalledPlayListAsync(channel, _uuser);
        }

        try
        {
            Console.WriteLine("沒有下載前的檔案位置" + filepath);
            if (songUrl.Contains("bili"))
                filepath = await DownloadBilibiliAudioAsync(songUrl);
            else
                filepath = await DownloadAudioAsync(songUrl);
            Console.WriteLine("成功下載後的檔案位置" + filepath);

            // 驗證檔案存在且可讀取
            if (!File.Exists(filepath))
            {
                Console.WriteLine($"[PLAY ERROR] 檔案不存在: {filepath}");
                await channel.SendMessageAsync("❌ 下載的檔案不存在");
                return;
            }
            var fileInfo = new FileInfo(filepath);
            Console.WriteLine($"[PLAY DEBUG] 檔案大小: {fileInfo.Length} bytes");

            await Task.Delay(2000);

            Console.WriteLine($"[PLAY DEBUG] 準備連接語音頻道");
            Console.WriteLine($"[PLAY DEBUG] 當前 _audioClient 狀態: {_audioClient?.ConnectionState.ToString() ?? "null"}");

            try
            {
                if (_audioClient == null || _audioClient.ConnectionState != Discord.ConnectionState.Connected)
                {
                    Console.WriteLine($"[PLAY DEBUG] 嘗試連接語音頻道: {voiceChannel.Name}");
                    Console.WriteLine($"[PLAY DEBUG] VoiceChannel ID: {voiceChannel.Id}");
                    Console.WriteLine($"[PLAY DEBUG] Guild: {voiceChannel.Guild.Name}");

                    _audioClient = await voiceChannel.ConnectAsync(selfDeaf: false, selfMute: false);

                    Console.WriteLine($"[PLAY DEBUG] 連接成功，狀態: {_audioClient.ConnectionState}");

                    // 等待連接穩定
                    await Task.Delay(500);
                    Console.WriteLine($"[PLAY DEBUG] 等待後狀態: {_audioClient.ConnectionState}");
                }
                else
                {
                    Console.WriteLine($"[PLAY DEBUG] 已連接，跳過連接步驟");
                }
            }
            catch (Exception connectEx)
            {
                Console.WriteLine($"[PLAY ERROR] 連接語音頻道失敗: {connectEx.Message}");
                Console.WriteLine($"[PLAY ERROR] Exception Type: {connectEx.GetType().Name}");
                Console.WriteLine($"[PLAY ERROR] Stack Trace: {connectEx.StackTrace}");

                if (connectEx.InnerException != null)
                {
                    Console.WriteLine($"[PLAY ERROR] Inner Exception: {connectEx.InnerException.Message}");
                    Console.WriteLine($"[PLAY ERROR] Inner Stack Trace: {connectEx.InnerException.StackTrace}");
                }

                await channel.SendMessageAsync($"❌ 無法連接語音頻道: {connectEx.Message}");
                return;
            }

            Console.WriteLine($"[PLAY DEBUG] 創建 PCM 串流");
            AudioOutStream output = null;

            try
            {
                output = _audioClient.CreatePCMStream(AudioApplication.Mixed);
                Console.WriteLine($"[PLAY DEBUG] PCM 串流創建成功");
            }
            catch (Exception streamEx)
            {
                Console.WriteLine($"[PLAY ERROR] 創建 PCM 串流失敗: {streamEx.Message}");
                Console.WriteLine($"[PLAY ERROR] Stack Trace: {streamEx.StackTrace}");
                await channel.SendMessageAsync($"❌ 無法創建音訊串流: {streamEx.Message}");
                return;
            }

            Console.WriteLine($"[PLAY DEBUG] 啟動 FFmpeg process");
            var ffmpegProcess = CreatePcmStreamProcess(filepath, _isEarRapeOn);

            // 檢查 FFmpeg 是否啟動成功
            if (ffmpegProcess == null)
            {
                await channel.SendMessageAsync("❌ FFmpeg 啟動失敗");
                Console.WriteLine("[PLAY ERROR] FFmpeg process 為 null");
                return;
            }

            Console.WriteLine($"[PLAY DEBUG] FFmpeg process ID: {ffmpegProcess.Id}");
            Console.WriteLine($"[PLAY DEBUG] FFmpeg 已啟動，開始串流");

            // 讀取 FFmpeg 的錯誤輸出（用於除錯）
            _ = Task.Run(async () =>
            {
                var errorReader = ffmpegProcess.StandardError;
                string line;
                while ((line = await errorReader.ReadLineAsync()) != null)
                {
                    Console.WriteLine($"[FFmpeg ERROR] {line}");
                }
            });

            try
            {
                byte[] buffer = new byte[4096];
                int bytesRead;
                int totalBytesRead = 0;

                while ((bytesRead = await ffmpegProcess!.StandardOutput.BaseStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    if (_isSkipRequest)
                    {
                        Console.WriteLine($"[PLAY DEBUG] 收到跳過請求");
                        _isSkipRequest = false;
                        break;
                    }
                    await output.WriteAsync(buffer, 0, bytesRead);
                    totalBytesRead += bytesRead;

                    // 每 1MB 輸出一次進度
                    if (totalBytesRead % (1024 * 1024) == 0)
                    {
                        Console.WriteLine($"[PLAY DEBUG] 已串流: {totalBytesRead / (1024 * 1024)} MB");
                    }
                }

                Console.WriteLine($"[PLAY DEBUG] 串流完成，總共: {totalBytesRead} bytes");
                await output.FlushAsync();
            }
            catch (Exception streamEx)
            {
                Console.WriteLine($"[PLAY ERROR] 串流錯誤: {streamEx.Message}");
                Console.WriteLine($"[PLAY ERROR] Stack Trace: {streamEx.StackTrace}");
                await channel.SendMessageAsync($"❌ 播放錯誤: {streamEx.Message}");
            }
            finally
            {
                Console.WriteLine($"[PLAY DEBUG] 清理資源");
                ffmpegProcess?.Kill();
                ffmpegProcess?.Dispose();
            }

            File.Delete(filepath);
            output.Dispose();
            await PlayNextSongAsync(channel, voiceChannel);
        }
        catch (Exception ex)
        {
            await channel.SendMessageAsync($"我從來不覺得寫程式開心過:PlayNextSongAsync {ex.Message} {ex}");
        }
    }
    #endregion

    #region yt相關
    // ── yt-dlp 影片資訊 ───────────────────────────────────────────────
    // 以前每首歌都跑 3~4 次 `yt-dlp -J`，每次把整包影片 JSON（常常好幾 MB，含所有格式清單）讀進記憶體；
    // 現在只 --print 需要的 id / 長度 / 標題，同一個網址 30 分鐘內共用結果。
    private sealed record YtMeta(string Id, string Title, double? Duration);
    private static readonly ConcurrentDictionary<string, (DateTime At, YtMeta Meta)> _ytMetaCache = new();
    private const string YtMetaSep = "|#|";

    // 同時讀 stdout / stderr，避免其中一邊塞滿管線緩衝區讓 process 卡住
    private static async Task<(int exitCode, string stdout, string stderr)> RunProcessAsync(ProcessStartInfo psi)
    {
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        using var process = Process.Start(psi);
        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(outTask, errTask);
        await process.WaitForExitAsync();
        return (process.ExitCode, outTask.Result, errTask.Result);
    }

    private async Task<(YtMeta meta, string error)> GetYtMetaAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return (null, "");
        if (_ytMetaCache.TryGetValue(url, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(30))
            return (cached.Meta, "");

        var (code, stdout, stderr) = await RunProcessAsync(new ProcessStartInfo
        {
            FileName = "yt-dlp",
            Arguments = $"--skip-download --no-playlist --no-warnings --encoding utf-8 --no-check-certificate --extractor-args \"youtube:player_client=android,web\" --print \"%(id)s{YtMetaSep}%(duration)s{YtMetaSep}%(title)s\" {url}",
        });

        var line = (stdout ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains(YtMetaSep));
        if (code != 0 || line == null)
        {
            Console.WriteLine($"[yt-dlp meta] 失敗 ExitCode={code}: {(stderr ?? "").Substring(0, Math.Min(200, (stderr ?? "").Length))}");
            return (null, stderr ?? "");
        }
        var parts = line.Split(YtMetaSep, 3);
        if (parts.Length < 3 || string.IsNullOrWhiteSpace(parts[0]) || parts[0] == "NA")
            return (null, stderr ?? "");

        double? duration = double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        var meta = new YtMeta(parts[0], parts[2] == "NA" ? "" : parts[2], duration);
        if (_ytMetaCache.Count > 200) _ytMetaCache.Clear();
        _ytMetaCache[url] = (DateTime.UtcNow, meta);
        return (meta, "");
    }

    public async Task<string> GetVideoIDAsync(string url)
    {
        try
        {
            var (meta, _) = await GetYtMetaAsync(url);
            return meta?.Title ?? "";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GetVideoIDAsync] 例外: {ex.Message}");
            return "";
        }
    }
    public async Task<string> DownloadAudioAsync(string url)
    {
        Console.WriteLine($"[DOWNLOAD DEBUG] 開始下載: {url}");
        var tempDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "temp");
        Directory.CreateDirectory(tempDirectory);

        // 先取得影片 ID 和標題
        Console.WriteLine($"[DOWNLOAD DEBUG] 步驟 1: 取得影片 ID");
        var videoId = await GetYoutubeVideoIdAsync(url);
        if (string.IsNullOrEmpty(videoId))
        {
            Console.WriteLine($"[DOWNLOAD ERROR] 無法取得影片 ID");
            throw new Exception("連結無效");
        }
        Console.WriteLine($"[DOWNLOAD DEBUG] 影片 ID: {videoId}");

        _NowPlayingSongID = videoId;
        _NowPlayingSongName = await GetVideoIDAsync(url);
        Console.WriteLine($"[DOWNLOAD DEBUG] 影片名稱: {_NowPlayingSongName}");

        var filePrefix = Guid.NewGuid().ToString();
        var outputTemplate = Path.Combine(tempDirectory, $"{filePrefix}.%(ext)s");

        Console.WriteLine($"[DOWNLOAD DEBUG] 步驟 2: 開始嘗試下載，輸出檔案前綴: {filePrefix}");

        // 嘗試多種格式策略
        string[] formatOptions = new[]
        {
            "bestaudio[ext=m4a]/bestaudio[ext=webm]/bestaudio",
            "bestaudio",
            "worst",
            ""  // 不指定格式
        };

        // 策略 1: 先不用 cookie 嘗試（避免地區衝突）
        Console.WriteLine($"[DOWNLOAD DEBUG] 策略 1: 不使用 cookie");
        foreach (var formatOption in formatOptions)
        {
            Console.WriteLine($"[DOWNLOAD DEBUG] 嘗試格式: '{formatOption}'");

            var formatArg = string.IsNullOrEmpty(formatOption) ? "" : $"-f {formatOption} ";
            var args = $"{formatArg}-x --audio-format mp3 --no-check-certificate --extractor-args \"youtube:player_client=android,web\" -o \"{outputTemplate}\" {url}";

            var processInfo = new ProcessStartInfo
            {
                FileName = "yt-dlp",
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using (var process = Process.Start(processInfo))
            {
                var outputTask = process.StandardOutput.ReadToEndAsync();
                var errorTask = process.StandardError.ReadToEndAsync();
                await Task.WhenAll(outputTask, errorTask);
                string output = outputTask.Result, error = errorTask.Result;
                await process.WaitForExitAsync();

                Console.WriteLine($"[DOWNLOAD DEBUG] 格式 '{formatOption}' - ExitCode: {process.ExitCode}");

                if (process.ExitCode == 0)
                {
                    var downloadedFile = Directory
                        .EnumerateFiles(tempDirectory, $"{filePrefix}.*")
                        .FirstOrDefault(f => Path.GetExtension(f).Equals(".mp3", StringComparison.OrdinalIgnoreCase));

                    if (!string.IsNullOrEmpty(downloadedFile))
                    {
                        Console.WriteLine($"[DOWNLOAD SUCCESS] 下載成功（無 cookie）: {downloadedFile}");
                        return downloadedFile;
                    }
                }
                else
                {
                    Console.WriteLine($"[DOWNLOAD DEBUG] 失敗原因: {error.Substring(0, Math.Min(200, error.Length))}");
                }
            }
        }

        // 策略 2: 如果不用 cookie 全部失敗，再試用 cookie（可能是需要認證的影片）
        Console.WriteLine($"[DOWNLOAD DEBUG] 策略 2: 使用 cookie（策略 1 全部失敗）");
        foreach (var formatOption in formatOptions)
        {
            Console.WriteLine($"[DOWNLOAD DEBUG] 嘗試格式（帶 cookie）: '{formatOption}'");

            var formatArg = string.IsNullOrEmpty(formatOption) ? "" : $"-f {formatOption} ";
            var result = await ExecuteYtDlpAsync($"{formatArg}-x --audio-format mp3 --no-check-certificate -o \"{outputTemplate}\" {url}");

            Console.WriteLine($"[DOWNLOAD DEBUG] 格式 '{formatOption}' - ExitCode: {result.exitCode}");

            if (result.exitCode == 0)
            {
                var downloadedFile = Directory
                    .EnumerateFiles(tempDirectory, $"{filePrefix}.*")
                    .FirstOrDefault(f => Path.GetExtension(f).Equals(".mp3", StringComparison.OrdinalIgnoreCase));

                if (!string.IsNullOrEmpty(downloadedFile))
                {
                    Console.WriteLine($"[DOWNLOAD SUCCESS] 下載成功（有 cookie）: {downloadedFile}");
                    return downloadedFile;
                }
            }
        }

        Console.WriteLine($"[DOWNLOAD ERROR] YouTube 下載失敗（所有策略都嘗試過）");
        throw new Exception($"YouTube 下載失敗: 所有格式和策略都已嘗試");
    }
    public async Task<string> GetYoutubeUrlByNameAsync(IMessageChannel channel, string query)
    {
        try
        {
            var (exitCode, output, error) = await ExecuteYtDlpAsync($"--skip-download --get-id --default-search ytsearch1: \"{query}\"");

            if (exitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                var videoId = output.Trim();
                var videoUrl = $"https://www.youtube.com/watch?v={videoId}";
                await channel.SendMessageAsync(videoUrl);
                return videoUrl;
            }

            await channel.SendMessageAsync("找不到歌曲");
            if (!string.IsNullOrEmpty(error))
            {
                Console.WriteLine($"搜尋失敗: {error}");
            }
            return "";
        }
        catch (Exception ex)
        {
            await channel.SendMessageAsync($"我從來不覺得寫程式開心過:GetYoutubeUrlByName {ex.Message}");
            return "";
        }
    }
    public async Task<string> SearchRelateVideoAsync(IMessageChannel channel, string name)
    {
        string url = "";
        try
        {
            var modifiedTitle = GetRandomizedTitle(name, channel);

            // 使用 yt-dlp 搜尋，取得 20 個結果
            var (exitCode, output, error) = await ExecuteYtDlpAsync($"--skip-download --get-id --flat-playlist --default-search ytsearch20: \"{modifiedTitle}\"");

            if (exitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var random = new Random();
                var shuffledLines = lines.OrderBy(x => random.Next()).ToList();

                foreach (var videoId in shuffledLines)
                {
                    var trimmedId = videoId.Trim();
                    if (string.IsNullOrEmpty(trimmedId)) continue;

                    // 檢查是否已播放過
                    if (!_SongBeenPlayedList.Contains(trimmedId))
                    {
                        // 檢查影片長度
                        var duration = await GetVideoDurationAsync(trimmedId);
                        if (duration < TimeSpan.FromMinutes(10))
                        {
                            url = $"https://www.youtube.com/watch?v={trimmedId}";
                            _SongBeenPlayedList.Add(trimmedId);
                            break;
                        }
                    }
                }
            }
            else if (!string.IsNullOrEmpty(error))
            {
                Console.WriteLine($"搜尋相關影片失敗: {error}");
            }

            return url;
        }
        catch (Exception ex)
        {
            await channel.SendMessageAsync($"我從來不覺得寫程式開心過:SearchRelateVideoAsync {ex.Message}");
            return "";
        }
    }

    // 輔助方法：取得影片 ID
    private async Task<string> GetYoutubeVideoIdAsync(string url)
    {
        try
        {
            var (meta, _) = await GetYtMetaAsync(url);
            return meta?.Id ?? "";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GetYoutubeVideoIdAsync] 發生異常: {ex.Message}");
            return "";
        }
    }

    // 輔助方法：取得影片長度（拿不到就回傳最大值）
    private async Task<TimeSpan> GetVideoDurationAsync(string videoId)
    {
        try
        {
            var (meta, _) = await GetYtMetaAsync($"https://www.youtube.com/watch?v={videoId}");
            return meta?.Duration is double sec ? TimeSpan.FromSeconds(sec) : TimeSpan.MaxValue;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GetVideoDurationAsync] 發生異常: {ex.Message}");
            return TimeSpan.MaxValue;
        }
    }
    #endregion

    #region
    public async Task<string> DownloadBilibiliAudioAsync(string url)
    {
        var tempDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "temp");
        Directory.CreateDirectory(tempDirectory);

        // 用 Guid 當做「檔名前綴」，但不指定副檔名
        var filePrefix = Guid.NewGuid().ToString();
        var outputTemplate = Path.Combine(tempDirectory, $"{filePrefix}.%(ext)s");

        // 使用 ExecuteYtDlpAsync 統一處理 cookie
        // 使用簡化的格式選擇器，避免格式不可用的錯誤
        var (exitCode, output, error) = await ExecuteYtDlpAsync($"-f bestaudio/best -x --audio-format mp3 -o \"{outputTemplate}\" {url}");

        if (exitCode == 0)
        {
            // 找出實際的 MP3 檔案
            var downloadedFile = Directory
                .EnumerateFiles(tempDirectory, $"{filePrefix}.*")
                .FirstOrDefault(f => Path.GetExtension(f).Equals(".mp3", StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrEmpty(downloadedFile))
                return downloadedFile;
        }

        Console.WriteLine($"Bilibili 下載失敗: {error}");
        throw new Exception($"Bilibili 下載失敗搂 OB一串字母女士非常不開心！Error: {error}");

    }

    public async Task<string> GetBilibiliTitleAsync(string url)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "yt-dlp",
            Arguments = $"--get-title {url}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(outputTask, errorTask);
        string output = outputTask.Result, error = errorTask.Result;
        await process.WaitForExitAsync();

        if (process.ExitCode == 0)
        {
            return output.Trim();
        }
        else
        {
            return "[取得 Bilibili 標題失敗]";
        }
    }



    #endregion
    #region 自訂func

    // YouTube Cookie 處理（從環境變數讀取）
    private string GetYtDlpCookieArgument()
    {
        try
        {
            Console.WriteLine($"[COOKIE DEBUG] 開始載入 cookie");
            var cookieContent = _cookie;

            if (string.IsNullOrEmpty(cookieContent))
            {
                Console.WriteLine("[COOKIE WARNING] 未設定 YT_DLP_COOKIES 環境變數或 _cookie 為空");
                return "";
            }

            Console.WriteLine($"[COOKIE DEBUG] Cookie 內容長度: {cookieContent.Length} 字元");
            Console.WriteLine($"[COOKIE DEBUG] Cookie 前 100 字元: {cookieContent.Substring(0, Math.Min(100, cookieContent.Length))}");

            // 建立 cookies 目錄
            var cookieDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cookies");
            Directory.CreateDirectory(cookieDir);
            Console.WriteLine($"[COOKIE DEBUG] Cookie 目錄: {cookieDir}");

            var cookieFile = Path.Combine(cookieDir, "youtube_cookies.txt");

            // 寫入 cookie 檔案（覆蓋舊的）
            File.WriteAllText(cookieFile, cookieContent);

            Console.WriteLine($"[COOKIE SUCCESS] 已載入 YouTube cookies: {cookieFile}");
            Console.WriteLine($"[COOKIE DEBUG] Cookie 檔案是否存在: {File.Exists(cookieFile)}");
            Console.WriteLine($"[COOKIE DEBUG] Cookie 檔案大小: {new FileInfo(cookieFile).Length} bytes");

            return $"--cookies \"{cookieFile}\"";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[COOKIE ERROR] 載入 YouTube cookies 失敗: {ex.Message}");
            Console.WriteLine($"[COOKIE ERROR] Stack Trace: {ex.StackTrace}");
            return "";
        }
    }

    // 統一的 yt-dlp 執行方法
    private async Task<(int exitCode, string output, string error)> ExecuteYtDlpAsync(string arguments)
    {
        var cookieArg = GetYtDlpCookieArgument();

        // 添加 YouTube 繞過參數
        // --extractor-args "youtube:player_client=android" 使用 Android 客戶端 API（較不易被封鎖）
        // --no-warnings 隱藏警告訊息
        // --no-playlist 不下載播放清單
        var bypassArgs = "--extractor-args \"youtube:player_client=android,web\"";

        // Cookie 參數需要放在前面，並添加額外參數來處理受限內容
        var fullArguments = string.IsNullOrEmpty(cookieArg)
            ? $"--no-warnings --no-playlist {bypassArgs} {arguments}"
            : $"{cookieArg} --no-warnings --no-playlist {bypassArgs} {arguments}";

        Console.WriteLine($"[yt-dlp DEBUG] 執行命令: yt-dlp {fullArguments}");
        Console.WriteLine($"[yt-dlp DEBUG] Cookie 參數: {(string.IsNullOrEmpty(cookieArg) ? "無" : cookieArg)}");

        var psi = new ProcessStartInfo
        {
            FileName = "yt-dlp",
            Arguments = fullArguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = Process.Start(psi);
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(outputTask, errorTask);
        string output = outputTask.Result, error = errorTask.Result;
        await process.WaitForExitAsync();

        Console.WriteLine($"[yt-dlp DEBUG] Exit Code: {process.ExitCode}");
        Console.WriteLine($"[yt-dlp DEBUG] Output 長度: {output?.Length ?? 0} 字元");
        Console.WriteLine($"[yt-dlp DEBUG] Output 內容: {(string.IsNullOrEmpty(output) ? "空" : output.Substring(0, Math.Min(200, output.Length)))}");
        Console.WriteLine($"[yt-dlp DEBUG] Error 長度: {error?.Length ?? 0} 字元");

        if (process.ExitCode != 0)
        {
            Console.WriteLine($"[yt-dlp ERROR] 完整錯誤輸出: {error}");
        }
        else
        {
            Console.WriteLine($"[yt-dlp SUCCESS] 執行成功");
        }

        return (process.ExitCode, output, error);
    }

    public Process CreatePcmStreamProcess(string path, bool isEarRape = false)
    {
        Console.WriteLine($"[FFmpeg DEBUG] 開始創建 PCM Stream Process");
        Console.WriteLine($"[FFmpeg DEBUG] 檔案路徑: {path}");
        Console.WriteLine($"[FFmpeg DEBUG] EarRape 模式: {isEarRape}");

        string ffmpegPath;

        // 檢測作業系統類型
        if (OperatingSystem.IsWindows())
        {
            // Windows 環境：嘗試使用專案內的 ffmpeg
            string projectRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
            string winFfmpeg = Path.Combine(projectRoot, "ffmpeg-master-latest-win64-gpl-shared", "bin", "ffmpeg.exe");
            ffmpegPath = File.Exists(winFfmpeg) ? winFfmpeg : "ffmpeg";
            Console.WriteLine($"[FFmpeg DEBUG] Windows 環境，FFmpeg 路徑: {ffmpegPath}");
        }
        else
        {
            // Linux/Docker 環境：使用系統安裝的 ffmpeg
            ffmpegPath = "ffmpeg";
            Console.WriteLine($"[FFmpeg DEBUG] Linux/Docker 環境，使用系統 FFmpeg");
        }

        var audioFilter = isEarRape
            ? "-af \"volume=10,asetrate=48000*0.1,aresample=48000\""
            : "";

        var arguments = $"-hide_banner -loglevel warning -i \"{path}\" {audioFilter} -ac 2 -f s16le -ar 48000 pipe:1";
        Console.WriteLine($"[FFmpeg DEBUG] FFmpeg 參數: {arguments}");

        try
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });

            Console.WriteLine($"[FFmpeg DEBUG] FFmpeg Process 啟動成功，PID: {process?.Id ?? -1}");
            return process;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FFmpeg ERROR] 啟動 FFmpeg 失敗: {ex.Message}");
            Console.WriteLine($"[FFmpeg ERROR] Stack Trace: {ex.StackTrace}");
            return null;
        }
    }

    public string GetRandomizedTitle(string title, IMessageChannel channel)
    {
        var _ignoreKeywords = new List<string>
    {
        "official", "video", "mv", "lyrics", "audio", "remastered", "hd", "live", "version", "ft.", "feat", "featuring","歌詞","拼音","ver" ,"music","movie","tv","高画質","amv","mad","1k","2k","3k","4k"
        ,"弾き語り","fps" ,"hdr" ,"ultra","實況","精華","アニメ","official youTube channel"
    };
        StringBuilder sb = new StringBuilder();
        string ai = "";
        string pattern = string.Join("|", _ignoreKeywords.Select(Regex.Escape));
        string cleanTitle = Regex.Replace(title.ToLower(), $@"({pattern})", ",", RegexOptions.IgnoreCase).Trim();
        sb.AppendLine($"移除贅字後的title：{cleanTitle}");
        sb.AppendLine("=========================");
        var parts = Regex.Split(cleanTitle, @"[-|/【】『』「」，:：《》〈〉＜＞<>‧．·，、。＊＆＃※§′‵〞〝”“’!！()（）｛｝｜  \-.,#〔＋〕@的 ‘'[\]]").Select(p => p.Trim()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        foreach (var p in parts)
        {
            if (p.StartsWith("ai"))
            {
                string s = RandomAI();
                ai = $"【Ai {s}唱】";
                channel.SendMessageAsync($"查詢條件:{ai}");
                return ai;
            }
            sb.Append($" {p}     ");
        }
        sb.Remove((sb.Length - 1), 1);
        sb.Append('\n');
        sb.AppendLine("=========================");
        if (parts.Count == 0)
        {
            return cleanTitle;
        }

        var random = new Random();
        int index = random.Next(parts.Count);
        sb.AppendLine($"最後選中的：{parts[index]}");
        channel.SendMessageAsync(sb.ToString());
        return (parts[index]);
    }
    public async Task<bool> CheckYoutubeUrlAliveAsync(string url, IMessageChannel channel)
    {
        Console.WriteLine($"[CHECK DEBUG] 開始檢查 URL: {url}");
        try
        {
            // 策略 1: 先不用 cookie 嘗試（避免地區衝突）
            Console.WriteLine($"[CHECK DEBUG] 策略 1: 不使用 cookie");
            var (meta1, error1) = await GetYtMetaAsync(url);
            if (meta1 != null && !string.IsNullOrEmpty(meta1.Title))
            {
                Console.WriteLine($"[CHECK SUCCESS] 不用 cookie 成功！標題: {meta1.Title}");
                _NowPlayingSongName = meta1.Title;
                return true;
            }

            // 檢查是否因為年齡限制或會員限定被擋
            bool needsAuth = error1.Contains("Sign in") ||
                            error1.Contains("age") ||
                            error1.Contains("members-only") ||
                            error1.Contains("private") ||
                            error1.Contains("unavailable");

            Console.WriteLine($"[CHECK DEBUG] 是否需要認證: {needsAuth}");

            if (!needsAuth)
            {
                Console.WriteLine($"[CHECK FAILED] 策略 1 失敗且不需認證，直接返回");
                return false;
            }

            // 策略 2: 需要認證時才使用 cookie
            Console.WriteLine($"[CHECK DEBUG] 策略 2: 使用 cookie（因為影片需要認證）");
            var (exitCode, output2, error2) = await ExecuteYtDlpAsync($"--skip-download --encoding utf-8 --no-check-certificate --print \"%(title)s\" {url}");

            Console.WriteLine($"[CHECK DEBUG] 策略 2 結果 - ExitCode: {exitCode}");

            if (exitCode == 0 && !string.IsNullOrWhiteSpace(output2))
            {
                try
                {
                    var title = output2.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);

                    if (!string.IsNullOrEmpty(title))
                    {
                        Console.WriteLine($"[CHECK SUCCESS] 用 cookie 成功！標題: {title}");
                        await channel.SendMessageAsync($"✅ 有取得標題 {title}（需要認證的影片）");
                        _NowPlayingSongName = title;
                        return true;
                    }
                }
                catch (Exception jsonEx)
                {
                    Console.WriteLine($"[CHECK ERROR] 解析 JSON 失敗: {jsonEx.Message}");
                }
            }

            Console.WriteLine($"[CHECK FAILED] 兩種策略都失敗");
            if (!string.IsNullOrEmpty(error2))
            {
                Console.WriteLine($"[CHECK ERROR] 最終錯誤: {error2.Substring(0, Math.Min(300, error2.Length))}");

                if (error2.Contains("not available") || error2.Contains("geo"))
                {
                    await channel.SendMessageAsync($"⚠️ 影片可能有地區限制，將嘗試下載");
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CHECK EXCEPTION] 異常: {ex.Message}");
            return false;
        }
    }
    public Color RandomColor()
    {
        var colors = new List<Color>
{
    Color.Blue,
    Color.Purple,
    Color.DarkBlue,
    Color.DarkerGrey,
    Color.DarkPurple,
    Color.DarkMagenta
};

        // 创建一个随机数生成器
        var random = new Random();

        // 随机选择一个颜色
        var randomColor = colors[random.Next(colors.Count)];
        return randomColor;
    }
    public string RandomAI()
    {
        var random = new Random();
        List<string> singer = new List<string>();
        singer.Add("NL");
        singer.Add("Roger");
        singer.Add("羅傑");
        singer.Add("統神");
        singer.Add("toyz");
        singer.Add("RB");

        string s = "";
        s = singer[random.Next(singer.Count)];

        return s;
    }

    #endregion

    #region 語音服務（TTS & STT）

    /// <summary>
    /// 開始監聽語音頻道（用戶在頻道時自動觸發）
    /// </summary>
    public async Task<bool> StartVoiceListeningAsync(SocketGuildUser user)
    {
        if (user?.VoiceChannel == null) return false;

        var audioClient = await _groqWhisperService.StartListeningAsync(
            user.VoiceChannel,
            async (text, speaker) =>
            {
                try
                {
                    // 避免回饋迴圈：bot 正在講話時忽略 STT
                    if (_fishAudioService.IsSpeaking)
                    {
                        Console.WriteLine($"[STT] 忽略（bot 正在說話）: {text}");
                        return;
                    }

                    Console.WriteLine($"[STT] {speaker.DisplayName}: {text}");

                    // 將語音轉換的文字當作訊息處理
                    var channelKey = $"{user.VoiceChannel.Guild.Id}";

                    // 調用 OpenRouter 生成回應（TTS 模式：回覆簡短＋帶情緒標籤）
                    var result = await _openRouterService.GenerateTextAsync(
                        text,
                        speaker,
                        true,
                        channelKey,
                        null,
                        null,
                        isTtsMode: true
                    );

                    // 在文字頻道顯示對話（移除情緒標籤和啟動標籤）
                    IMessageChannel textChannel = user.Guild.TextChannels.FirstOrDefault(c => c.Name.Contains("一般") || c.Name.Contains("general"));
                    if (textChannel == null)
                    {
                        textChannel = user.Guild.DefaultChannel;
                    }

                    var ttsResponse = _launchTagRegex.Replace(result, "").Trim();
                    var displayResponse = System.Text.RegularExpressions.Regex.Replace(ttsResponse, @"\[(excited|laughing|sad|whisper|angry|nervous|surprised)\]", "").Trim();

                    if (textChannel != null)
                    {
                        await textChannel.SendMessageAsync($"🎤 **{speaker.DisplayName}**: {text}");

                        if (!string.IsNullOrWhiteSpace(displayResponse))
                        {
                            await textChannel.SendMessageAsync($"💬 **Soyo**: {displayResponse}");
                        }
                    }

                    // 播放 TTS 回應（保留情緒標籤給 Fish Audio）
                    if (_audioClient != null && !string.IsNullOrWhiteSpace(ttsResponse))
                    {
                        await _fishAudioService.SpeakInVoiceChannelAsync(ttsResponse, speaker, _audioClient, textChannel);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Voice Response Error] {ex.Message}");
                }
            }
        );

        if (audioClient == null) return false;

        // 讓 TTS 共用同一條語音連線，避免之後再 ConnectAsync 把監聽踢掉
        _audioClient = audioClient;
        return true;
    }

    #endregion
}
