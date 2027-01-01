#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Sanakan.Api;
using Sanakan.Api.Models;
using Sanakan.Config;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Preconditions;
using Sanakan.Services.Executor;
using Sanakan.Services.Session;
using Sanakan.Services.Session.Models;
using Sanakan.Services.Time;
using Sanakan.ShindenCompat.Models;

namespace Sanakan.Services.PocketWaifu
{
    public enum PreviewAction
    {
        Cards, WhoWants, Wishlist
    }

    // character and title previews with their reactions, and what the kto, kc, kcp and kca commands share with them
    public class SearchPreview
    {
        public static readonly Emoji CardsEmote = new Emoji("🔍");
        public static readonly Emoji WhoWantsEmote = new Emoji("🙋");
        public static readonly Emoji WishlistEmote = new Emoji("💚");

        public static readonly PreviewAction[] CharacterActions = { PreviewAction.Cards, PreviewAction.WhoWants, PreviewAction.Wishlist };
        // cards are not linked to titles, so a title has no cards reaction
        public static readonly PreviewAction[] TitleActions = { PreviewAction.WhoWants, PreviewAction.Wishlist };

        private readonly IConfig _config;
        private readonly ISystemTime _time;
        private readonly Waifu _waifu;
        private readonly Helper _helper;
        private readonly IExecutor _executor;
        private readonly Shinden _shinden;
        private readonly SessionManager _sessions;
        private readonly ILogger _logger;

        public SearchPreview(IConfig config, ISystemTime time, Waifu waifu, Helper helper, IExecutor executor,
            Shinden shinden, SessionManager sessions, ILogger logger)
        {
            _config = config;
            _time = time;
            _waifu = waifu;
            _helper = helper;
            _executor = executor;
            _shinden = shinden;
            _sessions = sessions;
            _logger = logger;
        }

        public static Emoji EmoteFor(PreviewAction action) => action switch
        {
            PreviewAction.Cards => CardsEmote,
            PreviewAction.WhoWants => WhoWantsEmote,
            _ => WishlistEmote,
        };

        public static string LabelFor(PreviewAction action) => action switch
        {
            PreviewAction.Cards => "karty",
            PreviewAction.WhoWants => "kto chce",
            _ => "dodaj do listy życzeń",
        };

        public static string Legend(PreviewAction[] actions)
            => $"Reakcje ({PreviewSession.PreviewTimeoutMs / 60000} min): {string.Join(" · ", actions.Select(x => $"{EmoteFor(x)} {LabelFor(x)}"))}";

        // the legend goes under what the footer already says (e.g. the airing dates of a title)
        public static Embed WithLegend(Embed embed, PreviewAction[] actions)
        {
            var builder = embed.ToEmbedBuilder();
            var footer = builder.Footer?.Text;
            builder.Footer = new EmbedFooterBuilder
            {
                Text = string.IsNullOrEmpty(footer) ? Legend(actions) : $"{footer}\n{Legend(actions)}",
                IconUrl = builder.Footer?.IconUrl,
            };
            return builder.FitToEmbedLimit().Build();
        }

        public static PreviewAction? ActionFor(IEmote emote)
            => emote == null ? null : CharacterActions.Select(x => (PreviewAction?)x).FirstOrDefault(x => EmoteFor(x.Value).Equals(emote));

        public static string AlterCharacterCardsUrl(ulong characterId) => $"https://alter.sanakan.pl/cards/search?q={characterId}&mode=charId&sort=11&dir=desc";

        public static string AlterTextSearchUrl(string text) => $"https://alter.sanakan.pl/cards/search?q={WebUtility.UrlEncode(text)}&mode=text";

        public static string NoCards(ICharacterInfo info) => $"Nie odnaleziono kart {info}";

        public const string NobodyWantsCharacter = "Nikt nie ma tej postaci na liście życzeń.";

        public const string NobodyWantsTitle = "Nikt nie ma tego tytułu wpisanego na listę życzeń.";

        public const string WishlistAddFailed = "nie udało się dodać do listy życzeń. Spróbuj ponownie za chwilę.";

        public static string CardsHeader(ICharacterInfo info) => $"[{info}]({info.CharacterUrl}) posiadają:";

        public static string WhoWantsHeader(string nameWithUrl, int count) => $"**{nameWithUrl} chcą ({count}):**";

        public static string TitleWhoWantsHeader(string title, int count) => $"**Karty z {title} chcą ({count}):**";

        // null when nobody has a card of the character
        public async Task<List<Embed>> GetCardsAsync(ICharacterInfo info, SocketGuild guild, bool showNames = false, bool showShindenUrl = false,
            bool onlyScalpels = false, bool groupByUser = false, bool hideInactive = false)
        {
            var id = info.Id;
            using (var db = new Database.DatabaseContext(_config))
            {
                var cards = await db.Cards.Include(x => x.Tags).Include(x => x.GameDeck).ThenInclude(x => x.User).Where(x => x.Character == id).AsNoTracking().FromCacheAsync(db, $"character-cards-{id}", new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1) }, CacheTags.Character(id));

                if (hideInactive)
                    cards = cards.Where(x => x.GameDeck.IsUserActive(_time.Now()));

                if (onlyScalpels)
                    cards = cards.Where(x => !string.IsNullOrEmpty(x.CustomImage));

                if (groupByUser)
                    cards = cards.OrderBy(x => x.GameDeckId);

                if (cards.IsNullOrEmpty())
                    return null;

                return await _waifu.GetWaifuFromCharacterSearchResult(CardsHeader(info), cards, !showNames, guild, showShindenUrl);
            }
        }

        // decks with the character on a public wishlist, the same for the kc command and the API
        public static async Task<List<GameDeck>> LoadCharacterWishersAsync(Database.DatabaseContext db, ulong character)
        {
            // id order as before, when the wishes include made the query sort by deck; sorted here because SQLite cannot order by ulong
            return (await db.GameDecks.AsQueryable().AsNoTracking().Where(x => !x.WishlistIsPrivate).Include(x => x.User)
                .Where(x => x.Wishes.Any(c => c.Type == WishlistObjectType.Character && c.ObjectId == character)).ToListAsync()).OrderBy(x => x.Id).ToList();
        }

        // decks with the title on a public wishlist, the same for the kca command and the API
        public static Task<List<GameDeck>> LoadTitleWishersAsync(Database.DatabaseContext db, ulong title)
            => db.GameDecks.AsQueryable().AsNoTracking().Include(x => x.User)
                .Where(x => !x.WishlistIsPrivate && x.Wishes.Any(c => c.Type == WishlistObjectType.Title && c.ObjectId == title)).ToListAsync();

        // players with the character on a public wishlist, empty when there are none; refreshes the character's wishlist counter
        public async Task<(List<string> Users, int Count)> GetWhoWantsAsync(ulong character, string name, bool showNames, bool hideInactive, SocketGuild guild)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var wishlists = await LoadCharacterWishersAsync(db, character);
                var wCount = wishlists.Count;
                var aCount = wishlists.Count(x => x.IsUserActive(_time.Now()));
                if (hideInactive)
                {
                    wishlists = wishlists.Where(x => x.IsUserActive(_time.Now())).ToList();
                }

                var users = wishlists.Count < 1 ? new List<string>() : await _waifu.GetWhoWantsCardsStringAsync(wishlists, showNames, guild);

                var exe = new Executable($"kc-check-{character}", new Func<Task>(async () =>
                {
                    try
                    {
                        using (var dbs = new Database.DatabaseContext(_config))
                        {
                            _ = await dbs.CreateOrChangeWishlistCountByAsync(character, name, wCount, aCount, true);
                            await dbs.SaveChangesAsync();
                        }
                    }
                    catch (Exception ex)
                    {
                        // the player's action already succeeded, only the wishlist counter failed
                        _logger.LogError($"Waifu: wishlist count {character}: {ex}");
                    }
                }));
                await _executor.TryAdd(exe, TimeSpan.FromSeconds(1));

                return (users, wishlists.Count);
            }
        }

        // players with the title on a public wishlist, empty when there are none
        public async Task<(List<string> Users, int Count)> GetWhoWantsTitleAsync(ulong title, bool showNames, bool hideInactive, SocketGuild guild)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var wishlists = await LoadTitleWishersAsync(db, title);
                if (hideInactive)
                {
                    wishlists = wishlists.Where(x => x.IsUserActive(_time.Now())).ToList();
                }

                var users = wishlists.Count < 1 ? new List<string>() : await _waifu.GetWhoWantsCardsStringAsync(wishlists, showNames, guild);
                return (users, wishlists.Count);
            }
        }

        // a list that fits one page is a single embed, a longer one is split into numbered pages
        public static List<Embed> WhoWantsPages(string header, List<string> users)
        {
            var reserve = DiscordLimits.CountElements(header) + 2;
            var pages = DiscordLimits.Paginate(users, reserve, maxLength: DiscordLimits.SafeDescriptionLength - header.Length - 20);
            if (pages.Count <= 1)
                return new List<Embed> { $"{header}\n\n{string.Join('\n', users)}".ToEmbedMessage(EMType.Info).Build() };

            var embeds = new List<Embed>();
            for (int i = 0; i < pages.Count; i++)
            {
                var page = $"**[{i + 1}/{pages.Count}]:**\n\n{string.Join('\n', pages[i])}";
                if (i == 0) page = $"{header}\n{page}";
                embeds.Add(page.ToEmbedMessage(EMType.Info).Build());
            }
            return embeds;
        }

        // runs in the player's queue like the żdodaj command
        public async Task<ExecutionResult> AddToWishlistAsync(IUser user, WishlistObjectType type, ulong id, string name)
        {
            var change = new WishlistChange { Type = type, Ids = new List<ulong> { id } };
            WishlistAddResult result = null;
            var exe = new Executable($"wishlist-add-reaction u{user.Id}", new Func<Task>(async () =>
            {
                try
                {
                    using (var db = new Database.DatabaseContext(_config))
                    {
                        var editor = new WishlistEditor(_time, _shinden);
                        var res = await editor.AddAsync(db, user.Id, change, new Dictionary<ulong, string> { [id] = name }, user.GetUserNickInGuild());
                        result = (res as Microsoft.AspNetCore.Mvc.OkObjectResult)?.Value as WishlistAddResult;
                        QueryCache.ExpireTag(new string[] { CacheTags.User(user.Id) });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Waifu: wishlist add reaction u{user.Id}: {ex}");
                }
            }), user.Id, reason: "żdodaj");

            if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)) || !await exe.WaitAsync(Executable.ApiMaxWait) || result == null)
                return ExecutionResult.FromError(WishlistAddFailed);

            if (result.Added.Count < 1)
                return ExecutionResult.FromError($"już masz {name} na liście życzeń!");

            return ExecutionResult.FromSuccess($"dodał do listy życzeń: {name}");
        }

        public async Task SendCharacterPreviewAsync(IMessageChannel channel, IUser user, ulong characterId)
        {
            var info = await _shinden.GetCharacterInfoAsync(characterId);
            if (info == null)
            {
                await channel.SendMessageWithRetryAsync("", embed: Modules.PocketWaifu.CharacterNotFound(characterId).ToEmbedMessage(EMType.Error).Build());
                return;
            }

            await SendPreviewAsync(channel, user, info.ToEmbed(), AlterCharacterCardsUrl(info.Id), CharacterActions,
                (action, ch, u) => RunCharacterActionAsync(action, ch, u, info));
        }

        public async Task SendTitlePreviewAsync(IMessageChannel channel, IUser user, ulong titleId)
        {
            var (info, notFound) = await _shinden.GetInfoFromTitleWithStatusAsync(titleId);
            if (info == null)
            {
                await channel.SendMessageWithRetryAsync("", embed: Modules.PocketWaifu.TitleNotFound(notFound ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable, titleId)
                    .ToEmbedMessage(EMType.Error).Build());
                return;
            }

            await SendPreviewAsync(channel, user, info.ToEmbed(), AlterTextSearchUrl(info.Title), TitleActions,
                (action, ch, u) => RunTitleActionAsync(action, ch, u, info));
        }

        private async Task SendPreviewAsync(IMessageChannel channel, IUser user, Embed embed, string alterUrl, PreviewAction[] actions,
            Func<PreviewAction, IMessageChannel, IUser, Task> run)
        {
            var alter = new ComponentBuilder().WithButton("Alter", style: ButtonStyle.Link, url: alterUrl).Build();
            var msg = await channel.SendMessageWithRetryAsync("", embed: WithLegend(embed, actions), components: alter);
            if (msg == null) return;

            var session = new PreviewSession(user, msg, actions, run, embed);
            await _sessions.KillSessionIfExistAsync(session);
            await _sessions.TryAddSession(session);

            try
            {
                await msg.AddReactionsAsync(actions.Select(x => (IEmote)EmoteFor(x)).ToArray());
            }
            catch (Exception ex)
            {
                _logger.Log($"Preview: reactions m{msg.Id}: {ex.Message}");
            }
        }

        public async Task RunCharacterActionAsync(PreviewAction action, IMessageChannel channel, IUser user, ICharacterInfo info)
        {
            var guild = (channel as SocketGuildChannel)?.Guild;
            List<Embed> pages;
            switch (action)
            {
                case PreviewAction.Cards:
                    pages = await GetCardsAsync(info, guild)
                        ?? new List<Embed> { NoCards(info).ToEmbedMessage(EMType.Error).Build() };
                    break;

                case PreviewAction.WhoWants:
                {
                    var (users, count) = await GetWhoWantsAsync(info.Id, info.ToString(), false, false, guild);
                    pages = count < 1
                        ? new List<Embed> { NobodyWantsCharacter.ToEmbedMessage(EMType.Error).Build() }
                        : WhoWantsPages(WhoWantsHeader($"[{info}]({info.CharacterUrl})", count), users);
                    break;
                }

                default:
                    pages = new List<Embed> { (await AddToWishlistAsync(user, WishlistObjectType.Character, info.Id, info.ToString())).ToEmbedMessage($"{user.Mention} ").Build() };
                    break;
            }

            await DeliverAsync(channel, user, pages);
        }

        public async Task RunTitleActionAsync(PreviewAction action, IMessageChannel channel, IUser user, ITitleInfo info)
        {
            List<Embed> pages;
            if (action == PreviewAction.WhoWants)
            {
                var (users, count) = await GetWhoWantsTitleAsync(info.Id, false, false, (channel as SocketGuildChannel)?.Guild);
                pages = count < 1
                    ? new List<Embed> { NobodyWantsTitle.ToEmbedMessage(EMType.Error).Build() }
                    : WhoWantsPages(TitleWhoWantsHeader(info.Title, count), users);
            }
            else
            {
                pages = new List<Embed> { (await AddToWishlistAsync(user, WishlistObjectType.Title, info.Id, info.Title)).ToEmbedMessage($"{user.Mention} ").Build() };
            }

            await DeliverAsync(channel, user, pages);
        }

        // outside the waifu command channels everything goes to DM, like a command the channel does not allow would not answer there
        private async Task DeliverAsync(IMessageChannel channel, IUser user, List<Embed> pages)
        {
            var toDm = !await RequireWaifuCommandChannel.IsAllowedAsync(_config, channel, user);
            if (!toDm && pages.Count == 1)
            {
                await channel.SendMessageWithRetryAsync("", embed: pages[0]);
                return;
            }

            var res = await _helper.SendEmbedsOnDMAsync(user, pages);
            if (!toDm || !res)
                await channel.SendMessageWithRetryAsync("", embed: res.ToEmbedMessage($"{user.Mention} ").Build());
        }
    }
}
