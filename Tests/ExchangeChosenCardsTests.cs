using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Session;
using Sanakan.Services.Session.Models;
using Xunit;

namespace Artifacts
{
    // wymiana+ checks the cards up front and starts the ordinary exchange session with them already added
    public class ExchangeChosenCardsTests : IDisposable
    {
        private const ulong First = 81;
        private const ulong Second = 82;

        private readonly WaifuCommandHarness _h = new WaifuCommandHarness();

        public void Dispose() => _h.Dispose();

        private Card NewCard(ulong id, Dere dere = Dere.Deredere) => new Card
        {
            Id = id, Character = id, Name = $"postać {id}", Rarity = Rarity.E, Dere = dere, Affection = 10, Health = 100, Attack = 20, Defence = 10,
            MarketValue = 1, IsTradable = true, Tags = new List<Tag>(), CreationDate = _h.Time.Now()
        };

        private async Task SeedAsync(Action<User, User> change = null)
        {
            using var db = await _h.CreateAsync();
            var first = new User().Default(First, _h.Time.Now());
            var second = new User().Default(Second, _h.Time.Now());
            first.GameDeck.Tags.Add(new Tag { Name = "konie", GameDeck = first.GameDeck });
            first.GameDeck.Cards.Add(NewCard(101));
            first.GameDeck.Cards.Add(NewCard(102));
            first.GameDeck.Cards.Last().InCage = true;
            first.GameDeck.Cards.Add(NewCard(103, Dere.Raito));
            first.GameDeck.Cards.Add(NewCard(104));
            second.GameDeck.Cards.Add(NewCard(201));
            second.GameDeck.Cards.Add(NewCard(202, Dere.Yami));
            change?.Invoke(first, second);
            db.Users.AddRange(first, second);
            await db.SaveChangesAsync();
        }

        private async Task<(string Reply, ExchangeSession Session)> ChooseAsync(string offered, string wanted, string tag = "", ulong partner = Second)
        {
            var sessions = _h.NewSessions();
            var reply = await _h.RunAsync(First, m => m.ExchangeChosenCardsAsync(SocketTestObjects.User(partner), offered, wanted, tag), sessions: sessions);
            var list = (List<ISession>)typeof(SessionManager).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sessions);
            return (reply, list.OfType<ExchangeSession>().SingleOrDefault());
        }

        [Theory]
        [InlineData("101,102", new ulong[] { 101, 102 })]
        [InlineData("101 102, 101", new ulong[] { 101, 102 })]
        [InlineData(" - ", new ulong[0])]
        [InlineData("101,abc", null)]
        [InlineData("0", null)]
        [InlineData("-5", null)]
        public void CardList_IsParsed(string text, ulong[] expected)
            => Assert.Equal(expected, ExchangeSession.ParseCardList(text)?.ToArray());

        [Fact]
        public async Task Chosen_StartsTheSessionWithBothSidesFilled()
        {
            await SeedAsync();

            var (_, session) = await ChooseAsync("104,101", "201", "konie");

            Assert.NotNull(session);
            Assert.Equal(new ulong[] { 104, 101 }, session.P1.Cards.Select(x => x.Id));
            Assert.Equal(new ulong[] { 201 }, session.P2.Cards.Select(x => x.Id));
            Assert.Equal(("konie", ""), (session.P1.Tag, session.P2.Tag));
            Assert.False(session.P1.Accepted || session.P2.Accepted);
            Assert.NotNull(session.Message);
        }

        [Fact]
        public async Task Chosen_CanAskForCardsWithoutGivingAny()
        {
            await SeedAsync();

            var (_, session) = await ChooseAsync("-", "201");

            Assert.Empty(session.P1.Cards);
            Assert.Equal(new ulong[] { 201 }, session.P2.Cards.Select(x => x.Id));
        }

        [Fact]
        public async Task Chosen_ListsEveryCardThatCannotGo_AndStartsNothing()
        {
            // the first player is good: the partner's yami card cannot come to them
            await SeedAsync((first, _) => first.GameDeck.Karma = 200);

            var (reply, session) = await ChooseAsync("101,102,201,999", "201,202,101");

            Assert.Null(session);
            Assert.Contains("nie masz kart: 201, 999", reply);
            Assert.Contains($"<@{Second}> nie ma kart: 101", reply);
            Assert.Contains("nie można teraz wymienić: 102, 202", reply);
        }

        [Fact]
        public async Task Chosen_RaitoCannotGoToAnEvilPartner()
        {
            await SeedAsync((_, second) => second.GameDeck.Karma = -200);

            var (reply, session) = await ChooseAsync("103", "-");

            Assert.Null(session);
            Assert.Contains("nie można teraz wymienić: 103", reply);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Chosen_ChecksRoomForTheReceivedCards(bool partnerFull)
        {
            await SeedAsync((first, second) => (partnerFull ? second : first).GameDeck.MaxNumberOfCards = partnerFull ? 2 : 4);

            var (reply, session) = await ChooseAsync(partnerFull ? "101" : "-", partnerFull ? "-" : "201");

            Assert.Null(session);
            Assert.Contains(partnerFull ? $"<@{Second}> nie ma miejsca" : "nie masz miejsca", reply);
        }

        [Fact]
        public async Task Chosen_SwapOnFullDecks_IsAllowed()
        {
            await SeedAsync((first, second) => (first.GameDeck.MaxNumberOfCards, second.GameDeck.MaxNumberOfCards) = (4, 2));

            var (_, session) = await ChooseAsync("101", "201");

            Assert.NotNull(session);
        }

        [Theory]
        [InlineData("101", "201", "202", "oddzielone przecinkami")]
        [InlineData("101", "x", "", "oddzielone przecinkami")]
        [InlineData("-", "-", "", "co najmniej jedną kartę")]
        [InlineData("101", "201", "ko nie", "spacji")]
        public async Task Chosen_RefusesBadArguments(string offered, string wanted, string tag, string expected)
        {
            await SeedAsync();

            var (reply, session) = await ChooseAsync(offered, wanted, tag);

            Assert.Null(session);
            Assert.Contains(expected, reply);
        }

        [Fact]
        public async Task Chosen_ToYourself_IsRefused()
        {
            await SeedAsync();

            var (reply, session) = await ChooseAsync("101", "104", partner: First);

            Assert.Null(session);
            Assert.Contains("z samym sobą", reply);
        }

        [Fact]
        public async Task Chosen_WithoutPartnerProfile_IsRefused()
        {
            await SeedAsync();

            var (reply, session) = await ChooseAsync("101", "-", partner: 999);

            Assert.Null(session);
            Assert.Contains("nie posiada profilu", reply);
        }

        [Fact]
        public async Task AcceptedChoice_MovesTheCards_AndTagsTheReceivedOnes()
        {
            await SeedAsync();
            var (_, session) = await ChooseAsync("101,104", "201", "konie");

            using (var db = _h.Open())
            {
                var error = await (Task<string>)typeof(ExchangeSession).GetMethod("FinalizeExchangeAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(session, new object[] { db });
                Assert.Null(error);
            }

            using (var db = _h.Open())
            {
                var cards = await db.Cards.Include(x => x.Tags).AsNoTracking().ToDictionaryAsync(x => x.Id);
                Assert.Equal((Second, Second, First), (cards[101].GameDeckId, cards[104].GameDeckId, cards[201].GameDeckId));
                Assert.Equal("konie", Assert.Single(cards[201].Tags).Name);
            }
        }

        [Fact]
        public async Task PlainExchange_StillStartsEmpty()
        {
            await SeedAsync();
            var sessions = _h.NewSessions();

            await _h.RunAsync(First, m => m.ExchangeCardsAsync(SocketTestObjects.User(Second), "konie"), sessions: sessions);

            var list = (List<ISession>)typeof(SessionManager).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sessions);
            var session = Assert.Single(list.OfType<ExchangeSession>());
            Assert.Empty(session.P1.Cards);
            Assert.Empty(session.P2.Cards);
            Assert.Equal("konie", session.P1.Tag);
        }
    }
}
