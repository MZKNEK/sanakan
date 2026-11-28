#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sanakan.Api.Models;
using Sanakan.Config;
using Sanakan.Extensions;
using Sanakan.Services;
using Sanakan.Services.Executor;
using Sanakan.Services.Time;

namespace Sanakan.Api.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AccountTransferController : ControllerBase
    {
        public const int MaxListed = 100;

        private readonly IConfig _config;
        private readonly ILogger _logger;
        private readonly ISystemTime _time;
        private readonly IExecutor _executor;

        public AccountTransferController(IExecutor executor, IConfig config, ISystemTime time, ILogger logger)
        {
            _executor = executor;
            _config = config;
            _logger = logger;
            _time = time;
        }

        protected virtual Database.DatabaseContext CreateDatabaseContext() => new Database.DatabaseContext(_config);

        /// <summary>
        /// Dane przeniesienia konta
        /// </summary>
        public class MoveRequest
        {
            /// <summary>
            /// Id Discord starego konta (liczba albo tekst)
            /// </summary>
            [Required]
            public ulong? From { get; set; }
            /// <summary>
            /// Id Discord nowego konta (liczba albo tekst)
            /// </summary>
            [Required]
            public ulong? To { get; set; }
            /// <summary>
            /// Id Discord osoby, która przenosi konto; trafia do listy przeniesień
            /// </summary>
            public ulong? RequestedBy { get; set; }
        }

        /// <summary>
        /// Lista ostatnich przeniesień kont, od najnowszego
        /// </summary>
        /// <param name="limit">ile przeniesień, od 1 do 100</param>
        /// <response code="200">przeniesienia</response>
        [HttpGet, Authorize(Policy = "Site")]
        public async Task<ActionResult<IEnumerable<AccountTransferView>>> ListAsync([FromQuery] int limit = 20)
        {
            using var db = CreateDatabaseContext();
            var now = _time.Now();
            var transfers = await AccountMove.ListAsync(db, Math.Clamp(limit, 1, MaxListed));
            return transfers.Select(x => AccountTransferView.Of(x, now)).ToList();
        }

        /// <summary>
        /// Przenosi całe konto gry na inne konto Discord
        /// </summary>
        /// <remarks>
        /// Dane nowego konta, jeśli jakieś miało, są zastępowane, a stare konto znika z bazy. Zastąpione dane są zachowane,
        /// więc przeniesienie można cofnąć przez 30 dni. Historia (wymiany, prezenty, loteria, aktywność), kary i role na serwerze
        /// zostają przy starym id. Na czas przeniesienia bot wstrzymuje inne polecenia. Powtórzenie zapytania po udanym
        /// przeniesieniu zwraca 404, bo starego konta już nie ma.
        /// </remarks>
        /// <response code="200">przeniesienie, liczba przeniesionych kart i kart zastąpionych</response>
        /// <response code="400">To samo id w from i to albo konto bota.</response>
        /// <response code="404">Starego konta nie ma w bazie.</response>
        /// <response code="503">Kolejka poleceń jest pełna, ponów po czasie z nagłówka Retry-After.</response>
        /// <response code="504">Przekroczono czas oczekiwania; przeniesienie może się jeszcze wykonać (sprawdź listę).</response>
        [HttpPost, Authorize(Policy = "Site")]
        public Task<IActionResult> MoveAsync([FromBody, Required] MoveRequest request)
            => RunAsync($"api-mvacc u{request.From}>u{request.To}",
                db => AccountMove.MoveAsync(db, request.From.Value, request.To.Value, request.RequestedBy ?? 0, _time.Now()),
                result => $"API: account u{request.From} moved to u{request.To} (#{result.Transfer.Id}) by {Caller()}");

        /// <summary>
        /// Cofa przeniesienie konta
        /// </summary>
        /// <remarks>
        /// Dane wracają na stare konto, a nowe konto dostaje z powrotem to, co miało przed przeniesieniem. Jeśli pod starym id
        /// powstało w międzyczasie nowe konto, zostaje usunięte (replacedCards). Późniejsze przeniesienia tych samych kont
        /// trzeba cofnąć najpierw.
        /// </remarks>
        /// <param name="id">numer przeniesienia</param>
        /// <response code="200">cofnięte przeniesienie i liczba kart oddanych na stare konto</response>
        /// <response code="404">Nie ma takiego przeniesienia.</response>
        /// <response code="409">Już cofnięte, minęło 30 dni, jest późniejsze przeniesienie tych kont albo nowego konta nie ma już w bazie.</response>
        /// <response code="503">Kolejka poleceń jest pełna, ponów po czasie z nagłówka Retry-After.</response>
        /// <response code="504">Przekroczono czas oczekiwania; cofnięcie może się jeszcze wykonać (sprawdź listę).</response>
        [HttpPost("{id}/undo"), Authorize(Policy = "Site")]
        public Task<IActionResult> UndoAsync(ulong id)
            => RunAsync($"api-mvacc undo #{id}", db => AccountMove.UndoAsync(db, id, _time.Now()),
                result => $"API: account transfer #{id} undone by {Caller()}");

        private async Task<IActionResult> RunAsync(string name, Func<Database.DatabaseContext, Task<AccountMove.Result>> run, Func<AccountMove.Result, string> log)
        {
            AccountMove.Result result = null;
            var exe = AccountMove.Job(name, async () =>
            {
                using var db = CreateDatabaseContext();
                result = await run(db);
            });

            if (!await _executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                return ApiResponses.QueueFull(Response);

            try
            {
                if (!await exe.WaitAsync(Executable.ApiMaxWait))
                    return "Command timed out".ToResponse(504);
            }
            catch (Exception ex)
            {
                _logger?.LogError($"API: {name}: {ex}");
                return "Account transfer failed, nothing was changed".ToResponse(500);
            }

            if (result.Failure != AccountMove.Failure.None)
                return Error(result.Failure);

            _logger?.Log(log(result));
            return Ok(new AccountTransferResult
            {
                Transfer = AccountTransferView.Of(result.Transfer, _time.Now()),
                MovedCards = result.MovedCards,
                ReplacedCards = result.ReplacedCards,
            });
        }

        private static IActionResult Error(AccountMove.Failure failure) => failure switch
        {
            AccountMove.Failure.SameAccount => "From and to are the same account".ToResponse(400),
            AccountMove.Failure.ProtectedAccount => "The bot's account cannot be moved or replaced".ToResponse(400),
            AccountMove.Failure.MissingSource => "Source account not found".ToResponse(404),
            AccountMove.Failure.UnknownTransfer => "Transfer not found".ToResponse(404),
            AccountMove.Failure.AlreadyUndone => "Transfer was already undone".ToResponse(409),
            AccountMove.Failure.UndoExpired => "The undo period of this transfer is over".ToResponse(409),
            AccountMove.Failure.LaterTransfer => "Undo the later transfer of these accounts first".ToResponse(409),
            _ => "The target account is not in the database anymore".ToResponse(409),
        };

        private string Caller()
            => User.Claims.FirstOrDefault(x => x.Type == ClaimTypes.Webpage)?.Value
                ?? User.Claims.FirstOrDefault(x => x.Type == AppKeyAuthenticationHandler.AppClaim)?.Value
                ?? "strona";
    }
}
