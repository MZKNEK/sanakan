#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Session.Models;
using Sanakan.Services.Time;

namespace Sanakan.Services.PocketWaifu
{
    // card offers kept in the database; the cards are checked when an offer is read or accepted, not when they change
    public static class CardOffers
    {
        public const int MaxOpenSent = 20;
        public const int MaxCards = 50;
        public const int MaxTagLength = 100;
        public static readonly TimeSpan Lifetime = TimeSpan.FromDays(14);

        public enum OfferState { Open, Invalid, Expired, Accepted, Declined, Cancelled }

        // Gone and Moved make the offer invalid, Blocked only stops accepting it until the card can be given again
        public enum CardProblem { None, Blocked, Gone, Moved }

        public enum OfferError
        {
            None, NotFound, Self, NoProfile, Blacklisted, NoCards, TooManyCards, TooManyOffers, BadTag,
            WrongCards, Closed, Expired, NotYourTurn, Invalid, Blocked, NoRoom, Changed, Refused,
        }

        public sealed class OfferCard
        {
            public ulong CardId { get; init; }
            public ulong FromUserId { get; init; }
            // null when the card no longer exists
            public Card Card { get; init; }
            public CardProblem Problem { get; init; }
        }

        public sealed class OfferView
        {
            public CardOffer Offer { get; init; }
            public OfferState State { get; init; }
            public DateTime ExpiresAt => Offer.UpdatedAt + Lifetime;
            public List<OfferCard> Cards { get; init; }

            public IEnumerable<OfferCard> From(ulong userId) => Cards.Where(x => x.FromUserId == userId);
            public ulong Other(ulong userId) => Offer.User1Id == userId ? Offer.User2Id : Offer.User1Id;
        }

        public sealed class Result
        {
            public OfferError Error { get; init; }
            public CardOffer Offer { get; init; }
            // set when the cards were wrong: the editor's missing cards, the partner's missing cards and cards that can never be exchanged
            public List<ulong> NotMine { get; init; } = new List<ulong>();
            public List<ulong> NotTheirs { get; init; } = new List<ulong>();
            public List<ulong> Untradable { get; init; } = new List<ulong>();
            // cards that cannot be given at the moment (deck, cage, expedition...): a warning when saving, the reason when accepting
            public List<ulong> BlockedNow { get; init; } = new List<ulong>();
            // which player has no room for the received cards
            public List<ulong> NoRoom { get; init; } = new List<ulong>();
            public string Message { get; init; }

            public bool Ok => Error == OfferError.None;
            public Result WithOffer(CardOffer offer) => new Result
            {
                Error = Error, Offer = offer, NotMine = NotMine, NotTheirs = NotTheirs, Untradable = Untradable,
                BlockedNow = BlockedNow, NoRoom = NoRoom, Message = Message,
            };
            public static Result Fail(OfferError error, string message = null) => new Result { Error = error, Message = message };
        }

        public static bool IsExpired(CardOffer offer, DateTime now) => offer.UpdatedAt + Lifetime <= now;

        // what no waiting can change; the rest of IsDisallowedToExchange passes with time or the owner's action
        // (an untradable card can be freed with wyzwól)
        public static bool NeverTradable(Card card) => card.Dere == Dere.Yato || (card.FromFigure && card.PAS != PreAssembledFigure.None);

        public static bool ValidTag(string tag) => string.IsNullOrEmpty(tag) || (tag.Length <= MaxTagLength && !tag.Any(char.IsWhiteSpace));

        public static Task<CardOffer> FindAsync(Database.DatabaseContext db, ulong id)
            => db.CardOffers.AsQueryable().Include(x => x.Cards).AsSplitQuery().FirstOrDefaultAsync(x => x.Id == id);

        public static async Task<OfferView> LoadViewAsync(Database.DatabaseContext db, ISystemTime time, ulong id)
        {
            var offer = await db.CardOffers.AsQueryable().AsNoTracking().Include(x => x.Cards).AsSplitQuery().FirstOrDefaultAsync(x => x.Id == id);
            return offer == null ? null : (await ViewAsync(db, time, new[] { offer })).Single();
        }

        // the player's open offers, sent and received, that did not expire; invalid ones are listed so they can be fixed or closed
        public static async Task<List<OfferView>> LoadOpenAsync(Database.DatabaseContext db, ISystemTime time, ulong userId)
        {
            var cutoff = time.Now() - Lifetime;
            var offers = await db.CardOffers.AsQueryable().AsNoTracking().Include(x => x.Cards).AsSplitQuery()
                .Where(x => (x.User1Id == userId || x.User2Id == userId) && x.Status == CardOfferStatus.Open && x.UpdatedAt > cutoff).ToListAsync();
            return (await ViewAsync(db, time, offers)).OrderByDescending(x => x.Offer.UpdatedAt).ToList();
        }

        public static async Task<List<OfferView>> ViewAsync(Database.DatabaseContext db, ISystemTime time, IReadOnlyCollection<CardOffer> offers)
        {
            var cardIds = offers.SelectMany(x => x.Cards).Select(x => x.CardId).Distinct().ToList();
            var cards = cardIds.Count == 0 ? new Dictionary<ulong, Card>()
                : await db.Cards.AsQueryable().AsNoTracking().Include(x => x.Tags).AsSplitQuery().Where(x => cardIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id);
            var userIds = offers.SelectMany(x => new[] { x.User1Id, x.User2Id }).Distinct().ToList();
            var decks = await db.GameDecks.AsQueryable().AsNoTracking().Where(x => userIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id);

            var now = time.Now();
            return offers.Select(offer =>
            {
                var list = offer.Cards.OrderBy(x => x.CardId).Select(x =>
                {
                    var card = cards.GetValueOrDefault(x.CardId);
                    var target = decks.GetValueOrDefault(x.FromUserId == offer.User1Id ? offer.User2Id : offer.User1Id);
                    var problem = card == null ? CardProblem.Gone
                        : card.GameDeckId != x.FromUserId ? CardProblem.Moved
                        : target == null || !ExchangeSession.CanGive(card, target, time) ? CardProblem.Blocked
                        : CardProblem.None;
                    return new OfferCard { CardId = x.CardId, FromUserId = x.FromUserId, Card = card, Problem = problem };
                }).ToList();

                var state = offer.Status switch
                {
                    CardOfferStatus.Accepted => OfferState.Accepted,
                    CardOfferStatus.Declined => OfferState.Declined,
                    CardOfferStatus.Cancelled => OfferState.Cancelled,
                    _ => IsExpired(offer, now) ? OfferState.Expired
                        : list.Any(x => x.Problem == CardProblem.Gone || x.Problem == CardProblem.Moved) ? OfferState.Invalid
                        : OfferState.Open,
                };
                return new OfferView { Offer = offer, State = state, Cards = list };
            }).ToList();
        }

        // offers that still count towards the limit: open, not expired and with every card at its owner
        public static Task<int> CountOpenSentAsync(Database.DatabaseContext db, ISystemTime time, ulong userId)
        {
            var cutoff = time.Now() - Lifetime;
            return db.CardOffers.AsQueryable().CountAsync(o => o.User1Id == userId && o.Status == CardOfferStatus.Open && o.UpdatedAt > cutoff
                && o.Cards.All(c => db.Cards.Any(k => k.Id == c.CardId && k.GameDeckId == c.FromUserId)));
        }

        public static async Task<Result> CreateAsync(Database.DatabaseContext db, ISystemTime time, ulong fromId, ulong toId,
            List<ulong> mine, List<ulong> theirs, string tag)
        {
            if (fromId == toId)
                return Result.Fail(OfferError.Self);

            (mine, theirs) = (mine.Distinct().ToList(), theirs.Distinct().ToList());

            var check = await CheckCardsAsync(db, time, fromId, toId, mine, theirs, tag);
            if (!check.Ok)
                return check;

            if (await CountOpenSentAsync(db, time, fromId) >= MaxOpenSent)
                return Result.Fail(OfferError.TooManyOffers);

            var now = time.Now();
            var offer = new CardOffer
            {
                User1Id = fromId,
                User2Id = toId,
                AwaitingUserId = toId,
                Status = CardOfferStatus.Open,
                CreatedAt = now,
                UpdatedAt = now,
                User1Tag = string.IsNullOrEmpty(tag) ? null : tag,
            };
            SetCards(offer, fromId, mine, toId, theirs);
            db.CardOffers.Add(offer);
            await db.SaveChangesAsync();
            return new Result { Offer = offer, BlockedNow = check.BlockedNow };
        }

        // mine are the editor's cards; the new content waits for the other player; a null or empty tag keeps the editor's tag
        public static async Task<Result> EditAsync(Database.DatabaseContext db, ISystemTime time, ulong offerId, ulong editorId,
            List<ulong> mine, List<ulong> theirs, string tag)
        {
            var offer = await FindAsync(db, offerId);
            var refused = Refuse(offer, editorId, time.Now());
            if (refused != null)
                return refused;

            var otherId = offer.User1Id == editorId ? offer.User2Id : offer.User1Id;
            (mine, theirs) = (mine.Distinct().ToList(), theirs.Distinct().ToList());
            var check = await CheckCardsAsync(db, time, editorId, otherId, mine, theirs, tag);
            if (!check.Ok)
                return check.WithOffer(offer);

            db.CardOfferRevisions.Add(new CardOfferRevision
            {
                OfferId = offer.Id,
                Revision = offer.Revision,
                AuthorId = AuthorOf(offer),
                CreatedAt = offer.UpdatedAt,
                User1Cards = string.Join(",", offer.Cards.Where(x => x.FromUserId == offer.User1Id).Select(x => x.CardId).OrderBy(x => x)),
                User2Cards = string.Join(",", offer.Cards.Where(x => x.FromUserId == offer.User2Id).Select(x => x.CardId).OrderBy(x => x)),
            });

            // rows are updated in place: removing and adding the same key in one save is not allowed
            var owners = mine.Select(id => (id, editorId)).Concat(theirs.Select(id => (id, otherId))).ToDictionary(x => x.id, x => x.Item2);
            foreach (var row in offer.Cards.ToList())
            {
                if (owners.TryGetValue(row.CardId, out var owner))
                    row.FromUserId = owner;
                else
                {
                    offer.Cards.Remove(row);
                    db.CardOfferCards.Remove(row);
                }
            }
            var kept = offer.Cards.Select(x => x.CardId).ToHashSet();
            SetCards(offer, editorId, mine.Where(x => !kept.Contains(x)).ToList(), otherId, theirs.Where(x => !kept.Contains(x)).ToList());
            offer.AwaitingUserId = otherId;
            offer.UpdatedAt = time.Now();
            offer.Revision++;
            if (!string.IsNullOrEmpty(tag))
            {
                if (offer.User1Id == editorId) offer.User1Tag = tag;
                else offer.User2Tag = tag;
            }

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Result.Fail(OfferError.Changed);
            }
            return new Result { Offer = offer, BlockedNow = check.BlockedNow };
        }

        // only the player's own tag changes: the turn, revision and expiry stay; a null or empty tag removes it
        public static async Task<Result> SetTagAsync(Database.DatabaseContext db, ISystemTime time, ulong offerId, ulong userId, string tag)
        {
            if (!ValidTag(tag))
                return Result.Fail(OfferError.BadTag);

            var offer = await db.CardOffers.AsQueryable().FirstOrDefaultAsync(x => x.Id == offerId);
            var refused = Refuse(offer, userId, time.Now());
            if (refused != null)
                return refused;

            var value = string.IsNullOrEmpty(tag) ? null : tag;
            if (offer.User1Id == userId) offer.User1Tag = value;
            else offer.User2Tag = value;

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Result.Fail(OfferError.Changed);
            }
            return new Result { Offer = offer };
        }

        // the player whose turn it is declines, the other one withdraws the offer
        public static async Task<Result> CloseAsync(Database.DatabaseContext db, ISystemTime time, ulong offerId, ulong userId)
        {
            var offer = await FindAsync(db, offerId);
            if (offer == null || (offer.User1Id != userId && offer.User2Id != userId))
                return Result.Fail(OfferError.NotFound);

            if (offer.Status != CardOfferStatus.Open)
                return Result.Fail(OfferError.Closed);

            offer.Status = offer.AwaitingUserId == userId ? CardOfferStatus.Declined : CardOfferStatus.Cancelled;
            offer.ClosedAt = time.Now();
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Result.Fail(OfferError.Changed);
            }
            return new Result { Offer = offer };
        }

        // what stops the player from accepting the offer as it is now; null when it can be accepted
        public static Result CheckAccept(OfferView view, ulong userId)
        {
            var offer = view?.Offer;
            if (offer == null || (offer.User1Id != userId && offer.User2Id != userId))
                return Result.Fail(OfferError.NotFound);

            switch (view.State)
            {
                case OfferState.Accepted:
                case OfferState.Declined:
                case OfferState.Cancelled:
                    return Result.Fail(OfferError.Closed);
                case OfferState.Expired:
                    return Result.Fail(OfferError.Expired);
                case OfferState.Invalid:
                    return Result.Fail(OfferError.Invalid);
            }

            if (offer.AwaitingUserId != userId)
                return Result.Fail(OfferError.NotYourTurn);

            var blocked = view.Cards.Where(x => x.Problem == CardProblem.Blocked).Select(x => x.CardId).ToList();
            if (blocked.Count > 0)
                return new Result { Error = OfferError.Blocked, BlockedNow = blocked };

            return null;
        }

        // names: the players' names for the exchange history and activities (may be null)
        public static async Task<Result> AcceptAsync(Database.DatabaseContext db, ISystemTime time, TagHelper tags, ulong offerId, ulong userId,
            int revision, string tag, Func<ulong, string> names)
        {
            var view = await LoadViewAsync(db, time, offerId);
            var refused = CheckAccept(view, userId);
            if (refused != null)
                return refused;

            var offer = await FindAsync(db, offerId);
            if (offer.Revision != revision)
                return Result.Fail(OfferError.Changed);

            var noRoom = new List<ulong>();
            foreach (var (id, gives, gets) in new[] { (offer.User1Id, view.From(offer.User1Id).Count(), view.From(offer.User2Id).Count()),
                (offer.User2Id, view.From(offer.User2Id).Count(), view.From(offer.User1Id).Count()) })
            {
                var max = await db.GameDecks.AsQueryable().Where(x => x.Id == id).Select(x => x.MaxNumberOfCards).FirstOrDefaultAsync();
                if ((long)await db.CountCardsAsync(id) - gives + gets > max)
                    noRoom.Add(id);
            }
            if (noRoom.Count > 0)
                return new Result { Error = OfferError.NoRoom, NoRoom = noRoom };

            var tag1 = offer.User1Id == userId && !string.IsNullOrEmpty(tag) ? tag : offer.User1Tag;
            var tag2 = offer.User2Id == userId && !string.IsNullOrEmpty(tag) ? tag : offer.User2Tag;
            string error;
            try
            {
                error = await ExchangeSession.FinalizeAsync(db, time, tags,
                    new ExchangeSession.ExchangeSide(offer.User1Id, view.From(offer.User1Id).Select(x => x.CardId).ToList(), tag1, names(offer.User1Id)),
                    new ExchangeSession.ExchangeSide(offer.User2Id, view.From(offer.User2Id).Select(x => x.CardId).ToList(), tag2, names(offer.User2Id)),
                    record =>
                    {
                        record.OfferId = offer.Id;
                        (offer.User1Tag, offer.User2Tag) = (tag1, tag2);
                        offer.Status = CardOfferStatus.Accepted;
                        offer.ClosedAt = time.Now();
                    });
            }
            catch (DbUpdateConcurrencyException)
            {
                return Result.Fail(OfferError.Changed);
            }

            return error == null ? new Result { Offer = offer } : Result.Fail(OfferError.Refused, ExchangeSession.CancelReason(error));
        }

        // every edit passes the turn, so the current content comes from the player the offer does not wait for
        public static ulong AuthorOf(CardOffer offer) => offer.AwaitingUserId == offer.User1Id ? offer.User2Id : offer.User1Id;

        public sealed class OfferVersion
        {
            public int Revision { get; init; }
            public ulong AuthorId { get; init; }
            public DateTime CreatedAt { get; init; }
            public List<OfferCard> Cards { get; init; }

            public IEnumerable<OfferCard> From(ulong userId) => Cards.Where(x => x.FromUserId == userId);
        }

        // the versions saved at each edit, then the current one, oldest first; null when the player is not in the offer
        public static async Task<(CardOffer Offer, List<OfferVersion> Versions)?> LoadHistoryAsync(Database.DatabaseContext db, ISystemTime time, ulong offerId, ulong userId)
        {
            var offer = await db.CardOffers.AsQueryable().AsNoTracking().Include(x => x.Cards).AsSplitQuery().FirstOrDefaultAsync(x => x.Id == offerId);
            if (offer == null || (offer.User1Id != userId && offer.User2Id != userId))
                return null;

            var saved = await db.CardOfferRevisions.AsQueryable().AsNoTracking().Where(x => x.OfferId == offerId).OrderBy(x => x.Revision).ToListAsync();
            IEnumerable<CardOfferCard> Rows(string ids, ulong from) => (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => new CardOfferCard { CardId = ulong.Parse(x), FromUserId = from });

            var versions = saved.Select(x => (Revision: x.Revision, AuthorId: x.AuthorId, CreatedAt: x.CreatedAt, Offer: new CardOffer
            {
                Id = offer.Id, User1Id = offer.User1Id, User2Id = offer.User2Id,
                Cards = Rows(x.User1Cards, offer.User1Id).Concat(Rows(x.User2Cards, offer.User2Id)).ToList(),
            })).Append((Revision: offer.Revision, AuthorId: AuthorOf(offer), CreatedAt: offer.UpdatedAt, Offer: offer)).ToList();

            var views = await ViewAsync(db, time, versions.Select(x => x.Offer).ToList());
            return (offer, versions.Zip(views, (v, view) => new OfferVersion { Revision = v.Revision, AuthorId = v.AuthorId, CreatedAt = v.CreatedAt, Cards = view.Cards }).ToList());
        }

        private static Result Refuse(CardOffer offer, ulong userId, DateTime now)
        {
            if (offer == null || (offer.User1Id != userId && offer.User2Id != userId))
                return Result.Fail(OfferError.NotFound);
            if (offer.Status != CardOfferStatus.Open)
                return Result.Fail(OfferError.Closed);
            if (IsExpired(offer, now))
                return Result.Fail(OfferError.Expired);
            return null;
        }

        private static void SetCards(CardOffer offer, ulong editorId, List<ulong> mine, ulong otherId, List<ulong> theirs)
        {
            foreach (var id in mine)
                offer.Cards.Add(new CardOfferCard { CardId = id, FromUserId = editorId });
            foreach (var id in theirs)
                offer.Cards.Add(new CardOfferCard { CardId = id, FromUserId = otherId });
        }

        private static async Task<Result> CheckCardsAsync(Database.DatabaseContext db, ISystemTime time, ulong editorId, ulong otherId,
            List<ulong> mine, List<ulong> theirs, string tag)
        {
            if (!ValidTag(tag))
                return Result.Fail(OfferError.BadTag);

            if (mine.Count + theirs.Count == 0)
                return Result.Fail(OfferError.NoCards);

            if (mine.Count + theirs.Count > MaxCards)
                return Result.Fail(OfferError.TooManyCards);

            var decks = await db.GameDecks.AsQueryable().AsNoTracking().Include(x => x.User)
                .Where(x => x.Id == editorId || x.Id == otherId).ToDictionaryAsync(x => x.Id);
            if (!decks.TryGetValue(editorId, out var editor) || !decks.TryGetValue(otherId, out var other) || editor.User == null || other.User == null)
                return Result.Fail(OfferError.NoProfile);

            if (editor.User.IsBlacklisted || other.User.IsBlacklisted)
                return Result.Fail(OfferError.Blacklisted);

            var ids = mine.Concat(theirs).ToList();
            var cards = await db.Cards.AsQueryable().AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id);

            var notMine = mine.Where(id => !cards.TryGetValue(id, out var c) || c.GameDeckId != editorId).ToList();
            var notTheirs = theirs.Where(id => !cards.TryGetValue(id, out var c) || c.GameDeckId != otherId).ToList();
            var untradable = ids.Where(id => cards.TryGetValue(id, out var c) && !notMine.Contains(id) && !notTheirs.Contains(id) && NeverTradable(c)).ToList();
            if (notMine.Count > 0 || notTheirs.Count > 0 || untradable.Count > 0)
                return new Result { Error = OfferError.WrongCards, NotMine = notMine, NotTheirs = notTheirs, Untradable = untradable };

            var blocked = mine.Where(id => !ExchangeSession.CanGive(cards[id], other, time))
                .Concat(theirs.Where(id => !ExchangeSession.CanGive(cards[id], editor, time))).ToList();
            return new Result { BlockedNow = blocked };
        }

        public static async Task<IUser> ResolveUserAsync(DiscordSocketClient client, ulong id)
        {
            if (client == null)
                return null;

            var user = (IUser)client.GetUser(id);
            if (user != null)
                return user;

            try
            {
                return await client.Rest.GetUserAsync(id);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // false when the message could not be delivered (closed DMs, unknown user)
        public static async Task<bool> NotifyAsync(IUser user, Embed embed)
        {
            if (user == null)
                return false;

            try
            {
                var dm = await user.CreateDMChannelAsync();
                await dm.SendMessageAsync("", embed: embed);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static string AlterUrl(ulong offerId) => $"https://alter.sanakan.pl/oferty/{offerId}";

        public static Embed WithAlterLink(Embed embed, ulong offerId)
        {
            var url = AlterUrl(offerId);
            var builder = embed.ToEmbedBuilder().AddField("Alter", $"[Otwórz ofertę #{offerId}]({url})");
            if (!string.IsNullOrEmpty(builder.Title))
                builder.WithUrl(url);
            return builder.Build();
        }

        public static string StateText(OfferView view) => view.State switch
        {
            OfferState.Open => $"czeka na <@{view.Offer.AwaitingUserId}>",
            OfferState.Invalid => "nieważna: część kart zniknęła albo zmieniła właściciela",
            OfferState.Expired => "wygasła",
            OfferState.Accepted => "przyjęta",
            OfferState.Declined => "odrzucona",
            _ => "wycofana",
        };

        private static string CardLine(OfferCard card) => card.Problem switch
        {
            CardProblem.Gone => $"❌ ~~{card.CardId}~~ (karta już nie istnieje)",
            CardProblem.Moved => $"❌ ~~{card.CardId}~~ {card.Card.Name} (ma ją już ktoś inny)",
            CardProblem.Blocked => $"⚠️ {card.Card.GetString(false, false, true, hideStats: true)}",
            _ => card.Card.GetString(false, false, true, hideStats: true),
        };

        public static string Side(OfferView view, ulong userId)
        {
            var cards = view.From(userId).ToList();
            var header = $"<@{userId}> daje:";
            if (cards.Count == 0)
                return $"{header}\n*nic*";

            // two full lists of 25 cards would not fit in one embed
            if (cards.Count > 12)
                return $"{header} {Polish.Count(cards.Count, "kartę", "karty", "kart")}\n{string.Join(", ", cards.Select(x => x.Problem == CardProblem.None ? x.CardId.ToString() : $"{x.CardId}{(x.Problem == CardProblem.Blocked ? "⚠️" : "❌")}"))}";

            return $"{header}\n{string.Join("\n", cards.Select(CardLine))}";
        }

        public static Embed BuildEmbed(OfferView view, string title, string prefix, string note = null, bool showCommands = true)
        {
            var offer = view.Offer;
            var description = $"{Side(view, offer.User1Id)}\n\n{Side(view, offer.User2Id)}";
            if (view.Cards.Any(x => x.Problem == CardProblem.Blocked))
                description += "\n\n⚠️ tej karty nie można teraz wymienić (np. jest niewymienialna, w talii, w klatce albo na wyprawie)";
            if (!string.IsNullOrEmpty(note))
                description += $"\n\n{note}";

            var embed = new EmbedBuilder
            {
                Title = title ?? $"📨 Oferta #{offer.Id}",
                Color = view.State switch
                {
                    OfferState.Open => new Color(91, 141, 239),
                    OfferState.Accepted => new Color(59, 165, 93),
                    OfferState.Invalid => new Color(229, 72, 77),
                    _ => new Color(128, 132, 142),
                },
                Description = description.TrimToLength(),
            };
            embed.AddField("Stan", StateText(view));
            if (view.State == OfferState.Open && showCommands)
            {
                embed.AddField("Polecenia", $"`{prefix}oferta przyjmij {offer.Id}` · `{prefix}oferta zmień {offer.Id} twoje jego` · `{prefix}oferta odrzuć {offer.Id}`");
                embed.WithFooter($"Wygasa {view.ExpiresAt:dd.MM.yyyy HH:mm}");
            }
            return embed.Build();
        }

        // one line per offer for the player's list
        public static string ListRow(OfferView view, ulong userId)
        {
            var other = view.Other(userId);
            var direction = view.Offer.User1Id == userId ? $"do <@{other}>" : $"od <@{other}>";
            return $"**[#{view.Offer.Id}]({AlterUrl(view.Offer.Id)})** {direction}: dajesz {view.From(userId).Count()}, dostajesz {view.From(other).Count()} · "
                + (view.State == OfferState.Open && view.Offer.AwaitingUserId == userId ? "**twoja kolej**" : StateText(view));
        }

        // the reason in Polish for Discord
        public static string Describe(Result result, ulong partnerId)
        {
            switch (result.Error)
            {
                case OfferError.NotFound: return "nie znaleziono takiej oferty.";
                case OfferError.Self: return "oferta dla samego siebie?";
                case OfferError.NoProfile: return "jeden z graczy nie posiada profilu!";
                case OfferError.Blacklisted: return "jeden z graczy znajduje się na czarnej liście!";
                case OfferError.NoCards: return "podaj co najmniej jedną kartę.";
                case OfferError.TooManyCards: return $"oferta może mieć najwyżej {MaxCards} kart.";
                case OfferError.TooManyOffers: return $"masz już {MaxOpenSent} otwartych ofert, wycofaj którąś albo poczekaj, aż ktoś odpowie.";
                case OfferError.BadTag: return "oznaczenie nie może zawierać spacji.";
                case OfferError.Closed: return "ta oferta jest już zamknięta.";
                case OfferError.Expired: return "ta oferta wygasła.";
                case OfferError.NotYourTurn: return "teraz druga strona musi odpowiedzieć na ofertę.";
                case OfferError.Invalid: return "oferta jest nieważna: część kart zniknęła albo zmieniła właściciela.";
                case OfferError.Changed: return "oferta zmieniła się w międzyczasie, sprawdź ją jeszcze raz.";
                case OfferError.Refused: return result.Message;
                case OfferError.Blocked: return $"tych kart nie można teraz wymienić (np. są niewymienialne, w talii, w klatce albo na wyprawie): {string.Join(", ", result.BlockedNow)}";
                case OfferError.NoRoom: return string.Join(" ", result.NoRoom.Select(x => $"<@{x}> nie ma miejsca na otrzymywane karty."));
                case OfferError.WrongCards:
                    var problems = new List<string>();
                    if (result.NotMine.Count > 0) problems.Add($"nie masz kart: {string.Join(", ", result.NotMine)}");
                    if (result.NotTheirs.Count > 0) problems.Add($"<@{partnerId}> nie ma kart: {string.Join(", ", result.NotTheirs)}");
                    if (result.Untradable.Count > 0) problems.Add($"tych kart nigdy nie można wymienić (Yato, karty z gotowych figurek): {string.Join(", ", result.Untradable)}");
                    return $"nie można zapisać oferty:\n{string.Join("\n", problems.Select(x => $"• {x}"))}";
                default: return "coś poszło nie tak.";
            }
        }
    }
}
