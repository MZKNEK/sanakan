#pragma warning disable 1591

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Commands;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Sanakan.Config;
using Sanakan.Config.Model;
using Sanakan.Database.Models;
using Sanakan.Database.Models.Analytics;
using Sanakan.Extensions;
using Sanakan.Preconditions;
using Sanakan.Services;
using Sanakan.Services.Commands;
using Sanakan.Services.Executor;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Time;
using Sanakan.ShindenCompat;

namespace Sanakan.Modules
{
    [Name("Debug"), Group("dev"), DontAutoLoad]
    public class Debug : SanakanModuleBase<SocketCommandContext>
    {
        private static ConcurrentDictionary<string, CancellationTokenSource>  _lotteries = new ConcurrentDictionary<string, CancellationTokenSource>();

        private Waifu _waifu;
        private Spawn _spawn;
        private IConfig _config;
        private ISystemTime _time;
        private IExecutor _executor;
        private EmoteCounter _eCounter;
        private Services.Helper _helper;
        private ShindenClient _shClient;
        private Services.ImageProcessing _img;
        private Services.Heartbeat _heartbeat;
        private Services.Shinden _shinden;
        private Services.DiscordIngest _ingest;
        private Services.ScamImages.ScamImageScanner _scamImages;
        private Api.ITokenAttemptGuard _apiGuard;

        public Debug(Waifu waifu, ShindenClient shClient, Services.Helper helper, Services.ImageProcessing img,
            IConfig config, IExecutor executor, Spawn spawn, ISystemTime time, EmoteCounter counter, Services.Heartbeat heartbeat,
            Services.ScamImages.ScamImageScanner scamImages, Services.DiscordIngest ingest, Services.Shinden shinden,
            Api.ITokenAttemptGuard apiGuard)
        {
            _apiGuard = apiGuard;
            _shinden = shinden;
            _scamImages = scamImages;
            _heartbeat = heartbeat;
            _ingest = ingest;
            _shClient = shClient;
            _executor = executor;
            _eCounter = counter;
            _helper = helper;
            _config = config;
            _waifu = waifu;
            _spawn = spawn;
            _time = time;
            _img = img;
        }

        [Command("estats", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wyświetla staty emotek")]
        [Remarks("10")]
        public async Task GetEmotesStats([Summary("ile")]int count = 10, [Summary("najgorsze?")]bool worst = false)
        {
            if (count < 1)
                count = 1;

            var stats = _eCounter.GetEmotesStats();
            var toShow = worst ? stats.Counter.OrderBy(x => x.Value).Take(count) : stats.Counter.OrderByDescending(x => x.Value).Take(count);

            await SafeReplyAsync("", embed: $"Od: {stats.Start.ToShortDateTime()}\n\n {string.Join("\n", toShow.Select(x => $"{x.Key}: {x.Value}"))}".TrimToLength().ToEmbedMessage(EMType.Bot).Build());
        }

        [Summary("generuje obrazek safari")]
        [Remarks("1")]
        [Command("poke", RunMode = RunMode.Async), RequireDevOrTester]
        public async Task GeneratePokeImageAsync([Summary("nr grafiki")]int index)
        {
            try
            {
                var reader = new JsonFileReader(Services.Dir.GetResource("Poke/List.json"));
                var images = reader.Load<List<SafariImage>>();

                var character = (await _shClient.GetCharacterInfoAsync(2)).Body;
                var channel = Context.Channel as ITextChannel;

                _ = await _waifu.GetSafariViewAsync(images[index], _waifu.GenerateNewCard(null, character), channel);
            }
            catch (Exception ex)
            {
                await SafeReplyAsync("", embed: $"Coś poszło nie tak: {ex.Message}".ToEmbedMessage(EMType.Error).Build());
            }
        }

        [Command("echances", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wypisuje szanse na itemy z danej wyprawy")]
        [Remarks("h")]
        public async Task ShowItemChancesFromExpeditionAsync([Summary("typ wyprawy")]CardExpedition e)
        {
            var msg = new EmbedBuilder
            {
                Color = EMType.Bot.Color(),
                Title = $"Szanse z {e.GetName("ej")} wyprawy",
                Description = string.Join("\n", _waifu.GetItemChancesFromExpedition(e))
            };

            await SafeReplyAsync("", embed: msg.Build());
        }

        [Command("eechances", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wypisuje szanse na wydarzenia")]
        [Remarks("h")]
        public async Task ShowEventChancesFromExpeditionAsync([Summary("typ wyprawy")]CardExpedition e)
        {
            var msg = new EmbedBuilder
            {
                Color = EMType.Bot.Color(),
                Title = $"Szanse z {e.GetName("ej")} wyprawy",
                Description = _waifu.GetEventChancesFromExpedition(e)
            };

            await SafeReplyAsync("", embed: msg.Build());
        }

        [Command("lchances", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wypisuje szanse z loterii")]
        [Remarks("scalpel")]
        public async Task ShowItemChancesFromExpeditionAsync([Summary("kategoria nagród")]LotteryReward r = LotteryReward.None)
        {
            IEnumerable<(string, float)> chances = null;
            switch (r)
            {
                case LotteryReward.Quality:
                {
                    chances = Lottery.GetPartQualityChances().Select(x => (x.Item1.ToName(), x.Item2)).OrderByDescending(x => x.Item2);
                }
                break;

                case LotteryReward.FigurePart:
                {
                    chances = Lottery.GetPartChances().Select(x => (x.Item1.Name(), x.Item2)).OrderByDescending(x => x.Item2);
                }
                break;

                case LotteryReward.FigurePartNS:
                {
                    chances = Lottery.GetPartNSChances().Select(x => (x.Item1.Name(), x.Item2)).OrderByDescending(x => x.Item2);
                }
                break;

                case LotteryReward.WaifuFood:
                {
                    chances = Lottery.GetFoodChances().Select(x => (x.Item1.Name(), x.Item2)).OrderByDescending(x => x.Item2);
                }
                break;

                case LotteryReward.RandomPill:
                {
                    chances = Lottery.GetPillsChances().Select(x => (x.Item1.Name(), x.Item2)).OrderByDescending(x => x.Item2);
                }
                break;

                case LotteryReward.TC:
                {
                    chances = Lottery.GetTcRewardChances().Select(x => (x.Item1.ToString(), x.Item2)).OrderByDescending(x => x.Item2);
                }
                break;

                case LotteryReward.CT:
                {
                    chances = Lottery.GetMoneyRewardChances().Select(x => (x.Item1.ToString(), x.Item2)).OrderByDescending(x => x.Item2);
                }
                break;

                default:
                {
                    chances = Lottery.GetRewardChances().Select(x => (x.Item1.ToString(), x.Item2)).OrderByDescending(x => x.Item2);
                }
                break;
            }

            var msg = new EmbedBuilder
            {
                Color = EMType.Bot.Color(),
                Title = $"Szanse z {r}",
            };

            foreach (var item in chances)
                msg.Description += $"**{item.Item2:F}%** - {item.Item1}\n";

            await SafeReplyAsync("", embed: msg.Build());
        }

        [Command("reckc"), RequireDev]
        [Summary("przelicza kc dla każdej postaci z wishlisty")]
        [Remarks("")]
        public async Task RecalculateKCAsync()
        {
            try
            {
                using (var db = new Database.DatabaseContext(Config))
                {
                    await SafeReplyAsync("", embed: $"Przeliczanie KC...".ToEmbedMessage(EMType.Bot).Build());
                    var updated = await db.RecalculateWishlistCountsAsync(_time.Now());
                    await SafeReplyAsync("", embed: $"Gotowe, przeliczono KC dla {updated} postaci.".ToEmbedMessage(EMType.Success).Build());
                }
            }
            catch (Exception ex)
            {
                Logger?.LogError($"Debug: reckc: {ex}");
                await SafeReplyAsync("", embed: $"Laud lama: {ex.Message}".ToEmbedMessage(EMType.Error).Build());
            }
        }

        [Command("recpower", RunMode = RunMode.Async), RequireDev]
        [Summary("przelicza zapisaną moc wszystkich kart i talii, np. po zmianie wzoru")]
        [Remarks("")]
        public async Task RecalculatePowerAsync()
        {
            try
            {
                var msg = await SafeReplyAsync("", embed: "Przeliczanie mocy kart i talii...".ToEmbedMessage(EMType.Bot).Build());
                var watch = Stopwatch.StartNew();
                var shownAt = TimeSpan.Zero;
                Task lastEdit = Task.CompletedTask;
                // the edits run beside the recalculation and at most this often, so they never slow it down
                var res = await PowerRecalculation.RecalculateAllAsync(() => new Database.DatabaseContext(Config), progress: p =>
                {
                    if (msg == null || !lastEdit.IsCompleted || watch.Elapsed - shownAt < RecalculationProgressInterval)
                        return;

                    shownAt = watch.Elapsed;
                    lastEdit = EditEmbedAsync(msg, PowerRecalculation.ProgressText(p, watch.Elapsed), EMType.Bot);
                });

                await lastEdit;
                var summary = $"Gotowe w {watch.Elapsed.TotalSeconds:0} s.\n"
                    + $"Karty: {res.Cards}, zmieniona moc: {res.ChangedCards}.\n"
                    + $"Talie: {res.Decks}, zmieniona moc: {res.ChangedDecks}.";
                if (msg == null || !await EditEmbedAsync(msg, summary, EMType.Success))
                    await SafeReplyAsync("", embed: summary.ToEmbedMessage(EMType.Success).Build());
            }
            catch (Exception ex)
            {
                Logger?.LogError($"Debug: recpower: {ex}");
                await SafeReplyAsync("", embed: $"Przeliczanie przerwane: {ex.Message}".ToEmbedMessage(EMType.Error).Build());
            }
        }

        private static readonly TimeSpan RecalculationProgressInterval = TimeSpan.FromSeconds(20);

        private async Task<bool> EditEmbedAsync(IUserMessage msg, string text, EMType type)
        {
            try
            {
                await msg.ModifyAsync(x => x.Embed = text.ToEmbedMessage(type).Build());
                return true;
            }
            catch (Exception ex)
            {
                Logger?.LogError($"Debug: editing a message: {ex.Message}");
                return false;
            }
        }

        // with partial member lists almost everyone would need a check through the Discord API
        private bool MemberListsReady() => Context.Client.ConnectionState == ConnectionState.Connected
            && Context.Client.Guilds.Count > 0 && Context.Client.Guilds.All(x => x.HasAllMembers);

        private async Task<List<ulong>> FindAbsentUsersAsync()
        {
            var onGuilds = Context.Client.Guilds.SelectMany(x => x.Users).Select(x => x.Id).ToHashSet();
            List<ulong> candidates;
            using (var db = new Database.DatabaseContext(Config))
            {
                candidates = await db.GetUsersWithoutLeaveDateAsync();
            }

            var absent = new List<ulong>();
            foreach (var id in candidates.Where(x => !onGuilds.Contains(x)))
            {
                if (!await Services.Greeting.IsOnAnyGuildAsync(Context.Client, Logger, id))
                    absent.Add(id);
            }
            return absent;
        }

        private const string MemberListsNotReady = "Bot nie ma jeszcze pełnych list członków serwerów, spróbuj za chwilę.";

        [Command("nieobecni", RunMode = RunMode.Async), RequireDev]
        [Summary("wypisuje użytkowników z bazy, których nie ma na żadnym serwerze i nie mają daty wyjścia, więc codzienne czyszczenie ich pomija")]
        [Remarks("")]
        public async Task ShowAbsentUsersAsync()
        {
            if (!MemberListsReady())
            {
                await SafeReplyAsync("", embed: MemberListsNotReady.ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var absent = await FindAbsentUsersAsync();
            if (absent.Count == 0)
            {
                await SafeReplyAsync("", embed: "Nie ma takich użytkowników.".ToEmbedMessage(EMType.Success).Build());
                return;
            }

            var summary = $"Użytkownicy bez daty wyjścia, których nie ma na żadnym serwerze: **{absent.Count}**.\nUsuniesz ich poleceniem `dev nieobecni usuń`.";
            if (absent.Count <= 40)
            {
                await SafeReplyAsync("", embed: $"{summary}\n\n{string.Join("\n", absent)}".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", absent)));
            await Context.Channel.SendFileWithRetryAsync(stream, "nieobecni.txt", embed: summary.ToEmbedMessage(EMType.Info).Build());
        }

        [Command("nieobecni usuń", RunMode = RunMode.Async), RequireDev]
        [Alias("nieobecni usun")]
        [Summary("usuwa z bazy użytkowników, których nie ma na żadnym serwerze i nie mają daty wyjścia; każdy jest sprawdzany jeszcze raz tuż przed usunięciem")]
        [Remarks("")]
        public async Task RemoveAbsentUsersAsync()
        {
            if (!MemberListsReady())
            {
                await SafeReplyAsync("", embed: MemberListsNotReady.ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var absent = await FindAbsentUsersAsync();
            int queued = 0, notQueued = 0;
            foreach (var userId in absent)
            {
                var job = new Executable("delete absent user", async () =>
                {
                    try
                    {
                        if (await Services.Greeting.IsOnAnyGuildAsync(Context.Client, Logger, userId))
                            return;

                        using var db = new Database.DatabaseContext(Config);
                        await db.RemoveUserWithoutLeaveDateAsync(userId, _time);
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogError($"Debug: absent user removal u{userId}: {ex}");
                    }
                }, userId, Priority.Low);

                if (await _executor.TryAdd(job, TimeSpan.FromSeconds(1))) ++queued;
                else ++notQueued;
            }

            var text = $"Zlecono usunięcie **{queued}** użytkowników. Każdy jest jeszcze raz sprawdzany tuż przed usunięciem, błędy trafią do logów.";
            if (notQueued > 0)
                text += $"\nNie udało się zlecić {notQueued}, kolejka była pełna. Uruchom polecenie ponownie, gdy te się wykonają.";

            await SafeReplyAsync("", embed: text.ToEmbedMessage(absent.Count == 0 ? EMType.Success : EMType.Info).Build());
        }

        [Command("missingu", RunMode = RunMode.Async), RequireDev]
        [Summary("generuje listę id użytkowników, których nie widzi bot na serwerach")]
        [Remarks("")]
        public async Task GenerateMissingUsersListAsync()
        {
            var allUserIds = Context.Client.Guilds.SelectMany(x => x.Users).Select(x => x.Id).Distinct().ToList();
            using (var db = new Database.DatabaseContext(Config))
            {
                var nonExistingIds = db.Users.AsQueryable().AsSplitQuery().Where(x => !allUserIds.Contains(x.Id)).Select(x => x.Id).ToList();
                await SafeReplyAsync("", embed: string.Join("\n", nonExistingIds).ToEmbedMessage(EMType.Bot).Build());
            }
        }

        [Command("show blacklist", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wypisuje listę użytkowników na czarnej liście")]
        [Remarks("")]
        public async Task ShowBlacklistedUsersAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUsers = await db.Users.AsQueryable().Where(x => x.IsBlacklisted).AsNoTracking().ToListAsync();
                var lines = new List<string>();
                foreach (var bUser in bUsers)
                {
                    var discordUser = await Context.Client.GetUserAsync(bUser.Id);
                    lines.Add((discordUser?.Username ?? "????") + $" {bUser.Id}");
                }
                await SafeReplyAsync("", embed: $"**Czarna lista:**\n\n{string.Join("\n", lines)}".ToEmbedMessage(EMType.Info).Build());
            }
        }

        [Command("blacklist"), RequireDev]
        [Summary("dodaje/usuwa użytkownika do/z czarnej listy")]
        [Remarks("Karna")]
        public async Task BlacklistUserAsync([Summary("nazwa użytkownika")]SocketGuildUser user)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var targetUser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);

                targetUser.IsBlacklisted = !targetUser.IsBlacklisted;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(user.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} - blacklist: {targetUser.IsBlacklisted}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("pool"), RequireDev]
        [Summary("zmienia użytkownikowi źródło postaci")]
        [Remarks("Karna 1")]
        public async Task SetUserPoolAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("żródło")]CharacterPoolType poolType)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var targetUser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);

                targetUser.PoolType = poolType;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(user.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention}: {targetUser.PoolType}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("rmsg", RunMode = RunMode.Async), RequireDev]
        [Summary("wysyła wiadomość na kanał na danym serwerze jako odpowiedź do podanej innej wiadomości")]
        [Remarks("15188451644 101155483 1231231 Nie masz racji!")]
        public async Task SendResponseMsgToChannelInGuildAsync([Summary("id serwera")]ulong gId, [Summary("id kanału")]ulong chId, [Summary("id wiadomości")]ulong msgId, [Summary("treść wiadomości")][Remainder]string msg)
        {
            try
            {
                var msg2r = await Context.Client.GetGuild(gId).GetTextChannel(chId).GetMessageAsync(msgId);
                if (msg2r is IUserMessage umsg) await DiscordRetry.RunAsync(() => umsg.ReplyAsync(msg));
            }
            catch (Exception ex)
            {
                await SafeReplyAsync(ex.Message);
            }
        }

        [Command("smsg", RunMode = RunMode.Async), RequireDev]
        [Summary("wysyła wiadomość na kanał na danym serwerze")]
        [Remarks("15188451644 101155483 elo ziomki")]
        public async Task SendMsgToChannelInGuildAsync([Summary("id serwera")]ulong gId, [Summary("id kanału")]ulong chId, [Summary("treść wiadomości")][Remainder]string msg)
        {
            try
            {
                await Context.Client.GetGuild(gId).GetTextChannel(chId).SendMessageWithRetryAsync(msg);
            }
            catch (Exception ex)
            {
                await SafeReplyAsync(ex.Message);
            }
        }

        [Command("semsg", RunMode = RunMode.Async), RequireDev]
        [Summary("wysyła wiadomość w formie embed na kanał na danym serwerze")]
        [Remarks("15188451644 101155483 bot elo ziomki")]
        public async Task SendEmbedMsgToChannelInGuildAsync([Summary("id serwera")]ulong gId, [Summary("id kanału")]ulong chId, [Summary("typ wiadomości (Neutral/Warning/Success/Error/Info/Bot)")]EMType type, [Summary("treść wiadomości")][Remainder]string msg)
        {
            try
            {
                await Context.Client.GetGuild(gId).GetTextChannel(chId).SendMessageWithRetryAsync("", embed: msg.ToEmbedMessage(type).Build());
            }
            catch (Exception ex)
            {
                await SafeReplyAsync(ex.Message);
            }
        }

        [Command("r2msg", RunMode = RunMode.Async), RequireDev]
        [Summary("dodaje reakcję do wiadomości")]
        [Remarks("15188451644 101155483 825724399512453140 <:Redpill:455880209711759400>")]
        public async Task AddReactionToMsgOnChannelInGuildAsync([Summary("id serwera")]ulong gId, [Summary("id kanału")]ulong chId, [Summary("id wiadomości")]ulong msgId, [Summary("reakcja")]string reaction)
        {
            try
            {
                var msg = await Context.Client.GetGuild(gId).GetTextChannel(chId).GetMessageAsync(msgId);
                if (Emote.TryParse(reaction, out var emote))
                {
                    await msg.AddReactionWithRetryAsync(emote);
                }
                else
                {
                    await msg.AddReactionWithRetryAsync(new Emoji(reaction));
                }
            }
            catch (Exception ex)
            {
                await SafeReplyAsync(ex.Message);
            }
        }

        [Command("rcu")]
        [Summary("podmienia custom url na kartach"), RequireDev]
        [Remarks("Sniku https://i.imgur.com/ https://sanakan.pl/i/ss/")]
        public async Task UpdateCardsCustomImageUrlAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("stary url")]string oldUrl, [Summary("nowy url")]string newUrl)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var cards = db.Cards.AsQueryable().AsSplitQuery().Where(x => x.GameDeckId == user.Id && x.CustomImage != null && x.CustomImage.StartsWith(oldUrl)).ToList();
                if (cards.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono kart.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                foreach (var card in cards)
                {
                    card.CustomImage = card.CustomImage.Replace(oldUrl, newUrl);
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(user.Id) });

                await SafeReplyAsync("", embed: $"Zaktualizowano {cards.Count} kart.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("cup")]
        [Summary("wymusza update na kartach"), RequireDevOrTester]
        [Remarks("3123 121")]
        public async Task ForceUpdateCardsAsync([Summary("WIDs")]params ulong[] ids)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var cards = db.Cards.AsQueryable().AsSplitQuery().Where(x => ids.Any(c => c == x.Id)).ToList();
                if (cards.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono kart.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var userRelease = new List<string>();
                foreach (var card in cards)
                {
                    try
                    {
                        await card.Update(null, _shClient);
                        _waifu.DeleteCardImageIfExist(card);

                        _ = card.RecoverFatigue(_time);
                        _ = card.CalculateCardPower();
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogError($"Debug: card update {card.Id}: {ex.Message}");
                    }

                    userRelease.Add(CacheTags.User(card.GameDeckId));
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(userRelease.ToArray());

                await SafeReplyAsync("", embed: $"Zaktualizowano {cards.Count} kart.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("ccv")]
        [Summary("zmienia wariant karty"), RequireDevOrTester]
        [Remarks("3123 1")]
        public async Task ChangeCardVariant([Summary("WID")]ulong id, [Summary("wariant")]int variant)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = await db.Cards.AsQueryable().FirstOrDefaultAsync(x => x.Id == id);
                if (card is null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                try
                {
                    card.BorderVariant = variant;
                    _waifu.DeleteCardImageIfExist(card);
                }
                catch (Exception ex)
                {
                    Logger?.LogError($"Debug: card border change {card.Id}: {ex.Message}");
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(card.GameDeckId) });

                await SafeReplyAsync("", embed: $"Zmieniono kartę.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("time", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wyświetla czas serwera")]
        [Remarks("")]
        public async Task ShowTimeAsync() => await SafeReplyAsync("", embed: $"{DateTime.Now}".ToEmbedMessage(EMType.Info).Build());

        [Command("btime", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wyświetla czas bota")]
        [Remarks("")]
        public async Task ShowBotTimeAsync() => await SafeReplyAsync("", embed: $"{_time.Now()}".ToEmbedMessage(EMType.Info).Build());

        [Command("rozdajm", RunMode = RunMode.Async), RequireDev]
        [Summary("rozdaje karty kilka razy, brakujące karty może wygenerować (źródło: rozdawanie)")]
        [Remarks("1 10 5 10 tak")]
        public async Task GiveawayCardsMultiAsync([Summary("id użytkownika")]ulong id, [Summary("liczba kart")]uint count, [Summary("czas w minutach")]uint duration = 5, [Summary("liczba powtórzeń")]uint repeat = 1,
            [Summary("czy generować karty, gdy rozdającemu ich zabraknie?")]bool generate = false)
        {
            var exe = new Executable("lotery-start", new Func<Task>(async () =>
            {
                using (var db = new Database.DatabaseContext(Config))
                {
                    await db.UserActivities.AddAsync(new Services.UserActivityBuilder(_time)
                        .WithType(Database.Models.ActivityType.LotteryStarted).Build());
                    await db.SaveChangesAsync();
                }
            }), 1, Priority.High);
            await _executor.TryAdd(exe, TimeSpan.FromSeconds(1));

            var source = new CancellationTokenSource();
            var lid = $"{Context.User.Id}{_time.Now()}-{repeat}".Replace(' ', 'x');
            _lotteries.TryAdd(lid, source);

            for (uint i = 0; i < repeat; i++)
            {
                try
                {
                    await RunGiveawayAsync(id, count, duration, i, repeat, generate);
                    await Task.Delay(TimeSpan.FromSeconds(10));
                }
                catch (Exception ex)
                {
                    Logger?.LogError($"Debug: lottery {lid}: {ex}");
                    if (_lotteries.ContainsKey(lid))
                    {
                        _lotteries.TryRemove(lid, out _);
                        source.Dispose();

                        await SafeReplyAsync("", embed: $"Laud lama w loterii: {ex.Message}".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                }

                if (source.Token.IsCancellationRequested)
                {
                    source.Dispose();
                    await SafeReplyAsync("", embed: $"Loteria `{lid}` anulowana.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }
            }

            if (_lotteries.ContainsKey(lid))
            {
                _lotteries.TryRemove(lid, out _);
                source.Dispose();
            }
        }

        [Command("rozdajmkill", RunMode = RunMode.Async), RequireDev]
        [Summary("wyłącza loterie")]
        [Remarks("1233633432534543")]
        public async Task ShowOrKillLotteryAsync([Summary("id loteri"), Remainder]string lid = "")
        {
            if (string.IsNullOrEmpty(lid))
            {
                await SafeReplyAsync("", embed: $"Aktywne loterie:\n\n{string.Join('\n', _lotteries.Select(x => x.Key))}".ToEmbedMessage(EMType.Bot).Build());
                return;
            }

            if (_lotteries.ContainsKey(lid))
            {
                _lotteries[lid].Cancel();
                _lotteries.TryRemove(lid, out _);
                await SafeReplyAsync("", embed: "Rest in pepperoni.".ToEmbedMessage(EMType.Bot).Build());
                return;
            }

            await SafeReplyAsync("", embed: "??????????".ToEmbedMessage(EMType.Error).Build());
        }

        public const string MarkdownTestTypes = "link, bold, mention, emoji, custom, time, card, mix";

        // one row per element (card rows have several) to see live where Discord stops rendering markdown
        public static List<string> BuildMarkdownTestRows(string type, int count, ulong userId, long unixTime)
        {
            string Row(int i) => type switch
            {
                "link" => $"[link {i}](https://sanakan.pl/?n={i})",
                "bold" => $"**pogrubienie {i}**",
                "mention" => $"<@{userId}>",
                "emoji" => "⭐",
                "custom" => "<:redcross:581152766655856660>",
                "time" => $"<t:{unixTime}:R>",
                "card" => $"<@{userId}>: **[[{1000 + i}](https://alter.sanakan.pl/card/{1000 + i})]** **A** ⭐",
                _ => (i % 4) switch
                {
                    0 => $"[link {i}](https://sanakan.pl/?n={i})",
                    1 => $"**pogrubienie {i}**",
                    2 => $"<@{userId}>",
                    _ => "⭐",
                },
            };

            return Enumerable.Range(1, count).Select(i => $"{i}: {Row(i)}").ToList();
        }

        public const string MarkdownTestEnd = "**✅ KONIEC – jeśli ten wiersz jest pogrubiony, całość się wyrenderowała**";

        [Command("test md", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wysyła embed z podaną liczbą elementów formatowania, żeby sprawdzić, kiedy Discord przestaje je wyświetlać")]
        [Remarks("link 120 nie")]
        public async Task TestMarkdownLimitAsync([Summary("typ: link, bold, mention, emoji, custom, time, card, mix")] string type, [Summary("liczba wierszy (1-300)")] int count,
            [Summary("czy rozłożyć wiersze na kilka pól po 20?")] bool fields = false)
        {
            type = type.ToLower();
            if (!MarkdownTestTypes.Split(", ").Contains(type))
            {
                await SafeReplyAsync("", embed: $"Nieznany typ. Dostępne: {MarkdownTestTypes}.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            await SafeReplyAsync("", embed: BuildMarkdownTestEmbed(type, Math.Clamp(count, 1, 300), fields));
        }

        private Embed BuildMarkdownTestEmbed(string type, int count, bool fields)
        {
            var rows = BuildMarkdownTestRows(type, count, Context.User.Id, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var embed = new EmbedBuilder().WithColor(EMType.Info.Color()).WithTitle($"Test formatowania: {type}");

            var shown = 0;
            if (fields)
            {
                foreach (var chunk in rows.SplitList(20))
                {
                    var value = string.Join("\n", chunk);
                    // the last field is kept for the end marker
                    if (embed.Fields.Count >= EmbedBuilder.MaxFieldCount - 1 || value.Length > EmbedFieldBuilder.MaxFieldValueLength
                        || embed.Length + value.Length + MarkdownTestEnd.Length + 300 > EmbedBuilder.MaxEmbedLength)
                        break;

                    embed.AddField($"Wiersze {shown + 1}-{shown + chunk.Count}", value);
                    shown += chunk.Count;
                }
                embed.AddField("Koniec", MarkdownTestEnd);
            }
            else
            {
                var text = new System.Text.StringBuilder();
                foreach (var row in rows)
                {
                    if (text.Length + row.Length + MarkdownTestEnd.Length + 2 > EmbedBuilder.MaxDescriptionLength)
                        break;

                    text.AppendLine(row);
                    ++shown;
                }
                text.Append(MarkdownTestEnd);
                embed.WithDescription(text.ToString());
            }

            var elements = rows.Take(shown).Sum(DiscordLimits.CountElements) + DiscordLimits.CountElements(MarkdownTestEnd);
            embed.WithFooter($"Wierszy: {shown}/{count} · elementów (wg bota): {elements} · znaków: {embed.Length} · {(fields ? "w polach" : "w opisie")}");

            return embed.Build();
        }

        [Command("test lrt"), RequireDevOrTester]
        [Summary("odpala długo wykonujące się polecenie")]
        [Remarks("30")]
        public async Task StartLongRunningTaskAsync([Summary("czas działania w sekundach")]uint time = 30)
        {
            await Context.Message.AddReactionWithRetryAsync(new Emoji("✋"));
            await Task.Delay(TimeSpan.FromSeconds(time));
            await Context.Message.AddReactionWithRetryAsync(new Emoji("👌"));
        }

        [Command("test wlrt"), RequireDevOrTester]
        [Summary("odpala długo wykonujące się polecenie z dodatkowym userem")]
        [Remarks("Jeeda 30")]
        public async Task StartLongRunningTaskWithUserAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("czas działania w sekundach")]uint time = 30)
        {
            _ = user;
            await Context.Message.AddReactionWithRetryAsync(new Emoji("✋"));
            await Task.Delay(TimeSpan.FromSeconds(time));
            await Context.Message.AddReactionWithRetryAsync(new Emoji("👌"));
        }

        [Command("test mlrt", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("odpala długo wykonujące się polecenie należące do kilku osób")]
        [Remarks("30 1 2 3")]
        public async Task StartMultiLongRunningTaskAsync([Summary("czas działania w sekundach")]uint time = 30,  [Summary("id")]params ulong[] ids)
        {
            var exe = new Executable("test mlrt", new Func<Task>(async () =>
            {
                await Context.Message.AddReactionWithRetryAsync(new Emoji("✋"));
                await Task.Delay(TimeSpan.FromSeconds(time));
                await Context.Message.AddReactionWithRetryAsync(new Emoji("👌"));
            }), 1);

            exe.AddOwner(Context.User.Id);

            if (!ids.IsNullOrEmpty())
            {
                foreach(var id in ids)
                    exe.AddOwner(id);
            }

            await _executor.TryAdd(exe, TimeSpan.FromSeconds(1));
        }

        [Command("test glrt", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("odpala długo wykonujące się polecenie blokujące globalnie")]
        [Remarks("30")]
        public async Task StartMultiLongRunningGlobalTaskAsync([Summary("czas działania w sekundach")]uint time = 30)
        {
            var exe = new Executable("test glrt", new Func<Task>(async () =>
            {
                await Context.Message.AddReactionWithRetryAsync(new Emoji("✋"));
                await Task.Delay(TimeSpan.FromSeconds(time));
                await Context.Message.AddReactionWithRetryAsync(new Emoji("👌"));
            }), 0);

            await _executor.TryAdd(exe, TimeSpan.FromSeconds(1));
        }

        [Command("rozdaj", RunMode = RunMode.Async), RequireDev]
        [Summary("rozdaje karty")]
        [Remarks("1 10 5")]
        public Task GiveawayCardsAsync([Summary("id użytkownika")]ulong id, [Summary("liczba kart")]uint count, [Summary("czas w minutach")]uint duration = 5, [Summary("które wywołanie?"), Hidden]long progress = -1, [Summary("ile wywołań?"), Hidden]uint howMuch = 0)
            => RunGiveawayAsync(id, count, duration, progress, howMuch, false);

        private async Task RunGiveawayAsync(ulong id, uint count, uint duration, long progress, uint howMuch, bool generate)
        {
            var emote = Emote.Parse("<a:success:467493778752798730>");
            var time = _time.Now().AddMinutes(duration);

            var mention = "";
            long prizeCount = count;
            using (var db = new Database.DatabaseContext(_config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                if (config != null)
                {
                    var wRole = Context.Guild.GetRole(config.WaifuRole);
                    if (wRole != null) mention = wRole.Mention;
                }

                var available = await db.Cards.AsQueryable().CountAsync(x => x.GameDeckId == id);
                if (generate && available < count)
                    available += await GenerateCardsForAsync(id, (int)Math.Min(count - available, MaxGeneratedCards), CardSource.Giveaway);
                if (available > 0) prizeCount = Math.Min(prizeCount, available);
            }

            var sendMsg = $"Do wygrania **{Polish.Count(prizeCount, "kartę", "karty", "kart")}**. Zareaguj {emote}, aby wziąć udział.\n\nKoniec {time.ToRemTime()}"
                .ToEmbedMessage(EMType.Bot).WithTitle("🎰 Loteria kart");
            var progressText = LotteryProgress(progress, howMuch);
            if (progressText != null) sendMsg.Footer = new EmbedFooterBuilder().WithText(progressText);
            var msg = await SafeReplyAsync(mention, embed: sendMsg.Build());
            // nobody has won anything yet, so a bot stopping now just takes the lottery down
            using (ShutdownCleanup.DeleteOnShutdown(msg))
            {
                await SafeAddReactionToMsg(msg, emote);
                await Task.Delay(TimeSpan.FromMinutes(duration));
            }

            var reactions = await msg.GetReactionUsersAsync(emote, 300).FlattenAsync();
            var users = reactions.Where(x => !x.IsBot).ToList();

            var result = new LotteryResult
            {
                Date = _time.Now(),
                GuildId = Context.Guild.Id,
                ChannelId = Context.Channel.Id,
                GiverId = id,
                Prize = (int)prizeCount,
                Participants = users.Count,
            };

            IUser winner = null;
            using (var db = new Database.DatabaseContext(_config))
            {
                var watch = Stopwatch.StartNew();
                while (winner == null)
                {
                    var timedOut = watch.ElapsedMilliseconds > 60000;
                    if (timedOut || users.Count < 1)
                    {
                        result.Outcome = result.Participants < 1 ? LotteryOutcome.NoParticipants : LotteryOutcome.NoEligibleWinner;
                        db.LotteryResults.Add(result);
                        await db.SaveChangesAsync();

                        await msg.ModifyAsync(x => x.Embed = LotteryNoWinner(timedOut ? "Nie udało się wylosować zwycięzcy." : "Nikt nie wziął udziału."));
                        return;
                    }

                    var selected = Services.Fun.GetOneRandomFrom(users);
                    if (!await db.IsUserMutedOnGuildAsync(selected.Id, Context.Guild.Id))
                    {
                        var dUser = await db.GetBaseUserAndDontTrackAsync(selected.Id);
                        if (dUser != null)
                        {
                            if (!dUser.IsBlacklisted)
                                winner = selected;
                        }
                    }
                    users.Remove(selected);
                }
            }

            var exe = new Executable("lotery", new Func<Task>(async () =>
            {
                using (var db = new Database.DatabaseContext(Config))
                {
                    var won = await TransferLotteryCardsAsync(db, id, winner, count, _time, result);
                    if (won == null)
                    {
                        result.WinnerId = winner.Id;
                        result.Outcome = LotteryOutcome.NoCards;
                        db.LotteryResults.Add(result);
                        await db.SaveChangesAsync();

                        await msg.ModifyAsync(x => x.Embed = "Nie odnaleziono kart do rozdania!".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    var (cardsIds, scalpels, ultimates, anyWishlist) = won.Value;
                    await msg.DeleteAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.User(id), CacheTags.User(winner.Id) });

                    var special = scalpels > 0 || ultimates > 0;
                    var footer = string.Join(" · ", new[] { LotteryProgress(progress, howMuch), anyWishlist ? "💚 karta z listy życzeń" : null }.Where(x => x != null));
                    var embToSend = new EmbedBuilder
                    {
                        Title = LotteryResultTitle(scalpels, ultimates),
                        Color = special ? LotterySpecialColor : LotteryWinColor,
                        Description = $"{winner.Mention} wygrywa {Polish.Count(cardsIds.Count, "kartę", "karty", "kart")}:\n\n{Moderator.JoinWithinLimit(cardsIds, 3500, "\n", LotteryCardsShown)}",
                    };
                    if (footer.Length > 0) embToSend.Footer = new EmbedFooterBuilder().WithText(footer);
                    var resultMsg = await SafeReplyAsync(embed: embToSend.Build());

                    try
                    {
                        var privEmb = new EmbedBuilder()
                        {
                            Color = EMType.Info.Color(),
                            Description = $"Na [loterii]({resultMsg.GetJumpUrl()}) zdobyłeś {Polish.Count(cardsIds.Count, "kartę", "karty", "kart")}."
                        };

                        var pw = await winner.CreateDMChannelWithRetryAsync();
                        if (pw != null) await pw.SendMessageWithRetryAsync("", embed: privEmb.Build());
                        if (Services.Fun.TakeATry(2d) || Services.Fun.IsAF())
                        {
                            var mog = Services.Fun.GetOneRandomFrom(users);
                            if (mog == null || winner.Id == mog.Id)
                                return;

                            privEmb.Description = $"Na [loterii]({resultMsg.GetJumpUrl()}) nie zdobyłeś {cardsIds.Count} kart.";
                            var mpw = await mog.CreateDMChannelWithRetryAsync();
                            if (mpw != null) await mpw.SendMessageWithRetryAsync("", embed: privEmb.Build());
                        }
                    }
                    catch(Exception){}
                }
            }), winner.Id, Priority.High);
            // two lotteries from the same account must not draw the same card
            exe.AddOwner(id);

            // the queued task deletes the message right away, so reactions go first
            try
            {
                await msg.RemoveAllReactionsAsync();
            }
            catch (Exception ex)
            {
                Logger?.LogError($"Debug: lottery reactions {msg.Id}: {ex.Message}");
            }

            await _executor.TryAdd(exe, TimeSpan.FromSeconds(1));
        }

        internal static readonly Color LotteryWinColor = new Color(59, 165, 93);
        internal static readonly Color LotterySpecialColor = new Color(232, 197, 71);
        internal static readonly Color LotteryNoWinnerColor = new Color(128, 132, 142);
        internal const string LotterySpecialMark = "🌟 ";
        // about 5 markdown elements per card, Discord stops formatting after ~100 of them
        internal const int LotteryCardsShown = 20;

        internal static string LotteryProgress(long progress, uint howMuch) => progress > -1 ? $"Loteria {progress + 1} z {howMuch}" : null;

        internal static string LotteryResultTitle(int scalpels, int ultimates)
        {
            var parts = new List<string>();
            if (scalpels > 0) parts.Add(scalpels == 1 ? "skalpel" : Polish.Count(scalpels, "skalpel", "skalpele", "skalpeli"));
            if (ultimates > 0) parts.Add(ultimates == 1 ? "karta ultimate" : Polish.Count(ultimates, "karta ultimate", "karty ultimate", "kart ultimate"));

            return parts.Count == 0 ? "🎉 Loteria rozstrzygnięta" : $"🌟 Loteria rozstrzygnięta: {string.Join(" i ", parts)}!";
        }

        internal static Embed LotteryNoWinner(string reason) => new EmbedBuilder
        {
            Title = "🎰 Loteria bez zwycięzcy",
            Color = LotteryNoWinnerColor,
            Description = $"{reason} Karty zostają u rozdającego.",
        }.Build();

        internal static async Task<(List<string> Cards, int Scalpels, int Ultimates, bool AnyWishlist)?> TransferLotteryCardsAsync(Database.DatabaseContext db, ulong giverId, IUser winner, uint count, ISystemTime time,
            LotteryResult result = null)
        {
            // the giver can hold tens of thousands of cards, so only ids are read and just the drawn cards are loaded
            var idsToSelect = await db.Cards.AsQueryable().Where(x => x.GameDeckId == giverId).Select(x => x.Id).ToListAsync();
            if (idsToSelect.Count < 1)
                return null;

            // cards are moved by GameDeckId, only the winner's wishlist is needed
            var winnerUser = await db.GetUserOrCreateSimpleAsync(winner.Id, time);

            var drawn = new List<ulong>();
            for (int i = 0; i < count && idsToSelect.Count > 0; i++)
            {
                var wid = Services.Fun.GetOneRandomFrom(idsToSelect);
                drawn.Add(wid);
                idsToSelect.Remove(wid);
            }

            var cards = await db.Cards.AsQueryable().Include(x => x.Tags).Where(x => drawn.Contains(x.Id)).ToDictionaryAsync(x => x.Id);

            int scalpels = 0, ultimates = 0;
            bool anyWishlist = false;
            var cardsIds = new List<(string Line, int Special, int WhoWants, ulong Id)>();
            foreach (var wid in drawn)
            {
                if (!cards.TryGetValue(wid, out var thisCard))
                    continue;

                var isScalpel = !string.IsNullOrEmpty(thisCard.CustomImage);
                if (isScalpel) scalpels++;
                if (thisCard.FromFigure) ultimates++;

                thisCard.Active = false;
                thisCard.InCage = false;
                thisCard.Tags.Clear();
                thisCard.Expedition = CardExpedition.None;

                thisCard.GameDeckId = winnerUser.GameDeck.Id;

                bool isOnUserWishlist = await winnerUser.GameDeck.RemoveCharacterFromWishListAsync(thisCard.Character, db);
                anyWishlist |= isOnUserWishlist;
                var mark = isScalpel || thisCard.FromFigure ? LotterySpecialMark : "";
                cardsIds.Add(($"{mark}{thisCard.ToHeartWishlist(isOnUserWishlist)}{thisCard.GetString(false, false, true, hideStats: true)}",
                    (isScalpel ? 1 : 0) + (thisCard.FromFigure ? 1 : 0), thisCard.WhoWantsCount, thisCard.Id));
                winnerUser.GameDeck.RemoveCardFromWishList(thisCard.Id);

                db.AddActivityFromNewCard(thisCard, isOnUserWishlist, time, winnerUser, winner.GetUserNickInGuild());
            }

            await db.UserActivities.AddAsync(new Services.UserActivityBuilder(time)
                .WithUser(winnerUser, winner).WithType(Database.Models.ActivityType.WonLottery).Build());

            if (result != null)
            {
                result.WinnerId = winner.Id;
                result.CardsWon = cardsIds.Count;
                result.Outcome = LotteryOutcome.Won;
                db.LotteryResults.Add(result);
            }

            await db.SaveChangesAsync();
            // the most special and most wanted cards go to the top of the results
            var ordered = cardsIds.OrderByDescending(x => x.Special).ThenByDescending(x => x.WhoWants).ThenBy(x => x.Id).Select(x => x.Line).ToList();
            return (ordered, scalpels, ultimates, anyWishlist);
        }

        [Command("tranc"), Priority(1), RequireDev]
        [Summary("przenosi karty między użytkownikami")]
        [Remarks("Sniku 41231 41232")]
        public async Task TransferUserCardAsync([Summary("nazwa użytkownika")]SocketUser user, [Summary("WIDs")]params ulong[] wids) => await TransferCardAsync(user.Id, wids);

        [Command("tranc"), Priority(1), RequireDev]
        [Summary("przenosi karty między użytkownikami")]
        [Remarks("Sniku 41231 41232")]
        public async Task TransferCardAsync([Summary("id użytkownika")]ulong userId, [Summary("WIDs")]params ulong[] wids)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var deck = await db.GameDecks.Include(x => x.Wishes).FirstOrDefaultAsync(x => x.UserId == userId);
                if (deck == null)
                {
                    await SafeReplyAsync("", embed: "W bazie nie ma użytkownika o podanym id!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var thisCards = db.Cards.AsQueryable().Include(x => x.Tags).AsSingleQuery().Where(x => wids.Contains(x.Id)).ToList();
                if (thisCards.Count < 1)
                {
                    await SafeReplyAsync("", embed: "Nie odnaleziono kart!".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                string reply = $"Karta {thisCards.First().GetString(false, false, true)} została przeniesiona.";
                if (thisCards.Count > 1) reply = $"Przeniesiono {thisCards.Count} kart.";

                foreach (var thisCard in thisCards)
                {
                    thisCard.Active = false;
                    thisCard.InCage = false;
                    thisCard.Tags.Clear();
                    thisCard.GameDeckId = userId;
                    thisCard.Expedition = CardExpedition.None;

                    deck.RemoveCardFromWishList(thisCard.Id);
                    await deck.RemoveCharacterFromWishListAsync(thisCard.Character, db);
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(userId) });

                await SafeReplyAsync("", embed: reply.ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("rmcards"), Priority(1), RequireDev]
        [Summary("kasuje podane karty")]
        [Remarks("41231 41232")]
        public async Task RemoveCardsAsync([Summary("WIDs")]params ulong[] wids)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var thisCards = db.Cards.AsQueryable().Include(x => x.Tags).AsSingleQuery().Where(x => wids.Contains(x.Id)).ToList();
                if (thisCards.Count < 1)
                {
                    await SafeReplyAsync("", embed: "Nie odnaleziono kart!".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                string reply = $"Karta {thisCards.First().GetString(false, false, true)} została skasowana.";
                if (thisCards.Count > 1) reply = $"Skasowano {thisCards.Count} kart.";

                var userRelease = new List<string>();
                foreach (var thisCard in thisCards)
                {
                    _waifu.DeleteCardImageIfExist(thisCard, false);
                    db.Cards.Remove(thisCard);
                    userRelease.Add(CacheTags.User(thisCard.GameDeckId));
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(userRelease.ToArray());

                await SafeReplyAsync("", embed: reply.ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("prst"), RequireDev]
        [Summary("resetuje profil użytkownika do domyślnego i usuwa jego obrazki; odblokowania zostają")]
        [Remarks("Karna")]
        public async Task ResetUserProfileAsync([Summary("nazwa użytkownika")]SocketGuildUser user)
        {
            using (var db = new Database.DatabaseContext(Config))
                await new Services.Profiles.ProfileStore(_img, _time).ResetAsync(db, await db.GetUserOrCreateSimpleAsync(user.Id, _time), removePictures: true);

            await SafeReplyAsync("", embed: $"Zresetowano profil użytkownika: {user.Mention}".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("level"), RequireDev]
        [Summary("ustawia podany poziom użytkownikowi")]
        [Remarks("Karna 1")]
        public async Task ChangeUserLevelAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("poziom")]long level)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);

                bUser.Level = level;
                bUser.ExpCnt = Services.ExperienceManager.CalculateExpForLevel(level);

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(user.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} ustawiono {level} poziom.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("mkick", RunMode = RunMode.Async), RequireDev]
        [Summary("wyrzuca użytkowników z serwera")]
        [Remarks("Jupson Moe")]
        public async Task MultiKickAsync([Summary("nazwy użytkowników")]params SocketGuildUser[] users)
        {
            var count = 0;

            foreach (var user in users)
            {
                try
                {
                    await user.KickAsync("Multi kick - łamanie regulaminu");
                    ++count;
                }
                catch (Exception ex)
                {
                    Logger?.LogError($"Debug: multi kick {user.Id}: {ex.Message}");
                }
            }

            await SafeReplyAsync("", embed: $"Wyrzucono {count} użytkowników.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("mban", RunMode = RunMode.Async), RequireDev]
        [Summary("banuje użytkowników z serwera")]
        [Remarks("Jupson Moe")]
        public async Task MultiBankAsync([Summary("nazwy użytkowników")]params SocketGuildUser[] users)
        {
            var count = 0;

            foreach (var user in users)
            {
                try
                {
                    await Context.Guild.AddBanAsync(user, 0, "Multi ban - łamanie regulaminu");
                    ++count;
                }
                catch (Exception ex)
                {
                    Logger?.LogError($"Debug: multi ban {user.Id}: {ex.Message}");
                }
            }

            await SafeReplyAsync("", embed: $"Zbanowano {count} użytkowników.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("restore"), Priority(1), RequireDev]
        [Summary("przenosi karty na nowo do użytkownika")]
        [Remarks("Sniku")]
        public async Task RestoreCardsAsync([Summary("użytkownik")]SocketGuildUser user)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateAsync(user.Id, _time);
                var thisCards = db.Cards.Include(x => x.Tags).Where(x => (x.LastIdOwner == user.Id || (x.FirstIdOwner == user.Id && x.LastIdOwner == 0)) && x.GameDeckId == 1).ToList();
                if (thisCards.Count < 1)
                {
                    await SafeReplyAsync("", embed: "Nie odnaleziono kart!".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                string reply = $"Karta {thisCards.First().GetString(false, false, true)} została przeniesiona.";
                if (thisCards.Count > 1) reply = $"Przeniesiono {thisCards.Count} kart.";

                foreach (var thisCard in thisCards)
                {
                    thisCard.Active = false;
                    thisCard.InCage = false;
                    thisCard.Tags.Clear();
                    thisCard.GameDeckId = user.Id;
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(user.Id) });

                await SafeReplyAsync("", embed: reply.ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("missingc", RunMode = RunMode.Async), RequireDev]
        [Summary("generuje listę id kart, których właścicieli nie widzi bot na serwerach")]
        [Remarks("true")]
        public async Task GenerateMissingUsersCardListAsync([Summary("czy wypisać id'ki?")]bool ids = false)
        {
            var allUserIds = Context.Client.Guilds.SelectMany(x => x.Users).Select(x => x.Id).Distinct().ToList();
            using (var db = new Database.DatabaseContext(Config))
            {
                var nonExistingIds = db.Cards.AsQueryable().AsSplitQuery().Where(x => !allUserIds.Contains(x.GameDeckId)).Select(x => x.Id).ToList();
                await SafeReplyAsync("", embed: $"Kart: {nonExistingIds.Count}".ToEmbedMessage(EMType.Bot).Build());

                if (ids)
                    await SafeReplyAsync("", embed: string.Join("\n", nonExistingIds).ToEmbedMessage(EMType.Bot).Build());
            }
        }

        [Command("cstats", RunMode = RunMode.Async), RequireDev]
        [Summary("generuje statystyki kart począwszy od podanej karty")]
        [Remarks("1")]
        public async Task GenerateCardStatsAsync([Summary("WID")]ulong wid)
        {
            var stats = new long[(int)Rarity.E + 1];
            using (var db = new Database.DatabaseContext(Config))
            {
                foreach (var rarity in (Rarity[])Enum.GetValues(typeof(Rarity)))
                    stats[(int)rarity] = db.Cards.Count(x => x.Rarity == rarity && x.Id >= wid);

                string info = "";
                for (int i = 0; i < stats.Length; i++)
                    info += $"{(Rarity)i}: `{stats[i]}`\n";

                await SafeReplyAsync("", embed: info.ToEmbedMessage(EMType.Bot).Build());
            }
        }

        [Command("dusrcards"), Priority(1), RequireDev]
        [Summary("usuwa karty użytkownika o podanym id z bazy")]
        [Remarks("845155646123")]
        public async Task RemoveCardsUserAsync([Summary("id użytkownika")]ulong id)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var user = await db.GetUserOrCreateAsync(id, _time);
                user.GameDeck.Cards.Clear();

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(id) });
            }

            await SafeReplyAsync("", embed: $"Karty użytkownika o id: `{id}` zostały skasowane.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("duser"), Priority(1), RequireDev]
        [Summary("usuwa użytkownika o podanym id z bazy")]
        [Remarks("845155646123")]
        public async Task FactoryUserAsync([Summary("id użytkownika")]ulong id, [Summary("czy usunąć karty?")]bool cards = false)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                await db.RemoveUserAsync(id, _time, cards);
            }

            await SafeReplyAsync("", embed: $"Użytkownik o id: `{id}` został wymazany.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("mvacc", RunMode = RunMode.Async), Priority(1), RequireDev]
        [Summary("przenosi całe konto gry na inne konto Discorda: dane konta docelowego zastępuje, a źródłowe usuwa; można to cofnąć przez 30 dni")]
        [Remarks("845155646123 845155646124")]
        public Task MoveAccountAsync([Summary("id starego konta")]ulong from, [Summary("id nowego konta")]ulong to)
            => RunAccountTransferAsync("mvacc", db => AccountMove.MoveAsync(db, from, to, Context.User.Id, _time.Now()), result =>
                $"Przeniesiono konto `{from}` na <@{to}> (`{to}`), przeniesienie **#{result.Transfer.Id}**.\n"
                + $"Przeniesione karty: **{result.MovedCards}**. "
                + (result.Transfer.Backup == null ? "Konto docelowe nie miało danych." : $"Zastąpione dane konta docelowego (kart: **{result.ReplacedCards}**) są zachowane.")
                + $"\nCofnięcie do {(result.Transfer.Date + AccountMove.UndoPeriod):dd.MM.yyyy HH:mm}: `dev mvacc undo {result.Transfer.Id}`."
                + "\nRole na serwerze się nie zmieniają.");

        [Command("mvacc undo", RunMode = RunMode.Async), Priority(2), RequireDev]
        [Summary("cofa przeniesienie konta: dane wracają na stare konto, a konto docelowe dostaje z powrotem to, co miało")]
        [Remarks("12")]
        public Task UndoAccountMoveAsync([Summary("numer przeniesienia")]ulong id)
            => RunAccountTransferAsync("mvacc undo", db => AccountMove.UndoAsync(db, id, _time.Now()), result =>
                $"Cofnięto przeniesienie **#{id}**: konto wróciło na `{result.Transfer.FromId}` (kart: **{result.MovedCards}**), "
                + $"a `{result.Transfer.ToId}` ma z powrotem swoje dane."
                + (result.ReplacedCards > 0 ? $"\nKonto `{result.Transfer.FromId}` miało w międzyczasie nowe karty (**{result.ReplacedCards}**), zostały usunięte." : ""));

        [Command("mvacc list", RunMode = RunMode.Async), Priority(2), RequireDev]
        [Summary("pokazuje ostatnie przeniesienia kont")]
        [Remarks("")]
        public async Task ShowAccountMovesAsync()
        {
            List<AccountMove.Summary> transfers;
            using (var db = new Database.DatabaseContext(Config))
                transfers = await AccountMove.ListAsync(db, 15);

            if (transfers.Count == 0)
            {
                await SafeReplyAsync("", embed: "Nie było jeszcze żadnych przeniesień kont.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            var now = _time.Now();
            var lines = transfers.Select(x => $"**#{x.Id}** {x.Date:dd.MM.yyyy HH:mm} `{x.FromId}` → `{x.ToId}` ({(x.DevId == 0 ? "strona" : $"<@{x.DevId}>")}): "
                + (x.RevertedAt != null ? $"cofnięte {x.RevertedAt:dd.MM.yyyy HH:mm}"
                    : x.CanUndo(now) ? $"można cofnąć do {x.UndoUntil:dd.MM.yyyy HH:mm}" : "nie można już cofnąć"));
            await SafeReplyAsync("", embed: string.Join("\n", lines).ToEmbedMessage(EMType.Info).Build());
        }

        private async Task RunAccountTransferAsync(string name, Func<Database.DatabaseContext, Task<AccountMove.Result>> run, Func<AccountMove.Result, string> describe)
        {
            var exe = AccountMove.Job(name, async () =>
            {
                try
                {
                    AccountMove.Result result;
                    using (var db = new Database.DatabaseContext(Config))
                        result = await run(db);

                    await SafeReplyAsync("", embed: (result.Error ?? describe(result)).ToEmbedMessage(result.Error == null ? EMType.Success : EMType.Error).Build());
                }
                catch (Exception ex)
                {
                    Logger?.LogError($"Debug: {name}: {ex}");
                    await SafeReplyAsync("", embed: $"Nie udało się, nic nie zostało zmienione: {ex.Message}".ToEmbedMessage(EMType.Error).Build());
                }
            });

            if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                await SafeReplyAsync("", embed: "Kolejka bota jest pełna, spróbuj za chwilę.".ToEmbedMessage(EMType.Error).Build());
        }

        [Command("utitle"), Priority(1), RequireDev]
        [Summary("aktualizuje tytuł karty")]
        [Remarks("ssało")]
        public async Task ChangeTitleCardAsync([Summary("WID")]ulong wid, [Summary("tytuł")][Remainder]string title = null)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var thisCard = db.Cards.FirstOrDefault(x => x.Id == wid);
                if (thisCard == null)
                {
                    await SafeReplyAsync("", embed: $"Taka karta nie istnieje.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (title != null)
                {
                    thisCard.Title = title;
                }
                else
                {
                    var res = await _shClient.GetCharacterInfoAsync(thisCard.Character);
                    if (res.IsSuccessStatusCode())
                    {
                        thisCard.Title = res.Body?.Relations?.OrderBy(x => x.Id)?.FirstOrDefault()?.Title ?? "????";
                    }
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(thisCard.GameDeckId) });

                await SafeReplyAsync("", embed: $"Nowy tytuł to: `{thisCard.Title}`".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("shuri"), Priority(1), RequireDev]
        [Summary("ustawia bazowe uri do api shindena; działa od razu")]
        [Remarks("https://shinden.pl/")]
        public async Task SetBaseShindenUriAsync([Summary("uri do api")][Remainder] string uri)
        {
            if (await ApplyShindenConfigAsync(x => x.BaseUri = uri))
                await SafeReplyAsync("", embed: $"Ustawiono URI na `{uri}`, działa od razu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("shtoken"), Priority(1), RequireDev]
        [Summary("ustawia stary klucz api shindena (PHP, tylko na PW z botem); działa od razu")]
        [Remarks("token")]
        public async Task SetShindenTokenAsync([Summary("token")] string token)
        {
            if (!await RequireDmForSecretAsync())
                return;

            if (await ApplyShindenConfigAsync(x => x.Token = token))
                await SafeReplyAsync("", embed: "Ustawiono token Shindena, działa od razu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("shapitoken"), Priority(1), RequireDev]
        [Summary("ustawia token aplikacji nowego api shindena (shk_…, tylko na PW z botem); działa od razu")]
        [Remarks("shk_token")]
        public async Task SetShindenApiTokenAsync([Summary("token")] string token)
        {
            if (!await RequireDmForSecretAsync())
                return;

            if (await ApplyShindenConfigAsync(x => x.ApiToken = token))
                await SafeReplyAsync("", embed: "Ustawiono token nowego API Shindena, działa od razu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("shconfig"), Priority(1), RequireDev]
        [Summary("wyświetla konfigurację api shindena z ukrytymi tokenami (zapisaną i używaną przez bota)")]
        [Remarks("")]
        public async Task ShowShindenConfigAsync()
        {
            var cfg = Config.Get().Shinden ?? new ConfigShinden();
            var active = _shClient.Active;
            string Secret(string value) => string.IsNullOrEmpty(value) ? "brak" : MaskKey(value);

            var info = $"**Nowe API:** `{ShindenClient.GetUri(cfg)}`\n"
                + $"**Stare API (PHP):** `{ShindenClient.GetLegacyUri(cfg)}`\n"
                + $"**Token aplikacji:** `{(string.IsNullOrEmpty(cfg.ApiToken) ? "brak - używany stary klucz" : MaskKey(cfg.ApiToken))}`\n"
                + $"**Stary klucz:** `{Secret(cfg.Token)}`\n"
                + $"**Marmolade:** `{Secret(cfg.Marmolade)}`\n"
                + $"**User agent:** `{(string.IsNullOrEmpty(cfg.UserAgent) ? "brak" : cfg.UserAgent)}`\n\n"
                + $"**Używane teraz przez bota:**\n"
                + $"Nowe API: `{active.Uri}`, stare API: `{active.LegacyUri}`\n"
                + $"Token aplikacji: `{Secret(active.Auth?.Token)}`, stary klucz: `{Secret(active.LegacyAuth?.Token)}`\n"
                + $"Limit czasu: `{active.RequestTimeout.TotalSeconds:0} s`, ponowienia: `{active.MaxRetries}`";

            await SafeReplyAsync("", embed: info.TrimToLength().ToEmbedMessage(EMType.Info).Build());
        }

        // the running client takes the change first, so a value it rejects is never saved
        private async Task<bool> ApplyShindenConfigAsync(Action<ConfigShinden> change)
        {
            var config = Config.Get();
            var updated = JsonConvert.DeserializeObject<ConfigShinden>(JsonConvert.SerializeObject(config.Shinden ?? new ConfigShinden()));
            change(updated);

            try
            {
                _shClient.Apply(updated);
            }
            catch (Exception ex)
            {
                await SafeReplyAsync("", embed: $"Shinden.NET nie przyjął zmiany, nic nie zmieniono: {ex.Message}".TrimToLength().ToEmbedMessage(EMType.Error).Build());
                return false;
            }

            config.Shinden = updated;
            Config.Save();
            return true;
        }

        [Command("dbconn", RunMode = RunMode.Async), Priority(1), RequireDev]
        [Summary("ustawia connection string bazy (tylko na PW z botem); przed zapisem sprawdza połączenie, działa od razu")]
        [Remarks("Server=host;Port=3306;Database=db;User=user;Password=haslo")]
        public async Task SetConnectionStringAsync([Summary("connection string")][Remainder] string connectionString)
        {
            if (!await RequireDmForSecretAsync())
                return;

            try
            {
                await Database.DatabaseContext.TestConnectionAsync(Config.Get().DatabaseProvider, connectionString);
            }
            catch (Exception ex)
            {
                await SafeReplyAsync("", embed: $"Nie udało się połączyć, nic nie zmieniono: `{ex.Message}`".TrimToLength().ToEmbedMessage(EMType.Error).Build());
                return;
            }

            Config.Get().ConnectionString = connectionString;
            Config.Save();

            await SafeReplyAsync("", embed: "Połączenie działa, ustawiono connection string - nowe połączenia z bazą używają go od razu.".ToEmbedMessage(EMType.Success).Build());
        }

        // A secret typed on a server channel would stay visible there, so it is accepted only in DM.
        private async Task<bool> RequireDmForSecretAsync()
        {
            if (Context.Guild == null)
                return true;

            DeletedLog.Skip(Context.Message.Id);
            try { await Context.Message.DeleteAsync(); } catch (Exception) { }

            await SafeReplyAsync("", embed: "Tę komendę wpisuje się tylko na PW z botem. Wiadomość usunięto, ale wartość była widoczna na kanale - uznaj ją za ujawnioną.".ToEmbedMessage(EMType.Error).Build());
            return false;
        }

        [Command("ppd"), Priority(1), RequireDev]
        [Summary("ustawia liczbę pakietów na dzień")]
        [Remarks("true")]
        public async Task SetPacksPerDayAsync([Summary("liczba pakietów")]long count, [Summary("true/false - czy zapisać?")]bool save = false)
        {
            var config = Config.Get();
            config.PacksPerDay = count;
            if (save) Config.Save();

            await SafeReplyAsync("", embed: $"Ustawiono liczbę pakietów `{count}`. `Zapisano: {save.GetYesNo()}`".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("chpp"), Priority(1), RequireDev]
        [Summary("ustawia liczbę znaków na pakiet")]
        [Remarks("true")]
        public async Task SetCharCntPerPacketAsync([Summary("liczba znaków")]long count, [Summary("true/false - czy zapisać?")]bool save = false)
        {
            var config = Config.Get();
            config.CharPerPacket = count;
            if (save) Config.Save();

            await SafeReplyAsync("", embed: $"Ustawiono próg `{count}` znaków na pakiet. `Zapisano: {save.GetYesNo()}`".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("chpe"), Priority(1), RequireDev]
        [Summary("ustawia liczbę znaków na punkt doświadczenia")]
        [Remarks("true")]
        public async Task SetCharCntPerExpAsync([Summary("liczba znaków")]long count, [Summary("true/false - czy zapisać?")]bool save = false)
        {
            var config = Config.Get();
            config.Exp.CharPerPoint = count;
            if (save) Config.Save();

            await SafeReplyAsync("", embed: $"Ustawiono próg `{count}` znaków na punkt doświadczenia. `Zapisano: {save.GetYesNo()}`".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("turlban"), Priority(1), RequireDev]
        [Summary("wyłącza/włącza banowanie za spam url")]
        [Remarks("")]
        public async Task ToggleSafariAsync()
        {
            var config = Config.Get();
            config.GiveBanForUrlSpam = !config.GiveBanForUrlSpam;
            Config.Save();

            await SafeReplyAsync("", embed: $"Banowanko: `{config.GiveBanForUrlSpam.GetYesNo()}`".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("tsafari"), Priority(1), RequireDev]
        [Summary("wyłącza/włącza safari")]
        [Remarks("true")]
        public async Task ToggleSafariAsync([Summary("true/false - czy zapisać?")]bool save = false)
        {
            var config = Config.Get();
            config.SafariEnabled = !config.SafariEnabled;
            if (save) Config.Save();

            await SafeReplyAsync("", embed: $"Safari: `{config.SafariEnabled.GetYesNo()}` `Zapisano: {save.GetYesNo()}`".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("tautoclean"), Priority(1), RequireDev]
        [Summary("wyłącza/włącza czyszczenie obrazków")]
        [Remarks("")]
        public async Task ToggleCardsCleanAsync()
        {
            var config = Config.Get();
            config.AutoCleanCards = !config.AutoCleanCards;
            Config.Save();

            await SafeReplyAsync("", embed: $"AutoClean: `{config.AutoCleanCards.GetYesNo()}`".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("scamdist"), Priority(1), RequireDev]
        [Summary("wyświetla lub ustawia maksymalny dystans, przy którym obrazek uznawany jest za scam")]
        [Remarks("8")]
        public async Task SetScamImageMaxDistanceAsync([Summary("dystans (0-16)")]int? distance = null)
        {
            if (distance == null)
            {
                await SafeReplyAsync("", embed: $"Próg dystansu scamowych obrazków: `{_scamImages.MaxDistance}`".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            if (distance < 0 || distance > 16)
            {
                await SafeReplyAsync("", embed: "Dystans musi być w zakresie 0-16.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var config = Config.Get();
            config.ScamImageMaxDistance = distance.Value;
            Config.Save();

            await SafeReplyAsync("", embed: $"Ustawiono próg dystansu scamowych obrazków na `{distance}`.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("apiurl"), Priority(1), RequireDev]
        [Summary("wyświetla lub ustawia publiczny adres API, przez który embedy pokazują aktualne awatary (off - linki do CDN Discorda)")]
        [Remarks("https://api.example.pl/")]
        public async Task SetPublicApiUrlAsync([Summary("adres albo off")] string url = null)
        {
            var config = Config.Get();
            if (url == null)
            {
                var current = string.IsNullOrWhiteSpace(config.PublicApiUrl) ? "brak (awatary z CDN Discorda)" : config.PublicApiUrl;
                await SafeReplyAsync("", embed: $"Publiczny adres API: `{current}`".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            if (url.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                config.PublicApiUrl = null;
                Config.Save();
                await SafeReplyAsync("", embed: "Awatary w embedach linkują do CDN Discorda.".ToEmbedMessage(EMType.Success).Build());
                return;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                await SafeReplyAsync("", embed: "Podaj pełny adres http(s) bez parametrów.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            config.PublicApiUrl = uri.ToString();
            Config.Save();

            var test = Context.User.GetEmbedAvatarUrl();
            await SafeReplyAsync("", embed: $"Publiczny adres API: `{uri}`\nTest: {test}\nJeśli ikonka obok nicku tej wiadomości się nie wyświetla, Discord nie dociera pod ten adres."
                .ToEmbedMessage(EMType.Success).WithUser(Context.User).Build());
        }

        [Command("phash", RunMode = RunMode.Async), Priority(1), RequireDevOrTester]
        [Summary("liczy dystans obrazków z załącznika lub wiadomości, na którą odpowiadasz, do znanych scamów oraz między sobą")]
        [Remarks("")]
        public async Task ComputeImageDistanceAsync()
        {
            var attachments = new List<IAttachment>();
            if (Context.Message.Reference?.MessageId.IsSpecified ?? false)
            {
                var referenced = await Context.Channel.GetMessageAsync(Context.Message.Reference.MessageId.Value);
                if (referenced != null)
                    attachments.AddRange(referenced.Attachments);
            }
            attachments.AddRange(Context.Message.Attachments);

            if (attachments.Count == 0)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} dołącz obrazek lub odpowiedz na wiadomość z obrazkiem.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var lines = new List<string> { $"Próg: **{_scamImages.MaxDistance}**, sygnatur: **{_scamImages.SignatureCount}**\n" };
            var hashed = new List<(int Index, ulong[] Hashes)>();
            int index = 0;
            foreach (var attachment in attachments.Take(4))
            {
                ++index;
                try
                {
                    using var stream = await _img.TryGetImageStreamAsync(attachment.Url);
                    if (stream == null || stream == Stream.Null)
                    {
                        lines.Add($"**{index}.** nie udało się pobrać obrazka");
                        continue;
                    }

                    var hashes = Services.ScamImages.PerceptualHash.FromStreamOrientations(stream);
                    hashed.Add((index, hashes));

                    var closest = _scamImages.FindClosest(hashes, attachment.Url);
                    var info = closest.Distance < 0 ? "brak sygnatur"
                        : $"najbliższy `{Services.ScamImages.ScamImageStore.FormatHash(closest.ClosestHash)}`, dystans **{closest.Distance}**"
                            + (closest.Distance <= _scamImages.MaxDistance ? " - **scam**" : "");

                    lines.Add($"**{index}.** `{Services.ScamImages.ScamImageStore.FormatHash(hashes[0])}` {info}");
                }
                catch (Exception ex)
                {
                    lines.Add($"**{index}.** nie udało się wczytać obrazka ({ex.Message})");
                }
            }

            if (hashed.Count > 1)
                lines.Add("");

            for (int i = 0; i < hashed.Count; i++)
            {
                for (int j = i + 1; j < hashed.Count; j++)
                {
                    var left = hashed[i].Hashes[0];
                    var right = hashed[j].Hashes;
                    var straight = Services.ScamImages.PerceptualHash.Distance(left, right[0]);
                    var rotated = right.Min(x => Services.ScamImages.PerceptualHash.Distance(left, x));
                    lines.Add($"**{hashed[i].Index} ↔ {hashed[j].Index}:** dystans **{straight}** (z obrotami: **{rotated}**)");
                }
            }

            await SafeReplyAsync("", embed: string.Join("\n", lines).TrimToLength().ToEmbedMessage(EMType.Info).Build());
        }

        [Command("ukapps"), Priority(1), RequireDev]
        [Summary("wyświetla aplikacje z kluczem x-app-key i ich uprawnienia")]
        [Remarks("")]
        public async Task ShowUserKeyAppsAsync()
        {
            var apps = Config.Get().UserKeyApps;
            if (apps.IsNullOrEmpty())
            {
                await SafeReplyAsync("", embed: "Brak aplikacji.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var counts = await db.UserApiKeys.AsQueryable().GroupBy(x => x.Application)
                    .Select(x => new { App = x.Key, Count = x.Count() }).ToListAsync();

                var list = apps.Select(x => $"**{x.Bearer}** `{MaskKey(x.Key)}` uprawnienia: `{x.Permissions}` kluczy: {counts.FirstOrDefault(c => c.App == x.Bearer)?.Count ?? 0}");
                await SafeReplyAsync("", embed: $"**Aplikacje (x-app-key):**\n\n{string.Join("\n", list)}".TrimToLength().ToEmbedMessage(EMType.Info).Build());
            }
        }

        [Command("ukapp add"), Priority(1), RequireDev]
        [Summary("dodaje aplikację (domyślnie z uprawnieniem UserKeys) lub zmienia jej klucz zachowując uprawnienia (klucz idzie na PW)")]
        [Remarks("strona")]
        public async Task AddUserKeyAppAsync([Summary("nazwa aplikacji")] string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 100)
            {
                await SafeReplyAsync("", embed: "Nazwa aplikacji musi mieć od 1 do 100 znaków.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var key = Api.UserKeyAuthenticationHandler.GenerateKey(Api.UserKeyAuthenticationHandler.AppKeyPrefix);
            try
            {
                var dm = await Context.User.CreateDMChannelWithRetryAsync();
                await dm.SendMessageWithRetryAsync("", embed: $"Klucz aplikacji **{name}** (nagłówek `x-app-key`):\n\n`{key}`\n\nZareaguj 🗑️, żeby skasować tę wiadomość.".ToEmbedMessage(EMType.Info).Build());
            }
            catch (Exception)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie można wysłać do Ciebie PW, klucz nie został zmieniony!".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var config = Config.Get();
            var existing = config.UserKeyApps?.FirstOrDefault(x => x.Bearer == name);
            var exists = existing != null;
            var apps = (config.UserKeyApps ?? new List<ApiApp>()).Where(x => x.Bearer != name).ToList();
            apps.Add(new ApiApp { Key = key, Bearer = name, Permissions = existing?.Permissions ?? ApiAppPermission.UserKeys });

            config.UserKeyApps = apps;
            Config.Save();

            var message = exists ? $"Zmieniono klucz aplikacji **{name}**, poprzedni przestał działać." : $"Dodano aplikację **{name}**.";
            await SafeReplyAsync("", embed: $"{message} Klucz poszedł na PW.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("ukapp rm"), Priority(1), RequireDev]
        [Summary("usuwa aplikację i wszystkie wygenerowane przez nią klucze użytkowników")]
        [Remarks("strona")]
        public async Task RemoveUserKeyAppAsync([Summary("nazwa aplikacji")] string name)
        {
            var config = Config.Get();
            if (!(config.UserKeyApps?.Any(x => x.Bearer == name) ?? false))
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono aplikacji **{name}**.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            config.UserKeyApps = config.UserKeyApps.Where(x => x.Bearer != name).ToList();
            Config.Save();

            using (var db = new Database.DatabaseContext(Config))
            {
                var keys = await db.UserApiKeys.AsQueryable().Where(x => x.Application == name).ToListAsync();
                db.UserApiKeys.RemoveRange(keys);
                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"Usunięto aplikację **{name}** i `{keys.Count}` kluczy użytkowników.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("ukapp perm"), Priority(1), RequireDev]
        [Summary("przełącza uprawnienie aplikacji (UserKeys - generowanie i używanie kluczy użytkowników, Info - polecenia moderatorskie i uprawnienia użytkowników, Site - wszystko co strona, także token z api/token)")]
        [Remarks("strona Info")]
        public async Task ToggleUserKeyAppPermissionAsync([Summary("nazwa aplikacji")] string name, [Summary("uprawnienie")] ApiAppPermission permission)
        {
            var app = Config.Get().UserKeyApps?.FirstOrDefault(x => x.Bearer == name);
            if (app == null)
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono aplikacji **{name}**.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (permission == ApiAppPermission.None)
            {
                await SafeReplyAsync("", embed: "Podaj konkretne uprawnienie.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            app.Permissions ^= permission;
            Config.Save();

            await SafeReplyAsync("", embed: $"Uprawnienia aplikacji **{name}**: `{app.Permissions}`".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("jwt rotate"), Priority(1), RequireDev]
        [Summary("zmienia klucz podpisu JWT - natychmiast unieważnia wszystkie tokeny stron i graczy")]
        [Remarks("")]
        public async Task RotateJwtKeyAsync()
        {
            Config.Get().Jwt.Key = Api.BotWebHost.GenerateJwtKey();
            Config.Save();

            await SafeReplyAsync("", embed: "Zmieniono klucz JWT, wszystkie wydane tokeny przestały działać.".ToEmbedMessage(EMType.Success).Build());
        }

        private static string MaskKey(string key)
            => string.IsNullOrEmpty(key) || key.Length <= 12 ? "***" : $"{key.Substring(0, 8)}…";

        [Command("apilocks"), Priority(1), RequireDev]
        [Summary("wyświetla adresy IP zablokowane w API po nieudanych próbach klucza")]
        [Remarks("")]
        public async Task ShowApiLocksAsync()
        {
            var locked = _apiGuard.GetLocked();
            if (locked.Count == 0)
            {
                await SafeReplyAsync("", embed: "Brak zablokowanych adresów.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            var list = locked.Select(x => $"`{x.Key}` jeszcze {(int)x.Left.TotalHours}h {x.Left.Minutes}m");
            await SafeReplyAsync("", embed: $"**Zablokowane adresy ({locked.Count}):**\n\n{string.Join("\n", list)}".TrimToLength().ToEmbedMessage(EMType.Info).Build());
        }

        [Command("apiunlock"), Priority(1), RequireDev]
        [Summary("zdejmuje blokadę API z adresu IP (bez adresu - ze wszystkich, razem z licznikami nieudanych prób)")]
        [Remarks("127.0.0.1")]
        public async Task UnlockApiAsync([Summary("adres IP (opcjonalne)")] string ip = null)
        {
            var removed = _apiGuard.Unlock(ip);
            if (ip != null && removed == 0)
            {
                await SafeReplyAsync("", embed: $"Adres `{ip}` nie ma blokady ani nieudanych prób.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var text = ip == null ? $"Wyczyszczono blokady i liczniki prób ({removed})." : $"Zdjęto blokadę z `{ip}`.";
            await SafeReplyAsync("", embed: text.ToEmbedMessage(EMType.Success).Build());
        }

        [Command("heartbeat"), Priority(1), RequireDev]
        [Summary("wyświetla konfigurację i stan heartbeatu (bot wysyła swój stan na stronę)")]
        [Remarks("")]
        public async Task ShowHeartbeatAsync()
        {
            var cfg = Config.Get().Heartbeat;
            var enabled = !string.IsNullOrWhiteSpace(cfg?.Url);
            var lastSuccess = _heartbeat.LastSuccess;

            var info = $"**Heartbeat:** `{(enabled ? "włączony" : "wyłączony")}`\n"
                + $"**URL:** `{(enabled ? cfg.Url : "-")}`\n"
                + $"**Sekret:** `{(string.IsNullOrEmpty(cfg?.Secret) ? "brak" : MaskKey(cfg.Secret))}`\n"
                + $"**Co ile:** `{Services.Heartbeat.Interval.TotalSeconds} s` (do 3 prób po 5 s)\n"
                + $"**Ostatnio wysłany:** {(lastSuccess.HasValue ? $"<t:{new DateTimeOffset(lastSuccess.Value).ToUnixTimeSeconds()}:R>" : "`jeszcze nie`")}"
                + (_heartbeat.LastError != null ? $"\n**Ostatni błąd:** `{_heartbeat.LastError}`" : "");

            await SafeReplyAsync("", embed: info.TrimToLength().ToEmbedMessage(_heartbeat.Failing ? EMType.Warning : EMType.Info).Build());
        }

        [Command("heartbeat url"), Priority(2), RequireDev]
        [Summary("ustawia adres, na który bot wysyła swój stan (off - wyłącza)")]
        [Remarks("https://sanakan.pl/alive/")]
        public async Task SetHeartbeatUrlAsync([Summary("adres albo off")] string url)
        {
            var config = Config.Get();
            config.Heartbeat ??= new HeartbeatConfig();

            if (url.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                config.Heartbeat.Url = null;
                Config.Save();
                await SafeReplyAsync("", embed: "Heartbeat wyłączony.".ToEmbedMessage(EMType.Success).Build());
                return;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                await SafeReplyAsync("", embed: "Podaj pełny adres http(s).".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            config.Heartbeat.Url = uri.ToString();
            Config.Save();

            var hint = uri.AbsolutePath.EndsWith("/") ? "" : "\nUwaga: adres bez `/` na końcu - przekierowanie zamieni POST na GET.";
            await SafeReplyAsync("", embed: $"Heartbeat wysyła na `{uri}`.{hint}".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("heartbeat secret"), Priority(2), RequireDev]
        [Summary("ustawia sekret heartbeatu; bez wartości generuje nowy i wysyła go na PW")]
        [Remarks("")]
        public async Task SetHeartbeatSecretAsync([Summary("sekret (opcjonalnie)")] string secret = null)
        {
            var generated = string.IsNullOrWhiteSpace(secret);
            if (generated)
            {
                secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                try
                {
                    var dm = await Context.User.CreateDMChannelWithRetryAsync();
                    await dm.SendMessageWithRetryAsync("", embed: $"Sekret heartbeatu (`BOT_HEARTBEAT_SECRET` w `inc/config.php` strony):\n\n`{secret}`\n\nZareaguj 🗑️, żeby skasować tę wiadomość.".ToEmbedMessage(EMType.Info).Build());
                }
                catch (Exception)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie można wysłać do Ciebie PW, sekret nie został zmieniony!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
            }
            else
            {
                DeletedLog.Skip(Context.Message.Id);
                try { await Context.Message.DeleteAsync(); } catch (Exception) { }
            }

            var config = Config.Get();
            config.Heartbeat ??= new HeartbeatConfig();
            config.Heartbeat.Secret = secret;
            Config.Save();

            await SafeReplyAsync("", embed: (generated ? "Ustawiono nowy sekret heartbeatu, poszedł na PW." : "Ustawiono sekret heartbeatu.").ToEmbedMessage(EMType.Success).Build());
        }

        [Command("heartbeat test", RunMode = RunMode.Async), Priority(2), RequireDev]
        [Summary("wysyła stan bota od razu i pokazuje wynik")]
        [Remarks("")]
        public async Task TestHeartbeatAsync()
        {
            if (string.IsNullOrWhiteSpace(Config.Get().Heartbeat?.Url))
            {
                await SafeReplyAsync("", embed: "Heartbeat jest wyłączony, ustaw adres: `dev heartbeat url`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var ok = await _heartbeat.SendAsync();
            await SafeReplyAsync("", embed: (ok ? "Wysłano." : $"Nie udało się: `{_heartbeat.LastError}`").ToEmbedMessage(ok ? EMType.Success : EMType.Error).Build());
        }

        [Command("ingest"), Priority(1), RequireDev]
        [Summary("wyświetla konfigurację i stan przekazywania wiadomości z wybranych kanałów na Shinden")]
        [Remarks("")]
        public async Task ShowIngestAsync()
        {
            var cfg = Config.Get().Ingest;
            var lastSuccess = _ingest.LastSuccess;
            var channels = cfg?.Channels?.Count > 0
                ? string.Join(", ", cfg.Channels.Select(x => Context.Client.GetChannel(x) is SocketGuildChannel ch ? $"`#{ch.Name}` ({ch.Guild.Name})" : $"`{x}` (nie znaleziono)"))
                : "`brak`";

            var info = $"**Ingest:** `{(_ingest.Enabled ? "włączony" : "wyłączony")}`\n"
                + $"**URL:** `{(string.IsNullOrWhiteSpace(cfg?.Url) ? "-" : cfg.Url)}`\n"
                + $"**Sekret:** `{(string.IsNullOrEmpty(cfg?.Secret) ? "brak" : MaskKey(cfg.Secret))}`\n"
                + $"**Kanały:** {channels}\n"
                + $"**W kolejce:** `{_ingest.Queued}`\n"
                + $"**Ostatnio wysłane:** {(lastSuccess.HasValue ? $"<t:{new DateTimeOffset(lastSuccess.Value).ToUnixTimeSeconds()}:R>" : "`jeszcze nie`")}"
                + (_ingest.LastError != null ? $"\n**Ostatni błąd:** `{_ingest.LastError}`" : "");

            await SafeReplyAsync("", embed: info.TrimToLength().ToEmbedMessage(_ingest.Failing ? EMType.Warning : EMType.Info).Build());
        }

        [Command("ingest url"), Priority(2), RequireDev]
        [Summary("ustawia adres, na który bot przekazuje wiadomości (off - wyłącza)")]
        [Remarks("https://shinden.pl/gosana/ingest/discord")]
        public async Task SetIngestUrlAsync([Summary("adres albo off")] string url)
        {
            var config = Config.Get();
            config.Ingest ??= new IngestConfig();

            if (url.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                config.Ingest.Url = null;
                Config.Save();
                await SafeReplyAsync("", embed: "Ingest wyłączony.".ToEmbedMessage(EMType.Success).Build());
                return;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                await SafeReplyAsync("", embed: "Podaj pełny adres http(s).".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            config.Ingest.Url = uri.ToString();
            Config.Save();

            await SafeReplyAsync("", embed: $"Ingest wysyła na `{uri}`.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("ingest secret"), Priority(2), RequireDev]
        [Summary("ustawia sekret do podpisywania wiadomości; bez wartości generuje nowy i wysyła go na PW")]
        [Remarks("")]
        public async Task SetIngestSecretAsync([Summary("sekret (opcjonalnie, min. 48 znaków)")] string secret = null)
        {
            var generated = string.IsNullOrWhiteSpace(secret);
            if (generated)
            {
                secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                try
                {
                    var dm = await Context.User.CreateDMChannelWithRetryAsync();
                    await dm.SendMessageWithRetryAsync("", embed: $"Sekret ingestu (przekaż go Shindenowi prywatnie, poza Discordem):\n\n`{secret}`\n\nZareaguj 🗑️, żeby skasować tę wiadomość.".ToEmbedMessage(EMType.Info).Build());
                }
                catch (Exception)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie można wysłać do Ciebie PW, sekret nie został zmieniony!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
            }
            else
            {
                DeletedLog.Skip(Context.Message.Id);
                try { await Context.Message.DeleteAsync(); } catch (Exception) { }

                if (secret.Length < 48)
                {
                    await SafeReplyAsync("", embed: "Sekret musi mieć co najmniej 48 znaków.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
            }

            var config = Config.Get();
            config.Ingest ??= new IngestConfig();
            config.Ingest.Secret = secret;
            Config.Save();

            await SafeReplyAsync("", embed: (generated ? "Ustawiono nowy sekret ingestu, poszedł na PW." : "Ustawiono sekret ingestu.").ToEmbedMessage(EMType.Success).Build());
        }

        [Command("ingest ch", RunMode = RunMode.Async), Priority(2), RequireDev]
        [Summary("dodaje lub usuwa kanał (bieżący albo podany) z listy przekazywanych na Shinden")]
        [Remarks("1565336313962565713")]
        public async Task ToggleIngestChannelAsync([Summary("id kanału (opcjonalnie)")] ulong channelId = 0)
        {
            var id = channelId == 0 ? Context.Channel.Id : channelId;
            var config = Config.Get();
            config.Ingest ??= new IngestConfig();
            var channels = config.Ingest.Channels ?? new List<ulong>();

            // the list is replaced, not mutated, because the message handler reads it concurrently
            if (channels.Contains(id))
            {
                config.Ingest.Channels = channels.Where(x => x != id).ToList();
                Config.Save();
                await SafeReplyAsync("", embed: $"Usunięto kanał `{id}` z ingestu.".ToEmbedMessage(EMType.Success).Build());
                return;
            }

            if (Context.Client.GetChannel(id) is not SocketTextChannel channel || channel is SocketThreadChannel)
            {
                await SafeReplyAsync("", embed: "Nie znaleziono kanału tekstowego o tym id (wątki nie są obsługiwane).".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            config.Ingest.Channels = channels.Append(id).ToList();
            Config.Save();

            if (!_ingest.Enabled)
            {
                await SafeReplyAsync("", embed: $"Dodano `#{channel.Name}` do ingestu. Ingest jest wyłączony - ustaw `dev ingest url` i `dev ingest secret`.".ToEmbedMessage(EMType.Warning).Build());
                return;
            }

            var queued = await _ingest.BackfillAsync(id);
            await SafeReplyAsync("", embed: $"Dodano `#{channel.Name}` do ingestu, w kolejce {queued} ostatnich wiadomości.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("ingest resend", RunMode = RunMode.Async), Priority(2), RequireDev]
        [Summary("wysyła ponownie ostatnie wiadomości ze wszystkich kanałów ingestu")]
        [Remarks("")]
        public async Task ResendIngestAsync()
        {
            if (!_ingest.Enabled)
            {
                await SafeReplyAsync("", embed: "Ingest jest wyłączony, ustaw `dev ingest url` i `dev ingest secret`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var queued = await _ingest.BackfillAllAsync();
            await SafeReplyAsync("", embed: $"W kolejce {queued} wiadomości, wynik w `dev ingest`.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("force clean", RunMode = RunMode.Async), Priority(1), RequireDev]
        [Summary("wymusza czyszczenie obrazków kart")]
        [Remarks("30")]
        public async Task ForceCardsCleanAsync([Summary("jak stare obrazki wyczyścić (dni)")]uint dayCount)
        {
            await SafeReplyAsync("", embed: $"Rozpoczęto czyszczenie!".ToEmbedMessage(EMType.Success).Build());
            var raport = _waifu.CleanCards((int)dayCount);

            using var stream = new MemoryStream();
            using var writer = new StreamWriter(stream, leaveOpen: true);
            writer.Write(string.Join("\n", raport));
            writer.Flush();
            stream.Position = 0;

            await Context.Channel.SendFileWithRetryAsync(stream, "tldr.txt");
        }

        [Command("exchanges import", RunMode = RunMode.Async), Priority(1), RequireDev]
        [Summary("odtwarza historię wymian z wiadomości bota na kanale wymian (pomija już znane, można powtarzać lub wznowić od id wiadomości)")]
        [Remarks("#wymiany 1234567890")]
        public async Task ImportExchangesAsync([Summary("kanał wymian")] ITextChannel channel, [Summary("id wiadomości, przed którą zacząć (wznowienie)")] ulong before = 0)
        {
            // two imports at once could both add the same player's name
            if (!await _exchangeImport.WaitAsync(0))
            {
                await SafeReplyAsync("", embed: "Import wymian już trwa, uruchom kolejny kanał po jego zakończeniu.".ToEmbedMessage(EMType.Error).Build());
                return;
            }
            try
            {
                await RunExchangeImportAsync(channel, before);
            }
            finally
            {
                _exchangeImport.Release();
            }
        }

        private static readonly SemaphoreSlim _exchangeImport = new SemaphoreSlim(1, 1);

        private async Task RunExchangeImportAsync(ITextChannel channel, ulong before)
        {
            var msg = await SafeReplyAsync("", embed: $"Przeglądam {channel.Mention}...".ToEmbedMessage(EMType.Info).Build());

            var status = new System.Runtime.CompilerServices.StrongBox<string>();
            using var done = new CancellationTokenSource();
            var updates = Task.Run(async () =>
            {
                string shown = null;
                while (msg != null)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(5), done.Token); }
                    catch (OperationCanceledException) { return; }

                    var now = Volatile.Read(ref status.Value);
                    if (now == null || now == shown) continue;
                    shown = now;
                    try { await msg.ModifyAsync(x => x.Embed = now.ToEmbedMessage(EMType.Info).Build()); }
                    catch (Exception ex) { Logger?.LogError($"Cmd: exchanges import progress: {ex.Message}"); }
                }
            });

            string report;
            var progress = new ExchangeImport.Result();
            try
            {
                var result = await ExchangeImport.ImportAsync(() => new Database.DatabaseContext(Config),
                    async from => (from == null ? await channel.GetMessagesAsync(100).FlattenAsync()
                        : await channel.GetMessagesAsync(from.Value, Direction.Before, 100).FlattenAsync()).ToList(),
                    Context.Client.CurrentUser.Id, before == 0 ? null : before,
                    x => { progress = x; Volatile.Write(ref status.Value, ExchangeImport.Describe(x, false)); });
                report = ExchangeImport.Describe(result, true);
                Logger?.Log($"Cmd: {report}");
            }
            catch (Exception ex)
            {
                report = $"{ExchangeImport.Describe(progress, false)}\nPrzerwano: {ex.Message}. Wznów od tej wiadomości.";
                Logger?.LogError($"Cmd: exchanges import: {ex}");
            }
            finally
            {
                done.Cancel();
                await updates;
            }

            if (msg != null)
                await msg.ModifyAsync(x => x.Embed = report.ToEmbedMessage(EMType.Success).Build());
            else
                await SafeReplyAsync("", embed: report.ToEmbedMessage(EMType.Success).Build());
        }

        [Command("orphans", RunMode = RunMode.Async), Priority(1), RequireDev]
        [Summary("liczy obrazki kart i profili, których karty lub gracza nie ma już w bazie (niczego nie usuwa)")]
        [Remarks("7")]
        public async Task CountOrphanFilesAsync([Summary("pomija pliki młodsze niż tyle dni")]uint days = 7)
        {
            var msg = await SafeReplyAsync("", embed: "Wczytuję karty i graczy z bazy...".ToEmbedMessage(EMType.Info).Build());

            // the message shows the progress, edited every few seconds to stay within Discord's limits
            var status = new System.Runtime.CompilerServices.StrongBox<string>();
            using var done = new CancellationTokenSource();
            var updates = Task.Run(async () =>
            {
                string shown = null;
                while (msg != null)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(3), done.Token); }
                    catch (OperationCanceledException) { return; }

                    var now = Volatile.Read(ref status.Value);
                    if (now == null || now == shown) continue;
                    shown = now;
                    try { await msg.ModifyAsync(x => x.Embed = now.ToEmbedMessage(EMType.Info).Build()); }
                    catch (Exception ex) { Logger?.LogError($"Cmd: orphans progress: {ex.Message}"); }
                }
            });

            List<OrphanFiles.Result> results;
            try
            {
                results = await OrphanFiles.ScanAsync(() => new Database.DatabaseContext(Config), _time.Now().ToUniversalTime().AddDays(-days),
                    progress: (name, files) => Volatile.Write(ref status.Value, $"Liczę **{name}**: przejrzano {files} plików..."));
            }
            finally
            {
                done.Cancel();
                await updates;
            }

            var report = OrphanFiles.Describe(results, (int)days).ToEmbedMessage(EMType.Info).Build();
            if (msg != null)
                await msg.ModifyAsync(x => x.Embed = report);
            else
                await SafeReplyAsync("", embed: report);
        }

        [Command("profile migrate", RunMode = RunMode.Async), Priority(1), RequireDev]
        [Summary("przenosi stare profile na profil z warstw, z ich obrazkami i odblokowaniami (tylko brakujące, można powtarzać)")]
        [Remarks("")]
        public async Task MigrateProfilesAsync()
        {
            var msg = await SafeReplyAsync("", embed: "Szukam starych profili do przeniesienia...".ToEmbedMessage(EMType.Info).Build());
            var store = new Services.Profiles.ProfileStore(_img, _time);
            var last = DateTime.MinValue;

            var report = await store.MigrateAllAsync(() => new Database.DatabaseContext(Config), (done, all) =>
            {
                // Discord takes a few edits a minute
                if (msg == null || DateTime.UtcNow - last < TimeSpan.FromSeconds(5))
                    return;
                last = DateTime.UtcNow;
                _ = msg.ModifyAsync(x => x.Embed = $"Przeniesiono {done} z {all} profili...".ToEmbedMessage(EMType.Info).Build());
            });

            var text = $"Przeniesione profile: **{report.Converted}** z {report.Candidates}." + (report.Failed > 0 ? $"\nNie udało się: **{report.Failed}** (można uruchomić ponownie)." : "");
            var embed = text.ToEmbedMessage(report.Failed > 0 ? EMType.Warning : EMType.Success).Build();
            if (msg != null)
                await msg.ModifyAsync(x => x.Embed = embed);
            else
                await SafeReplyAsync("", embed: embed);
        }

        [Command("lvlbadge", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("generuje przykładowy obrazek otrzymania poziomu")]
        [Remarks("2150 \"Krótki nick\"")]
        public async Task GenerateLevelUpBadgeAsync([Summary("poziom(opcjonalne)")]long level = 2154, [Summary("nick(opcjonalne)")]string nickname = null,
            [Summary("użytkownik(opcjonalne)")]SocketGuildUser user = null)
        {
            var usr = user ?? Context.User as SocketGuildUser;
            if (usr == null) return;

            Discord.Color? highlight;
            using (var db = new Database.DatabaseContext(Config))
            {
                highlight = ExperienceManager.GetLevelRoleColor(await db.GetCachedGuildFullConfigAsync(Context.Guild.Id), Context.Guild, level);
            }

            using (var badge = await _img.GetLevelUpBadgeAsync(nickname ?? "Very very long nickname of trolly user",
                level, usr.GetUserOrDefaultAvatarUrl(), usr.Roles.OrderByDescending(x => x.Position).First().Colors.PrimaryColor, highlight))
            {
                using (var badgeStream = badge.ToWebpStream())
                {
                    await Context.Channel.SendFileWithRetryAsync(badgeStream, $"{usr.Id}.webp");
                }
            }
        }

        [Command("ile", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("generuje wszystkie warianty obrazka statystyk ze strony")]
        [Remarks("")]
        public async Task GenerateSiteStatisticVariantsAsync([Summary("użytkownik(opcjonalne)")]SocketGuildUser user = null)
        {
            var usr = user ?? Context.User as SocketGuildUser;
            if (usr == null) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var botUser = await db.GetCachedNoGameDeckUserAsync(usr.Id);
                if (botUser == null || botUser.Shinden == 0)
                {
                    await SafeReplyAsync("", embed: "Ta osoba nie połączyła konta bota z kontem na stronie.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                List<(string Name, Stream Image)> images = null;
                try
                {
                    images = await _shinden.GetSiteStatisticVariantsAsync(botUser.Shinden, usr);
                    await Context.Channel.SendFilesAsync(images.Select(x => new FileAttachment(x.Image, $"ile-{x.Name}.webp")));
                }
                catch (Exception ex)
                {
                    await SafeReplyAsync("", embed: $"Brak połączenia z Shindenem! ({ex.Message})".ToEmbedMessage(EMType.Error).Build());
                }
                finally
                {
                    images?.ForEach(x => x.Image.Dispose());
                }
            }
        }

        [Command("restest", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("generuje obrazek karty z danym poziomem restartów")]
        [Remarks("423")]
        public async Task GenerateCardImageWithRestartsAsync([Summary("liczba restartów")]int count)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserAndDontTrackAsync(Context.User.Id);
                var card = botuser.GameDeck.Cards.FirstOrDefault();
                if (card == null) return;

                card.RestartCnt = count;
                card.Rarity = Rarity.SSS;
                card.StarStyle = StarStyle.Full;

                using (var img = await _img.GetWaifuCardAsync(card))
                {
                    using (var cardImage = img.ToWebpStream())
                    {
                        await Context.Channel.SendFileWithRetryAsync(cardImage, "test.webp");
                    }
                }
            }
        }

        [Command("devr", RunMode = RunMode.Async), RequireDev]
        [Summary("przyznaje lub odbiera rolę developera")]
        [Remarks("")]
        public async Task ToggleDeveloperRoleAsync()
        {
            var user = Context.User as SocketGuildUser;
            if (user == null) return;

            var devr = Context.Guild.Roles.FirstOrDefault(x => x.Name == "Developer");
            if (devr == null) return;

            if (user.Roles.Contains(devr))
            {
                await user.RemoveRoleAsync(devr);
                await SafeReplyAsync("", embed: $"{user.Mention} stracił rolę deva.".ToEmbedMessage(EMType.Success).Build());
            }
            else
            {
                await user.AddRoleAsync(devr);
                await SafeReplyAsync("", embed: $"{user.Mention} otrzymał rolę deva.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("gitem"), Priority(1), RequireDev]
        [Summary("generuje przedmiot i daje go użytkownikowi")]
        [Remarks("Sniku 2 1")]
        public async Task GenerateItemAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("przedmiot")]ItemType itemType, [Summary("liczba przedmiotów")]uint count = 1,
            [Summary("jakość przedmiotu")]Quality quality = Quality.Broken)
        {
            var item = itemType.ToItem(count, quality);
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateAsync(user.Id, _time);
                botuser.GameDeck.AddItem(item);

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                string cnt = (count > 1) ? $" x{count}" : "";
                await SafeReplyAsync("", embed: $"{user.Mention} otrzymał _{item.Name}_{cnt}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        public const uint MaxGivenPacks = 100;

        [Command("gpack", RunMode = RunMode.Async), Priority(1), RequireDev]
        [Summary("daje użytkownikowi pakiety kart: zwykły (2 karty), duży (20 kart), sezon (2 karty, klucz sezonu, niepodanie - bieżący) albo tytuł (2 niewymienialne karty, id tytułu na shinden)")]
        [Remarks("Sniku tytuł 3 1")]
        public async Task GiveBoosterPacksAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("rodzaj pakietu (zwykły/duży/sezon/tytuł)")]string type,
            [Summary("liczba pakietów")]uint count = 1, [Summary("klucz sezonu lub id tytułu")]string source = null)
        {
            async Task ErrorAsync(string text) => await SafeReplyAsync("", embed: text.ToEmbedMessage(EMType.Error).Build());

            var itemType = ParseGivenPackType(type);
            if (itemType == null)
            {
                await ErrorAsync($"Nieznany rodzaj pakietu `{type}`, dostępne: zwykły, duży, sezon, tytuł.");
                return;
            }

            if (count < 1 || count > MaxGivenPacks)
            {
                await ErrorAsync($"Liczba pakietów musi być od 1 do {MaxGivenPacks}.");
                return;
            }

            ulong titleId = 0;
            string season = null;
            string nameSuffix = "";
            switch (itemType.Value)
            {
                case ItemType.SeasonBoosterPack:
                {
                    Services.Cache.SeasonSnapshot snapshot;
                    if (string.IsNullOrWhiteSpace(source))
                    {
                        snapshot = await _shinden.GetCurrentSeasonAsync();
                        if (snapshot == null)
                        {
                            await ErrorAsync($"Nie udało się pobrać bieżącego sezonu z shindena: `{_shinden.Seasons.LastError ?? "brak danych"}`.");
                            return;
                        }
                    }
                    else
                    {
                        if (!Services.Cache.SeasonSnapshot.TryParseKey(source, out _, out _))
                        {
                            await ErrorAsync($"Niepoprawny klucz sezonu `{source}`, np. `2026-fall`.");
                            return;
                        }

                        var result = await _shinden.GetSeasonAsync(source);
                        if (result.Season == null)
                        {
                            await ErrorAsync(SeasonError(source, result));
                            return;
                        }
                        snapshot = result.Season;
                    }

                    if (snapshot.Characters.Count == 0)
                    {
                        await ErrorAsync($"Sezon `{snapshot.Key}` nie ma postaci.");
                        return;
                    }

                    season = snapshot.Key;
                    nameSuffix = $" ({snapshot.Name()})";
                    break;
                }

                case ItemType.RandomTitleBoosterPackSingleE:
                {
                    if (!ulong.TryParse(source, out titleId) || titleId == 0)
                    {
                        await ErrorAsync("Podaj id tytułu na shindenie.");
                        return;
                    }

                    var (info, notFound) = await _shinden.GetInfoFromTitleWithStatusAsync(titleId);
                    if (info == null)
                    {
                        await ErrorAsync(notFound ? $"Shinden nie ma tytułu o id `{titleId}`." : $"Nie udało się pobrać tytułu `{titleId}` z shindena.");
                        return;
                    }

                    var (characters, _) = await _shinden.GetCharactersFromTitleWithStatusAsync(titleId);
                    if (characters == null)
                    {
                        await ErrorAsync($"Nie udało się pobrać postaci tytułu `{titleId}` z shindena.");
                        return;
                    }

                    if (!characters.Any(x => x.CharacterId > 0))
                    {
                        await ErrorAsync($"Tytuł _{info.Title}_ nie ma postaci.");
                        return;
                    }

                    nameSuffix = $" ({info.Title})";
                    break;
                }

                default:
                    if (!string.IsNullOrWhiteSpace(source))
                    {
                        await ErrorAsync("Klucz sezonu albo id tytułu podaje się tylko przy pakiecie z sezonu lub tytułu.");
                        return;
                    }
                    break;
            }

            var sample = CreateGivenPack(itemType.Value, titleId, season, nameSuffix);
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                for (int i = 0; i < count; i++)
                {
                    var pack = CreateGivenPack(itemType.Value, titleId, season, nameSuffix);
                    pack.GameDeck = botuser.GameDeck;
                    db.BoosterPacks.Add(pack);
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });
            }

            string cnt = (count > 1) ? $" x{count}" : "";
            await SafeReplyAsync("", embed: $"{user.Mention} otrzymał _{sample.Name}_{cnt}.\nKart w pakiecie: {sample.CardCnt}, łącznie: {sample.CardCnt * count}."
                .ToEmbedMessage(EMType.Success).Build());
        }

        public static ItemType? ParseGivenPackType(string type)
        {
            switch (type?.ToLowerInvariant())
            {
                case "zwykły": case "zwykly":
                    return ItemType.RandomBoosterPackSingleE;
                case "duży": case "duzy":
                    return ItemType.BigRandomBoosterPackE;
                case "sezon": case "sezonowy":
                    return ItemType.SeasonBoosterPack;
                case "tytuł": case "tytul":
                    return ItemType.RandomTitleBoosterPackSingleE;
                default:
                    return null;
            }
        }

        public static BoosterPack CreateGivenPack(ItemType type, ulong titleId, string season, string nameSuffix)
        {
            var pack = type.ToBoosterPack();
            pack.Title = titleId;
            pack.Season = season;
            pack.Name += nameSuffix;
            pack.CardSourceFromPack = CardSource.GodIntervention;
            return pack;
        }

        [Command("ritem"), Priority(1), RequireDev]
        [Summary("odejmuje od użytkownika x sztuk przedmiotu")]
        [Remarks("Sniku 2 1")]
        public async Task RemoveItemAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("przedmiot")]ItemType itemType, [Summary("liczba przedmiotów")]uint count = 1,
            [Summary("jakość przedmiotu")]Quality quality = Quality.Broken)
        {
            var item = itemType.ToItem(count, quality);
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateAsync(user.Id, _time);
                if (botuser.GameDeck.RemoveItem(item, 1, false))
                {
                    await db.SaveChangesAsync();

                    string cnt = (count > 1) ? $" x{count}" : "";
                    await SafeReplyAsync("", embed: $"{user.Mention} stracił _{item.Name}_{cnt}.".ToEmbedMessage(EMType.Success).Build());

                    QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });
                    return;
                }
                await SafeReplyAsync("", embed: $"{user.Mention} nie posiada _{item.Name}_.".ToEmbedMessage(EMType.Error).Build());
            }
        }

        [Command("gcard"), Priority(1), RequireDev]
        [Summary("generuje kartę i daje ją użytkownikowi")]
        [Remarks("Sniku 54861")]
        public async Task GenerateCardAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("id postaci na shinden (niepodanie - losowo)")]ulong id = 0,
            [Summary("ranga karty (niepodanie - losowo)")]Rarity rarity = Rarity.E, [Summary("jakość karty (nadpisuje rangę)")]Quality quality = Quality.Broken)
        {
            Card card;
            if (id == 0)
            {
                var chart = await _waifu.GetRandomCharacterAsync(CharacterPoolType.All);
                card = (rarity == Rarity.E && quality == Quality.Broken) ? _waifu.GenerateNewCard(user, chart.CharInfo) : _waifu.GenerateNewCard(user, chart.CharInfo, rarity, quality);
            }
            else
            {
                var character = (await _shClient.GetCharacterInfoAsync(id)).Body;
                card = (rarity == Rarity.E && quality == Quality.Broken) ? _waifu.GenerateNewCard(user, character) : _waifu.GenerateNewCard(user, character, rarity, quality);
            }

            card.Source = CardSource.GodIntervention;
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateAsync(user.Id, _time);
                botuser.GameDeck.Cards.Add(card);

                await botuser.GameDeck.RemoveCharacterFromWishListAsync(card.Character, db);

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} otrzymał {card.GetString(false, false, true)}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("gfcard"), Priority(1), RequireDev]
        [Summary("generuje kartę nowej, wymyślonej postaci z własnym id i daje ją użytkownikowi")]
        [Remarks("Sniku \"Imię Nazwisko\" \"Tytuł\"")]
        public async Task GenerateFakeCardAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("nazwa")]string name, [Summary("tytuł")]string title)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var last = await db.Cards.AsQueryable().Where(x => x.Character > CustomCharacters.IdStart).MaxAsync(x => (ulong?)x.Character);
                await GiveFakeCardAsync(db, user, name, title, (last ?? CustomCharacters.IdStart) + 1);
            }
        }

        [Command("gfcard"), Priority(1), RequireDev]
        [Summary("generuje kolejną kartę istniejącej wymyślonej postaci i daje ją użytkownikowi")]
        [Remarks("Sniku 1000000001")]
        public async Task GenerateFakeCardAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("id wymyślonej postaci")]ulong characterId)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var existing = CustomCharacters.IsCustom(characterId)
                    ? await db.Cards.AsQueryable().AsNoTracking().Where(x => x.Character == characterId).Select(x => new { x.Name, x.Title }).FirstOrDefaultAsync()
                    : null;

                if (existing == null)
                {
                    await SafeReplyAsync("", embed: $"Nie ma wymyślonej postaci o id {characterId}. Takie postacie mają id powyżej {CustomCharacters.IdStart}.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await GiveFakeCardAsync(db, user, existing.Name, existing.Title, characterId);
            }
        }

        private async Task GiveFakeCardAsync(Database.DatabaseContext db, SocketGuildUser user, string name, string title, ulong characterId)
        {
            {
                var botuser = await db.GetUserOrCreateAsync(user.Id, _time);

                var card = _waifu.GenerateNewCard(user, name, title, characterId);
                card.Source = CardSource.GodIntervention;
                card.Unique = true;

                botuser.GameDeck.Cards.Add(card);

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} otrzymał {card.GetString(false, false, true)} (postać {characterId}).".ToEmbedMessage(EMType.Success).Build());
            }
        }

        public const int MaxGeneratedCards = 1000;

        [Command("gcards", RunMode = RunMode.Async), Priority(1), RequireDev]
        [Summary("generuje karty jak z dużych pakietów i daje je użytkownikowi o podanym id (1 - bot), kart nie wyświetla")]
        [Remarks("1 100")]
        public async Task GenerateCardsAsync([Summary("id użytkownika (1 - bot)")]ulong id, [Summary("liczba kart")]int count)
        {
            if (count < 1 || count > MaxGeneratedCards)
            {
                await SafeReplyAsync("", embed: $"Liczba kart musi być od 1 do {MaxGeneratedCards}.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                if (!await db.Users.AsQueryable().AnyAsync(x => x.Id == id))
                {
                    await SafeReplyAsync("", embed: $"Nie ma użytkownika o id {id}.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
            }

            var made = await GenerateCardsForAsync(id, count, CardSource.GodIntervention);
            var who = id == AccountMove.BotAccount ? "bota" : $"<@{id}>";
            await SafeReplyAsync("", embed: (made < count
                ? $"Wygenerowano {made} z {Polish.Count(count, "karty", "kart", "kart")} dla {who}, brak połączenia z Shindenem."
                : $"Wygenerowano {Polish.Count(made, "kartę", "karty", "kart")} dla {who}.")
                .ToEmbedMessage(made < count ? EMType.Error : EMType.Success).Build());
        }

        // drawn as if from big packs; the deck's cards are not loaded, the bot holds tens of thousands of them
        internal async Task<int> GenerateCardsForAsync(ulong userId, int count, CardSource source)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var user = await db.GetUserOrCreateSimpleAsync(userId, _time);
                var cards = new List<Card>();
                while (cards.Count < count)
                {
                    var pack = ItemType.BigRandomBoosterPackE.ToBoosterPack();
                    pack.CardCnt = Math.Min(pack.CardCnt, count - cards.Count);
                    pack.CardSourceFromPack = source;

                    var drawn = await _waifu.OpenBoosterPackAsync(null, pack, user.PoolType);
                    cards.AddRange(drawn);
                    if (drawn.Count < pack.CardCnt)
                        break;
                }

                var characterIds = cards.Select(x => x.Character).Distinct().ToList();
                var wishlistCounts = await db.WishlistCountData.AsQueryable().AsNoTracking().Where(x => characterIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id);
                foreach (var card in cards)
                {
                    if (wishlistCounts.TryGetValue(card.Character, out var wwc))
                    {
                        card.WhoWantsCount = wwc.Count;
                        card.AWhoWantsCount = wwc.ACount;
                    }

                    await user.GameDeck.RemoveCharacterFromWishListAsync(card.Character, db);
                    card.Affection += user.GameDeck.AffectionFromKarma();
                    card.GameDeck = user.GameDeck;
                    db.Cards.Add(card);
                }

                await db.SaveChangesAsync();
                QueryCache.ExpireTag(new string[] { CacheTags.User(userId) });
                return cards.Count;
            }
        }

        [Command("rózgi", RunMode = RunMode.Async), Priority(1), RequireDev]
        [Alias("rozgi")]
        [Summary("wypisuje czekające zgłoszenia wymyślonych postaci z magicznej rózgi")]
        [Remarks("")]
        public async Task ShowCharacterRequestsAsync()
        {
            List<CharacterRequest> requests;
            using (var db = new Database.DatabaseContext(Config))
            {
                requests = await CharacterRequests.ListPendingAsync(db);
            }

            if (requests.Count == 0)
            {
                await SafeReplyAsync("", embed: "Nie ma czekających zgłoszeń.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            var rows = requests.Select(x => $"{CharacterRequests.Describe(x)} od <@{x.UserId}>")
                .Prepend($"Przyjęcie: `{Config.Get().Prefix}dev rózga ok numer [id wymyślonej postaci]`, odrzucenie: `{Config.Get().Prefix}dev rózga odrzuć numer [powód]`");
            await _helper.SendEmbedsOnDMAsync(Context.User, _helper.BuildEmbedsFormTextRows(rows));
            await SafeReplyAsync("", embed: $"{Context.User.Mention} lista {requests.Count} zgłoszeń jest na PW.".ToEmbedMessage(EMType.Info).Build());
        }

        [Command("rózga ok", RunMode = RunMode.Async), Priority(2), RequireDev]
        [Alias("rozga ok")]
        [Summary("przyjmuje zgłoszenie postaci z magicznej rózgi i daje graczowi kartę (id istniejącej wymyślonej postaci dokłada kartę do niej zamiast tworzyć nową)")]
        [Remarks("12")]
        public async Task AcceptCharacterRequestAsync([Summary("numer zgłoszenia")] ulong id, [Summary("id istniejącej wymyślonej postaci (opcjonalne)")] ulong characterId = 0)
            => await DecideCharacterRequestAsync(id, db => CharacterRequests.AcceptAsync(db, _waifu, _time.Now(), id, Context.User.Id, characterId));

        [Command("rózga odrzuć", RunMode = RunMode.Async), Priority(2), RequireDev]
        [Alias("rozga odrzuc", "rózga odrzuc", "rozga odrzuć")]
        [Summary("odrzuca zgłoszenie postaci z magicznej rózgi, rózga wraca do gracza")]
        [Remarks("12 brak informacji o postaci")]
        public async Task RejectCharacterRequestAsync([Summary("numer zgłoszenia")] ulong id, [Summary("powód (opcjonalny)"), Remainder] string reason = null)
            => await DecideCharacterRequestAsync(id, db => CharacterRequests.RejectAsync(db, _time.Now(), id, Context.User.Id, reason));

        // the decision runs in the queue of the player who made the request
        private async Task DecideCharacterRequestAsync(ulong id, Func<Database.DatabaseContext, Task<CharacterRequests.Result>> decide)
        {
            CharacterRequest found;
            using (var db = new Database.DatabaseContext(Config))
            {
                found = await CharacterRequests.FindAsync(db, id);
            }

            if (found == null)
            {
                await SafeReplyAsync("", embed: CharacterRequests.ErrorText(CharacterRequests.RequestError.NotFound).ToEmbedMessage(EMType.Error).Build());
                return;
            }

            CharacterRequests.Result result = null;
            var outcome = await CharacterRequests.RunAsPlayerAsync(_executor, $"rózga #{id}", found.UserId, async () =>
            {
                using var db = new Database.DatabaseContext(Config);
                result = await decide(db);
                if (result.Ok)
                    await CharacterRequests.NotifyAsync(Context.Client, result.Request, result.Card);
            });

            if (outcome != CharacterRequests.RunOutcome.Done)
            {
                await SafeReplyAsync("", embed: (outcome == CharacterRequests.RunOutcome.QueueFull ? "Kolejka poleceń jest pełna, spróbuj za chwilę."
                    : "Gracz ma długą kolejkę poleceń, decyzja wykona się z opóźnieniem.").ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (!result.Ok)
            {
                await SafeReplyAsync("", embed: CharacterRequests.ErrorText(result.Error).ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var done = result.Card != null
                ? $"Przyjęto zgłoszenie #{id}, <@{result.Request.UserId}> otrzymał {result.Card.GetString(false, false, true)} (postać {result.Card.Character})."
                : $"Odrzucono zgłoszenie #{id}, rózga wróciła do <@{result.Request.UserId}>.";
            await SafeReplyAsync("", embed: done.ToEmbedMessage(EMType.Success).Build());
        }

        [Command("mcard"), Priority(1), RequireDev]
        [Summary("zamienia kartę")]
        [Remarks("54861 SSS 100 100 1000")]
        public async Task ModifyCardAsync([Summary("WID")]ulong id, [Summary("ranga karty")]Rarity rarity, [Summary("relacja")]double aff = 0,
            [Summary("dodatkowy atak")]int atk = 0, [Summary("dodatkowa obrona")]int def = 0, [Summary("dodatkowe hp")]int hp = 0)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = await db.Cards.AsQueryable().Include(x => x.Tags).AsSingleQuery().FirstOrDefaultAsync(x => x.Id == id);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: "W bazie nie ma takiej karty!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                card.PAS = PreAssembledFigure.None;
                card.Quality = Quality.Broken;
                card.FromFigure = false;
                card.Rarity = rarity;

                if (def != 0) card.DefenceBonus = def;
                if (atk != 0) card.AttackBonus = atk;
                if (hp != 0) card.HealthBonus = hp;
                if (aff != 0) card.Affection = aff;

                card.CalculateCardPower();

                await db.SaveChangesAsync();

                _waifu.DeleteCardImageIfExist(card);

                QueryCache.ExpireTag(new string[] { CacheTags.User(card.GameDeckId) });

                await SafeReplyAsync("", embed: $"Zmieniono: {card.GetString(false, false, true)}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("ctou"), Priority(1), RequireDev]
        [Summary("zamienia kartę na ultimate")]
        [Remarks("54861 Zeta 100 100 1000")]
        public async Task MakeUltimateCardAsync([Summary("WID")]ulong id, [Summary("jakość karty")]Quality quality,
            [Summary("dodatkowy atak")]int atk = 0, [Summary("dodatkowa obrona")]int def = 0, [Summary("dodatkowe hp")]int hp = 0)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = await db.Cards.AsQueryable().Include(x => x.Tags).AsSingleQuery().FirstOrDefaultAsync(x => x.Id == id);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: "W bazie nie ma takiej karty!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                card.PAS = PreAssembledFigure.None;
                card.Rarity = Rarity.SSS;
                card.FromFigure = true;
                card.Quality = quality;

                if (def != 0) card.DefenceBonus = def;
                if (atk != 0) card.AttackBonus = atk;
                if (hp != 0) card.HealthBonus = hp;

                card.CalculateCardPower();

                await db.SaveChangesAsync();

                _waifu.DeleteCardImageIfExist(card);

                QueryCache.ExpireTag(new string[] { CacheTags.User(card.GameDeckId) });

                await SafeReplyAsync("", embed: $"Utworzono: {card.GetString(false, false, true)}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("setr"), Priority(1), RequireDev]
        [Summary("ustawia restarty na karcie")]
        [Remarks("54861 100")]
        public async Task ChangeDereOnCardAsync([Summary("WID")]ulong id, [Summary("liczba restartów")]uint rst)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = await db.Cards.AsQueryable().Include(x => x.Tags).AsSingleQuery().FirstOrDefaultAsync(x => x.Id == id);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: "W bazie nie ma takiej karty!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                card.RestartCnt = (int)rst;

                await db.SaveChangesAsync();

                _waifu.DeleteCardImageIfExist(card);

                QueryCache.ExpireTag(new string[] { CacheTags.User(card.GameDeckId) });

                await SafeReplyAsync("", embed: $"Karta została zmodyfikowana: {card.GetString(false, false, true)}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("cdere"), Priority(1), RequireDev]
        [Summary("zamienia dere na karcie")]
        [Remarks("54861 Yami")]
        public async Task ChangeDereOnCardAsync([Summary("WID")]ulong id, [Summary("charakter")]Dere dere)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = await db.Cards.AsQueryable().Include(x => x.Tags).AsSingleQuery().FirstOrDefaultAsync(x => x.Id == id);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: "W bazie nie ma takiej karty!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                card.Dere = dere;

                await db.SaveChangesAsync();

                _waifu.DeleteCardImageIfExist(card);

                QueryCache.ExpireTag(new string[] { CacheTags.User(card.GameDeckId) });

                await SafeReplyAsync("", embed: $"Karta została zmodyfikowana: {card.GetString(false, false, true)}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("sc"), Priority(1), RequireDev]
        [Summary("dodaje podaną wartość SC użytkownikowi")]
        [Remarks("Sniku 10000")]
        public async Task ChangeUserScAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("liczba SC")]long amount)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                botuser.ScCnt += amount;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} ma teraz {botuser.ScCnt} SC".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("ac"), Priority(1), RequireDev]
        [Summary("dodaje podaną wartość AC użytkownikowi")]
        [Remarks("Sniku 10000")]
        public async Task ChangeUserAcAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("liczba AC")]long amount)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                botuser.AcCnt += amount;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} ma teraz {botuser.AcCnt} AC".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("karma"), Priority(1), RequireDev]
        [Summary("dodaje podaną wartość karmy użytkownikowi")]
        [Remarks("Sniku 10000")]
        public async Task ChangeUserTcAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("karma")]double amount)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                botuser.GameDeck.Karma += amount;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} ma teraz {botuser.GameDeck.Karma} karmy dla ptaków".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("tc"), Priority(1), RequireDev]
        [Summary("dodaje podaną wartość TC użytkownikowi")]
        [Remarks("Sniku 10000")]
        public async Task ChangeUserTcAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("liczba TC")]long amount)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                botuser.TcCnt += amount;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} ma teraz {botuser.TcCnt} TC".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("pc"), Priority(1), RequireDev]
        [Summary("dodaje podaną wartość PC użytkownikowi")]
        [Remarks("Sniku 10000")]
        public async Task ChangeUserPcAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("liczba PC")]long amount)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                botuser.GameDeck.PVPCoins += amount;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} ma teraz {botuser.GameDeck.PVPCoins} PC".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("ct"), Priority(1), RequireDev]
        [Summary("dodaje podaną wartość CT użytkownikowi")]
        [Remarks("Sniku 10000")]
        public async Task ChangeUserCtAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("liczba CT")]long amount)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                botuser.GameDeck.CTCnt += amount;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} ma teraz {botuser.GameDeck.CTCnt} CT".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("exp"), Priority(1), RequireDev]
        [Summary("dodaje podaną wartość punktów doświadczenia użytkownikowi")]
        [Remarks("Sniku 10000")]
        public async Task ChangeUserExpAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("liczba punktów doświadczenia")]long amount)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                botuser.ExpCnt += amount;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} ma teraz {botuser.ExpCnt} punktów doświadczenia.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("ost"), Priority(1), RequireDev]
        [Summary("zmienia liczbę ostrzeżeń użytkownika")]
        [Remarks("Jeeda 10000")]
        public async Task ChangeUserOstAsync([Summary("nazwa użytkownika")]SocketGuildUser user, [Summary("liczba ostrzeżeń")]long amount)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                botuser.Warnings += amount;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} ma teraz {botuser.Warnings} punktów ostrzeżeń.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("sime"), Priority(1), RequireDevOrTester]
        [Summary("symuluje wyprawę daną kartą")]
        [Remarks("12312 n")]
        public async Task SimulateExpeditionAsync([Summary("WID")]ulong wid, [Summary("typ wyprawy")]CardExpedition expedition = CardExpedition.None, [Summary("karma")]double k = -1, [Summary("relacja")]double a = -1, [Summary("zmeczenie")]int fatigue = -1)
        {
            if (expedition == CardExpedition.None)
                return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var thisCard = await db.Cards.AsNoTracking().Include(x => x.Tags).Include(x => x.GameDeck).ThenInclude(x => x.User)
                    .Include(x => x.GameDeck).ThenInclude(x => x.ExpContainer).Include(x => x.GameDeck).ThenInclude(x => x.Items).FirstOrDefaultAsync(x => x.Id == wid);
                if (thisCard == null) return;

                thisCard.ExpeditionDate = _time.Now().AddMinutes(-10080);
                thisCard.RecoverFatigue(_time);

                if (k != -1)
                {
                    thisCard.GameDeck.Karma = k;
                }

                if (a != -1)
                {
                    thisCard.Affection = a;
                }

                if (fatigue != -1)
                {
                    thisCard.Fatigue = fatigue;
                }

                thisCard.Expedition = expedition;
                var message = _waifu.EndExpedition(thisCard.GameDeck.User, thisCard, true);

                await SafeReplyAsync("", embed: $"Karta {thisCard.GetString(false, false, true)} wróciła z {expedition.GetName("ej")} wyprawy!\n\n{message}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("kill", RunMode = RunMode.Async), RequireDev]
        [Summary("wyłącza bota")]
        [Remarks("")]
        public async Task TurnOffAsync()
        {
            await SafeReplyAsync("", embed: "To dobry czas by umrzeć.".ToEmbedMessage(EMType.Bot).Build());
            await ShutdownCleanup.RunAsync(Logger, ShutdownCleanup.Timeout);
            await Context.Client.LogoutAsync();
            _spawn.DumpData();
            _eCounter.DumpData();

            await Task.Delay(1500);
            Environment.Exit(ExitCodes.Stop);
        }

        [Command("update", RunMode = RunMode.Async), RequireDev]
        [Summary("wyłącza bota, który pobiera aktualizację i uruchamia się ponownie")]
        [Remarks("")]
        public async Task TurnOffWithUpdateAsync()
        {
            await SafeReplyAsync("", embed: "To już czas?".ToEmbedMessage(EMType.Bot).Build());
            await ShutdownCleanup.RunAsync(Logger, ShutdownCleanup.Timeout);
            await Context.Client.LogoutAsync();
            _spawn.DumpData();
            _eCounter.DumpData();

            await Task.Delay(1500);
            Environment.Exit(ExitCodes.Update);
        }

        [Command("bavatar", RunMode = RunMode.Async), RequireDev]
        [Summary("zmienia avatar bota")]
        [Remarks("link")]
        public async Task ChangeBotAvatarAsync([Summary("adres obrazka")][Remainder]string url = null)
        {
            var imgUrl = Context.Message.Attachments.FirstOrDefault()?.Url ?? url;
            if (string.IsNullOrWhiteSpace(imgUrl))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} brak adresu obrazka lub załącznika.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var imgCheck = await _img.CheckImageUrlAsync(imgUrl);
            if (imgCheck.IsError())
            {
                await SafeReplyAsync("", embed: ExecutionResult.From(imgCheck).ToEmbedMessage($"{Context.User.Mention} ").Build());
                return;
            }

            using (var stream = await _img.TryGetImageStreamAsync(imgCheck.Url))
            {
                if (stream == null || stream == Stream.Null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie udało się pobrać obrazka.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                try
                {
                    await Context.Client.CurrentUser.ModifyAsync(x => x.Avatar = new Discord.Image(stream));
                }
                catch (Exception ex)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie udało się zmienić avatara! ({ex.Message})".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
            }

            await SafeReplyAsync("", embed: "Avatar bota został zmieniony!".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("spawncof", RunMode = RunMode.Async), RequireDev]
        [Summary("tworzy nowe polowanie na kartę")]
        [Remarks("")]
        public async Task SpawnCardOnSafariAsync()
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                if (config == null) return;

                var sch = Context.Guild.GetTextChannel(config.WaifuConfig.SpawnChannel);
                var tch = Context.Guild.GetTextChannel(config.WaifuConfig.TrashSpawnChannel);
                if (sch != null && tch != null)
                {
                    string mention = "";
                    var wRole = Context.Guild.GetRole(config.WaifuRole);
                    if (wRole != null) mention = wRole.Mention;

                    _spawn.ForceSpawnCard(sch, tch, mention);

                    await SafeReplyAsync("", embed: new EmbedBuilder().WithImageUrl("https://sanakan.pl/i/gif/seal_ok.gif").WithColor(EMType.Bot.Color()).Build());
                    return;
                }
                await SafeReplyAsync("", embed: "Serwer nie jest poprawnie skonfigurowany.".ToEmbedMessage(EMType.Error).Build());
            }
        }

        [Command("siae", RunMode = RunMode.Async), RequireDev]
        [Summary("wysyła obrazek z załącznika jako embed")]
        [Remarks("")]
        public async Task SendAsEmbedFromAttachment()
        {
            var attachment = Context.Message.Attachments.FirstOrDefault();
            if (attachment == null)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} brak załącznika.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var url = attachment.Url;
            await SafeReplyAsync("", embed: $"Obrazek: {url}".ToEmbedMessage(EMType.Info).WithImageUrl(url).Build());
        }

        [Command("sfcq", RunMode = RunMode.Async), RequireDev]
        [Summary("zwraca jakość karty z przepełnieniem")]
        [Remarks("")]
        public async Task SendCardQualityWithOverflow([Summary("WID")]ulong wid)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = await db.Cards.AsQueryable().FirstOrDefaultAsync(x => x.Id == wid);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await SafeReplyAsync("", embed: $"Wartość: {card.GetUltimateValue()}, gra jako: {card.GetEffectiveQuality().ToName()}".ToEmbedMessage(EMType.Info).Build());
            }
        }

        [Command("sci", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wypisuje url do obrazka karty")]
        [Remarks("")]
        public async Task ShowCustomImageUrl([Summary("WIDs")]params ulong[] ids)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var cards = db.Cards.AsQueryable().AsSplitQuery().Where(x => ids.Any(c => c == x.Id)).ToList();
                if (cards.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono kart.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await SafeReplyAsync("", embed: $"{string.Join("\n", cards.Select(x => $"{x.Id}: {x.CustomImage ?? "---"}"))}".ToEmbedMessage(EMType.Info).Build());
            }
        }

        [Command("dsci", RunMode = RunMode.Async), RequireDevOrTester]
        [Summary("wysyła obrazek znajdujący się na serwerze")]
        [Remarks("")]
        public async Task DownloadCustomImage([Summary("WID")]ulong id)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = await db.Cards.AsQueryable().FirstOrDefaultAsync(x => x.Id == id);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await Context.Channel.SendFileWithRetryAsync(card.CustomImage);
            }
        }

        [Command("ignore"), Priority(1), RequireDev]
        [Summary("dodaje serwer do ignorowanych lub usuwa go z listy")]
        [Remarks("News 1232321314 1232412323 tak")]
        public async Task IgnoreServerAsync()
        {
            var config = Config.Get();
            if (config.BlacklistedGuilds.Contains(Context.Guild.Id))
            {
                config.BlacklistedGuilds.Remove(Context.Guild.Id);
                await SafeReplyAsync("", embed: "Serwer został usunięty z czarnej listy.".ToEmbedMessage(EMType.Success).Build());
            }
            else
            {
                config.BlacklistedGuilds.Add(Context.Guild.Id);
                await SafeReplyAsync("", embed: "Serwer został dodany do czarnej listy.".ToEmbedMessage(EMType.Success).Build());
            }
            Config.Save();
        }

        [Command("adminnotify"), Priority(1), RequireDev]
        [Summary("dodaje obecny kanał do powiadomień o multikontach lub usuwa go z listy, na PW wyświetla listę")]
        [Remarks("")]
        public async Task ToggleAdminNotifyChannelAsync()
        {
            var config = Config.Get();
            config.AdminNotifyChannels ??= new List<Config.Model.LogChannelConfig>();

            if (Context.Guild == null)
            {
                var list = config.AdminNotifyChannels.Count > 0
                    ? string.Join("\n", config.AdminNotifyChannels.Select(x => $"<#{x.ChannelId}> ({x.GuildId}/{x.ChannelId})"))
                    : "Brak.";

                await SafeReplyAsync("", embed: $"**Kanały powiadomień o multikontach:**\n{list}".TrimToLength().ToEmbedMessage(EMType.Bot).Build());
                return;
            }

            var thisCh = config.AdminNotifyChannels.FirstOrDefault(x => x.GuildId == Context.Guild.Id && x.ChannelId == Context.Channel.Id);
            if (thisCh != null)
            {
                config.AdminNotifyChannels.Remove(thisCh);
                await SafeReplyAsync("", embed: "Kanał został usunięty z powiadomień o multikontach.".ToEmbedMessage(EMType.Success).Build());
            }
            else
            {
                config.AdminNotifyChannels.Add(new Config.Model.LogChannelConfig { GuildId = Context.Guild.Id, ChannelId = Context.Channel.Id });
                await SafeReplyAsync("", embed: "Kanał został dodany do powiadomień o multikontach.".ToEmbedMessage(EMType.Success).Build());
            }
            Config.Save();
        }

        [Command("season", RunMode = RunMode.Async), Priority(1), RequireDevOrTester]
        [Summary("wyświetla sezony anime trzymane w pamięci (podanie klucza - szczegóły sezonu, w razie potrzeby pobranego z shindena)")]
        [Remarks("2026-autumn")]
        public async Task ShowSeasonsAsync([Summary("klucz sezonu (niepodanie - lista)")]string key = null)
        {
            var store = _shinden.Seasons;
            var current = store.Current;

            if (key != null)
            {
                var result = await _shinden.GetSeasonAsync(key);
                var season = result.Season;
                if (season == null)
                {
                    await SafeReplyAsync("", embed: SeasonError(key, result).ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var inPool = await _shinden.CountInPoolAsync(CharacterPoolType.Anime, season.Characters);
                var titles = string.Join(", ", season.Titles.Take(20).Select(x => $"[{x}]({ShindenCompat.Url.GetSeriesURL(x)})"));
                var details = $"**Sezon:** `{season.Key}` ({season.Name()}){(season.Key == current?.Key ? " - bieżący" : "")}\n"
                    + $"**Pobrany:** {season.UpdatedAt.ToShortDateTime()}{(result.Error == null ? "" : $" (ostatnie pobranie: `{result.Error}`)")}\n"
                    + $"**Tytuły:** {season.Titles.Count}\n**Postacie:** {season.Characters.Count}\n"
                    + $"**Postacie w puli anime:** {(inPool.HasValue ? $"{inPool}/{season.Characters.Count}" : "`pula niedostępna`")} (pozostałe są przy losowaniu pobierane z shindena)\n\n"
                    + $"**Tytuły (do 20):** {(titles == "" ? "-" : titles)}\n\n"
                    + $"Pełna lista: `dev season dump {season.Key}`";

                await SafeReplyAsync("", embed: details.TrimToLength().ToEmbedMessage(result.Error == null ? EMType.Info : EMType.Warning).Build());
                return;
            }

            var seasons = store.All();
            var list = seasons.Count == 0 ? "`brak`" : string.Join("\n", seasons.Select(x =>
                $"{(x.Key == current?.Key ? "▶" : "•")} `{x.Key}` - tytuły: {x.Titles.Count}, postacie: {x.Characters.Count}, pobrany: {x.UpdatedAt.ToShortDateTime()}"));

            var info = $"**Bieżący:** `{current?.Key ?? "brak"}`\n"
                + $"**Ostatni błąd pobrania bieżącego:** {(store.LastError == null ? "`brak`" : $"`{store.LastError}` ({store.FailedAt?.ToShortDateTime()})")}\n\n"
                + $"**Sezony w pamięci:**\n{list}\n\n"
                + "Sezony nie są zapisywane, każdy pobiera się z shindena przy pierwszym użyciu i odświeża po dobie.";

            await SafeReplyAsync("", embed: info.TrimToLength().ToEmbedMessage(store.LastError == null ? EMType.Info : EMType.Warning).Build());
        }

        [Command("season raw", RunMode = RunMode.Async), Priority(2), RequireDevOrTester]
        [Summary("pobiera sezon z shindena bez zapamiętywania i pokazuje, co bot by z nim zrobił (niepodanie - bieżący)")]
        [Remarks("2026-fall")]
        public async Task ShowRawSeasonAsync([Summary("klucz sezonu")]string key = null)
        {
            int year = 0;
            ShindenCompat.Models.AnimeSeason season = default;
            if (key != null && !Services.Cache.SeasonSnapshot.TryParseKey(key, out year, out season))
            {
                await SafeReplyAsync("", embed: $"Niepoprawny klucz sezonu `{key}`, np. `2026-fall`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var res = key == null ? await _shClient.Ex.GetCurrentSeasonAsync() : await _shClient.Ex.GetSeasonAsync(year, season);
            if (!res.IsSuccessStatusCode())
            {
                await SafeReplyAsync("", embed: $"Shinden zwrócił `{(int)res.Code} {res.Code}`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var value = res.Body;
            var tagged = value.Year.HasValue && value.Season.HasValue;
            var target = tagged ? (value.Year.Value, value.Season.Value) : key != null ? (year, season) : Services.Cache.SeasonSnapshot.Of(_time.Now());
            var targetKey = Services.Cache.SeasonSnapshot.KeyOf(target.Item1, target.Item2);
            var existing = _shinden.Seasons.Peek(targetKey);

            var newTitles = existing == null ? value.Titles.Count : value.Titles.Count(x => !existing.Titles.Contains(x));
            var newCharacters = existing == null ? value.Characters.Count : value.Characters.Count(x => !existing.Characters.Contains(x));
            var goneCharacters = existing == null ? 0 : existing.Characters.Count(x => !value.Characters.Contains(x));

            var decision = key != null && tagged && targetKey != Services.Cache.SeasonSnapshot.KeyOf(year, season)
                ? $"odrzucenie - shinden zwrócił inny sezon niż `{Services.Cache.SeasonSnapshot.KeyOf(year, season)}`"
                : existing == null ? $"nowy sezon `{targetKey}`" : $"podmiana `{targetKey}`";
            var tag = tagged ? $"`{targetKey}`" : "`brak`";

            var linked = new HashSet<ulong>(value.CharacterTitles.Select(x => x.CharacterId));
            var perTitle = value.CharacterTitles.GroupBy(x => x.TitleId).Select(x => x.Count()).DefaultIfEmpty(0).ToList();

            var info = $"**Tytuły:** {value.Titles.Count}\n**Postacie:** {value.Characters.Count}\n**Sezon wg shindena:** {tag}\n"
                + $"**Lista zmieniona na shindenie:** {(value.UpdatedAt.HasValue ? value.UpdatedAt.Value.ToShortDateTime() : "`brak`")}\n"
                + $"**Powiązania postać-tytuł:** {value.CharacterTitles.Count} (postacie bez tytułu: {value.Characters.Count(x => !linked.Contains(x))}, postaci na tytuł: {perTitle.Min()}-{perTitle.Max()})\n\n"
                + $"**Bieżący sezon bota:** `{_shinden.Seasons.Current?.Key ?? "brak"}`\n"
                + $"**Decyzja:** {decision}\n**Nowe tytuły:** {newTitles}\n**Nowe postacie:** {newCharacters}\n**Znikające postacie:** {goneCharacters}";

            await SafeReplyAsync("", embed: info.TrimToLength().ToEmbedMessage(EMType.Info).Build());
            await SendJsonAsync(value, $"{(key == null ? "current-season" : targetKey)}.json");
        }

        [Command("season refresh", RunMode = RunMode.Async), Priority(2), RequireDev]
        [Summary("pobiera sezon z shindena od razu i podmienia kopię w pamięci (niepodanie - bieżący sezon)")]
        [Remarks("2026-summer")]
        public async Task RefreshSeasonAsync([Summary("klucz sezonu")]string key = null)
        {
            if (key != null)
            {
                if (!Services.Cache.SeasonSnapshot.TryParseKey(key, out var year, out var name))
                {
                    await SafeReplyAsync("", embed: $"Niepoprawny klucz sezonu `{key}`, np. `2026-summer`.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var old = _shinden.Seasons.Peek(Services.Cache.SeasonSnapshot.KeyOf(year, name));
                var result = await _shinden.GetSeasonAsync(key, force: true);
                if (result.Error != null)
                {
                    await SafeReplyAsync("", embed: SeasonError(key, result).ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await SafeReplyAsync("", embed: RefreshInfo(old, result.Season).ToEmbedMessage(EMType.Success).Build());
                return;
            }

            var before = _shinden.Seasons.Current;
            var after = await _shinden.RefreshSeasonNowAsync();
            if (after == null || _shinden.Seasons.LastError != null)
            {
                await SafeReplyAsync("", embed: $"Nie udało się odświeżyć sezonu: `{_shinden.Seasons.LastError ?? "brak danych"}`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var info = before != null && before.Key != after.Key
                ? $"Nowy bieżący sezon `{after.Key}` (poprzedni: `{before.Key}`).\n**Tytuły:** {after.Titles.Count}\n**Postacie:** {after.Characters.Count}"
                : RefreshInfo(before, after);

            await SafeReplyAsync("", embed: info.ToEmbedMessage(EMType.Success).Build());
        }

        [Command("season dump", RunMode = RunMode.Async), Priority(2), RequireDevOrTester]
        [Summary("wysyła sezon jako plik, w razie potrzeby pobierając go z shindena (niepodanie - bieżący)")]
        [Remarks("2026-autumn")]
        public async Task DumpSeasonAsync([Summary("klucz sezonu")]string key = null)
        {
            var result = key == null
                ? new Services.Cache.SeasonResult(await _shinden.GetCurrentSeasonAsync(), _shinden.Seasons.LastError)
                : await _shinden.GetSeasonAsync(key);

            if (result.Season == null)
            {
                await SafeReplyAsync("", embed: SeasonError(key ?? "bieżący", result).ToEmbedMessage(EMType.Error).Build());
                return;
            }

            await SendJsonAsync(result.Season, $"{result.Season.Key}.json");
        }

        private static string SeasonError(string key, Services.Cache.SeasonResult result)
            => result.NotFound ? $"Shinden nie ma sezonu `{key}`." : $"Nie udało się pobrać sezonu `{key}`: `{result.Error ?? "brak danych"}`.";

        private static string RefreshInfo(Services.Cache.SeasonSnapshot before, Services.Cache.SeasonSnapshot after)
            => before == null
                ? $"Pobrano `{after.Key}`.\n**Tytuły:** {after.Titles.Count}\n**Postacie:** {after.Characters.Count}"
                : $"Podmieniono `{after.Key}`.\n**Tytuły:** {before.Titles.Count} → {after.Titles.Count}\n**Postacie:** {before.Characters.Count} → {after.Characters.Count}";

        private async Task SendJsonAsync(object value, string name)
        {
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value, Formatting.Indented)));
            await Context.Channel.SendFileWithRetryAsync(stream, name);
        }

        [Command("pomoc", RunMode = RunMode.Async), RequireDevOrTester]
        [Alias("help", "h")]
        [Summary("wypisuje polecenia")]
        [Remarks("kasuj")]
        public async Task SendHelpAsync([Summary("nazwa polecenia")][Remainder]string command = null)
        {
            if (command != null)
            {
                try
                {
                    string prefix = _config.Get().Prefix;
                    if (Context.Guild != null)
                    {
                        using (var db = new Database.DatabaseContext(_config))
                        {
                            var gConfig = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                            if (gConfig?.Prefix != null) prefix = gConfig.Prefix;
                        }
                    }

                    await SafeReplyAsync("", embed: _helper.GiveHelpAboutPrivateCmd("Debug", command, prefix));
                }
                catch (Exception ex)
                {
                    await SafeReplyAsync("", embed: ex.Message.ToEmbedMessage(EMType.Error).Build());
                }

                return;
            }

            await SafeReplyAsync(_helper.GivePrivateHelp("Debug"));
        }
    }
}
