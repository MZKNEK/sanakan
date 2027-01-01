#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Sanakan.Api.Models;
using Sanakan.Config;
using Discord.WebSocket;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Executor;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Time;
using Sanakan.ShindenCompat;

namespace Sanakan.Api.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class WaifuController : ControllerBase
    {
        private const uint MaxCardsPerRequest = 4000;
        public const int MaxProfileGalleryCards = 1000;
        private const int MaxPacksPerRequest = 100;
        private const uint MaxActivitiesPerRequest = 4000;
        private const int MaxTopCharacters = 1000;

        /// <summary>Zabezpiecza przesunięcie (uint) przed przepełnieniem rzutowania na int.</summary>
        private static int ClampOffset(uint offset) => (int)Math.Min(offset, int.MaxValue);

        private static readonly TimeSpan SearchCountLifetime = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan CardImageWait = TimeSpan.FromSeconds(3);
        private const string CardImageRetryAfter = "3";

        // a text search has to scan every card to count its results, so the count is kept while the same results are paged
        // or sorted; other filters are counted every time. A player's list drops it when the player's cards change.
        private static async Task<int> CountFilteredCardsAsync(Database.DatabaseContext db, IQueryable<Card> filtered, CardsQueryFilter filter, ulong deckId)
        {
            if (string.IsNullOrEmpty(filter.SearchText))
                return await filtered.CountAsync();

            var options = new MemoryCacheEntryOptions().SetAbsoluteExpiration(SearchCountLifetime);
            var tags = deckId == 0 ? Array.Empty<string>() : new[] { CacheTags.User(deckId) };
            var counts = await QueryCache.GetOrLoadAsync(db, SearchCountKey(filter, deckId), async () => new List<int> { await filtered.CountAsync() }, options, tags);
            return counts[0];
        }

        // the sort order and the page do not change the count
        internal static string SearchCountKey(CardsQueryFilter filter, ulong deckId)
        {
            static string Ids(IEnumerable<ulong> ids) => ids == null ? "" : string.Join(",", ids.Distinct().OrderBy(x => x));
            return $"search-count-{deckId}|{filter.SearchText.ToLowerInvariant()}|in:{Ids(filter.IncludeTags?.Select(x => x.Id))}|{filter.FilterTagsMethod}"
                + $"|ex:{Ids(filter.ExcludeTags?.Select(x => x.Id))}|cards:{Ids(filter.CardIds)}|chars:{Ids(filter.CharIds)}";
        }

        // the page is picked by ids only, so MySQL sorts narrow rows instead of whole cards (a tag can have 200k cards);
        // then only the cards of the page are loaded, in the picked order
        private static async Task<List<Card>> LoadPageAsync(Database.DatabaseContext db, IQueryable<Card> filtered, uint offset, uint count, Func<IQueryable<Card>, IQueryable<Card>> load)
        {
            var ids = await filtered.Select(x => x.Id).Skip(ClampOffset(offset)).Take((int)Math.Min(count, MaxCardsPerRequest)).ToListAsync();
            if (ids.Count == 0)
                return new List<Card>();

            var position = ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
            var cards = await load(db.Cards.AsQueryable().Where(x => ids.Contains(x.Id))).ToListAsync();
            return cards.OrderBy(x => position[x.Id]).ToList();
        }
        private const int MaxFilterItems = 1000;
        private const int MaxSearchTextLength = 100;

        private readonly Waifu _waifu;
        private readonly TagHelper _tags;
        private readonly IConfig _config;
        private readonly ISystemTime _time;
        private readonly IExecutor _executor;
        private readonly Expedition _expedition;
        private readonly ShindenClient _shClient;
        private readonly Services.Shinden _shinden;
        private readonly DiscordSocketClient _client;
        private readonly ILogger _logger;

        private const int MaxShindenFailures = 2;
        private int _shindenFailures;

        private const string ShindenPacksIdempotencyScope = "shinden-boosterpack";
        private const string ShindenOpenIdempotencyScope = "shinden-boosterpack-open";
        private const string DiscordPacksIdempotencyScope = "discord-boosterpack";
        private const string PlayerOpenIdempotencyScope = "player-boosterpack-open";

        public WaifuController(ShindenClient shClient, Waifu waifu, IExecutor executor, TagHelper tags,
            IConfig config, ISystemTime time, Services.Shinden shinden, DiscordSocketClient client, Expedition expedition,
            ILogger logger)
        {
            _time = time;
            _logger = logger;
            _tags = tags;
            _waifu = waifu;
            _client = client;
            _config = config;
            _shinden = shinden;
            _executor = executor;
            _shClient = shClient;
            _expedition = expedition;
        }

        protected virtual Database.DatabaseContext CreateDatabaseContext() => new Database.DatabaseContext(_config);

        /// <summary>
        /// Pobiera użytkowników posiadających kartę postaci
        /// </summary>
        /// <param name="id">id postaci z bazy shindena</param>
        /// <returns>lista id</returns>
        /// <response code="404">Users not found</response>
        [HttpGet("users/owning/character/{id}"), Authorize(Policy = "Site")]
        public async Task<ActionResult<IEnumerable<ulong>>> GetUsersOwningCharacterCardAsync(ulong id)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var shindenIds = await db.Cards.Include(x => x.GameDeck).ThenInclude(x => x.User)
                    .Where(x => x.Character == id && x.GameDeck.User.Shinden != 0).AsNoTracking().Select(x => x.GameDeck.User.Shinden).Distinct().ToListAsync();

                if (shindenIds.Count > 0)
                    return shindenIds;

                return "Users not found".ToResponse(404);
            }
        }

        /// <summary>
        /// Pobiera listę kart użytkownika
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <returns>lista kart</returns>
        /// <response code="404">User not found</response>
        [HttpGet("user/{id}/cards"), Authorize(Policy = "Site")]
        public async Task<ActionResult<IEnumerable<Database.Models.Card>>> GetUserCardsAsync(ulong id)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var user = await db.Users.AsQueryable().Where(x => id != 0 && x.Shinden == id)
                    .Include(x => x.GameDeck).ThenInclude(x => x.Cards).ThenInclude(x => x.Tags).AsNoTracking().AsSplitQuery().FirstOrDefaultAsync();

                if (user == null)
                {
                    return "User not found".ToResponse(404);
                }

                return Ok(user.GameDeck.Cards);
            }
        }

        /// <summary>
        /// Pobiera listę aktywności
        /// </summary>
        /// <param name="count">liczba wpisów (0 lub więcej niż limit oznacza limit - 4000)</param>
        /// <param name="users">id użytkowników shinden</param>
        /// <returns>lista aktywności</returns>
        [HttpPost("user/activity/{count}"), AllowAnonymous]
        public async Task<ActionResult<IEnumerable<UserActivity>>> GetUsersActivitiesAsync(uint count, [FromBody]List<ulong> users)
        {
            if (count == 0 || count > MaxActivitiesPerRequest)
                count = MaxActivitiesPerRequest;

            if (users != null && users.Count > MaxFilterItems)
                return "Too many users!".ToResponse(400);

            using (var db = new Database.DatabaseContext(_config))
            {
                var query = db.UserActivities.AsQueryable().AsSplitQuery().AsNoTracking();
                if (!users.IsNullOrEmpty())
                {
                    query = query.Where(x => users.Any(c => c == x.ShindenId));
                }
                return await query.OrderByDescending(x => x.Id).Take((int)count).ToListAsync();
            }
        }

        /// <summary>
        /// Pobiera listę aktywności od konkretnego id (maksymalnie 4000 najnowszych)
        /// </summary>
        /// <param name="lastId">id aktywności od której zacząć nową listę</param>
        /// <returns>lista aktywności</returns>
        [HttpGet("user/activity/{lastId}"), AllowAnonymous]
        public async Task<ActionResult<IEnumerable<UserActivity>>> GetUsersActivitiesFromIdAsync(ulong lastId)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                return await db.UserActivities.AsQueryable().Where(x => x.Id > lastId).AsNoTracking().OrderByDescending(x => x.Id).Take((int)MaxActivitiesPerRequest).ToListAsync();
            }
        }

        /// <summary>
        /// Pobiera x kart z przefiltrowanej listy wszystkich kart
        /// </summary>
        /// <param name="offset">przesunięcie</param>
        /// <param name="count">liczba kart</param>
        /// <param name="filter">filtry listy</param>
        /// <returns>lista kart</returns>
        [HttpPost("total/cards/{offset}/{count}"), AllowAnonymous]
        public async Task<ActionResult<FilteredCards>> GetCardsWithOffsetAndFilterAsync(uint offset, uint count, [FromBody]CardsQueryFilter filter)
        {
            var invalid = ValidateFilter(filter);
            if (invalid != null) return invalid;

            using (var db = new Database.DatabaseContext(_config))
            {
                var query = db.Cards.AsQueryable();
                // without a filter MySQL reads the sort index from the start, the hint would make it sort every card instead
                if (HasFilter(filter))
                    query = query.TagWith(Database.CardListHint.Tag);

                if (!string.IsNullOrEmpty(filter.SearchText))
                {
                    query = query.TagWith(Database.CardListHint.SearchTag)
                        .Where(x => x.Name.Contains(filter.SearchText) || x.Title.Contains(filter.SearchText));
                }

                query = CardsQueryFilter.Use(filter.OrderBy, query, _time.Now());
                query = FilterCardsByIds(query, filter);
                query = FilterCardsByTags(query, filter);
                var cards = await LoadPageAsync(db, query, offset, count,
                    page => page.AsSplitQuery().Include(x => x.GameDeck).ThenInclude(x => x.User).Include(x => x.Tags).AsNoTrackingWithIdentityResolution());

                return new FilteredCards{TotalCards = await CountFilteredCardsAsync(db, query, filter, 0), Cards = await ToViewWithUsernamesAsync(cards)};
            }
        }

        /// <summary>
        /// Pobiera x kart z przefiltowanej listy kart ultimate
        /// </summary>
        /// <param name="offset">przesunięcie</param>
        /// <param name="count">liczba kart</param>
        /// <param name="filter">filtry listy</param>
        /// <returns>lista kart</returns>
        [HttpPost("ultimate/cards/{offset}/{count}"), AllowAnonymous]
        public async Task<ActionResult<FilteredCards>> GetUltimateCardsWithOffsetAndFilterAsync(uint offset, uint count, [FromBody]CardsQueryFilter filter)
        {
            var invalid = ValidateFilter(filter);
            if (invalid != null) return invalid;

            using (var db = CreateDatabaseContext())
            {
                var expireTime = new MemoryCacheEntryOptions().SetAbsoluteExpiration(_time.Now().AddHours(4));
                // a bare boolean column makes MySQL guess 50% selectivity and scan all tag relations in the split tag query;
                // comparing with a parameter emits "= @p" and lets it start from the index
                var ultimate = true;
                var all = await db.Cards.AsQueryable().AsSplitQuery().Where(x => x.FromFigure == ultimate).Include(x => x.GameDeck).ThenInclude(x => x.User).Include(x => x.Tags)
                    .AsNoTrackingWithIdentityResolution().FromCacheAsync(db, "ultimate-cards", expireTime, CacheTags.UltimateCards);

                return await FilterCachedCardsAsync(all, filter, offset, count);
            }
        }

        /// <summary>
        /// Pobiera x kart z przefiltowanej listy unikatowych kart
        /// </summary>
        /// <param name="offset">przesunięcie</param>
        /// <param name="count">liczba kart</param>
        /// <param name="filter">filtry listy</param>
        /// <returns>lista kart</returns>
        [HttpPost("unique/cards/{offset}/{count}"), AllowAnonymous]
        public async Task<ActionResult<FilteredCards>> GetUniqueCardsWithOffsetAndFilterAsync(uint offset, uint count, [FromBody]CardsQueryFilter filter)
        {
            var invalid = ValidateFilter(filter);
            if (invalid != null) return invalid;

            using (var db = CreateDatabaseContext())
            {
                var expireTime = new MemoryCacheEntryOptions().SetAbsoluteExpiration(_time.Now().AddHours(8));
                // same reason as in the ultimate cards query
                var unique = true;
                var all = await db.Cards.AsQueryable().AsSplitQuery().Where(x => x.Unique == unique).Include(x => x.GameDeck).ThenInclude(x => x.User).Include(x => x.Tags)
                    .AsNoTrackingWithIdentityResolution().FromCacheAsync(db, "unique-cards", expireTime, CacheTags.UniqueCards);

                return await FilterCachedCardsAsync(all, filter, offset, count);
            }
        }

        /// <summary>
        /// Pobiera x kart z przefiltrowanej listy użytkownika
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <param name="offset">przesunięcie</param>
        /// <param name="count">liczba kart</param>
        /// <param name="filter">filtry listy</param>
        /// <returns>lista kart</returns>
        /// <response code="403">User on blacklist</response>
        /// <response code="404">User not found</response>
        [HttpPost("user/{id}/cards/{offset}/{count}"), AllowAnonymous]
        public async Task<ActionResult<FilteredCards>> GetUsersCardsByShindenIdWithOffsetAndFilterAsync(ulong id, uint offset, uint count, [FromBody]CardsQueryFilter filter)
        {
            var invalid = ValidateFilter(filter);
            if (invalid != null) return invalid;

            using (var db = new Database.DatabaseContext(_config))
            {
                var user = await db.Users.AsQueryable().Where(x => id != 0 && x.Shinden == id).Include(x => x.GameDeck).AsNoTracking().AsSplitQuery().FirstOrDefaultAsync();

                if (user == null)
                {
                    return "User not found".ToResponse(404);
                }

                if (user.IsBlacklisted)
                {
                    return "User on blacklist".ToResponse(403);
                }

                var deckId = user.GameDeck.Id;
                var query = db.Cards.AsQueryable().TagWith(Database.CardListHint.Tag).Where(x => x.GameDeckId == deckId);
                if (!string.IsNullOrEmpty(filter.SearchText))
                {
                    query = query.Where(x => x.Name.Contains(filter.SearchText) || x.Title.Contains(filter.SearchText));
                }

                query = CardsQueryFilter.Use(filter.OrderBy, query, _time.Now());
                query = FilterCardsByIds(query, filter);
                query = FilterCardsByTags(query, filter);

                var username = await GetUsernameAsync(user.Shinden);
                var cards = await LoadPageAsync(db, query, offset, count, page => page.AsSplitQuery().Include(x => x.Tags).AsNoTrackingWithIdentityResolution());

                return new FilteredCards{TotalCards = await CountFilteredCardsAsync(db, query, filter, deckId), Cards = cards.ToView(username, id, _time)};
            }
        }

        /// <summary>
        /// Pobiera x kart z listy użytkownika
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <param name="offset">przesunięcie</param>
        /// <param name="count">liczba kart</param>
        /// <returns>lista kart</returns>
        /// <response code="403">User on blacklist</response>
        /// <response code="404">User not found</response>
        [HttpGet("user/{id}/cards/{offset}/{count}"), AllowAnonymous]
        public async Task<ActionResult<IEnumerable<CardFinalView>>> GetUsersCardsByShindenIdWithOffsetAsync(ulong id, uint offset, uint count)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var user = await db.Users.AsQueryable().AsSplitQuery().Where(x => id != 0 && x.Shinden == id).Include(x => x.GameDeck).AsNoTracking().FirstOrDefaultAsync();

                if (user == null)
                {
                    return "User not found".ToResponse(404);
                }

                if (user.IsBlacklisted)
                {
                    return "User on blacklist".ToResponse(403);
                }

                var cards = await db.Cards.AsQueryable().AsSplitQuery().Where(x => x.GameDeckId == user.GameDeck.Id).Include(x => x.Tags).OrderBy(x => x.Id).Skip(ClampOffset(offset)).Take((int)Math.Min(count, MaxCardsPerRequest)).AsNoTrackingWithIdentityResolution().ToListAsync();
                var username = await GetUsernameAsync(user.Shinden);
                return cards.ToView(username, user.Shinden, _time);
            }
        }

        /// <summary>
        /// Pobiera kartę
        /// </summary>
        /// <param name="id">id karty</param>
        /// <returns>karta</returns>
        /// <response code="404">Card not found</response>
        [HttpGet("card/{id}/view"), AllowAnonymous]
        public async Task<ActionResult<CardFinalView>> GetCardViewAsync(ulong id)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var card = await db.Cards.AsQueryable().Where(x => x.Id == id)
                    .Include(x => x.Tags).Include(x => x.GameDeck).ThenInclude(x => x.User)
                    .AsNoTracking().FirstOrDefaultAsync();

                if (card == null)
                {
                    return "Card not found".ToResponse(404);
                }

                var username = await GetUsernameAsync(card.GameDeck.User.Shinden);
                return card.ToView(username, 0, _time);
            }
        }

        /// <summary>
        /// Pobiera surową listę życzeń użytkownika
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <returns>lista życzeń</returns>
        /// <response code="404">User not found</response>
        /// <response code="403">User on blacklist / User wishlist is private</response>
        [HttpGet("user/shinden/{id}/wishlist/raw"), AllowAnonymous]
        public async Task<ActionResult<IEnumerable<WishlistObject>>> GetUsersRawWishlistByShindenIdAsync(ulong id)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var user = await db.Users.AsQueryable().AsSplitQuery().Where(x => id != 0 && x.Shinden == id).Include(x => x.GameDeck).ThenInclude(x => x.Wishes).AsNoTracking().FirstOrDefaultAsync();

                if (user == null)
                {
                    return "User not found".ToResponse(404);
                }

                if (user.IsBlacklisted)
                {
                    return "User on blacklist".ToResponse(403);
                }

                if (user.GameDeck.WishlistIsPrivate)
                {
                    return "User wishlist is private".ToResponse(403);
                }

                return Ok(user.GameDeck.Wishes);
            }
        }

        /// <summary>
        /// Pobiera wpisy z listy życzeń użytkownika, również gdy jest prywatna (jak GET api/waifu/wishlist z tokenem gracza)
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <returns>lista życzeń z informacją, czy jest prywatna</returns>
        /// <response code="403">User on blacklist</response>
        /// <response code="404">User not found</response>
        [HttpGet("user/shinden/{id}/wishlist/entries"), Authorize(Policy = "Site"), ProducesResponseType(typeof(UserWishlist), 200)]
        public async Task<IActionResult> GetShindenUserWishlistEntriesAsync(ulong id)
        {
            using (var db = CreateDatabaseContext())
            {
                var user = await db.GetWishlistOwnerByShindenIdAsync(id);
                if (user == null)
                    return "User not found!".ToResponse(404);

                if (user.IsBlacklisted)
                    return "User on blacklist".ToResponse(403);

                return Ok(UserWishlist.From(user.GameDeck));
            }
        }

        /// <summary>
        /// Pobiera graczy, którzy mają postać z karty na publicznej liście życzeń, jak komenda kc (wymagany x-user-key lub Bearer od użytkownika)
        /// </summary>
        /// <param name="wid">WID karty</param>
        /// <returns>gracze, pusta lista gdy nikt nie chce tej karty</returns>
        /// <response code="404">Card not found</response>
        [HttpGet("card/{wid}/wishers"), Authorize(Policy = "Player")]
        public async Task<ActionResult<IEnumerable<WishlistWisher>>> GetCardWishersAsync(ulong wid)
        {
            using (var db = CreateDatabaseContext())
            {
                var character = await db.Cards.AsNoTracking().Where(x => x.Id == wid).Select(x => (ulong?)x.Character).FirstOrDefaultAsync();
                if (character == null)
                    return "Card not found".ToResponse(404);

                return await ToWishersAsync(await SearchPreview.LoadCharacterWishersAsync(db, character.Value));
            }
        }

        /// <summary>
        /// Pobiera graczy, którzy mają postać na publicznej liście życzeń, jak komenda kcp (wymagany x-user-key lub Bearer od użytkownika)
        /// </summary>
        /// <param name="id">id postaci z shindena</param>
        /// <returns>gracze, pusta lista gdy nikt nie ma tej postaci na liście</returns>
        [HttpGet("character/{id}/wishers"), Authorize(Policy = "Player")]
        public async Task<ActionResult<IEnumerable<WishlistWisher>>> GetCharacterWishersAsync(ulong id)
        {
            using (var db = CreateDatabaseContext())
            {
                return await ToWishersAsync(await SearchPreview.LoadCharacterWishersAsync(db, id));
            }
        }

        /// <summary>
        /// Pobiera graczy, którzy mają tytuł na publicznej liście życzeń, jak komenda kca (wymagany x-user-key lub Bearer od użytkownika)
        /// </summary>
        /// <param name="id">id tytułu z shindena</param>
        /// <returns>gracze, pusta lista gdy nikt nie ma tego tytułu na liście</returns>
        [HttpGet("title/{id}/wishers"), Authorize(Policy = "Player")]
        public async Task<ActionResult<IEnumerable<WishlistWisher>>> GetTitleWishersAsync(ulong id)
        {
            using (var db = CreateDatabaseContext())
            {
                return await ToWishersAsync(await SearchPreview.LoadTitleWishersAsync(db, id));
            }
        }

        // the Shinden name of a linked account, otherwise the nick on the main guild; unreachable Shinden falls back to names seen before
        private async Task<List<WishlistWisher>> ToWishersAsync(List<GameDeck> decks)
        {
            var shindenIds = decks.Select(x => x.User?.Shinden ?? 0).Where(x => x != 0).Distinct().ToList();
            Dictionary<ulong, string> names;
            try
            {
                names = shindenIds.Count == 0 ? new Dictionary<ulong, string>() : await _shinden.GetUserNamesAsync(shindenIds);
            }
            catch (Exception)
            {
                names = shindenIds.Select(x => (Id: x, Name: _shinden.GetCachedUserName(x))).Where(x => x.Name != null).ToDictionary(x => x.Id, x => x.Name);
            }

            var now = _time.Now();
            return decks.Select(x => WishlistWisher.From(x, now, names.GetValueOrDefault(x.User?.Shinden ?? 0) ?? DiscordNickOf(x.Id))).ToList();
        }

        // null for a player the bot does not see
        protected virtual string DiscordNickOf(ulong id)
            => ((Discord.IUser)_client?.GetGuild(UserController.MainGuildId)?.GetUser(id) ?? _client?.GetUser(id))?.GetUserNickInGuild();

        /// <summary>
        /// Pobiera topkę życzeń użytkowników
        /// </summary>
        /// <param name="count">jak dużo wpisów</param>
        /// <returns>topka życzeń</returns>
        /// <response code="404">Not found</response>
        [HttpGet("top/characters/{count}"), AllowAnonymous]
        public async Task<ActionResult<IEnumerable<Database.Models.Analytics.WishlistCount>>> GetTopCharactersAsync(int count)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var limit = Math.Clamp(count, 1, MaxTopCharacters);
                var top = await db.WishlistCountData.AsQueryable().AsNoTracking().OrderByDescending(x => x.Count).Take(limit).ToListAsync();
                return Ok(top);
            }
        }

        /// <summary>
        /// Pobiera profil użytkownika
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <returns>profil</returns>
        /// <response code="403">User on blacklist</response>
        /// <response code="404">User not found</response>
        [HttpGet("user/{id}/profile"), AllowAnonymous]
        public async Task<ActionResult<UserSiteProfile>> GetUserWaifuProfileAsync(ulong id)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var countingTimer = System.Diagnostics.Stopwatch.StartNew();
                var expireTime = new MemoryCacheEntryOptions().SetAbsoluteExpiration(_time.Now().AddMinutes(15));

                // deck, card and tag changes only expire the discord user tag, so the profile has to depend on it too
                var discordIds = await db.Users.AsQueryable().Where(x => id != 0 && x.Shinden == id).Select(x => x.Id)
                    .FromCacheAsync(db, $"user-shinden-discord-{id}", expireTime, CacheTags.UserProfile(id));
                var discordId = discordIds.FirstOrDefault();
                // most missing profiles are Shinden users without a bot account, the cached lookup answers them without the heavy query
                if (discordId == 0)
                {
                    return "User not found".ToResponse(404);
                }

                return await GetSiteProfileAsync(db, id.ToString(), x => id != 0 && x.Shinden == id,
                    new[] { CacheTags.UserProfile(id), CacheTags.User(discordId) }, expireTime, countingTimer);
            }
        }

        /// <summary>
        /// Pobiera profil użytkownika po id discorda, także gracza bez konta na Shindenie (wymagany x-user-key lub Bearer od użytkownika)
        /// </summary>
        /// <param name="id">id użytkownika discorda</param>
        /// <returns>profil</returns>
        /// <response code="403">User on blacklist</response>
        /// <response code="404">User not found</response>
        [HttpGet("user/discord/{id}/profile"), Authorize(Policy = "Player")]
        public async Task<ActionResult<UserSiteProfile>> GetUserWaifuProfileByDiscordIdAsync(ulong id)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var countingTimer = System.Diagnostics.Stopwatch.StartNew();
                var expireTime = new MemoryCacheEntryOptions().SetAbsoluteExpiration(_time.Now().AddMinutes(15));

                // linking and unlinking a Shinden account also expire the discord user tag
                return await GetSiteProfileAsync(db, $"d{id}", x => x.Id == id, new[] { CacheTags.User(id) }, expireTime, countingTimer);
            }
        }

        // key tells the cached copies of the two ways of finding the player apart
        private async Task<ActionResult<UserSiteProfile>> GetSiteProfileAsync(Database.DatabaseContext db, string key,
            System.Linq.Expressions.Expression<Func<User, bool>> which, string[] profileTags, MemoryCacheEntryOptions expireTime,
            System.Diagnostics.Stopwatch countingTimer)
        {
            var galleryTag = _tags.GetTag(TagType.Gallery);

            var cached = await QueryCache.GetOrLoadAsync(db, $"user-site-profile-{key}", () => LoadSiteProfileUserAsync(db, which, galleryTag.Id), expireTime, profileTags);
            var user = cached.FirstOrDefault();

            if (user == null)
            {
                return "User not found".ToResponse(404);
            }

            if (user.IsBlacklisted)
            {
                return "User on blacklist".ToResponse(403);
            }

            var pvp = (await QueryCache.GetOrLoadAsync(db, $"user-site-pvp-{key}", () => CountSiteProfilePvpAsync(db, user.GameDeck.Id), expireTime, profileTags)).First();
            var cardDetails = _waifu.GetCardsDetails(user.GameDeck.Cards);
            var cardCount = cardDetails.CardsByRarityAndQuality;
            cardCount.Add("max", user.GameDeck.MaxNumberOfCards);
            cardCount.Add("total", cardDetails.TotalCardsCount);
            cardCount.Add("ultimate", cardDetails.UltimateCardsCount);

            var wallet = new Dictionary<string, long>
            {
                {"PC", user.GameDeck.PVPCoins},
                {"CT", user.GameDeck.CTCnt},
                {"AC", user.AcCnt},
                {"TC", user.TcCnt},
                {"SC", user.ScCnt},
            };

            var misc = new Dictionary<string, long>
            {
                {"upgraded",        user.Stats.UpgaredCards},
                {"upgradedsss",     user.Stats.UpgradedToSSS},
                {"sacrafice",       user.Stats.SacraficeCards},
                {"destroyed",       user.Stats.DestroyedCards},
                {"unleashed",       user.Stats.UnleashedCards},
                {"released",        user.Stats.ReleasedCards},
                {"yami",            user.Stats.YamiUpgrades},
                {"raito",           user.Stats.RaitoUpgrades},
                {"yato",            user.Stats.YatoUpgrades},
                {"packs",           user.Stats.OpenedBoosterPacks},
                {"packsactiv",      user.Stats.OpenedBoosterPacksActivity},
                {"premiumwaifu",    user.GameDeck.PremiumWaifu != 0 && user.Id != Services.AccountMove.BotAccount ? 1 : 0},
                {"lottery",         user.Stats.LotteryTicketsUsed},
                {"reversedkarma",   user.Stats.ReversedKarmaCnt},
                {"pvpplayed",       pvp.Played},
                {"pvpwon",          pvp.Won},
                {"pvpglobal",       user.GameDeck.GlobalPVPRank},
                {"pvpseason",       user.IsPVPSeasonalRankActive(_time.Now()) ? user.GameDeck.SeasonalPVPRank : 0},
                {"kccnt",           cardDetails.TotalKCount},
                {"activekccnt",     cardDetails.TotalActiveKCCount},
                {"gallerylimit",    user.GameDeck.CardsInGallery},
            };

            var galleryOrder = string.IsNullOrEmpty(user.GameDeck.GalleryOrderedIds) ? new List<ulong>()
                : user.GameDeck.GalleryOrderedIds.Split(" ").Select(x => UserSiteProfile.TryParseIds(x)).ToList();

            var tags = user.GameDeck.GetOrderedTags().Select(x => new TagIdPair { Name = x.Name, Id = x.Id }).ToList();

            tags.Add(galleryTag.ToView());
            tags.Add(_tags.GetTag(TagType.Favorite).ToView());
            tags.Add(_tags.GetTag(TagType.Exchange).ToView());
            tags.Add(_tags.GetTag(TagType.Reservation).ToView());
            tags.Add(_tags.GetTag(TagType.TrashBin).ToView());

            var allGalleryCards = user.GameDeck.GetOrderedGalleryCardsUnlimited(galleryTag.Id);
            var gallery = user.GameDeck.GetGalleryCardsInDisplayOrder(galleryTag.Id);
            var username = await GetUsernameAsync(user.Shinden);
            var profile = new UserSiteProfile
            {
                DiscordId = user.Id.ToString(),
                ShindenId = user.Shinden == 0 ? null : user.Shinden.ToString(),
                TagList = tags,
                Wallet = wallet,
                TotalUltimateCardPower = cardDetails.TotalUltimateCardPower,
                TotalCardPower = cardDetails.TotalNormalCardPower,
                CameraCount = cardDetails.CameraCount,
                ScissorsCount = cardDetails.ScissorsCount,
                ScalpelCount = cardDetails.ScalpelCount,
                UniqueCardsCount = cardDetails.UniqueCardsCount,
                RestartsCount = cardDetails.RestartCount,
                TotalOverflowCount = cardDetails.OverflowCount,
                CardWithMostRestarts = cardDetails.CardWithMostRestarts.ToView(username, 0, _time),
                MostPowerfulCard = cardDetails.MostPowerfulCard.ToView(username, 0, _time),
                Expeditions = cardDetails.CardsOnExpeditions.ToExpeditionView(user, _expedition, username),
                CardsCount = cardCount,
                Karma = user.GameDeck.Karma,
                GalleryOrder = galleryOrder,
                MiscStats = misc,
                UserTitle = user.GameDeck.GetUserNameStatus(),
                LastActivity = user.GameDeck.LastSignificantActivity,
                Waifu = user.GameDeck.GetWaifuCard().ToView(username, 0, _time),
                ForegroundColor = user.GameDeck.ForegroundColor,
                ForegroundPosition = user.GameDeck.ForegroundPosition,
                BackgroundPosition = user.GameDeck.BackgroundPosition,
                ExchangeConditions = user.GameDeck.ExchangeConditions,
                BackgroundImageUrl = user.GameDeck.BackgroundImageUrl,
                ForegroundImageUrl = user.GameDeck.ForegroundImageUrl,
                CardsTaggedAsGalleryCount = allGalleryCards.Count,
                Gallery = gallery.Take(MaxProfileGalleryCards).ToView(username, 0, _time),
                GalleryTruncated = gallery.Count > MaxProfileGalleryCards,
                DiagnosticMs = countingTimer.ElapsedMilliseconds
            };

            return profile;
        }

        /// <summary>
        /// Pobiera galerię użytkownika stronami
        /// </summary>
        /// <remarks>
        /// Karty są w tej samej kolejności co galeria w profilu: najpierw ułożone przez gracza, potem reszta, w granicach wykupionego limitu.
        /// Profil zwraca najwyżej 1000 pierwszych kart galerii, dalsze można pobrać stąd od przesunięcia 1000.
        /// </remarks>
        /// <param name="id">id użytkownika shindena</param>
        /// <param name="offset">przesunięcie</param>
        /// <param name="count">liczba kart</param>
        /// <returns>karty galerii i liczba wszystkich kart w galerii</returns>
        /// <response code="403">User on blacklist</response>
        /// <response code="404">User not found</response>
        [HttpGet("user/{id}/gallery/{offset}/{count}"), AllowAnonymous]
        public async Task<ActionResult<FilteredCards>> GetUserGalleryAsync(ulong id, uint offset, uint count)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var user = await db.Users.AsQueryable().AsNoTracking().Where(x => id != 0 && x.Shinden == id).Include(x => x.GameDeck).FirstOrDefaultAsync();
                if (user == null)
                {
                    return "User not found".ToResponse(404);
                }

                if (user.IsBlacklisted)
                {
                    return "User on blacklist".ToResponse(403);
                }

                var galleryTagId = _tags.GetTag(TagType.Gallery).Id;
                var deck = user.GameDeck;
                var tagged = await db.Cards.AsQueryable().AsNoTracking().Where(x => x.GameDeckId == deck.Id && x.Tags.Any(t => t.Id == galleryTagId))
                    .Select(x => new { x.Id, x.Rarity, x.Quality, x.BorderOverflow, x.Character, x.BorderVariant }).ToListAsync();
                deck.Cards = tagged.Select(x => new Card { Id = x.Id, Rarity = x.Rarity, Quality = x.Quality, BorderOverflow = x.BorderOverflow,
                    Character = x.Character, BorderVariant = x.BorderVariant, Tags = new List<Tag> { new Tag { Id = galleryTagId } } }).ToList();

                var gallery = deck.GetGalleryCardsInDisplayOrder(galleryTagId);
                var ids = gallery.Skip(ClampOffset(offset)).Take((int)Math.Min(count, MaxCardsPerRequest)).Select(x => x.Id).ToList();
                var full = ids.Count == 0 ? new Dictionary<ulong, Card>() : await db.Cards.AsQueryable().AsSplitQuery().Include(x => x.Tags)
                    .AsNoTrackingWithIdentityResolution().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id);

                var username = await GetUsernameAsync(user.Shinden);
                return new FilteredCards
                {
                    TotalCards = gallery.Count,
                    Cards = ids.Where(full.ContainsKey).Select(x => full[x]).ToView(username, id, _time),
                };
            }
        }

        /// <summary>
        /// Pobiera dodatkowe statystyki gracza
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <returns>statystyki</returns>
        /// <response code="403">User on blacklist</response>
        /// <response code="404">User not found</response>
        [HttpGet("user/{id}/stats"), Authorize(Policy = "Site")]
        public async Task<ActionResult<UserSiteStats>> GetUserSiteStatsAsync(ulong id)
        {
            using (var db = CreateDatabaseContext())
            {
                var user = await db.Users.AsQueryable().AsNoTracking().Where(x => id != 0 && x.Shinden == id)
                    .Select(x => new { x.IsBlacklisted, x.Stats, Packs = x.GameDeck.BoosterPacks.Count() }).FirstOrDefaultAsync();

                if (user == null)
                {
                    return "User not found".ToResponse(404);
                }

                if (user.IsBlacklisted)
                {
                    return "User on blacklist".ToResponse(403);
                }

                var stats = user.Stats ?? new UserStats();
                return new UserSiteStats
                {
                    UnopenedBoosterPacks = user.Packs,
                    CreatedCardsFromItems = stats.CreatedCardsFromItems,
                    SlotMachineGames = stats.SlotMachineGames,
                    IncomeInSc = stats.IncomeInSc,
                    ScLost = stats.ScLost,
                    RightAnswers = stats.RightAnswers,
                    TotalAnswers = stats.TotalAnswers,
                    TurnamentsWon = stats.TurnamentsWon,
                };
            }
        }

        /// <summary>
        /// Pobiera liczniki postaci: liczbę kont Shindena z kartą postaci i liczbę publicznych list życzeń z postacią
        /// </summary>
        /// <remarks>
        /// Lista jest posortowana po id postaci; następną stronę pobiera się z after równym ostatniemu zwróconemu id.
        /// Wyniki są liczone raz na godzinę. Listy życzeń bot przelicza co noc o 4:00.
        /// </remarks>
        /// <param name="after">id postaci, po której zacząć (0 - od początku)</param>
        /// <param name="count">liczba wpisów (od 1 do 10000)</param>
        /// <returns>liczniki postaci</returns>
        [HttpGet("characters/counts"), Authorize(Policy = "Site")]
        public async Task<ActionResult<IEnumerable<CharacterCardCounts>>> GetCharacterCountsAsync([FromQuery] ulong after = 0, [FromQuery] int count = 1000)
        {
            using (var db = CreateDatabaseContext())
            {
                var expireTime = new MemoryCacheEntryOptions().SetAbsoluteExpiration(TimeSpan.FromHours(1));
                var all = await QueryCache.GetOrLoadAsync(db, "character-counts", () => CountCharactersAsync(db), expireTime);

                var limit = Math.Clamp(count, 1, MaxCharacterCountsPerRequest);
                var start = FirstCharacterAfter(all, after);
                return all.Skip(start).Take(limit).ToList();
            }
        }

        private const int MaxCharacterCountsPerRequest = 10000;

        private static int FirstCharacterAfter(List<CharacterCardCounts> sorted, ulong after)
        {
            int low = 0, high = sorted.Count;
            while (low < high)
            {
                var mid = (low + high) / 2;
                if (sorted[mid].CharacterId <= after) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        private static async Task<List<CharacterCardCounts>> CountCharactersAsync(Database.DatabaseContext db)
        {
            var owners = await (from card in db.Cards
                                join user in db.Users on card.GameDeckId equals user.Id
                                where user.Shinden != 0
                                group card by card.Character into g
                                select new { Character = g.Key, Owners = g.Select(x => x.GameDeckId).Distinct().Count() })
                .AsNoTracking().ToListAsync();

            var wishlists = await db.WishlistCountData.AsQueryable().AsNoTracking().Where(x => x.Count > 0 || x.ACount > 0)
                .Select(x => new { x.Id, x.Count, x.ACount }).ToListAsync();

            var counts = new Dictionary<ulong, CharacterCardCounts>();
            CharacterCardCounts Of(ulong character)
            {
                if (!counts.TryGetValue(character, out var entry))
                    counts.Add(character, entry = new CharacterCardCounts { CharacterId = character });
                return entry;
            }

            foreach (var owner in owners.Where(x => x.Character != 0))
                Of(owner.Character).Owners = owner.Owners;

            foreach (var wish in wishlists.Where(x => x.Id != 0))
            {
                var entry = Of(wish.Id);
                entry.Wishlists = wish.Count;
                entry.ActiveWishlists = wish.ACount;
            }

            return counts.Values.OrderBy(x => x.CharacterId).ToList();
        }

        /// <summary>
        /// Pobiera graczy, którzy czekają na następną kartę z karta+, a z days także tych, którzy wzięli ją w ostatnich dniach
        /// </summary>
        /// <remarks>
        /// endsAt jest już skrócone za karty ultimate, tak jak liczy bot; takenAt to ostatnie wzięcie karty (bot pamięta tylko ostatnie).
        /// Bez days (albo z days=0) na liście są tylko gracze, którzy teraz czekają.
        /// onServer mówi, czy gracz jest na głównym serwerze; null, gdy bot nie ma jeszcze pełnej listy członków.
        /// </remarks>
        /// <param name="days">dodaje graczy, którzy wzięli kartę w ciągu tylu ostatnich dni (od 0 do 30)</param>
        /// <returns>lista graczy z czasem, od kiedy mogą wziąć kartę</returns>
        /// <response code="400">days outside 0-30</response>
        [HttpGet("statuses/card"), Authorize(Policy = "Site")]
        public async Task<ActionResult<IEnumerable<FreeCardStatus>>> GetFreeCardStatusesAsync([FromQuery] int days = 0)
        {
            if (days < 0 || days > MaxFreeCardStatusDays)
                return $"Days must be between 0 and {MaxFreeCardStatusDays}".ToResponse(400);

            using (var db = CreateDatabaseContext())
            {
                var now = _time.Now();
                var takenSince = now.AddDays(-days);
                var waitingSince = now.AddHours(-UserExtension.MaxFreeCardCooldownReductionHours);
                var takenSinceEnd = takenSince.AddHours(UserExtension.FreeCardCooldownHours);
                var earliest = days == 0 || waitingSince < takenSinceEnd ? waitingSince : takenSinceEnd;

                var statuses = await (from status in db.TimeStatuses
                                      join user in db.Users on status.UserId equals user.Id
                                      where status.Type == StatusType.Card && status.EndsAt >= earliest && user.Shinden != 0
                                      select new { user.Id, user.Shinden, status.EndsAt })
                    .AsNoTracking().ToListAsync();

                var ids = statuses.Select(x => x.Id).Distinct().ToList();
                // same reason as in the ultimate cards query
                var ultimate = true;
                var ultimateCards = (await db.Cards.AsQueryable().AsNoTracking().Where(x => x.FromFigure == ultimate && ids.Contains(x.GameDeckId))
                    .Select(x => new { x.GameDeckId, x.Quality, x.BorderOverflow }).ToListAsync())
                    .ToLookup(x => x.GameDeckId, x => new Card { FromFigure = true, Quality = x.Quality, BorderOverflow = x.BorderOverflow });

                var onServer = MainGuildMembers();
                var result = new List<FreeCardStatus>();
                foreach (var entry in statuses)
                {
                    var reduction = new GameDeck { Cards = ultimateCards[entry.Id].ToList() }.GetFreeCardCooldownReductionHours();
                    var freeCard = new TimeStatus { Type = StatusType.Card, EndsAt = entry.EndsAt }.Sub(TimeSpan.FromHours(reduction));
                    var takenAt = entry.EndsAt.AddHours(-UserExtension.FreeCardCooldownHours);
                    if (!freeCard.IsActive(now) && (days == 0 || takenAt < takenSince))
                        continue;

                    result.Add(new FreeCardStatus
                    {
                        ShindenId = entry.Shinden,
                        DiscordId = entry.Id,
                        EndsAt = freeCard.EndsAt,
                        TakenAt = takenAt,
                        OnServer = onServer?.Invoke(entry.Id),
                    });
                }

                return result;
            }
        }

        private const int MaxFreeCardStatusDays = 30;

        // null while the bot does not have the whole member list of the main guild, an absent member would look like one who left
        protected virtual Func<ulong, bool> MainGuildMembers()
        {
            var guild = _client?.GetGuild(UserController.MainGuildId);
            if (guild == null || !guild.HasAllMembers)
                return null;

            return id => guild.GetUser(id) != null;
        }

        // Full rows of every card are the bulk of a profile load, so statistics are computed from narrow rows
        // and only the cards the profile shows are loaded whole. They replace their narrow copies in GameDeck.Cards.
        public sealed class SiteProfilePvp
        {
            public long Played { get; init; }
            public long Won { get; init; }
        }

        // the most active players have tens of thousands of fights, the profile only shows two counts
        private static async Task<List<SiteProfilePvp>> CountSiteProfilePvpAsync(Database.DatabaseContext db, ulong deckId)
        {
            var counts = await db.CardPvPStats.AsQueryable().AsNoTracking().Where(x => x.GameDeckId == deckId && x.Type == FightType.NewVersus)
                .GroupBy(x => x.Result).Select(x => new { x.Key, Count = x.LongCount() }).ToListAsync();
            return new List<SiteProfilePvp> { new SiteProfilePvp { Played = counts.Sum(x => x.Count), Won = counts.Where(x => x.Key == FightResult.Win).Sum(x => x.Count) } };
        }

        private async Task<List<User>> LoadSiteProfileUserAsync(Database.DatabaseContext db, System.Linq.Expressions.Expression<Func<User, bool>> which, ulong galleryTagId)
        {
            var users = await db.Users.AsQueryable().AsSplitQuery().Where(which).Include(x => x.GameDeck).ThenInclude(x => x.Tags)
                .Include(x => x.Stats).AsNoTracking().ToListAsync();

            var user = users.FirstOrDefault();
            if (user == null)
                return users;

            var deck = user.GameDeck;
            var galleryTag = new Tag { Id = galleryTagId };
            var narrow = await db.Cards.AsQueryable().AsNoTracking().Where(x => x.GameDeckId == deck.Id).Select(x => new
            {
                x.Id, x.Character, x.Rarity, x.Quality, x.BorderOverflow, x.BorderVariant, x.RestartCnt, x.WhoWantsCount, x.AWhoWantsCount,
                x.Unique, x.FromFigure, x.CardPower, x.IsAnimatedImage, x.Expedition,
                HasCustomImage = x.CustomImage != null && x.CustomImage != "",
                HasCustomBorder = x.CustomBorder != null && x.CustomBorder != "",
                InGallery = x.Tags.Any(t => t.Id == galleryTagId),
            }).ToListAsync();

            // the statistics only check whether the custom image and border are set, the placeholders never reach a view;
            // ties in the statistics are resolved by card order, which was the id order of the full load (sorted here, SQLite cannot order by ulong)
            deck.Cards = narrow.OrderBy(x => x.Id).Select(x => new Card
            {
                Id = x.Id, Character = x.Character, Rarity = x.Rarity, Quality = x.Quality, BorderOverflow = x.BorderOverflow, BorderVariant = x.BorderVariant,
                RestartCnt = x.RestartCnt, WhoWantsCount = x.WhoWantsCount, AWhoWantsCount = x.AWhoWantsCount, Unique = x.Unique, FromFigure = x.FromFigure,
                CardPower = x.CardPower, IsAnimatedImage = x.IsAnimatedImage, Expedition = x.Expedition, GameDeckId = deck.Id,
                CustomImage = x.HasCustomImage ? "set" : null,
                CustomBorder = x.HasCustomBorder ? "set" : null,
                Tags = x.InGallery ? new List<Tag> { galleryTag } : new List<Tag>(),
            }).ToList();

            // the copy is cached only and never saved, so the stand-in is set as the premium waifu to be loaded and shown like one
            if (user.Id == Services.AccountMove.BotAccount && deck.GetWaifuCard() == null)
                deck.PremiumWaifu = Services.Profile.BotStandInWaifu(deck.Cards)?.Id ?? 0;

            var details = _waifu.GetCardsDetails(deck.Cards);
            var shown = deck.GetGalleryCardsInDisplayOrder(galleryTagId).Take(MaxProfileGalleryCards)
                .Concat(details.CardsOnExpeditions)
                .Append(details.MostPowerfulCard).Append(details.CardWithMostRestarts).Append(deck.GetWaifuCard())
                .Where(x => x != null).Select(x => x.Id).Distinct().ToList();

            var full = await db.Cards.AsQueryable().AsNoTracking().Include(x => x.Tags).Where(x => x.GameDeckId == deck.Id && shown.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id);

            deck.User = user;
            foreach (var card in full.Values)
                card.GameDeck = deck;

            deck.Cards = deck.Cards.Select(x => full.TryGetValue(x.Id, out var card) ? card : x).ToList();
            return users;
        }

        /// <summary>
        /// Synchronizuje karty postaci z jej aktualnymi danymi na Shindenie: id postaci, obrazek (pusty, gdy postać go nie ma)
        /// i nazwę; tytuł serii zostaje bez zmian
        /// </summary>
        /// <param name="id">id postaci z bazy shindena</param>
        /// <param name="from">id usuniętej postaci, której karty i wpisy na listach życzeń przechodzą na postać {id} (0 - nic nie przenosimy)</param>
        /// <param name="overrides">opcjonalne dane podane ręcznie, mają pierwszeństwo przed danymi z Shindena; tytuł serii zmienia się tylko tak</param>
        /// <response code="400">from is the same as id</response>
        /// <response code="404">Character not found (and no data given by hand)</response>
        /// <response code="503">Shinden did not answer or the command queue is full, retry after the Retry-After header</response>
        [HttpPost("character/{id}/sync"), Authorize(Policy = "Site")]
        public async Task<IActionResult> SyncCharacterCardsAsync(ulong id, [FromQuery] ulong from = 0,
            [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] Models.CharacterCardInfoUpdate overrides = null)
        {
            if (from == id)
                return "The character to move cards from is the same as the target one!".ToResponse(400);

            // an empty object ({}) is no data given by hand, so a Shinden failure is still reported
            if (overrides != null && overrides.ImageUrl == null && overrides.CharacterName == null && overrides.CardSeriesTitle == null)
                overrides = null;

            // a cut url would not work, a too long name or title is cut by the card
            if (overrides?.ImageUrl?.Length > Card.TextMaxLength)
                return $"Image url can have at most {Card.TextMaxLength} characters!".ToResponse(400);

            var setImage = false;
            string image = null, name = null;
            Response<ShindenCompat.Models.ICharacterInfo> response = null;
            try
            {
                response = await _shClient.GetCharacterInfoAsync(id);
            }
            catch (ShindenException) { }

            if (response?.IsSuccessStatusCode() == true)
            {
                setImage = true;
                image = response.Body.HasImage ? response.Body.PictureUrl : null;
                name = response.Body.ToString();
            }
            else if (overrides == null)
            {
                if (response?.Code == System.Net.HttpStatusCode.NotFound)
                    return "Character not found!".ToResponse(404);

                // a limit, an outage or a timeout on Shinden, the site retries later; Shinden's own wait when it gave one
                var wait = response?.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero ? (int)Math.Ceiling(retryAfter.TotalSeconds) : 60;
                Response.Headers["Retry-After"] = wait.ToString();
                return "Shinden is not available, try again later!".ToResponse(503);
            }

            if (overrides?.ImageUrl != null)
            {
                setImage = true;
                image = overrides.ImageUrl;
            }
            name = overrides?.CharacterName ?? name;
            var title = overrides?.CardSeriesTitle;

            var exe = new Executable($"sync cards-{id}{(from != 0 ? $" from {from}" : "")}", new Func<Task>(async () =>
            {
                using (var db = new Database.DatabaseContext(_config))
                {
                    var userRelease = new List<string>();
                    var cards = await db.Cards.AsQueryable().Where(x => x.Character == id || (from != 0 && x.Character == from)).ToListAsync();

                    foreach (var card in cards)
                    {
                        var newImage = setImage ? image : card.Image;
                        var newName = name ?? card.Name;
                        var newTitle = title ?? card.Title;
                        // the saved card pictures stay when nothing they show has changed
                        if (card.Character == id && card.Image == newImage && card.Name == newName && card.Title == newTitle)
                            continue;

                        card.Character = id;
                        card.Image = newImage;
                        card.Name = newName;
                        card.Title = newTitle;

                        try
                        {
                            _waifu.DeleteCardImageIfExist(card, false);
                        }
                        catch (Exception) { }

                        userRelease.Add(CacheTags.User(card.GameDeckId));
                    }

                    if (from != 0)
                        userRelease.AddRange(await MoveCharacterWishesAsync(db, from, id, name));

                    await db.SaveChangesAsync();

                    if (from != 0)
                    {
                        // the moved cards still have the counts of the deleted character and the database trigger only fires on a changed count
                        var counts = await db.RecountWishlistCharactersAsync(_time.Now(), new Dictionary<ulong, string> { [id] = name, [from] = null });
                        foreach (var card in cards)
                            (card.WhoWantsCount, card.AWhoWantsCount) = counts[id];
                        await db.SaveChangesAsync();
                    }

                    QueryCache.ExpireTag(userRelease.ToArray());
                }
            }), 0, Priority.High);

            if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                return ApiResponses.QueueFull(Response);

            return "Started!".ToResponse(200);
        }

        // wishes for the deleted character go to the new one; a player who wished for both keeps one entry, persistent if either was
        internal static async Task<List<string>> MoveCharacterWishesAsync(Database.DatabaseContext db, ulong from, ulong id, string name)
        {
            var wishes = await db.Wishes.AsQueryable().Where(x => x.Type == WishlistObjectType.Character && (x.ObjectId == from || x.ObjectId == id)).ToListAsync();
            var kept = wishes.Where(x => x.ObjectId == id).GroupBy(x => x.GameDeckId).ToDictionary(x => x.Key, x => x.First());

            var decks = new List<string>();
            foreach (var wish in wishes.Where(x => x.ObjectId == from))
            {
                if (kept.TryGetValue(wish.GameDeckId, out var existing))
                {
                    if (wish.Entry == WishlistEntryType.Persistent)
                        existing.Entry = WishlistEntryType.Persistent;
                    db.Wishes.Remove(wish);
                }
                else
                {
                    wish.ObjectId = id;
                    wish.ObjectName = name ?? wish.ObjectName;
                    kept[wish.GameDeckId] = wish;
                }
                decks.Add(CacheTags.User(wish.GameDeckId));
            }
            return decks;
        }

        /// <summary>
        /// Pobiera listę życzeń użytkownika
        /// </summary>
        /// <param name="id">id użytkownika discorda</param>
        /// <response code="404">User not found</response>
        [HttpGet("user/discord/{id}/wishlist"), Authorize(Policy = "Site")]
        public async Task<ActionResult<IEnumerable<Database.Models.Card>>> GetUserWishlistAsync(ulong id)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var user = await db.GetWishlistOwnerAsync(id);
                return await GetCardsFormWishlistAsync(user, db);
            }
        }

        /// <summary>
        /// Pobiera listę życzeń użytkownika
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <response code="404">User not found</response>
        [HttpGet("user/shinden/{id}/wishlist"), Authorize(Policy = "Site")]
        public async Task<ActionResult<IEnumerable<Database.Models.Card>>> GetShindenUserWishlistAsync(ulong id)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                var user = await db.GetWishlistOwnerByShindenIdAsync(id);
                return await GetCardsFormWishlistAsync(user, db);
            }
        }

        /// <summary>
        /// Dodaje tytuły lub postacie do listy życzeń użytkownika (jak POST api/waifu/wishlist z tokenem gracza)
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <param name="change">type: title albo character; ids: najwyżej 50 id z shindena; persistent: wpis niekasujący się</param>
        /// <returns>dodane wpisy oraz id pominięte, bo już były na liście</returns>
        /// <response code="400">Brak id, za dużo id albo typ card (dodawanie kart nie jest wspierane)</response>
        /// <response code="403">User on blacklist</response>
        /// <response code="404">User not found albo pole code: not_on_shinden (details.ids - id, których shinden nie zna); nic nie zostało dodane</response>
        /// <response code="503">Command queue is full / Can't connect to shinden, retry after the Retry-After header; nic nie zostało dodane</response>
        /// <response code="504">Command timed out</response>
        [HttpPost("user/shinden/{id}/wishlist"), Authorize(Policy = "Site"), ProducesResponseType(typeof(WishlistAddResult), 200)]
        public async Task<IActionResult> AddToShindenUserWishlistAsync(ulong id, [FromBody] WishlistChange change)
        {
            var (missing, discordId) = await FindShindenPlayerAsync(id);
            if (missing != null) return missing;

            var wishlist = new WishlistEditor(_time, _shinden);
            var (error, names) = await wishlist.PrepareAddAsync(change, Response);
            if (error != null) return error;

            var nick = _client?.GetGuild(UserController.MainGuildId)?.GetUser(discordId)?.GetUserNickInGuild();
            return await RunForPlayerAsync(discordId, "wishlist-add", db => wishlist.AddAsync(db, discordId, change, names, nick));
        }

        /// <summary>
        /// Usuwa tytuły, postacie lub karty z listy życzeń użytkownika (jak DELETE api/waifu/wishlist z tokenem gracza)
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <param name="change">type: title, character albo card; ids: id z shindena lub WID kart (persistent jest pomijane)</param>
        /// <returns>usunięte id oraz id, których nie było na liście</returns>
        /// <response code="400">Brak id, za dużo id albo nieznany typ</response>
        /// <response code="403">User on blacklist</response>
        /// <response code="404">User not found</response>
        /// <response code="503">Command queue is full, retry after the Retry-After header</response>
        /// <response code="504">Command timed out</response>
        [HttpDelete("user/shinden/{id}/wishlist"), Authorize(Policy = "Site"), ProducesResponseType(typeof(WishlistRemoveResult), 200)]
        public async Task<IActionResult> RemoveFromShindenUserWishlistAsync(ulong id, [FromBody] WishlistChange change)
        {
            var invalid = WishlistEditor.ValidateRemove(change);
            if (invalid != null) return invalid;

            var (missing, discordId) = await FindShindenPlayerAsync(id);
            if (missing != null) return missing;

            return await RunForPlayerAsync(discordId, "wishlist-remove", db => new WishlistEditor(_time, _shinden).RemoveAsync(db, discordId, change));
        }

        // a blacklisted player could not get a player token either
        private async Task<(IActionResult Error, ulong DiscordId)> FindShindenPlayerAsync(ulong shindenId)
        {
            using (var db = CreateDatabaseContext())
            {
                var user = await db.Users.AsQueryable().AsNoTracking().Where(x => shindenId != 0 && x.Shinden == shindenId)
                    .Select(x => new { x.Id, x.IsBlacklisted }).FirstOrDefaultAsync();
                if (user == null)
                    return ("User not found!".ToResponse(404), 0);

                if (user.IsBlacklisted)
                    return ("User on blacklist".ToResponse(403), 0);

                return (null, user.Id);
            }
        }

        private async Task<IActionResult> RunForPlayerAsync(ulong discordId, string name, Func<Database.DatabaseContext, Task<IActionResult>> action)
        {
            IActionResult result = null;
            var exe = new Executable($"api-{name} u{discordId}", new Func<Task>(async () =>
            {
                using (var db = CreateDatabaseContext())
                {
                    result = await action(db);
                    QueryCache.ExpireTag(new string[] { CacheTags.User(discordId) });
                }
            }), discordId);

            if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                return ApiResponses.QueueFull(Response);

            if (!await exe.WaitAsync(Executable.ApiMaxWait))
                return "Command timed out".ToResponse(504);
            return result;
        }

        /// <summary>
        /// Pobiera listę kart z danym tagiem
        /// </summary>
        /// <param name="tag">tag na karcie</param>
        [HttpGet("cards/tag/{tag}"), Authorize(Policy = "Site")]
        public async Task<ActionResult<IEnumerable<Database.Models.Card>>> GetCardsWithTagAsync(string tag)
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                return Ok(await db.Cards.Include(x => x.Tags).Where(x => x.Tags.Any(c => c.Name.Equals(tag))).AsNoTracking().ToListAsync());
            }
        }

        /// <summary>
        /// Wymusza na bocie wygenerowanie obrazka jeśli nie istnieje
        /// </summary>
        /// <param name="id">id karty (wid)</param>
        /// <param name="type">zwracany obrazek: Normal (ze statystykami) lub Profile (bez statystyk); Small daje to samo co Normal</param>
        /// <response code="302">Card already exist, the image is on the CDN</response>
        /// <response code="404">Card not found</response>
        /// <response code="500">Card not generated</response>
        /// <response code="503">Card is still being generated, try again after Retry-After seconds</response>
        [HttpGet("card/{id}"), AllowAnonymous]
        public async Task<IActionResult> GetCardAsync(ulong id, [FromQuery] CardImageType type = CardImageType.Normal)
        {
            if (type == CardImageType.Small)
                type = CardImageType.Normal;

            bool normal = System.IO.File.Exists($"{Services.Dir.Cards}/{id}.webp") || System.IO.File.Exists($"{Services.Dir.Cards}/{id}.gif");
            bool profile = System.IO.File.Exists($"{Services.Dir.CardsInProfiles}/{id}.webp") || System.IO.File.Exists($"{Services.Dir.CardsInProfiles}/{id}.gif");

            if (normal && profile)
            {
                var dir = type == CardImageType.Profile ? Services.Dir.CardsInProfiles : Services.Dir.Cards;
                // cards drawn long ago may still have only a gif
                var ext = System.IO.File.Exists($"{dir}/{id}.webp") ? "webp" : "gif";
                return Redirect(Models.CardFinalView.GetCardImageInShindenUrl(id, ext, type));
            }

            using (var db = new Database.DatabaseContext(_config))
            {
                var card = await db.Cards.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
                if (card == null)
                {
                    return "Card not found!".ToResponse(404);
                }

                var cardImage = await _waifu.GetCardImageAsync(card, type, CardImageWait);
                if (cardImage == null)
                {
                    Response.Headers["Retry-After"] = CardImageRetryAfter;
                    return "Card is being generated, try again later!".ToResponse(503);
                }

                if (!System.IO.File.Exists(cardImage))
                {
                    return "Card not generated!".ToResponse(500);
                }

                // drawn without its picture for now, a cache must not keep it
                if (Services.Dir.IsTemporary(cardImage))
                    Response.Headers.CacheControl = "no-store";

                return CardImageFile(cardImage);
            }
        }

        /// <summary>
        /// Daje użytkownikowi pakiety kart
        /// </summary>
        /// <remarks>
        /// Odpowiedź przychodzi dopiero po zapisie pakietów, a powtórka z tym samym Idempotency-Key w ciągu 48 h
        /// nie dodaje ich ponownie (nagłówek Idempotent-Replayed: true). Zapamiętywany jest tylko sukces.
        /// </remarks>
        /// <param name="id">id użytkownika discorda</param>
        /// <param name="boosterPacks">model pakietu</param>
        /// <param name="idempotencyKey">wymagany unikalny klucz odbioru (do 64 znaków ASCII)</param>
        /// <response code="400">Model is Invalid / missing or invalid Idempotency-Key</response>
        /// <response code="404">User/Season not found</response>
        /// <response code="409">Request with this Idempotency-Key is in progress</response>
        /// <response code="422">Idempotency-Key was used with a different request</response>
        /// <response code="500">Boosterpack not added</response>
        /// <response code="503">Command queue is full / Can't connect to shinden, retry after the Retry-After header</response>
        /// <response code="504">Command timed out, boosterpacks will still be added</response>
        [HttpPost("discord/{id}/boosterpack"), Authorize(Policy = "Site")]
        public async Task<IActionResult> GiveUserAPacksAsync(ulong id, [FromBody]List<Models.CardBoosterPack> boosterPacks,
            [FromHeader(Name = Services.Idempotency.KeyHeader)] string idempotencyKey = null)
        {
            var invalidKey = ValidateRequiredKey(idempotencyKey);
            if (invalidKey != null) return invalidKey;

            var (invalid, packs) = await GetBoosterPacksAsync(boosterPacks);
            if (invalid != null) return invalid;

            return (await GiveUserAPacksOnceAsync<object>(DiscordPacksIdempotencyScope, id, boosterPacks, packs, idempotencyKey,
                db => db.Users.AsQueryable().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id),
                _ => "Boosterpack added!".ToResponse(200))).Result;
        }

        public const string NoSpaceCode = "no_space";
        public const string PackOpenedCode = "pack_opened";

        private static ObjectResult NoSpace() => ApiResponses.Conflict(NoSpaceCode, "User has no space left in deck!");

        private static ObjectResult ValidateRequiredKey(string key)
        {
            if (key == null)
                return ApiResponses.KeyRequired();
            return Services.Idempotency.IsValidKey(key) ? null : "Invalid Idempotency-Key".ToResponse(400);
        }

        /// <summary>
        /// Daje użytkownikowi pakiety kart
        /// </summary>
        /// <remarks>
        /// Odpowiedź przychodzi dopiero po zapisie pakietów, a powtórka z tym samym Idempotency-Key w ciągu 48 h
        /// nie dodaje ich ponownie (nagłówek Idempotent-Replayed: true). Zapamiętywany jest tylko sukces.
        /// </remarks>
        /// <param name="id">id użytkownika shindena</param>
        /// <param name="boosterPacks">model pakietu</param>
        /// <param name="idempotencyKey">wymagany unikalny klucz odbioru (do 64 znaków ASCII)</param>
        /// <returns>użytkownik bota</returns>
        /// <response code="400">Model is Invalid / missing or invalid Idempotency-Key</response>
        /// <response code="404">User/Season not found</response>
        /// <response code="409">Request with this Idempotency-Key is in progress</response>
        /// <response code="422">Idempotency-Key was used with a different request</response>
        /// <response code="500">Boosterpack not added</response>
        /// <response code="503">Command queue is full / Can't connect to shinden, retry after the Retry-After header</response>
        /// <response code="504">Command timed out, boosterpacks will still be added</response>
        [HttpPost("shinden/{id}/boosterpack"), Authorize(Policy = "Site")]
        public async Task<ActionResult<UserWithToken>> GiveShindenUserAPacksAsync(ulong id, [FromBody]List<Models.CardBoosterPack> boosterPacks,
            [FromHeader(Name = Services.Idempotency.KeyHeader)] string idempotencyKey = null)
        {
            var invalidKey = ValidateRequiredKey(idempotencyKey);
            if (invalidKey != null) return invalidKey;

            var (invalid, packs) = await GetBoosterPacksAsync(boosterPacks);
            if (invalid != null) return invalid;

            return await GiveUserAPacksOnceAsync<UserWithToken>(ShindenPacksIdempotencyScope, id, boosterPacks, packs, idempotencyKey,
                db => db.GetUserWithDeckByShindenIdAsync(id), user => ShindenPacksResponse(user));
        }

        // Any error response means nothing was saved, so only a success is remembered under the key.
        private async Task<ActionResult<T>> GiveUserAPacksOnceAsync<T>(string scope, ulong id, List<Models.CardBoosterPack> request,
            List<BoosterPack> packs, string key, Func<Database.DatabaseContext, Task<User>> findUser, Func<User, ActionResult<T>> success)
        {
            var record = new IdempotencyRecord
            {
                Scope = scope,
                Key = key,
                OwnerId = id,
                RequestHash = Services.Idempotency.Hash(request),
                CreatedAt = _time.Now(),
            };

            var running = Services.Idempotency.TryBegin(record);
            if (running != null)
            {
                return Services.Idempotency.SameRequest(running, record)
                    ? "Request with this Idempotency-Key is in progress".ToResponse(409)
                    : IdempotencyKeyReused();
            }

            var handedOff = false;
            try
            {
                using (var db = CreateDatabaseContext())
                {
                    var done = await Services.Idempotency.FindAsync(db, record.Scope, key, record.CreatedAt);
                    if (done != null)
                    {
                        if (!Services.Idempotency.SameRequest(done, record))
                            return IdempotencyKeyReused();

                        Response.Headers[Services.Idempotency.ReplayedHeader] = "true";
                        return success(await findUser(db));
                    }

                    var user = await findUser(db);
                    if (user == null)
                    {
                        return "User not found!".ToResponse(404);
                    }

                    var committed = false;
                    var discordId = user.Id;
                    var exe = new Executable($"api-packet u{discordId}", new Func<Task>(async () =>
                    {
                        try
                        {
                            using (var dbs = CreateDatabaseContext())
                            {
                                var botUser = await dbs.GetUserOrCreateSimpleAsync(discordId, _time);
                                AddBoosterPacks(dbs, botUser, packs);

                                dbs.IdempotencyRecords.Add(record);

                                await dbs.SaveChangesAsync();
                                committed = true;

                                QueryCache.ExpireTag(new string[] { CacheTags.User(botUser.Id) });
                                await Services.Idempotency.CleanupIfDueAsync(dbs, record.CreatedAt);
                            }
                        }
                        finally
                        {
                            Services.Idempotency.End(record);
                        }
                    }), discordId);

                    if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                        return ApiResponses.QueueFull(Response);
                    handedOff = true;

                    try
                    {
                        if (!await exe.WaitAsync(Executable.ApiMaxWait))
                            return "Command timed out".ToResponse(504);
                    }
                    catch (Exception)
                    {
                        if (!committed)
                            return "Boosterpack not added".ToResponse(500);
                    }

                    return success(user);
                }
            }
            finally
            {
                if (!handedOff)
                    Services.Idempotency.End(record);
            }
        }

        private static ObjectResult IdempotencyKeyReused()
            => "Idempotency-Key was used with a different request".ToResponse(422);

        private UserWithToken ShindenPacksResponse(User user)
        {
            TokenData tokenData = null;
            var currUser = ControllerContext.HttpContext.User;
            if (user != null && currUser.HasClaim(x => x.Type == ClaimTypes.Webpage) && !user.IsBlacklisted)
            {
                tokenData = UserTokenBuilder.BuildUserToken(_config, user, _time);
            }

            return new UserWithToken()
            {
                Expire = tokenData?.Expire,
                Token = tokenData?.Token,
                User = user,
            };
        }

        /// <summary>
        /// Otwiera pakiety i dodaje użytkownikowi karty wylosowane z nich
        /// </summary>
        /// <remarks>
        /// Od razu zwraca 202 ze stanem pending, a losowanie idzie w tle - wynik pod GET shinden/{id}/boosterpack/open/{key}.
        /// Powtórka z tym samym Idempotency-Key w ciągu 48 h nie losuje ponownie, tylko zwraca bieżący stan
        /// (nagłówek Idempotent-Replayed: true). Karty są dodawane wszystkie albo żadna.
        /// </remarks>
        /// <param name="id">id użytkownika shindena</param>
        /// <param name="boosterPacks">model pakietu</param>
        /// <param name="idempotencyKey">wymagany unikalny klucz odbioru (do 64 znaków ASCII)</param>
        /// <returns>stan otwierania</returns>
        /// <response code="200">Already done under this key (state done with the cards)</response>
        /// <response code="202">Opening started or still in progress</response>
        /// <response code="400">Model/Data is Invalid / missing or invalid Idempotency-Key</response>
        /// <response code="404">User/Season not found</response>
        /// <response code="409">Pole code: no_space - the user has no space left in deck</response>
        /// <response code="422">Idempotency-Key was used with a different request</response>
        /// <response code="503">Can't connect to shinden, retry after the Retry-After header</response>
        [HttpPost("shinden/{id}/boosterpack/open"), Authorize(Policy = "Site")]
        [ProducesResponseType(typeof(BoosterPackOpenStatus), 202)]
        public async Task<ActionResult<BoosterPackOpenStatus>> GiveShindenUserAPacksAndOpenAsync(ulong id, [FromBody]List<Models.CardBoosterPack> boosterPacks,
            [FromHeader(Name = Services.Idempotency.KeyHeader)] string idempotencyKey = null)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var invalidKey = ValidateRequiredKey(idempotencyKey);
            if (invalidKey != null) return invalidKey;

            var (invalid, packs) = await GetBoosterPacksAsync(boosterPacks);
            if (invalid != null) return invalid;

            return await OpenShindenUserPacksOnceAsync(id, boosterPacks, packs, idempotencyKey, timer);
        }

        /// <summary>
        /// Stan otwierania pakietów zleconego przez POST shinden/{id}/boosterpack/open z nagłówkiem Idempotency-Key
        /// </summary>
        /// <param name="id">id użytkownika shindena</param>
        /// <param name="key">klucz z nagłówka Idempotency-Key</param>
        /// <returns>stan: pending, done (z kartami) albo failed (nic nie zapisano)</returns>
        /// <response code="400">Invalid Idempotency-Key</response>
        /// <response code="404">Nothing was saved under this key (or it expired), the request can be sent again</response>
        [HttpGet("shinden/{id}/boosterpack/open/{key}"), Authorize(Policy = "Site")]
        public async Task<ActionResult<BoosterPackOpenStatus>> GetShindenUserPacksOpenStatusAsync(ulong id, string key)
        {
            if (!Services.Idempotency.IsValidKey(key))
                return "Invalid Idempotency-Key".ToResponse(400);

            var running = Services.Idempotency.Running(ShindenOpenIdempotencyScope, key);
            if (running != null && running.OwnerId == id)
                return new BoosterPackOpenStatus { Status = BoosterPackOpenStatus.Pending };

            using (var db = CreateDatabaseContext())
            {
                var now = _time.Now();
                var done = await Services.Idempotency.FindAsync(db, ShindenOpenIdempotencyScope, key, now);
                if (done != null && done.OwnerId == id)
                {
                    _logger?.Log($"API: opened packs result picked up s{id} key {key} {(long)(now - done.CreatedAt).TotalMilliseconds}ms after request");
                    return await OpenDoneStatusAsync(db, done);
                }
            }

            var failure = Services.Idempotency.Failure(ShindenOpenIdempotencyScope, key);
            if (failure != null && failure.Value.Record.OwnerId == id)
                return new BoosterPackOpenStatus { Status = BoosterPackOpenStatus.Failed, Reason = failure.Value.Reason };

            return "Nothing saved under this key".ToResponse(404);
        }

        // Cards are drawn and saved in the background; under the key only a complete grant is ever stored.
        private async Task<ActionResult<BoosterPackOpenStatus>> OpenShindenUserPacksOnceAsync(ulong id, List<Models.CardBoosterPack> request,
            List<BoosterPack> packs, string key, System.Diagnostics.Stopwatch timer)
        {
            var record = new IdempotencyRecord
            {
                Scope = ShindenOpenIdempotencyScope,
                Key = key,
                OwnerId = id,
                RequestHash = Services.Idempotency.Hash(request),
                CreatedAt = _time.Now(),
            };

            var running = Services.Idempotency.TryBegin(record);
            if (running != null)
            {
                if (!Services.Idempotency.SameRequest(running, record))
                    return IdempotencyKeyReused();

                Response.Headers[Services.Idempotency.ReplayedHeader] = "true";
                return Accepted(new BoosterPackOpenStatus { Status = BoosterPackOpenStatus.Pending });
            }

            var handedOff = false;
            try
            {
                ulong discordId;
                CharacterPoolType poolType;
                using (var db = CreateDatabaseContext())
                {
                    var done = await Services.Idempotency.FindAsync(db, record.Scope, key, record.CreatedAt);
                    if (done != null)
                    {
                        if (!Services.Idempotency.SameRequest(done, record))
                            return IdempotencyKeyReused();

                        Response.Headers[Services.Idempotency.ReplayedHeader] = "true";
                        return Ok(await OpenDoneStatusAsync(db, done));
                    }

                    var bUser = await db.Users.AsQueryable().Where(x => id != 0 && x.Shinden == id)
                        .Select(x => new { x.Id, x.PoolType, Cards = x.GameDeck.Cards.Count, x.GameDeck.MaxNumberOfCards }).FirstOrDefaultAsync();
                    if (bUser == null)
                    {
                        return "User not found".ToResponse(404);
                    }
                    if (bUser.Cards + packs.Sum(x => (long)x.CardCnt) > bUser.MaxNumberOfCards)
                    {
                        return NoSpace();
                    }
                    discordId = bUser.Id;
                    poolType = bUser.PoolType;
                }

                handedOff = true;
                RunInBackground(() => DrawAndSaveOnceAsync(record, packs, poolType, discordId, id, key, timer));

                return Accepted(new BoosterPackOpenStatus { Status = BoosterPackOpenStatus.Pending });
            }
            finally
            {
                if (!handedOff)
                    Services.Idempotency.End(record);
            }
        }

        protected virtual void RunInBackground(Func<Task> work) => _ = Task.Run(work);

        // the site shows the opened cards right away, so their images are drawn before it asks for them
        protected virtual void QueueNewCardImages(List<Card> cards)
        {
            foreach (var card in cards)
                _waifu?.ImageQueue?.Enqueue(card.Id, false, immediately: true);
        }

        // drawing asks Shinden for every card, so it runs outside the executor and only the save waits in the queue
        private async Task DrawAndSaveOnceAsync(IdempotencyRecord record, List<BoosterPack> packs, CharacterPoolType poolType,
            ulong discordId, ulong id, string key, System.Diagnostics.Stopwatch timer)
        {
            var queued = false;
            try
            {
                var drawStart = timer.ElapsedMilliseconds;
                var cards = await DrawCardsAsync(packs, poolType);
                if (cards == null)
                {
                    Services.Idempotency.Fail(record, BoosterPackOpenStatus.ShindenUnavailable);
                    return;
                }
                var drawMs = timer.ElapsedMilliseconds - drawStart;

                var exe = new Executable($"api-packet-open u{discordId}", new Func<Task>(async () =>
                {
                    var committed = false;
                    try
                    {
                        using (var db = CreateDatabaseContext())
                        {
                            var botUser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                            if (await CountCardsAsync(db, discordId) + cards.Count > botUser.GameDeck.MaxNumberOfCards)
                            {
                                Services.Idempotency.Fail(record, BoosterPackOpenStatus.NoSpace);
                                return;
                            }

                            botUser.Stats.OpenedBoosterPacks += packs.Count;

                            var onWishlist = await UpdateWishlistCountAsync(db, cards, botUser);

                            db.IdempotencyRecords.Add(record);

                            await db.SaveChangesAsync();
                            committed = true;

                            QueryCache.ExpireTag(new string[] { CacheTags.User(botUser.Id) });
                            QueueNewCardImages(cards);

                            // card ids exist only after the first save; if this one fails the cards are still granted once
                            record.Result = Services.Idempotency.ToResult(cards.Select(x => x.Id).ToList());
                            AddActivitiesFromNewCards(db, cards, onWishlist, botUser);
                            await db.SaveChangesAsync();

                            _logger?.Log($"API: opened {packs.Count} packs ({cards.Count} cards) s{id} u{discordId} key {key} in {timer.ElapsedMilliseconds}ms (draw {drawMs}ms)");

                            await Services.Idempotency.CleanupIfDueAsync(db, record.CreatedAt);
                        }
                    }
                    catch (Exception)
                    {
                        if (!committed)
                            Services.Idempotency.Fail(record, BoosterPackOpenStatus.Error);
                        throw;
                    }
                    finally
                    {
                        Services.Idempotency.End(record);
                    }
                }), discordId);

                if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                {
                    _logger?.LogError($"API: opening packs s{id} u{discordId} key {key}: command queue is full");
                    Services.Idempotency.Fail(record, BoosterPackOpenStatus.Error);
                    return;
                }
                queued = true;
            }
            catch (Exception ex)
            {
                _logger?.LogError($"API: opening packs s{id} u{discordId} key {key}: {ex}");
                Services.Idempotency.Fail(record, BoosterPackOpenStatus.Error);
            }
            finally
            {
                if (!queued)
                    Services.Idempotency.End(record);
            }
        }

        private static async Task<BoosterPackOpenStatus> OpenDoneStatusAsync(Database.DatabaseContext db, IdempotencyRecord record)
        {
            var ids = Services.Idempotency.ReadResult<List<ulong>>(record) ?? new List<ulong>();
            var cards = await db.Cards.AsQueryable().Where(x => ids.Contains(x.Id)).Include(x => x.Tags).AsNoTracking().ToListAsync();

            return new BoosterPackOpenStatus
            {
                Status = BoosterPackOpenStatus.Done,
                CardIds = ids,
                Cards = ids.Select(x => cards.FirstOrDefault(c => c.Id == x)).Where(x => x != null).ToList(),
            };
        }

        /// <summary>Returns null when not every card could be drawn.</summary>
        protected virtual async Task<List<Card>> DrawCardsAsync(List<BoosterPack> packs, CharacterPoolType poolType)
        {
            var cards = new List<Card>();
            foreach (var pack in packs)
            {
                cards.AddRange(await _waifu.OpenBoosterPackAsync(null, pack, poolType));
            }

            return cards.Count < packs.Sum(x => x.CardCnt) ? null : cards;
        }

        /// <summary>
        /// Otwiera pakiet użytkownika (wymagany Bearer od użytkownika)
        /// </summary>
        /// <remarks>
        /// Numer pakietu odnosi się do listy pakietów w chwili żądania; po otwarciu kolejne pakiety zmieniają numery.
        /// Powtórka z tym samym Idempotency-Key w ciągu 48 h nie otwiera kolejnego pakietu, tylko zwraca karty z pierwszego
        /// otwarcia (nagłówek Idempotent-Replayed: true).
        /// </remarks>
        /// <param name="packNumber">numer pakietu</param>
        /// <param name="idempotencyKey">wymagany unikalny klucz otwarcia (do 64 znaków ASCII)</param>
        /// <response code="400">Missing or invalid Idempotency-Key</response>
        /// <response code="403">The appropriate claim was not found</response>
        /// <response code="404">User not found / Boosterpack not found</response>
        /// <response code="409">Pole code: no_space albo pack_opened; bez pola code - żądanie z tym kluczem jest w trakcie</response>
        /// <response code="422">Idempotency-Key was used with a different request</response>
        /// <response code="500">Boosterpack not opened</response>
        /// <response code="503">Command queue is full / Can't connect to shinden, retry after the Retry-After header</response>
        /// <response code="504">Command timed out, the pack may still be opened - retry with the same key</response>
        [HttpPost("boosterpack/open/{packNumber}"), Authorize(Policy = "Player")]
        public async Task<ActionResult<List<Card>>> OpenAPackAsync(int packNumber,
            [FromHeader(Name = Services.Idempotency.KeyHeader)] string idempotencyKey = null)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            if (!TryGetDiscordId(out var discordId))
                return "The appropriate claim was not found".ToResponse(403);

            var invalidKey = ValidateRequiredKey(idempotencyKey);
            if (invalidKey != null) return invalidKey;

            var record = new IdempotencyRecord
            {
                Scope = PlayerOpenIdempotencyScope,
                Key = idempotencyKey,
                OwnerId = discordId,
                RequestHash = Services.Idempotency.Hash(packNumber),
                CreatedAt = _time.Now(),
            };

            var running = Services.Idempotency.TryBegin(record);
            if (running != null)
            {
                return Services.Idempotency.SameRequest(running, record)
                    ? "Request with this Idempotency-Key is in progress".ToResponse(409)
                    : IdempotencyKeyReused();
            }

            var handedOff = false;
            try
            {
                ulong packId;
                long drawMs;
                List<Card> opened;
                using (var db = CreateDatabaseContext())
                {
                    var done = await Services.Idempotency.FindAsync(db, record.Scope, record.Key, record.CreatedAt);
                    if (done != null)
                    {
                        if (!Services.Idempotency.SameRequest(done, record))
                            return IdempotencyKeyReused();

                        Response.Headers[Services.Idempotency.ReplayedHeader] = "true";
                        return (await OpenDoneStatusAsync(db, done)).Cards;
                    }

                    var botUserCh = await db.Users.AsQueryable().Where(x => x.Id == discordId).Include(x => x.GameDeck).ThenInclude(x => x.BoosterPacks)
                        .AsNoTracking().AsSplitQuery().FirstOrDefaultAsync();
                    if (botUserCh == null)
                        return "User not found!".ToResponse(404);

                    var packs = Waifu.OrderPacksForNumbering(botUserCh.GameDeck.BoosterPacks);
                    if (packs.Count < packNumber || packNumber <= 0)
                        return "Boosterpack not found!".ToResponse(404);

                    var packCh = packs[packNumber - 1];
                    if (await CountCardsAsync(db, discordId) + packCh.CardCnt > botUserCh.GameDeck.MaxNumberOfCards)
                        return NoSpace();

                    var drawStart = timer.ElapsedMilliseconds;
                    opened = await _waifu.OpenBoosterPackAsync(null, packCh, botUserCh.PoolType);
                    if (opened.Count < packCh.CardCnt)
                        return ApiResponses.ShindenUnavailable(Response);

                    drawMs = timer.ElapsedMilliseconds - drawStart;
                    packId = packCh.Id;
                }

                ObjectResult error = null;
                List<Card> cards = null;
                var committed = false;
                var exe = new Executable($"api-packet-open u{discordId}", new Func<Task>(async () =>
                {
                    try
                    {
                        using (var db = CreateDatabaseContext())
                        {
                            var botUser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                            var pack = await db.BoosterPacks.AsQueryable().Where(x => x.Id == packId && x.GameDeckId == discordId)
                                .FirstOrDefaultAsync();
                            if (pack == null)
                            {
                                error = ApiResponses.Conflict(PackOpenedCode, "Boosterpack already opened!");
                                return;
                            }

                            if (await CountCardsAsync(db, discordId) + opened.Count > botUser.GameDeck.MaxNumberOfCards)
                            {
                                error = NoSpace();
                                return;
                            }

                            if (pack.CardSourceFromPack == CardSource.Activity || pack.CardSourceFromPack == CardSource.Migration)
                            {
                                botUser.Stats.OpenedBoosterPacksActivity += 1;
                            }
                            else
                            {
                                botUser.Stats.OpenedBoosterPacks += 1;
                            }

                            db.BoosterPacks.Remove(pack);

                            var onWishlist = await UpdateWishlistCountAsync(db, opened, botUser);

                            db.IdempotencyRecords.Add(record);
                            await db.SaveChangesAsync();
                            committed = true;
                            cards = opened;

                            QueryCache.ExpireTag(new string[] { CacheTags.User(botUser.Id) });

                            // card ids exist only after the first save; if this one fails the pack is still opened once
                            record.Result = Services.Idempotency.ToResult(opened.Select(x => x.Id).ToList());
                            AddActivitiesFromNewCards(db, opened, onWishlist, botUser);
                            await db.SaveChangesAsync();
                            await Services.Idempotency.CleanupIfDueAsync(db, record.CreatedAt);
                        }
                    }
                    finally
                    {
                        Services.Idempotency.End(record);
                    }
                }), discordId);

                if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                    return ApiResponses.QueueFull(Response);
                handedOff = true;

                try
                {
                    if (!await exe.WaitAsync(Executable.ApiMaxWait))
                        return "Command timed out".ToResponse(504);
                }
                catch (Exception)
                {
                    if (!committed)
                        return "Boosterpack not opened".ToResponse(500);
                }

                if (error != null)
                    return error;

                _logger?.Log($"API: opened pack {packNumber} ({cards.Count} cards) u{discordId} key {idempotencyKey} in {timer.ElapsedMilliseconds}ms (draw {drawMs}ms)");
                return cards;
            }
            finally
            {
                if (!handedOff)
                    Services.Idempotency.End(record);
            }
        }

        /// <summary>
        /// Ustawia, czy karta jest aktywna w talii (wymagany Bearer od użytkownika)
        /// </summary>
        /// <remarks>Powtórka z tym samym stanem niczego nie zmienia i też zwraca 200.</remarks>
        /// <param name="wid">id karty</param>
        /// <param name="active">true - aktywna, false - nieaktywna</param>
        /// <response code="200">Card activated / Card deactivated / Card unchanged</response>
        /// <response code="403">The appropriate claim was not found</response>
        /// <response code="404">Card not found</response>
        /// <response code="409">Pole code: card_in_cage albo card_on_expedition</response>
        /// <response code="503">Command queue is full, retry after the Retry-After header</response>
        /// <response code="504">Command timed out</response>
        [HttpPut("deck/card/{wid}"), Authorize(Policy = "Player")]
        public async Task<IActionResult> SetCardActiveAsync(ulong wid, [FromBody] bool active)
        {
            if (!TryGetDiscordId(out var discordId))
                return "The appropriate claim was not found".ToResponse(403);

            IActionResult result = null;
            var exe = new Executable($"api-deck u{discordId}", new Func<Task>(async () =>
            {
                using (var db = CreateDatabaseContext())
                {
                    var thisCard = await db.Cards.AsQueryable().FirstOrDefaultAsync(x => x.Id == wid && x.GameDeckId == discordId);
                    if (thisCard == null)
                    {
                        result = "Card not found!".ToResponse(404);
                        return;
                    }

                    if (thisCard.InCage)
                    {
                        result = ApiResponses.Conflict(CardInCageCode, "Card is in cage!");
                        return;
                    }

                    if (thisCard.Expedition != CardExpedition.None)
                    {
                        result = ApiResponses.Conflict(CardOnExpeditionCode, "Card is on expedition!");
                        return;
                    }

                    if (thisCard.Active == active)
                    {
                        result = "Card unchanged".ToResponse(200);
                        return;
                    }

                    var botUser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                    var activeCards = await db.Cards.AsQueryable().AsNoTracking().Where(x => x.Active && x.GameDeckId == discordId && x.Id != wid).ToListAsync();

                    thisCard.Active = active;
                    if (active) activeCards.Add(thisCard);

                    botUser.GameDeck.DeckPower = UserExtension.CombineCardPowers(activeCards.Select(x => x.CalculateCardPower()));
                    botUser.GameDeck.CardsInDeck = activeCards.Count;

                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.User(botUser.Id) });
                    result = (active ? "Card activated" : "Card deactivated").ToResponse(200);
                }
            }), discordId);

            if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                return ApiResponses.QueueFull(Response);

            if (!await exe.WaitAsync(Executable.ApiMaxWait))
                return "Command timed out".ToResponse(504);
            return result;
        }

        /// <summary>
        /// Ustawia linię karty w pojedynkach (wymagany Bearer od użytkownika)
        /// </summary>
        /// <remarks>Karta z przodu jest celem dwa razy częściej i nie trafia krytycznie; przód ma najwyżej 4 karty i połowę talii. Ustawienie działa też dla kart spoza talii, po ich aktywowaniu.</remarks>
        /// <param name="wid">id karty</param>
        /// <param name="line">"auto" - wybiera bot, "front" - przód, "back" - tył</param>
        /// <response code="200">Line set</response>
        /// <response code="400">Unknown line</response>
        /// <response code="403">The appropriate claim was not found</response>
        /// <response code="404">Card not found</response>
        /// <response code="503">Command queue is full, retry after the Retry-After header</response>
        /// <response code="504">Command timed out</response>
        [HttpPut("deck/card/{wid}/line"), Authorize(Policy = "Player")]
        public async Task<IActionResult> SetCardLineAsync(ulong wid, [FromBody] CardLine line)
        {
            if (!TryGetDiscordId(out var discordId))
                return "The appropriate claim was not found".ToResponse(403);

            if (!Enum.IsDefined(line))
                return "Unknown line".ToResponse(400);

            IActionResult result = null;
            var exe = new Executable($"api-line u{discordId}", new Func<Task>(async () =>
            {
                using var db = CreateDatabaseContext();
                var thisCard = await db.Cards.AsQueryable().FirstOrDefaultAsync(x => x.Id == wid && x.GameDeckId == discordId);
                if (thisCard == null)
                {
                    result = "Card not found!".ToResponse(404);
                    return;
                }

                thisCard.Line = line;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(discordId) });
                result = "Line set".ToResponse(200);
            }), discordId);

            if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                return ApiResponses.QueueFull(Response);

            if (!await exe.WaitAsync(Executable.ApiMaxWait))
                return "Command timed out".ToResponse(504);
            return result;
        }

        public const string CardInCageCode = "card_in_cage";
        public const string CardOnExpeditionCode = "card_on_expedition";

        private bool TryGetDiscordId(out ulong discordId)
        {
            discordId = 0;
            var claim = HttpContext?.User?.Claims.FirstOrDefault(x => x.Type == "DiscordId");
            return claim != null && ulong.TryParse(claim.Value, out discordId);
        }

        // one cached list serves every filter, so anonymous callers cannot fill the cache with filter variants
        private async Task<FilteredCards> FilterCachedCardsAsync(IEnumerable<Card> all, CardsQueryFilter filter, uint offset, uint count)
        {
            var query = all.AsQueryable();
            if (!string.IsNullOrEmpty(filter.SearchText))
            {
                query = query.Where(x => ContainsText(x.Name, filter.SearchText) || ContainsText(x.Title, filter.SearchText));
            }

            query = CardsQueryFilter.Use(filter.OrderBy, query, _time.Now());
            query = FilterCardsByIds(query, filter);

            var cards = FilterCardsByTags(query, filter).ToList();
            var page = cards.Skip(ClampOffset(offset)).Take((int)Math.Min(count, MaxCardsPerRequest)).ToList();

            return new FilteredCards{TotalCards = cards.Count, Cards = await ToViewWithUsernamesAsync(page)};
        }

        // mirrors the case and accent insensitive LIKE of the database collation
        private static bool ContainsText(string value, string text)
            => value != null && CultureInfo.InvariantCulture.CompareInfo.IndexOf(value, text, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

        private async Task<List<CardFinalView>> ToViewWithUsernamesAsync(List<Card> cards)
        {
            var usernames = await GetUsernamesAsync(cards.Select(x => x.GameDeck.User.Shinden));
            return cards.Select(x => x.ToView(usernames[x.GameDeck.User.Shinden], 0, _time)).ToList();
        }

        // a page can have dozens of owners, their names are asked for in one request
        private async Task<Dictionary<ulong, string>> GetUsernamesAsync(IEnumerable<ulong> shindenIds)
        {
            var ids = shindenIds.Distinct().ToList();
            var names = new Dictionary<ulong, string>();
            if (_shindenFailures < MaxShindenFailures)
            {
                try
                {
                    names = await _shinden.GetUserNamesAsync(ids.Where(x => x > 1));
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref _shindenFailures);
                }
            }

            return ids.ToDictionary(x => x, x => x switch
            {
                0 => string.Empty,
                1 => _client.CurrentUser.GetUserNickInGuild(),
                _ => names.GetValueOrDefault(x) ?? _shinden.GetCachedUserName(x) ?? string.Empty,
            });
        }

        private async Task<string> GetUsernameAsync(ulong shindenId)
        {
            if (shindenId != 0)
            {
                if (shindenId == 1)
                {
                    return _client.CurrentUser.GetUserNickInGuild();
                }

                // controllers are per request - after repeated failures skip further lookups so a card list does not wait for every owner
                if (_shindenFailures >= MaxShindenFailures)
                {
                    return _shinden.GetCachedUserName(shindenId) ?? string.Empty;
                }

                try
                {
                    return await _shinden.GetUserNameAsync(shindenId) ?? string.Empty;
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref _shindenFailures);
                }
            }
            return string.Empty;
        }

        private static ObjectResult TryGetBoosterPacks(List<Models.CardBoosterPack> boosterPacks, out List<BoosterPack> packs)
        {
            packs = new List<BoosterPack>();
            if (boosterPacks.IsNullOrEmpty())
            {
                return "Model is Invalid".ToResponse(400);
            }

            if (boosterPacks.Count > MaxPacksPerRequest)
                return "Model is Invalid".ToResponse(400);

            foreach (var pack in boosterPacks)
            {
                if (pack == null || pack.Count < 1 || pack.Count > MaxCardsPerRequest)
                    return "Model is Invalid".ToResponse(400);

                if (!Enum.IsDefined(pack.Rarity) || (pack.RarityExcluded?.Any(x => !Enum.IsDefined(x)) ?? false))
                    return "Model is Invalid".ToResponse(400);

                if (pack.RarityExcluded != null && Waifu.DrawableRarities.All(pack.RarityExcluded.Contains))
                    return "Model is Invalid".ToResponse(400);

                var rPack = pack.ToRealPack();
                if (rPack != null) packs.Add(rPack);
            }

            if (packs.Count < 1)
            {
                return "Data is Invalid".ToResponse(400);
            }
            return null;
        }

        private async Task<(ObjectResult Error, List<BoosterPack> Packs)> GetBoosterPacksAsync(List<Models.CardBoosterPack> boosterPacks)
        {
            var invalid = TryGetBoosterPacks(boosterPacks, out var packs);
            if (invalid != null) return (invalid, packs);

            for (int i = 0; i < packs.Count; i++)
            {
                var pool = boosterPacks[i].Pool;
                if (pool?.Type != CardsPoolType.Season) continue;

                Services.Cache.SeasonSnapshot season;
                if (string.IsNullOrWhiteSpace(pool.Season))
                {
                    season = await _shinden.GetCurrentSeasonAsync();
                }
                else
                {
                    var result = await _shinden.GetSeasonAsync(pool.Season);
                    if (result.NotFound || result.Season?.Characters.Count == 0)
                        return ("Season not found!".ToResponse(404), packs);
                    season = result.Season;
                }

                if (season == null || season.Characters.Count == 0)
                    return (ApiResponses.ShindenUnavailable(Response), packs);

                packs[i].Season = season.Key;
            }
            return (null, packs);
        }

        private async Task<ActionResult<IEnumerable<Card>>> GetCardsFormWishlistAsync(User user, Database.DatabaseContext db)
        {
            if (user == null)
            {
                return "User not found!".ToResponse(404);
            }

            if (user.GameDeck.Wishes.Count < 1)
            {
                return "Wishlist not found!".ToResponse(404);
            }

            var p = user.GameDeck.GetCharactersWishList();
            var t = user.GameDeck.GetTitlesWishList();
            var c = user.GameDeck.GetCardsWishList();

            var owned = t.Count > 0 ? await db.GetOwnedCharactersAsync(user.Id) : new HashSet<ulong>();
            return Ok(await _waifu.GetCardsFromWishlistAsync(c, p, t, db, owned));
        }

        public static PhysicalFileResult CardImageFile(string path)
            => new PhysicalFileResult(System.IO.Path.GetFullPath(path), GetImageContentType(path));

        private static string GetImageContentType(string path)
            => new FileExtensionContentTypeProvider().TryGetContentType(path, out var type) ? type : "application/octet-stream";

        // the deck is loaded without its cards and packs, so new ones go through the sets
        private static void AddBoosterPacks(Database.DatabaseContext db, User user, List<BoosterPack> packs)
        {
            foreach (var pack in packs)
            {
                pack.GameDeck = user.GameDeck;
                db.BoosterPacks.Add(pack);
            }
        }

        private static Task<int> CountCardsAsync(Database.DatabaseContext db, ulong discordId)
            => db.Cards.AsQueryable().CountAsync(x => x.GameDeckId == discordId);

        /// <returns>characters of the drawn cards that were on the player's wishlist</returns>
        private async Task<HashSet<ulong>> UpdateWishlistCountAsync(Database.DatabaseContext db, List<Card> cards, User user)
        {
            var ids = cards.Select(x => x.Character).Distinct().ToList();
            var allWWCnt = await db.WishlistCountData.AsQueryable().AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync();
            var onWishlist = new HashSet<ulong>();

            foreach (var card in cards)
            {
                card.Affection += user.GameDeck.AffectionFromKarma();
                card.FirstIdOwner = user.Id;

                var wwc = allWWCnt.FirstOrDefault(x => x.Id == card.Character);
                card.AWhoWantsCount = wwc?.ACount ?? 0;
                card.WhoWantsCount = wwc?.Count ?? 0;

                card.GameDeck = user.GameDeck;
                db.Cards.Add(card);
                if (await user.GameDeck.RemoveCharacterFromWishListAsync(card.Character, db))
                    onWishlist.Add(card.Character);
            }
            return onWishlist;
        }

        // card ids exist only after the cards are saved
        private void AddActivitiesFromNewCards(Database.DatabaseContext db, List<Card> cards, HashSet<ulong> onWishlist, User user)
        {
            var username = _client?.GetGuild(UserController.MainGuildId)?.GetUser(user.Id)?.GetUserNickInGuild() ?? "";
            foreach (var card in cards)
                db.AddActivityFromNewCard(card, onWishlist.Contains(card.Character), _time, user, username);
        }

        private IQueryable<Card> FilterCardsByTags(IQueryable<Card> cards, CardsQueryFilter filter)
        {
            if (!filter.IncludeTags.IsNullOrEmpty())
            {
                if (filter.FilterTagsMethod == FilterTagsMethodType.And)
                {
                    foreach (var iTag in filter.IncludeTags)
                        cards = cards.Where(x => x.Tags.Any(t => t.Id == iTag.Id));
                }
                else
                {
                    var tagsIds = filter.IncludeTags.Select(x => x.Id);
                    cards = cards.Where(x => x.Tags.Any(t => tagsIds.Contains(t.Id)));
                }
            }

            if (!filter.ExcludeTags.IsNullOrEmpty())
            {
                foreach (var eTag in filter.ExcludeTags)
                    cards = cards.Where(x => !x.Tags.Any(t => t.Id == eTag.Id));
            }

            return cards;
        }

        private IQueryable<Card> FilterCardsByIds(IQueryable<Card> cards, CardsQueryFilter filter)
        {
            if (!filter.CardIds.IsNullOrEmpty())
            {
                cards = cards.Where(x => filter.CardIds.Contains(x.Id));
            }

            if (!filter.CharIds.IsNullOrEmpty())
            {
                cards = cards.Where(x => filter.CharIds.Contains(x.Character));
            }

            return cards;
        }

        private static ObjectResult ValidateFilter(CardsQueryFilter filter)
        {
            if (filter == null)
                return "Filter is required!".ToResponse(400);

            if (filter.SearchText != null && filter.SearchText.Length > MaxSearchTextLength)
                return $"Search text too long (max {MaxSearchTextLength})!".ToResponse(400);

            if (TooMany(filter.CardIds) || TooMany(filter.CharIds) || TooMany(filter.IncludeTags) || TooMany(filter.ExcludeTags))
                return $"Too many filter items (max {MaxFilterItems})!".ToResponse(400);

            return null;
        }

        private static bool TooMany<T>(List<T> list) => list != null && list.Count > MaxFilterItems;

        internal static bool HasFilter(CardsQueryFilter filter) => !string.IsNullOrEmpty(filter.SearchText)
            || !filter.CardIds.IsNullOrEmpty() || !filter.CharIds.IsNullOrEmpty() || !filter.IncludeTags.IsNullOrEmpty() || !filter.ExcludeTags.IsNullOrEmpty();
    }
}