#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Microsoft.EntityFrameworkCore;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Executor;
using Sanakan.ShindenCompat;
using Sanakan.ShindenCompat.Models;

namespace Sanakan.Services.PocketWaifu
{
    // Requests for a card made with the magic wand: a player asks for a character from Shinden or for a new made-up one
    // (name, title and a link about it), the staff accept or reject it. Every change of a request runs in the queue of
    // the player who made it (RunAsPlayerAsync), so it never meets the player's own commands or another decision.
    public static class CharacterRequests
    {
        public const int NameMaxLength = 100;
        public const int TitleMaxLength = 200;
        public const int LinkMaxLength = 500;
        public const int ReasonMaxLength = 300;
        public const int MaxListed = 100;

        public const ItemType Wand = ItemType.NotAnItem;

        // two new made-up characters accepted at once would otherwise both take the next free id
        private static readonly SemaphoreSlim _newCharacters = new SemaphoreSlim(1, 1);

        public enum RequestError
        {
            None,
            NoProfile,
            NoWand,
            NoRoom,
            NotFound,
            NotPending,
            NotYours,
            BadName,
            BadTitle,
            BadLink,
            BadCharacter,
            CharacterNotFound,
            ShindenUnavailable,
        }

        public sealed class Result
        {
            public RequestError Error { get; init; }
            public CharacterRequest Request { get; init; }
            public Card Card { get; init; }
            public bool Ok => Error == RequestError.None;

            public static Result Fail(RequestError error) => new Result { Error = error };
        }

        public delegate Task<(ICharacterInfo Info, bool NotFound)> CharacterLookup(ulong characterId);

        public static RequestError ValidateNew(string name, string title, string link)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > NameMaxLength)
                return RequestError.BadName;
            if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > TitleMaxLength)
                return RequestError.BadTitle;
            if (!IsValidLink(link))
                return RequestError.BadLink;
            return RequestError.None;
        }

        public static bool IsValidLink(string link)
        {
            link = link?.Trim();
            if (string.IsNullOrEmpty(link) || link.Length > LinkMaxLength)
                return false;

            return Uri.TryCreate(link, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        // A character from Shinden gets its card at once (kept as an accepted request); a made-up one waits for the staff:
        // a new one (characterId 0, with name, title and link) or another card of an existing one (its id).
        public static async Task<Result> CreateAsync(Database.DatabaseContext db, Waifu waifu, DateTime now, CharacterLookup lookup,
            ulong userId, ulong characterId, string name, string title, string link)
        {
            var fromShinden = characterId != 0 && !CustomCharacters.IsCustom(characterId);
            if (characterId == 0)
            {
                var invalid = ValidateNew(name, title, link);
                if (invalid != RequestError.None)
                    return Result.Fail(invalid);
            }
            else if (!fromShinden)
            {
                var existing = await FindCustomAsync(db, characterId);
                if (existing == null)
                    return Result.Fail(RequestError.CharacterNotFound);
                (name, title, link) = (existing.Value.Name, existing.Value.Title, null);
            }

            var decks = db.GameDecks.AsQueryable().Include(x => x.Items).AsQueryable();
            if (fromShinden)
                decks = decks.Include(x => x.Wishes);
            var deck = await decks.AsSplitQuery().FirstOrDefaultAsync(x => x.Id == userId);
            if (deck == null)
                return Result.Fail(RequestError.NoProfile);

            var wand = deck.Items.Where(x => x.Type == Wand && x.Count > 0).OrderBy(x => x.Quality).FirstOrDefault();
            if (wand == null)
                return Result.Fail(RequestError.NoWand);

            ICharacterInfo info = null;
            if (fromShinden)
            {
                if (await db.Cards.AsQueryable().CountAsync(x => x.GameDeckId == userId) >= deck.MaxNumberOfCards)
                    return Result.Fail(RequestError.NoRoom);

                (info, var notFound) = await lookup(characterId);
                if (info == null)
                    return Result.Fail(notFound ? RequestError.CharacterNotFound : RequestError.ShindenUnavailable);
                (name, title) = (info.ToString(), TitleOf(info));
            }

            if (--wand.Count < 1)
                deck.Items.Remove(wand);

            var request = new CharacterRequest
            {
                UserId = userId,
                CharacterId = characterId,
                Name = Cut(name?.Trim(), NameMaxLength),
                Title = Cut(title?.Trim(), TitleMaxLength),
                Link = link?.Trim(),
                WandQuality = wand.Quality,
                Status = CharacterRequestStatus.Pending,
                CreatedAt = now,
            };
            db.CharacterRequests.Add(request);

            if (info != null)
                return await GiveAsync(db, now, request, deck, waifu.GenerateNewCard(null, info), userId);

            await db.SaveChangesAsync();

            QueryCache.ExpireTag(new string[] { CacheTags.User(userId) });
            return new Result { Request = request };
        }

        // characterId, only for a request of a new made-up character, gives the card to an existing made-up character instead
        public static async Task<Result> AcceptAsync(Database.DatabaseContext db, Waifu waifu, DateTime now, ulong requestId, ulong by, ulong characterId = 0)
        {
            var request = await db.CharacterRequests.AsQueryable().FirstOrDefaultAsync(x => x.Id == requestId);
            if (request == null)
                return Result.Fail(RequestError.NotFound);
            if (request.Status != CharacterRequestStatus.Pending)
                return new Result { Error = RequestError.NotPending, Request = request };

            var target = request.CharacterId;
            if (characterId != 0)
            {
                if (target != 0 || !CustomCharacters.IsCustom(characterId))
                    return Result.Fail(RequestError.BadCharacter);
                target = characterId;
            }

            var deck = await db.GameDecks.AsQueryable().Include(x => x.Wishes).AsSingleQuery().FirstOrDefaultAsync(x => x.Id == request.UserId);
            if (deck == null)
                return Result.Fail(RequestError.NoProfile);

            if (target == 0)
            {
                await _newCharacters.WaitAsync();
                try
                {
                    var card = waifu.GenerateNewCard(null, request.Name, request.Title, await NextCustomIdAsync(db));
                    card.Unique = true;
                    return await GiveAsync(db, now, request, deck, card, by);
                }
                finally
                {
                    _newCharacters.Release();
                }
            }

            var existing = CustomCharacters.IsCustom(target) ? await FindCustomAsync(db, target) : null;
            if (existing == null)
                return Result.Fail(RequestError.CharacterNotFound);

            var another = waifu.GenerateNewCard(null, existing.Value.Name, existing.Value.Title, target);
            another.Unique = true;
            return await GiveAsync(db, now, request, deck, another, by);
        }

        private static async Task<Result> GiveAsync(Database.DatabaseContext db, DateTime now, CharacterRequest request, GameDeck deck, Card card, ulong by)
        {
            card.Source = CardSource.GodIntervention;
            card.FirstIdOwner = request.UserId;
            card.GameDeckId = request.UserId;

            db.Cards.Add(card);
            await deck.RemoveCharacterFromWishListAsync(card.Character, db);

            request.Status = CharacterRequestStatus.Accepted;
            request.ClosedAt = now;
            request.ClosedBy = by;
            request.CardCharacterId = card.Character;
            await db.SaveChangesAsync();

            // the card's id is known only once it is saved; without it the request is still accepted, only less described
            request.CardId = card.Id;
            await db.SaveChangesAsync();

            QueryCache.ExpireTag(new string[] { CacheTags.User(request.UserId) });
            return new Result { Request = request, Card = card };
        }

        public static Task<Result> RejectAsync(Database.DatabaseContext db, DateTime now, ulong requestId, ulong by, string reason)
            => CloseAsync(db, now, requestId, CharacterRequestStatus.Rejected, by, reason, null);

        public static Task<Result> CancelAsync(Database.DatabaseContext db, DateTime now, ulong requestId, ulong userId)
            => CloseAsync(db, now, requestId, CharacterRequestStatus.Cancelled, userId, null, userId);

        // gives the wand back; a player who is gone from the bot loses nothing more, the request is closed anyway
        private static async Task<Result> CloseAsync(Database.DatabaseContext db, DateTime now, ulong requestId, CharacterRequestStatus status,
            ulong by, string reason, ulong? owner)
        {
            var request = await db.CharacterRequests.AsQueryable().FirstOrDefaultAsync(x => x.Id == requestId);
            if (request == null || (owner != null && request.UserId != owner))
                return Result.Fail(owner != null && request != null ? RequestError.NotYours : RequestError.NotFound);
            if (request.Status != CharacterRequestStatus.Pending)
                return new Result { Error = RequestError.NotPending, Request = request };

            var deck = await db.GameDecks.AsQueryable().Include(x => x.Items).AsSingleQuery().FirstOrDefaultAsync(x => x.Id == request.UserId);
            deck?.AddItem(Wand.ToItem(1, request.WandQuality, true));

            request.Status = status;
            request.ClosedAt = now;
            request.ClosedBy = by;
            request.Reason = string.IsNullOrWhiteSpace(reason) ? null : Cut(reason.Trim(), ReasonMaxLength);
            await db.SaveChangesAsync();

            QueryCache.ExpireTag(new string[] { CacheTags.User(request.UserId) });
            return new Result { Request = request };
        }

        // SQLite cannot compare ulong columns, MySQL keeps using the index on the character
        private static async Task<ulong> NextCustomIdAsync(Database.DatabaseContext db)
        {
            var cards = db.Cards.AsQueryable();
            var last = db.Database.IsSqlite()
                ? (ulong?)await cards.Where(x => (long)x.Character > (long)CustomCharacters.IdStart).MaxAsync(x => (long?)x.Character)
                : await cards.Where(x => x.Character > CustomCharacters.IdStart).MaxAsync(x => (ulong?)x.Character);
            return (last ?? CustomCharacters.IdStart) + 1;
        }

        public static Task<CharacterRequest> FindAsync(Database.DatabaseContext db, ulong requestId)
            => db.CharacterRequests.AsQueryable().AsNoTracking().FirstOrDefaultAsync(x => x.Id == requestId);

        // the oldest first, so the staff answer them in order; SQLite cannot sort by ulong, so the database sorts by date
        public static async Task<List<CharacterRequest>> ListPendingAsync(Database.DatabaseContext db, int limit = MaxListed)
            => (await db.CharacterRequests.AsQueryable().AsNoTracking().Where(x => x.Status == CharacterRequestStatus.Pending)
                .OrderBy(x => x.CreatedAt).Take(Math.Clamp(limit, 1, MaxListed)).ToListAsync()).OrderBy(x => x.Id).ToList();

        // the newest first, waiting and closed
        public static async Task<List<CharacterRequest>> ListAsync(Database.DatabaseContext db, ulong? userId, CharacterRequestStatus? status, int limit = MaxListed)
        {
            var query = db.CharacterRequests.AsQueryable().AsNoTracking();
            if (userId != null)
                query = query.Where(x => x.UserId == userId);
            if (status != null)
                query = query.Where(x => x.Status == status);
            return (await query.OrderByDescending(x => x.CreatedAt).Take(Math.Clamp(limit, 1, MaxListed)).ToListAsync()).OrderByDescending(x => x.Id).ToList();
        }

        public enum RunOutcome
        {
            Done,
            QueueFull,
            TimedOut,
        }

        // runs the change in the player's queue; a command already running in that queue (the player's own) runs it in place
        public static async Task<RunOutcome> RunAsPlayerAsync(IExecutor executor, string name, ulong playerId, Func<Task> action, ulong runningFor = 0)
        {
            if (playerId == runningFor)
            {
                await action();
                return RunOutcome.Done;
            }

            var exe = new Executable(name, action, playerId);
            if (!await executor.TryAdd(exe, TimeSpan.FromSeconds(1)))
                return RunOutcome.QueueFull;

            return await exe.WaitAsync(Executable.ApiMaxWait) ? RunOutcome.Done : RunOutcome.TimedOut;
        }

        public static string Describe(CharacterRequest request)
        {
            var what = request.CharacterId == 0
                ? $"nowa postać **{request.Name}** ({request.Title}) [opis]({request.Link})"
                : CustomCharacters.IsCustom(request.CharacterId)
                    ? $"**{request.Name}** ({request.Title}) {request.CharacterId}"
                    : $"**{request.Name}** ({request.Title}) [{request.CharacterId}]({CharacterUrl(request.CharacterId)})";
            return $"#{request.Id} {what}";
        }

        public static string StatusText(CharacterRequestStatus status) => status switch
        {
            CharacterRequestStatus.Pending => "czeka",
            CharacterRequestStatus.Accepted => "przyjęte",
            CharacterRequestStatus.Rejected => "odrzucone",
            _ => "wycofane",
        };

        public static string ErrorText(RequestError error) => error switch
        {
            RequestError.NoProfile => "Ten gracz nie ma profilu w grze.",
            RequestError.NoWand => $"Do zgłoszenia potrzebna jest {Wand.Name()}.",
            RequestError.NoRoom => "Nie masz już miejsca na kolejną kartę.",
            RequestError.NotFound => "Nie ma takiego zgłoszenia.",
            RequestError.NotPending => "To zgłoszenie jest już zamknięte.",
            RequestError.NotYours => "To nie jest Twoje zgłoszenie.",
            RequestError.BadName => $"Podaj imię i nazwisko postaci (najwyżej {NameMaxLength} znaków).",
            RequestError.BadTitle => $"Podaj tytuł (najwyżej {TitleMaxLength} znaków).",
            RequestError.BadLink => $"Podaj link http(s) do informacji o postaci (najwyżej {LinkMaxLength} znaków).",
            RequestError.BadCharacter => $"Własne id można podać tylko przy zgłoszeniu nowej postaci i tylko dla wymyślonej postaci (id powyżej {CustomCharacters.IdStart}).",
            RequestError.CharacterNotFound => "Nie ma takiej postaci.",
            RequestError.ShindenUnavailable => "Shinden nie odpowiada, spróbuj później.",
            _ => "Coś poszło nie tak.",
        };

        public static Embed DecisionEmbed(CharacterRequest request, Card card)
        {
            var text = request.Status == CharacterRequestStatus.Accepted
                ? $"Twoje zgłoszenie {Describe(request)} zostało przyjęte, otrzymujesz {card?.GetString(false, false, true) ?? $"kartę {request.CardId}"}."
                : $"Twoje zgłoszenie {Describe(request)} zostało odrzucone, {Wand.Name()} wraca do Ciebie."
                    + (request.Reason != null ? $"\nPowód: {request.Reason}" : "");
            return text.ToEmbedMessage(request.Status == CharacterRequestStatus.Accepted ? EMType.Success : EMType.Info).Build();
        }

        public static async Task NotifyAsync(Discord.WebSocket.DiscordSocketClient client, CharacterRequest request, Card card)
            => await CardOffers.NotifyAsync(await CardOffers.ResolveUserAsync(client, request.UserId), DecisionEmbed(request, card));

        public static string CharacterUrl(ulong characterId) => Url.GetCharacterURL(characterId);

        private static string TitleOf(ICharacterInfo info) => info?.Relations?.OrderBy(x => x.Id)?.FirstOrDefault()?.Title ?? "????";

        private static async Task<(string Name, string Title)?> FindCustomAsync(Database.DatabaseContext db, ulong characterId)
        {
            var existing = await db.Cards.AsQueryable().AsNoTracking().Where(x => x.Character == characterId)
                .Select(x => new { x.Name, x.Title }).FirstOrDefaultAsync();
            return existing == null ? null : (existing.Name, existing.Title);
        }

        private static string Cut(string text, int length) => text == null || text.Length <= length ? text : text[..length];
    }
}
