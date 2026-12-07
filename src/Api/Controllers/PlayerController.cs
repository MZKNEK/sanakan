#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Discord.WebSocket;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Models;
using Sanakan.Config;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services;
using Sanakan.Services.Executor;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Session;
using Sanakan.Services.Session.Models;
using Sanakan.Services.Time;

namespace Sanakan.Api.Controllers
{
    /// <summary>
    /// Operacje gracza na własnym koncie (wymagany x-user-key lub Bearer od użytkownika)
    /// </summary>
    [ApiController]
    [Route("api/waifu")]
    [Authorize(Policy = "Player")]
    public class PlayerController : ControllerBase
    {
        public const int MaxTagNameLength = 100;
        public const int MaxExchangeConditionsLength = 2000;
        public const int MaxCardsPerOperation = 1000;
        public const int MaxTitleLookupsPerRequest = 50;
        public const int MaxWishlistAddsPerRequest = 50;
        public const string NotOnShindenCode = "not_on_shinden";

        private static readonly TagType[] _defaultTags = new[]
        {
            TagType.Favorite, TagType.Gallery, TagType.Reservation, TagType.Exchange, TagType.TrashBin
        };

        private readonly IConfig _config;
        private readonly ISystemTime _time;
        private readonly IExecutor _executor;
        private readonly TagHelper _tags;
        private readonly Waifu _waifu;
        private readonly SessionManager _sessions;
        private readonly Shinden _shinden;
        private readonly DiscordSocketClient _client;

        public PlayerController(IConfig config, ISystemTime time, IExecutor executor, TagHelper tags, Waifu waifu, SessionManager sessions, Shinden shinden,
            DiscordSocketClient client = null)
        {
            _client = client;
            _config = config;
            _time = time;
            _executor = executor;
            _tags = tags;
            _waifu = waifu;
            _sessions = sessions;
            _shinden = shinden;
        }

        /// <summary>
        /// Pobiera wszystkie sklepiki z ofertami, opisami, cenami i walutami zgodnymi z komendami bota.
        /// </summary>
        [HttpGet("shops"), ProducesResponseType(typeof(List<Shop>), 200)]
        public IActionResult GetShopList()
        {
            if (!TryGetDiscordId(out _))
                return NoClaim();

            return Ok(Enum.GetValues<ShopType>().Select(type => Shop.From(_waifu, type)).ToList());
        }

        /// <summary>
        /// Pobiera ofertę wybranego sklepiku z opisami przedmiotów, cenami i walutą.
        /// </summary>
        /// <param name="type">normal (0) — Sklepik za TC; pvp (1) — Koszary za PC; activity (2) — Kiosk za AC.</param>
        /// <response code="400">Nieznany typ sklepiku.</response>
        [HttpGet("shops/{type}"), ProducesResponseType(typeof(Shop), 200)]
        public IActionResult GetShop(ShopType type)
        {
            if (!TryGetDiscordId(out _))
                return NoClaim();

            if (!Enum.IsDefined(typeof(ShopType), type))
                return "Unknown shop type!".ToResponse(400);

            return Ok(Shop.From(_waifu, type));
        }

        /// <summary>
        /// Pobiera listę pakietów użytkownika
        /// </summary>
        /// <returns>pakiety, numer odpowiada numerowi w api/waifu/boosterpack/open/{numer}</returns>
        [HttpGet("boosterpacks"), ProducesResponseType(typeof(List<UserBoosterPack>), 200)]
        public Task<IActionResult> GetUserBoosterPacksAsync()
            => WithPlayerAsync(q => q.Include(x => x.GameDeck).ThenInclude(x => x.BoosterPacks),
                user => Waifu.OrderPacksForNumbering(user.GameDeck.BoosterPacks).Select((x, i) => UserBoosterPack.From(x, i + 1)).ToList());

        /// <summary>
        /// Pobiera listę przedmiotów użytkownika
        /// </summary>
        /// <returns>przedmioty, numer odpowiada numerowi w poleceniach bota</returns>
        [HttpGet("items"), ProducesResponseType(typeof(List<UserItem>), 200)]
        public Task<IActionResult> GetUserItemsAsync()
            => WithPlayerAsync(q => q.Include(x => x.GameDeck).ThenInclude(x => x.Items), user => user.GetAllItems().Select((x, i) => UserItem.From(x, i + 1)).ToList());

        /// <summary>
        /// Pobiera postęp misji dziennych i tygodniowych
        /// </summary>
        [HttpGet("missions"), ProducesResponseType(typeof(UserMissions), 200)]
        public Task<IActionResult> GetMissionsAsync()
            => WithPlayerAsync(q => q.Include(x => x.TimeStatuses), user => UserMissions.From(user, _time.Now()));

        /// <summary>
        /// Pobiera dzienne limity i czasy odnowienia (drobne, zaskórniaki, karta+, rynek, PvP, pakiety, druciarstwo)
        /// </summary>
        [HttpGet("limits"), ProducesResponseType(typeof(UserLimits), 200)]
        public Task<IActionResult> GetLimitsAsync()
            => WithPlayerAsync(q => q.Include(x => x.TimeStatuses).Include(x => x.GameDeck).ThenInclude(x => x.Cards.Where(c => c.FromFigure)),
                user => UserLimits.From(user, _time.Now(), _config.Get().PacksPerDay));

        /// <summary>
        /// Pobiera aktywną talię, jej moc i informację czy można grać w PvP
        /// </summary>
        [HttpGet("deck"), ProducesResponseType(typeof(UserDeck), 200)]
        public Task<IActionResult> GetDeckAsync()
            => WithPlayerAsync(q => q.Include(x => x.TimeStatuses).Include(x => x.GameDeck).ThenInclude(x => x.Cards.Where(c => c.Active)),
                user => UserDeck.From(user, _time.Now()));

        /// <summary>
        /// Pobiera własną listę życzeń (również gdy jest prywatna)
        /// </summary>
        /// <param name="titleCharacters">
        /// czy dołączyć do wpisów title postacie z tych tytułów; tytuły z pamięci podręcznej (do 8 h) są zawsze dołączane,
        /// z shindena pobieranych jest najwyżej 50 kolejnych, reszta trafia do skippedTitles
        /// </param>
        [HttpGet("wishlist"), ProducesResponseType(typeof(UserWishlist), 200)]
        public async Task<IActionResult> GetWishlistAsync([FromQuery] bool titleCharacters = false)
        {
            var result = await WithPlayerAsync(q => q.Include(x => x.GameDeck).ThenInclude(x => x.Wishes), user => UserWishlist.From(user.GameDeck));
            if (!titleCharacters || result is not OkObjectResult { Value: UserWishlist wishlist } || !TryGetDiscordId(out var discordId))
                return result;

            wishlist.SkippedTitles = new List<ulong>();
            var titles = wishlist.Entries.Where(x => x.Type == WishlistObjectType.Title).ToList();
            if (titles.Count == 0)
                return result;

            var ids = new List<ulong>();
            var fromShinden = 0;
            foreach (var id in titles.Select(x => x.ObjectId).Distinct())
            {
                if (_shinden.HasFreshCharactersFromTitle(id) || fromShinden++ < MaxTitleLookupsPerRequest)
                    ids.Add(id);
                else
                    wishlist.SkippedTitles.Add(id);
            }

            var owned = await GetOwnedCharactersAsync(discordId);
            var lookups = await BoundedParallel.SelectAsync(ids, BoundedParallel.ShindenLookups, _shinden.GetCharactersFromTitleAsync);
            var byTitle = ids.Zip(lookups).Where(x => x.Second != null).ToDictionary(x => x.First, x => x.Second);

            foreach (var entry in titles)
            {
                if (byTitle.TryGetValue(entry.ObjectId, out var relations))
                    entry.Characters = UserTitleCharacter.From(relations, owned);
            }

            return result;
        }

        /// <summary>
        /// Dodaje tytuły lub postacie do listy życzeń (jak polecenia żdodaj i żdodajs)
        /// </summary>
        /// <param name="change">type: title albo character; ids: najwyżej 50 id z shindena; persistent: wpis niekasujący się</param>
        /// <returns>dodane wpisy oraz id pominięte, bo już były na liście</returns>
        /// <response code="400">Brak id, za dużo id albo typ card (dodawanie kart nie jest wspierane)</response>
        /// <response code="404">Pole code: not_on_shinden (details.ids - id, których shinden nie zna); nic nie zostało dodane</response>
        /// <response code="503">Can't connect to shinden, retry after the Retry-After header; nic nie zostało dodane</response>
        [HttpPost("wishlist"), ProducesResponseType(typeof(WishlistAddResult), 200)]
        public async Task<IActionResult> AddToWishlistAsync([FromBody] WishlistChange change)
        {
            if (!TryGetDiscordId(out _))
                return NoClaim();

            if (change == null || (change.Type != WishlistObjectType.Title && change.Type != WishlistObjectType.Character))
                return "Only titles and characters can be added!".ToResponse(400);

            var invalid = ValidateWishlistIds(change.Ids, MaxWishlistAddsPerRequest);
            if (invalid != null) return invalid;

            var ids = change.Ids.Distinct().ToList();
            var lookups = await BoundedParallel.SelectAsync(ids, BoundedParallel.ShindenLookups, id => GetWishNameAsync(change.Type, id));
            var notFound = ids.Zip(lookups).Where(x => x.Second.Name == null && x.Second.NotFound).Select(x => x.First).ToList();
            if (notFound.Count > 0)
                return ApiResponses.WithCode(404, NotOnShindenCode, "Not found on shinden!", new { ids = notFound });

            if (lookups.Any(x => x.Name == null))
                return ApiResponses.ShindenUnavailable(Response);

            var names = ids.Zip(lookups).ToDictionary(x => x.First, x => x.Second.Name);
            return await RunAsPlayerAsync("wishlist-add", async (db, discordId) =>
            {
                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                var deck = buser.GameDeck;
                var already = ids.Where(id => deck.Wishes.Any(x => x.Type == change.Type && x.ObjectId == id)).ToList();
                var added = new List<WishlistObject>();
                foreach (var id in ids.Except(already))
                {
                    var wish = new WishlistObject
                    {
                        Type = change.Type,
                        ObjectId = id,
                        ObjectName = names[id],
                        Entry = change.Persistent ? WishlistEntryType.Persistent : WishlistEntryType.Normal,
                    };

                    if (!deck.WishlistIsPrivate)
                    {
                        if (wish.AffectsWishlistCount())
                            await db.CreateOrChangeWishlistCountByAsync(wish.ObjectId, wish.ObjectName);

                        var isTitle = wish.Type == WishlistObjectType.Title;
                        await db.UserActivities.AddAsync(new UserActivityBuilder(_time).AddMisc(isTitle ? $"t:{wish.ObjectName}" : $"c:{wish.ObjectName.Trim()}")
                            .WithUser(buser, GetNick(discordId) ?? "")
                            .WithType(isTitle ? ActivityType.AddedToWishlistTitle : ActivityType.AddedToWishlistCharacter, wish.ObjectId).Build());
                    }

                    deck.Wishes.Add(wish);
                    added.Add(wish);
                }

                if (added.Count > 0)
                {
                    buser.MarkActivity(_time.Now());
                    await db.SaveChangesAsync();
                }

                return Ok(new WishlistAddResult { Added = added.Select(UserWishlistEntry.From).ToList(), AlreadyOnList = already });
            });
        }

        /// <summary>
        /// Usuwa tytuły, postacie lub karty z listy życzeń (jak polecenie żusuń)
        /// </summary>
        /// <param name="change">type: title, character albo card; ids: id z shindena lub WID kart (persistent jest pomijane)</param>
        /// <returns>usunięte id oraz id, których nie było na liście</returns>
        /// <response code="400">Brak id, za dużo id albo nieznany typ</response>
        [HttpDelete("wishlist"), ProducesResponseType(typeof(WishlistRemoveResult), 200)]
        public Task<IActionResult> RemoveFromWishlistAsync([FromBody] WishlistChange change)
        {
            if (change == null || !Enum.IsDefined(change.Type))
                return Task.FromResult<IActionResult>("Unknown wishlist entry type!".ToResponse(400));

            var invalid = ValidateWishlistIds(change.Ids, MaxCardsPerOperation);
            if (invalid != null) return Task.FromResult(invalid);

            return RunAsPlayerAsync("wishlist-remove", async (db, discordId) =>
            {
                var unique = change.Ids.Distinct().ToList();
                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                var deck = buser.GameDeck;
                var wishes = deck.Wishes.Where(x => x.Type == change.Type && unique.Contains(x.ObjectId)).ToList();
                foreach (var wish in wishes)
                {
                    if (wish.AffectsWishlistCount() && !deck.WishlistIsPrivate)
                        await db.CreateOrChangeWishlistCountByAsync(wish.ObjectId, wish.ObjectName, -1, -1);

                    deck.Wishes.Remove(wish);
                }

                if (wishes.Count > 0)
                    await db.SaveChangesAsync();

                var removed = wishes.Select(x => x.ObjectId).Distinct().ToList();
                return Ok(new WishlistRemoveResult { Removed = removed, NotOnList = unique.Except(removed).ToList() });
            });
        }

        private async Task<(string Name, bool NotFound)> GetWishNameAsync(WishlistObjectType type, ulong id)
        {
            if (type == WishlistObjectType.Title)
            {
                var (title, titleNotFound) = await _shinden.GetInfoFromTitleWithStatusAsync(id);
                return (title?.Title, titleNotFound);
            }

            var (character, notFound) = await _shinden.GetCharacterInfoWithStatusAsync(id);
            return (character?.ToString(), notFound);
        }

        public static IActionResult ValidateWishlistIds(List<ulong> ids, int max)
        {
            if (ids == null || ids.Count < 1)
                return "No ids provided!".ToResponse(400);

            if (ids.Count > max)
                return $"Too many ids (max {max})!".ToResponse(400);

            return null;
        }

        /// <summary>
        /// Pobiera postacie z tytułu (dowolnego, nie tylko z listy życzeń) wraz z informacją, czy użytkownik ma już ich karty
        /// </summary>
        /// <param name="id">id tytułu na shinden</param>
        /// <response code="404">Title not found</response>
        /// <response code="503">Can't connect to shinden, retry after the Retry-After header</response>
        [HttpGet("titles/{id}/characters"), ProducesResponseType(typeof(List<UserTitleCharacter>), 200)]
        public async Task<IActionResult> GetTitleCharactersAsync(ulong id)
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            var (relations, notFound) = await _shinden.GetCharactersFromTitleWithStatusAsync(id);
            if (relations == null)
                return notFound ? "Title not found!".ToResponse(404) : ApiResponses.ShindenUnavailable(Response);

            return Ok(UserTitleCharacter.From(relations, await GetOwnedCharactersAsync(discordId)));
        }

        private async Task<HashSet<ulong>> GetOwnedCharactersAsync(ulong discordId)
        {
            using (var db = new Database.DatabaseContext(_config))
                return await db.GetOwnedCharactersAsync(discordId);
        }

        /// <summary>
        /// Pobiera graczy, którzy dziś pokonali użytkownika w PvP (lista polecenia rewanże)
        /// </summary>
        [HttpGet("revenge"), ProducesResponseType(typeof(UserRevenges), 200)]
        public async Task<IActionResult> GetRevengeListAsync()
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            using (var db = new Database.DatabaseContext(_config))
            {
                if (!await db.Users.AsQueryable().AnyAsync(x => x.Id == discordId))
                    return "User not found!".ToResponse(404);

                var revenge = await db.GetTodayRevengeListAsync(discordId, _time.Now().Date);
                var ids = revenge.Targets.Select(x => x.AttackerId).ToList();
                var shindenIds = await db.Users.AsNoTracking().Where(x => ids.Contains(x.Id) && x.Shinden != 0).ToDictionaryAsync(x => x.Id, x => x.Shinden);
                var storedNames = await db.PlayerNames.AsNoTracking().Where(x => ids.Contains(x.UserId)).ToDictionaryAsync(x => x.UserId, x => x.Name);

                return Ok(new UserRevenges
                {
                    Used = revenge.Used,
                    Players = revenge.Targets.Select((x, i) => new UserRevengeTarget
                    {
                        Number = i + 1,
                        DiscordId = x.AttackerId.ToString(),
                        Nick = GetNick(x.AttackerId) ?? storedNames.GetValueOrDefault(x.AttackerId),
                        ShindenId = shindenIds.TryGetValue(x.AttackerId, out var shinden) ? shinden.ToString() : null,
                        Wins = x.Wins,
                        Avenged = x.Avenged,
                    }).ToList(),
                });
            }
        }

        protected virtual string GetNick(ulong id)
        {
            var user = (Discord.IUser)_client?.GetGuild(UserController.MainGuildId)?.GetUser(id) ?? _client?.GetUser(id);
            return user?.GetUserNickInGuild();
        }

        /// <summary>
        /// Pobiera figurki i ich części
        /// </summary>
        [HttpGet("figures"), ProducesResponseType(typeof(List<UserFigure>), 200)]
        public Task<IActionResult> GetFiguresAsync()
            => WithPlayerAsync(q => q.Include(x => x.GameDeck).ThenInclude(x => x.Figures), user => user.GameDeck.Figures.Select(UserFigure.From).ToList());

        /// <summary>
        /// Pobiera własne i domyślne oznaczenia wraz z liczbą oznaczonych kart
        /// </summary>
        [HttpGet("tags"), ProducesResponseType(typeof(UserTags), 200)]
        public async Task<IActionResult> GetTagsAsync()
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            using (var db = new Database.DatabaseContext(_config))
            {
                var user = await db.GetUserWithDeckAsync(discordId);
                if (user == null)
                    return "User not found!".ToResponse(404);

                var custom = await db.Tags.AsQueryable().AsNoTracking().Where(x => x.GameDeckId == discordId).ToListAsync();
                var ordered = user.GameDeck.TagsOrder == TagsOrder.Alphabetically
                    ? custom.OrderBy(x => x.Name).ThenBy(x => x.Id) : custom.OrderBy(x => x.Id);

                var counts = (await db.Cards.AsQueryable().Where(x => x.GameDeckId == discordId).SelectMany(x => x.Tags).GroupBy(x => x.Id)
                    .Select(x => new { x.Key, Count = x.LongCount() }).ToListAsync()).ToDictionary(x => x.Key, x => x.Count);
                long CountOf(ulong id) => counts.TryGetValue(id, out var c) ? c : 0;

                return Ok(new UserTags
                {
                    Custom = ordered.Select(x => new UserTag { Id = x.Id, Name = x.Name, CardCount = CountOf(x.Id) }).ToList(),
                    Default = _defaultTags.Select(x => _tags.GetTag(x)).Select(x => new UserTag { Id = x.Id, Name = x.Name, CardCount = CountOf(x.Id) }).ToList(),
                    Max = user.GameDeck.MaxNumberOfTags,
                    Order = user.GameDeck.TagsOrder,
                });
            }
        }

        /// <summary>
        /// Tworzy własne oznaczenie
        /// </summary>
        /// <param name="name">nazwa (bez spacji)</param>
        /// <response code="400">Invalid tag name</response>
        /// <response code="409">
        /// Pole code: tag_exists (details.tagId - istniejące oznaczenie o tej nazwie, np. po powtórzeniu żądania),
        /// tag_too_similar (za podobne do domyślnego) albo tag_limit (osiągnięto limit oznaczeń)
        /// </response>
        [HttpPost("tags"), ProducesResponseType(typeof(UserTag), 201)]
        public Task<IActionResult> CreateTagAsync([FromBody] string name)
        {
            var invalid = ValidateTagName(name);
            if (invalid != null) return Task.FromResult(invalid);

            return RunAsPlayerAsync("tag-create", async (db, discordId) =>
            {
                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                var existing = buser.GameDeck.Tags.FirstOrDefault(x => x.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
                if (existing != null)
                    return TagExists(existing);

                if (buser.GameDeck.MaxNumberOfTags <= buser.GameDeck.Tags.Count)
                    return ApiResponses.Conflict(TagLimitCode, "Tag limit reached!");

                if (_tags.IsSimilar(name))
                    return TagTooSimilar();

                var tag = new Tag { Name = name };
                buser.GameDeck.Tags.Add(tag);
                await db.SaveChangesAsync();

                return StatusCode(201, new UserTag { Id = tag.Id, Name = tag.Name, CardCount = 0 });
            });
        }

        /// <summary>
        /// Zmienia nazwę własnego oznaczenia
        /// </summary>
        /// <param name="id">id oznaczenia</param>
        /// <param name="name">nowa nazwa (bez spacji)</param>
        /// <response code="400">Invalid tag name</response>
        /// <response code="404">Tag not found</response>
        /// <response code="409">Pole code: tag_exists (details.tagId - inne oznaczenie o tej nazwie) albo tag_too_similar</response>
        [HttpPut("tags/{id}")]
        public Task<IActionResult> RenameTagAsync(ulong id, [FromBody] string name)
        {
            var invalid = ValidateTagName(name);
            if (invalid != null) return Task.FromResult(invalid);

            return RunAsPlayerAsync("tag-rename", async (db, discordId) =>
            {
                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                var tag = buser.GameDeck.Tags.FirstOrDefault(x => x.Id == id);
                if (tag == null)
                    return "Tag not found!".ToResponse(404);

                if (_tags.IsSimilar(name))
                    return TagTooSimilar();

                var other = buser.GameDeck.Tags.FirstOrDefault(x => x.Id != id && x.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
                if (other != null)
                    return TagExists(other);

                tag.Name = name;
                await db.SaveChangesAsync();

                return "Tag renamed!".ToResponse(200);
            });
        }

        /// <summary>
        /// Usuwa własne oznaczenie (znika też ze wszystkich kart)
        /// </summary>
        /// <param name="id">id oznaczenia</param>
        /// <response code="404">Tag not found</response>
        [HttpDelete("tags/{id}")]
        public Task<IActionResult> DeleteTagAsync(ulong id)
            => RunAsPlayerAsync("tag-delete", async (db, discordId) =>
            {
                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                var tag = buser.GameDeck.Tags.FirstOrDefault(x => x.Id == id);
                if (tag == null)
                    return "Tag not found!".ToResponse(404);

                buser.GameDeck.Tags.Remove(tag);
                await db.SaveChangesAsync();

                return "Tag deleted!".ToResponse(200);
            });

        /// <summary>
        /// Ustawia sortowanie własnych oznaczeń
        /// </summary>
        /// <param name="order">id lub alphabetically</param>
        [HttpPut("tags/order")]
        public Task<IActionResult> SetTagsOrderAsync([FromBody] TagsOrder order)
            => RunAsPlayerAsync("tag-order", async (db, discordId) =>
            {
                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                buser.GameDeck.TagsOrder = order;
                await db.SaveChangesAsync();

                return "Tags order changed!".ToResponse(200);
            });

        /// <summary>
        /// Dodaje oznaczenie (własne lub domyślne) do kart
        /// </summary>
        /// <param name="id">id oznaczenia</param>
        /// <param name="wids">WID kart</param>
        /// <returns>liczba oznaczonych kart</returns>
        /// <response code="400">No cards / too many cards</response>
        /// <response code="404">Tag not found</response>
        [HttpPost("tags/{id}/cards")]
        public Task<IActionResult> AddTagToCardsAsync(ulong id, [FromBody] List<ulong> wids)
            => ChangeCardsTagAsync(id, wids, true);

        /// <summary>
        /// Usuwa oznaczenie (własne lub domyślne) z kart
        /// </summary>
        /// <param name="id">id oznaczenia</param>
        /// <param name="wids">WID kart</param>
        /// <returns>liczba kart, z których usunięto oznaczenie</returns>
        /// <response code="400">No cards / too many cards</response>
        /// <response code="404">Tag not found</response>
        [HttpPost("tags/{id}/cards/remove")]
        public Task<IActionResult> RemoveTagFromCardsAsync(ulong id, [FromBody] List<ulong> wids)
            => ChangeCardsTagAsync(id, wids, false);

        /// <summary>
        /// Ustawia zasady wymiany (pusty tekst lub null kasuje zasady)
        /// </summary>
        /// <param name="conditions">zasady wymiany</param>
        /// <response code="400">Text too long</response>
        [HttpPut("exchange-conditions")]
        public Task<IActionResult> SetExchangeConditionsAsync([FromBody] string conditions)
        {
            if (conditions?.Length > MaxExchangeConditionsLength)
                return Task.FromResult<IActionResult>("Text too long!".ToResponse(400));

            return RunAsPlayerAsync("exchange-conditions", async (db, discordId) =>
            {
                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                buser.GameDeck.ExchangeConditions = string.IsNullOrWhiteSpace(conditions) ? null : conditions;
                await db.SaveChangesAsync();

                return "Exchange conditions changed!".ToResponse(200);
            });
        }

        /// <summary>
        /// Ustawia kolejność kart w galerii
        /// </summary>
        /// <param name="wids">WID kart w kolejności wyświetlania</param>
        /// <response code="400">No cards / too many cards</response>
        [HttpPut("gallery/order")]
        public Task<IActionResult> SetGalleryOrderAsync([FromBody] List<ulong> wids)
        {
            var invalid = ValidateCardList(wids);
            if (invalid != null) return Task.FromResult(invalid);

            return RunAsPlayerAsync("gallery-order", async (db, discordId) =>
            {
                var unique = wids.Distinct().ToList();
                var owned = await db.Cards.AsQueryable().Where(x => x.GameDeckId == discordId && unique.Contains(x.Id)).Select(x => x.Id).ToListAsync();
                if (owned.Count != unique.Count)
                    return "Some cards are not yours!".ToResponse(400);

                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                buser.GameDeck.GalleryOrderedIds = string.Join(" ", unique);
                await db.SaveChangesAsync();

                return "Gallery order changed!".ToResponse(200);
            });
        }

        /// <summary>
        /// Ustawia ulubioną postać na profilu (0 - reset)
        /// </summary>
        /// <param name="wid">WID posiadanej karty z postacią (karta nie może być w klatce)</param>
        /// <response code="200">Waifu changed / reset / unchanged (the character was already set)</response>
        /// <response code="404">Card not found or in cage</response>
        /// <response code="409">User is in an exchange</response>
        [HttpPut("waifu/{wid}")]
        public Task<IActionResult> SetWaifuAsync(ulong wid)
            => RunAsPlayerAsync("waifu", async (db, discordId) =>
            {
                if (_sessions.SessionExist(discordId, typeof(ExchangeSession)))
                    return "User is in an exchange!".ToResponse(409);

                var buser = await db.GetUserOrCreateWithCardsAsync(discordId, _time, wid);
                var waifuCharacter = buser.GameDeck.Waifu;
                if (waifuCharacter != 0)
                    await db.LoadCardsAsync(buser.GameDeck, x => x.Character == waifuCharacter);
                if (wid == 0)
                {
                    if (buser.GameDeck.Waifu != 0)
                    {
                        LowerPreviousWaifusAffection(buser);
                        buser.GameDeck.Waifu = 0;
                        buser.GameDeck.PremiumWaifu = 0;
                        await db.SaveChangesAsync();
                    }
                    return "Waifu reset!".ToResponse(200);
                }

                var card = buser.GameDeck.Cards.FirstOrDefault(x => x.Id == wid && !x.InCage);
                if (card == null)
                    return "Card not found or in cage!".ToResponse(404);

                if (buser.GameDeck.Waifu == card.Character)
                    return "Waifu unchanged!".ToResponse(200);

                LowerPreviousWaifusAffection(buser);
                buser.GameDeck.Waifu = card.Character;
                buser.GameDeck.PremiumWaifu = 0;
                await db.SaveChangesAsync();

                return "Waifu changed!".ToResponse(200);
            });

        private static void LowerPreviousWaifusAffection(User buser)
        {
            foreach (var card in buser.GameDeck.Cards.Where(x => x.Character == buser.GameDeck.Waifu))
            {
                card.Affection -= 5;
                if (buser.GameDeck.PremiumWaifu != 0)
                    card.Affection -= 50;

                _ = card.CalculateCardPower();
            }
        }

        private Task<IActionResult> ChangeCardsTagAsync(ulong tagId, List<ulong> wids, bool add)
        {
            var invalid = ValidateCardList(wids);
            if (invalid != null) return Task.FromResult(invalid);

            return RunAsPlayerAsync(add ? "tag-add" : "tag-remove", async (db, discordId) =>
            {
                var isDefault = _defaultTags.Any(x => _tags.GetTagId(x) == tagId);
                var tag = await db.Tags.AsQueryable().FirstOrDefaultAsync(x => x.Id == tagId && (isDefault || x.GameDeckId == discordId));
                if (tag == null)
                    return "Tag not found!".ToResponse(404);

                var cards = await db.Cards.AsQueryable().Where(x => x.GameDeckId == discordId).Include(x => x.Tags)
                    .Where(x => wids.Contains(x.Id) && x.Tags.Any(t => t.Id == tagId) != add).ToListAsync();

                foreach (var card in cards)
                {
                    if (add) card.Tags.Add(tag);
                    else card.Tags.Remove(tag);
                }

                await db.SaveChangesAsync();
                return Ok(new { count = cards.Count });
            });
        }

        public static IActionResult ValidateTagName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsWhiteSpace) || name.Length > MaxTagNameLength)
                return $"Invalid tag name (1-{MaxTagNameLength} characters, no spaces)!".ToResponse(400);

            return null;
        }

        public static IActionResult ValidateCardList(List<ulong> wids)
        {
            if (wids == null || wids.Count < 1)
                return "No cards provided!".ToResponse(400);

            if (wids.Count > MaxCardsPerOperation)
                return $"Too many cards (max {MaxCardsPerOperation})!".ToResponse(400);

            return null;
        }

        // the read endpoints load the user and the deck row with only the parts they show
        private async Task<IActionResult> WithPlayerAsync<T>(Func<IQueryable<User>, IQueryable<User>> parts, Func<User, T> map)
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            using (var db = new Database.DatabaseContext(_config))
            {
                var user = await parts(db.Users.AsQueryable().Where(x => x.Id == discordId).Include(x => x.GameDeck))
                    .AsNoTracking().AsSplitQuery().FirstOrDefaultAsync();
                if (user == null)
                    return "User not found!".ToResponse(404);

                return Ok(map(user));
            }
        }

        private async Task<IActionResult> RunAsPlayerAsync(string name, Func<Database.DatabaseContext, ulong, Task<IActionResult>> action)
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            IActionResult result = null;
            var exe = new Executable($"api-{name} u{discordId}", new Func<Task>(async () =>
            {
                using (var db = CreateDatabaseContext())
                {
                    if (!await db.Users.AsQueryable().AnyAsync(x => x.Id == discordId))
                    {
                        result = "User not found!".ToResponse(404);
                        return;
                    }

                    result = await action(db, discordId);
                    QueryCache.ExpireTag(new string[] { CacheTags.User(discordId) });
                }
            }), discordId);

            if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                return ApiResponses.QueueFull(Response);

            if (!await exe.WaitAsync(Executable.ApiMaxWait))
                return "Command timed out".ToResponse(504);
            return result;
        }

        protected virtual Database.DatabaseContext CreateDatabaseContext() => new Database.DatabaseContext(_config);

        private bool TryGetDiscordId(out ulong discordId)
        {
            discordId = 0;
            var claim = HttpContext?.User?.Claims.FirstOrDefault(x => x.Type == "DiscordId");
            return claim != null && ulong.TryParse(claim.Value, out discordId);
        }

        private static IActionResult NoClaim() => "The appropriate claim was not found".ToResponse(403);

        public const string TagExistsCode = "tag_exists";
        public const string TagTooSimilarCode = "tag_too_similar";
        public const string TagLimitCode = "tag_limit";

        private static IActionResult TagExists(Tag tag) => ApiResponses.Conflict(TagExistsCode, "Tag already exists!", new { tagId = tag.Id });

        private static IActionResult TagTooSimilar() => ApiResponses.Conflict(TagTooSimilarCode, "Tag is too similar to default tag!");
    }
}
