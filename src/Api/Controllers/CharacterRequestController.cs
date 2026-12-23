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
using Sanakan.Services.Executor;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Time;
using Sanakan.ShindenCompat.Models;

namespace Sanakan.Api.Controllers
{
    /// <summary>
    /// Zgłoszenia postaci z magicznej rózgi (klucz strony z uprawnieniem Sansite)
    /// </summary>
    [ApiController]
    [Route("api/waifu")]
    [Authorize(Policy = "Sansite")]
    public class CharacterRequestController : ControllerBase
    {
        private readonly IConfig _config;
        private readonly ISystemTime _time;
        private readonly IExecutor _executor;
        private readonly Waifu _waifu;
        private readonly Services.Shinden _shinden;
        private readonly DiscordSocketClient _client;

        public CharacterRequestController(IConfig config, ISystemTime time, IExecutor executor, Waifu waifu,
            Services.Shinden shinden = null, DiscordSocketClient client = null)
        {
            _config = config;
            _time = time;
            _executor = executor;
            _waifu = waifu;
            _shinden = shinden;
            _client = client;
        }

        /// <summary>
        /// Lista zgłoszeń, od najnowszego
        /// </summary>
        /// <param name="status">pending, accepted, rejected albo cancelled; puste - wszystkie</param>
        /// <param name="user">id Discord gracza; puste - wszyscy</param>
        /// <param name="limit">ile zgłoszeń, od 1 do 100</param>
        [HttpGet("character-requests"), ProducesResponseType(typeof(List<CharacterRequestView>), 200)]
        public async Task<IActionResult> ListAsync([FromQuery] CharacterRequestStatus? status = null, [FromQuery] ulong? user = null, [FromQuery] int limit = 50)
        {
            using var db = CreateDatabaseContext();
            var requests = await CharacterRequests.ListAsync(db, user, status, limit);
            return Ok(requests.Select(CharacterRequestView.Of).ToList());
        }

        /// <summary>
        /// Jedno zgłoszenie
        /// </summary>
        /// <param name="id">numer zgłoszenia</param>
        /// <response code="404">Request not found</response>
        [HttpGet("character-requests/{id}"), ProducesResponseType(typeof(CharacterRequestView), 200)]
        public async Task<IActionResult> GetAsync(ulong id)
        {
            using var db = CreateDatabaseContext();
            var request = await CharacterRequests.FindAsync(db, id);
            return request == null ? Error(CharacterRequests.RequestError.NotFound) : Ok(CharacterRequestView.Of(request));
        }

        /// <summary>
        /// Zużywa magiczną rózgę gracza (po id Discord)
        /// </summary>
        /// <remarks>
        /// Postać z shindena dostaje kartę od razu (zgłoszenie jest od razu przyjęte, cardId to wid karty).
        /// Wymyślona postać (nowa: name, title, link albo istniejąca: jej characterId) czeka na przyjęcie lub odrzucenie;
        /// odrzucenie oddaje rózgę. Gracz nie dostaje PW przy składaniu zgłoszenia.
        /// Błędy mają pole code: no_profile, no_wand, no_space (postać z shindena, talia pełna), bad_name, bad_title, bad_link, character_not_found, shinden.
        /// </remarks>
        /// <param name="id">id Discord gracza</param>
        /// <param name="request">postać</param>
        /// <response code="400">Wrong name, title or link</response>
        /// <response code="404">No profile or no such character</response>
        /// <response code="409">The player has no magic wand or no room for the card</response>
        /// <response code="503">Shinden or the command queue is busy, retry after the Retry-After header</response>
        /// <response code="504">Command timed out, it may still be done</response>
        [HttpPost("discord/{id}/character-requests"), ProducesResponseType(typeof(CharacterRequestView), 200)]
        public Task<IActionResult> CreateForDiscordAsync(ulong id, [FromBody] CharacterRequestCreate request)
            => CreateAsync(id, request);

        private async Task<IActionResult> CreateAsync(ulong userId, CharacterRequestCreate request)
        {
            if (request == null)
                return "No content!".ToResponse(400);

            var characterId = request.CharacterId ?? 0;
            return await RunAsync($"api-character-request u{userId}", userId,
                db => CharacterRequests.CreateAsync(db, _waifu, _time.Now(), LookupAsync, userId, characterId, request.Name, request.Title, request.Link),
                notify: false);
        }

        /// <summary>
        /// Przyjmuje zgłoszenie wymyślonej postaci: gracz dostaje kartę i PW od bota
        /// </summary>
        /// <remarks>
        /// Nowa wymyślona postać dostaje kolejne wolne id (cardCharacterId), chyba że podano characterId istniejącej wymyślonej postaci.
        /// Błędy mają pole code: not_found, closed, no_profile, bad_character, character_not_found.
        /// </remarks>
        /// <param name="id">numer zgłoszenia</param>
        /// <param name="accept">kto przyjmuje i opcjonalna istniejąca postać</param>
        /// <response code="400">Wrong character id</response>
        /// <response code="404">Request, profile or character not found</response>
        /// <response code="409">Request already closed</response>
        /// <response code="503">Command queue is full, retry after the Retry-After header</response>
        /// <response code="504">Command timed out, it may still be done</response>
        [HttpPost("character-requests/{id}/accept"), ProducesResponseType(typeof(CharacterRequestView), 200)]
        public Task<IActionResult> AcceptAsync(ulong id, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] CharacterRequestAccept accept = null)
            => DecideAsync(id, db => CharacterRequests.AcceptAsync(db, _waifu, _time.Now(), id, accept?.By ?? 0, accept?.CharacterId ?? 0));

        /// <summary>
        /// Odrzuca zgłoszenie: rózga wraca do gracza, który dostaje PW od bota z powodem
        /// </summary>
        /// <remarks>
        /// Błędy mają pole code: not_found, closed.
        /// </remarks>
        /// <param name="id">numer zgłoszenia</param>
        /// <param name="reject">kto odrzuca i powód</param>
        /// <response code="404">Request not found</response>
        /// <response code="409">Request already closed</response>
        /// <response code="503">Command queue is full, retry after the Retry-After header</response>
        /// <response code="504">Command timed out, it may still be done</response>
        [HttpPost("character-requests/{id}/reject"), ProducesResponseType(typeof(CharacterRequestView), 200)]
        public Task<IActionResult> RejectAsync(ulong id, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] CharacterRequestReject reject = null)
            => DecideAsync(id, db => CharacterRequests.RejectAsync(db, _time.Now(), id, reject?.By ?? 0, reject?.Reason));

        private async Task<IActionResult> DecideAsync(ulong id, Func<Database.DatabaseContext, Task<CharacterRequests.Result>> decide)
        {
            CharacterRequest found;
            using (var db = CreateDatabaseContext())
            {
                found = await CharacterRequests.FindAsync(db, id);
            }

            if (found == null)
                return Error(CharacterRequests.RequestError.NotFound);

            return await RunAsync($"api-character-request #{id}", found.UserId, decide, notify: true);
        }

        // the change runs in the player's queue; the player's DM is sent there too, so a timed out answer still sends it
        private async Task<IActionResult> RunAsync(string name, ulong userId, Func<Database.DatabaseContext, Task<CharacterRequests.Result>> action, bool notify)
        {
            CharacterRequests.Result result = null;
            var outcome = await CharacterRequests.RunAsPlayerAsync(_executor, name, userId, async () =>
            {
                using var db = CreateDatabaseContext();
                result = await action(db);
                if (notify && result.Ok)
                    await NotifyAsync(result.Request, result.Card);
            });

            if (outcome == CharacterRequests.RunOutcome.QueueFull)
                return ApiResponses.QueueFull(Response);
            if (outcome == CharacterRequests.RunOutcome.TimedOut)
                return "Command timed out".ToResponse(504);

            return result.Ok ? Ok(CharacterRequestView.Of(result.Request)) : Error(result.Error);
        }

        private IActionResult Error(CharacterRequests.RequestError error) => error switch
        {
            CharacterRequests.RequestError.NoProfile => ApiResponses.WithCode(404, "no_profile", "User not found!"),
            CharacterRequests.RequestError.NoWand => ApiResponses.Conflict("no_wand", "The user has no magic wand!"),
            CharacterRequests.RequestError.NoRoom => ApiResponses.Conflict(WaifuController.NoSpaceCode, "User has no space left in deck!"),
            CharacterRequests.RequestError.NotFound => ApiResponses.WithCode(404, "not_found", "Request not found!"),
            CharacterRequests.RequestError.NotPending => ApiResponses.Conflict("closed", "Request is already closed!"),
            CharacterRequests.RequestError.BadName => ApiResponses.WithCode(400, "bad_name", $"Name is required (max {CharacterRequests.NameMaxLength} characters)!"),
            CharacterRequests.RequestError.BadTitle => ApiResponses.WithCode(400, "bad_title", $"Title is required (max {CharacterRequests.TitleMaxLength} characters)!"),
            CharacterRequests.RequestError.BadLink => ApiResponses.WithCode(400, "bad_link", $"An http(s) link is required (max {CharacterRequests.LinkMaxLength} characters)!"),
            CharacterRequests.RequestError.BadCharacter => ApiResponses.WithCode(400, "bad_character", "Only a request of a new made-up character can be given an existing made-up character!"),
            CharacterRequests.RequestError.CharacterNotFound => ApiResponses.WithCode(404, "character_not_found", "Character not found!"),
            CharacterRequests.RequestError.ShindenUnavailable => ShindenBusy(),
            _ => "Something went wrong!".ToResponse(500),
        };

        private IActionResult ShindenBusy()
        {
            Response.Headers[ApiResponses.RetryAfterHeader] = ApiResponses.ShindenRetryAfter.ToString();
            return ApiResponses.WithCode(503, "shinden", "Can't connect to shinden!");
        }

        protected virtual Task<(ICharacterInfo Info, bool NotFound)> LookupAsync(ulong characterId) => _shinden.GetCharacterInfoWithStatusAsync(characterId);

        protected virtual Task NotifyAsync(CharacterRequest request, Card card) => CharacterRequests.NotifyAsync(_client, request, card);

        protected virtual Database.DatabaseContext CreateDatabaseContext() => new Database.DatabaseContext(_config);
    }
}
