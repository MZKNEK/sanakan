#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Commands;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Sanakan.Config;
using Sanakan.Database.Models;
using Sanakan.Database.Models.Analytics;
using Sanakan.Extensions;
using Sanakan.Preconditions;
using Sanakan.Services;
using Sanakan.Services.Commands;
using Sanakan.Services.Executor;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.PocketWaifu.Fight;
using Sanakan.Services.Session;
using Sanakan.Services.Session.Models;
using Sanakan.Services.Time;
using Sden = Sanakan.ShindenCompat;

namespace Sanakan.Modules
{
    [Name("PocketWaifu"), RequireUserRole]
    public class PocketWaifu : SanakanModuleBase<SocketCommandContext>
    {
        private Services.ImageProcessing _img;
        private Sden.ShindenClient _shclient;
        private Services.Shinden _shinden;
        private SessionManager _session;
        private Services.Helper _helepr;
        private Expedition _expedition;
        private IExecutor _executor;
        private ISystemTime _time;
        private Lottery _lottery;
        private TagHelper _tags;
        private ILogger _logger;
        private IConfig _config;
        private Waifu _waifu;
        private SearchPreview _searchPreview;

        private SearchPreview Search => _searchPreview ??= new SearchPreview(_config, _time, _waifu, _helepr, _executor, _shinden, _session, _logger);

        public PocketWaifu(Waifu waifu, Sden.ShindenClient client, ILogger logger, Lottery lottery,
            SessionManager session, IConfig config, IExecutor executor, Services.Helper helper,
            ISystemTime time, Services.ImageProcessing img, Services.Shinden shinden, TagHelper tags,
            Expedition expedition)
        {
            _img = img;
            _time = time;
            _tags = tags;
            _waifu = waifu;
            _logger = logger;
            _config = config;
            _helepr = helper;
            _shinden = shinden;
            _lottery = lottery;
            _shclient = client;
            _session = session;
            _executor = executor;
            _expedition = expedition;
        }

        public static string TitleNotFound(System.Net.HttpStatusCode code, ulong id) => code == System.Net.HttpStatusCode.NotFound
            ? $"Nie odnaleziono serii o ID {id}!"
            : "Brak połączenia z Shindenem! Spróbuj ponownie za chwilę.";

        public static string CardUpdateFailed(Exception ex) => ex is CharacterInfoException { NotFound: true }
            ? "tej postaci nie ma na Shindenie, więc karty nie da się zaktualizować."
            : "nie udało się zaktualizować karty. Spróbuj ponownie za chwilę.";

        public static string CharacterNotFound(ulong id) => CharactersNotFound(new[] { id });

        private static string CharactersNotFound(IEnumerable<ulong> ids) => $"Nie odnaleziono postaci o ID {string.Join(", ", ids)}! Jeśli ID jest poprawne, Shinden może nie odpowiadać, spróbuj ponownie za chwilę.";

        public static string WishlistAddRejected(WishlistObjectType type, int requested, IReadOnlyCollection<ulong> alreadyOnList, IReadOnlyCollection<ulong> notFound, IReadOnlyCollection<ulong> noConnection)
        {
            var lines = new List<string>();
            if (alreadyOnList.Count > 0)
                lines.Add(requested == 1 ? "Już masz taki wpis na liście życzeń!" : $"Już masz na liście życzeń ID {string.Join(", ", alreadyOnList)}!");

            if (notFound.Count > 0)
                lines.Add(type == WishlistObjectType.Title ? $"Nie odnaleziono serii o ID {string.Join(", ", notFound)}!" : CharactersNotFound(notFound));

            if (noConnection.Count > 0)
                lines.Add(requested == 1 ? TitleNotFound(System.Net.HttpStatusCode.ServiceUnavailable, 0) : $"Brak połączenia z Shindenem przy ID {string.Join(", ", noConnection)}! Spróbuj ponownie za chwilę.");

            if (requested > alreadyOnList.Count + notFound.Count + noConnection.Count)
                lines.Add("Nic nie zostało dodane.");

            return string.Join("\n", lines);
        }

        public static string ExpeditionBlockadeText(Services.PocketWaifu.Expedition.BlockadeReason reason) => reason switch
        {
            Services.PocketWaifu.Expedition.BlockadeReason.Fatigue       => "Karta jest zbyt zmęczona.",
            Services.PocketWaifu.Expedition.BlockadeReason.Expedition    => "Karta jest na wyprawie.",
            Services.PocketWaifu.Expedition.BlockadeReason.Curse         => "Karta posiada klątwę.",
            Services.PocketWaifu.Expedition.BlockadeReason.Cage          => "Karta znajduje się w klatce.",
            Services.PocketWaifu.Expedition.BlockadeReason.Affection     => "Karta ma zbyt niską relację.",
            Services.PocketWaifu.Expedition.BlockadeReason.Tag           => "Karta ma oznaczenie blokujące wyprawę.",
            Services.PocketWaifu.Expedition.BlockadeReason.Rarity        => "Karta ma zbyt niską jakość.",
            Services.PocketWaifu.Expedition.BlockadeReason.Ultimate      => "Karta nie może być kartą ultimate.",
            Services.PocketWaifu.Expedition.BlockadeReason.Karma         => "Nie spełniasz wymogów karmy na wyprawę.",
            Services.PocketWaifu.Expedition.BlockadeReason.Active        => "Karta znajduje się w talii.",
            _ => "????"
        };

        public static string ExpeditionBlocked(string mention, IReadOnlyList<(string Card, Services.PocketWaifu.Expedition.BlockadeReason Reason)> blocked)
        {
            if (blocked.Count == 1)
                return $"{mention} {blocked[0].Card} ta karta nie może się udać na tę wyprawę.\n{ExpeditionBlockadeText(blocked[0].Reason)}";

            var groups = blocked.GroupBy(x => x.Reason).Select(g => $"{ExpeditionBlockadeText(g.Key).TrimEnd('.')}: {string.Join(" ", g.Select(x => x.Card))}");
            return $"{mention} te karty nie mogą się udać na tę wyprawę, żadna nie została wysłana:\n\n{string.Join("\n", groups)}";
        }

        private const string NoCardFromShinden = "nie udało się wylosować karty, brak połączenia z Shindenem. Spróbuj ponownie za chwilę, nic nie zostało zużyte.";

        // a list that fits one page stays on the channel, longer ones go to DM in pages Discord renders fully
        private async Task SendWhoWantsAsync(string header, List<string> users)
        {
            var pages = SearchPreview.WhoWantsPages(header, users);
            if (pages.Count <= 1)
            {
                await SafeReplyAsync("", embed: pages[0]);
                return;
            }

            try
            {
                var dm = await Context.User.CreateDMChannelWithRetryAsync();
                foreach (var page in pages)
                {
                    await dm.SendMessageWithRetryAsync("", embed: page);
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
                await SafeReplyAsync("", embed: $"{Context.User.Mention} lista poszła na PW!".ToEmbedMessage(EMType.Success).Build());
            }
            catch (Exception ex)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {DmFailure(ex, "who wants")}".ToEmbedMessage(EMType.Error).Build());
            }
        }

        public static string DeckStatusMessage(DeckPowerStatus status, double power, bool opponent)
        {
            var has = opponent ? "twój przeciwnik ma" : "masz";
            return status switch
            {
                DeckPowerStatus.TooManyCards => $"{has} za dużo kart w talii (maksymalnie {UserExtension.MAX_CARDS_IN_DECK}).",
                DeckPowerStatus.NotEnoughtCards => $"{(opponent ? "twój przeciwnik nie ma" : "nie masz")} żadnej aktywnej karty w talii.",
                DeckPowerStatus.TooLow => $"{has} zbyt słabą talię ({power:F}).",
                _ => $"{has} zbyt silną talię ({power:F}).",
            };
        }

        private string DmFailure(Exception ex, string what)
        {
            if (Services.Helper.IsDmClosed(ex))
                return Services.Helper.DmClosed;

            _logger.LogError($"Waifu: {what} DM u{Context.User.Id}: {ex}");
            return Services.Helper.DmFailedText;
        }

        private async Task<bool> BlockDuringExchangeAsync()
        {
            if (!_session.SessionExist(Context.User, typeof(ExchangeSession)))
                return false;

            await SafeReplyAsync("", embed: $"{Context.User.Mention} znajdujesz się obecnie w trakcie wymiany.".ToEmbedMessage(EMType.Error).Build());
            return true;
        }

        [Command("harem", RunMode = RunMode.Async)]
        [Alias("cards", "karty")]
        [Summary("wyświetla wszystkie posiadane karty")]
        [Remarks("tag konie"), RequireWaifuCommandChannel]
        public async Task ShowCardsAsync([Summary("typ sortowania (klatka/jakość/atak/obrona/relacja/życie/tag(-)/uszkodzone/niewymienialne/obrazek(-/c)/unikat)")] HaremType type = HaremType.Rarity, [Summary("oznaczenie")][Remainder] string tag = null)
        {
            var session = new ListSession<Card>(Context.User, Context.Client.CurrentUser);
            await _session.KillSessionIfExistAsync(session);

            if ((type == HaremType.Tag || type == HaremType.NoTag) && string.IsNullOrWhiteSpace(tag))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} musisz sprecyzować nazwę oznaczenia!".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var cards = await db.GetAllCardsAsync(Context.User.Id);
                if (cards.Count == 0)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz żadnych kart.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                session.Enumerable = false;
                session.ListItems = _waifu.GetListInRightOrder(cards, type, tag);
                if (!string.IsNullOrEmpty(tag) && (tag.Split('|').LastOrDefault()?.Contains("tldr", StringComparison.CurrentCultureIgnoreCase) ?? false))
                {
                    var res = await _helepr.SendAsFileOnDMAsync(Context.User, session.ListItems
                        .Select(x => $"{x.Id} {x.Name} ({x.Character}) {x.GetPocketUrl()}"));

                    await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
                    return;
                }

                session.Embed = new EmbedBuilder
                {
                    Color = EMType.Info.Color(),
                    Title = "Harem"
                };

                IUserMessage msg;
                try
                {
                    var dm = await Context.User.CreateDMChannelWithRetryAsync();
                    msg = await dm.SendMessageWithRetryAsync("", embed: session.BuildPage(0));
                }
                catch (Exception ex)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} {DmFailure(ex, "harem")}".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await SafeAddReactionToMsg(msg, new Emoji("⬅"));
                await SafeAddReactionToMsg(msg, new Emoji("➡"));

                session.Message = msg;
                await _session.TryAddSession(session);

                await SafeReplyAsync("", embed: $"{Context.User.Mention} lista poszła na PW!".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("przedmioty", RunMode = RunMode.Async)]
        [Alias("items", "item", "przedmiot")]
        [Summary("wypisuje posiadane przedmioty (informacje o przedmiocie, gdy podamy jego numer)")]
        [Remarks("tort/1"), RequireWaifuCommandChannel]
        public Task ShowItemsAsync([Summary("nazwa przedmiotu/nr przedmiotu")] string filter = "")
            => ShowItemsImplAsync(filter, false);

        [Command("przedmioty-", RunMode = RunMode.Async)]
        [Alias("items-", "item-", "przedmiot-")]
        [Summary("wypisuje posiadane przedmioty z pominięciem przedmiotów do tworzenia figurek (informacje o przedmiocie, gdy podamy jego numer)")]
        [Remarks("tort/1"), RequireWaifuCommandChannel]
        public Task ShowItemsWithoutFigureItemsAsync([Summary("nazwa przedmiotu/nr przedmiotu")] string filter = "")
            => ShowItemsImplAsync(filter, true);

        private async Task ShowItemsImplAsync(string filter, bool hideFigureItems)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserWithItemsAsync(Context.User.Id);
                var itemList = bUser?.GetAllItems();

                if (itemList.IsNullOrEmpty())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz żadnych przedmiotów.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var isNumber = int.TryParse(filter, out var numberOfItem);
                if (!isNumber || numberOfItem <= 0)
                {
                    filter = (!string.IsNullOrEmpty(filter) && !isNumber)
                        ? _waifu.NormalizeItemFilter(filter)
                        : string.Empty;

                    var pages = _waifu.GetItemList(Context.User, itemList, filter, hideFigureItems);
                    if (pages.Count < 1)
                    {
                        var msg = string.IsNullOrEmpty(filter)
                            ? "poza przedmiotami do tworzenia figurek nie masz żadnych przedmiotów."
                            : hideFigureItems
                                ? $"nie odnaleziono przedmiotów zawierających **{filter}** w nazwie (pominięto przedmioty do tworzenia figurek)."
                                : $"nie odnaleziono przedmiotów zawierających **{filter}** w nazwie.";

                        await SafeReplyAsync("", embed: $"{Context.User.Mention} {msg}".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (pages.Count == 1)
                    {
                        await SafeReplyAsync("", embed: pages.FirstOrDefault());
                        return;
                    }

                    var res = await _helepr.SendEmbedsOnDMAsync(Context.User, pages);
                    await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
                    return;
                }

                if (bUser.GameDeck.Items.Count < numberOfItem)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz aż tylu przedmiotów.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var item = itemList.ToArray()[numberOfItem - 1];
                var embed = new EmbedBuilder
                {
                    Color = EMType.Info.Color(),
                    Author = new EmbedAuthorBuilder().WithUser(Context.User),
                    Description = $"**{item.Name}**\n_{item.Type.Desc()}_\n\nLiczba: **{item.Count}**".TrimToLength()
                };

                await SafeReplyAsync("", embed: embed.Build());
            }
        }

        [Command("karta obrazek", RunMode = RunMode.Async)]
        [Alias("card image", "ci", "ko")]
        [Summary("pozwala wyświetlić obrazek karty")]
        [Remarks("685 nie"), RequireAnyCommandChannelLevelOrNitro(40)]
        public async Task ShowCardImageAsync([Summary("WID")] ulong wid, [Summary("czy wyświetlić statystyki?")] bool showStats = false)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = db.Cards.Include(x => x.GameDeck).AsNoTracking().FirstOrDefault(x => x.Id == wid);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} taka karta nie istnieje.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                SocketUser user = Context.Guild.GetUser(card.GameDeck.UserId);
                if (user == null) user = Context.Client.GetUser(card.GameDeck.UserId);

                var gConfig = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                var trashChannel = Context.Guild.GetTextChannel(gConfig.WaifuConfig.TrashCommandsChannel);
                await SafeReplyAsync("", embed: await _waifu.BuildCardImageAsync(card, trashChannel, user, showStats));
            }
        }

        [Command("figurki")]
        [Alias("figures")]
        [Summary("pozwala wyświetlić listę figurek/ustawić aktywną figurkę")]
        [Remarks("2"), RequireWaifuCommandChannel]
        public async Task ShowFigureListAsync([Summary("ID")] ulong id = 0)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var deck = db.GameDecks.Include(x => x.Figures).FirstOrDefault(x => x.Id == Context.User.Id);
                if (deck == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono profilu.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (id > 0)
                {
                    var oldFig = deck.Figures.FirstOrDefault(x => x.IsFocus);
                    var fig = deck.Figures.FirstOrDefault(x => x.Id == id);
                    if (fig == null)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} taka figurka nie istnieje.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                    if (fig.IsComplete)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie można aktywować skończonej figurki.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                    if (oldFig != null)
                    {
                        if (fig.Id == oldFig.Id)
                        {
                            await SafeReplyAsync("", embed: $"{Context.User.Mention} ta figurka już jest wybrana.".ToEmbedMessage(EMType.Error).Build());
                            return;
                        }

                        oldFig.IsFocus = false;
                    }

                    fig.IsFocus = true;

                    await db.SaveChangesAsync();

                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ustawiono figurkę {fig.Id} jako aktywną.".ToEmbedMessage(EMType.Success).Build());
                }
                else
                {
                    var pages = deck.GetFiguresList(Context.User);
                    if (pages.Count < 1)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono figurek.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (pages.Count == 1)
                    {
                        await SafeReplyAsync("", embed: pages.FirstOrDefault());
                        return;
                    }

                    var res = await _helepr.SendEmbedsOnDMAsync(Context.User, pages);
                    await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
                }
            }
        }

        [Command("wybierz element")]
        [Alias("select part")]
        [Summary("pozwala wybrać część w aktywnej figurce do przekazywania doświadczenia")]
        [Remarks("lewa noga"), RequireWaifuCommandChannel]
        public async Task SelectActiveFigurePartAsync([Summary("część")][Remainder] FigurePart part)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var deck = db.GameDecks.Include(x => x.Figures).Where(x => x.Id == Context.User.Id).FirstOrDefault();
                if (deck == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono profilu.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var fig = deck.Figures.FirstOrDefault(x => x.IsFocus);
                if (fig == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} żadna figurka nie jest aktywna.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
                if (part == FigurePart.None || part == FigurePart.All)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} podano niepoprawną część figurki.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
                if (fig.FocusedPart == part)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta część jest już wybrana.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
                if (fig.GetQualityOfPart(part) != Quality.Broken)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} dana część została już zainstalowana do figurki i nie można zbierać na nią doświadczenia.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var lostPoints = fig.PartExp;
                fig.FocusedPart = part;
                fig.PartExp = 0;

                await db.SaveChangesAsync();

                var lost = lostPoints > 0 ? $" Zebrane punkty konstrukcji ({lostPoints:0.##}) zostały wyzerowane." : "";
                var needed = fig.ConstructionPointsToInstall(fig.SkeletonQuality);
                await SafeReplyAsync("", embed: $"Wybrana część: **{part.ToName()}**.{lost} Do założenia części {fig.SkeletonQuality.ToName()} potrzeba {needed}."
                    .ToEmbedMessage(EMType.Info).WithAuthor(new EmbedAuthorBuilder().WithUser(Context.User)).Build());
            }
        }

        [Command("figurka koniec")]
        [Alias("figure end")]
        [Summary("zamienia aktywną figurkę w kartę ultimate")]
        [Remarks(""), RequireWaifuCommandChannel]
        public async Task EndCreatingFigureAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var user = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time);
                var fig = user.GameDeck.Figures.FirstOrDefault(x => x.IsFocus);
                if (fig == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} żadna figurka nie jest aktywna.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
                if (!fig.CanCreateUltimateCard())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie można utworzyć karty ultimate, brakuje części lub doświadczenia.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var endTime = _time.Now();
                var card = fig.ToCard(endTime);
                user.GameDeck.Cards.Add(card);

                var wishlists = db.GameDecks.AsQueryable().Include(x => x.User).AsNoTracking().Where(x => !x.WishlistIsPrivate && x.Wishes.Any(c => c.Type == WishlistObjectType.Character && c.ObjectId == card.Character)).ToList();
                card.AWhoWantsCount = wishlists.Count(x => x.IsUserActive(_time.Now()));
                card.WhoWantsCount = wishlists.Count;

                if (card.Quality == Quality.Eta)
                {
                    user.GameDeck.AddItem(ItemType.ChangeBorderVariant.ToItem());
                }

                fig.CompletionDate = endTime;
                fig.IsComplete = true;
                fig.IsFocus = false;

                user.MarkActivity(_time.Now());

                var createdCount = user.GameDeck.Figures.Count(x => x.IsComplete && x.SkeletonQuality > Quality.Beta);
                if (createdCount % 35 == 34)
                {
                    user.GameDeck.AddItem(ItemType.SetCustomAnimatedImage.ToItem());
                }

                await db.SaveChangesAsync();

                fig.CreatedCardId = card.Id;

                await db.UserActivities.AddAsync(new Services.UserActivityBuilder(_time).WithUser(user, Context.User)
                    .WithCard(card).WithType(Database.Models.ActivityType.CreatedUltiamte).Build());

                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"Utworzono nową kartę ultimate: {card.GetString(false, false, true)}".ToEmbedMessage(EMType.Success).WithAuthor(new EmbedAuthorBuilder().WithUser(Context.User)).Build());
            }
        }

        [Command("figurka", RunMode = RunMode.Async)]
        [Alias("figure")]
        [Summary("pozwala wyświetlić figurkę")]
        [Remarks("2"), RequireWaifuCommandChannel]
        public async Task ShowFigureAsync([Summary("ID")] ulong id = 0)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var fig = db.Figures.AsQueryable().AsNoTracking().FirstOrDefault(x => x.Id == id || (id == 0 && x.IsFocus && x.GameDeckId == Context.User.Id));
                if (fig == null)
                {
                    var notFound = id == 0 ? "żadna figurka nie jest aktywna." : "taka figurka nie istnieje.";
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} {notFound}".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await SafeReplyAsync("", embed: fig.GetView().WithUser(Context.Guild.GetUser(fig.GameDeckId)).Build());
            }
        }

        [Command("karta-", RunMode = RunMode.Async)]
        [Alias("card-")]
        [Summary("pozwala wyświetlić kartę w prostej postaci")]
        [Remarks("685"), RequireAnyCommandChannelOrLevel(40)]
        public async Task ShowCardStringAsync([Summary("WID")] ulong wid)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = db.Cards.Include(x => x.GameDeck).Include(x => x.Tags).AsNoTracking().FirstOrDefault(x => x.Id == wid);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} taka karta nie istnieje.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                SocketUser user = Context.Guild.GetUser(card.GameDeck.UserId);
                if (user == null) user = Context.Client.GetUser(card.GameDeck.UserId);

                await SafeReplyAsync("", embed: card.GetDescSmall(_tags, _time).TrimToLength().ToEmbedMessage(EMType.Info).WithAuthor(new EmbedAuthorBuilder().WithUser(user)).Build());
            }
        }

        [Command("karta", RunMode = RunMode.Async)]
        [Alias("card")]
        [Summary("pozwala wyświetlić kartę")]
        [Remarks("685"), RequireWaifuCommandChannel]
        public Task ShowCardAsync([Summary("WID")] ulong wid) => SendCardAsync(wid, false);

        [Command("kartas", RunMode = RunMode.Async)]
        [Summary("pozwala wyświetlić kartę w klasycznym wyglądzie")]
        [Remarks("685"), RequireWaifuCommandChannel]
        public Task ShowClassicCardAsync([Summary("WID")] ulong wid) => SendCardAsync(wid, true);

        private async Task SendCardAsync(ulong wid, bool classic)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = db.Cards.Include(x => x.GameDeck).Include(x => x.Tags).AsNoTracking().FirstOrDefault(x => x.Id == wid);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} taka karta nie istnieje.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                SocketUser user = Context.Guild.GetUser(card.GameDeck.UserId);
                if (user == null) user = Context.Client.GetUser(card.GameDeck.UserId);

                var gConfig = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                var trashChannel = Context.Guild.GetTextChannel(gConfig.WaifuConfig.TrashCommandsChannel);
                await SafeReplyAsync("", embed: classic
                    ? await _waifu.BuildClassicCardViewAsync(card, trashChannel, user)
                    : await _waifu.BuildCardViewAsync(card, trashChannel, user));
            }
        }

        [Command("koszary")]
        [Alias("pvp shop")]
        [Summary("listowanie/zakup przedmiotu/wypisanie informacji")]
        [Remarks("1 info/4"), RequireWaifuCommandChannel]
        public async Task BuyItemPvPAsync([Summary("nr przedmiotu")] int itemNumber = 0, [Summary("informacje/liczba przedmiotów do zakupu")] string info = "0")
        {
            await SafeReplyAsync("", embed: await _waifu.ExecuteShopAsync(ShopType.Pvp, Config, Context.User, itemNumber, info));
        }

        [Command("kiosk")]
        [Alias("ac shop")]
        [Summary("listowanie/zakup przedmiotu/wypisanie informacji")]
        [Remarks("1 info/4"), RequireWaifuCommandChannel]
        public async Task BuyItemActivityAsync([Summary("nr przedmiotu")] int itemNumber = 0, [Summary("informacje/liczba przedmiotów do zakupu")] string info = "0")
        {
            await SafeReplyAsync("", embed: await _waifu.ExecuteShopAsync(ShopType.Activity, Config, Context.User, itemNumber, info));
        }

        [Command("sklepik")]
        [Alias("shop", "p2w")]
        [Summary("listowanie/zakup przedmiotu/wypisanie informacji (do użycia wymagany 10 lvl)")]
        [Remarks("1 info/4"), RequireWaifuCommandChannel, RequireLevel(10)]
        public async Task BuyItemAsync([Summary("nr przedmiotu")] int itemNumber = 0, [Summary("informacje/id tytułu/liczba przedmiotów do zakupu")] string info = "0")
        {
            var (reply, purchase) = await _waifu.PrepareShopPurchaseAsync(ShopType.Normal, Context.User, itemNumber, info);
            if (reply != null || !purchase.NeedsConfirmation)
            {
                await SafeReplyAsync("", embed: reply ?? await _waifu.CompleteShopPurchaseAsync(Config, Context.User, purchase));
                return;
            }

            var (question, error) = await _waifu.GetShopPurchaseQuestionAsync(Config, Context.User, purchase);
            if (error != null)
            {
                await SafeReplyAsync("", embed: error);
                return;
            }

            var session = new AcceptSession(Context.User, null, Context.Client.CurrentUser);
            await _session.KillSessionIfExistAsync(session);

            var msg = await SafeReplyAsync("", embed: question);
            if (msg == null) return;

            await msg.AddReactionsAsync(session.StartReactions);
            session.Actions = new AcceptShopPurchase(_waifu, Config)
            {
                Message = msg,
                User = Context.User,
                Purchase = purchase,
            };
            session.Message = msg;
            await _session.TryAddSession(session);
        }

        [Command("użyjbk")]
        [Alias("usewc", "uzyjbk")]
        [Summary("używa przedmiotu")]
        [Remarks("1 1 tak"), RequireWaifuCommandChannel]
        public async Task UseItemAsync([Summary("nr przedmiotu z listy s.items")] int itemNumber, [Summary("liczba przedmiotów")] string detail = "1", [Summary("czy zamienić część figurki na exp?")] bool itemToExp = false, [Hidden] ulong wid = 0)
            => await UseItemOnCardAsync(itemNumber, wid, detail, itemToExp);

        [Command("użyj")]
        [Alias("uzyj", "use")]
        [Summary("używa przedmiotu na karcie")]
        [Remarks("1 4212 2"), RequireWaifuCommandChannel]
        public async Task UseItemOnCardAsync([Summary("nr przedmiotu z listy s.items")] int itemNumber, [Summary("WID")] ulong wid = 0, [Summary("liczba przedmiotów/link do obrazka/typ gwiazdki")] string detail = "1", [Hidden] bool itemToExp = false)
        {
            if (wid != 0 && await BlockDuringExchangeAsync()) return;

            string attachmentUrl = Context.Message.Attachments.FirstOrDefault()?.Url ?? "";
            if (detail.Equals("att", StringComparison.CurrentCultureIgnoreCase))
            {
                if (Context.Message.Attachments.IsNullOrEmpty())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} wybrano obrazek z załącznika, ale do wiadomości nie dołączono żadnego pliku.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
                detail = attachmentUrl;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, wid);
                var res = await _waifu.UseItemAsync(bUser, Context.User.GetUserNickInGuild(), itemNumber, wid, detail, itemToExp, attachmentUrl);

                if (res.IsError())
                {
                    await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
                    return;
                }
                else if (res.IsActivity())
                {
                    await db.UserActivities.AddAsync(res.Activity.AddMisc($"u:{Context.User.GetUserNickInGuild()}").Build());
                }

                bUser.MarkActivity(_time.Now());

                await SafeReplyAsync("", embed: res.ToEmbedMessage().WithUser(Context.User).Build());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });
            }
        }

        [Command("chce wszystkie waifu")]
        [Alias("i want them all")]
        [Summary("zwiększa pulę postaci o te z mang")]
        [Remarks(""), RequireWaifuCommandChannel]
        public async Task SetCharacterPoolAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateLightAsync(Context.User.Id, _time);
                if (bUser.PoolType != CharacterPoolType.Anime)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} twoja pula postaci została już wcześniej rozszerzona.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                bUser.PoolType = CharacterPoolType.All;

                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"{Context.User.Mention} twoja pula postaci została rozszerzona.".ToEmbedMessage(EMType.Success).Build());

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });
            }
        }

        [Command("lazyp")]
        [Alias("lp")]
        [Summary("otwiera pierwszy pakiet i kolejne pakiety tego samego rodzaju (do 20 kart i wolnego miejsca w kolekcji) z domyślnie ustawionym uwalnianiem aktywnych kc na 1 oraz tagiem wymiana")]
        [Remarks("2 nie Wymiana Ulubione"), RequireAnyCommandChannelOrLevel(200)]
        public async Task OpenPacketLazyModeAsync([Summary("niszcz karty, które są na mniej niż tylu listach życzeń (0 = nie niszcz); pomija karty z twojej listy życzeń")] uint destroyCards = 1, [Summary("czy zamienić uwalnianie na niszczenie?")] bool changeToDestroy = false,
            [Summary("oznacz niezniszczone karty")] string tag = "wymiana", [Summary("oznacz karty z wishlisty")] string tagWishlist = "ulubione", [Summary("czy kc mają być aktywne?")]bool aliveKc = true)
                => await OpenPacketsAsync(1, 1, true, destroyCards, !changeToDestroy, tag, tagWishlist, aliveKc, fillWithSamePacks: true);

        [Command("pakiet")]
        [Alias("pakiet kart", "booster", "booster pack", "pack")]
        [Summary("wypisuje dostępne pakiety/otwiera pakiety(maksymalna suma kart z pakietów do otworzenia to 20)")]
        [Remarks("1 1 tak 2 nie Wymiana Ulubione"), RequireWaifuCommandChannel]
        public async Task OpenPacketAsync([Summary("nr pakietu kart")] int numberOfPack = 0, [Summary("liczba kolejnych pakietów")] int count = 1, [Summary("czy sprawdzić listy życzeń?")] bool checkWishlists = true,
            [Summary("niszcz karty, które są na mniej niż tylu listach życzeń (0 = nie niszcz); pomija karty z twojej listy życzeń")] uint destroyCards = 0, [Summary("czy zamienić niszczenie na uwalnianie?")] bool changeToRelease = false, [Summary("oznacz niezniszczone karty")] string tag = "",
            [Summary("oznacz karty z wishlisty")] string tagWishlist = "", [Summary("czy kc mają być aktywne?")] bool aliveKc = false)
                => await OpenPacketsAsync(numberOfPack, count, checkWishlists, destroyCards, changeToRelease, tag, tagWishlist, aliveKc, fillWithSamePacks: false);

        private async Task OpenPacketsAsync(int numberOfPack, int count, bool checkWishlists, uint destroyCards, bool changeToRelease, string tag,
            string tagWishlist, bool aliveKc, bool fillWithSamePacks)
        {
            if (!string.IsNullOrEmpty(tag) && tag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (!string.IsNullOrEmpty(tagWishlist) && tagWishlist.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                await db.Database.OpenConnectionAsync();
                var bUser = await db.GetUserOrCreateWithBoosterPacksAsync(Context.User.Id, _time);

                if (bUser.GameDeck.BoosterPacks.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz żadnych pakietów.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (numberOfPack == 0)
                {
                    await SafeReplyAsync("", embed: _waifu.GetBoosterPackList(Context.User, Waifu.OrderPacksForNumbering(bUser.GameDeck.BoosterPacks)));
                    return;
                }

                if (bUser.GameDeck.BoosterPacks.Count < numberOfPack || numberOfPack <= 0)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz aż tylu pakietów.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} liczba pakietów do otwarcia musi być większa od zera.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (bUser.GameDeck.BoosterPacks.Count < (count + numberOfPack - 1))
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz tylu pakietów.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var orderedPacks = Waifu.OrderPacksForNumbering(bUser.GameDeck.BoosterPacks);
                var cardsInCollection = await db.CountCardsAsync(bUser.Id);
                if (fillWithSamePacks)
                {
                    var maxCards = (int)Math.Clamp(bUser.GameDeck.MaxNumberOfCards - cardsInCollection, 0, Waifu.MaxCardsFromOpenedPacks);
                    count = Waifu.CountSamePacksToOpen(orderedPacks, numberOfPack - 1, maxCards);
                }

                var packs = orderedPacks.GetRange(numberOfPack - 1, count);
                var cardsCount = packs.Sum(x => x.CardCnt);

                if (cardsCount > Waifu.MaxCardsFromOpenedPacks)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} suma kart z otwieranych pakietów nie może być większa niż dwadzieścia.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (cardsInCollection + cardsCount > bUser.GameDeck.MaxNumberOfCards)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz w kolekcji miejsca na wszystkie karty z tych pakietów (potrzebujesz {Polish.Count(cardsCount, "wolnego miejsca", "wolnych miejsc", "wolnych miejsc")}).".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var mission = bUser.TimeStatuses.FirstOrDefault(x => x.Type == Database.Models.StatusType.DPacket);
                if (mission == null)
                {
                    mission = StatusType.DPacket.NewTimeStatus();
                    bUser.TimeStatuses.Add(mission);
                }

                bUser.MarkActivity(_time.Now());

                var totalCards = new List<Card>();
                var destroyedCards = new List<Card>();
                var charactersOnWishlist = new HashSet<ulong>();
                foreach (var pack in packs)
                {
                    var cards = await _waifu.OpenBoosterPackAsync(Context.User, pack, bUser.PoolType);
                    if (cards.Count < pack.CardCnt)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie udało się otworzyć pakietu. Brak połączenia z Shindenem!".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (pack.CardSourceFromPack != CardSource.Api)
                        mission.Count(_time.Now());

                    if (pack.CardSourceFromPack == CardSource.Activity || pack.CardSourceFromPack == CardSource.Migration)
                    {
                        bUser.Stats.OpenedBoosterPacksActivity += 1;
                    }
                    else
                    {
                        bUser.Stats.OpenedBoosterPacks += 1;
                    }

                    bUser.GameDeck.BoosterPacks.Remove(pack);
                    totalCards.AddRange(cards);
                }

                var characterIds = totalCards.Select(x => x.Character).Distinct().ToList();
                await db.LoadCharacterWishesAsync(bUser.GameDeck, characterIds);
                var allWWCnt = await db.WishlistCountData.AsQueryable().AsNoTracking().Where(x => characterIds.Contains(x.Id)).ToListAsync();
                foreach (var card in totalCards)
                {
                    // a persistent entry stays on the wishlist and does not change the count
                    var removesEntry = bUser.GameDeck.Wishes.FirstOrDefault(x => x.Type == WishlistObjectType.Character
                        && x.ObjectId == card.Character)?.Entry == WishlistEntryType.Normal;

                    if (await bUser.GameDeck.RemoveCharacterFromWishListAsync(card.Character, db))
                    {
                        charactersOnWishlist.Add(card.Character);

                        // zaktualizuj lokalny snapshot, aby kolejne karty tej samej postaci widziały nowy licznik
                        var removed = allWWCnt.FirstOrDefault(x => x.Id == card.Character);
                        if (removed != null && removesEntry && !bUser.GameDeck.WishlistIsPrivate)
                        {
                            removed.Count = Math.Max(0, removed.Count - 1);
                            removed.ACount = Math.Max(0, removed.ACount - 1);
                        }
                    }

                    if (checkWishlists)
                    {
                        bool isOnUserWishlist = charactersOnWishlist.Contains(card.Character);
                        var thisCardWishlistInfo = allWWCnt.FirstOrDefault(x => x.Id == card.Character);
                        var wishlistsCnt = thisCardWishlistInfo?.Count ?? 0;
                        var awishlistsCnt = thisCardWishlistInfo?.ACount ?? 0;
                        var wishlistToDestroy = aliveKc ? awishlistsCnt : wishlistsCnt;
                        if (destroyCards > 0)
                        {
                            if (wishlistToDestroy < destroyCards && !isOnUserWishlist)
                            {
                                destroyedCards.Add(card);
                                card.DestroyOrRelease(bUser, changeToRelease);
                                GameTelemetry.CountDiscardedNewCard(db, card, bUser.Id);
                                continue;
                            }
                        }

                        card.WhoWantsCount = wishlistsCnt;
                        card.AWhoWantsCount = awishlistsCnt;
                        if (!string.IsNullOrEmpty(tag) && !isOnUserWishlist)
                        {
                            var btag = await db.GetTagAsync(_tags, tag, Context.User.Id);
                            if (btag != null) card.Tags.Add(btag);
                        }

                        if (!string.IsNullOrEmpty(tagWishlist) && isOnUserWishlist)
                        {
                            var btag = await db.GetTagAsync(_tags, tagWishlist, Context.User.Id);
                            if (btag != null) card.Tags.Add(btag);
                        }
                    }
                    card.Affection += bUser.GameDeck.AffectionFromKarma();
                    bUser.GameDeck.Cards.Add(card);
                }

                await db.SaveChangesAsync();
                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                string openString = "";
                string packString = $"{count} pakietów";
                if (count == 1) packString = $"pakietu **{packs.First().Name}**";

                bool saveAgain = false;
                foreach (var card in totalCards)
                {
                    if (checkWishlists)
                    {
                        bool isOnUserWishlist = charactersOnWishlist.Contains(card.Character);
                        if (destroyedCards.Any(x => x.Id == card.Id))
                        {
                            openString += "🖤 ";
                        }
                        else
                        {
                            openString += card.ToHeartWishlist(isOnUserWishlist);
                            if (db.AddActivityFromNewCard(card, isOnUserWishlist, _time, bUser, Context.User.GetUserNickInGuild()))
                            {
                                saveAgain = true;
                            }
                        }
                    }
                    openString += $"{card.GetString(false, false, true)}\n";
                }

                if (saveAgain)
                {
                    await db.SaveChangesAsync();
                }

                await db.Database.CloseConnectionAsync();
                await SafeReplyAsync("", embed: $"{Context.User.Mention} z {packString} wypadło:\n\n{openString.TrimToLength()}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("reset")]
        [Alias("restart")]
        [Summary("restartuje kartę SSS do rangi E i dodaje stały bonus")]
        [Remarks("5412"), RequireWaifuCommandChannel]
        public async Task ResetCardAsync([Summary("WID")] ulong id)
        {
            if (await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, id);
                var card = bUser.GameDeck.Cards.FirstOrDefault(x => x.Id == id);

                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (card.Rarity != Rarity.SSS)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta nie ma najwyższego poziomu.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (card.FromFigure)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} tej karty nie można restartować.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (card.Expedition != CardExpedition.None)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta jest na wyprawie!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (card.IsUnusable())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta ma zbyt niską relację, aby dało się ją zrestartować.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                bUser.GameDeck.Karma -= 5;
                bUser.MarkActivity(_time.Now());

                card.Defence = Waifu.RandomizeDefence(Rarity.E);
                card.Attack = Waifu.RandomizeAttack(Rarity.E);
                card.Dere = Waifu.RandomizeDere();
                card.Rarity = Rarity.E;
                card.UpgradesCnt = 2;
                card.RestartCnt += 1;
                card.ExpCnt = 0;

                card.Affection = card.RestartCnt * -0.2;

                _ = card.CalculateCardPower();

                if (card.RestartCnt > 1 && ((card.RestartCnt % 10 == 0 && card.RestartCnt <= 100) || (card.RestartCnt % 30 == 0 && card.RestartCnt <= 1100)))
                {
                    bUser.GameDeck.AddItem(ItemType.SetCustomImage.ToItem());
                }

                await db.SaveChangesAsync();
                _waifu.DeleteCardImageIfExist(card);

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} zrestartował kartę do: {card.GetString(false, false, true)}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("aktualizuj")]
        [Alias("update")]
        [Summary("pobiera dane na temat karty z shindena")]
        [Remarks("5412 nie"), RequireWaifuCommandChannel]
        public async Task UpdateCardAsync([Summary("WID")] ulong id, [Summary("czy przywrócić obrazek ze strony?")] bool defaultImage = false)
        {
            if (await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, id);
                var card = bUser.GameDeck.Cards.FirstOrDefault(x => x.Id == id);

                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (defaultImage)
                {
                    if (Dir.IsLocal(card.CustomImage))
                    {
                        if (File.Exists(card.CustomImage))
                            File.Delete(card.CustomImage);
                    }
                    card.CustomImage = null;
                }

                _ = card.RecoverFatigue(_time);
                _ = card.CalculateCardPower();

                _waifu.DeleteCardImageIfExist(card);

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                try
                {
                    await card.Update(Context.User, _shclient, defaultImage);

                    var wish = await db.GameDecks.AsQueryable().Include(x => x.User).AsNoTracking().Where(x => !x.WishlistIsPrivate && x.Wishes.Any(c => c.Type == WishlistObjectType.Character && c.ObjectId == card.Character)).ToListAsync();
                    var aCount = wish.Count(x => x.IsUserActive(_time.Now()));
                    var wCount = wish.Count;

                    await db.WishlistCountData.CreateOrChangeWishlistCountByAsync(card.Character, card.Name, wCount, aCount, true);

                    await db.SaveChangesAsync();

                    await SafeReplyAsync("", embed: $"{Context.User.Mention} zaktualizował kartę: {card.GetString(false, false, true)}.".ToEmbedMessage(EMType.Success).Build());
                }
                catch (Exception ex)
                {
                    if (ex is CharacterInfoException { NotFound: true })
                        _logger.Log($"Waifu: card update {id}: {ex.Message}");
                    else
                        _logger.LogError($"Waifu: card update {id}: {(ex is CharacterInfoException ? ex.Message : ex.ToString())}");

                    await db.SaveChangesAsync();
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} {CardUpdateFailed(ex)}".ToEmbedMessage(EMType.Error).Build());
                }
            }
        }

        [Command("ulepsz")]
        [Alias("upgrade")]
        [Summary("ulepsza kartę na lepszą jakość")]
        [Remarks("5412"), RequireWaifuCommandChannel]
        public async Task UpgradeCardAsync([Summary("WID karty do ulepszenia")] ulong id, [Summary("WID karty do poświęcenia")] ulong cardToSac = 0, [Summary("Czy zwiększyć moc obecnej zamiast ulepszyć? (tylko ultimate)")] bool overflow = false)
        {
            if (_session.SessionExist(Context.User, typeof(ExchangeSession)))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} znajdujesz się obecnie w trakcie wymiany.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, id, cardToSac);
                var card = bUser.GameDeck.Cards.FirstOrDefault(x => x.Id == id);

                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (card.Rarity == Rarity.SSS && card.Quality == Quality.Broken)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta ma już najwyższy poziom.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (card.Expedition != CardExpedition.None)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta jest na wyprawie!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (card.UpgradesCnt < 1 && card.Quality == Quality.Broken)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta nie ma już dostępnych ulepszeń.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (card.ExpCnt < card.ExpToUpgrade())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta ma za mało punktów doświadczenia ({card.ExpCnt:F}/{card.ExpToUpgrade():F}).".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (card.UpgradesCnt < 5 && card.Rarity == Rarity.SS)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta ma za mało ulepszeń (wymagane: 5).".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (!card.CanGiveBloodOrUpgradeToSSS() && card.Rarity == Rarity.SS)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta ma zbyt małą relację, aby ją ulepszyć.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                var isUltimate = card.Quality != Quality.Broken;
                var rarityBefore = card.GetCardRealRarity();
                var attackBefore = card.GetAttackWithBonus();
                var defenceBefore = card.GetDefenceWithBonus();

                if (card.Quality != Quality.Broken)
                {
                    if (card.GetEffectiveQuality() == Quality.Omega)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} tej karty nie można już ulepszyć.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (cardToSac == 0)
                    {
                        var fig = bUser.GameDeck.Figures.FirstOrDefault(x => x.IsFocus);
                        if (fig == null)
                        {
                            await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz aktywnej figurki.".ToEmbedMessage(EMType.Error).Build());
                            return;
                        }

                        if (fig.IsComplete)
                        {
                            await SafeReplyAsync("", embed: $"{Context.User.Mention} z tej figurki powstała już karta.".ToEmbedMessage(EMType.Error).Build());
                            return;
                        }

                        if (!fig.CanCreateUltimateCard())
                        {
                            await SafeReplyAsync("", embed: $"{Context.User.Mention} twoja figurka nie ma wszystkich części lub wystarczająco doświadczenia.".ToEmbedMessage(EMType.Error).Build());
                            return;
                        }

                        var figureBlockReason = card.GetUltimateUpgradeBlockReason(fig.GetAvgQuality(), true);
                        if (figureBlockReason != null)
                        {
                            await SafeReplyAsync("", embed: $"{Context.User.Mention} {figureBlockReason}".ToEmbedMessage(EMType.Error).Build());
                            return;
                        }

                        bUser.GameDeck.Figures.Remove(fig);
                    }
                    else
                    {
                        var cardSac = bUser.GameDeck.Cards.FirstOrDefault(x => x.Id == cardToSac);
                        if (cardSac == null)
                        {
                            await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty.".ToEmbedMessage(EMType.Error).Build());
                            return;
                        }

                        var sacBlockReason = cardSac.GetUpgradeSacrificeBlockReason(card, _tags.HasTag(cardSac, Services.PocketWaifu.TagType.Favorite));
                        if (sacBlockReason != null)
                        {
                            await SafeReplyAsync("", embed: $"{Context.User.Mention} {sacBlockReason}".ToEmbedMessage(EMType.Error).Build());
                            return;
                        }

                        var qualityBlockReason = card.GetUltimateUpgradeBlockReason(cardSac.GetEffectiveQuality(), false);
                        if (qualityBlockReason != null)
                        {
                            await SafeReplyAsync("", embed: $"{Context.User.Mention} {qualityBlockReason}".ToEmbedMessage(EMType.Error).Build());
                            return;
                        }

                        var figure = bUser.GameDeck.Figures.FirstOrDefault(x => x.CreatedCardId == cardToSac);
                        if (figure == null)
                        {
                            await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz figurki tej karty.".ToEmbedMessage(EMType.Error).Build());
                            return;
                        }

                        bUser.GameDeck.Cards.Remove(cardSac);
                        bUser.GameDeck.Figures.Remove(figure);
                    }

                    card.ApplyUltimateUpgrade(overflow);
                }
                else
                {
                    ++bUser.Stats.UpgaredCards;
                    bUser.GameDeck.Karma += 1;

                    card.Defence = _waifu.GetDefenceAfterLevelUp(card.Rarity, card.Defence);
                    card.Attack = _waifu.GetAttactAfterLevelUp(card.Rarity, card.Attack);
                    card.UpgradesCnt -= card.Rarity == Rarity.SS ? 5 : 1;
                    card.Rarity = --card.Rarity;
                    card.Affection += 1;
                    card.ExpCnt = 0;

                    _ = card.CalculateCardPower();

                    if (card.Rarity == Rarity.SSS)
                    {
                        if (card.RestartCnt < 1)
                        {
                            if (bUser.Stats.UpgradedToSSS % 10 == 0)
                            {
                                bUser.GameDeck.AddItem(ItemType.SetCustomImage.ToItem());
                            }
                            ++bUser.Stats.UpgradedToSSS;
                        }

                        await db.UserActivities.AddAsync(new Services.UserActivityBuilder(_time).WithUser(bUser, Context.User)
                            .WithCard(card).WithType(Database.Models.ActivityType.CreatedSSS).Build());
                    }
                }

                bUser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();
                _waifu.DeleteCardImageIfExist(card);

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                var change = isUltimate
                    ? $"jakość **{rarityBefore} → {card.GetCardRealRarity()}**"
                    : $"**{rarityBefore} → {card.GetCardRealRarity()}**, 🔥 {attackBefore} → {card.GetAttackWithBonus()}, 🛡 {defenceBefore} → {card.GetDefenceWithBonus()}";
                await SafeReplyAsync("", embed: $"{Context.User.Mention} ulepszył kartę {card.GetString(false, false, true, hideStats: true)}: {change}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        // without ids the cards tagged as trash are discarded
        private async Task<User> LoadForDiscardingAsync(Database.DatabaseContext db, ulong[] ids)
        {
            var user = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, ids);
            if (ids.IsNullOrEmpty())
            {
                var trashTag = _tags.GetTagId(Services.PocketWaifu.TagType.TrashBin);
                await db.LoadCardsAsync(user.GameDeck, x => x.Tags.Any(t => t.Id == trashTag));
            }
            return user;
        }

        [Command("uwolnij")]
        [Alias("release", "puśmje")]
        [Summary("uwalnia posiadaną kartę(niepodanie kart, uwalnia te oznaczone jako kosz)")]
        [Remarks("5412 5413"), RequireWaifuCommandChannel]
        public async Task ReleaseCardAsync([Summary("WIDs")] params ulong[] ids)
        {
            if (await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await LoadForDiscardingAsync(db, ids);
                var res = _waifu.DestroyOrReleaseCards(bUser, ids, true, _tags.GetTagId(Services.PocketWaifu.TagType.TrashBin));

                if (res.IsError())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} {res.Message}".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} {res.Message}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("zniszcz")]
        [Alias("destroy")]
        [Summary("niszczy posiadaną kartę(niepodanie kart, niszczy te oznaczone jako kosz)")]
        [Remarks("5412"), RequireWaifuCommandChannel]
        public async Task DestroyCardAsync([Summary("WIDs")] params ulong[] ids)
        {
            if (await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await LoadForDiscardingAsync(db, ids);
                var res = _waifu.DestroyOrReleaseCards(bUser, ids, false, _tags.GetTagId(Services.PocketWaifu.TagType.TrashBin));

                if (res.IsError())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} {res.Message}".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} {res.Message}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("skrzynia")]
        [Alias("chest")]
        [Summary("przenosi doświadczenie ze skrzyni do karty lub figurki gdy podane wid 0 (kosztuje CT)")]
        [Remarks("2154 10"), RequireWaifuCommandChannel]
        public async Task TransferExpFromChestAsync([Summary("WID")] ulong id, [Summary("ilość doświadczenia")] uint exp)
        {
            if (id != 0 && await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, id);
                if (bUser.GameDeck.ExpContainer.Level == ExpContainerLevel.Disabled)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz jeszcze skrzyni doświadczenia.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                Figure focusedFigure = null;
                if (id == 0)
                {
                    focusedFigure = bUser.GameDeck.Figures.FirstOrDefault(x => x.IsFocus);
                    if (focusedFigure == null)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz aktywnej figurki.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                }

                Card card = null;
                if (focusedFigure == null)
                {
                    card = bUser.GameDeck.Cards.FirstOrDefault(x => x.Id == id);
                    if (card == null)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                }

                var maxExpInOneTime = bUser.GameDeck.ExpContainer.GetMaxExpTransferToCard();
                if (maxExpInOneTime != -1 && exp > maxExpInOneTime)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} na tym poziomie możesz jednorazowo przelać tylko {maxExpInOneTime} doświadczenia.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (bUser.GameDeck.ExpContainer.ExpCount < exp)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz wystarczającej ilości doświadczenia.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var cost = bUser.GameDeck.ExpContainer.GetTransferCTCost();
                if (bUser.GameDeck.CTCnt < cost)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz wystarczającej liczby CT (wymagane: {cost}).".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (focusedFigure == null)
                {
                    card.ExpCnt += exp * (card.FromFigure ? 0.5 : 1);
                }
                else
                {
                    focusedFigure.ExpCnt += exp;
                }

                bUser.GameDeck.ExpContainer.ExpCount -= exp;
                bUser.GameDeck.CTCnt -= cost;

                bUser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                var target = focusedFigure == null ? $"kartę {card.GetString(false, false, true)}" : "aktywną figurkę";
                var transferred = focusedFigure == null && card.FromFigure ? exp * 0.5 : exp;
                await SafeReplyAsync("", embed: $"{Context.User.Mention} przeniesiono {transferred:0.##} pkt doświadczenia na {target}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("tworzenie skrzyni")]
        [Alias("make chest")]
        [Summary("tworzy lub ulepsza skrzynię doświadczenia")]
        [Remarks("2154"), RequireWaifuCommandChannel]
        public async Task CreateChestAsync([Summary("WIDs")] params ulong[] ids)
        {
            if (await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, ids);
                var cardsToSac = bUser.GetCards(ids).ToList();

                if (cardsToSac.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takich kart.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                foreach (var card in cardsToSac)
                {
                    if (card.Rarity != Rarity.SSS)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} karta {card.GetString(false, false, true)} nie jest kartą SSS.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    _ = card.RecoverFatigue(_time);
                    if (card.IsProtectedFromDiscarding(_tags))
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} karty {card.GetString(false, false, true)} nie można poświęcić ({CardExtension.ProtectedFromDiscardingInfo}).".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                }

                long cardNeeded = bUser.GameDeck.ExpContainer.GetChestUpgradeCostInCards();
                long bloodNeeded = bUser.GameDeck.ExpContainer.GetChestUpgradeCostInBlood();
                if (cardNeeded == -1 || bloodNeeded == -1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie można bardziej ulepszyć skrzyni.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (cardsToSac.Count < cardNeeded)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} podałeś za mało kart SSS (wymagane: {cardNeeded}).".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var bloodYour = bUser.GameDeck.Items.FirstOrDefault(x => x.Type == ItemType.BetterIncreaseUpgradeCnt);
                var bloodWaifu = bUser.GameDeck.Items.FirstOrDefault(x => x.Type == ItemType.BloodOfYourWaifu);
                if (bloodYour is null && bloodWaifu is null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz kropel krwi.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var totalBlood = (bloodYour?.Count ?? 0) + (bloodWaifu?.Count ?? 0);
                if (totalBlood < bloodNeeded)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz wystarczającej liczby kropel krwi (wymagane: {bloodNeeded}).".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var toRemoveYour = ((bloodYour?.Count ?? 0) -  bloodNeeded) >= 0 ? bloodNeeded : (bloodYour?.Count ?? 0);
                if (toRemoveYour > 0)
                {
                    bloodYour.Count -= toRemoveYour;
                    if (bloodYour.Count <= 0)
                        bUser.GameDeck.Items.Remove(bloodYour);

                    bloodNeeded -= toRemoveYour;
                }

                var toRemoveWaifu = ((bloodWaifu?.Count ?? 0) -  bloodNeeded) >= 0 ? bloodNeeded : (bloodWaifu?.Count ?? 0);
                if (toRemoveWaifu > 0)
                {
                    bloodWaifu.Count -= toRemoveWaifu;
                    if (bloodWaifu.Count <= 0)
                        bUser.GameDeck.Items.Remove(bloodWaifu);
                }

                for (int i = 0; i < cardNeeded; i++)
                    bUser.GameDeck.Cards.Remove(cardsToSac[i]);

                ++bUser.GameDeck.ExpContainer.Level;
                bUser.GameDeck.Karma -= 15;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                string action = bUser.GameDeck.ExpContainer.Level == ExpContainerLevel.Level1 ? "otrzymałeś" : "ulepszyłeś";
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {action} skrzynię doświadczenia.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("lazyc")]
        [Alias("lc")]
        [Summary("dostajesz jedną darmową kartę z domyślnie ustawionym niszczeniem kc na 1 oraz tagiem wymiana")]
        [Remarks("3 nie Wymiana Ulubione"), RequireAnyCommandChannelLevelOrNitro(40)]
        public async Task GetLazyFreeCardAsync([Summary("niszcz karty, które są na mniej niż tylu listach życzeń (0 = nie niszcz); pomija karty z twojej listy życzeń")] uint destroyCards = 1,
            [Summary("czy zamienić niszczenie na uwalnianie?")] bool changeToRelease = false, [Summary("oznacz niezniszczone karty")] string tag = "wymiana", [Summary("oznacz karty z wishlisty")] string tagWishlist = "ulubione")
                => await GetFreeCardAsync(destroyCards, changeToRelease, tag, tagWishlist);

        [Command("karta+")]
        [Alias("free card")]
        [Summary("dostajesz jedną darmową kartę")]
        [Remarks("3 nie Wymiana Ulubione"), RequireAnyCommandChannelLevelOrNitro(40)]
        public async Task GetFreeCardAsync([Summary("niszcz karty, które są na mniej niż tylu listach życzeń (0 = nie niszcz); pomija karty z twojej listy życzeń")] uint destroyCards = 0,
            [Summary("czy zamienić niszczenie na uwalnianie?")] bool changeToRelease = false, [Summary("oznacz niezniszczone karty")] string tag = "", [Summary("oznacz karty z wishlisty")] string tagWishlist = "")
        {
            if (!string.IsNullOrEmpty(tag) && tag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (!string.IsNullOrEmpty(tagWishlist) && tagWishlist.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateWithUltimateCardsAsync(Context.User.Id, _time);
                var freeCard = botuser.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.Card);
                if (freeCard == null)
                {
                    freeCard = StatusType.Card.NewTimeStatus();
                    botuser.TimeStatuses.Add(freeCard);
                }

                var ns = freeCard.Sub(TimeSpan.FromHours(botuser.GameDeck.GetFreeCardCooldownReductionHours()));

                if (ns.IsActive(_time.Now()))
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} możesz otrzymać następną darmową kartę dopiero {ns.EndsAt.ToRemTime()}!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (await db.CountCardsAsync(botuser.Id) + 1 > botuser.GameDeck.MaxNumberOfCards)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz już miejsca na kolejną kartę!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var mission = botuser.TimeStatuses.FirstOrDefault(x => x.Type == Database.Models.StatusType.WCardPlus);
                if (mission == null)
                {
                    mission = StatusType.WCardPlus.NewTimeStatus();
                    botuser.TimeStatuses.Add(mission);
                }
                mission.Count(_time.Now());

                freeCard.EndsAt = _time.Now().AddHours(UserExtension.FreeCardCooldownHours);

                var character = await _waifu.GetRandomCharacterAsync(botuser.PoolType);
                if (character.CharInfo == null)
                {
                    _logger.LogError($"Waifu: card+ random character: {character.Code}");
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} {NoCardFromShinden}".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                botuser.MarkActivity(_time.Now());
                var card = _waifu.GenerateNewCard(Context.User, character.CharInfo,
                    new List<Rarity>() { Rarity.SS, Rarity.S, Rarity.A });

                await db.LoadCharacterWishAsync(botuser.GameDeck, card.Character);
                bool isOnUserWishlist = await botuser.GameDeck.RemoveCharacterFromWishListAsync(card.Character, db);
                card.Affection += botuser.GameDeck.AffectionFromKarma();
                card.Source = CardSource.Daily;

                var wishlists = db.GameDecks.AsQueryable().Include(x => x.User).AsNoTracking().Where(x => !x.WishlistIsPrivate && x.Wishes.Any(c => c.Type == WishlistObjectType.Character && c.ObjectId == card.Character)).ToList();
                card.AWhoWantsCount = wishlists.Count(x => x.IsUserActive(_time.Now()));
                card.WhoWantsCount = wishlists.Count;

                if (destroyCards > 0 && card.WhoWantsCount < destroyCards && !isOnUserWishlist)
                {
                    card.DestroyOrRelease(botuser, changeToRelease);
                    GameTelemetry.CountDiscardedNewCard(db, card, botuser.Id);
                }
                else
                {
                    if (!string.IsNullOrEmpty(tag) && !isOnUserWishlist)
                    {
                        var btag = await db.GetTagAsync(_tags, tag, Context.User.Id);
                        if (btag != null) card.Tags.Add(btag);
                    }

                    if (!string.IsNullOrEmpty(tagWishlist) && isOnUserWishlist)
                    {
                        var btag = await db.GetTagAsync(_tags, tagWishlist, Context.User.Id);
                        if (btag != null) card.Tags.Add(btag);
                    }

                    botuser.GameDeck.Cards.Add(card);
                }

                await db.SaveChangesAsync();

                bool cardDestroyed = card.WhoWantsCount < destroyCards && !isOnUserWishlist && destroyCards > 0;
                string wishStr = cardDestroyed ? "🖤 " : card.ToHeartWishlist(isOnUserWishlist);

                if (db.AddActivityFromNewCard(card, isOnUserWishlist, _time, botuser, Context.User.GetUserNickInGuild()))
                {
                    await db.SaveChangesAsync();
                }

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} otrzymałeś {wishStr}{card.GetString(false, false, true)}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("rynek")]
        [Alias("market")]
        [Summary("udajesz się na rynek z wybraną przez Ciebie kartą, aby pohandlować")]
        [Remarks("2145"), RequireWaifuCommandChannel]
        public async Task GoToMarketAsync([Summary("WID")] ulong wid)
        {
            if (await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, wid);
                if (botuser.GameDeck.IsMarketDisabled())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} wszyscy na twój widok się rozbiegli, nic dziś nie zdziałasz.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var card = botuser.GameDeck.Cards.FirstOrDefault(x => x.Id == wid);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (card.Expedition != CardExpedition.None)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta jest na wyprawie!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (card.IsUnusable())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ktoś, kto Cię nienawidzi, nie pomoże Ci w niczym.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var market = botuser.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.Market);
                if (market == null)
                {
                    market = StatusType.Market.NewTimeStatus();
                    botuser.TimeStatuses.Add(market);
                }

                if (market.IsActive(_time.Now()))
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} możesz udać się ponownie na rynek {market.EndsAt.ToRemTime()}!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var mission = botuser.TimeStatuses.FirstOrDefault(x => x.Type == Database.Models.StatusType.DMarket);
                if (mission == null)
                {
                    mission = Database.Models.StatusType.DMarket.NewTimeStatus();
                    botuser.TimeStatuses.Add(mission);
                }
                mission.Count(_time.Now());

                int nextMarket = 20 - (int)(botuser.GameDeck.Karma / 100);
                if (nextMarket > 22) nextMarket = 22;
                if (nextMarket < 4) nextMarket = 4;

                if (botuser.GameDeck.Karma >= 3000)
                {
                    int tK = (int)(botuser.GameDeck.Karma - 2000) / 1000;
                    nextMarket -= tK;

                    if (nextMarket < 1)
                        nextMarket = 1;
                }

                int itemCnt = 1 + (int)(card.Affection / 15);
                itemCnt += (int)(botuser.GameDeck.Karma / 180);
                if (itemCnt > 10) itemCnt = 10;
                if (itemCnt < 1) itemCnt = 1;

                if (card.CanGiveRing()) ++itemCnt;
                if (botuser.GameDeck.CanCreateAngel()) ++itemCnt;
                itemCnt += card.GetMarketBonusFromUltimate();

                market.EndsAt = _time.Now().AddHours(nextMarket);
                card.Affection += 0.1;

                _ = card.CalculateCardPower();

                string reward = "";
                for (int i = 0; i < itemCnt; i++)
                {
                    var itmType = _waifu.RandomizeItemFromMarket();
                    var item = itmType.ToItem(1);

                    if (card.FromFigure)
                    {
                        if (Services.Fun.TakeATry(5d))
                        {
                            item = _waifu.RandomizeItemFromMarketUlt(card);
                        }
                        else if (Services.Fun.TakeATry(1d))
                        {
                            item = ItemType.IncreaseUltimateHealthBig.ToItem();
                        }
                    }
                    botuser.GameDeck.AddItem(item);

                    reward += $"+{item.Name}\n";
                }

                if (Services.Fun.TakeATry(30d))
                {
                    botuser.GameDeck.CTCnt += 1;
                    reward += "\nUps, twoja waifu się potknęła, a Ty się jeszcze z tego cieszysz. (+1 CT)\n";

                    if (Services.Fun.TakeATry(20d))
                    {
                        var bitem = ItemType.BloodOfYourWaifu.ToItem();
                        botuser.GameDeck.AddItem(bitem);

                        reward += $"+{bitem.Name}";
                    }
                }

                botuser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} udało Ci się zdobyć:\n\n{reward}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("czarny rynek")]
        [Alias("black market")]
        [Summary("udajesz się na czarny rynek z wybraną przez Ciebie kartą, wolałbym nie wiedzieć co tam będziesz robić")]
        [Remarks("2145"), RequireWaifuCommandChannel]
        public async Task GoToBlackMarketAsync([Summary("WID")] ulong wid)
        {
            if (await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, wid);
                if (botuser.GameDeck.IsBlackMarketDisabled())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} halo koleżko, to nie miejsce dla Ciebie!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var card = botuser.GameDeck.Cards.FirstOrDefault(x => x.Id == wid);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (card.Expedition != CardExpedition.None)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta jest na wyprawie!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var market = botuser.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.Market);
                if (market == null)
                {
                    market = StatusType.Market.NewTimeStatus();
                    botuser.TimeStatuses.Add(market);
                }

                if (market.IsActive(_time.Now()))
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} możesz udać się ponownie na czarny rynek {market.EndsAt.ToRemTime()}!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var mission = botuser.TimeStatuses.FirstOrDefault(x => x.Type == Database.Models.StatusType.DMarket);
                if (mission == null)
                {
                    mission = Database.Models.StatusType.DMarket.NewTimeStatus();
                    botuser.TimeStatuses.Add(mission);
                }
                mission.Count(_time.Now());

                int nextMarket = 20 + (int)(botuser.GameDeck.Karma / 100);
                if (nextMarket > 22) nextMarket = 22;
                if (nextMarket < 4) nextMarket = 4;

                if (botuser.GameDeck.Karma <= -3000)
                {
                    int tK = (int)(botuser.GameDeck.Karma + 2000) / 1000;
                    nextMarket += tK;

                    if (nextMarket < 1)
                        nextMarket = 1;
                }

                int itemCnt = 1 + (int)(card.Affection / 15);
                itemCnt -= (int)(botuser.GameDeck.Karma / 180);
                if (itemCnt > 10) itemCnt = 10;
                if (itemCnt < 1) itemCnt = 1;

                if (card.CanGiveBloodOrUpgradeToSSS()) ++itemCnt;
                if (botuser.GameDeck.CanCreateDemon()) ++itemCnt;
                itemCnt += card.GetMarketBonusFromUltimate();

                market.EndsAt = _time.Now().AddHours(nextMarket);
                card.Affection -= 0.2;

                _ = card.CalculateCardPower();

                string reward = "";
                for (int i = 0; i < itemCnt; i++)
                {
                    var itmType = _waifu.RandomizeItemFromBlackMarket();
                    var item = itmType.ToItem(1);

                    if (card.FromFigure)
                    {
                        if (Services.Fun.TakeATry(5d))
                        {
                            item = _waifu.RandomizeItemFromMarketUlt(card);
                        }
                        else if (Services.Fun.TakeATry(1d))
                        {
                            item = ItemType.IncreaseUltimateHealthBig.ToItem();
                        }
                    }
                    botuser.GameDeck.AddItem(item);

                    reward += $"+{item.Name}\n";
                }

                botuser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botuser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} udało Ci się zdobyć:\n\n{reward}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("poświęć")]
        [Alias("sacrifice", "poswiec", "poświec", "poświeć", "poswięć", "poswieć")]
        [Summary("dodaje exp do karty, poświęcając kilka innych")]
        [Remarks("5412 5411 5410"), RequireWaifuCommandChannel]
        public async Task SacraficeCardMultiAsync([Summary("WID (do ulepszenia)")] ulong idToUp, [Summary("WIDs (do poświęcenia)")] params ulong[] idsToSac)
        {
            if (await BlockDuringExchangeAsync()) return;

            if (idsToSac.Any(x => x == idToUp))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} podałeś ten sam WID do ulepszenia i zniszczenia.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, idsToSac.Append(idToUp).ToArray());

                var cardToUp = bUser.GetCard(idToUp);
                var cardsToSac = bUser.GetCards(idsToSac).ToList();

                if (cardsToSac.Count < 1 || cardToUp == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (cardToUp.InCage)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta znajduje się w klatce.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (cardToUp.Expedition != CardExpedition.None)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta jest na wyprawie!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                double totalExp = 0;
                var broken = new List<Card>();
                foreach (var card in cardsToSac)
                {
                    _ = card.RecoverFatigue(_time);
                    if (card.IsProtectedFromDiscarding(_tags))
                    {
                        broken.Add(card);
                        continue;
                    }

                    ++bUser.Stats.SacraficeCards;
                    bUser.GameDeck.Karma -= 0.28;

                    var exp = _waifu.GetExpToUpgrade(cardToUp, card);
                    cardToUp.Affection += 0.07;
                    cardToUp.ExpCnt += exp;
                    totalExp += exp;

                    bUser.GameDeck.Cards.Remove(card);
                    _waifu.DeleteCardImageIfExist(card, false);
                }

                _ = cardToUp.CalculateCardPower();

                bUser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                if (cardsToSac.Count > broken.Count)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ulepszył kartę: {cardToUp.GetString(false, false, true)} o {totalExp:F} exp.".ToEmbedMessage(EMType.Success).Build());
                }

                if (broken.Count > 0)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie udało się poświęcić {Polish.Count(broken.Count, "karty", "kart", "kart")} ({CardExtension.ProtectedFromDiscardingInfo}).".ToEmbedMessage(EMType.Error).Build());
                }
            }
        }

        [Command("klatka")]
        [Alias("cage")]
        [Summary("otwiera klatkę z kartami (sprecyzowanie wid wyciąga tylko jedną kartę)")]
        [Remarks(""), RequireWaifuCommandChannel]
        public async Task OpenCageAsync([Summary("WID")] ulong wid = 0)
        {
            var user = Context.User as SocketGuildUser;
            if (user == null) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(user.Id, _time);
                await db.LoadCardsAsync(bUser.GameDeck, x => x.InCage);
                var cardsInCage = bUser.GameDeck.Cards.Where(x => x.InCage);

                var cntIn = cardsInCage.Count();
                if (cntIn < 1)
                {
                    await SafeReplyAsync("", embed: $"{user.Mention} nie posiadasz kart w klatce.".ToEmbedMessage(EMType.Info).Build());
                    return;
                }

                if (wid == 0)
                {
                    bUser.GameDeck.Karma += 0.01;

                    var cageList = cardsInCage.ToList();
                    var nick = (user.Nickname ?? user.GlobalName) ?? user.Username;

                    // pobierz dane postaci równolegle (z ograniczeniem), zamiast sekwencyjnych żądań w pętli
                    var charInfos = new Dictionary<ulong, Sden.Models.ICharacterInfo>();
                    var fetches = await BoundedParallel.SelectAsync(cageList, BoundedParallel.ShindenLookups,
                        async card => (Character: card.Character, Info: await _shinden.GetCharacterInfoAsync(card.Character)));
                    foreach (var fetched in fetches)
                        if (fetched.Info != null) charInfos[fetched.Character] = fetched.Info;

                    foreach (var card in cageList)
                    {
                        card.InCage = false;

                        if (charInfos.TryGetValue(card.Character, out var charInfo)
                            && charInfo?.Points != null
                            && charInfo.Points.Any(x => x.Name.Equals(nick)))
                        {
                            card.Affection += 0.8;
                        }

                        var span = _time.Now() - card.CreationDate;
                        if (span.TotalDays > 5) card.Affection -= (int)span.TotalDays * 0.1;

                        _ = card.CalculateCardPower();
                    }
                }
                else
                {
                    var thisCard = cardsInCage.FirstOrDefault(x => x.Id == wid);
                    if (thisCard == null)
                    {
                        await SafeReplyAsync("", embed: $"{user.Mention} taka karta nie znajduje się w twojej klatce.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    bUser.GameDeck.Karma -= 0.1;
                    thisCard.InCage = false;
                    cntIn = 1;

                    var span = _time.Now() - thisCard.CreationDate;
                    if (span.TotalDays > 5) thisCard.Affection -= (int)span.TotalDays * 0.1;

                    _ = thisCard.CalculateCardPower();

                    foreach (var card in cardsInCage)
                    {
                        if (card.Id != thisCard.Id)
                            card.Affection -= 0.3;

                        _ = card.CalculateCardPower();
                    }
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{user.Mention} wyciągnął {Polish.Count(cntIn, "kartę", "karty", "kart")} z klatki.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("żusuń")]
        [Alias("wremove", "zusuń", "żusun", "zusun")]
        [Summary("usuwa karty/tytuły/postacie z listy życzeń")]
        [Remarks("karta 4212 21452"), RequireWaifuCommandChannel]
        public async Task RemoveFromWishlistAsync([Summary("typ (p - postać, t - tytuł, c - karta)")] WishlistObjectType type, [Summary("IDs/WIDs")] params ulong[] ids)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                var objs = bUser.GameDeck.Wishes.Where(x => x.Type == type && ids.Any(c => c == x.ObjectId)).ToList();
                if (objs.Count < 1)
                {
                    await SafeReplyAsync("", embed: "Nie posiadasz takich pozycji na liście życzeń!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                foreach (var obj in objs)
                {
                    if (obj.AffectsWishlistCount() && !bUser.GameDeck.WishlistIsPrivate)
                        await db.CreateOrChangeWishlistCountByAsync(obj.ObjectId, obj.ObjectName, -1, -1);

                    bUser.GameDeck.Wishes.Remove(obj);
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} usunął z listy życzeń {Polish.Count(objs.Count, "pozycję", "pozycje", "pozycji")}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("żdodaj")]
        [Alias("wadd", "zdodaj")]
        [Summary("dodaje tytuł/postać do listy życzeń")]
        [Remarks("postać 4212 1234"), RequireWaifuCommandChannel]
        public async Task AddToWishlistAsync([Summary("typ (p - postać, t - tytuł)")] WishlistObjectType type, [Summary("IDs/WIDs")] params ulong[] ids)
        {
            ids = ids.Distinct().ToArray();
            if (type == WishlistObjectType.Card)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} dodawanie kart do listy życzeń nie jest już wspierane!".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            try
            {
                using (var db = new Database.DatabaseContext(Config))
                {
                    var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                    var alreadyOnList = ids.Where(id => bUser.GameDeck.Wishes.Any(x => x.Type == type && x.ObjectId == id)).ToList();

                    var objl = ids.Except(alreadyOnList).Select(id => new WishlistObject
                    {
                        Entry = WishlistEntryType.Normal,
                        ObjectId = id,
                        Type = type
                    }).ToList();

                    // every entry is checked first, so the player sees all the rejected ones at once
                    var notFound = new List<ulong>();
                    var noConnection = new List<ulong>();
                    if (type == WishlistObjectType.Title)
                    {
                        var titleInfos = await BoundedParallel.SelectAsync(objl, BoundedParallel.ShindenLookups, x => _shclient.Title.GetInfoAsync(x.ObjectId));
                        foreach (var (obj, res1) in objl.Zip(titleInfos))
                        {
                            if (!res1.IsSuccessStatusCode())
                            {
                                (res1.Code == System.Net.HttpStatusCode.NotFound ? notFound : noConnection).Add(obj.ObjectId);
                                continue;
                            }
                            obj.ObjectName = res1.Body.Title;
                        }
                    }
                    else if (type == WishlistObjectType.Character)
                    {
                        var characterInfos = await BoundedParallel.SelectAsync(objl, BoundedParallel.ShindenLookups, x => _shinden.GetCharacterInfoAsync(x.ObjectId));
                        foreach (var (obj, charInfo) in objl.Zip(characterInfos))
                        {
                            if (charInfo == null)
                            {
                                notFound.Add(obj.ObjectId);
                                continue;
                            }
                            obj.ObjectName = charInfo.ToString();
                        }
                    }

                    if (alreadyOnList.Count > 0 || notFound.Count > 0 || noConnection.Count > 0)
                    {
                        await SafeReplyAsync("", embed: WishlistAddRejected(type, ids.Length, alreadyOnList, notFound, noConnection).ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    foreach (var obj in objl)
                    {
                        if (!bUser.GameDeck.WishlistIsPrivate)
                        {
                            if (type == WishlistObjectType.Title)
                            {
                                await db.UserActivities.AddAsync(new Services.UserActivityBuilder(_time).AddMisc($"t:{obj.ObjectName}")
                                    .WithUser(bUser, Context.User).WithType(Database.Models.ActivityType.AddedToWishlistTitle, obj.ObjectId).Build());
                            }
                            else if (type == WishlistObjectType.Character)
                            {
                                await db.CreateOrChangeWishlistCountByAsync(obj.ObjectId, obj.ObjectName);
                                await db.UserActivities.AddAsync(new Services.UserActivityBuilder(_time).AddMisc($"c:{obj.ObjectName.Trim()}")
                                    .WithUser(bUser, Context.User).WithType(Database.Models.ActivityType.AddedToWishlistCharacter, obj.ObjectId).Build());
                            }
                        }
                        bUser.GameDeck.Wishes.Add(obj);
                    }

                    var response = ids.Length <= 1 ? objl.FirstOrDefault()?.ObjectName ?? ""
                        : type == WishlistObjectType.Title ? Polish.Count(ids.Length, "tytuł", "tytuły", "tytułów") : $"{ids.Length} postaci";
                    bUser.MarkActivity(_time.Now());

                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                    await SafeReplyAsync("", embed: $"{Context.User.Mention} dodał do listy życzeń: {response}".ToEmbedMessage(EMType.Success).Build());
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Waifu: wishlist add u{Context.User.Id}: {ex}");
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie udało się dodać do listy życzeń. Spróbuj ponownie za chwilę.".ToEmbedMessage(EMType.Error).Build());
            }
        }

        [Command("żdodajs")]
        [Alias("wadds", "zdodajs")]
        [Summary("dodaje tytuł/postać do listy życzeń jako wpis niekasujący się")]
        [Remarks("postać 4212"), RequireWaifuCommandChannel]
        public async Task AddToWishlistStaticAsync([Summary("typ (p - postać, t - tytuł)")] WishlistObjectType type, [Summary("ID/WID")] ulong id)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                string response = "";
                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (bUser.GameDeck.Wishes.Any(x => x.Type == type && x.ObjectId == id))
                {
                    await SafeReplyAsync("", embed: "Już masz taki wpis na liście życzeń!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var obj = new WishlistObject
                {
                    Entry = WishlistEntryType.Persistent,
                    ObjectId = id,
                    Type = type
                };

                switch (type)
                {
                    case WishlistObjectType.Card:
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} dodawanie kart do listy życzeń nie jest już wspierane!".ToEmbedMessage(EMType.Error).Build());
                        return;

                    case WishlistObjectType.Title:
                        var res1 = await _shclient.Title.GetInfoAsync(id);
                        if (!res1.IsSuccessStatusCode())
                        {
                            await SafeReplyAsync("", embed: TitleNotFound(res1.Code, id).ToEmbedMessage(EMType.Error).Build());
                            return;
                        }
                        response = res1.Body.Title;
                        obj.ObjectName = res1.Body.Title;
                        if (!bUser.GameDeck.WishlistIsPrivate)
                        {
                            await db.UserActivities.AddAsync(new Services.UserActivityBuilder(_time).AddMisc($"t:{res1.Body.Title}")
                               .WithUser(bUser, Context.User).WithType(Database.Models.ActivityType.AddedToWishlistTitle, id).Build());
                        }
                        break;

                    case WishlistObjectType.Character:
                        var charInfo = await _shinden.GetCharacterInfoAsync(id);
                        if (charInfo == null)
                        {
                            await SafeReplyAsync("", embed: CharacterNotFound(id).ToEmbedMessage(EMType.Error).Build());
                            return;
                        }
                        response = charInfo.ToString();
                        obj.ObjectName = response;
                        if (!bUser.GameDeck.WishlistIsPrivate)
                        {
                            await db.CreateOrChangeWishlistCountByAsync(obj.ObjectId, obj.ObjectName);
                            await db.UserActivities.AddAsync(new Services.UserActivityBuilder(_time).AddMisc($"c:{response.ToString().Trim()}")
                               .WithUser(bUser, Context.User).WithType(Database.Models.ActivityType.AddedToWishlistCharacter, id).Build());
                        }
                        break;
                }

                bUser.GameDeck.Wishes.Add(obj);
                bUser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} dodał do listy życzeń: {response}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("życzenia widok")]
        [Alias("wishlist view", "zyczenia widok")]
        [Summary("pozwala ukryć listę życzeń przed innymi graczami")]
        [Remarks("tak"), RequireWaifuCommandChannel]
        public async Task SetWishlistViewAsync([Summary("czy ma być widoczna? (tak/nie)")] bool view)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (bUser.GameDeck.WishlistIsPrivate == view)
                {
                    await db.ChangeWishlistCountsAsync(bUser.GameDeck.Wishes, view ? 1 : -1);
                    bUser.GameDeck.WishlistIsPrivate = !view;
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                string response = (!view) ? $"ukrył" : $"udostępnił";
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {response} swoją listę życzeń!".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("życzenia napraw", RunMode = RunMode.Async)]
        [Alias("wishlist fix", "zyczenia napraw", "wlfix")]
        [Summary("usuwa z listy życzeń duplikaty oraz pozycje, które nie istnieją już na Shindenie")]
        [Remarks(""), RequireWaifuCommandChannel, DelayNextUseBy(24 * 60)]
        public async Task FixWishlistAsync()
        {
            List<WishlistObject> wishes;
            HashSet<ulong> existingCards;
            using (var db = new Database.DatabaseContext(Config))
            {
                wishes = await db.Wishes.AsQueryable().AsNoTracking().Where(x => x.GameDeckId == Context.User.Id).ToListAsync();

                var cardIds = wishes.Where(x => x.Type == WishlistObjectType.Card).Select(x => x.ObjectId).Distinct().ToList();
                existingCards = (await db.Cards.AsQueryable().AsNoTracking().Where(x => cardIds.Contains(x.Id)).Select(x => x.Id).ToListAsync()).ToHashSet();
            }

            if (wishes.Count < 1)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} twoja lista życzeń jest pusta.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            var duplicates = WishlistCleanup.Duplicates(wishes);
            var duplicateIds = duplicates.Select(x => x.Id).ToHashSet();
            var (missing, unknown) = await WishlistCleanup.FindMissingAsync(wishes.Where(x => !duplicateIds.Contains(x.Id)),
                wish => CheckWishOnShindenAsync(wish, existingCards));

            var toRemove = duplicateIds.Concat(missing.Select(x => x.Id)).ToHashSet();
            int removedDuplicates = 0, removedMissing = 0;
            if (toRemove.Count > 0)
            {
                using (var db = new Database.DatabaseContext(Config))
                {
                    var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                    var removed = bUser.GameDeck.Wishes.Where(x => toRemove.Contains(x.Id)).ToList();

                    if (!bUser.GameDeck.WishlistIsPrivate)
                        await db.ChangeWishlistCountsAsync(removed, -1);

                    foreach (var wish in removed)
                        bUser.GameDeck.Wishes.Remove(wish);

                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                    removedDuplicates = removed.Count(x => duplicateIds.Contains(x.Id));
                    removedMissing = removed.Count - removedDuplicates;
                }
            }

            var response = $"{Context.User.Mention} usunięto z listy życzeń duplikaty: **{removedDuplicates}** oraz nieistniejące pozycje: **{removedMissing}**.";
            if (removedMissing > 0)
            {
                var names = missing.Take(15).Select(x => $"\n- {x.ObjectName ?? x.ObjectId.ToString()} ({x.ObjectId})");
                response += string.Join("", names);
                if (missing.Count > 15) response += $"\n- ...i {missing.Count - 15} więcej";
            }
            if (unknown > 0)
                response += $"\n\nNie udało się sprawdzić **{unknown}** pozycji (brak połączenia z Shindenem), spróbuj ponownie jutro.";

            await SafeReplyAsync("", embed: response.ToEmbedMessage(unknown > 0 ? EMType.Warning : EMType.Success).Build());
        }

        private async Task<WishCheck> CheckWishOnShindenAsync(WishlistObject wish, HashSet<ulong> existingCards)
        {
            switch (wish.Type)
            {
                case WishlistObjectType.Card:
                    return existingCards.Contains(wish.ObjectId) ? WishCheck.Exists : WishCheck.Missing;

                case WishlistObjectType.Title:
                {
                    var res = await _shclient.Title.GetInfoAsync(wish.ObjectId);
                    if (res.IsSuccessStatusCode()) return WishCheck.Exists;
                    return res.Code == System.Net.HttpStatusCode.NotFound ? WishCheck.Missing : WishCheck.Unknown;
                }

                case WishlistObjectType.Character:
                {
                    if (Sden.CustomCharacters.IsCustom(wish.ObjectId))
                        return await _shinden.GetCharacterInfoAsync(wish.ObjectId) != null ? WishCheck.Exists : WishCheck.Missing;

                    var res = await _shclient.GetCharacterInfoAsync(wish.ObjectId);
                    if (res.IsSuccessStatusCode()) return WishCheck.Exists;
                    return res.Code == System.Net.HttpStatusCode.NotFound ? WishCheck.Missing : WishCheck.Unknown;
                }

                default:
                    return WishCheck.Unknown;
            }
        }

        [Command("na życzeniach", RunMode = RunMode.Async)]
        [Alias("on wishlist", "na zyczeniach", "onwl")]
        [Summary("wyświetla obiekty dodane do listy życzeń")]
        [Remarks("Karna"), RequireWaifuCommandChannel]
        public async Task ShowThingsOnWishlistAsync([Summary("nazwa użytkownika")] SocketGuildUser usr = null, [Summary("czy wysłać jako plik tekstowy?")] bool tldr = false)
        {
            var user = (usr ?? Context.User) as SocketGuildUser;
            if (user == null) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetWishlistOwnerAsync(user.Id);
                var res = await _waifu.CheckWishlistAndSendToDMAsync(db, Context.User, bUser, showContentOnly: true, tldr: tldr);

                await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
            }
        }

        [Command("życzenia", RunMode = RunMode.Async)]
        [Alias("wishlist", "zyczenia", "wl")]
        [Summary("wyświetla listę życzeń użytkownika")]
        [Remarks("Dzida tak tak tak tak nie"), RequireWaifuCommandChannel]
        public async Task ShowWishlistAsync([Summary("nazwa użytkownika")] SocketGuildUser usr = null,
            [Summary("czy pokazać ulubione, domyślnie ukryte, wymaga podania użytkownika? (true/false)")] bool showFavs = false,
            [Summary("czy pokazać niewymienialne, domyślnie pokazane? (true/false)")] bool showBlocked = true,
            [Summary("czy zamienić oznaczenia na nicki?")] bool showNames = false,
            [Summary("czy dodać linki do profili?")] bool showShindenUrl = false,
            [Summary("czy ignorować anime?")] bool ignoreTitles = false,
            [Summary("czy wysłać jako plik tekstowy?")] bool tldr = false,
            [Summary("czy ukryć nieaktywnych użytkowników?")] bool hideInactive = false)
        {
            var user = (usr ?? Context.User) as SocketGuildUser;
            if (user == null) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetWishlistOwnerAsync(user.Id);
                var res = await _waifu.CheckWishlistAndSendToDMAsync(db, Context.User, bUser, !showFavs,
                    !showBlocked, !showNames, showShindenUrl, Context.Guild, false, 0, ignoreTitles, tldr, hideInactive);

                await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
            }
        }

        [Command("życzenia filtr", RunMode = RunMode.Async)]
        [Alias("wishlistf", "zyczeniaf", "wlf")]
        [Summary("wyświetla pozycje z listy życzeń użytkownika zawierające tylko drugiego użytkownika")]
        [Remarks("Dzida Kokos tak tak tak tak nie"), RequireWaifuCommandChannel]
        public async Task ShowFilteredWishlistAsync([Summary("użytkownik do którego należy lista życzeń")] SocketGuildUser user,
            [Summary("użytkownik po którym odbywa się filtracja")] SocketGuildUser usrf = null,
            [Summary("czy pokazać ulubione, domyślnie ukryte, wymaga podania użytkownika? (true/false)")] bool showFavs = false,
            [Summary("czy pokazać niewymienialne, domyślnie pokazane? (true/false)")] bool showBlocked = true,
            [Summary("czy zamienić oznaczenia na nicki?")] bool showNames = false,
            [Summary("czy dodać linki do profili?")] bool showShindenUrl = false,
            [Summary("czy ignorować anime?")] bool ignoreTitles = false,
            [Summary("czy wysłać jako plik tekstowy?")] bool tldr = false,
            [Summary("czy ukryć nieaktywnych użytkowników?")] bool hideInactive = false)
        {
            var userf = (usrf ?? Context.User) as SocketGuildUser;
            if (userf == null) return;

            if (user.Id == userf.Id)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} lista życzeń i filtr dotyczą tego samego użytkownika, podaj innego do filtrowania.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetWishlistOwnerAsync(user.Id);
                ulong searchId = userf.Id == Context.Client.CurrentUser.Id ? 1 : userf.Id;
                var res = await _waifu.CheckWishlistAndSendToDMAsync(db, Context.User, bUser, !showFavs,
                    !showBlocked, !showNames, showShindenUrl, Context.Guild, false, searchId, ignoreTitles, tldr, hideInactive);

                await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
            }
        }

        [Command("kto chce", RunMode = RunMode.Async)]
        [Alias("who wants", "kc", "ww")]
        [Summary("wyszukuje na listach życzeń użytkowników danej karty, pomija tytuły")]
        [Remarks("51545 tak"), RequireWaifuCommandChannel]
        public async Task WhoWantsCardAsync([Summary("WID")] ulong wid, [Summary("czy zamienić oznaczenia na nicki?")] bool showNames = false, [Summary("czy ukryć nieaktywnych użytkowników?")] bool hideInactive = false)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var thisCards = await db.Cards.AsNoTracking().Include(x => x.Tags).FirstOrDefaultAsync(x => x.Id == wid);
                if (thisCards == null)
                {
                    await SafeReplyAsync("", embed: $"Nie odnaleziono karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var (users, count) = await Search.GetWhoWantsAsync(thisCards.Character, thisCards.Name, showNames, hideInactive, Context.Guild);
                if (count < 1)
                {
                    await SafeReplyAsync("", embed: $"Nikt nie chce tej karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await SendWhoWantsAsync(SearchPreview.WhoWantsHeader(thisCards.GetNameWithUrl(), count), users);
            }
        }

        [Command("kto chce postać", RunMode = RunMode.Async)]
        [Alias("who wants character", "kto chce postac", "kcp", "wwc")]
        [Summary("wyszukuje na listach życzeń użytkowników danej postaci")]
        [Remarks("51 tak"), RequireWaifuCommandChannel]
        public async Task WhoWantsCharacterAsync([Summary("id postaci na shinden")] ulong id, [Summary("czy zamienić oznaczenia na nicki?")] bool showNames = false, [Summary("czy ukryć nieaktywnych użytkowników?")] bool hideInactive = false)
        {
            var charInfo = await _shinden.GetCharacterInfoAsync(id);
            if (charInfo == null)
            {
                await SafeReplyAsync("", embed: CharacterNotFound(id).ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var (users, count) = await Search.GetWhoWantsAsync(id, charInfo.ToString(), showNames, hideInactive, Context.Guild);
            if (count < 1)
            {
                await SafeReplyAsync("", embed: SearchPreview.NobodyWantsCharacter.ToEmbedMessage(EMType.Error).Build());
                return;
            }

            await SendWhoWantsAsync(SearchPreview.WhoWantsHeader($"[{charInfo}]({charInfo.CharacterUrl})", count), users);
        }

        [Command("napraw tytuł")]
        [Alias("fix title", "napraw tytul")]
        [Summary("zmienia tytuł na karcie")]
        [Remarks("5412 Słabe ssało"), RequireWaifuCommandChannel]
        public async Task UpdateCardTitleLoosyAsync([Summary("WID")] ulong id, [Summary("tytuł lub jego część")][Remainder] string title)
            => await UpdateCardTitleAsync(false, id, title);

        [Command("napraw tytuł")]
        [Alias("fix title", "napraw tytul")]
        [Summary("zmienia tytuł na karcie")]
        [Remarks("5412 Słabe ssało"), RequireWaifuCommandChannel]
        public async Task UpdateCardTitleAsync([Summary("czy wymusić?")]bool force, [Summary("WID")] ulong id, [Summary("tytuł lub jego część")][Remainder] string title)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var card = await db.Cards.AsQueryable().Where(x => x.GameDeckId == Context.User.Id).FirstOrDefaultAsync(x => x.Id == id);
                if (card == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var response = await _shclient.GetCharacterInfoAsync(card.Character);
                if (!response.IsSuccessStatusCode() && response.Code != System.Net.HttpStatusCode.NotFound)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} brak połączenia z Shindenem, tytuł nie został zmieniony. Spróbuj ponownie za chwilę.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (!response.IsSuccessStatusCode() || response?.Body?.Relations?.Count == 0)
                {
                    if (response.Code == System.Net.HttpStatusCode.NotFound)
                        card.Unique = true;
                }
                else
                {
                    var nTitle = response.Body.Relations.FirstOrDefault(x => x.Title.Contains(title))?.Title ?? "";
                    if (force) nTitle = response.Body.Relations.FirstOrDefault(x => x.Title.Equals(title))?.Title ?? "";
                    if (string.IsNullOrEmpty(nTitle))
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono takiego tytułu w powiązaniach postaci.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                    title = nTitle;
                }

                card.Title = title;
                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"{Context.User.Mention} ustawiono tytuł na: {title}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("kto chce anime", RunMode = RunMode.Async)]
        [Alias("who wants anime", "kca", "wwa")]
        [Summary("wyszukuje na wishlistach danego anime")]
        [Remarks("21 tak"), RequireWaifuCommandChannel]
        public async Task WhoWantsCardsFromAnimeAsync([Summary("id anime")] ulong id, [Summary("czy zamienić oznaczenia na nicki?")] bool showNames = false, [Summary("czy ukryć nieaktywnych użytkowników?")] bool hideInactive = false)
        {
            var response = await _shclient.Title.GetInfoAsync(id);
            if (!response.IsSuccessStatusCode())
            {
                await SafeReplyAsync("", embed: TitleNotFound(response.Code, id).ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var (users, count) = await Search.GetWhoWantsTitleAsync(id, showNames, hideInactive, Context.Guild);
            if (count < 1)
            {
                await SafeReplyAsync("", embed: SearchPreview.NobodyWantsTitle.ToEmbedMessage(EMType.Error).Build());
                return;
            }

            await SendWhoWantsAsync(SearchPreview.TitleWhoWantsHeader(response.Body.Title, count), users);
        }

        [Command("wyzwól")]
        [Alias("unleash", "wyzwol")]
        [Summary("zmienia karty niewymienialne na wymienialne (200/150 CT lub 2000 CT w przypadku ultimate za kartę); gdy którejś karty nie da się wyzwolić, żadna nie zostaje wyzwolona")]
        [Remarks("8651 8652"), RequireWaifuCommandChannel]
        public async Task UnleashCardAsync([Summary("WIDs")] params ulong[] wids)
        {
            if (await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, wids);

                var result = CardUnleash.Apply(bUser, wids);
                if (result.Error != CardUnleash.Error.None)
                {
                    var many = wids.Distinct().Count() > 1;
                    var reason = result.Error switch
                    {
                        CardUnleash.Error.NotFound => many ? $"nie odnaleziono karty {result.FailedId}." : "nie odnaleziono karty.",
                        CardUnleash.Error.AlreadyTradable => "ta karta jest wymienialna.",
                        CardUnleash.Error.OnExpedition => "ta karta jest na wyprawie!",
                        _ => many ? $"nie masz wystarczającej liczby CT (potrzeba {result.Cost} CT)." : "nie masz wystarczającej liczby CT.",
                    };
                    if (many && result.Error is CardUnleash.Error.AlreadyTradable or CardUnleash.Error.OnExpedition)
                        reason = $"{bUser.GameDeck.Cards.First(x => x.Id == result.FailedId).GetIdWithUrl()} {reason}";

                    await SafeReplyAsync("", embed: $"{Context.User.Mention} {reason}".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                var unleashed = result.Cards.Count > 1
                    ? $"wyzwolił {Polish.Count(result.Cards.Count, "kartę", "karty", "kart")} za {result.Cost} CT."
                    : $"wyzwolił kartę {result.Cards[0].GetString(false, false, true)}";
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {unleashed}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("limit kart")]
        [Alias("card limit")]
        [Summary("zwiększa limit kart, jakie można posiadać, o 100 za każdą krotność po potwierdzeniu ceny; podanie 0 jako krotności wypisuje obecny limit i cenę")]
        [Remarks("10"), RequireWaifuCommandChannel]
        public async Task IncCardLimitAsync([Summary("krotność użycia polecenia")] uint count = 0)
        {
            long limit, tc, cost;
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                limit = bUser.GameDeck.MaxNumberOfCards;
                tc = bUser.TcCnt;
                cost = bUser.GameDeck.CalculatePriceOfIncMaxCardCount(Math.Clamp(count, 1, Waifu.MaxCardLimitIncreasesAtOnce));
            }

            if (count < 1)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} obecny limit kart to: {limit}. Zwiększenie o 100 kosztuje {Waifu.TcPriceText(cost)}.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            if (count > Waifu.MaxCardLimitIncreasesAtOnce)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} jednorazowo można zwiększyć limit tylko o {100 * Waifu.MaxCardLimitIncreasesAtOnce}.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (tc < cost)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz wystarczającej liczby TC, aby zwiększyć limit o {100 * count}, potrzebujesz {Waifu.TcPriceText(cost)}.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var session = new AcceptSession(Context.User, null, Context.Client.CurrentUser);
            await _session.KillSessionIfExistAsync(session);

            var question = $"{Context.User.Mention} czy na pewno chcesz zwiększyć limit kart z {limit} do {limit + 100 * count} za **{cost} TC**? Masz {tc} TC.\n\nPotwierdź reakcją ✅ albo anuluj ❌.";
            var msg = await SafeReplyAsync("", embed: question.ToEmbedMessage(EMType.Info).Build());
            if (msg == null) return;

            await msg.AddReactionsAsync(session.StartReactions);
            session.Actions = new AcceptCardLimitIncrease(_waifu, Config)
            {
                Message = msg,
                User = Context.User,
                FromLimit = limit,
                Count = count,
            };
            session.Message = msg;
            await _session.TryAddSession(session);
        }

        [Command("kolor strony")]
        [Alias("site color")]
        [Summary("zmienia kolor przewodni profilu na stronie waifu (200 TC)")]
        [Remarks("#dc5341"), RequireWaifuCommandChannel]
        public async Task ChangeWaifuSiteForegroundColorAsync([Summary("kolor w formacie hex")] string color)
        {
            var tcCost = 200;
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (botuser.TcCnt < tcCost)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz wystarczającej liczby TC!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (!color.IsAColorInHEX())
                {
                    await SafeReplyAsync("", embed: "Nie wykryto koloru! Upewnij się, że podałeś poprawny kod HEX!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                botuser.TcCnt -= tcCost;
                botuser.GameDeck.ForegroundColor = color;

                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"Zmieniono kolor na stronie waifu użytkownika: {Context.User.Mention}!".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("szczegół strony")]
        [Alias("szczegoł strony", "szczegol strony", "szczegól strony", "site fg", "site foreground")]
        [Summary("zmienia obrazek nakładany na tło profilu na stronie waifu (jednorazowo 500 TC)")]
        [Remarks("https://sanakan.pl/i/example_foreground.webp"), RequireWaifuCommandChannel]
        public async Task ChangeWaifuSiteForegroundAsync([Summary("bezpośredni adres do obrazka")] string imgUrl)
        {
            var tcCost = 500;
            var imageCheck = await _img.CheckSiteImageUrlAsync(imgUrl);
            if (imageCheck.IsError())
            {
                await SafeReplyAsync("", embed: ExecutionResult.From(imageCheck).ToEmbedMessage($"{Context.User.Mention} ").Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (string.IsNullOrEmpty(botuser.GameDeck.ForegroundImageUrl))
                {
                    if (botuser.TcCnt < tcCost)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz wystarczającej liczby TC!".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    botuser.TcCnt -= tcCost;
                }

                botuser.GameDeck.ForegroundImageUrl = imageCheck.Url;

                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"Zmieniono szczegół na stronie waifu użytkownika: {Context.User.Mention}!".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("tło strony")]
        [Alias("tlo strony", "site bg", "site background")]
        [Summary("zmienia obrazek tła profilu na stronie waifu (jednorazowo 2000 TC)")]
        [Remarks("https://sanakan.pl/i/example_background.webp"), RequireWaifuCommandChannel]
        public async Task ChangeWaifuSiteBackgroundAsync([Summary("bezpośredni adres do obrazka")] string imgUrl)
        {
            var tcCost = 2000;
            var imageCheck = await _img.CheckSiteImageUrlAsync(imgUrl);
            if (imageCheck.IsError())
            {
                await SafeReplyAsync("", embed: ExecutionResult.From(imageCheck).ToEmbedMessage($"{Context.User.Mention} ").Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (string.IsNullOrEmpty(botuser.GameDeck.BackgroundImageUrl))
                {
                    if (botuser.TcCnt < tcCost)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz wystarczającej liczby TC!".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    botuser.TcCnt -= tcCost;
                }

                botuser.GameDeck.BackgroundImageUrl = imageCheck.Url;

                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"Zmieniono tło na stronie waifu użytkownika: {Context.User.Mention}!".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("pozycja tła strony")]
        [Alias("pozycja tla strony", "site bgp", "site background position")]
        [Summary("zmienia położenie obrazka tła profilu na stronie waifu")]
        [Remarks("65"), RequireWaifuCommandChannel]
        public async Task ChangeWaifuSiteBackgroundPositionAsync([Summary("pozycja w % od 0 do 100")] uint position)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (position > 100)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} podano niepoprawną wartość!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                botuser.GameDeck.BackgroundPosition = (int)position;

                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"Zmieniono pozycję tła na stronie waifu użytkownika: {Context.User.Mention}!".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("pozycja szczegółu strony")]
        [Alias("pozycja szczególu strony", "pozycja szczegolu strony", "pozycja szczegołu strony", "site fgp", "site foreground position")]
        [Summary("zmienia położenie obrazka szczegółu profilu na stronie waifu")]
        [Remarks("78"), RequireWaifuCommandChannel]
        public async Task ChangeWaifuSiteForegroundPositionAsync([Summary("pozycja w % od 0 do 100")] uint position)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (position > 100)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} podano niepoprawną wartość!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                botuser.GameDeck.ForegroundPosition = (int)position;

                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"Zmieniono pozycję szczegółu na stronie waifu użytkownika: {Context.User.Mention}!".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("wyprawa na koniec")]
        [Alias("expedition on end")]
        [Summary("ustawia co zrobić z kartą oznaczoną jako kosz po zakończonej wyprawie")]
        [Remarks("zniszcz"), RequireWaifuCommandChannel]
        public async Task OnEndExpedionAsync([Summary("akcja(nic/zniszcz/uwolnij)")] ActionAfterExpedition action)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (action == bUser.GameDeck.EndOfExpeditionAction)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} obecnie jest już ustawiona taka akcja.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                bUser.GameDeck.EndOfExpeditionAction = action;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                var actionName = action switch
                {
                    ActionAfterExpedition.Destroy => "niszczenie",
                    ActionAfterExpedition.Release => "uwalnianie",
                    _ => "nic"
                };

                await SafeReplyAsync("", embed: $"{Context.User.Mention} ustawiono akcję: **{actionName}**.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("sortowanie galerii")]
        [Alias("sort gallery")]
        [Summary("ustawia sortowanie w galerii, podaje się kolejno WID kart jak mają być wyświetlone oddzielone spacją")]
        [Remarks("23 234 123 1231"), RequireWaifuCommandChannel]
        public async Task GalleryOrderAsync([Summary("WIDs")][Remainder] string ids)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (string.IsNullOrEmpty(ids) || !ids.Split(" ").All(x => x.All(c => char.IsDigit(c))))
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie wykryto odpowiedniego sortowania.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                bUser.GameDeck.GalleryOrderedIds = ids;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} zapisano nowe sortowanie.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("galeria")]
        [Alias("gallery")]
        [Summary("wykupuje dodatkowe 5 pozycji w galerii za każdą krotność po potwierdzeniu ceny (100 TC, od 1000 pozycji cena rośnie trzykrotnie co 100 pozycji), podanie 0 jako krotności wypisuje obecny limit i cenę")]
        [Remarks("0"), RequireWaifuCommandChannel]
        public async Task IncGalleryLimitAsync([Summary("krotność użycia polecenia")] uint count = 0)
        {
            int slots;
            long tc, cost;
            bool canIncrease;
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                slots = bUser.GameDeck.CardsInGallery;
                tc = bUser.TcCnt;
                canIncrease = bUser.GameDeck.CanIncGalleryLimit(Math.Max(count, 1));
                cost = bUser.GameDeck.CalculatePriceOfIncGallery(Math.Max(count, 1));
            }

            if (count < 1)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} obecny limit to: {slots}. Kolejne {UserExtension.GallerySlotsPerPurchase} pozycji kosztuje {Waifu.TcPriceText(cost)}.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            if (!canIncrease)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie można aż tak zwiększyć limitu.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (tc < cost)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz wystarczającej liczby TC, potrzebujesz {Waifu.TcPriceText(cost)}.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var session = new AcceptSession(Context.User, null, Context.Client.CurrentUser);
            await _session.KillSessionIfExistAsync(session);

            var newSlots = slots + (long)UserExtension.GallerySlotsPerPurchase * count;
            var question = $"{Context.User.Mention} czy na pewno chcesz zwiększyć limit galerii z {slots} do {newSlots} za **{cost} TC**? Masz {tc} TC.\n\nPotwierdź reakcją ✅ albo anuluj ❌.";
            var msg = await SafeReplyAsync("", embed: question.ToEmbedMessage(EMType.Info).Build());
            if (msg == null) return;

            await msg.AddReactionsAsync(session.StartReactions);
            session.Actions = new AcceptGalleryLimitIncrease(_waifu, Config)
            {
                Message = msg,
                User = Context.User,
                FromSlots = slots,
                Count = count,
            };
            session.Message = msg;
            await _session.TryAddSession(session);
        }

        [Command("loteria")]
        [Alias("lottery", "dej")]
        [Summary("wybierasz się na loterię i liczysz że coś fajnego Ci z niej wypadnie (wymagana przepustka)")]
        [Remarks("25"), RequireWaifuCommandChannel]
        public async Task GoToLotteryAsync([Summary("krotność użycia polecenia")] uint count = 1)
        {
            if (await BlockDuringExchangeAsync()) return;

            if (count < 1)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} podaj poprawną krotność.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateForLotteryAsync(Context.User.Id, _time);
                var ticket = bUser.GameDeck.Items.FirstOrDefault(x => x.Type == ItemType.LotteryTicket);
                if (ticket == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} niestety nie masz przepustki.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (ticket.Count < count)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} niestety nie masz tylu przepustek.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var rewards = new List<Lottery.LotteryRewardInfo>();
                for (uint i = 0; i < count; i++)
                {
                    rewards.Add(await _lottery.GetAndApplyRewardAsync(bUser));
                }

                var rewardString = $" **{rewards.First().Text}**";
                if (rewards.Count > 1)
                {
                    var lines = Lottery.Simplify(rewards).OrderBy(x => x.Text).Select(x => x.Text).ToList();
                    rewardString = $"\n**{Moderator.JoinWithinLimit(lines, 2800, "\n")}**";
                }

                ticket.Count -= count;
                if (ticket.Count < 1)
                    bUser.GameDeck.Items.Remove(ticket);

                bUser.Stats.LotteryTicketsUsed += count;
                bUser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} wygrał na loterii:{rewardString}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("lazyt")]
        [Alias("lt")]
        [Summary("tworzy karty z ich fragmentów z domyślnie ustawionym niszczeniem kc na 3 oraz tagiem wymiana")]
        [Remarks("2 3 nie Wymiana Ulubione"), RequireAnyCommandChannelOrLevel(200)]
        public async Task MakeCardsFromFragmentsLazyModeAsync([Summary("ilość kart do utworzenia")] uint count = 20, [Summary("niszcz karty, które są na mniej niż tylu listach życzeń (0 = nie niszcz); pomija karty z twojej listy życzeń")] uint destroyCards = 3,
            [Summary("czy zamienić niszczenie na uwalnianie?")] bool changeToRelease = false, [Summary("oznacz niezniszczone karty")] string tag = "wymiana", [Summary("oznacz karty z wishlisty")] string tagWishlist = "ulubione")
                => await MakeCardsFromFragmentsAsync(count, destroyCards, changeToRelease, tag, tagWishlist);

        [Command("druciarstwo")]
        [Alias("tinkering")]
        [Summary("tworzy karty z ich fragmentów (maks. 20)")]
        [Remarks("5"), RequireWaifuCommandChannel]
        public async Task MakeCardsFromFragmentsAsync([Summary("ilość kart do utworzenia (1337 fragmentów na kartę, co dwie karty cena w danym dniu się podwaja)")] uint count = 1, [Summary("niszcz karty, które są na mniej niż tylu listach życzeń (0 = nie niszcz); pomija karty z twojej listy życzeń")] uint destroyCards = 0,
            [Summary("czy zamienić niszczenie na uwalnianie?")] bool changeToRelease = false, [Summary("oznacz niezniszczone karty")] string tag = "", [Summary("oznacz karty z wishlisty")] string tagWishlist = "")
        {
            if (count < 1)
                count = 1;

            if (count > 20)
                count = 20;

            if (!string.IsNullOrEmpty(tag) && tag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (!string.IsNullOrEmpty(tagWishlist) && tagWishlist.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time);
                var dt = bUser.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.Tinkering);
                if (dt == null)
                {
                    dt = StatusType.Tinkering.NewTimeStatus();
                    bUser.TimeStatuses.Add(dt);
                }

                if (!dt.IsActive(_time.Now()))
                {
                    dt.EndsAt = _time.Now().AddDays(1).Date;
                    dt.IValue = 0;
                }

                var basePrice = 1337;
                var startCount = (int)dt.IValue;
                var cardsCount = (int)count;

                var newPrice = Enumerable.Range(startCount, cardsCount)
                                    .Select(i => basePrice * Math.Pow(2, i / 2))
                                    .Sum();

                dt.IValue += count;
                long price = (long)Math.Floor(newPrice);
                if (price <= 0)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} cena dziwnie wyliczona.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var fragments = bUser.GameDeck.Items.FirstOrDefault(x => x.Type == ItemType.CardFragment);
                if (fragments == null || fragments.Count < price)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} niestety nie masz wystarczającej liczby fragmentów (potrzebujesz {price}).".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (await db.CountCardsAsync(bUser.Id) + count > bUser.GameDeck.MaxNumberOfCards)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz miejsca na tyle kart!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (fragments.Count == price)
                {
                    bUser.GameDeck.Items.Remove(fragments);
                }
                else fragments.Count -= price;

                var totalCards = new List<Card>();
                var charactersOnWishlist = new List<string>();
                // counts as stored before this command; the loop changes them only in memory until SaveChanges
                var wishlistCounts = new Dictionary<ulong, Database.Models.Analytics.WishlistCount>();
                for (int i = 0; i < count; i++)
                {
                    var character = await _waifu.GetRandomCharacterAsync(bUser.PoolType);
                    if (character.CharInfo == null)
                    {
                        _logger.LogError($"Waifu: card from fragments random character: {character.Code}");
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} {NoCardFromShinden}".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    var card = _waifu.GenerateNewCard(Context.User, character.CharInfo);
                    card.Affection += bUser.GameDeck.AffectionFromKarma();
                    card.Source = CardSource.Tinkering;
                    card.IsTradable = false;

                    totalCards.Add(card);
                    bUser.Stats.CreatedCardsFromItems++;

                    await db.LoadCharacterWishAsync(bUser.GameDeck, card.Character);
                    bool isOnUserWishlist = await bUser.GameDeck.RemoveCharacterFromWishListAsync(card.Character, db);
                    if (isOnUserWishlist)
                        charactersOnWishlist.Add(card.Name);

                    if (!wishlistCounts.TryGetValue(card.Character, out var thisCardWishlist))
                    {
                        thisCardWishlist = await db.WishlistCountData.AsQueryable().AsNoTracking().FirstOrDefaultAsync(x => x.Id == card.Character);
                        wishlistCounts[card.Character] = thisCardWishlist;
                    }
                    var wishlistsCnt = thisCardWishlist?.Count ?? 0;
                    var awishlistsCnt = thisCardWishlist?.ACount ?? 0;
                    if (destroyCards > 0)
                    {
                        if (wishlistsCnt < destroyCards && !isOnUserWishlist)
                        {
                            card.DestroyOrRelease(bUser, changeToRelease);
                            GameTelemetry.CountDiscardedNewCard(db, card, bUser.Id);
                            continue;
                        }
                    }

                    if (!string.IsNullOrEmpty(tag) && !isOnUserWishlist)
                    {
                        var btag = await db.GetTagAsync(_tags, tag, Context.User.Id);
                        if (btag != null) card.Tags.Add(btag);
                    }

                    if (!string.IsNullOrEmpty(tagWishlist) && isOnUserWishlist)
                    {
                        var btag = await db.GetTagAsync(_tags, tagWishlist, Context.User.Id);
                        if (btag != null) card.Tags.Add(btag);
                    }

                    card.WhoWantsCount = wishlistsCnt;
                    card.AWhoWantsCount = awishlistsCnt;
                    bUser.GameDeck.Cards.Add(card);
                }

                bUser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();
                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                string openString = "";
                bool saveAgain = false;
                foreach (var card in totalCards)
                {
                    bool isOnUserWishlist = charactersOnWishlist.Any(x => x == card.Name);
                    if (card.WhoWantsCount < destroyCards && !isOnUserWishlist && destroyCards > 0)
                    {
                        openString += "🖤 ";
                    }
                    else
                    {
                        openString += $"{card.ToHeartWishlist(isOnUserWishlist)}";
                        if (db.AddActivityFromNewCard(card, isOnUserWishlist, _time, bUser, Context.User.GetUserNickInGuild()))
                        {
                            saveAgain = true;
                        }
                    }
                    openString += $"{card.GetString(false, false, true)}\n";
                }

                if (saveAgain)
                {
                    await db.SaveChangesAsync();
                }

                await SafeReplyAsync("", embed: $"{Context.User.Mention} utworzone karty to:\n\n {openString}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("wytwórz")]
        [Alias("craft", "wytworz")]
        [Summary("tworzy przedmiot z listy przepisów")]
        [Remarks("2 20"), RequireWaifuCommandChannel]
        public async Task CraftItemAsync([Summary("przepis")]RecipeType recipe, [Summary("ilość")]int count = 1)
        {
            if (recipe == RecipeType.None || count <= 0)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} podaj numer przepisu (lista: `przepisy`) i ilość większą od zera.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            string times = count > 1 ? $" ({count})" : "";
            var itemRecipe = _waifu.GetItemRecipe(recipe);
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                foreach (var currency in itemRecipe.RequiredPayments)
                {
                    if (!bUser.Pay(currency, count))
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz wystarczającej liczby **{currency.Type}**, by wytworzyć **{itemRecipe.Name}**{times}.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                }

                foreach (var item in itemRecipe.RequiredItems)
                {
                    if (!bUser.GameDeck.RemoveItem(item, count))
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz wystarczającej liczby **{item.Name}**, by wytworzyć **{itemRecipe.Name}**{times}.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                }

                var newItem = itemRecipe.Item.Type.ToItem(itemRecipe.Item.Count * count);
                bUser.GameDeck.AddItem(newItem);

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} utworzono: **{itemRecipe.Name}**{times}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("przepisy", RunMode = RunMode.Async)]
        [Alias("recipes")]
        [Summary("wypisuje listę przepisów lub konkretny przepis")]
        [Remarks("2"), RequireWaifuCommandChannel]
        public async Task ShoItemRecipesAsync([Summary("przepis (opcjonalne)")]RecipeType recipe = RecipeType.None)
        {
            if (recipe == RecipeType.None)
            {
                await SafeReplyAsync("", embed: _waifu.GetItemRecipesList().ToEmbedMessage(EMType.Info).Build());
                return;
            }

            await SafeReplyAsync("", embed: _waifu.GetItemRecipe(recipe).ToString().ToEmbedMessage(EMType.Info).Build());
        }

        [Command("sortuj moje oznaczenia")]
        [Alias("sort my tags")]
        [Summary("ustawia sortowanie oznaczeń")]
        [Remarks("id"), RequireWaifuCommandChannel]
        public async Task SortTagsAsync([Summary("kolejność (0 - id, 1 - alfabetycznie)")]TagsOrder order)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var user = await db.GetUserOrCreateLightAsync(Context.User.Id, _time);
                user.GameDeck.TagsOrder = order;
                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"{Context.User.Mention} ustawiono sortowanie oznaczeń na **{(order == TagsOrder.Id ? "id" : "alfabetycznie")}**.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("moje oznaczenia", RunMode = RunMode.Async)]
        [Alias("my tags")]
        [Summary("wypisuje dostępne oznaczenia")]
        [Remarks(""), RequireAnyCommandChannelOrLevel(60)]
        public async Task ShowUserTagsAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var buser = await db.GetBaseUserAndDontTrackAsync(Context.User.Id);

                var ownTags = buser.GameDeck.GetOrderedTags().ToList();
                var defaultTags = new[] { Services.PocketWaifu.TagType.Favorite, Services.PocketWaifu.TagType.Exchange, Services.PocketWaifu.TagType.Gallery,
                    Services.PocketWaifu.TagType.Reservation, Services.PocketWaifu.TagType.TrashBin }.Select(x => _tags.GetTag(x)).ToList();

                var counts = await db.CountUserCardsByTagsAsync(buser.Id, ownTags.Select(x => x.Id).Concat(defaultTags.Select(x => x.Id)));
                long CountOf(ulong id) => counts.TryGetValue(id, out var count) ? count : 0;

                var tags = ownTags.Select(x => (Tag: x, Count: CountOf(x.Id))).ToList();
                var dtag = defaultTags.Select(x => (Tag: x, Count: CountOf(x.Id))).ToList();

                await SafeReplyAsync("", embed: ($"**Własne oznaczenia**: `{tags.Count}/{buser.GameDeck.MaxNumberOfTags}`\n\n"
                                          + $"{string.Join("\n", tags.Select(x => $"**{x.Tag.Name}** `{x.Count}`"))}\n\n"
                                          + $"**Domyślne oznaczenia**:\n\n"
                                          + $"{string.Join("\n", dtag.Select(x => $"{x.Tag.Icon} **{x.Tag.Name}** `{x.Count}`"))}")
                                          .ToEmbedMessage(EMType.Info).WithUser(Context.User).Build());
            }
        }

        [Command("utwórz oznaczenie")]
        [Alias("create tag", "utworz oznaczenie")]
        [Summary("tworzy oznaczenie")]
        [Remarks("konie"), RequireWaifuCommandChannel]
        public async Task CreateUserTagAsync([Summary("oznaczenie (nie może zawierać spacji)")] string tag)
        {
            if (tag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var buser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                if (buser.GameDeck.MaxNumberOfTags <= buser.GameDeck.Tags.Count)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie możesz utworzyć już więcej oznaczeń, skasuj jakieś lub zwiększ ich limit.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (_tags.IsSimilar(tag))
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} istnieje bardzo podobne oznaczenie domyślne, użyj go lub wymyśl inne.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (buser.GameDeck.Tags.Any(x => x.Name.Equals(tag, StringComparison.CurrentCultureIgnoreCase)))
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} już posiadasz takie oznaczenie.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                buser.GameDeck.Tags.Add(new Tag { Name = tag });
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(Context.User.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} utworzono nowe oznaczenie: `{tag}`".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("modyfikuj oznaczenie")]
        [Alias("modify tag")]
        [Summary("zmienia lub kasuje oznaczenie")]
        [Remarks("zmień konie konina"), RequireWaifuCommandChannel]
        public async Task ChangeUserTagAsync([Summary("rodzaj akcji (usuń/zmień)")]ModifyTagActionType action, [Summary("oznaczenie (nie może zawierać spacji)")] string oldTag, [Summary("oznaczenie (nie może zawierać spacji, opcjonalne)")] string newTag = "")
        {
            if (oldTag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (action == ModifyTagActionType.Rename && newTag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var buser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                var thisTag = buser.GameDeck.Tags.FirstOrDefault(x => x.Name.Equals(oldTag, StringComparison.CurrentCultureIgnoreCase));
                if (thisTag is null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono oznaczenia.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var response = $"skasowano oznaczenie `{oldTag}`";
                if (action == ModifyTagActionType.Delete)
                {
                    buser.GameDeck.Tags.Remove(thisTag);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(newTag))
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} podaj nową nazwę oznaczenia.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (_tags.IsSimilar(newTag))
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} istnieje bardzo podobne oznaczenie domyślne, użyj go lub wymyśl inne.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (buser.GameDeck.Tags.Any(x => x.Id != thisTag.Id && x.Name.Equals(newTag, StringComparison.CurrentCultureIgnoreCase)))
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} już posiadasz takie oznaczenie.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    response = $"nazwa została zmieniona z `{oldTag}` na `{newTag}`";
                    thisTag.Name = newTag;
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(Context.User.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} {response}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("oznacz")]
        [Alias("tag")]
        [Summary("dodaje tag do kart")]
        [Remarks("konie 231 12341 22"), RequireWaifuCommandChannel]
        public async Task ChangeCardTagAsync([Summary("oznaczenie (nie może zawierać spacji)")] string tag, [Summary("WIDs")] params ulong[] wids)
        {
            if (tag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var thisTag = await db.GetTagAsync(_tags, tag, Context.User.Id);
                if (thisTag is null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono oznaczenia `{tag}`".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var cardsSelected = await db.Cards.AsQueryable().Where(x => x.GameDeckId == Context.User.Id).Include(x => x.Tags)
                    .Where(x => wids.Any(c => c == x.Id) && !x.Tags.Any(t => t.Id == thisTag.Id)).ToListAsync();

                if (cardsSelected.IsNullOrEmpty())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono kart bez oznaczenia `{thisTag.Name}`.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                foreach (var thisCard in cardsSelected)
                    thisCard.Tags.Add(thisTag);

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(Context.User.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczono {Polish.Count(cardsSelected.Count, "kartę", "karty", "kart")}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("oznacz czyść")]
        [Alias("tag clean", "oznacz czysć", "oznacz czyśc", "oznacz czysc")]
        [Summary("czyści tagi z kart")]
        [Remarks("22"), RequireWaifuCommandChannel]
        public async Task CleanCardTagAsync([Summary("WIDs")] params ulong[] wids)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var cardsSelected = await db.Cards.AsQueryable().Where(x => x.GameDeckId == Context.User.Id).Include(x => x.Tags)
                    .Where(x => wids.Any(c => c == x.Id) && x.Tags.Any()).ToListAsync();

                if (cardsSelected.IsNullOrEmpty())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} żadna z podanych kart nie ma oznaczeń.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                foreach (var thisCard in cardsSelected)
                    thisCard.Tags.Clear();

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(Context.User.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} usunięto wszystkie oznaczenia z {Polish.Count(cardsSelected.Count, "karty", "kart", "kart")}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("oznacz puste")]
        [Alias("tag empty")]
        [Summary("dodaje tag do kart, które nie są oznaczone")]
        [Remarks("konie"), RequireWaifuCommandChannel]
        public async Task ChangeCardsTagAsync([Summary("oznaczenie (nie może zawierać spacji)")] string tag)
        {
            if (tag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var thisTag = await db.GetTagAsync(_tags, tag, Context.User.Id);
                if (thisTag is null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono oznaczenia `{tag}`".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var untaggedCards = await db.Cards.AsQueryable().Where(x => x.GameDeckId == Context.User.Id).Include(x => x.Tags).Where(x => !x.Tags.Any()).ToListAsync();
                if (untaggedCards.IsNullOrEmpty())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono nieoznaczonych kart.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                foreach (var card in untaggedCards)
                    card.Tags.Add(thisTag);

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(Context.User.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczono {Polish.Count(untaggedCards.Count, "kartę", "karty", "kart")}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("oznacz podmień")]
        [Alias("tag replace", "oznacz podmien")]
        [Summary("podmienia oznaczenie na wszystkich kartach, niepodanie nowego usuwa stare z kart")]
        [Remarks("konie wymiana"), RequireWaifuCommandChannel]
        public async Task ReplaceCardsTagAsync([Summary("stare oznaczenie")] string oldTag, [Summary("nowe oznaczenie")] string newTag = "%$-1")
        {
            bool removeTag = newTag.Equals("%$-1");
            if (newTag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (!removeTag && newTag.Equals(oldTag, StringComparison.CurrentCultureIgnoreCase))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nowe oznaczenie nie może być takie samo jak stare.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var oldt = await db.GetTagAsync(_tags, oldTag, Context.User.Id);
                if (oldt is null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono oznaczenia `{oldTag}`".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var newt = await db.GetTagAsync(_tags, newTag, Context.User.Id);
                if (!removeTag && newt is null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono oznaczenia `{newTag}`".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var cardsSelected = await db.Cards.AsQueryable().Where(x => x.GameDeckId == Context.User.Id).Include(x => x.Tags)
                    .Where(x => x.Tags.Any(t => t.Id == oldt.Id)).ToListAsync();

                if (cardsSelected.IsNullOrEmpty())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono kart z oznaczeniem `{oldt.Name}`.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                foreach (var card in cardsSelected)
                {
                    card.Tags.Remove(oldt);
                    if (!removeTag && !card.Tags.Any(t => t.Id == newt.Id))
                        card.Tags.Add(newt);
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(Context.User.Id) });

                string thing = removeTag ? "skasowane" : "zmienione";
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {thing} zostało oznaczenie na {Polish.Count(cardsSelected.Count, "karcie", "kartach", "kartach")}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("oznacz usuń")]
        [Alias("tag remove", "oznacz usun")]
        [Summary("kasuje tag z kart")]
        [Remarks("ulubione 2211 2123 33123"), RequireWaifuCommandChannel]
        public async Task RemoveCardTagAsync([Summary("oznaczenie (nie może zawierać spacji)")] string tag, [Summary("WIDs")] params ulong[] wids)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var thisTag = await db.GetTagAsync(_tags, tag, Context.User.Id);
                if (thisTag is null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono oznaczenia `{tag}`".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var cardsSelected = await db.Cards.AsQueryable().Where(x => x.GameDeckId == Context.User.Id).Include(x => x.Tags)
                    .Where(x => wids.Any(c => c == x.Id) && x.Tags.Any(t => t.Id == thisTag.Id)).ToListAsync();

                if (cardsSelected.IsNullOrEmpty())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono kart z oznaczeniem `{tag}`.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                foreach (var card in cardsSelected)
                    card.Tags.Remove(thisTag);

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(Context.User.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} skasowane zostało oznaczenie `{tag}` z {Polish.Count(cardsSelected.Count, "karty", "kart", "kart")}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("zasady wymiany")]
        [Alias("exchange conditions")]
        [Summary("ustawia tekst będący zasadami wymiany z nami, wywołanie bez podania zasad kasuje tekst")]
        [Remarks("Wymieniam się tylko za karty z mojej listy życzeń."), RequireWaifuCommandChannel]
        public async Task SetExchangeConditionAsync([Summary("zasady wymiany")][Remainder] string condition = null)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);

                bUser.GameDeck.ExchangeConditions = condition;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                var rulesReply = string.IsNullOrWhiteSpace(condition) ? "usunął zasady wymiany." : "ustawił nowe zasady wymiany.";
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {rulesReply}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("talia")]
        [Alias("deck", "aktywne")]
        [Summary("wyświetla aktywne karty/ustawia kartę jako aktywną")]
        [Remarks("1"), RequireWaifuCommandChannel]
        public async Task ChangeDeckCardStatusAsync([Summary("WID")] ulong wid = 0)
        {
            if (wid != 0 && await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var active = db.Cards.AsQueryable().AsNoTracking().Where(x => x.Active && x.GameDeckId == Context.User.Id).ToList();
                if (wid == 0)
                {
                    if (active.Count < 1)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz aktywnych kart.".ToEmbedMessage(EMType.Info).Build());
                        return;
                    }

                    var res = await _helepr.SendEmbedsOnDMAsync(Context.User, _waifu.GetActiveList(active));
                    await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
                    return;
                }

                var bUser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
                var thisCard = db.Cards.AsQueryable().FirstOrDefault(x => x.Id == wid);

                if (thisCard == null || thisCard.GameDeckId != Context.User.Id)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (thisCard.InCage)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta znajduje się w klatce.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (thisCard.Expedition != CardExpedition.None)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta znajduje się na wyprawie.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var tac = active.FirstOrDefault(x => x.Id == thisCard.Id);
                if (tac == null)
                {
                    active.Add(thisCard);
                    thisCard.Active = true;
                }
                else
                {
                    active.Remove(tac);
                    thisCard.Active = false;
                }

                bUser.GameDeck.DeckPower = UserExtension.CombineCardPowers(active.Select(x => x.CalculateCardPower()));
                bUser.GameDeck.CardsInDeck = active.Count;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                var message = thisCard.Active ? "aktywował: " : "dezaktywował: ";
                var power = $"**Moc talii**: {bUser.GameDeck.DeckPower:F}";
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {message}{thisCard.GetString(false, false, true)}\n\n{power}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("linia")]
        [Alias("line")]
        [Summary("ustawia linię karty w pojedynkach: przód (celem dwa razy częściej, bez trafień krytycznych), tył albo auto")]
        [Remarks("1 przód"), RequireWaifuCommandChannel]
        public async Task SetCardLineAsync([Summary("WID")] ulong wid, [Summary("przód, tył albo auto")] string line)
        {
            if (!DeckLines.TryParse(line, out var newLine))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie rozpoznano linii, dostępne: `przód`, `tył`, `auto`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var thisCard = await db.Cards.AsQueryable().FirstOrDefaultAsync(x => x.Id == wid && x.GameDeckId == Context.User.Id);
                if (thisCard == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                thisCard.Line = newLine;
                await db.SaveChangesAsync();
                QueryCache.ExpireTag(new string[] { CacheTags.User(Context.User.Id) });

                var active = await db.Cards.AsQueryable().AsNoTracking().Where(x => x.Active && x.GameDeckId == Context.User.Id).ToListAsync();
                var front = DeckLines.GetFrontCards(active);
                var where = !thisCard.Active ? "Karta nie jest w talii, ustawienie zadziała po jej aktywowaniu."
                    : front.Contains(thisCard.Id) ? "W walce stoi z przodu." : "W walce stoi z tyłu.";
                var frontNames = string.Join(", ", active.Where(x => front.Contains(x.Id)).Select(x => x.Name));
                await SafeReplyAsync("", embed: $"{Context.User.Mention} ustawił linię karty {thisCard.GetString(false, false, true)}: **{newLine.Name()}**.\n{where}\n\n**Z przodu**: {(frontNames.Length > 0 ? frontNames : "nikt")} (najwyżej {DeckLines.MaxFrontCards} karty i połowa talii)"
                    .ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("kto", RunMode = RunMode.Async)]
        [Alias("who")]
        [Summary("pozwala wyszukać użytkowników posiadających kartę danej postaci")]
        [Remarks("51 tak tak"), RequireWaifuCommandChannel]
        public async Task SearchCharacterCardsAsync([Summary("id postaci na shinden")] ulong id, [Summary("czy zamienić oznaczenia na nicki?")] bool showNames = false, [Summary("czy dodać linki do profili?")] bool showShindenUrl = false, [Summary("czy wyświetlić tylko karty ze skalpelem/kamerą?")] bool onlyScalpels = false, [Summary("czy sortować po użytkowniku?")] bool groupByUser = false, [Summary("czy ukryć nieaktywnych użytkowników?")] bool hideInactive = false)
        {
            var charInfo = await _shinden.GetCharacterInfoAsync(id);
            if (charInfo == null)
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono postaci na shindenie!".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var msgs = await Search.GetCardsAsync(charInfo, Context.Guild, showNames, showShindenUrl, onlyScalpels, groupByUser, hideInactive);
            if (msgs == null)
            {
                await SafeReplyAsync("", embed: SearchPreview.NoCards(charInfo).ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (msgs.Count == 1)
            {
                await SafeReplyAsync("", embed: msgs.First());
                return;
            }

            var res = await _helepr.SendEmbedsOnDMAsync(Context.User, msgs);
            await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
        }

        [Command("ulubione", RunMode = RunMode.Async)]
        [Alias("favs")]
        [Summary("pozwala wyszukać użytkowników posiadających karty z naszej listy ulubionych postaci")]
        [Remarks("tak tak"), RequireWaifuCommandChannel]
        public async Task SearchCharacterCardsFromFavListAsync([Summary("czy pokazać ulubione domyślnie ukryte? (true/false)")] bool showFavs = false,
            [Summary("czy zamienić oznaczenia na nicki?")] bool showNames = false,
            [Summary("czy dodać linki do profili?")] bool showShindenUrl = false,
            [Summary("czy ukryć nieaktywnych użytkowników?")] bool hideInactive = false)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var user = await db.GetCachedNoGameDeckUserAsync(Context.User.Id);
                if (user == null)
                {
                    await SafeReplyAsync("", embed: "Nie posiadasz profilu bota!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (user.Shinden == 0)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie połączyłeś konta bota z kontem na stronie.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var response = await _shclient.User.GetFavCharactersAsync(user.Shinden);
                if (!response.IsSuccessStatusCode())
                {
                    await SafeReplyAsync("", embed: $"Nie odnaleziono listy ulubionych postaci!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var cards = await db.Cards.AsQueryable().Include(x => x.Tags).Include(x => x.GameDeck).ThenInclude(x => x.User).AsSplitQuery()
                    .Where(x => x.GameDeckId != user.Id && response.Body.Select(x => x.Id).Contains(x.Character)).AsNoTracking().ToListAsync();

                if (!showFavs)
                {
                    var tid = _tags.GetTagId(Services.PocketWaifu.TagType.Favorite);
                    cards = cards.Where(x => !x.Tags.Any(t => t.Id == tid)).ToList();
                }

                if (hideInactive)
                    cards = cards.Where(x => x.GameDeck.IsUserActive(_time.Now())).ToList();

                if (cards.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"Nie odnaleziono kart.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var embeds = await _waifu.GetWaifuFromCharacterTitleSearchResultAsync(cards, !showNames, Context.Guild, showShindenUrl);
                var res = await _helepr.SendEmbedsOnDMAsync(Context.User, embeds);
                await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
            }
        }

        [Command("czego brak", RunMode = RunMode.Async)]
        [Alias("widh")]
        [Summary("pozwala wyszukać postaci z tytułu których się nie posiada")]
        [Remarks("1"), RequireWaifuCommandChannel]
        public async Task SearchCharacterFromTitleAsync([Summary("id serii na shinden")] ulong id, [Summary("ukryj postacie z listy życzeń")] bool hideWishlist = false)
        {
            var response = await _shclient.Title.GetCharactersAsync(id);
            if (!response.IsSuccessStatusCode())
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono postaci z serii na shindenie!".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var characterIds = response.Body.Select(x => x.CharacterId).Distinct().ToList();
            if (characterIds.Count < 1)
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono postaci!".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var user = await db.GetWishlistOwnerAsync(Context.User.Id);
                if (user is null)
                {
                    await SafeReplyAsync("", embed: $"Nie udało się pobrać danych użytkownika.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (hideWishlist && !user.GameDeck.Wishes.IsNullOrEmpty())
                {
                    var charsFromWl = user.GameDeck.Wishes.Where(x => x.Type == WishlistObjectType.Character).Select(x => x.ObjectId).Distinct().ToList();
                    characterIds.RemoveAll(x => charsFromWl.Any(c => c == x));
                }

                var userOwnedCharacters = await db.GetOwnedCharactersAsync(user.Id);
                characterIds.RemoveAll(x => x.HasValue && userOwnedCharacters.Contains(x.Value));

                if (characterIds.IsNullOrEmpty())
                {
                    await SafeReplyAsync("", embed: $"Wygląda na to, że masz już wszystkie postacie z tej serii (lub pozostałe są na Twojej liście życzeń).".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var characters = response.Body.Where(x => characterIds.Any(c => c == x.CharacterId)).Select(x => $"{x.CharacterFirstName} {x.CharacterLastName}: {x.CharacterId}").Distinct().ToList();
                var embeds = _helepr.BuildEmbedsFormTextRows(characters);
                var res = await _helepr.SendEmbedsOnDMAsync(Context.User, embeds);
                await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
            }
        }

        [Command("jakie", RunMode = RunMode.Async)]
        [Alias("which")]
        [Summary("pozwala wyszukać użytkowników posiadających karty z danego tytułu")]
        [Remarks("1 tak nie"), RequireWaifuCommandChannel]
        public async Task SearchCharacterCardsFromTitleAsync([Summary("id serii na shinden")] ulong id, [Summary("czy zamienić oznaczenia na nicki?")] bool showNames = false, [Summary("ukryć posiadane?")] bool hiddeOwned = false, [Summary("czy ukryć nieaktywnych użytkowników?")] bool hideInactive = false)
        {
            var response = await _shclient.Title.GetCharactersAsync(id);
            if (!response.IsSuccessStatusCode())
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono postaci z serii na shindenie!".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var characterIds = response.Body.Select(x => x.CharacterId).Distinct().ToList();
            if (characterIds.Count < 1)
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono postaci!".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                if (hiddeOwned)
                {
                    var user = await db.GetCachedNoGameDeckUserAsync(Context.User.Id);
                    if (user is null)
                    {
                        await SafeReplyAsync("", embed: $"Nie udało się pobrać danych użytkownika.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    var userOwnedCharacters = await db.GetOwnedCharactersAsync(user.Id);
                    characterIds.RemoveAll(x => x.HasValue && userOwnedCharacters.Contains(x.Value));
                }

                var cards = await db.Cards.AsQueryable().Include(x => x.Tags).Include(x => x.GameDeck).ThenInclude(x => x.User).AsSplitQuery().Where(x => characterIds.Contains(x.Character)).AsNoTracking().FromCacheAsync(db, $"characters-cards-{string.Join(",", characterIds.OrderBy(x => x))}", new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1) }, characterIds.Where(x => x.HasValue).Select(x => CacheTags.Character(x.Value)).Distinct().ToArray());
                if (hideInactive)
                    cards = cards.Where(x => x.GameDeck.IsUserActive(_time.Now()));

                if (cards.Count() < 1)
                {
                    await SafeReplyAsync("", embed: $"Nie odnaleziono kart.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var embeds = await _waifu.GetWaifuFromCharacterTitleSearchResultAsync(cards, !showNames, Context.Guild);
                var res = await _helepr.SendEmbedsOnDMAsync(Context.User, embeds);
                await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
            }
        }

        [Command("wymiana")]
        [Alias("exchange")]
        [Summary("propozycja wymiany z użytkownikiem")]
        [Remarks("Karna Ulubione"), RequireWaifuMarketChannel]
        public async Task ExchangeCardsAsync([Summary("nazwa użytkownika")] SocketGuildUser user2, [Summary("oznacza karty po wymianie podanym tagiem")] string tag = "")
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var session = await PrepareExchangeAsync(db, user2, tag);
                if (session == null) return;

                await StartExchangeAsync(session, "");
            }
        }

        [Command("wymiana+")]
        [Alias("exchange+")]
        [Summary("tworzy wymianę z gotową propozycją: twoje karty i karty, które chcesz od gracza (WID oddzielone przecinkami, - gdy nic), dalej jak przy zwykłej wymianie")]
        [Remarks("Karna 101,102 201 Ulubione"), RequireWaifuMarketChannel]
        public async Task ExchangeChosenCardsAsync([Summary("nazwa użytkownika")] SocketGuildUser user2, [Summary("WIDs twoich kart (oddzielone przecinkami, - gdy nic)")] string offered,
            [Summary("WIDs kart, które chcesz od gracza (oddzielone przecinkami, - gdy nic)")] string wanted, [Summary("oznacza otrzymane karty podanym tagiem")] string tag = "")
        {
            var offeredIds = ExchangeSession.ParseCardList(offered);
            var wantedIds = ExchangeSession.ParseCardList(wanted);
            // "101 102 201" without commas would make the last WID the tag
            if (offeredIds == null || wantedIds == null || (tag.Length > 0 && tag.All(char.IsDigit)))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} podaj WID kart oddzielone przecinkami albo - gdy dana strona nic nie daje.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (offeredIds.Count + wantedIds.Count == 0)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} podaj co najmniej jedną kartę.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var session = await PrepareExchangeAsync(db, user2, tag);
                if (session == null) return;

                var (p1, p2) = (session.P1, session.P2);
                var mine = ExchangeSession.CheckCards(offeredIds, await ExchangeSession.LoadOfferedCardsAsync(db, p1.User.Id, offeredIds),
                    p2.Dbuser.GameDeck, _time, out var notMine, out var blockedMine);
                var theirs = ExchangeSession.CheckCards(wantedIds, await ExchangeSession.LoadOfferedCardsAsync(db, p2.User.Id, wantedIds),
                    p1.Dbuser.GameDeck, _time, out var notTheirs, out var blockedTheirs);

                var problems = new List<string>();
                if (notMine.Count > 0) problems.Add($"nie masz kart: {string.Join(", ", notMine)}");
                if (notTheirs.Count > 0) problems.Add($"{p2.User.Mention} nie ma kart: {string.Join(", ", notTheirs)}");
                var blocked = blockedMine.Concat(blockedTheirs).ToList();
                if (blocked.Count > 0) problems.Add($"tych kart nie można teraz wymienić: {string.Join(", ", blocked)}");

                if (problems.Count == 0)
                {
                    if ((long)await db.CountCardsAsync(p1.User.Id) - mine.Count + theirs.Count > p1.Dbuser.GameDeck.MaxNumberOfCards)
                        problems.Add("nie masz miejsca na otrzymywane karty");
                    if ((long)await db.CountCardsAsync(p2.User.Id) - theirs.Count + mine.Count > p2.Dbuser.GameDeck.MaxNumberOfCards)
                        problems.Add($"{p2.User.Mention} nie ma miejsca na otrzymywane karty");
                }

                if (problems.Count > 0)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie można utworzyć wymiany:\n{string.Join("\n", problems.Select(x => $"• {x}"))}".TrimToLength().ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                p1.Cards = mine;
                p2.Cards = theirs;
                await StartExchangeAsync(session, $"{p2.User.Mention}, {p1.User.Mention} proponuje Ci wymianę.");
            }
        }

        // both card lists of an offer, or null when the refusal was already sent
        private async Task<(List<ulong> Mine, List<ulong> Theirs)?> ParseOfferCardsAsync(string mine, string theirs, string tag)
        {
            var mineIds = ExchangeSession.ParseCardList(mine);
            var theirIds = ExchangeSession.ParseCardList(theirs);
            // "101 102 201" without commas would make the last WID the tag
            if (mineIds == null || theirIds == null || (tag.Length > 0 && tag.All(char.IsDigit)))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} podaj WID kart oddzielone przecinkami albo - gdy dana strona nic nie daje.".ToEmbedMessage(EMType.Error).Build());
                return null;
            }
            return (mineIds, theirIds);
        }

        private Task<IUserMessage> ReplyOfferErrorAsync(CardOffers.Result result, ulong partnerId)
            => SafeReplyAsync("", embed: $"{Context.User.Mention} {CardOffers.Describe(result, partnerId)}".TrimToLength().ToEmbedMessage(EMType.Error).Build());

        private static string BlockedNote(CardOffers.Result result) => result.BlockedNow.Count == 0 ? null
            : $"Uwaga: tych kart nie można teraz wymienić (np. są niewymienialne, w talii, w klatce albo na wyprawie), trzeba to zmienić przed przyjęciem oferty: {string.Join(", ", result.BlockedNow)}";

        private async Task<IUser> OfferUserAsync(ulong id) => (IUser)Context.Guild?.GetUser(id) ?? await CardOffers.ResolveUserAsync(Context.Client, id);

        [Command("oferta")]
        [Alias("offer")]
        [Summary("składa graczowi ofertę wymiany, która czeka na jego odpowiedź do 14 dni: twoje karty i karty, które chcesz od gracza (WID oddzielone przecinkami, - gdy nic)")]
        [Remarks("Karna 101,102 201 Ulubione"), RequireWaifuMarketChannel]
        public async Task CreateCardOfferAsync([Summary("nazwa użytkownika")] SocketGuildUser user2, [Summary("WIDs twoich kart (oddzielone przecinkami, - gdy nic)")] string offered,
            [Summary("WIDs kart, które chcesz od gracza (oddzielone przecinkami, - gdy nic)")] string wanted, [Summary("oznacza otrzymane karty podanym tagiem")] string tag = "")
        {
            var cards = await ParseOfferCardsAsync(offered, wanted, tag);
            if (cards == null) return;

            CardOffers.Result result;
            CardOffers.OfferView view = null;
            using (var db = new Database.DatabaseContext(Config))
            {
                result = await CardOffers.CreateAsync(db, _time, Context.User.Id, user2.Id, cards.Value.Mine, cards.Value.Theirs, tag);
                if (result.Ok)
                    view = await CardOffers.LoadViewAsync(db, _time, result.Offer.Id);
            }

            if (!result.Ok)
            {
                await ReplyOfferErrorAsync(result, user2.Id);
                return;
            }

            var prefix = Config.Get().Prefix;
            var sent = await CardOffers.NotifyAsync(user2, CardOffers.WithAlterLink(CardOffers.BuildEmbed(view, $"📨 Nowa oferta #{view.Offer.Id} od {Context.User.GetUserNickInGuild()}", prefix), view.Offer.Id));
            var notes = new[] { BlockedNote(result), sent ? null : $"Nie udało się wysłać PW, {user2.Mention} zobaczy ofertę w `{prefix}oferty`." };
            await SafeReplyAsync("", embed: CardOffers.BuildEmbed(view, $"📨 Oferta #{view.Offer.Id} wysłana", prefix, string.Join("\n", notes.Where(x => x != null))));
        }

        [Command("oferta zmień")]
        [Priority(1)]
        [Alias("oferta zmien", "offer edit")]
        [Summary("zmienia ofertę wymiany i przekazuje ją drugiej stronie do akceptacji: twoje karty i karty, które chcesz od gracza (WID oddzielone przecinkami, - gdy nic)")]
        [Remarks("12 101,102 201"), RequireWaifuMarketChannel]
        public async Task EditCardOfferAsync([Summary("numer oferty")] ulong id, [Summary("WIDs twoich kart (oddzielone przecinkami, - gdy nic)")] string offered,
            [Summary("WIDs kart, które chcesz od gracza (oddzielone przecinkami, - gdy nic)")] string wanted, [Summary("oznacza otrzymane karty podanym tagiem")] string tag = "")
        {
            var cards = await ParseOfferCardsAsync(offered, wanted, tag);
            if (cards == null) return;

            CardOffers.Result result;
            CardOffers.OfferView view = null;
            using (var db = new Database.DatabaseContext(Config))
            {
                result = await CardOffers.EditAsync(db, _time, id, Context.User.Id, cards.Value.Mine, cards.Value.Theirs, tag);
                if (result.Ok)
                    view = await CardOffers.LoadViewAsync(db, _time, id);
            }

            if (!result.Ok)
            {
                var partner = result.Offer == null ? 0 : (result.Offer.User1Id == Context.User.Id ? result.Offer.User2Id : result.Offer.User1Id);
                await ReplyOfferErrorAsync(result, partner);
                return;
            }

            var prefix = Config.Get().Prefix;
            var other = await OfferUserAsync(view.Other(Context.User.Id));
            var sent = await CardOffers.NotifyAsync(other, CardOffers.WithAlterLink(CardOffers.BuildEmbed(view, $"✏️ {Context.User.GetUserNickInGuild()} zmienia ofertę #{id}, teraz Twoja kolej", prefix), id));
            var notes = new[] { BlockedNote(result), sent ? null : $"Nie udało się wysłać PW, <@{view.Other(Context.User.Id)}> zobaczy zmianę w `{prefix}oferty`." };
            await SafeReplyAsync("", embed: CardOffers.BuildEmbed(view, $"✏️ Oferta #{id} zmieniona", prefix, string.Join("\n", notes.Where(x => x != null))));
        }

        [Command("oferta pokaż")]
        [Priority(1)]
        [Alias("oferta pokaz", "offer show")]
        [Summary("pokazuje ofertę wymiany z obecnym stanem kart")]
        [Remarks("12"), RequireWaifuMarketChannel]
        public async Task ShowCardOfferAsync([Summary("numer oferty")] ulong id)
        {
            CardOffers.OfferView view;
            using (var db = new Database.DatabaseContext(Config))
            {
                view = await CardOffers.LoadViewAsync(db, _time, id);
            }

            if (view == null || (view.Offer.User1Id != Context.User.Id && view.Offer.User2Id != Context.User.Id))
            {
                await ReplyOfferErrorAsync(CardOffers.Result.Fail(CardOffers.OfferError.NotFound), 0);
                return;
            }

            await SafeReplyAsync("", embed: CardOffers.BuildEmbed(view, null, Config.Get().Prefix));
        }

        [Command("oferta przyjmij")]
        [Priority(1)]
        [Alias("offer accept")]
        [Summary("przyjmuje ofertę wymiany po potwierdzeniu, karty przechodzą od razu")]
        [Remarks("12 Ulubione"), RequireWaifuMarketChannel]
        public async Task AcceptCardOfferAsync([Summary("numer oferty")] ulong id, [Summary("oznacza otrzymane karty podanym tagiem")] string tag = "")
        {
            if (await BlockDuringExchangeAsync()) return;

            if (!CardOffers.ValidTag(tag))
            {
                await ReplyOfferErrorAsync(CardOffers.Result.Fail(CardOffers.OfferError.BadTag), 0);
                return;
            }

            CardOffers.OfferView view;
            using (var db = new Database.DatabaseContext(Config))
            {
                view = await CardOffers.LoadViewAsync(db, _time, id);
            }

            var refused = CardOffers.CheckAccept(view, Context.User.Id);
            if (refused != null)
            {
                await ReplyOfferErrorAsync(refused, view?.Other(Context.User.Id) ?? 0);
                return;
            }

            var session = new AcceptSession(Context.User, null, Context.Client.CurrentUser);
            await _session.KillSessionIfExistAsync(session);

            var msg = await SafeReplyAsync("", embed: CardOffers.BuildEmbed(view, $"🤝 Czy przyjmujesz ofertę #{id}?", Config.Get().Prefix,
                $"{Context.User.Mention} potwierdź reakcją ✅ albo anuluj ❌. Karty przejdą od razu.", showCommands: false));
            if (msg == null) return;

            await msg.AddReactionsAsync(session.StartReactions);
            session.Actions = new AcceptCardOffer(Config, _time, _tags)
            {
                Message = msg,
                User = Context.User,
                Guild = Context.Guild,
                Client = Context.Client,
                View = view,
                Tag = tag,
            };
            session.Message = msg;
            await _session.TryAddSession(session);
        }

        [Command("oferta odrzuć")]
        [Priority(1)]
        [Alias("oferta odrzuc", "oferta anuluj", "offer decline", "offer cancel")]
        [Summary("odrzuca ofertę wymiany albo wycofuje własną")]
        [Remarks("12"), RequireWaifuMarketChannel]
        public async Task CloseCardOfferAsync([Summary("numer oferty")] ulong id)
        {
            CardOffers.Result result;
            using (var db = new Database.DatabaseContext(Config))
            {
                result = await CardOffers.CloseAsync(db, _time, id, Context.User.Id);
            }

            if (!result.Ok)
            {
                await ReplyOfferErrorAsync(result, 0);
                return;
            }

            var offer = result.Offer;
            var otherId = offer.User1Id == Context.User.Id ? offer.User2Id : offer.User1Id;
            var declined = offer.Status == CardOfferStatus.Declined;
            await CardOffers.NotifyAsync(await OfferUserAsync(otherId), CardOffers.WithAlterLink($"{Context.User.GetUserNickInGuild()} {(declined ? "odrzuca Twoją ofertę" : "wycofuje ofertę")} #{offer.Id}."
                .ToEmbedMessage(EMType.Info).Build(), offer.Id));
            await SafeReplyAsync("", embed: $"{Context.User.Mention} {(declined ? "odrzucono" : "wycofano")} ofertę #{offer.Id}.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("oferty", RunMode = RunMode.Async)]
        [Alias("offers")]
        [Summary("wysyła na PW listę otwartych ofert wymiany: złożonych i otrzymanych")]
        [Remarks(""), RequireWaifuCommandChannel]
        public async Task ShowCardOffersAsync()
        {
            List<CardOffers.OfferView> views;
            using (var db = new Database.DatabaseContext(Config))
            {
                views = await CardOffers.LoadOpenAsync(db, _time, Context.User.Id);
            }

            if (views.Count == 0)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz otwartych ofert.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            var rows = views.Select(x => CardOffers.ListRow(x, Context.User.Id)).Prepend($"Szczegóły: `{Config.Get().Prefix}oferta pokaż numer`");
            var res = await _helepr.SendEmbedsOnDMAsync(Context.User, _helepr.BuildEmbedsFormTextRows(rows));
            await SafeReplyAsync("", embed: res.ToEmbedMessage($"{Context.User.Mention} ").Build());
        }

        [Command("rózga")]
        [Alias("rozga", "wand")]
        [Summary("zużywa magiczną rózgę na kartę postaci z shindena (od razu) albo zgłasza kolejną kartę wymyślonej postaci (rózga wraca, gdy zgłoszenie zostanie odrzucone lub wycofane)")]
        [Remarks("54861"), RequireWaifuCommandChannel]
        public async Task RequestCharacterCardAsync([Summary("id postaci")] ulong characterId)
        {
            CharacterRequests.Result result;
            using (var db = new Database.DatabaseContext(Config))
            {
                result = await CharacterRequests.CreateAsync(db, _waifu, _time.Now(), _shinden.GetCharacterInfoWithStatusAsync, Context.User.Id, characterId, null, null, null);
            }
            await ReplyCharacterRequestAsync(result);
        }

        [Command("rózga")]
        [Alias("rozga", "wand")]
        [Summary("zgłasza nową, wymyśloną postać do stworzenia karty; zabiera magiczną rózgę, która wraca, gdy zgłoszenie zostanie odrzucone lub wycofane")]
        [Remarks("\"Imię Nazwisko\" \"Tytuł\" https://link.do/informacji"), RequireWaifuCommandChannel]
        public async Task RequestCustomCharacterCardAsync([Summary("imię i nazwisko postaci")] string name, [Summary("tytuł")] string title,
            [Summary("link z informacjami o postaci")] string link)
        {
            CharacterRequests.Result result;
            using (var db = new Database.DatabaseContext(Config))
            {
                result = await CharacterRequests.CreateAsync(db, _waifu, _time.Now(), _shinden.GetCharacterInfoWithStatusAsync, Context.User.Id, 0, name, title, link);
            }
            await ReplyCharacterRequestAsync(result);
        }

        private async Task ReplyCharacterRequestAsync(CharacterRequests.Result result)
        {
            if (!result.Ok)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {CharacterRequests.ErrorText(result.Error)}".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (result.Card != null)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {CharacterRequests.Wand.Name()} zadziałała, otrzymujesz {result.Card.GetString(false, false, true)}."
                    .ToEmbedMessage(EMType.Success).Build());
                return;
            }

            await SafeReplyAsync("", embed: ($"{Context.User.Mention} wysłano zgłoszenie {CharacterRequests.Describe(result.Request)}. Czeka na decyzję administracji, "
                + $"do tego czasu możesz je wycofać: `{Config.Get().Prefix}rózga wycofaj {result.Request.Id}`.").ToEmbedMessage(EMType.Success).Build());
        }

        [Command("rózga wycofaj")]
        [Priority(1)]
        [Alias("rozga wycofaj", "wand cancel")]
        [Summary("wycofuje czekające zgłoszenie postaci, magiczna rózga wraca")]
        [Remarks("12"), RequireWaifuCommandChannel]
        public async Task CancelCharacterRequestAsync([Summary("numer zgłoszenia")] ulong id)
        {
            CharacterRequests.Result result;
            using (var db = new Database.DatabaseContext(Config))
            {
                result = await CharacterRequests.CancelAsync(db, _time.Now(), id, Context.User.Id);
            }

            if (!result.Ok)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {CharacterRequests.ErrorText(result.Error)}".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            await SafeReplyAsync("", embed: $"{Context.User.Mention} wycofano zgłoszenie #{result.Request.Id}, {CharacterRequests.Wand.Name()} wraca do Ciebie."
                .ToEmbedMessage(EMType.Success).Build());
        }

        [Command("rózgi", RunMode = RunMode.Async)]
        [Alias("rozgi", "wands")]
        [Summary("wypisuje Twoje ostatnie zgłoszenia postaci z magicznej rózgi")]
        [Remarks(""), RequireWaifuCommandChannel]
        public async Task ShowCharacterRequestsAsync()
        {
            List<CharacterRequest> requests;
            using (var db = new Database.DatabaseContext(Config))
            {
                requests = await CharacterRequests.ListAsync(db, Context.User.Id, null, 10);
            }

            if (requests.Count == 0)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz zgłoszeń postaci.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            var rows = requests.Select(x => $"{CharacterRequests.Describe(x)} - {CharacterRequests.StatusText(x.Status)}"
                + (x.Status == CharacterRequestStatus.Rejected && x.Reason != null ? $" ({x.Reason})" : ""));
            await SafeReplyAsync("", embed: $"{Context.User.Mention} Twoje zgłoszenia:\n{string.Join("\n", rows)}".ToEmbedMessage(EMType.Info).Build());
        }

        // checks shared by both ways of starting an exchange; null when the refusal was already sent
        private async Task<ExchangeSession> PrepareExchangeAsync(Database.DatabaseContext db, SocketGuildUser user2, string tag)
        {
            if (!string.IsNullOrEmpty(tag) && tag.Contains(" "))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} oznaczenie nie może zawierać spacji.".ToEmbedMessage(EMType.Error).Build());
                return null;
            }

            var user1 = Context.User as SocketGuildUser;
            if (user1 == null) return null;

            if (user1.Id == user2.Id)
            {
                await SafeReplyAsync("", embed: $"{user1.Mention} wymiana z samym sobą?".ToEmbedMessage(EMType.Error).Build());
                return null;
            }

            var session = new ExchangeSession(user1, user2, _config, _time, _tags);
            await Task.Delay(Services.Fun.GetRandomValue(30, 230));
            if (_session.SessionExist(session))
            {
                await SafeReplyAsync("", embed: $"{user1.Mention} Ty lub twój partner znajdujecie się obecnie w trakcie wymiany.".ToEmbedMessage(EMType.Error).Build());
                return null;
            }

            var duser1 = await db.GetUserWithDeckAsync(user1.Id);
            var duser2 = await db.GetUserWithDeckAsync(user2.Id);
            if (duser1 == null || duser2 == null)
            {
                await SafeReplyAsync("", embed: "Jeden z graczy nie posiada profilu!".ToEmbedMessage(EMType.Error).Build());
                return null;
            }

            if (duser1.IsBlacklisted || duser2.IsBlacklisted)
            {
                await SafeReplyAsync("", embed: "Jeden z graczy znajduje się na czarnej liście!".ToEmbedMessage(EMType.Error).Build());
                return null;
            }

            session.P1 = new PlayerInfo
            {
                Tag = tag,
                User = user1,
                Dbuser = duser1,
                Accepted = false,
                CustomString = "",
                Cards = new List<Card>()
            };

            session.P2 = new PlayerInfo
            {
                Tag = "",
                User = user2,
                Dbuser = duser2,
                Accepted = false,
                CustomString = "",
                Cards = new List<Card>()
            };
            return session;
        }

        private async Task StartExchangeAsync(ExchangeSession session, string text)
        {
            var msg = await SafeReplyAsync(text, embed: session.BuildEmbed());
            await msg.AddReactionsAsync(session.StartReactions);
            session.Message = msg;

            await _session.TryAddSession(session);
        }

        [Command("barter")]
        [Alias("scrape")]
        [Summary("wymienia przedmioty na fragmenty kart")]
        [Remarks("3:30 5:40 1"), RequireWaifuCommandChannel]
        public async Task ChangeItemsToCardFragmentsAsync([Summary("nr przedmiotu:ilość (bez ilości = wszystkie, ! przed numerem wymusza wymianę chronionego przedmiotu)")] params ItemCountPair[] items)
        {
            if (items.IsNullOrEmpty())
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} lista przedmiotów jest niepoprawna.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var buser = await db.Users.AsQueryable().Where(x => x.Id == Context.User.Id).Include(x => x.GameDeck).ThenInclude(x => x.Items).FirstOrDefaultAsync();
                if (buser == null || buser.GameDeck.Items.IsNullOrEmpty())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz żadnych przedmiotów.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                long scrapes = 0;
                var errors = new List<string>();
                var userItems = buser.GetAllItems().ToArray();
                foreach (var it in items)
                {
                    if (it.Item < 1 || it.Item > (uint)userItems.Length)
                    {
                        errors.Add($"niepoprawny numer przedmiotu: {it.Item}");
                        continue;
                    }

                    var thisItem = userItems[it.Item - 1];
                    if (it.Count == 0)
                    {
                        it.Count = thisItem.Count;
                    }

                    if (thisItem.Type.IsProtected() && !it.Force)
                    {
                        errors.Add($"{thisItem.Name} x{it.Count} (przedmiot chroniony, dodaj `!` przed numerem, aby wymusić)");
                        continue;
                    }

                    if (thisItem.Count < it.Count)
                    {
                        if (!it.Force)
                            errors.Add($"{thisItem.Name} x{it.Count - thisItem.Count} (brak tylu sztuk)");

                        it.Count = thisItem.Count;
                    }

                    scrapes += it.Count * thisItem.Type.CValue();
                    thisItem.Count -= it.Count;

                    if (thisItem.Count < 1)
                        buser.GameDeck.Items.Remove(thisItem);
                }

                string errorInfo = errors.Count > 0 ? $"\n\n❗ Nie udało się wymienić:\n\n{string.Join("\n", errors)}": "";
                if (scrapes == 0 && errors.Count >= items.Length)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie udało się wymienić żadnego przedmiotu.{errorInfo}".TrimToLength().ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var tItem = buser.GameDeck.Items.FirstOrDefault(x => x.Type == ItemType.CardFragment);
                if (tItem == null)
                {
                    tItem = ItemType.CardFragment.ToItem(scrapes);
                    buser.GameDeck.Items.Add(tItem);
                }
                else tItem.Count += scrapes;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(buser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} udało się zyskać **{scrapes}** {Polish.Plural(scrapes, "fragment", "fragmenty", "fragmentów")}, masz ich w sumie już **{tItem.Count}**.{errorInfo}"
                    .ToEmbedMessage(errors.Count >= items.Length ? EMType.Warning : EMType.Success).Build());
            }
        }

        [Command("wyprawa status", RunMode = RunMode.Async)]
        [Alias("expedition status")]
        [Summary("wypisuje karty znajdujące się na wyprawach")]
        [Remarks(""), RequireWaifuFightChannel]
        public async Task ShowExpeditionStatusAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var botUser = await db.GetUserWithDeckAsync(Context.User.Id);
                var cardsOnExpedition = botUser == null ? new List<Card>() : await db.Cards.AsQueryable().AsNoTracking()
                    .Where(x => x.GameDeckId == botUser.Id && x.Expedition != CardExpedition.None).ToListAsync();

                if (cardsOnExpedition.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz kart znajdujących się na wyprawie.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var expStrs = cardsOnExpedition.Select(x => $"{x.GetShortString(true)}:\n Od {x.ExpeditionDate.ToShortDateTime()} na {x.Expedition.GetName("ej")} wyprawie.\nTraci siły {x.ExpeditionDate.AddMinutes(_expedition.GetMaxPossibleLengthOfExpedition(botUser, x)).ToRemTime()}.");
                await SafeReplyAsync("", embed: $"**Wyprawy[**{cardsOnExpedition.Count}/{botUser.GameDeck.LimitOfCardsOnExpedition()}**]** {Context.User.Mention}:\n\n{string.Join("\n\n", expStrs)}".ToEmbedMessage(EMType.Bot).WithUser(Context.User).Build());
            }
        }

        [Command("wyprawa koniec")]
        [Alias("expedition end")]
        [Summary("kończy wyprawę karty")]
        [Remarks("11321"), RequireWaifuFightChannel]
        public async Task EndCardExpeditionAsync([Summary("WID")] ulong wid)
        {
            if (_session.SessionExist(Context.User, typeof(ExchangeSession)))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} znajdujesz się obecnie w trakcie wymiany.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var botUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, wid);
                var thisCard = botUser.GameDeck.Cards.FirstOrDefault(x => x.Id == wid);
                if (thisCard == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (thisCard.Expedition == CardExpedition.None)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta nie jest na wyprawie.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var oldName = thisCard.Expedition;
                var message = ReturnFromExpedition(botUser, thisCard);

                botUser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botUser.Id) });

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await SafeReplyAsync("", embed: $"Karta {thisCard.GetString(false, false, true)} wróciła z {oldName.GetName("ej")} wyprawy!\n\n{message}".ToEmbedMessage(EMType.Success).WithUser(Context.User).Build());
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogError($"Waifu: expedition return reply: {ex}");
                    }
                });
            }
        }

        public const int LazyCommentEvery = 5;

        // {0} is the number of uses, {1} the number of cards returned this way
        public static readonly string[] LazyComments =
        {
            "To już {0}. raz, kiedy nie chce ci się odbierać kart pojedynczo. Kanapa ma już kształt twojego ciała.",
            "Karty wróciły same, bo wiedziały, że po nie nie przyjdziesz.",
            "Gdyby lenistwo było dyscypliną olimpijską, nie chciałoby ci się pojechać po złoto.",
            "{0} razy. Nawet leniwiec z zoo patrzy na ciebie z politowaniem.",
            "Uwaga: wykryto krytyczny poziom lenistwa. Zalecana dawka: wstać po herbatę.",
            "Karty przyniosły ci jeszcze kapcie, pilota i chipsy. Nie musisz dziękować, i tak by ci się nie chciało.",
            "Witamy w Klubie Grubych Leni! Zebranie odwołane, nikomu nie chciało się przyjść.",
            "Twoja waifu pyta, czy w ogóle wstajesz z łóżka. To było pytanie retoryczne.",
            "Licznik kart odebranych hurtem: {1}. Hurtownia lenistwa pracuje pełną parą.",
            "Naukowcy badają twój przypadek. Na razie nie chce im się napisać raportu – zaraziło się.",
            "Gratulacje z okazji {0}. użycia! Miał być tort, ale nikomu nie chciało się go upiec.",
            "Twoje karty zakładają związek zawodowy: „Same wracamy, same się nosimy”.",
        };

        [Command("jestem grubym leniem")]
        [Summary("kończy wyprawy wszystkich kart, które już tracą siły")]
        [Remarks(""), RequireWaifuFightChannel]
        public async Task EndReadyExpeditionsAsync()
        {
            if (_session.SessionExist(Context.User, typeof(ExchangeSession)))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} znajdujesz się obecnie w trakcie wymiany.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var botUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time);
                await db.LoadCardsAsync(botUser.GameDeck, x => x.Expedition != CardExpedition.None);

                var onExpedition = botUser.GameDeck.Cards.Where(x => x.Expedition != CardExpedition.None).OrderBy(x => x.Id).ToList();
                if (onExpedition.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz kart znajdujących się na wyprawie.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                // readiness is fixed before any return, so it matches what the expedition status showed
                var now = _time.Now();
                var ready = onExpedition.Where(x => (now - x.ExpeditionDate).TotalMinutes >= _expedition.GetMaxPossibleLengthOfExpedition(botUser, x)).ToList();
                if (ready.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} żadna z twoich kart nie jest jeszcze gotowa do powrotu z wyprawy.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var items = new Dictionary<string, int>();
                var reports = new List<string>();
                foreach (var card in ready)
                {
                    var oldName = card.Expedition;
                    var message = ReturnFromExpedition(botUser, card, items);
                    reports.Add($"{card.GetShortString()} wróciła z {oldName.GetName("ej")} wyprawy!\n{message.Trim()}");
                }

                var lazy = await db.LazyPlayers.FindAsync(botUser.Id);
                if (lazy == null)
                {
                    lazy = new LazyPlayer { UserId = botUser.Id, FirstUse = now };
                    db.LazyPlayers.Add(lazy);
                }
                lazy.Uses++;
                lazy.CardsReturned += ready.Count;
                lazy.LastUse = now;

                botUser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botUser.Id) });

                var left = onExpedition.Count - ready.Count;
                var leftInfo = left > 0 ? $"\n\nJeszcze niegotowe, zostają na wyprawach: **{left}**." : "";
                var comment = lazy.Uses % LazyCommentEvery == 0 ? $"*{string.Format(Services.Fun.GetOneRandomFrom(LazyComments), lazy.Uses, lazy.CardsReturned)}*\n\n" : "";
                var itemsInfo = items.Count > 0 ? string.Join("\n", items.Select(x => $"+{x.Key} x{x.Value}")) : "nic";

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var embed = $"{comment}Z wypraw {Polish.Plural(ready.Count, "wróciła", "wróciły", "wróciło")} {Polish.Count(ready.Count, "karta", "karty", "kart")}:\n\n{string.Join("\n\n", reports)}{leftInfo}"
                            .TrimToLength(4000).ToEmbedMessage(EMType.Success).WithUser(Context.User)
                            .AddField("Łącznie zdobyte przedmioty", itemsInfo.TrimToLength(1024));
                        await SafeReplyAsync("", embed: embed.Build());
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogError($"Waifu: lazy expedition return reply: {ex}");
                    }
                });
            }
        }

        // ends the expedition and applies the chosen end of expedition action, returns the report
        private string ReturnFromExpedition(User botUser, Card thisCard, Dictionary<string, int> collectedItems = null)
        {
            var message = _waifu.EndExpedition(botUser, thisCard, false, collectedItems);
            _ = thisCard.CalculateCardPower();

            var trashTag = _tags.GetTag(Services.PocketWaifu.TagType.TrashBin);
            if (botUser.GameDeck.EndOfExpeditionAction == ActionAfterExpedition.Nothing
                || !_tags.HasTag(thisCard, trashTag)
                || message.Contains("Utrata karty")
                || thisCard.IsProtectedFromDiscarding(_tags))
                return message;

            var receivedCt = thisCard.DestroyOrRelease(botUser, botUser.GameDeck.EndOfExpeditionAction == ActionAfterExpedition.Release, 0.14);
            var addMsg = receivedCt && botUser.GameDeck.EndOfExpeditionAction == ActionAfterExpedition.Release;

            _waifu.DeleteCardImageIfExist(thisCard, false);
            botUser.GameDeck.Cards.Remove(thisCard);

            return addMsg ? $"{message}\n\n{trashTag.Icon} Wykonano akcję: **{botUser.GameDeck.EndOfExpeditionAction.ToName()}** na karcie powracającej z wyprawy.\nWieść o twoim okrucieństwie się rozeszła."
                : $"{message}\n\n{trashTag.Icon} Wykonano akcję: **{botUser.GameDeck.EndOfExpeditionAction.ToName()}** na karcie powracającej z wyprawy.";
        }

        [Command("wyprawa")]
        [Alias("expedition")]
        [Summary("wysyła karty na wyprawę")]
        [Remarks("n 11321 123112"), RequireWaifuFightChannel]
        public async Task SendCardToExpeditionAsync([Summary("typ wyprawy")] CardExpedition expedition, [Summary("WIDs")] params ulong[] wids)
        {
            if (expedition == CardExpedition.None)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie podałeś poprawnej nazwy wyprawy.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (_session.SessionExist(Context.User, typeof(ExchangeSession)))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} znajdujesz się obecnie w trakcie wymiany.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var botUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, wids);
                var cardsSelected = botUser.GameDeck.Cards.Where(x => wids.Any(c => c == x.Id)).ToList();
                if (cardsSelected.Count < 1)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono kart.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var cardsOnExp = await db.CountCardsOnExpeditionAsync(botUser.Id);
                if (cardsOnExp + cardsSelected.Count > botUser.GameDeck.LimitOfCardsOnExpedition())
                {
                    var limit = botUser.GameDeck.LimitOfCardsOnExpedition();
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} na wyprawach może być jednocześnie maksymalnie {Polish.Count(limit, "karta", "karty", "kart")} (obecnie: {cardsOnExp}).".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var blocked = new List<(Card Card, Expedition.BlockadeReason Reason)>();
                foreach (var card in cardsSelected)
                {
                    _ = card.RecoverFatigue(_time);
                    var expeditionBlockadeType = _expedition.IsValidToGo(botUser, card, expedition, _tags);
                    if (expeditionBlockadeType != Expedition.BlockadeReason.None)
                        blocked.Add((card, expeditionBlockadeType));
                }

                if (blocked.Count > 0)
                {
                    await SafeReplyAsync("", embed: ExpeditionBlocked(Context.User.Mention, blocked.Select(x => (x.Card.GetIdWithUrl(), x.Reason)).ToList())
                        .ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                foreach (var card in cardsSelected)
                {
                    card.Expedition = expedition;
                    card.ExpeditionDate = _time.Now();
                }

                var mission = botUser.TimeStatuses.FirstOrDefault(x => x.Type == Database.Models.StatusType.DExpeditions);
                if (mission == null)
                {
                    mission = Database.Models.StatusType.DExpeditions.NewTimeStatus();
                    botUser.TimeStatuses.Add(mission);
                }
                mission.Count(_time.Now(), cardsSelected.Count);

                botUser.MarkActivity(_time.Now());

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(botUser.Id) });

                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (cardsSelected.Count == 1)
                        {
                            var thisCard = cardsSelected.FirstOrDefault();
                            var max = _expedition.GetMaxPossibleLengthOfExpedition(botUser, thisCard, expedition);
                            await SafeReplyAsync("", embed: $"{thisCard.GetString(false, false, true)} udała się na {expedition.GetName("ą")} wyprawę!\nZmęczy się {_time.Now().AddMinutes(max).ToRemTime()}.".ToEmbedMessage(EMType.Success).WithUser(Context.User).Build());
                        }
                        else
                        {
                            await SafeReplyAsync("", embed: $"Wysłano **{cardsSelected.Count}** {Polish.Plural(cardsSelected.Count, "kartę", "karty", "kart")} na {expedition.GetName("ą")} wyprawę!".ToEmbedMessage(EMType.Success).WithUser(Context.User).Build());
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogError($"Waifu: expedition send reply: {ex}");
                    }
                });
            }
        }

        [Command("pojedynek testowy")]
        [Alias("test duel")]
        [Summary("stajesz do walki naprzeciw innemu graczowi - testowo")]
        [Remarks("Porowizja"), RequireAnyCommandChannel]
        public async Task MakeADuelTestAsync([Summary("nazwa użytkownika")] SocketGuildUser usr)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var duser = await db.GetUserAndDontTrackAsync(Context.User.Id);
                var euser = await db.GetUserAndDontTrackAsync(usr.Id);
                if (duser == null || euser == null)
                {
                    await SafeReplyAsync("", embed: "Jeden z graczy nie posiada profilu!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (duser.GameDeck.NeedToSetDeckAgain())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} musisz na nowo ustawić swoją talię!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (euser.GameDeck.NeedToSetDeckAgain())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} twój przeciwnik musi na nowo ustawić swoją talię!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var canFight = duser.GameDeck.CanFightPvP();
                if (canFight != DeckPowerStatus.Ok)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} {DeckStatusMessage(canFight, duser.GameDeck.GetDeckPower(), false)}".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                canFight = euser.GameDeck.CanFightPvP();
                if (canFight != DeckPowerStatus.Ok)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} {DeckStatusMessage(canFight, euser.GameDeck.GetDeckPower(), true)}".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var players = new List<PlayerInfo>
                {
                    new PlayerInfo
                    {
                        Cards = duser.GameDeck.Cards.Where(x => x.Active).ToList(),
                        User = Context.User,
                        Dbuser = duser
                    },
                    new PlayerInfo
                    {
                        Cards = euser.GameDeck.Cards.Where(x => x.Active).ToList(),
                        Dbuser = euser,
                        User = usr
                    }
                };

                var fight = _waifu.MakeFightAsync(players);
                string deathLog = _waifu.GetDeathLog(fight, players);

                var res = FightResult.Lose;
                if (fight.Winner == null)
                    res = FightResult.Draw;
                else if (fight.Winner.User.Id == duser.Id)
                    res = FightResult.Win;

                var info = duser.GameDeck.CalculatePVPParams(euser.GameDeck, res);
                string wStr = fight.Winner == null ? "Remis!" : $"Zwycięża {fight.Winner.User.Mention}!";
                await SendDuelResultAsync(await GetFightTrashChannelAsync(db), $"⚔️ **Pojedynek testowy**:\n{Context.User.Mention} vs. {usr.Mention}\n\n{Moderator.JoinWithinLimit(deathLog.Split('\n'), 2000, "\n")}\n{wStr}\n{info}",
                    EMType.Info, fight, players);
            }
        }

        private async Task<ITextChannel> GetFightTrashChannelAsync(Database.DatabaseContext db)
        {
            if (Context.Guild == null) return null;
            var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
            return Context.Guild.GetTextChannel(config?.WaifuConfig?.TrashFightChannel ?? 0);
        }

        // the full log goes to the fight trash channel and the result links to it, without that channel it is attached to the result
        private async Task SendDuelResultAsync(ITextChannel trash, string text, EMType type, Services.PocketWaifu.Fight.FightHistory fight, List<PlayerInfo> players)
        {
            var fileName = Waifu.GetFightLogFileName(_time.Now(), players);
            var log = Waifu.GetFullFightLog(fight, players);
            var url = trash == null ? null : (await SafeSendTextFileAsync(trash, fileName, log))?.Attachments.FirstOrDefault()?.Url;
            if (url == null)
            {
                await SafeReplyWithTextFileAsync(text.ToEmbedMessage(type).Build(), fileName, log);
                return;
            }
            await SafeReplyAsync("", embed: $"{text}\n\n[Kliknij, by zobaczyć cały przebieg]({url})".ToEmbedMessage(type).Build());
        }

        [Command("pojedynek")]
        [Alias("duel")]
        [Summary("stajesz do walki naprzeciw innemu graczowi")]
        [Remarks(""), RequireWaifuDuelChannel]
        public async Task MakeADuelAsync()
        {
            using var db = CreateDuelDatabaseContext();
            var duser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
            duser.GameDeck.Cards = await db.Entry(duser.GameDeck).Collection(x => x.Cards).Query().Where(x => x.Active).ToListAsync();
            if (!await PrepareDuelAsync(duser)) return;

            var allPvpPlayers = await db.GetCachedPlayersForPVP(duser.Id);
            if (allPvpPlayers.Count < 10)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} zbyt mała liczba graczy ma utworzoną poprawną talię!".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var pvpPlayersInRange = duser.GameDeck.GetPvpOpponentCandidates(allPvpPlayers);

            foreach (var candidate in pvpPlayersInRange.RandomOrder())
            {
                if (!await db.Cards.AsQueryable().AnyAsync(x => x.GameDeckId == candidate.UserId && x.Active))
                    continue;

                // the bot is on many servers, so the opponent does not have to share one with it
                var enemy = await GetDuelOpponentAsync(candidate.UserId);
                if (enemy == null) continue;

                await QueueDuelAsync(enemy);
                return;
            }

            await SafeReplyAsync("", embed: $"{Context.User.Mention} nie udało się znaleźć przeciwnika, spróbuj później.".ToEmbedMessage(EMType.Error).Build());
        }

        [Command("rewanże")]
        [Alias("rewanze", "revenges")]
        [Summary("pokazuje graczy, którzy dziś cię pokonali; na jednego z nich możesz raz dziennie wziąć rewanż poleceniem rewanż")]
        [Remarks(""), RequireAnyCommandOrDuelChannel]
        public async Task ShowRevengeListAsync()
        {
            using var db = CreateDuelDatabaseContext();
            var revenge = await db.GetTodayRevengeListAsync(Context.User.Id, _time.Now().Date);
            var attackers = revenge.Targets;
            if (attackers.Count == 0)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nikt cię dziś nie pokonał.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            var lines = new List<string>();
            for (int i = 0; i < attackers.Count; i++)
            {
                var user = await GetDuelOpponentAsync(attackers[i].AttackerId);
                lines.Add($"**[{i + 1}]** {user?.Mention ?? $"gracz {attackers[i].AttackerId}"} · wygrane z tobą: {attackers[i].Wins}{(attackers[i].Avenged ? " · rewanż wzięty" : "")}");
            }
            var footer = revenge.Used ? "Dzisiejszy rewanż został już wykorzystany." : $"Rewanż: `rewanż numer` na kanale pojedynków, raz dziennie, ponad dzienny limit {UserExtension.MAX_PVP_DAILY_GAMES} pojedynków.";
            await SafeReplyAsync("", embed: $"{Context.User.Mention} dziś pokonali cię:\n\n{string.Join("\n", lines)}\n\n{footer}".TrimToLength().ToEmbedMessage(EMType.Info).Build());
        }

        [Command("rewanż")]
        [Alias("rewanz", "revenge")]
        [Summary("raz dziennie atakujesz gracza z listy rewanże ponad dzienny limit pojedynków, a wynik liczy się jak w zwykłym pojedynku")]
        [Remarks("1"), RequireWaifuDuelChannel]
        public async Task RevengeAsync([Summary("numer gracza z listy rewanże")] int number)
        {
            using var db = CreateDuelDatabaseContext();
            var revenge = await db.GetTodayRevengeListAsync(Context.User.Id, _time.Now().Date);
            var attackers = revenge.Targets;
            if (revenge.Used)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} dzisiejszy rewanż został już wykorzystany.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            if (number <= 0 || number > attackers.Count)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie ma takiego gracza na liście, sprawdź ją poleceniem `rewanże`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var duser = await db.GetUserOrCreateSimpleAsync(Context.User.Id, _time);
            duser.GameDeck.Cards = await db.Entry(duser.GameDeck).Collection(x => x.Cards).Query().Where(x => x.Active).ToListAsync();
            if (!await PrepareDuelAsync(duser, revenge: true)) return;

            var enemy = await GetDuelOpponentAsync(attackers[number - 1].AttackerId);
            if (enemy == null)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} nie udało się znaleźć tego gracza, spróbuj później.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            await QueueDuelAsync(enemy, true);
        }

        protected virtual Database.DatabaseContext CreateDuelDatabaseContext() => new Database.DatabaseContext(Config);

        private async Task<IUser> GetDuelOpponentAsync(ulong id)
        {
            try
            {
                return await Context.Client.GetUserAsync(id);
            }
            catch (Exception ex)
            {
                Logger?.LogError($"Waifu: duel opponent {id}: {ex.Message}");
                return null;
            }
        }

        // the daily revenge is a duel on top of the daily limit
        private async Task<bool> PrepareDuelAsync(User duser, bool revenge = false)
        {
            if (duser.GameDeck.NeedToSetDeckAgain())
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} musisz na nowo ustawić swoją talię!".ToEmbedMessage(EMType.Error).Build());
                return false;
            }

            var canFight = duser.GameDeck.CanFightPvP();
            if (canFight != DeckPowerStatus.Ok)
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} {DeckStatusMessage(canFight, duser.GameDeck.GetDeckPower(), false)}".ToEmbedMessage(EMType.Error).Build());
                return false;
            }

            var pvpDailyMax = duser.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.Pvp);
            if (pvpDailyMax == null)
            {
                pvpDailyMax = StatusType.Pvp.NewTimeStatus();
                duser.TimeStatuses.Add(pvpDailyMax);
            }

            if (!pvpDailyMax.IsActive(_time.Now()))
            {
                pvpDailyMax.EndsAt = _time.Now().Date.AddDays(1);
                duser.GameDeck.PVPDailyGamesPlayed = 0;
            }

            if (!revenge && duser.GameDeck.ReachedDailyMaxPVPCount())
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} rozegrano już wszystkie {UserExtension.MAX_PVP_DAILY_GAMES} dzisiejszych pojedynków. Kolejne będą dostępne {(pvpDailyMax.EndsAt.TimeOfDay == TimeSpan.Zero ? "o północy, " : "")}{pvpDailyMax.EndsAt.ToRemTime()}."
                    .ToEmbedMessage(EMType.Error).Build());
                return false;
            }
            return true;
        }

        private async Task QueueDuelAsync(IUser enemy, bool revenge = false)
        {
            var duel = new Executable(revenge ? "pvp revenge" : "pvp duel", () => ExecuteDuelAsync(enemy, revenge), Context.User.Id);
            duel.AddOwner(enemy.Id);
            if (!await _executor.TryAdd(duel, TimeSpan.FromSeconds(1)))
                await SafeReplyAsync("", embed: $"{Context.User.Mention} kolejka pojedynków jest pełna, spróbuj później.".ToEmbedMessage(EMType.Error).Build());
        }

        private async Task ExecuteDuelAsync(IUser euser, bool revenge = false)
        {
            using (var db = CreateDuelDatabaseContext())
            {
                var duser = await db.GetUserOrCreateWithActiveCardsAsync(Context.User.Id, _time);
                if (!await PrepareDuelAsync(duser, revenge)) return;

                var denemy = await db.GetUserOrCreateWithActiveCardsAsync(euser.Id, _time);
                if (!denemy.GameDeck.Cards.Any(x => x.Active))
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie udało się znaleźć przeciwnika, spróbuj później.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var today = _time.Now().Date;
                if (revenge)
                {
                    // checked again in the queue, so two revenges sent at once cannot both pass
                    var defeats = await db.PvpDefeats.AsQueryable().Where(x => x.UserId == duser.Id && x.Date >= today).ToListAsync();
                    if (defeats.Any(x => x.Avenged) || !defeats.Any(x => x.AttackerId == denemy.Id))
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie możesz już wziąć rewanżu na tym graczu.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                    foreach (var defeat in defeats.Where(x => x.AttackerId == denemy.Id))
                        defeat.Avenged = true;
                }

                var seasonRewards = new List<string>();
                foreach (var (player, user) in new[] { (duser, Context.User), (denemy, euser) })
                {
                    var reward = player.GameDeck.StartCurrentPvpSeason(_time.Now());
                    if (reward > 0)
                        seasonRewards.Add($"🏆 {user.Mention} dostaje **{reward} PC** za rangę w poprzednim sezonie.");
                }

                var players = new List<PlayerInfo>
                {
                    new PlayerInfo
                    {
                        Cards = duser.GameDeck.Cards.Where(x => x.Active).ToList(),
                        User = Context.User,
                        Dbuser = duser
                    },
                    new PlayerInfo
                    {
                        Cards = denemy.GameDeck.Cards.Where(x => x.Active).ToList(),
                        Dbuser = denemy,
                        User = euser
                    }
                };

                var fight = _waifu.MakeFightAsync(players);
                string deathLog = _waifu.GetDeathLog(fight, players);

                var res = FightResult.Lose;
                if (fight.Winner == null)
                    res = FightResult.Draw;
                else if (fight.Winner.User.Id == duser.Id)
                    res = FightResult.Win;

                // the fight history is not loaded, the new entry is added on its own
                db.Add(new CardPvPStats
                {
                    GameDeckId = duser.GameDeck.Id,
                    Type = FightType.NewVersus,
                    Result = res
                });

                var mission = duser.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.DPvp);
                if (mission == null)
                {
                    mission = StatusType.DPvp.NewTimeStatus();
                    duser.TimeStatuses.Add(mission);
                }
                mission.Count(_time.Now());

                denemy.GameDeck.RecalculateDeck();
                var duel = new DuelResult
                {
                    Outcome = res switch { FightResult.Win => DuelOutcome.AttackerWon, FightResult.Draw => DuelOutcome.Draw, _ => DuelOutcome.DefenderWon },
                    AttackerWinChance = duser.GameDeck.GetPvpWinChance(denemy.GameDeck),
                    AttackerPower = duser.GameDeck.DeckPower,
                    DefenderPower = denemy.GameDeck.DeckPower,
                    AttackerRank = duser.GameDeck.GlobalPVPRank,
                    DefenderRank = denemy.GameDeck.GlobalPVPRank,
                    AttackerMmr = duser.GameDeck.MatachMakingRatio,
                    DefenderMmr = denemy.GameDeck.MatachMakingRatio,
                    AttackerCards = GameTelemetry.Rarities(players[0].Cards),
                    DefenderCards = GameTelemetry.Rarities(players[1].Cards),
                    AttackerDeres = GameTelemetry.Deres(players[0].Cards),
                    DefenderDeres = GameTelemetry.Deres(players[1].Cards),
                    Rounds = fight.Rounds?.Count ?? 0,
                };
                var info = duser.GameDeck.CalculatePVPParams(denemy.GameDeck, res, countsTowardDailyLimit: !revenge);
                if (res == FightResult.Lose)
                {
                    var defence = denemy.PayForWonDefence(_time.Now());
                    info += defence > 0 ? $" · obrońca **+{defence}** PC" : " · obrońca ma już dzienny limit PC za obronę";
                }
                if (seasonRewards.Count > 0)
                    info += "\n" + string.Join("\n", seasonRewards);
                if (res == FightResult.Win)
                {
                    await db.PvpDefeats.AsQueryable().Where(x => x.UserId == denemy.Id && x.Date < today).ExecuteDeleteAsync();
                    db.PvpDefeats.Add(new PvpDefeat { UserId = denemy.Id, AttackerId = duser.Id, Date = _time.Now() });
                }
                await db.SaveChangesAsync();
                GameTelemetry.Default.Duel(duel, duser.Id, denemy.Id);
                var trash = await GetFightTrashChannelAsync(db);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        string wStr = fight.Winner == null ? "Remis!" : $"Zwycięża {fight.Winner.User.Mention}!";
                        await SendDuelResultAsync(trash, $"⚔️ **{(revenge ? "Rewanż" : "Pojedynek")}**:\n{Context.User.Mention} vs. {euser.Mention}\n\n{Moderator.JoinWithinLimit(deathLog.Split('\n'), 2000, "\n")}\n{wStr}\n{info}",
                            EMType.Bot, fight, players);
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogError($"Waifu: duel reply: {ex}");
                    }
                });
            }
        }

        [Command("galerianka")]
        [Alias("premium waifu")]
        [Summary("serio?, przekupia kartę by została twoją waifu, zrobi to za skromne 1000 TC")]
        [Remarks("12321"), RequireWaifuCommandChannel]
        public async Task SetCardAsPremiumWaifuAsync([Summary("WID karty")] ulong wid)
        {
            if (await BlockDuringExchangeAsync()) return;

            var tcCost = 1000;
            using (var db = new Database.DatabaseContext(Config))
            {
                var botuser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, wid);
                var premium = botuser.GameDeck.PremiumWaifu;
                var waifuCharacter = botuser.GameDeck.Waifu;
                await db.LoadCardsAsync(botuser.GameDeck, x => x.Id == premium || (waifuCharacter != 0 && x.Character == waifuCharacter));
                if (botuser.TcCnt < tcCost)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz wystarczającej liczby TC!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var thisCard = botuser.GameDeck.Cards.FirstOrDefault(x => x.Id == wid);
                var prevCard = botuser.GameDeck.Cards.FirstOrDefault(x => x.Id == botuser.GameDeck.PremiumWaifu);
                if (thisCard == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (prevCard != null && prevCard.Character != thisCard.Character)
                {
                    prevCard.Affection -= 50;
                    _ = prevCard.CalculateCardPower();
                }

                if (botuser.GameDeck.Waifu != 0 && botuser.GameDeck.Waifu != thisCard.Character)
                {
                    var prevWaifus = botuser.GameDeck.Cards.Where(x => x.Character == botuser.GameDeck.Waifu);
                    foreach (var card in prevWaifus)
                    {
                        card.Affection -= 15;
                        _ = card.CalculateCardPower();
                    }
                }

                botuser.TcCnt -= tcCost;
                botuser.GameDeck.PremiumWaifu = thisCard.Id;
                botuser.GameDeck.Waifu = thisCard.Character;

                await db.SaveChangesAsync();

                await SafeReplyAsync("", embed: $"Kupiłeś waifu, gratulacje {Context.User.Mention}!".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("waifu")]
        [Alias("husbando")]
        [Summary("pozwala ustawić sobie ulubioną postać na profilu (musisz posiadać jej kartę)")]
        [Remarks("451"), RequireWaifuCommandChannel]
        public async Task SetProfileWaifuAsync([Summary("WID")] ulong wid)
        {
            if (await BlockDuringExchangeAsync()) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, wid);
                var waifuCharacter = bUser.GameDeck.Waifu;
                if (waifuCharacter != 0)
                    await db.LoadCardsAsync(bUser.GameDeck, x => x.Character == waifuCharacter);
                if (wid == 0)
                {
                    if (bUser.GameDeck.Waifu != 0)
                    {
                        var prevWaifus = bUser.GameDeck.Cards.Where(x => x.Character == bUser.GameDeck.Waifu);
                        foreach (var card in prevWaifus)
                        {
                            card.Affection -= 5;
                            if (bUser.GameDeck.PremiumWaifu != 0)
                                card.Affection -= 50;

                            _ = card.CalculateCardPower();
                        }

                        bUser.GameDeck.Waifu = 0;
                        bUser.GameDeck.PremiumWaifu = 0;
                        await db.SaveChangesAsync();
                    }

                    await SafeReplyAsync("", embed: $"{Context.User.Mention} zresetował ulubioną postać.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                var thisCard = bUser.GameDeck.Cards.FirstOrDefault(x => x.Id == wid && !x.InCage);
                if (thisCard == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie posiadasz takiej karty lub znajduje się ona w klatce!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (bUser.GameDeck.Waifu == thisCard.Character)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} masz już ustawioną tę postać!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var allPrevWaifus = bUser.GameDeck.Cards.Where(x => x.Character == bUser.GameDeck.Waifu);
                foreach (var card in allPrevWaifus)
                {
                    card.Affection -= 5;
                    if (bUser.GameDeck.PremiumWaifu != 0)
                        card.Affection -= 50;

                    _ = card.CalculateCardPower();
                }

                bUser.GameDeck.Waifu = thisCard.Character;
                bUser.GameDeck.PremiumWaifu = 0;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} ustawił {thisCard.Name} jako ulubioną postać.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("ofiaruj")]
        [Alias("donate")]
        [Summary("ofiaruj 3 krople krwi, aby przeistoczyć kartę w anioła lub demona lub 12 aby zamienić je w boga (wymagany odpowiedni poziom karmy)")]
        [Remarks("451"), RequireWaifuCommandChannel]
        public async Task ChangeCardAsync([Summary("WID")] ulong wid)
        {
            if (_session.SessionExist(Context.User, typeof(ExchangeSession)))
            {
                await SafeReplyAsync("", embed: $"{Context.User.Mention} znajdujesz się obecnie w trakcie wymiany.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(Context.User.Id, _time, wid);
                if (!bUser.GameDeck.CanCreateDemon() && !bUser.GameDeck.CanCreateAngel())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie jesteś ani zły, ani dobry - po prostu nijaki.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var thisCard = bUser.GameDeck.Cards.FirstOrDefault(x => x.Id == wid);
                if (thisCard == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie odnaleziono karty.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (thisCard.InCage)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta znajduje się w klatce.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (thisCard.Expedition != CardExpedition.None)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta znajduje się na wyprawie.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (!thisCard.CanGiveBloodOrUpgradeToSSS())
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta ma zbyt niską relację".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var bloodCost = (thisCard.Dere == Dere.Yami || thisCard.Dere == Dere.Raito) ? 12 : 3;
                var activity = new UserActivityBuilder(_time)
                    .WithUser(bUser, Context.User).WithCard(thisCard);

                if (bUser.GameDeck.CanCreateDemon())
                {
                    if (thisCard.Dere.BlocksDemonTransform())
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta została już przeistoczona wcześniej.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    var blood = bUser.GameDeck.Items.FirstOrDefault(x => x.Type == ItemType.BloodOfYourWaifu);
                    if (blood == null)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} o dziwo nie posiadasz kropli krwi twojej waifu.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (blood.Count < bloodCost)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} o dziwo posiadasz za mało kropli krwi twojej waifu (potrzeba {bloodCost}, masz {blood.Count}).".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (blood.Count > bloodCost) blood.Count -= bloodCost;
                    else bUser.GameDeck.Items.Remove(blood);

                    if (thisCard.Dere == Dere.Raito)
                    {
                        thisCard.Dere = Dere.Yato;
                        bUser.Stats.YatoUpgrades += 1;
                        activity.WithType(Database.Models.ActivityType.CreatedYato);
                    }
                    else
                    {
                        thisCard.Dere = Dere.Yami;
                        bUser.Stats.YamiUpgrades += 1;
                        activity.WithType(Database.Models.ActivityType.CreatedYami);
                    }
                }
                else if (bUser.GameDeck.CanCreateAngel())
                {
                    if (thisCard.Dere.BlocksAngelTransform())
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} ta karta została już przeistoczona wcześniej.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    var blood = bUser.GameDeck.Items.FirstOrDefault(x => x.Type == ItemType.BetterIncreaseUpgradeCnt);
                    if (blood == null)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} o dziwo nie posiadasz kropli twojej krwi.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (blood.Count < bloodCost)
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} o dziwo posiadasz za mało kropli twojej krwi (potrzeba {bloodCost}, masz {blood.Count}).".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (blood.Count > bloodCost) blood.Count -= bloodCost;
                    else bUser.GameDeck.Items.Remove(blood);


                    if (thisCard.Dere == Dere.Yami)
                    {
                        thisCard.Dere = Dere.Yato;
                        bUser.Stats.YatoUpgrades += 1;
                        activity.WithType(Database.Models.ActivityType.CreatedYato);
                    }
                    else
                    {
                        thisCard.Dere = Dere.Raito;
                        bUser.Stats.RaitoUpgrades += 1;
                        activity.WithType(Database.Models.ActivityType.CreatedRaito);
                    }
                }

                _waifu.DeleteCardImageIfExist(thisCard);

                _ = thisCard.CalculateCardPower();

                await db.UserActivities.AddAsync(activity.Build());

                await db.SaveChangesAsync();
                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                await SafeReplyAsync("", embed: $"{Context.User.Mention} nowy charakter to {thisCard.Dere}".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("karcianka-", RunMode = RunMode.Async)]
        [Alias("cpf-")]
        [Summary("wyświetla uproszczony profil PocketWaifu")]
        [Remarks("Karna"), RequireAnyCommandChannelOrLevel(60)]
        public async Task ShowSimpleProfileAsync([Summary("nazwa użytkownika")] SocketGuildUser usr = null)
        {
            var user = (usr ?? Context.User) as SocketGuildUser;
            if (user == null) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserWithWaifuCardsAsync(user.Id);
                if (bUser == null)
                {
                    await SafeReplyAsync("", embed: "Ta osoba nie ma profilu bota.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }
                var cardCount = await db.CountCardsAsync(bUser.Id);

                var seasonString = "----";
                if (bUser.GameDeck.IsPVPSeasonalRankActive(_time.Now()))
                    seasonString = $"{bUser.GameDeck.GetRankName()} ({bUser.GameDeck.SeasonalPVPRank})";
                var globalString = $"{bUser.GameDeck.GetGlobalRankName()} ({bUser.GameDeck.GlobalPVPRank})";

                var embed = new EmbedBuilder()
                {
                    Color = EMType.Bot.Color(),
                    Author = new EmbedAuthorBuilder().WithUser(user),
                    Description = $"*{bUser.GameDeck.GetUserNameStatus()}*\n\n"
                        + $"**Skrzynia({(int)bUser.GameDeck.ExpContainer.Level})**: {bUser.GameDeck.ExpContainer.ExpCount:F}\n"
                        + $"**CT**: {bUser.GameDeck.CTCnt}\n**Karma**: {bUser.GameDeck.Karma:F}\n\n**Posiadane karty**: {cardCount}\n"
                        + $"**GR**: {globalString}\n**SR**: {seasonString}"
                };

                if (bUser.GameDeck?.Waifu != 0)
                {
                    var tChar = bUser.GameDeck.GetWaifuCard();
                    if (tChar != null)
                    {
                        embed.WithFooter(new EmbedFooterBuilder().WithText($"{tChar.Name}"));
                    }
                }

                await SafeReplyAsync("", embed: embed.Build());
            }
        }

        // what the card game profile shows about the collection and the fights, counted in memory or by the database
        public sealed record CardGameSummary(int Total, IReadOnlyDictionary<Rarity, int> Rarities, IReadOnlyDictionary<Quality, int> UltimateQualities,
            long Restarts, long Played, long Won)
        {
            public int Ultimate => UltimateQualities.Values.Sum();

            public static CardGameSummary From(GameDeck deck) => new CardGameSummary(deck.Cards.Count,
                deck.Cards.GroupBy(x => x.Rarity).ToDictionary(x => x.Key, x => x.Count()),
                deck.Cards.Where(x => x.FromFigure).GroupBy(x => x.Quality).ToDictionary(x => x.Key, x => x.Count()),
                deck.Cards.Sum(x => (long)x.RestartCnt),
                deck.PvPStats?.Count(x => x.Type == FightType.NewVersus) ?? 0,
                deck.PvPStats?.Count(x => x.Result == FightResult.Win && x.Type == FightType.NewVersus) ?? 0);

            public static async Task<CardGameSummary> LoadAsync(Database.DatabaseContext db, ulong deckId)
            {
                var groups = await db.Cards.AsQueryable().Where(x => x.GameDeckId == deckId)
                    .GroupBy(x => new { x.Rarity, x.FromFigure, x.Quality })
                    .Select(x => new { x.Key.Rarity, x.Key.FromFigure, x.Key.Quality, Count = x.Count(), Restarts = x.Sum(c => (long)c.RestartCnt) }).ToListAsync();
                var fights = await db.CardPvPStats.AsQueryable().Where(x => x.GameDeckId == deckId && x.Type == FightType.NewVersus)
                    .GroupBy(x => x.Result).Select(x => new { x.Key, Count = x.LongCount() }).ToListAsync();

                return new CardGameSummary(groups.Sum(x => x.Count),
                    groups.GroupBy(x => x.Rarity).ToDictionary(x => x.Key, x => x.Sum(g => g.Count)),
                    groups.Where(x => x.FromFigure).GroupBy(x => x.Quality).ToDictionary(x => x.Key, x => x.Sum(g => g.Count)),
                    groups.Sum(x => x.Restarts), fights.Sum(x => x.Count), fights.Where(x => x.Key == FightResult.Win).Sum(x => x.Count));
            }
        }

        public static EmbedBuilder BuildCardGameProfile(User bUser, DateTime now) => BuildCardGameProfile(bUser, CardGameSummary.From(bUser.GameDeck), now);

        // the classic look, with every count that is zero left out
        public static EmbedBuilder BuildCardGameProfile(User bUser, CardGameSummary summary, DateTime now)
        {
            var deck = bUser.GameDeck;
            var stats = bUser.Stats;
            var ultimate = summary.Ultimate;

            static string Line(string label, long value) => value == 0 ? null : $"**{label}**: {value}";
            static string Block(params string[] lines) => string.Join("\n", lines.Where(x => !string.IsNullOrEmpty(x)));

            var rarities = new[] { Rarity.SSS, Rarity.SS, Rarity.S, Rarity.A, Rarity.B, Rarity.C, Rarity.D, Rarity.E }
                .Select(r => (Name: r.ToString(), Count: summary.Rarities.GetValueOrDefault(r) - (r == Rarity.SSS ? ultimate : 0)))
                .Where(x => x.Count > 0).Select(x => $"**{x.Name}**: {x.Count}");

            var qualities = summary.UltimateQualities.OrderBy(x => x.Key)
                .Select(x => $"**{(string.IsNullOrEmpty(x.Key.ToName()) ? x.Key.ToString() : x.Key.ToName())}**: {x.Value}");

            var played = summary.Played;
            var won = summary.Won;
            var season = deck.IsPVPSeasonalRankActive(now) ? $"{deck.GetRankName()} ({deck.SeasonalPVPRank})" : "----";

            var blocks = new[]
            {
                $"*{deck.GetUserNameStatus()}*",
                Block($"**Skrzynia({(int)deck.ExpContainer.Level})**: {deck.ExpContainer.ExpCount:F}",
                    Line("Uwolnione", stats.ReleasedCards), Line("Zniszczone", stats.DestroyedCards), Line("Poświęcone", stats.SacraficeCards),
                    Line("Ulepszone", stats.UpgaredCards), Line("Wyzwolone", stats.UnleashedCards)),
                Line("Restartów na kartach", summary.Restarts),
                $"**CT**: {deck.CTCnt}\n**Karma**: {deck.Karma:F}",
                Block($"**Posiadane karty**: {summary.Total}", string.Join(" ", rarities),
                    ultimate > 0 ? $"**[{ultimate}]** {string.Join(" ", qualities)}" : null),
                Block(played > 0 ? $"**PVP** Rozegrane: {played} Wygrane: {won}" : null,
                    $"**GR**: {deck.GetGlobalRankName()} ({deck.GlobalPVPRank})", $"**SR**: {season}"),
            };

            return new EmbedBuilder()
            {
                Color = EMType.Bot.Color(),
                Description = string.Join("\n\n", blocks.Where(x => !string.IsNullOrEmpty(x))),
            };
        }

        [Command("karcianka", RunMode = RunMode.Async)]
        [Alias("cpf", "karciankas")]
        [Summary("wyświetla profil PocketWaifu")]
        [Remarks("Karna"), RequireWaifuCommandChannel]
        public async Task ShowProfileAsync([Summary("nazwa użytkownika")] SocketGuildUser usr = null)
        {
            var user = (usr ?? Context.User) as SocketGuildUser;
            if (user == null) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var bUser = await db.GetUserWithWaifuCardsAsync(user.Id);
                if (bUser == null)
                {
                    await SafeReplyAsync("", embed: "Ta osoba nie ma profilu bota.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var embed = BuildCardGameProfile(bUser, await CardGameSummary.LoadAsync(db, bUser.Id), _time.Now());
                embed.Author = new EmbedAuthorBuilder().WithUser(user);

                if (bUser.GameDeck?.Waifu != 0)
                {
                    var tChar = bUser.GameDeck.GetWaifuCard();
                    if (tChar != null)
                    {
                        var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                        var channel = Context.Guild.GetTextChannel(config.WaifuConfig.TrashCommandsChannel);

                        embed.WithImageUrl(await _waifu.GetWaifuProfileImageAsync(tChar, channel));
                        embed.WithFooter(new EmbedFooterBuilder().WithText($"{tChar.Name}"));
                    }
                }

                await SafeReplyAsync("", embed: embed.Build());
            }
        }
    }
}
