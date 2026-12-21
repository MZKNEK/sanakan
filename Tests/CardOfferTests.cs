using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Discord;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sanakan.Api.Controllers;
using Sanakan.Api.Models;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Session;
using Sanakan.Services.Session.Models;
using Xunit;
using static Sanakan.Services.PocketWaifu.CardOffers;

namespace Artifacts
{
    // offers wait in the database; their cards are checked when the offer is read or accepted
    public class CardOfferTests : IDisposable
    {
        private const ulong First = 91;
        private const ulong Second = 92;
        private const ulong Third = 93;

        private readonly WaifuCommandHarness _h = new WaifuCommandHarness();

        public void Dispose() => _h.Dispose();

        private Card NewCard(ulong id, Dere dere = Dere.Deredere) => new Card
        {
            Id = id, Character = id, Name = $"postać {id}", Rarity = Rarity.E, Dere = dere, Affection = 10, Health = 100, Attack = 20, Defence = 10,
            MarketValue = 1, IsTradable = true, Tags = new List<Tag>(), CreationDate = _h.Time.Now()
        };

        private async Task SeedAsync(Action<User, User, User> change = null)
        {
            using var db = await _h.CreateAsync();
            var first = new User().Default(First, _h.Time.Now());
            var second = new User().Default(Second, _h.Time.Now());
            var third = new User().Default(Third, _h.Time.Now());
            first.GameDeck.Tags.Add(new Tag { Name = "konie", GameDeck = first.GameDeck });
            second.GameDeck.Tags.Add(new Tag { Name = "nowe", GameDeck = second.GameDeck });
            foreach (var id in new ulong[] { 101, 102, 103, 104 })
                first.GameDeck.Cards.Add(NewCard(id));
            foreach (var id in new ulong[] { 201, 202, 203 })
                second.GameDeck.Cards.Add(NewCard(id));
            third.GameDeck.Cards.Add(NewCard(301));
            change?.Invoke(first, second, third);
            db.Users.AddRange(first, second, third);
            await db.SaveChangesAsync();
        }

        private static Card Card(User user, ulong id) => user.GameDeck.Cards.Single(x => x.Id == id);

        private async Task<Result> CreateAsync(ulong from, ulong to, ulong[] mine, ulong[] theirs, string tag = null)
        {
            using var db = _h.Open();
            return await CardOffers.CreateAsync(db, _h.Time, from, to, mine.ToList(), theirs.ToList(), tag);
        }

        private async Task<Result> EditAsync(ulong id, ulong editor, ulong[] mine, ulong[] theirs, string tag = null)
        {
            using var db = _h.Open();
            return await CardOffers.EditAsync(db, _h.Time, id, editor, mine.ToList(), theirs.ToList(), tag);
        }

        private async Task<Result> AcceptAsync(ulong id, ulong user, int? revision = null, string tag = null)
        {
            using var db = _h.Open();
            var current = revision ?? (await db.CardOffers.AsNoTracking().SingleAsync(x => x.Id == id)).Revision;
            return await CardOffers.AcceptAsync(db, _h.Time, _h.Tags, id, user, current, tag, x => $"gracz{x}");
        }

        private async Task<OfferView> ViewAsync(ulong id)
        {
            using var db = _h.Open();
            return await LoadViewAsync(db, _h.Time, id);
        }

        private async Task MoveCardAsync(ulong card, ulong to)
        {
            using var db = _h.Open();
            (await db.Cards.SingleAsync(x => x.Id == card)).GameDeckId = to;
            await db.SaveChangesAsync();
        }

        [Fact]
        public async Task Create_WaitsForThePartner_WithBothSides()
        {
            await SeedAsync();

            var result = await CreateAsync(First, Second, new ulong[] { 101, 102, 101 }, new ulong[] { 201 }, "konie");

            Assert.True(result.Ok);
            var view = await ViewAsync(result.Offer.Id);
            Assert.Equal(OfferState.Open, view.State);
            Assert.Equal(Second, view.Offer.AwaitingUserId);
            Assert.Equal("konie", view.Offer.User1Tag);
            Assert.Equal(new ulong[] { 101, 102 }, view.From(First).Select(x => x.CardId));
            Assert.Equal(new ulong[] { 201 }, view.From(Second).Select(x => x.CardId));
            Assert.Equal(_h.Time.Now().AddDays(14), view.ExpiresAt);
        }

        [Fact]
        public async Task Create_ListsWrongCards_AndSavesNothing()
        {
            await SeedAsync((first, second, _) => (Card(first, 103).Dere, Card(second, 202).Dere) = (Dere.Yato, Dere.Yato));

            var result = await CreateAsync(First, Second, new ulong[] { 101, 103, 201, 999 }, new ulong[] { 202, 101 });

            Assert.Equal(OfferError.WrongCards, result.Error);
            Assert.Equal(new ulong[] { 201, 999 }, result.NotMine);
            Assert.Equal(new ulong[] { 101 }, result.NotTheirs);
            Assert.Equal(new ulong[] { 103, 202 }, result.Untradable);
            using var db = _h.Open();
            Assert.Empty(db.CardOffers);
        }

        [Fact]
        public async Task Create_AllowsCardsBlockedForNow_WithAWarning()
        {
            // an untradable card can be freed with wyzwól, so it only blocks accepting
            await SeedAsync((first, second, _) => (Card(first, 101).Active, Card(second, 201).InCage, Card(second, 202).IsTradable) = (true, true, false));

            var result = await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[] { 201, 202 });

            Assert.True(result.Ok);
            Assert.Equal(new ulong[] { 101, 201, 202 }, result.BlockedNow);
            var view = await ViewAsync(result.Offer.Id);
            Assert.Equal(OfferState.Open, view.State);
            Assert.All(view.Cards, x => Assert.Equal(CardProblem.Blocked, x.Problem));
        }

        [Theory]
        [InlineData(First, OfferError.Self)]
        [InlineData(999ul, OfferError.NoProfile)]
        public async Task Create_RefusesBadPartners(ulong partner, OfferError expected)
        {
            await SeedAsync();

            Assert.Equal(expected, (await CreateAsync(First, partner, new ulong[] { 101 }, new ulong[0])).Error);
        }

        [Fact]
        public async Task Create_RefusesBlacklistedPlayers_EmptyOffers_TooManyCardsAndBadTags()
        {
            await SeedAsync((_, second, _) => second.IsBlacklisted = true);

            Assert.Equal(OfferError.Blacklisted, (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[0])).Error);
            Assert.Equal(OfferError.NoCards, (await CreateAsync(First, Third, new ulong[0], new ulong[0])).Error);
            var many = Enumerable.Range(1000, MaxCards + 1).Select(x => (ulong)x).ToArray();
            Assert.Equal(OfferError.TooManyCards, (await CreateAsync(First, Third, many, new ulong[0])).Error);
            Assert.Equal(OfferError.BadTag, (await CreateAsync(First, Third, new ulong[] { 101 }, new ulong[0], "ko nie")).Error);
        }

        [Fact]
        public async Task Create_CountsOnlyLiveOffers_TowardsTheLimit()
        {
            await SeedAsync();
            for (var i = 0; i < MaxOpenSent; i++)
                Assert.True((await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[0])).Ok);

            Assert.Equal(OfferError.TooManyOffers, (await CreateAsync(First, Third, new ulong[] { 102 }, new ulong[0])).Error);
            // offers received and expired or invalid ones do not count
            Assert.True((await CreateAsync(Second, First, new ulong[] { 201 }, new ulong[0])).Ok);
            await MoveCardAsync(101, Third);
            Assert.True((await CreateAsync(First, Third, new ulong[] { 102 }, new ulong[0])).Ok);
        }

        [Fact]
        public async Task Edit_PassesTheTurn_AndReplacesTheCards()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101, 102 }, new ulong[] { 201 }, "konie")).Offer;

            var result = await EditAsync(offer.Id, Second, new ulong[] { 201, 202 }, new ulong[] { 102, 103 }, "nowe");

            Assert.True(result.Ok);
            var view = await ViewAsync(offer.Id);
            Assert.Equal(First, view.Offer.AwaitingUserId);
            Assert.Equal(1, view.Offer.Revision);
            Assert.Equal(new ulong[] { 102, 103 }, view.From(First).Select(x => x.CardId));
            Assert.Equal(new ulong[] { 201, 202 }, view.From(Second).Select(x => x.CardId));
            Assert.Equal(("konie", "nowe"), (view.Offer.User1Tag, view.Offer.User2Tag));

            // the maker edits again: the turn goes back, the tag stays when none is given
            Assert.True((await EditAsync(offer.Id, First, new ulong[] { 104 }, new ulong[] { 203 })).Ok);
            view = await ViewAsync(offer.Id);
            Assert.Equal((Second, 2, "konie"), (view.Offer.AwaitingUserId, view.Offer.Revision, view.Offer.User1Tag));
            Assert.Equal(new ulong[] { 104, 203 }, view.Cards.Select(x => x.CardId));
        }

        [Fact]
        public async Task Edit_CanListACardThatChangedOwnerUnderTheNewOwner()
        {
            await SeedAsync();
            var offer = (await CreateAsync(Third, First, new ulong[] { 301 }, new ulong[] { 101 })).Offer;
            await MoveCardAsync(101, Third);
            Assert.Equal(OfferState.Invalid, (await ViewAsync(offer.Id)).State);

            Assert.True((await EditAsync(offer.Id, Third, new ulong[] { 101 }, new ulong[] { 102 })).Ok);

            var view = await ViewAsync(offer.Id);
            Assert.Equal(OfferState.Open, view.State);
            Assert.Equal(Third, Assert.Single(view.From(Third)).Card.GameDeckId);
        }

        [Fact]
        public async Task Edit_IsRefusedForStrangers_ClosedAndExpiredOffers()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[0])).Offer;

            Assert.Equal(OfferError.NotFound, (await EditAsync(offer.Id, Third, new ulong[] { 301 }, new ulong[0])).Error);
            var wrong = await EditAsync(offer.Id, Second, new ulong[] { 101 }, new ulong[0]);
            Assert.Equal((OfferError.WrongCards, offer.Id), (wrong.Error, wrong.Offer.Id));

            _h.Time.Value = _h.Time.Value.AddDays(14);
            Assert.Equal(OfferError.Expired, (await EditAsync(offer.Id, Second, new ulong[] { 201 }, new ulong[0])).Error);
            Assert.Equal(OfferState.Expired, (await ViewAsync(offer.Id)).State);

            using (var db = _h.Open())
                Assert.True((await CloseAsync(db, _h.Time, offer.Id, First)).Ok);
            Assert.Equal(OfferError.Closed, (await EditAsync(offer.Id, Second, new ulong[] { 201 }, new ulong[0])).Error);
        }

        [Fact]
        public async Task SetTag_ChangesOnlyTheOwnTag_AndTheAcceptUsesIt()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[] { 201 }, "konie")).Offer;
            _h.Time.Value = _h.Time.Value.AddDays(1);

            using (var db = _h.Open())
                Assert.True((await SetTagAsync(db, _h.Time, offer.Id, Second, "nowe")).Ok);
            var view = await ViewAsync(offer.Id);
            Assert.Equal(("konie", "nowe", Second, 0, offer.UpdatedAt), (view.Offer.User1Tag, view.Offer.User2Tag, view.Offer.AwaitingUserId, view.Offer.Revision, view.Offer.UpdatedAt));

            using (var db = _h.Open())
                Assert.True((await SetTagAsync(db, _h.Time, offer.Id, First, "")).Ok);
            Assert.Null((await ViewAsync(offer.Id)).Offer.User1Tag);

            using (var db = _h.Open())
            {
                Assert.Equal(OfferError.BadTag, (await SetTagAsync(db, _h.Time, offer.Id, Second, "no we")).Error);
                Assert.Equal(OfferError.NotFound, (await SetTagAsync(db, _h.Time, offer.Id, Third, "nowe")).Error);
            }

            Assert.True((await AcceptAsync(offer.Id, Second)).Ok);
            using (var db = _h.Open())
            {
                var cards = await db.Cards.Include(x => x.Tags).AsNoTracking().ToDictionaryAsync(x => x.Id);
                Assert.Equal("nowe", Assert.Single(cards[101].Tags).Name);
                Assert.Empty(cards[201].Tags);
                Assert.Equal(OfferError.Closed, (await SetTagAsync(db, _h.Time, offer.Id, Second, "nowe")).Error);
            }
        }

        [Fact]
        public async Task SetTag_IsRefusedForExpiredOffers()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[0])).Offer;
            _h.Time.Value = _h.Time.Value.AddDays(14);

            using var db = _h.Open();
            Assert.Equal(OfferError.Expired, (await SetTagAsync(db, _h.Time, offer.Id, Second, "nowe")).Error);
        }

        [Fact]
        public async Task Accept_MovesTheCards_TagsThem_AndRecordsTheExchange()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101, 102 }, new ulong[] { 201 }, "konie")).Offer;

            var result = await AcceptAsync(offer.Id, Second, tag: "nowe");

            Assert.True(result.Ok);
            using var db = _h.Open();
            var cards = await db.Cards.Include(x => x.Tags).AsNoTracking().ToDictionaryAsync(x => x.Id);
            Assert.Equal((Second, Second, First), (cards[101].GameDeckId, cards[102].GameDeckId, cards[201].GameDeckId));
            Assert.Equal("konie", Assert.Single(cards[201].Tags).Name);
            Assert.All(new[] { cards[101], cards[102] }, x => Assert.Equal("nowe", Assert.Single(x.Tags).Name));

            var stored = await db.CardOffers.AsNoTracking().SingleAsync();
            Assert.Equal((CardOfferStatus.Accepted, _h.Time.Now()), (stored.Status, stored.ClosedAt));

            var exchange = await db.CardExchanges.Include(x => x.Cards).AsNoTracking().SingleAsync();
            Assert.Equal((First, Second, 2, 1, offer.Id, (ulong?)null), (exchange.User1Id, exchange.User2Id, exchange.User1Gave, exchange.User2Gave, exchange.OfferId, exchange.MessageId));
            Assert.Equal(new[] { (101ul, First, Second), (102ul, First, Second), (201ul, Second, First) },
                exchange.Cards.OrderBy(x => x.CardId).Select(x => (x.CardId, x.FromUserId, x.ToUserId)));
            Assert.Equal(new[] { "gracz91", "gracz92" }, await db.PlayerNames.OrderBy(x => x.Name).Select(x => x.Name).ToListAsync());
        }

        [Fact]
        public async Task Accept_OnlyTheAwaitingPlayer_AndOnlyTheShownRevision()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[] { 201 })).Offer;

            Assert.Equal(OfferError.NotYourTurn, (await AcceptAsync(offer.Id, First)).Error);
            Assert.Equal(OfferError.NotFound, (await AcceptAsync(offer.Id, Third)).Error);

            await EditAsync(offer.Id, First, new ulong[] { 102 }, new ulong[] { 201 });
            Assert.Equal(OfferError.Changed, (await AcceptAsync(offer.Id, Second, revision: 0)).Error);
            Assert.True((await AcceptAsync(offer.Id, Second, revision: 1)).Ok);
            Assert.Equal(OfferError.Closed, (await AcceptAsync(offer.Id, Second, revision: 1)).Error);
        }

        [Fact]
        public async Task Accept_WithABlockedCard_LeavesTheOfferOpen()
        {
            await SeedAsync((first, _, _) => Card(first, 101).Active = true);
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[] { 201 })).Offer;

            var result = await AcceptAsync(offer.Id, Second);

            Assert.Equal(OfferError.Blocked, result.Error);
            Assert.Equal(new ulong[] { 101 }, result.BlockedNow);
            Assert.Equal(OfferState.Open, (await ViewAsync(offer.Id)).State);
            using var db = _h.Open();
            Assert.Empty(db.CardExchanges);
        }

        [Fact]
        public async Task Accept_ChecksRoomForTheReceivedCards()
        {
            await SeedAsync((_, second, _) => second.GameDeck.MaxNumberOfCards = 3);
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[0])).Offer;

            var result = await AcceptAsync(offer.Id, Second);

            Assert.Equal(OfferError.NoRoom, result.Error);
            Assert.Equal(new[] { Second }, result.NoRoom);
        }

        [Fact]
        public async Task OtherOffersWithTheSameCard_BecomeInvalid_OnceItLeaves()
        {
            await SeedAsync();
            var taken = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[0])).Offer;
            var other = (await CreateAsync(First, Third, new ulong[] { 101 }, new ulong[] { 301 })).Offer;

            Assert.True((await AcceptAsync(taken.Id, Second)).Ok);

            Assert.Equal(OfferState.Invalid, (await ViewAsync(other.Id)).State);
            Assert.Equal(CardProblem.Moved, (await ViewAsync(other.Id)).Cards.Single(x => x.CardId == 101).Problem);
            Assert.Equal(OfferError.Invalid, (await AcceptAsync(other.Id, Third)).Error);
        }

        [Fact]
        public async Task DestroyedCard_MakesTheOfferInvalid()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[] { 201 })).Offer;
            using (var db = _h.Open())
            {
                db.Cards.Remove(await db.Cards.SingleAsync(x => x.Id == 201));
                await db.SaveChangesAsync();
            }

            var view = await ViewAsync(offer.Id);

            Assert.Equal(OfferState.Invalid, view.State);
            Assert.Equal(CardProblem.Gone, view.Cards.Single(x => x.CardId == 201).Problem);
        }

        [Fact]
        public async Task Close_ByTheAwaitingPlayerDeclines_ByTheOtherCancels()
        {
            await SeedAsync();
            var declined = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[0])).Offer;
            var cancelled = (await CreateAsync(First, Second, new ulong[] { 102 }, new ulong[0])).Offer;

            using var db = _h.Open();
            Assert.Equal(CardOfferStatus.Declined, (await CloseAsync(db, _h.Time, declined.Id, Second)).Offer.Status);
            Assert.Equal(CardOfferStatus.Cancelled, (await CloseAsync(db, _h.Time, cancelled.Id, First)).Offer.Status);
            Assert.Equal(OfferError.NotFound, (await CloseAsync(db, _h.Time, cancelled.Id, Third)).Error);
            Assert.Equal(OfferError.Closed, (await CloseAsync(db, _h.Time, cancelled.Id, Second)).Error);
        }

        [Fact]
        public async Task OpenList_HasSentAndReceived_WithoutClosedOrExpired()
        {
            await SeedAsync();
            var sent = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[0])).Offer;
            _h.Time.Value = _h.Time.Value.AddDays(1);
            var received = (await CreateAsync(Third, First, new ulong[] { 301 }, new ulong[0])).Offer;
            var closed = (await CreateAsync(First, Third, new ulong[] { 102 }, new ulong[0])).Offer;
            using (var db = _h.Open())
                await CloseAsync(db, _h.Time, closed.Id, First);

            using (var db = _h.Open())
            {
                var list = await LoadOpenAsync(db, _h.Time, First);
                Assert.Equal(new[] { received.Id, sent.Id }, list.Select(x => x.Offer.Id));
                Assert.Contains("twoja kolej", ListRow(list[0], First));
                Assert.StartsWith($"**[#{received.Id}](https://alter.sanakan.pl/oferty/{received.Id})** od <@{Third}>", ListRow(list[0], First));
                Assert.Contains($"czeka na <@{Second}>", ListRow(list[1], First));
            }

            _h.Time.Value = _h.Time.Value.AddDays(13).AddMinutes(1);
            using (var db = _h.Open())
                Assert.Equal(new[] { received.Id }, (await LoadOpenAsync(db, _h.Time, First)).Select(x => x.Offer.Id));
        }

        [Fact]
        public void Embed_ListsLongSidesAsIds_AndMarksProblems()
        {
            var offer = new CardOffer { Id = 7, User1Id = First, User2Id = Second, AwaitingUserId = Second, UpdatedAt = _h.Time.Now() };
            var cards = Enumerable.Range(1, 13).Select(i => new OfferCard { CardId = (ulong)i, FromUserId = First, Card = NewCard((ulong)i), Problem = i == 2 ? CardProblem.Blocked : CardProblem.None })
                .Append(new OfferCard { CardId = 500, FromUserId = Second, Problem = CardProblem.Gone }).ToList();
            var view = new OfferView { Offer = offer, State = OfferState.Invalid, Cards = cards };

            var embed = BuildEmbed(view, null, ".");

            Assert.Contains("13 kart", embed.Description);
            Assert.Contains("2⚠️", embed.Description);
            Assert.Contains("~~500~~", embed.Description);
            Assert.Equal("📨 Oferta #7", embed.Title);
            Assert.DoesNotContain(embed.Fields, x => x.Name == "Polecenia");
        }

        [Fact]
        public void AlterLink_IsAddedToTheDm_KeepingTheRestOfTheEmbed()
        {
            var offer = new CardOffer { Id = 28, User1Id = First, User2Id = Second, AwaitingUserId = Second, UpdatedAt = _h.Time.Now() };
            var view = new OfferView { Offer = offer, State = OfferState.Open, Cards = new List<OfferCard> { new OfferCard { CardId = 1, FromUserId = First, Card = NewCard(1) } } };
            var original = BuildEmbed(view, "📨 Nowa oferta #28 od gracz", ".");

            var linked = WithAlterLink(original, 28);

            Assert.Equal(("📨 Nowa oferta #28 od gracz", original.Description, "https://alter.sanakan.pl/oferty/28", original.Footer?.Text), (linked.Title, linked.Description, linked.Url, linked.Footer?.Text));
            Assert.Equal(new[] { "Stan", "Polecenia", "Alter" }, linked.Fields.Select(x => x.Name));
            Assert.Equal("[Otwórz ofertę #28](https://alter.sanakan.pl/oferty/28)", linked.Fields.Last().Value);

            var untitled = WithAlterLink("gracz odrzuca Twoją ofertę #28.".ToEmbedMessage(EMType.Info).Build(), 28);
            Assert.Null(untitled.Url);
            Assert.Equal("[Otwórz ofertę #28](https://alter.sanakan.pl/oferty/28)", Assert.Single(untitled.Fields).Value);
        }

        // history

        [Fact]
        public async Task History_KeepsEveryVersionMadeByThePlayers()
        {
            await SeedAsync();
            var start = _h.Time.Now();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[] { 201 })).Offer;
            _h.Time.Value = start.AddHours(1);
            await EditAsync(offer.Id, Second, new ulong[] { 201, 202 }, new ulong[] { 101 });
            _h.Time.Value = start.AddHours(2);
            await EditAsync(offer.Id, First, new ulong[] { 101, 102 }, new ulong[] { 202 });

            // a refused edit, a tag change and accepting add no version
            Assert.False((await EditAsync(offer.Id, Second, new ulong[] { 999 }, new ulong[] { 101 })).Ok);
            using (var db = _h.Open())
                Assert.True((await SetTagAsync(db, _h.Time, offer.Id, First, "konie")).Ok);
            Assert.True((await AcceptAsync(offer.Id, Second)).Ok);

            var history = Value<List<CardOfferVersion>>(await Api(First).GetOfferHistoryAsync(offer.Id));
            Assert.Equal(new[] { 0, 1, 2 }, history.Select(x => x.Revision));
            Assert.Equal(new[] { First.ToString(), Second.ToString(), First.ToString() }, history.Select(x => x.AuthorId));
            Assert.Equal(new[] { true, false, true }, history.Select(x => x.ByYou));
            Assert.Equal(new[] { start, start.AddHours(1), start.AddHours(2) }, history.Select(x => x.CreatedAt));
            Assert.Equal(new[] { "101", "101", "101,102" }, history.Select(x => string.Join(",", x.Give.Select(c => c.Id))));
            Assert.Equal(new[] { "201", "201,202", "202" }, history.Select(x => string.Join(",", x.Take.Select(c => c.Id))));
            Assert.Equal("postać 202", history[1].Take[1].Name);

            var partner = Value<List<CardOfferVersion>>(await Api(Second).GetOfferHistoryAsync(offer.Id));
            Assert.Equal(new[] { false, true, false }, partner.Select(x => x.ByYou));
            Assert.Equal("201,202", string.Join(",", partner[1].Give.Select(c => c.Id)));

            Assert.Equal(404, (await Api(Third).GetOfferHistoryAsync(offer.Id)).StatusOf());
            Assert.Equal(404, (await Api(First).GetOfferHistoryAsync(9999)).StatusOf());
        }

        // Discord commands

        private static List<ISession> Sessions(SessionManager sessions)
            => (List<ISession>)typeof(SessionManager).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sessions);

        [Fact]
        public async Task Command_CreatesTheOffer()
        {
            await SeedAsync();

            var reply = await _h.RunAsync(First, m => m.CreateCardOfferAsync(SocketTestObjects.User(Second), "101,102", "201", "konie"));

            Assert.Contains($"<@{First}> daje:", reply);
            Assert.Contains("postać 201", reply);
            using var db = _h.Open();
            var offer = await db.CardOffers.Include(x => x.Cards).SingleAsync();
            Assert.Equal((First, Second, "konie", 3), (offer.User1Id, offer.User2Id, offer.User1Tag, offer.Cards.Count));
        }

        [Theory]
        [InlineData("101", "201", "202", "oddzielone przecinkami")]
        [InlineData("101", "x", "", "oddzielone przecinkami")]
        [InlineData("-", "-", "", "co najmniej jedną kartę")]
        [InlineData("201", "-", "", "nie masz kart: 201")]
        public async Task Command_RefusesBadArguments(string offered, string wanted, string tag, string expected)
        {
            await SeedAsync();

            var reply = await _h.RunAsync(First, m => m.CreateCardOfferAsync(SocketTestObjects.User(Second), offered, wanted, tag));

            Assert.Contains(expected, reply);
            using var db = _h.Open();
            Assert.Empty(db.CardOffers);
        }

        [Fact]
        public async Task Commands_EditCloseAndShow()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[] { 201 })).Offer;

            var shown = await _h.RunAsync(Third, m => m.ShowCardOfferAsync(offer.Id));
            Assert.Contains("nie znaleziono takiej oferty", shown);

            await _h.RunAsync(Second, m => m.EditCardOfferAsync(offer.Id, "201,202", "101", ""));
            Assert.Equal(First, (await ViewAsync(offer.Id)).Offer.AwaitingUserId);

            shown = await _h.RunAsync(Second, m => m.ShowCardOfferAsync(offer.Id));
            Assert.Contains("postać 202", shown);

            var closed = await _h.RunAsync(Second, m => m.CloseCardOfferAsync(offer.Id));
            Assert.Contains("wycofano ofertę", closed);
            Assert.Equal(OfferState.Cancelled, (await ViewAsync(offer.Id)).State);
        }

        [Fact]
        public async Task AcceptCommand_AsksFirst_AndTheConfirmationMovesTheCards()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[] { 201 })).Offer;
            var sessions = _h.NewSessions();

            var refused = await _h.RunAsync(First, m => m.AcceptCardOfferAsync(offer.Id, ""), sessions: sessions);
            Assert.Contains("druga strona musi odpowiedzieć", refused);
            Assert.Empty(Sessions(sessions));

            await _h.RunAsync(Second, m => m.AcceptCardOfferAsync(offer.Id, "nowe"), sessions: sessions);
            var session = Assert.IsType<AcceptSession>(Assert.Single(Sessions(sessions)));
            var actions = Assert.IsType<AcceptCardOffer>(session.Actions);
            Assert.Equal(("nowe", 0), (actions.Tag, actions.View.Offer.Revision));

            // the edited offer is not accepted by a question shown before the edit
            await EditAsync(offer.Id, First, new ulong[] { 102 }, new ulong[] { 201 });
            var message = new Mock<IUserMessage>();
            actions.Message = message.Object;
            Assert.True(await actions.OnAccept(null));
            using (var db = _h.Open())
            {
                Assert.Equal(Second, (await db.Cards.SingleAsync(x => x.Id == 201)).GameDeckId);
                Assert.Empty(db.CardExchanges);
            }
            Assert.Equal(OfferState.Open, (await ViewAsync(offer.Id)).State);
        }

        [Fact]
        public async Task AcceptConfirmation_MovesTheCards()
        {
            await SeedAsync();
            var offer = (await CreateAsync(First, Second, new ulong[] { 101 }, new ulong[] { 201 })).Offer;
            var actions = new AcceptCardOffer(_h.Config, _h.Time, _h.Tags)
            {
                Message = new Mock<IUserMessage>().Object,
                User = SocketTestObjects.User(Second),
                View = await ViewAsync(offer.Id),
                Tag = "nowe",
            };

            Assert.True(await actions.OnAccept(null));

            using var db = _h.Open();
            var cards = await db.Cards.Include(x => x.Tags).AsNoTracking().ToDictionaryAsync(x => x.Id);
            Assert.Equal((Second, First), (cards[101].GameDeckId, cards[201].GameDeckId));
            Assert.Equal("nowe", Assert.Single(cards[101].Tags).Name);
            Assert.Equal(offer.Id, (await db.CardExchanges.SingleAsync()).OfferId);
        }

        // API

        private sealed class TestController : OfferController
        {
            private readonly WaifuCommandHarness _h;
            public List<(ulong User, string Title, string Description, string Link)> Sent { get; } = new List<(ulong, string, string, string)>();
            public List<(string Title, string Description)> Announced { get; } = new List<(string, string)>();

            public TestController(WaifuCommandHarness h, Waifu waifu, SessionManager sessions)
                : base(h.Config, h.Time, new FakeExecutor { RunImmediately = true }, waifu, h.Tags, sessions) => _h = h;
            protected override DatabaseContext CreateDatabaseContext() => _h.Open();
            protected override string NickOf(ulong id) => id == Third ? null : $"gracz{id}";
            protected override Task NotifyAsync(ulong userId, Embed embed)
            {
                Sent.Add((userId, embed.Title, embed.Description, embed.Fields.SingleOrDefault(x => x.Name == "Alter").Value));
                return Task.CompletedTask;
            }
            protected override Task AnnounceAsync(Embed embed)
            {
                Announced.Add((embed.Title, embed.Description));
                return Task.CompletedTask;
            }
        }

        private TestController Api(ulong user, SessionManager sessions = null)
        {
            var waifu = new Waifu(null, null, null, new ListLogger(), null, null, null, _h.Time, _h.Shinden, _h.Tags, _h.Config);
            var controller = ControllerHarness.Attach(new TestController(_h, waifu, sessions));
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("DiscordId", user.ToString()), new Claim("Player", "waifu_player") }, "test"));
            return controller;
        }

        private static T Value<T>(IActionResult result) => Assert.IsType<T>(Assert.IsType<OkObjectResult>(result).Value);

        [Fact]
        public async Task Api_CreatesEditsListsAndCloses_AndNotifiesTheOtherSide()
        {
            await SeedAsync();
            var maker = Api(First);

            var created = Value<UserCardOffer>(await maker.CreateOfferAsync(new CardOfferRequest { Partner = Second.ToString(), Give = new List<ulong> { 101 }, Take = new List<ulong> { 201 }, Tag = "konie" }));
            Assert.Equal((true, Second.ToString(), false, "konie"), (created.Proposed, created.PartnerId, created.YourTurn, created.Tag));
            Assert.Equal(new ulong[] { 101 }, created.Give.Select(x => x.Id));
            var dm = Assert.Single(maker.Sent);
            Assert.Equal((Second, $"📨 Nowa oferta #{created.Id} od gracz{First}"), (dm.User, dm.Title));
            Assert.Equal($"[Otwórz ofertę #{created.Id}](https://alter.sanakan.pl/oferty/{created.Id})", dm.Link);

            var partner = Api(Second);
            var listed = Assert.Single(Value<List<UserCardOffer>>(await partner.GetOffersAsync()));
            Assert.Equal((created.Id, false, true), (listed.Id, listed.Proposed, listed.YourTurn));
            Assert.Equal(new ulong[] { 201 }, listed.Give.Select(x => x.Id));

            var edited = Value<UserCardOffer>(await partner.EditOfferAsync(created.Id, new CardOfferChange { Give = new List<ulong> { 201, 202 }, Take = new List<ulong> { 101 } }));
            Assert.Equal((1, false), (edited.Revision, edited.YourTurn));
            Assert.Equal((First, $"[Otwórz ofertę #{created.Id}](https://alter.sanakan.pl/oferty/{created.Id})"), (Assert.Single(partner.Sent).User, partner.Sent[0].Link));

            Assert.True(Value<UserCardOffer>(await maker.GetOfferAsync(created.Id)).YourTurn);
            Assert.Equal(404, (await Api(Third).GetOfferAsync(created.Id)).StatusOf());

            var closed = Value<UserCardOffer>(await maker.CloseOfferAsync(created.Id));
            Assert.Equal(OfferState.Declined, closed.State);
            var closedDm = Assert.Single(maker.Sent.Skip(1));
            Assert.Contains("odrzuca Twoją ofertę", closedDm.Description);
            Assert.Contains($"https://alter.sanakan.pl/oferty/{created.Id}", closedDm.Link);
            Assert.Empty(Value<List<UserCardOffer>>(await maker.GetOffersAsync()));
            Assert.Equal(409, (await maker.CloseOfferAsync(created.Id)).StatusOf());
        }

        [Fact]
        public async Task Api_SetsTheOwnTag_WithoutPassingTheTurnOrNotifying()
        {
            await SeedAsync();
            var created = Value<UserCardOffer>(await Api(First).CreateOfferAsync(new CardOfferRequest { Partner = Second.ToString(), Give = new List<ulong> { 101 }, Take = new List<ulong> { 201 } }));

            var partner = Api(Second);
            var tagged = Value<UserCardOffer>(await partner.SetOfferTagAsync(created.Id, new CardOfferTagChange { Tag = "nowe" }));
            Assert.Equal(("nowe", 0, true), (tagged.Tag, tagged.Revision, tagged.YourTurn));
            Assert.Empty(partner.Sent);
            Assert.Null(Value<UserCardOffer>(await Api(First).GetOfferAsync(created.Id)).Tag);

            Assert.Null(Value<UserCardOffer>(await partner.SetOfferTagAsync(created.Id, new CardOfferTagChange())).Tag);

            var bad = Assert.IsType<ObjectResult>(await partner.SetOfferTagAsync(created.Id, new CardOfferTagChange { Tag = "no we" }));
            Assert.Equal(400, bad.StatusCode);
            Assert.Contains("bad_tag", Newtonsoft.Json.JsonConvert.SerializeObject(bad.Value));
            Assert.Equal(400, (await partner.SetOfferTagAsync(created.Id, null)).StatusOf());
            Assert.Equal(404, (await Api(Third).SetOfferTagAsync(created.Id, new CardOfferTagChange { Tag = "x" })).StatusOf());
        }

        [Fact]
        public async Task Api_Accept_MovesTheCards_RecordsTheExchange_NotifiesAndAnnounces()
        {
            await SeedAsync();
            var created = Value<UserCardOffer>(await Api(First).CreateOfferAsync(new CardOfferRequest { Partner = Second.ToString(), Give = new List<ulong> { 101, 102 }, Take = new List<ulong> { 201 }, Tag = "konie" }));

            var partner = Api(Second);
            var accepted = Value<UserCardOffer>(await partner.AcceptOfferAsync(created.Id, new CardOfferAccept { Revision = 0, Tag = "nowe" }));

            Assert.Equal((OfferState.Accepted, false, "nowe"), (accepted.State, accepted.YourTurn, accepted.Tag));
            Assert.All(accepted.Take, x => Assert.Equal(CardProblem.None, x.Problem));
            var dm = Assert.Single(partner.Sent);
            Assert.Equal((First, $"✅ gracz{Second} przyjmuje Twoją ofertę #{created.Id}"), (dm.User, dm.Title));
            Assert.Contains($"https://alter.sanakan.pl/oferty/{created.Id}", dm.Link);
            var announced = Assert.Single(partner.Announced);
            Assert.Equal($"🤝 Oferta #{created.Id} przyjęta, wymiana zakończona", announced.Title);
            Assert.Contains("postać 101", announced.Description);
            Assert.DoesNotContain("❌", announced.Description);

            using var db = _h.Open();
            var cards = await db.Cards.Include(x => x.Tags).AsNoTracking().ToDictionaryAsync(x => x.Id);
            Assert.Equal((Second, Second, First), (cards[101].GameDeckId, cards[102].GameDeckId, cards[201].GameDeckId));
            Assert.Equal("konie", Assert.Single(cards[201].Tags).Name);
            Assert.All(new[] { cards[101], cards[102] }, x => Assert.Equal("nowe", Assert.Single(x.Tags).Name));
            var exchange = await db.CardExchanges.AsNoTracking().SingleAsync();
            Assert.Equal((First, Second, 2, 1, (ulong?)created.Id), (exchange.User1Id, exchange.User2Id, exchange.User1Gave, exchange.User2Gave, exchange.OfferId));
            Assert.Equal(new[] { "gracz91", "gracz92" }, await db.PlayerNames.OrderBy(x => x.Name).Select(x => x.Name).ToListAsync());
        }

        [Fact]
        public async Task Api_Accept_RefusesWithCodes_AndChangesNothing()
        {
            await SeedAsync((first, _, _) => Card(first, 102).Active = true);
            var created = Value<UserCardOffer>(await Api(First).CreateOfferAsync(new CardOfferRequest { Partner = Second.ToString(), Give = new List<ulong> { 101 }, Take = new List<ulong> { 201 } }));
            var blocked = Value<UserCardOffer>(await Api(First).CreateOfferAsync(new CardOfferRequest { Partner = Second.ToString(), Give = new List<ulong> { 102 } }));
            var partner = Api(Second);

            string Code(IActionResult result) => Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, object>>(
                Newtonsoft.Json.JsonConvert.SerializeObject(Assert.IsType<ObjectResult>(result).Value))["code"].ToString();

            Assert.Equal(400, (await partner.AcceptOfferAsync(created.Id, new CardOfferAccept())).StatusOf());
            Assert.Equal("bad_tag", Code(await partner.AcceptOfferAsync(created.Id, new CardOfferAccept { Revision = 0, Tag = "no we" })));
            Assert.Equal("not_your_turn", Code(await Api(First).AcceptOfferAsync(created.Id, new CardOfferAccept { Revision = 0 })));
            Assert.Equal("changed", Code(await partner.AcceptOfferAsync(created.Id, new CardOfferAccept { Revision = 1 })));
            Assert.Equal("not_found", Code(await Api(Third).AcceptOfferAsync(created.Id, new CardOfferAccept { Revision = 0 })));
            Assert.Equal("blocked", Code(await partner.AcceptOfferAsync(blocked.Id, new CardOfferAccept { Revision = 0 })));

            using (var client = new Discord.WebSocket.DiscordSocketClient())
            using (var sessions = new SessionManager(client, new FakeExecutor(), new ListLogger()))
            {
                sessions.Initialize(new EmptyServiceProvider());
                Assert.True(await sessions.TryAddSession(new ExchangeSession(SocketTestObjects.User(Second), SocketTestObjects.User(Third), new FakeConfig(), new FixedTime(), null)));
                Assert.Equal("in_exchange", Code(await Api(Second, sessions).AcceptOfferAsync(created.Id, new CardOfferAccept { Revision = 0 })));
            }

            Assert.Empty(partner.Sent);
            Assert.Empty(partner.Announced);
            using var db = _h.Open();
            Assert.Empty(await db.CardExchanges.ToListAsync());
            Assert.Equal(First, (await db.Cards.SingleAsync(x => x.Id == 101)).GameDeckId);

            Assert.Equal(OfferState.Accepted, Value<UserCardOffer>(await partner.AcceptOfferAsync(created.Id, new CardOfferAccept { Revision = 0 })).State);
            Assert.Equal("closed", Code(await partner.AcceptOfferAsync(created.Id, new CardOfferAccept { Revision = 0 })));
        }

        [Fact]
        public async Task Api_ReportsErrorsWithCodes()
        {
            await SeedAsync();
            var maker = Api(First);

            Assert.Equal(400, (await maker.CreateOfferAsync(new CardOfferRequest { Partner = "x", Give = new List<ulong> { 101 } })).StatusOf());
            var wrong = Assert.IsType<ObjectResult>(await maker.CreateOfferAsync(new CardOfferRequest { Partner = Second.ToString(), Give = new List<ulong> { 201 } }));
            Assert.Equal(400, wrong.StatusCode);
            Assert.Contains("wrong_cards", Newtonsoft.Json.JsonConvert.SerializeObject(wrong.Value));
            var many = Enumerable.Range(1, MaxCards + 1).Select(x => (ulong)x).ToList();
            Assert.Equal(400, (await maker.CreateOfferAsync(new CardOfferRequest { Partner = Second.ToString(), Give = many })).StatusOf());
            Assert.Equal(404, (await maker.EditOfferAsync(12345, new CardOfferChange { Give = new List<ulong> { 101 } })).StatusOf());
            Assert.Empty(maker.Sent);
        }

        [Fact]
        public async Task Api_Matches_FindCardsBothWays_AndRespectAPrivateWishlist()
        {
            await SeedAsync((first, second, _) =>
            {
                first.GameDeck.Wishes = new List<WishlistObject> { new WishlistObject { Type = WishlistObjectType.Character, ObjectId = 201 },
                    new WishlistObject { Type = WishlistObjectType.Card, ObjectId = 203 } };
                second.GameDeck.Wishes = new List<WishlistObject> { new WishlistObject { Type = WishlistObjectType.Character, ObjectId = 102 } };
                Card(second, 203).IsTradable = false;
                Card(second, 201).Tags.Add(second.GameDeck.Tags.Single());
            });

            var matches = Value<CardMatches>(await Api(First).GetMatchesAsync(Second));

            Assert.Equal(new[] { (201ul, true, true, "nowe"), (203ul, false, false, "") },
                matches.ForMe.OrderBy(x => x.Id).Select(x => (x.Id, x.IsTradable, x.CanGiveNow, string.Join(",", x.Tags))));
            Assert.Equal(new ulong[] { 102 }, matches.ForPartner.Select(x => x.Id));
            Assert.False(matches.PartnerWishlistPrivate);

            using (var db = _h.Open())
            {
                (await db.GameDecks.SingleAsync(x => x.Id == Second)).WishlistIsPrivate = true;
                await db.SaveChangesAsync();
            }
            matches = Value<CardMatches>(await Api(First).GetMatchesAsync(Second));
            Assert.True(matches.PartnerWishlistPrivate);
            Assert.Empty(matches.ForPartner);
            Assert.Equal(2, matches.ForMe.Count);

            Assert.Equal(404, (await Api(First).GetMatchesAsync(999)).StatusOf());
            Assert.Equal(400, (await Api(First).GetMatchesAsync(First)).StatusOf());
        }
    }
}
