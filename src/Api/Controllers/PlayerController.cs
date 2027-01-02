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
        private readonly ImageProcessing _img;

        public PlayerController(IConfig config, ISystemTime time, IExecutor executor, TagHelper tags, Waifu waifu, SessionManager sessions, Shinden shinden,
            DiscordSocketClient client = null, ImageProcessing img = null)
        {
            _img = img;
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

            var (error, names) = await Wishlist.PrepareAddAsync(change, Response);
            if (error != null) return error;

            return await RunAsPlayerAsync("wishlist-add", (db, discordId) => Wishlist.AddAsync(db, discordId, change, names, GetNick(discordId)));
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
            var invalid = WishlistEditor.ValidateRemove(change);
            if (invalid != null) return Task.FromResult(invalid);

            return RunAsPlayerAsync("wishlist-remove", (db, discordId) => Wishlist.RemoveAsync(db, discordId, change));
        }

        private WishlistEditor Wishlist => new WishlistEditor(_time, _shinden);

        /// <summary>
        /// Pobiera nazwę tytułu (dowolnego, nie tylko z listy życzeń) i jego postacie wraz z informacją, czy użytkownik ma już ich karty
        /// </summary>
        /// <param name="id">id tytułu na shinden</param>
        /// <response code="404">Title not found</response>
        /// <response code="503">Can't connect to shinden, retry after the Retry-After header</response>
        [HttpGet("titles/{id}/characters"), ProducesResponseType(typeof(UserTitleCharacters), 200)]
        public async Task<IActionResult> GetTitleCharactersAsync(ulong id)
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            var infoTask = _shinden.GetInfoFromTitleAsync(id);
            var (relations, notFound) = await _shinden.GetCharactersFromTitleWithStatusAsync(id);
            var info = await infoTask;
            if (relations == null)
                return notFound ? "Title not found!".ToResponse(404) : ApiResponses.ShindenUnavailable(Response);

            return Ok(new UserTitleCharacters
            {
                Id = id,
                Title = info?.Title,
                Characters = UserTitleCharacter.From(relations, await GetOwnedCharactersAsync(discordId)),
            });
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
        /// Pobiera wygląd profilu na stronie waifu: kolor, obrazki tła i szczegółu, ich położenie oraz koszt kolejnych zmian
        /// </summary>
        [HttpGet("site"), ProducesResponseType(typeof(UserSiteLook), 200)]
        public Task<IActionResult> GetSiteLookAsync() => WithPlayerAsync(q => q, UserSiteLook.From);

        /// <summary>
        /// Ustawia kolor przewodni profilu na stronie waifu (jak polecenie kolor strony)
        /// </summary>
        /// <remarks>
        /// Pierwsze ustawienie kosztuje 1000 TC, każda kolejna zmiana jest darmowa. Kasowania nie ma.
        /// Błędy mają pole code: invalid_color, not_enough_tc (details.cost - koszt, details.tc - saldo).
        /// </remarks>
        /// <param name="color">kolor w formacie hex, np. "#dc5341" albo "#d54"</param>
        /// <response code="400">Invalid color</response>
        /// <response code="409">Not enough TC</response>
        [HttpPut("site/color"), ProducesResponseType(typeof(UserSiteLookChange), 200)]
        public Task<IActionResult> SetSiteColorAsync([FromBody] string color)
            => SetSiteLookAsync(SiteLook.Part.Color, color);

        /// <summary>
        /// Ustawia obrazek tła profilu na stronie waifu (jak polecenie tło strony)
        /// </summary>
        /// <remarks>
        /// Pierwsze ustawienie kosztuje 2000 TC, każda kolejna zmiana jest darmowa. Kasowania nie ma.
        /// Obrazek musi być na jednym z dozwolonych hostów; zapisywany jest adres, a nie kopia obrazka.
        /// Błędy mają pole code: not_url, wrong_extension, blacklisted_host (details.allowedHosts - dozwolone hosty),
        /// transform_error, too_large, not_enough_tc (details.cost - koszt, details.tc - saldo).
        /// </remarks>
        /// <param name="url">bezpośredni adres do obrazka</param>
        /// <response code="400">Invalid image url</response>
        /// <response code="409">Not enough TC</response>
        [HttpPut("site/background"), ProducesResponseType(typeof(UserSiteLookChange), 200)]
        public Task<IActionResult> SetSiteBackgroundAsync([FromBody] string url)
            => SetSiteImageAsync(SiteLook.Part.Background, url);

        /// <summary>
        /// Ustawia obrazek szczegółu nakładanego na tło profilu na stronie waifu (jak polecenie szczegół strony)
        /// </summary>
        /// <remarks>
        /// Pierwsze ustawienie kosztuje 500 TC, każda kolejna zmiana jest darmowa. Kasowania nie ma.
        /// Obrazek musi być na jednym z dozwolonych hostów; zapisywany jest adres, a nie kopia obrazka.
        /// Błędy mają pole code: not_url, wrong_extension, blacklisted_host (details.allowedHosts - dozwolone hosty),
        /// transform_error, too_large, not_enough_tc (details.cost - koszt, details.tc - saldo).
        /// </remarks>
        /// <param name="url">bezpośredni adres do obrazka</param>
        /// <response code="400">Invalid image url</response>
        /// <response code="409">Not enough TC</response>
        [HttpPut("site/foreground"), ProducesResponseType(typeof(UserSiteLookChange), 200)]
        public Task<IActionResult> SetSiteForegroundAsync([FromBody] string url)
            => SetSiteImageAsync(SiteLook.Part.Foreground, url);

        /// <summary>
        /// Ustawia położenie obrazka tła profilu na stronie waifu (jak polecenie pozycja tła strony, za darmo)
        /// </summary>
        /// <param name="position">pozycja w % od 0 do 100</param>
        /// <response code="400">Pole code: invalid_position</response>
        [HttpPut("site/background/position"), ProducesResponseType(typeof(UserSiteLookChange), 200)]
        public Task<IActionResult> SetSiteBackgroundPositionAsync([FromBody] int position)
            => SetSitePositionAsync(position, false);

        /// <summary>
        /// Ustawia położenie obrazka szczegółu profilu na stronie waifu (jak polecenie pozycja szczegółu strony, za darmo)
        /// </summary>
        /// <param name="position">pozycja w % od 0 do 100</param>
        /// <response code="400">Pole code: invalid_position</response>
        [HttpPut("site/foreground/position"), ProducesResponseType(typeof(UserSiteLookChange), 200)]
        public Task<IActionResult> SetSiteForegroundPositionAsync([FromBody] int position)
            => SetSitePositionAsync(position, true);

        // the link is probed before the queue, as the command does, so a slow host does not hold the player's other operations
        private async Task<IActionResult> SetSiteImageAsync(SiteLook.Part part, string url)
        {
            if (!TryGetDiscordId(out _))
                return NoClaim();

            var check = await _img.CheckSiteImageUrlAsync(url);
            if (check.IsError())
                return SiteImageError(check);

            return await SetSiteLookAsync(part, check.Url);
        }

        private Task<IActionResult> SetSiteLookAsync(SiteLook.Part part, string value)
            => RunAsPlayerAsync($"site-{part.ToString().ToLowerInvariant()}", async (db, discordId) =>
            {
                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                var result = SiteLook.Set(buser, part, value);
                if (result.Error == SiteLook.Error.InvalidColor)
                    return ApiResponses.WithCode(400, InvalidColorCode, "Invalid color, use hex like #dc5341!");
                if (result.Error == SiteLook.Error.NotEnoughTc)
                    return ApiResponses.Conflict(NotEnoughTcCode, "Not enough TC!", new { cost = result.Cost, tc = buser.TcCnt });

                await db.SaveChangesAsync();
                return Ok(new UserSiteLookChange { Cost = result.Cost, Look = UserSiteLook.From(buser) });
            });

        private Task<IActionResult> SetSitePositionAsync(int position, bool foreground)
        {
            if (!SiteLook.IsValidPosition(position))
                return Task.FromResult(ApiResponses.WithCode(400, InvalidPositionCode, $"Position must be from 0 to {SiteLook.MaxPosition}!") as IActionResult);

            return RunAsPlayerAsync(foreground ? "site-foreground-position" : "site-background-position", async (db, discordId) =>
            {
                var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
                if (foreground) buser.GameDeck.ForegroundPosition = position;
                else buser.GameDeck.BackgroundPosition = position;
                await db.SaveChangesAsync();

                return Ok(new UserSiteLookChange { Cost = 0, Look = UserSiteLook.From(buser) });
            });
        }

        private static IActionResult SiteImageError(ImageCheckResult check) => check.Status switch
        {
            ImageUrlCheckResult.BlacklistedHost => ApiResponses.WithCode(400, "blacklisted_host", "This image host is not allowed!", new { allowedHosts = check.AllowedHosts }),
            ImageUrlCheckResult.WrongExtension => ApiResponses.WithCode(400, "wrong_extension", "The url does not lead to an image!"),
            ImageUrlCheckResult.TransformError => ApiResponses.WithCode(400, "transform_error", "The url could not be turned into a direct image url!"),
            ImageUrlCheckResult.TooLarge => ApiResponses.WithCode(400, "too_large", $"The image is too large (max {ImageProcessing.MaxImageBytes / (1024 * 1024)} MB)!"),
            _ => ApiResponses.WithCode(400, "not_url", "Not a valid url!"),
        };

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

        /// <summary>
        /// Wyzwala kartę: zmienia niewymienialną na wymienialną za CT (jak polecenie wyzwól)
        /// </summary>
        /// <remarks>
        /// Koszt: 200 CT, 150 CT przy karmie co najmniej 2000 lub najwyżej -2000, 2000 CT za kartę z figurki (ultimate); gracz dostaje 2 punkty karmy.
        /// Błędy mają pole code: not_found, already_tradable, on_expedition, in_exchange (trwa wymiana na discordzie),
        /// not_enough_ct (details.cost - koszt, details.ct - saldo).
        /// </remarks>
        /// <param name="wid">WID karty</param>
        /// <response code="404">Card not found</response>
        /// <response code="409">The card can't be unleashed now</response>
        [HttpPost("card/{wid}/unleash"), ProducesResponseType(typeof(CardUnleashResult), 200)]
        public Task<IActionResult> UnleashCardAsync(ulong wid)
            => RunAsPlayerAsync("unleash", async (db, discordId) =>
            {
                if (_sessions?.SessionExist(discordId, typeof(ExchangeSession)) == true)
                    return ApiResponses.Conflict(InExchangeCode, "User is in an exchange!");

                var (buser, result) = await UnleashAsync(db, discordId, new[] { wid });
                if (result.Error != CardUnleash.Error.None)
                    return UnleashError(result, buser, false);

                await db.SaveChangesAsync();
                return Ok(new CardUnleashResult { Id = wid, Cost = result.Cost, Ct = buser.GameDeck.CTCnt, Karma = buser.GameDeck.Karma });
            });

        /// <summary>
        /// Wyzwala wiele kart naraz (jak polecenie wyzwól z wieloma WID): wszystkie albo żadna
        /// </summary>
        /// <remarks>
        /// Koszt liczony jest po kolei dla każdej karty jak przy pojedynczym wyzwalaniu: karma rośnie o 2 po każdej karcie,
        /// więc może zmienić cenę następnych (200 CT, 150 CT przy karmie co najmniej 2000 lub najwyżej -2000, 2000 CT za ultimate).
        /// Powtórzone WID liczą się raz. Gdy którejś karty nie da się wyzwolić albo brakuje CT, nic się nie zmienia.
        /// Błędy mają pole code: not_found, already_tradable, on_expedition (details.wid - karta, która blokuje),
        /// in_exchange (trwa wymiana na discordzie), not_enough_ct (details.cost - łączny koszt, details.ct - saldo).
        /// </remarks>
        /// <param name="wids">WID kart (najwyżej 1000)</param>
        /// <response code="400">No cards / too many cards</response>
        /// <response code="404">Card not found</response>
        /// <response code="409">A card can't be unleashed now</response>
        [HttpPost("cards/unleash"), ProducesResponseType(typeof(CardsUnleashResult), 200)]
        public Task<IActionResult> UnleashCardsAsync([FromBody] List<ulong> wids)
        {
            var invalid = ValidateCardList(wids);
            if (invalid != null) return Task.FromResult(invalid);

            return RunAsPlayerAsync("unleash", async (db, discordId) =>
            {
                if (_sessions?.SessionExist(discordId, typeof(ExchangeSession)) == true)
                    return ApiResponses.Conflict(InExchangeCode, "User is in an exchange!");

                var (buser, result) = await UnleashAsync(db, discordId, wids);
                if (result.Error != CardUnleash.Error.None)
                    return UnleashError(result, buser, true);

                await db.SaveChangesAsync();
                return Ok(new CardsUnleashResult
                {
                    Ids = result.Cards.Select(x => x.Id).ToList(),
                    Cost = result.Cost,
                    Ct = buser.GameDeck.CTCnt,
                    Karma = buser.GameDeck.Karma,
                });
            });
        }

        private static async Task<(User User, CardUnleash.Result Result)> UnleashAsync(Database.DatabaseContext db, ulong discordId, IReadOnlyCollection<ulong> wids)
        {
            var buser = await db.Users.AsQueryable().Where(x => x.Id == discordId).Include(x => x.Stats)
                .Include(x => x.GameDeck).ThenInclude(x => x.Cards.Where(c => wids.Contains(c.Id))).AsSplitQuery().FirstAsync();
            return (buser, CardUnleash.Apply(buser, wids));
        }

        private static IActionResult UnleashError(CardUnleash.Result result, User buser, bool withWid)
        {
            var card = withWid ? new { wid = result.FailedId } : null;
            return result.Error switch
            {
                CardUnleash.Error.NotFound => ApiResponses.WithCode(404, CardNotFoundCode, "Card not found!", card),
                CardUnleash.Error.AlreadyTradable => ApiResponses.Conflict(AlreadyTradableCode, "Card is already tradable!", card),
                CardUnleash.Error.OnExpedition => ApiResponses.Conflict(OnExpeditionCode, "Card is on expedition!", card),
                _ => ApiResponses.Conflict(NotEnoughCtCode, "Not enough CT!", new { cost = result.Cost, ct = buser.GameDeck.CTCnt }),
            };
        }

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
        public const string InExchangeCode = "in_exchange";
        public const string CardNotFoundCode = "not_found";
        public const string AlreadyTradableCode = "already_tradable";
        public const string OnExpeditionCode = "on_expedition";
        public const string NotEnoughCtCode = "not_enough_ct";
        public const string NotEnoughTcCode = "not_enough_tc";
        public const string InvalidColorCode = "invalid_color";
        public const string InvalidPositionCode = "invalid_position";

        private static IActionResult TagExists(Tag tag) => ApiResponses.Conflict(TagExistsCode, "Tag already exists!", new { tagId = tag.Id });

        private static IActionResult TagTooSimilar() => ApiResponses.Conflict(TagTooSimilarCode, "Tag is too similar to default tag!");
    }
}
