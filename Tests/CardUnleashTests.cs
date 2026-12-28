using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Controllers;
using Sanakan.Api.Models;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Session.Models;
using Xunit;

namespace Artifacts
{
    // the API's unleash follows the bot's wyzwól command
    public class CardUnleashTests : System.IDisposable
    {
        private const ulong Player = 10;
        private const ulong Twin = 11;
        private const ulong Other = 12;
        private const ulong CardId = 101;

        private readonly WaifuCommandHarness _h = new WaifuCommandHarness();
        private readonly FakeExecutor _executor = new FakeExecutor { RunImmediately = true };

        public void Dispose() => _h.Dispose();

        private static Card NewCard(ulong id, bool tradable = false) => new Card
        {
            Id = id, IsTradable = tradable, Affection = 10, Rarity = Rarity.E, Dere = Dere.Deredere, Tags = new List<Tag>(),
            MarketValue = 1, Character = id, Name = $"postać {id}", Health = 100, Attack = 20, Defence = 10,
        };

        private async Task SeedAsync(long ct = 1000, double karma = 0, params (ulong Owner, Card Card)[] cards)
        {
            using var db = await _h.CreateAsync();
            foreach (var id in new[] { Player, Twin, Other })
            {
                var user = new User().Default(id, _h.Time.Now());
                user.GameDeck.CTCnt = ct;
                user.GameDeck.Karma = karma;
                foreach (var (_, card) in cards.Where(x => x.Owner == id))
                    user.GameDeck.Cards.Add(card);
                db.Users.Add(user);
            }
            await db.SaveChangesAsync();
        }

        private PlayerController Controller(Sanakan.Services.Session.SessionManager sessions = null)
        {
            var controller = new PlayerController(_h.Config, _h.Time, _executor, _h.Tags, null, sessions, _h.Shinden);
            ControllerHarness.Attach(controller);
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("DiscordId", Player.ToString()) }, "test"));
            return controller;
        }

        private (long Ct, double Karma, long Unleashed, bool? Tradable) State(ulong user, ulong card)
        {
            using var db = _h.Open();
            var u = db.Users.AsNoTracking().Include(x => x.Stats).Include(x => x.GameDeck).Single(x => x.Id == user);
            var c = db.Cards.AsNoTracking().FirstOrDefault(x => x.Id == card);
            return (u.GameDeck.CTCnt, u.GameDeck.Karma, u.Stats.UnleashedCards, c?.IsTradable);
        }

        [Theory]
        [InlineData(0, false, 200)]
        [InlineData(1999, false, 200)]
        [InlineData(2000, false, 150)]
        [InlineData(-2000, false, 150)]
        [InlineData(-1999, false, 200)]
        [InlineData(0, true, 2000)]
        [InlineData(3000, true, 2000)]
        public void Cost_FollowsKarmaAndUltimate(double karma, bool fromFigure, int expected)
        {
            var card = NewCard(1);
            card.FromFigure = fromFigure;
            Assert.Equal(expected, CardUnleash.Cost(new GameDeck { Karma = karma }, card));
        }

        [Fact]
        public async Task Api_ChargesCtAddsKarmaAndFreesTheCard_ThenARepeatChangesNothing()
        {
            await SeedAsync(ct: 1000, cards: (Player, NewCard(CardId)));

            var result = Assert.IsType<CardUnleashResult>(Assert.IsType<OkObjectResult>(await Controller().UnleashCardAsync(CardId)).Value);
            Assert.Equal((CardId, 200L, 800L, 2.0), (result.Id, result.Cost, result.Ct, result.Karma));
            Assert.Equal((800L, 2.0, 1L, (bool?)true), State(Player, CardId));

            // a retry, e.g. after a timeout, does not charge again
            var again = await Controller().UnleashCardAsync(CardId);
            Assert.Equal(409, again.StatusOf());
            Assert.Equal(PlayerController.AlreadyTradableCode, ApiBody.Code(again));
            Assert.Equal((800L, 2.0, 1L, (bool?)true), State(Player, CardId));
        }

        [Fact]
        public async Task Api_SameStateAsTheCommand()
        {
            var ultimate = NewCard(CardId);
            ultimate.FromFigure = true;
            var twinUltimate = NewCard(CardId + 1);
            twinUltimate.FromFigure = true;
            await SeedAsync(ct: 2500, karma: 2000, (Player, ultimate), (Twin, twinUltimate), (Player, NewCard(201)), (Twin, NewCard(202)));

            Assert.Equal(200, (await Controller().UnleashCardAsync(CardId)).StatusOf());
            Assert.Equal(200, (await Controller().UnleashCardAsync(201)).StatusOf());
            Assert.Contains("wyzwolił kartę", await _h.RunAsync(Twin, m => m.UnleashCardAsync(CardId + 1)));
            Assert.Contains("wyzwolił kartę", await _h.RunAsync(Twin, m => m.UnleashCardAsync(202)));

            // 2000 for the ultimate, then 150 thanks to karma (2002 after the first one)
            Assert.Equal((350L, 2004.0, 2L, (bool?)true), State(Player, CardId));
            Assert.Equal(State(Player, CardId), State(Twin, CardId + 1));
            Assert.Equal(State(Player, 201), State(Twin, 202));
        }

        [Fact]
        public async Task Api_NotEnoughCt_TellsCostAndBalance_AndChangesNothing()
        {
            var ultimate = NewCard(CardId);
            ultimate.FromFigure = true;
            await SeedAsync(ct: 1999, cards: (Player, ultimate));

            var result = await Controller().UnleashCardAsync(CardId);

            Assert.Equal(409, result.StatusOf());
            Assert.Equal(PlayerController.NotEnoughCtCode, ApiBody.Code(result));
            Assert.Equal(2000, ApiBody.Detail(result, "cost"));
            Assert.Equal(1999L, ApiBody.Detail(result, "ct"));
            Assert.Equal((1999L, 0.0, 0L, (bool?)false), State(Player, CardId));
        }

        [Fact]
        public async Task Api_CardOfAnotherPlayerOrMissing_IsNotFound()
        {
            await SeedAsync(cards: (Other, NewCard(CardId)));

            foreach (var wid in new[] { CardId, 999ul })
            {
                var result = await Controller().UnleashCardAsync(wid);
                Assert.Equal(404, result.StatusOf());
                Assert.Equal(PlayerController.CardNotFoundCode, ApiBody.Code(result));
            }
            Assert.Equal((1000L, 0.0, 0L, (bool?)false), State(Other, CardId));
            Assert.Equal(1000L, State(Player, CardId).Ct);
        }

        [Fact]
        public async Task Api_CardOnExpedition_IsRefused()
        {
            var card = NewCard(CardId);
            card.Expedition = CardExpedition.NormalItemWithExp;
            await SeedAsync(cards: (Player, card));

            var result = await Controller().UnleashCardAsync(CardId);

            Assert.Equal(PlayerController.OnExpeditionCode, ApiBody.Code(result));
            Assert.Equal((1000L, 0.0, 0L, (bool?)false), State(Player, CardId));
        }

        [Fact]
        public async Task Api_BlockedDuringDiscordExchange()
        {
            await SeedAsync(cards: (Player, NewCard(CardId)));
            using var sessions = _h.NewSessions();
            sessions.Initialize(new EmptyServiceProvider());
            Assert.True(await sessions.TryAddSession(new ExchangeSession(SocketTestObjects.User(Other), SocketTestObjects.User(Player), _h.Config, _h.Time, null)));

            var result = await Controller(sessions).UnleashCardAsync(CardId);

            Assert.Equal(PlayerController.InExchangeCode, ApiBody.Code(result));
            Assert.Equal((1000L, 0.0, 0L, (bool?)false), State(Player, CardId));
        }

        [Fact]
        public async Task Api_UnknownUser_IsNotFound()
        {
            await SeedAsync();
            var controller = new PlayerController(_h.Config, _h.Time, _executor, _h.Tags, null, null, _h.Shinden);
            ControllerHarness.Attach(controller);
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("DiscordId", "555") }, "test"));

            Assert.Equal(404, (await controller.UnleashCardAsync(CardId)).StatusOf());
        }

        [Theory]
        [InlineData(1996, new[] { 200, 200, 150 })]
        [InlineData(-2002, new[] { 150, 150, 200 })]
        public void Many_PriceEachCardAtTheKarmaLeftByThePreviousOne(double karma, int[] costs)
        {
            var user = new User().Default(Player, System.DateTime.Now);
            user.GameDeck.Karma = karma;
            user.GameDeck.CTCnt = 10000;
            foreach (var id in new ulong[] { 1, 2, 3 })
                user.GameDeck.Cards.Add(NewCard(id));

            var result = CardUnleash.Apply(user, new ulong[] { 1, 2, 3, 2 });

            Assert.Equal(CardUnleash.Error.None, result.Error);
            Assert.Equal(costs.Sum(), result.Cost);
            Assert.Equal(new ulong[] { 1, 2, 3 }, result.Cards.Select(x => x.Id));
            Assert.Equal((10000L - costs.Sum(), karma + 6, 3L), (user.GameDeck.CTCnt, user.GameDeck.Karma, user.Stats.UnleashedCards));
            Assert.All(user.GameDeck.Cards, x => Assert.True(x.IsTradable));
        }

        [Fact]
        public async Task Command_ManyCards_SameStateAsOneByOne()
        {
            var ultimate = NewCard(CardId);
            ultimate.FromFigure = true;
            var twinUltimate = NewCard(CardId + 1);
            twinUltimate.FromFigure = true;
            await SeedAsync(ct: 3000, karma: 1996, (Player, ultimate), (Player, NewCard(201)), (Player, NewCard(301)),
                (Twin, twinUltimate), (Twin, NewCard(202)), (Twin, NewCard(302)));

            // 2000 for the ultimate, 200 at karma 1998, 150 at 2000
            Assert.Contains("wyzwolił 3 karty za 2350 CT", await _h.RunAsync(Player, m => m.UnleashCardAsync(CardId, 201, 301, 201)));
            foreach (var wid in new[] { CardId + 1, 202ul, 302ul })
                Assert.Contains("wyzwolił kartę", await _h.RunAsync(Twin, m => m.UnleashCardAsync(wid)));

            Assert.Equal((650L, 2002.0, 3L, (bool?)true), State(Player, CardId));
            Assert.Equal(State(Player, CardId), State(Twin, CardId + 1));
            Assert.Equal(State(Player, 301), State(Twin, 302));
        }

        [Fact]
        public async Task Command_ManyCards_OneRefused_ChangesNothing()
        {
            var expedition = NewCard(102);
            expedition.Expedition = CardExpedition.NormalItemWithExp;
            await SeedAsync(ct: 300, cards: new[] { (Player, NewCard(CardId)), (Player, expedition), (Player, NewCard(103, tradable: true)), (Player, NewCard(104)) });

            Assert.Contains("nie odnaleziono karty 999", await _h.RunAsync(Player, m => m.UnleashCardAsync(CardId, 999)));
            Assert.Contains("ta karta jest wymienialna", await _h.RunAsync(Player, m => m.UnleashCardAsync(CardId, 103)));
            Assert.Contains("ta karta jest na wyprawie", await _h.RunAsync(Player, m => m.UnleashCardAsync(102, CardId)));
            Assert.Contains("nie masz wystarczającej liczby CT (potrzeba 400 CT)", await _h.RunAsync(Player, m => m.UnleashCardAsync(CardId, 104)));
            Assert.Contains("nie odnaleziono karty", await _h.RunAsync(Player, m => m.UnleashCardAsync()));

            Assert.Equal((300L, 0.0, 0L, (bool?)false), State(Player, CardId));
            Assert.False(State(Player, 104).Tradable);
        }

        [Fact]
        public async Task ApiMany_UnleashesAll_AndRefusesARepeat()
        {
            await SeedAsync(ct: 1000, karma: 1998, (Player, NewCard(CardId)), (Player, NewCard(201)), (Twin, NewCard(202)));

            var result = Assert.IsType<CardsUnleashResult>(Assert.IsType<OkObjectResult>(
                await Controller().UnleashCardsAsync(new List<ulong> { CardId, 201, CardId })).Value);
            Assert.Equal(new ulong[] { CardId, 201 }, result.Ids);
            Assert.Equal((350L, 650L, 2002.0), (result.Cost, result.Ct, result.Karma));
            Assert.Equal((650L, 2002.0, 2L, (bool?)true), State(Player, 201));

            var again = await Controller().UnleashCardsAsync(new List<ulong> { CardId });
            Assert.Equal(PlayerController.AlreadyTradableCode, ApiBody.Code(again));
            Assert.Equal(CardId, ApiBody.Detail(again, "wid"));
        }

        [Fact]
        public async Task ApiMany_OneBadCardOrTooLittleCt_ChangesNothing()
        {
            var expedition = NewCard(102);
            expedition.Expedition = CardExpedition.NormalItemWithExp;
            await SeedAsync(ct: 300, cards: new[] { (Player, NewCard(CardId)), (Player, expedition), (Player, NewCard(104)), (Other, NewCard(105)) });

            var foreign = await Controller().UnleashCardsAsync(new List<ulong> { CardId, 105 });
            Assert.Equal(404, foreign.StatusOf());
            Assert.Equal((PlayerController.CardNotFoundCode, (object)105ul), (ApiBody.Code(foreign), ApiBody.Detail(foreign, "wid")));

            var onExpedition = await Controller().UnleashCardsAsync(new List<ulong> { CardId, 102 });
            Assert.Equal((PlayerController.OnExpeditionCode, (object)102ul), (ApiBody.Code(onExpedition), ApiBody.Detail(onExpedition, "wid")));

            var poor = await Controller().UnleashCardsAsync(new List<ulong> { CardId, 104 });
            Assert.Equal(PlayerController.NotEnoughCtCode, ApiBody.Code(poor));
            Assert.Equal((400, 300L), (ApiBody.Detail(poor, "cost"), ApiBody.Detail(poor, "ct")));

            Assert.Equal(400, (await Controller().UnleashCardsAsync(new List<ulong>())).StatusOf());
            Assert.Equal(400, (await Controller().UnleashCardsAsync(Enumerable.Range(1, PlayerController.MaxCardsPerOperation + 1).Select(x => (ulong)x).ToList())).StatusOf());

            Assert.Equal((300L, 0.0, 0L, (bool?)false), State(Player, CardId));
            Assert.False(State(Player, 104).Tradable);
        }

        [Fact]
        public async Task ApiMany_BlockedDuringDiscordExchange()
        {
            await SeedAsync(cards: (Player, NewCard(CardId)));
            using var sessions = _h.NewSessions();
            sessions.Initialize(new EmptyServiceProvider());
            Assert.True(await sessions.TryAddSession(new ExchangeSession(SocketTestObjects.User(Other), SocketTestObjects.User(Player), _h.Config, _h.Time, null)));

            var result = await Controller(sessions).UnleashCardsAsync(new List<ulong> { CardId });

            Assert.Equal(PlayerController.InExchangeCode, ApiBody.Code(result));
            Assert.Equal((1000L, 0.0, 0L, (bool?)false), State(Player, CardId));
        }

        [Fact]
        public async Task Command_KeepsItsReplies()
        {
            var expedition = NewCard(102);
            expedition.Expedition = CardExpedition.NormalItemWithExp;
            await SeedAsync(ct: 100, cards: new[] { (Player, NewCard(CardId)), (Player, expedition), (Player, NewCard(103, tradable: true)) });

            Assert.Contains("nie odnaleziono karty", await _h.RunAsync(Player, m => m.UnleashCardAsync(999)));
            Assert.Contains("ta karta jest wymienialna", await _h.RunAsync(Player, m => m.UnleashCardAsync(103)));
            Assert.Contains("ta karta jest na wyprawie", await _h.RunAsync(Player, m => m.UnleashCardAsync(102)));
            Assert.Contains("nie masz wystarczającej liczby CT", await _h.RunAsync(Player, m => m.UnleashCardAsync(CardId)));
            Assert.Equal((100L, 0.0, 0L, (bool?)false), State(Player, CardId));
        }
    }
}
