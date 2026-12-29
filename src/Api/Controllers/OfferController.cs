#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Models;
using Sanakan.Config;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Executor;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Session;
using Sanakan.Services.Session.Models;
using Sanakan.Services.Time;

namespace Sanakan.Api.Controllers
{
    /// <summary>
    /// Oferty wymiany kart (wymagany x-user-key lub Bearer od użytkownika)
    /// </summary>
    [ApiController]
    [Route("api/waifu")]
    [Authorize(Policy = "Player")]
    public class OfferController : ControllerBase
    {
        private readonly IConfig _config;
        private readonly ISystemTime _time;
        private readonly IExecutor _executor;
        private readonly Waifu _waifu;
        private readonly TagHelper _tags;
        private readonly SessionManager _sessions;
        private readonly DiscordSocketClient _client;

        public OfferController(IConfig config, ISystemTime time, IExecutor executor, Waifu waifu, TagHelper tags,
            SessionManager sessions = null, DiscordSocketClient client = null)
        {
            _config = config;
            _time = time;
            _executor = executor;
            _waifu = waifu;
            _tags = tags;
            _sessions = sessions;
            _client = client;
        }

        /// <summary>
        /// Pobiera otwarte oferty wymiany (złożone i otrzymane), które nie wygasły; nieważne są na liście, by można je było poprawić lub zamknąć
        /// </summary>
        [HttpGet("offers"), ProducesResponseType(typeof(List<UserCardOffer>), 200)]
        public async Task<IActionResult> GetOffersAsync()
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            using var db = CreateDatabaseContext();
            var views = await CardOffers.LoadOpenAsync(db, _time, discordId);
            return Ok(views.Select(x => UserCardOffer.From(x, discordId)).ToList());
        }

        /// <summary>
        /// Pobiera ofertę wymiany (również zamkniętą), w której bierzesz udział
        /// </summary>
        /// <param name="id">numer oferty</param>
        /// <response code="404">Offer not found</response>
        [HttpGet("offers/{id}"), ProducesResponseType(typeof(UserCardOffer), 200)]
        public async Task<IActionResult> GetOfferAsync(ulong id)
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            using var db = CreateDatabaseContext();
            var view = await CardOffers.LoadViewAsync(db, _time, id);
            if (view == null || (view.Offer.User1Id != discordId && view.Offer.User2Id != discordId))
                return Error(CardOffers.Result.Fail(CardOffers.OfferError.NotFound));

            return Ok(UserCardOffer.From(view, discordId));
        }

        /// <summary>
        /// Pobiera historię zmian oferty, w której bierzesz udział: wersje od najstarszej, ostatnia to obecna treść
        /// </summary>
        /// <remarks>
        /// Wersja powstaje tylko wtedy, gdy gracz składa albo zmienia ofertę; przyjęcie, odrzucenie, wycofanie i zmiana oznaczenia jej nie tworzą.
        /// Karty są opisane według ich obecnego stanu. Ofertom zmienianym przed dodaniem historii brakuje wcześniejszych wersji (luki w numerach revision).
        /// </remarks>
        /// <param name="id">numer oferty</param>
        /// <response code="404">Offer not found</response>
        [HttpGet("offers/{id}/history"), ProducesResponseType(typeof(List<CardOfferVersion>), 200)]
        public async Task<IActionResult> GetOfferHistoryAsync(ulong id)
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            using var db = CreateDatabaseContext();
            var history = await CardOffers.LoadHistoryAsync(db, _time, id, discordId);
            if (history is not { } found)
                return Error(CardOffers.Result.Fail(CardOffers.OfferError.NotFound));

            var partner = found.Offer.User1Id == discordId ? found.Offer.User2Id : found.Offer.User1Id;
            return Ok(found.Versions.Select(x => CardOfferVersion.From(x, discordId, partner)).ToList());
        }

        /// <summary>
        /// Składa ofertę wymiany (najwyżej 50 kart, 20 otwartych ofert); gracz dostaje PW od bota
        /// </summary>
        /// <remarks>
        /// Karty, których nie można teraz wymienić (niewymienialne, talia, klatka, wyprawa...), mogą być w ofercie, ale blokują jej przyjęcie.
        /// Nie mogą w niej być tylko karty Yato i karty z gotowych figurek.
        /// Błędy mają pole code: not_found, self, no_profile, blacklisted, no_cards, too_many_cards, too_many_offers, bad_tag, wrong_cards
        /// (details: notMine, notTheirs, untradable).
        /// </remarks>
        /// <response code="400">Wrong request or cards</response>
        /// <response code="409">Too many open offers</response>
        [HttpPost("offers"), ProducesResponseType(typeof(UserCardOffer), 200)]
        public async Task<IActionResult> CreateOfferAsync([FromBody] CardOfferRequest request)
        {
            if (!ulong.TryParse(request?.Partner, out var partner) || partner == 0)
                return "Invalid partner id!".ToResponse(400);

            if (InvalidLists(request.Give, request.Take) is { } invalid)
                return invalid;

            return await RunAsPlayerAsync("offer-create", async (db, discordId) =>
            {
                var result = await CardOffers.CreateAsync(db, _time, discordId, partner, request.Give ?? new List<ulong>(), request.Take ?? new List<ulong>(), request.Tag);
                return result.Ok ? (null, await CardOffers.LoadViewAsync(db, _time, result.Offer.Id)) : (Error(result), null);
            }, (view, discordId) => CardOffers.BuildEmbed(view, $"📨 Nowa oferta #{view.Offer.Id} od {NameOf(discordId)}", _config.Get().Prefix));
        }

        /// <summary>
        /// Zmienia ofertę wymiany; po zmianie czeka ona na akceptację drugiej strony, która dostaje PW od bota
        /// </summary>
        /// <param name="id">numer oferty</param>
        /// <param name="change">nowa zawartość oferty</param>
        /// <response code="400">Wrong request or cards</response>
        /// <response code="404">Offer not found</response>
        /// <response code="409">Offer closed, expired or changed in the meantime</response>
        [HttpPut("offers/{id}"), ProducesResponseType(typeof(UserCardOffer), 200)]
        public async Task<IActionResult> EditOfferAsync(ulong id, [FromBody] CardOfferChange change)
        {
            if (change == null)
                return "No content!".ToResponse(400);

            if (InvalidLists(change.Give, change.Take) is { } invalid)
                return invalid;

            return await RunAsPlayerAsync("offer-edit", async (db, discordId) =>
            {
                var result = await CardOffers.EditAsync(db, _time, id, discordId, change.Give ?? new List<ulong>(), change.Take ?? new List<ulong>(), change.Tag);
                return result.Ok ? (null, await CardOffers.LoadViewAsync(db, _time, id)) : (Error(result), null);
            }, (view, discordId) => CardOffers.BuildEmbed(view, $"✏️ {NameOf(discordId)} zmienia ofertę #{id}, teraz Twoja kolej", _config.Get().Prefix));
        }

        /// <summary>
        /// Zmienia tylko Twoje oznaczenie dla otrzymanych kart; nie zmienia kolejki, wersji ani terminu wygaśnięcia, druga strona nie dostaje PW
        /// </summary>
        /// <param name="id">numer oferty</param>
        /// <param name="change">nowe oznaczenie; null lub pusty je usuwa</param>
        /// <response code="400">Invalid tag</response>
        /// <response code="404">Offer not found</response>
        /// <response code="409">Offer closed, expired or changed in the meantime</response>
        [HttpPut("offers/{id}/tag"), ProducesResponseType(typeof(UserCardOffer), 200)]
        public async Task<IActionResult> SetOfferTagAsync(ulong id, [FromBody] CardOfferTagChange change)
        {
            if (change == null)
                return "No content!".ToResponse(400);

            return await RunAsPlayerAsync("offer-tag", async (db, discordId) =>
            {
                var result = await CardOffers.SetTagAsync(db, _time, id, discordId, change.Tag);
                return result.Ok ? (null, await CardOffers.LoadViewAsync(db, _time, id)) : (Error(result), null);
            }, null);
        }

        /// <summary>
        /// Przyjmuje ofertę, która czeka na Ciebie; karty przechodzą od razu, wymiana trafia do historii,
        /// druga strona dostaje PW od bota, a bot ogłasza wymianę na kanale rynku
        /// </summary>
        /// <remarks>
        /// Błędy mają pole code: not_found, closed, expired, invalid, not_your_turn, changed (oferta zmieniła się od podanej wersji),
        /// blocked (details.cards - karty, których nie można teraz wymienić), no_room (details.users - gracze bez miejsca na karty),
        /// in_exchange (trwa wymiana na discordzie), refused (wymiana odrzucona przy przenoszeniu kart, powód w message), bad_tag.
        /// </remarks>
        /// <param name="id">numer oferty</param>
        /// <param name="accept">widziana wersja oferty i opcjonalne oznaczenie</param>
        /// <response code="400">Wrong request or tag</response>
        /// <response code="404">Offer not found</response>
        /// <response code="409">The offer can't be accepted now</response>
        [HttpPost("offers/{id}/accept"), ProducesResponseType(typeof(UserCardOffer), 200)]
        public async Task<IActionResult> AcceptOfferAsync(ulong id, [FromBody] CardOfferAccept accept)
        {
            if (accept?.Revision == null)
                return "Revision is required!".ToResponse(400);

            if (!CardOffers.ValidTag(accept.Tag))
                return Error(CardOffers.Result.Fail(CardOffers.OfferError.BadTag));

            return await RunAsPlayerAsync("offer-accept", async (db, discordId) =>
            {
                if (_sessions?.SessionExist(discordId, typeof(ExchangeSession)) == true)
                    return (ApiResponses.Conflict("in_exchange", "User is in an exchange!"), null);

                // the cards as they were before the exchange; afterwards they would all show as moved
                var before = await CardOffers.LoadViewAsync(db, _time, id);
                var result = await CardOffers.AcceptAsync(db, _time, _tags, id, discordId, accept.Revision.Value, accept.Tag, NickOf);
                if (!result.Ok)
                    return (Error(result), null);

                return (null, new CardOffers.OfferView { Offer = result.Offer, State = CardOffers.OfferState.Accepted, Cards = before.Cards });
            }, (view, discordId) => CardOffers.BuildEmbed(view, $"✅ {NameOf(discordId)} przyjmuje Twoją ofertę #{id}", _config.Get().Prefix),
            (view, discordId) => AnnounceAsync(CardOffers.BuildEmbed(view, $"🤝 Oferta #{id} przyjęta, wymiana zakończona", _config.Get().Prefix)));
        }

        /// <summary>
        /// Odrzuca ofertę, gdy czeka na Ciebie, albo ją wycofuje; druga strona dostaje PW od bota
        /// </summary>
        /// <param name="id">numer oferty</param>
        /// <response code="404">Offer not found</response>
        /// <response code="409">Offer already closed</response>
        [HttpDelete("offers/{id}"), ProducesResponseType(typeof(UserCardOffer), 200)]
        public async Task<IActionResult> CloseOfferAsync(ulong id)
        {
            return await RunAsPlayerAsync("offer-close", async (db, discordId) =>
            {
                var result = await CardOffers.CloseAsync(db, _time, id, discordId);
                return result.Ok ? (null, await CardOffers.LoadViewAsync(db, _time, id)) : (Error(result), null);
            }, (view, discordId) => $"{NameOf(discordId)} {(view.Offer.Status == CardOfferStatus.Declined ? "odrzuca Twoją ofertę" : "wycofuje ofertę")} #{id}."
                .ToEmbedMessage(EMType.Info).Build());
        }

        /// <summary>
        /// Wyszukuje karty do wymiany z drugim graczem: jego karty z Twojej listy życzeń i Twoje karty z jego listy życzeń
        /// </summary>
        /// <remarks>
        /// Pasują wpisy z kartą, z postacią i (przy titles=true) z tytułem; zwracane są też karty, których nie można teraz oddać
        /// (np. niewymienialne, w talii, w klatce, na wyprawie), z canGiveNow=false.
        /// </remarks>
        /// <param name="partnerId">id drugiego gracza na discordzie</param>
        /// <param name="hideFavourites">czy pominąć karty oznaczone przez właściciela jako ulubione</param>
        /// <param name="titles">czy uwzględnić tytuły z list życzeń (postacie z tytułu, których właściciel listy jeszcze nie ma)</param>
        /// <response code="404">User not found</response>
        [HttpGet("matches/{partnerId}"), ProducesResponseType(typeof(CardMatches), 200)]
        public async Task<IActionResult> GetMatchesAsync(ulong partnerId, [FromQuery] bool hideFavourites = true, [FromQuery] bool titles = true)
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            if (partnerId == discordId)
                return "Partner can't be yourself!".ToResponse(400);

            using var db = CreateDatabaseContext();
            var me = await db.GetWishlistOwnerAsync(discordId);
            var partner = await db.GetWishlistOwnerAsync(partnerId);
            if (me == null || partner == null)
                return "User not found!".ToResponse(404);

            async Task<List<CardMatch>> FindAsync(User owner, User holder)
            {
                var cards = await _waifu.GetWishlistCardsAsync(db, owner, owner.GameDeck.GetCardsWishList(), owner.GameDeck.GetCharactersWishList(),
                    titles ? owner.GameDeck.GetTitlesWishList() : new List<ulong>(), holder.Id, hideFavourites, false, false);
                return cards.Select(x => new CardMatch
                {
                    Id = x.Id, Name = x.Name, Character = x.Character, Rarity = x.Rarity, Dere = x.Dere, IsTradable = x.IsTradable,
                    Tags = x.Tags.Select(t => t.Name).ToList(),
                    CanGiveNow = ExchangeSession.CanGive(x, owner.GameDeck, _time),
                }).ToList();
            }

            var hidden = partner.GameDeck.WishlistIsPrivate;
            return Ok(new CardMatches
            {
                PartnerId = partnerId.ToString(),
                ForMe = await FindAsync(me, partner),
                PartnerWishlistPrivate = hidden,
                ForPartner = hidden ? new List<CardMatch>() : await FindAsync(partner, me),
            });
        }

        private static IActionResult InvalidLists(List<ulong> give, List<ulong> take)
        {
            if ((give?.Count ?? 0) + (take?.Count ?? 0) > CardOffers.MaxCards)
                return Error(CardOffers.Result.Fail(CardOffers.OfferError.TooManyCards));
            return null;
        }

        public static IActionResult Error(CardOffers.Result result) => result.Error switch
        {
            CardOffers.OfferError.NotFound => ApiResponses.WithCode(404, "not_found", "Offer not found!"),
            CardOffers.OfferError.Self => ApiResponses.WithCode(400, "self", "Offer for yourself?"),
            CardOffers.OfferError.NoProfile => ApiResponses.WithCode(404, "no_profile", "One of the players has no profile!"),
            CardOffers.OfferError.Blacklisted => ApiResponses.WithCode(403, "blacklisted", "One of the players is blacklisted!"),
            CardOffers.OfferError.NoCards => ApiResponses.WithCode(400, "no_cards", "No cards provided!"),
            CardOffers.OfferError.TooManyCards => ApiResponses.WithCode(400, "too_many_cards", $"Too many cards (max {CardOffers.MaxCards})!"),
            CardOffers.OfferError.TooManyOffers => ApiResponses.Conflict("too_many_offers", $"Too many open offers (max {CardOffers.MaxOpenSent})!"),
            CardOffers.OfferError.BadTag => ApiResponses.WithCode(400, "bad_tag", $"Invalid tag (max {CardOffers.MaxTagLength} characters, no spaces)!"),
            CardOffers.OfferError.WrongCards => ApiResponses.WithCode(400, "wrong_cards", "Some cards can't be in the offer!",
                new { notMine = result.NotMine, notTheirs = result.NotTheirs, untradable = result.Untradable }),
            CardOffers.OfferError.Closed => ApiResponses.Conflict("closed", "Offer is already closed!"),
            CardOffers.OfferError.Expired => ApiResponses.Conflict("expired", "Offer expired!"),
            CardOffers.OfferError.Changed => ApiResponses.Conflict("changed", "Offer changed in the meantime!"),
            CardOffers.OfferError.NotYourTurn => ApiResponses.Conflict("not_your_turn", "The other player has to answer the offer now!"),
            CardOffers.OfferError.Invalid => ApiResponses.Conflict("invalid", "Some cards are gone or have a new owner!"),
            CardOffers.OfferError.Blocked => ApiResponses.Conflict("blocked", "Some cards can't be exchanged now!", new { cards = result.BlockedNow }),
            CardOffers.OfferError.NoRoom => ApiResponses.Conflict("no_room", "No room for the received cards!",
                new { users = result.NoRoom.Select(x => x.ToString()).ToList() }),
            CardOffers.OfferError.Refused => ApiResponses.Conflict("refused", result.Message ?? "Exchange refused!"),
            _ => "Something went wrong!".ToResponse(500),
        };

        // the change runs in the player's queue; the other player's DM is sent after it, outside the queue
        private async Task<IActionResult> RunAsPlayerAsync(string name, Func<Database.DatabaseContext, ulong, Task<(IActionResult Error, CardOffers.OfferView View)>> action,
            Func<CardOffers.OfferView, ulong, Embed> notification, Func<CardOffers.OfferView, ulong, Task> afterwards = null)
        {
            if (!TryGetDiscordId(out var discordId))
                return NoClaim();

            IActionResult error = null;
            CardOffers.OfferView view = null;
            var exe = new Executable($"api-{name} u{discordId}", new Func<Task>(async () =>
            {
                using var db = CreateDatabaseContext();
                if (!await db.Users.AsQueryable().AnyAsync(x => x.Id == discordId))
                {
                    error = "User not found!".ToResponse(404);
                    return;
                }

                (error, view) = await action(db, discordId);
            }), discordId);

            if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                return ApiResponses.QueueFull(Response);

            if (!await exe.WaitAsync(Executable.ApiMaxWait))
                return "Command timed out".ToResponse(504);

            if (error != null)
                return error;

            if (notification != null)
                await NotifyAsync(view.Other(discordId), CardOffers.WithAlterLink(notification(view, discordId), view.Offer.Id));
            if (afterwards != null)
                await afterwards(view, discordId);
            return Ok(UserCardOffer.From(view, discordId));
        }

        protected virtual async Task NotifyAsync(ulong userId, Embed embed)
            => await CardOffers.NotifyAsync(await CardOffers.ResolveUserAsync(_client, userId), embed);

        // the market channel of the main guild, where exchanges made on Discord happen
        protected virtual async Task AnnounceAsync(Embed embed)
        {
            var guild = _client?.GetGuild(UserController.MainGuildId);
            if (guild == null)
                return;

            ulong channelId;
            using (var db = CreateDatabaseContext())
                channelId = (await db.GetCachedGuildFullConfigAsync(guild.Id))?.WaifuConfig?.MarketChannel ?? 0;

            if (channelId == 0 || guild.GetTextChannel(channelId) is not { } channel)
                return;

            try
            {
                await channel.SendMessageWithRetryAsync("", embed: embed);
            }
            catch (Exception) { }
        }

        // null for a player the bot does not see, so no placeholder is stored as their name
        protected virtual string NickOf(ulong id)
        {
            var user = (IUser)_client?.GetGuild(UserController.MainGuildId)?.GetUser(id) ?? _client?.GetUser(id);
            return user?.GetUserNickInGuild();
        }

        private string NameOf(ulong id) => NickOf(id) ?? $"<@{id}>";

        protected virtual Database.DatabaseContext CreateDatabaseContext() => new Database.DatabaseContext(_config);

        private bool TryGetDiscordId(out ulong discordId)
        {
            discordId = 0;
            var claim = HttpContext?.User?.Claims.FirstOrDefault(x => x.Type == "DiscordId");
            return claim != null && ulong.TryParse(claim.Value, out discordId);
        }

        private static IActionResult NoClaim() => "The appropriate claim was not found".ToResponse(403);
    }
}
