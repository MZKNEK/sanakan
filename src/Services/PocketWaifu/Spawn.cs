#pragma warning disable 1591

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Sanakan.Config;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Executor;
using Sanakan.Services.Time;
using Sanakan.ShindenCompat.Models;

namespace Sanakan.Services.PocketWaifu
{
    public class Spawn
    {
        private DiscordSocketClient _client;
        private IExecutor _executor;
        private ISystemTime _time;
        private ILogger _logger;
        private IConfig _config;
        private Waifu _waifu;

        private ConcurrentDictionary<ulong, long> ServerCounter;
        private ConcurrentDictionary<ulong, long> UserCounter;
        private readonly ConcurrentDictionary<ulong, DateTime> _serverReset = new ConcurrentDictionary<ulong, DateTime>();

        private Emoji ClaimEmote = new Emoji("🖐");

        public Spawn(DiscordSocketClient client, IExecutor executor, Waifu waifu, IConfig config,
            ILogger logger, ISystemTime time)
        {
            _executor = executor;
            _client = client;
            _logger = logger;
            _config = config;
            _waifu = waifu;
            _time = time;

            ServerCounter = new ConcurrentDictionary<ulong, long>();
            UserCounter = new ConcurrentDictionary<ulong, long>();
            if (BuildInfo.IsDebug)
                return;

            _client.MessageReceived += HandleMessageAsync;
            LoadDumpedData();
        }

        public void DumpData()
        {
            try
            {
                var file = GetReader();
                file.Save(UserCounter);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Spawn: saving dump.json: {ex.Message}");
            }
        }

        public long HowMuchToPacket(ulong userId)
        {
            long count = 0;
            if (UserCounter.ContainsKey(userId))
                count = UserCounter[userId];

            return _config.Get().CharPerPacket - count;
        }

        public void ForceSpawnCard(ITextChannel spawnChannel, ITextChannel trashChannel, string mention)
        {
            FireAndForget("Spawn: force", () => SpawnCardAsync(spawnChannel, trashChannel, mention));
        }

        private void FireAndForget(string what, Func<Task> action)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await action();
                }
                catch (Exception ex)
                {
                    _logger.LogError($"{what}: {ex}");
                }
            });
        }

        // Dzienny reset licznika spawnu liczony z czasu, bez tworzenia zadania na kazda wiadomosc
        public static bool ShouldResetServerCounter(DateTime? nextReset, DateTime now)
            => nextReset == null || now >= nextReset;

        private void LoadDumpedData()
        {
            try
            {
                var file = GetReader();
                if (file.Exist())
                {
                    var oldData = file.Load<Dictionary<ulong, long>>();
                    if (oldData != null && oldData?.Count > 0)
                    {
                        UserCounter = new ConcurrentDictionary<ulong, long>(oldData);
                    }
                    file.Delete();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Spawn: loading dump.json: {ex.Message}");
            }
        }

        private JsonFileReader GetReader() => new Config.JsonFileReader("./dump.json");

        private void HandleGuildAsync(ITextChannel spawnChannel, ITextChannel trashChannel, long daily, string mention, bool noExp)
        {
            var now = _time.Now();

            if (!ServerCounter.ContainsKey(spawnChannel.GuildId))
                ServerCounter.TryAdd(spawnChannel.GuildId, 0);

            if (ShouldResetServerCounter(_serverReset.TryGetValue(spawnChannel.GuildId, out var next) ? next : (DateTime?)null, now))
            {
                _serverReset[spawnChannel.GuildId] = now.AddDays(1);
                ServerCounter[spawnChannel.GuildId] = 0;
            }

            var chance = noExp ? 0.3d : 1.5d;
            if (daily > 0 && ServerCounter[spawnChannel.GuildId] >= daily) return;
            if (!_config.Get().SafariEnabled) return;
            if (!Fun.TakeATry(chance)) return;

            ServerCounter.AddOrUpdate(spawnChannel.GuildId, 1, (_, v) => v + 1);
            FireAndForget("Spawn: karta", () => SpawnCardAsync(spawnChannel, trashChannel, mention));
        }

        private void RunSafari(EmbedBuilder embed, IUserMessage msg, Card newCard,
            SafariImage pokeImage, ICharacterInfoTitle character, ITextChannel trashChannel)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    // the card is not granted yet, so a bot stopping now just lets it go
                    using (ShutdownCleanup.DeleteOnShutdown(msg))
                        await Task.Delay(TimeSpan.FromMinutes(5));

                    var usersReacted = await msg.GetReactionUsersAsync(ClaimEmote, 300).FlattenAsync();
                    var users = usersReacted.Where(u => !u.IsBot && u.Id != _client.CurrentUser.Id).ToList();

                    IUser winner = null;
                    using (var db = new Database.DatabaseContext(_config))
                    {
                        var watch = Stopwatch.StartNew();
                        while (winner == null)
                        {
                            if (watch.ElapsedMilliseconds > 60000)
                            {
                                await msg.ModifyAsync(x => x.Embed = SafariFailed(embed, "Nie udało się wylosować zwycięzcy, karta uciekła."));
                                return;
                            }

                            if (users.Count < 1)
                            {
                                await msg.ModifyAsync(x => x.Embed = SafariFailed(embed, "Na polowanie nie stawił się żaden łowca, karta uciekła."));
                                return;
                            }

                            var selected = Fun.GetOneRandomFrom(users);
                            if (!await db.IsUserMutedOnGuildAsync(selected.Id, trashChannel.GuildId))
                            {
                                if (await CanWinSafariAsync(db, selected.Id))
                                    winner = selected;
                            }
                            users.Remove(selected);
                        }
                    }

                    var exe = GetSafariExe(embed, msg, newCard, pokeImage, trashChannel, winner);

                    // once queued the card is granted, so a failure here must not reach the "escaped" handler
                    try
                    {
                        await msg.RemoveAllReactionsAsync();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError($"Spawn: safari reactions {msg.Id}: {ex.Message}");
                    }

                    await _executor.TryAdd(exe, TimeSpan.FromSeconds(1));
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Spawn: safari: {ex}");
                    await msg.ModifyAsync(x => x.Embed = "Karta uciekła!".ToEmbedMessage(EMType.Error).Build());
                    await msg.RemoveAllReactionsAsync();
                }
            });
        }

        public static async Task<bool> CanWinSafariAsync(Database.DatabaseContext db, ulong userId)
        {
            var user = await db.GetUserWithDeckAsync(userId);
            return user?.GameDeck != null && !user.IsBlacklisted && user.GameDeck.MaxNumberOfCards > await db.CountCardsAsync(userId);
        }

        private const string SafariFinishedTitle = "🎯 Polowanie zakończone";

        public static Embed SafariFailed(EmbedBuilder embed, string reason)
        {
            embed.Title = SafariFinishedTitle;
            embed.Description = reason;
            embed.Color = new Color(128, 132, 142);
            return embed.Build();
        }

        private Executable GetSafariExe(EmbedBuilder embed, IUserMessage msg, Card newCard,
            SafariImage pokeImage, ITextChannel trashChannel, IUser winner)
        {
            return new Executable("safari", new Func<Task>(async () =>
            {
                bool isOnUserWishlist = false;

                using (var db = new Database.DatabaseContext(_config))
                {
                    var botUser = await db.GetUserOrCreateWithCardsAsync(winner.Id, _time);
                    await db.LoadCharacterWishAsync(botUser.GameDeck, newCard.Character);

                    newCard.FirstIdOwner = winner.Id;
                    newCard.Affection += botUser.GameDeck.AffectionFromKarma();

                    var wwc = await db.WishlistCountData.AsQueryable().FirstOrDefaultAsync(x => x.Id == newCard.Character);
                    newCard.AWhoWantsCount = wwc?.ACount ?? 0;
                    newCard.WhoWantsCount = wwc?.Count ?? 0;

                    isOnUserWishlist = botUser.GameDeck.RemoveCharacterFromWishList(newCard.Character, db);
                    botUser.GameDeck.Cards.Add(newCard);

                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.User(botUser.Id) });

                    if (db.AddActivityFromNewCard(newCard, isOnUserWishlist, _time, botUser, winner.GetUserNickInGuild()))
                    {
                        await db.SaveChangesAsync();
                    }
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        embed.ImageUrl = await _waifu.GetSafariViewAsync(pokeImage, newCard, trashChannel);
                        embed.Title = SafariFinishedTitle;
                        embed.Description = $"{winner.Mention} zdobył na polowaniu i wsadził do klatki:\n"
                                        + $"{newCard.ToHeartWishlist(isOnUserWishlist)}{newCard.GetString(false, false, true)}\n({newCard.Title})";
                        await msg.ModifyAsync(x => x.Embed = embed.Build());

                        var privEmb = new EmbedBuilder()
                        {
                            Color = EMType.Info.Color(),
                            Description = $"Na [polowaniu]({msg.GetJumpUrl()}) zdobyłeś: {newCard.ToHeartWishlist(isOnUserWishlist)}{newCard.GetString(false, false, true)}"
                        };

                        var priv = await winner.CreateDMChannelWithRetryAsync();
                        if (priv != null) await priv.SendMessageWithRetryAsync("", false, privEmb.Build());
                    }
                    catch (Exception ex) when (global::Sanakan.Services.Helper.IsDmClosed(ex))
                    {
                        // the card is already given, the DM only repeats what the channel shows
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError($"Spawn: safari: {ex}");
                    }
                });
            }), winner.Id, reason: "auto:safari");
        }

        private async Task SpawnCardAsync(ITextChannel spawnChannel, ITextChannel trashChannel, string mention)
        {
            var character = await _waifu.GetRandomCharacterAsync(CharacterPoolType.Anime);
            if (character.CharInfo == null)
            {
                _logger.LogError("Spawn: safari: bad shinden connection");
                return;
            }

            var newCard = _waifu.GenerateNewCard(null, character.CharInfo);
            newCard.Source = CardSource.Safari;
            newCard.Affection -= 1.8;
            newCard.InCage = true;

            var pokeImage = _waifu.GetRandomSarafiImage();
            var time = _time.Now().AddMinutes(5);
            var embed = new EmbedBuilder
            {
                Title = "🎯 Polowanie",
                Color = EMType.Bot.Color(),
                Description = $"Kliknij reakcję, żeby wziąć udział. Koniec {time.ToRemTime()}.",
                ImageUrl = await _waifu.GetSafariViewAsync(pokeImage, trashChannel)
            };

            var msg = await spawnChannel.SendMessageWithRetryAsync(mention, embed: embed.Build());
            RunSafari(embed, msg, newCard, pokeImage, character.CharInfo, trashChannel);
            await msg.AddReactionWithRetryAsync(ClaimEmote);
        }

        // Atomowo dolicza długość wiadomości i sprawdza próg pakietu. Przy przekroczeniu
        // odejmuje tylko charNeeded (nadmiar zostaje na kolejny pakiet), a TryUpdate
        // gwarantuje, że spawn wywoła tylko jeden wątek.
        public static bool ShouldSpawnUserPacket(ConcurrentDictionary<ulong, long> counter, ulong userId, long added, long charNeeded)
        {
            var total = counter.AddOrUpdate(userId, added, (_, v) => v + added);
            return total > charNeeded && counter.TryUpdate(userId, total - charNeeded, total);
        }

        private void HandleUser(SocketUserMessage message)
        {
            var author = message.Author;
            var added = GetMessageRealLenght(message);

            var charNeeded = _config.Get().CharPerPacket;
            if (charNeeded <= 0) charNeeded = 3250;

            if (ShouldSpawnUserPacket(UserCounter, author.Id, added, charNeeded))
                SpawnUserPacket(author, message.Channel);
        }

        private void SpawnUserPacket(SocketUser user, ISocketMessageChannel channel)
        {
            var exe = new Executable($"packet u{user.Id}", new Func<Task>(async () =>
            {
                using (var db = new Database.DatabaseContext(_config))
                {
                    var pLimit = _config.Get().PacksPerDay;
                    if (pLimit < 1) pLimit = 3;

                    if (!await TryGrantActivityPacketAsync(db, user.Id, _time, pLimit)) return;

                    FireAndForget("Spawn: pakiet", () => channel.SendMessageWithRetryAsync("", embed: $"{user.Mention} otrzymał pakiet losowych kart.".ToEmbedMessage(EMType.Bot).Build()));
                }
            }), user.Id, reason: "auto:pakiet za aktywność");

            _executor.TryAdd(exe, TimeSpan.FromSeconds(1));
        }

        internal static async Task<bool> TryGrantActivityPacketAsync(Database.DatabaseContext db, ulong userId, ISystemTime time, long packsPerDay)
        {
            var now = time.Now();
            // only time statuses are needed, the full load would read every card of the player
            var botUser = await db.GetUserOrCreateSimpleAsync(userId, time);
            if (botUser.IsBlacklisted) return false;

            var pCnt = botUser.TimeStatuses.FirstOrDefault(x => x.Type == Database.Models.StatusType.Packet);
            if (pCnt == null)
            {
                pCnt = Database.Models.StatusType.Packet.NewTimeStatus();
                botUser.TimeStatuses.Add(pCnt);
            }

            if (!pCnt.IsActive(now))
            {
                pCnt.EndsAt = now.Date.AddDays(1);
                pCnt.IValue = 0;
            }

            if (++pCnt.IValue > packsPerDay) return false;

            // the simple load leaves GameDeck.BoosterPacks null, so the pack is added through the context
            db.BoosterPacks.Add(new BoosterPack
            {
                CardCnt = 2,
                MinRarity = Rarity.E,
                IsCardFromPackTradable = true,
                Name = "Pakiet kart za aktywność",
                CardSourceFromPack = CardSource.Activity,
                GameDeck = botUser.GameDeck,
            });
            await db.SaveChangesAsync();
            return true;
        }

        private long GetMessageRealLenght(SocketUserMessage message)
        {
            if (string.IsNullOrEmpty(message.Content))
                return 1;

            int emoteChars = message.Tags.CountEmotesTextLenght();
            int linkChars = message.Content.CountLinkTextLength();
            int nonWhiteSpaceChars = message.Content.Count(c => c != ' ');
            int quotedChars = message.Content.CountQuotedTextLength();
            long charsThatMatters = nonWhiteSpaceChars - linkChars - emoteChars - quotedChars;
            return charsThatMatters < 1 ? 1 : charsThatMatters;
        }

        private async Task HandleMessageAsync(SocketMessage message)
        {
            var msg = message as SocketUserMessage;
            if (msg == null) return;

            if (msg.Author.IsBot || msg.Author.IsWebhook) return;

            var user = msg.Author as SocketGuildUser;
            if (user == null) return;

            if (_config.Get().BlacklistedGuilds.Any(x => x == user.Guild.Id))
                return;

            var noExp = true;
            ulong parentId = 0;
            switch (message.Channel.GetChannelType())
            {
                case ChannelType.Text:
                case ChannelType.PrivateThread:
                case ChannelType.PublicThread:
                    noExp = false;
                    if (message.Channel is SocketThreadChannel stc)
                        parentId = stc.CategoryId ?? 0;
                    break;

                default:
                    break;
            }

            using (var db = new Database.DatabaseContext(_config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(user.Guild.Id);
                if (config == null) return;

                if (!noExp)
                {
                    noExp = config.ChannelsWithoutExp.Any(x => x.Channel == msg.Channel.Id || x.Channel == parentId);
                    if (!noExp && user.Roles.Any(x => x.Id == config.UserRole)) HandleUser(msg);
                }

                var sch = user.Guild.GetTextChannel(config.WaifuConfig.SpawnChannel);
                var tch = user.Guild.GetTextChannel(config.WaifuConfig.TrashSpawnChannel);
                if (sch != null && tch != null)
                {
                    string mention = "";
                    var wRole = user.Guild.GetRole(config.WaifuRole);
                    if (wRole != null) mention = wRole.Mention;

                    HandleGuildAsync(sch, tch, config.SafariLimit, mention, noExp);
                }
            }
        }
    }
}