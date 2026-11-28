using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;
using Xunit;

namespace Artifacts
{
    // the emerald and onyx pills take the place of the green and black ones, which stay usable
    public class UpgradedPillTests : IDisposable
    {
        private const ulong Player = 11;
        private const ulong Wid = 601;

        private readonly FixedTime _time = new FixedTime();
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"sanakan-pills-{Guid.NewGuid():N}.db");
        private readonly LocalHttpServer _shindenServer = new LocalHttpServer(ctx =>
        {
            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
            return Task.CompletedTask;
        });

        private sealed class TestDatabase : DatabaseContext
        {
            private readonly string _path;
            public TestDatabase(string path) : base(new FakeConfig()) => _path = path;
            protected override void OnConfiguring(DbContextOptionsBuilder builder) => builder.UseSqlite($"Data Source={_path}");
        }

        public void Dispose()
        {
            _shindenServer.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(_path); } catch (IOException) { }
        }

        [Fact]
        public void ItIsAProtectedPillGivingSixtyHealth()
        {
            var type = ItemType.IncreaseUltimateHealthBig;

            Assert.Equal("Szmaragdowa pigułka", type.Name());
            Assert.Equal(60, type.UltimatePowerPoints());
            Assert.True(type.IsProtected());
            Assert.True(type.CanUseMoreThanOne(false));
            Assert.Equal(205, type.CValue());
        }

        [Fact]
        public void NoShopSellsIt()
        {
            var waifu = new Waifu(null, null, null, new ListLogger(), null, null, null, _time, null, null, new FakeConfig());

            foreach (var shop in new[] { ShopType.Normal, ShopType.Pvp, ShopType.Activity })
                Assert.DoesNotContain(waifu.GetItemsWithCostForShop(shop), x => x.Item.Type == ItemType.IncreaseUltimateHealthBig);
        }

        [Fact]
        public void TheLotteryGivesItInPlaceOfTheGreenPill()
        {
            var pills = Lottery.GetPillsChances().Select(x => x.Item1).ToList();

            Assert.Contains(ItemType.IncreaseUltimateHealthBig, pills);
            Assert.DoesNotContain(ItemType.IncreaseUltimateHealth, pills);
        }

        [Fact]
        public void TheHardcoreExpeditionGivesItInPlaceOfTheGreenPill()
        {
            var chances = string.Join("\n", new Expedition(_time).GetChancesFromExpedition(CardExpedition.UltimateHardcore));

            Assert.Contains($"{ItemType.IncreaseUltimateHealthBig} - ", chances);
            Assert.DoesNotContain($"{ItemType.IncreaseUltimateHealth} - ", chances);
        }

        [Fact]
        public void TheOnyxPillIsAProtectedPillGivingFourFourAndForty()
        {
            var type = ItemType.IncreaseUltimateAllBig;

            Assert.Equal("Onyksowa pigułka", type.Name());
            Assert.Equal(48, type.UltimatePowerPoints());
            Assert.True(type.IsProtected());
            Assert.True(type.CanUseMoreThanOne(false));
            Assert.Equal(308, type.CValue());
        }

        [Fact]
        public void TheBarracksAndTheLotteryGiveTheOnyxPillInPlaceOfTheBlackOne()
        {
            var barracks = new Waifu(null, null, null, new ListLogger(), null, null, null, _time, null, null, new FakeConfig()).GetItemsWithCostForShop(ShopType.Pvp);
            var pills = Lottery.GetPillsChances().Select(x => x.Item1).ToList();

            Assert.Equal(4999, barracks.Single(x => x.Item.Type == ItemType.IncreaseUltimateAllBig).Cost);
            Assert.DoesNotContain(barracks, x => x.Item.Type == ItemType.IncreaseUltimateAll);
            Assert.Contains(ItemType.IncreaseUltimateAllBig, pills);
            Assert.DoesNotContain(ItemType.IncreaseUltimateAll, pills);
        }

        [Fact]
        public async Task UsingTwoOnyxPills_AddsEightAttackAndDefenceAndEightyHealth()
        {
            var (ok, message, card, left) = await UseAsync(Ultimate(healthBonus: 0), pills: 2, detail: "2", type: ItemType.IncreaseUltimateAllBig);

            Assert.True(ok, message);
            Assert.Equal((8, 8, 80), (card.AttackBonus, card.DefenceBonus, card.HealthBonus));
            Assert.Equal(0, left);
        }

        [Fact]
        public async Task TheBlackPillStillWorks()
        {
            var (ok, message, card, _) = await UseAsync(Ultimate(healthBonus: 0), pills: 1, detail: "1", type: ItemType.IncreaseUltimateAll);

            Assert.True(ok, message);
            Assert.Equal((4, 4, 4), (card.AttackBonus, card.DefenceBonus, card.HealthBonus));
        }

        [Fact]
        public void PillsStopAtTheHealthLimit()
        {
            var card = Ultimate(healthBonus: CardExtension.MaxUltimateHealth - 100 - 100);

            Assert.Equal(2, card.UsefulUltimatePills(ItemType.IncreaseUltimateHealthBig));
        }

        [Fact]
        public async Task UsingTwo_AddsOneHundredTwentyHealth()
        {
            var (ok, message, card, left) = await UseAsync(Ultimate(healthBonus: 0), pills: 3, detail: "2");

            Assert.True(ok, message);
            Assert.Equal(120, card.HealthBonus);
            Assert.Equal(1, left);
        }

        [Fact]
        public async Task TheGreenPillStillWorks()
        {
            var (ok, message, card, _) = await UseAsync(Ultimate(healthBonus: 0), pills: 1, detail: "1", type: ItemType.IncreaseUltimateHealth);

            Assert.True(ok, message);
            Assert.Equal(5, card.HealthBonus);
        }

        [Fact]
        public async Task OnANormalCard_ItIsNotUsed()
        {
            var normal = Ultimate(healthBonus: 0);
            normal.FromFigure = false;

            var (ok, _, card, left) = await UseAsync(normal, pills: 1, detail: "1");

            Assert.False(ok);
            Assert.Equal(0, card.HealthBonus);
            Assert.Equal(1, left);
        }

        private static Card Ultimate(int healthBonus) => new Card
        {
            Id = Wid, Character = 5, Name = "postać", FromFigure = true, Rarity = Rarity.SSS, Quality = Quality.Omega,
            Attack = 100, Defence = 90, Health = 100, HealthBonus = healthBonus, Affection = 0, MarketValue = 1,
            Tags = new List<Tag>(), CreationDate = new DateTime(2026, 1, 1),
        };

        private async Task<(bool Ok, string Message, Card Card, long Left)> UseAsync(Card target, long pills, string detail, ItemType type = ItemType.IncreaseUltimateHealthBig)
        {
            Waifu waifu;
            using (var db = new TestDatabase(_path))
            {
                db.Database.EnsureCreated();
                var tags = await TagHelper.CreateAsync(db, _time);
                var user = new User().Default(Player, _time.Now());
                user.GameDeck.Cards.Add(target);
                user.GameDeck.Items.Add(type.ToItem(pills));
                db.Users.Add(user);
                await db.SaveChangesAsync();
                var shinden = Sanakan.ShindenCompat.ShindenClient.Create(new Sanakan.Config.Model.ConfigShinden { Token = "token", UserAgent = "tests",
                    Marmolade = "marmolade", BaseUri = _shindenServer.BaseUrl }, null, null, TimeSpan.FromSeconds(5));
                var cache = new Sanakan.Services.Shinden(shinden, null, null, new ListLogger(), _time);
                waifu = new Waifu(null, shinden, null, new ListLogger(), null, null, null, _time, cache, tags, new FakeConfig());
            }

            bool ok;
            string message;
            using (var db = new TestDatabase(_path))
            {
                var user = await db.GetUserOrCreateWithCardsAsync(Player, _time, Wid);
                var number = user.GetAllItems().ToList().FindIndex(x => x.Type == type) + 1;
                var res = await waifu.UseItemAsync(user, "gracz", number, Wid, detail);
                await db.SaveChangesAsync();
                ok = res.IsOk();
                message = res.Message;
            }

            using var check = new TestDatabase(_path);
            var deck = check.GameDecks.AsNoTracking().Include(x => x.Items).Include(x => x.Cards).First(x => x.Id == Player);
            return (ok, message, deck.Cards.Single(x => x.Id == Wid), deck.Items.FirstOrDefault(x => x.Type == type)?.Count ?? 0);
        }
    }
}
