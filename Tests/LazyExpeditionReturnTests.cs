using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;
using Xunit;

namespace Artifacts
{
    // jestem grubym leniem returns every card whose expedition already reached its maximum length
    public class LazyExpeditionReturnTests : IDisposable
    {
        private const ulong Player = 10;
        private const ulong Ready1 = 501, Ready2 = 502, Fresh = 503, Home = 504;
        // long enough to reach the maximum length, short enough to keep the fatigue below the discard protection
        private const double ReadyMinutes = 60 * 24 * 3;

        private readonly WaifuCommandHarness _h = new WaifuCommandHarness();

        public void Dispose() => _h.Dispose();

        private Card NewCard(ulong id, CardExpedition expedition, double minutesAgo) => new Card
        {
            Id = id, Character = id, Name = $"postać {id}", Rarity = Rarity.A, Affection = 20, Attack = 50, Defence = 20, Health = 100,
            MarketValue = 3, Quality = Quality.Broken, IsTradable = true, Tags = new List<Tag>(), CreationDate = new DateTime(2026, 1, 1),
            Expedition = expedition, ExpeditionDate = _h.Time.Now().AddMinutes(-minutesAgo)
        };

        private async Task SeedAsync(bool withReady = true, ActionAfterExpedition action = ActionAfterExpedition.Nothing)
        {
            using var db = await _h.CreateAsync();
            var user = new User().Default(Player, _h.Time.Now());
            user.GameDeck.Karma = 50;
            user.GameDeck.EndOfExpeditionAction = action;
            if (withReady)
            {
                user.GameDeck.Cards.Add(NewCard(Ready1, CardExpedition.NormalItemWithExp, ReadyMinutes));
                user.GameDeck.Cards.Add(NewCard(Ready2, CardExpedition.LightItems, ReadyMinutes));
            }
            user.GameDeck.Cards.Add(NewCard(Fresh, CardExpedition.NormalItemWithExp, 0));
            user.GameDeck.Cards.Add(NewCard(Home, CardExpedition.None, 0));
            db.Users.Add(user);
            await db.SaveChangesAsync();

            if (action != ActionAfterExpedition.Nothing)
            {
                var trash = await db.Tags.SingleAsync(x => x.Id == _h.Tags.GetTagId(TagType.TrashBin));
                (await db.Cards.Include(x => x.Tags).SingleAsync(x => x.Id == Ready1)).Tags.Add(trash);
                await db.SaveChangesAsync();
            }
        }

        private Task<string> RunAsync()
            => _h.RunAsync(Player, x => x.EndReadyExpeditionsAsync(),
                new Waifu(null, null, new Events(_h.Time), new ListLogger(), new Expedition(_h.Time), null, null, _h.Time, _h.Shinden, _h.Tags, _h.Config));

        private Dictionary<ulong, Card> Cards()
        {
            using var db = _h.Open();
            return db.Cards.AsNoTracking().Where(x => x.GameDeckId == Player).ToDictionary(x => x.Id);
        }

        [Fact]
        public async Task ReturnsOnlyReadyCards()
        {
            await SeedAsync();

            // the success reply is built WithUser, which the fake Discord user cannot serve, so only the database is checked
            await RunAsync();

            var cards = Cards();
            Assert.Equal(CardExpedition.NormalItemWithExp, cards[Fresh].Expedition);
            Assert.Equal(CardExpedition.None, cards[Home].Expedition);
            // a card lost in an expedition event is gone, every other ready card is back home
            foreach (var id in new[] { Ready1, Ready2 }.Where(cards.ContainsKey))
                Assert.Equal(CardExpedition.None, cards[id].Expedition);
        }

        [Fact]
        public async Task NothingReady_ChangesNothing()
        {
            await SeedAsync(withReady: false);

            var reply = await RunAsync();

            Assert.Contains("nie jest jeszcze gotowa", reply);
            Assert.Equal(CardExpedition.NormalItemWithExp, Cards()[Fresh].Expedition);
            using var db = _h.Open();
            Assert.Empty(db.LazyPlayers);
        }

        [Fact]
        public async Task EveryUse_IsRecordedOnTheLazyList()
        {
            await SeedAsync();
            await RunAsync();

            _h.Time.Value = _h.Time.Value.AddDays(4);
            await RunAsync();

            using (var db = _h.Open())
            {
                var lazy = await db.LazyPlayers.SingleAsync();
                Assert.Equal((Player, 2L, 3L), (lazy.UserId, lazy.Uses, lazy.CardsReturned));
                Assert.True(lazy.LastUse > lazy.FirstUse);
                Assert.Equal(CardExpedition.None, (await db.Cards.SingleAsync(x => x.Id == Fresh)).Expedition);
            }
        }

        [Fact]
        public void LazyComments_FormatWithTheCounters()
        {
            foreach (var comment in Sanakan.Modules.PocketWaifu.LazyComments)
                Assert.DoesNotContain("{", string.Format(comment, 5L, 12L));
        }

        [Fact]
        public async Task NoExpeditions_ReportsIt()
        {
            using (var db = await _h.CreateAsync())
            {
                db.Users.Add(new User().Default(Player, _h.Time.Now()));
                await db.SaveChangesAsync();
            }

            Assert.Contains("nie posiadasz kart znajdujących się na wyprawie", await RunAsync());
        }

        [Fact]
        public async Task TrashBinCard_IsDiscardedAfterReturn()
        {
            await SeedAsync(action: ActionAfterExpedition.Destroy);

            await RunAsync();

            var cards = Cards();
            Assert.DoesNotContain(Ready1, cards.Keys);
            Assert.Contains(Fresh, cards.Keys);
        }

        [Fact]
        public void CollectedItems_MatchWhatLandsInTheDeck()
        {
            var time = _h.Time;
            var waifu = new Waifu(null, null, new Events(time), new ListLogger(), new Expedition(time), null, null, time, null, null, new FakeConfig());
            var itemLine = new System.Text.RegularExpressions.Regex(@"^\+.* x\d+$", System.Text.RegularExpressions.RegexOptions.Multiline);

            for (int i = 0; i < 200; i++)
            {
                var user = new User().Default(Player, time.Now());
                user.GameDeck.Karma = 50;
                var first = NewCard(Ready1, CardExpedition.NormalItemWithExp, ReadyMinutes);
                var second = NewCard(Ready2, CardExpedition.DarkItems, ReadyMinutes);
                user.GameDeck.Cards.Add(first);
                user.GameDeck.Cards.Add(second);

                var items = new Dictionary<string, int>();
                var messages = new[] { waifu.EndExpedition(user, first, false, items), waifu.EndExpedition(user, second, false, items) };

                Assert.All(messages, x => Assert.DoesNotMatch(itemLine, x));
                if (messages.Any(x => x.Contains("Utrata karty")))
                    continue;
                Assert.Equal(user.GameDeck.Items.Sum(x => x.Count), items.Values.Sum());
            }
        }
    }
}
