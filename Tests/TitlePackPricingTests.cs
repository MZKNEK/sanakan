using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;
using Xunit;

namespace Artifacts
{
    public class TitlePackPricingTests : IDisposable
    {
        private const ulong PlayerId = 97101;
        private const ulong TitleId = 4242;

        private readonly WaifuCommandHarness _harness = new WaifuCommandHarness();

        public void Dispose() => _harness.Dispose();

        [Theory]
        [InlineData(4, 10000)]
        [InlineData(5, 8000)]
        [InlineData(6, 6000)]
        [InlineData(7, 4000)]
        [InlineData(8, 2000)]
        [InlineData(9, 1926)]
        [InlineData(12, 1705)]
        [InlineData(15, 1483)]
        [InlineData(16, 1409)]
        [InlineData(300, 1409)]
        public void ThePriceFallsWithTheNumberOfCharacters(int characters, int cost)
            => Assert.Equal(cost, Waifu.GetTitlePackCost(characters, 1409));

        [Fact]
        public void TheShopListsTheTitlePackAtThePriceForSixteenCharacters()
            => Assert.Equal(1409, TitlePack().Cost);

        [Fact]
        public async Task FiveCharacters_CostEightThousand_AndStaffRowsDoNotCount()
        {
            var (shop, waifu) = await PrepareAsync(characters: 5, staffRows: 2, tc: 10000);

            var result = await waifu.ExecuteShopAsync(ShopType.Normal, _harness.Config, Users.Discord(PlayerId), shop, $"{TitleId}");

            Assert.Contains("za 8000 TC", result.Description);
            var player = Player();
            Assert.Equal(2000, player.TcCnt);
            Assert.Equal(8000, player.Stats.WastedTcOnCards);
            var pack = Assert.Single(TitlePacks(player));
            Assert.Equal(TitleId, pack.Title);
            Assert.False(pack.IsCardFromPackTradable);
        }

        [Fact]
        public async Task SeveralPacks_AreChargedAtTheTitlePrice()
        {
            var (shop, waifu) = await PrepareAsync(characters: 8, staffRows: 0, tc: 5000);

            await waifu.ExecuteShopAsync(ShopType.Normal, _harness.Config, Users.Discord(PlayerId), shop, $"{TitleId}:2");

            var player = Player();
            Assert.Equal(1000, player.TcCnt);
            Assert.Equal(2, TitlePacks(player).Count);
        }

        [Fact]
        public async Task ThreeCharacters_AreRejectedEvenWithStaffRows_AndNothingIsCharged()
        {
            var (shop, waifu) = await PrepareAsync(characters: 3, staffRows: 3, tc: 20000);

            var result = await waifu.ExecuteShopAsync(ShopType.Normal, _harness.Config, Users.Discord(PlayerId), shop, $"{TitleId}");

            Assert.Contains("mniejszą liczbą postaci niż 4", result.Description);
            var player = Player();
            Assert.Equal(20000, player.TcCnt);
            Assert.Empty(TitlePacks(player));
        }

        [Fact]
        public async Task WithoutEnoughTc_ThePlayerIsToldThePrice()
        {
            var (shop, waifu) = await PrepareAsync(characters: 4, staffRows: 0, tc: 9999);

            var result = await waifu.ExecuteShopAsync(ShopType.Normal, _harness.Config, Users.Discord(PlayerId), shop, $"{TitleId}");

            Assert.Contains("kosztuje 10000 TC", result.Description);
            var player = Player();
            Assert.Equal(9999, player.TcCnt);
            Assert.Empty(TitlePacks(player));
        }

        [Fact]
        public async Task TheShopCommand_AsksForConfirmationWithThePrice_AndChargesNothingYet()
        {
            var (shop, waifu) = await PrepareAsync(characters: 4, staffRows: 0, tc: 12000);

            var reply = await _harness.RunAsync(PlayerId, m => m.BuyItemAsync(shop, $"{TitleId}"), waifu);

            Assert.Contains("czy na pewno chcesz kupić", reply);
            Assert.Contains("**10000 TC**", reply);
            Assert.Contains("Postaci w serii: **4**", reply);
            var player = Player();
            Assert.Equal(12000, player.TcCnt);
            Assert.Empty(TitlePacks(player));
        }

        [Fact]
        public async Task TheShopCommand_WithoutEnoughTc_SaysThePriceWithoutAsking()
        {
            var (shop, waifu) = await PrepareAsync(characters: 6, staffRows: 0, tc: 100);

            var reply = await _harness.RunAsync(PlayerId, m => m.BuyItemAsync(shop, $"{TitleId}"), waifu);

            Assert.Contains("kosztuje 6000 TC", reply);
            Assert.DoesNotContain("czy na pewno", reply);
        }

        [Fact]
        public async Task TheShopCommand_StillBuysOtherItemsAtOnce()
        {
            var (_, waifu) = await PrepareAsync(characters: 4, staffRows: 0, tc: 100);

            var reply = await _harness.RunAsync(PlayerId, m => m.BuyItemAsync(1, "2"), waifu);

            Assert.Contains("zakupił", reply);
            Assert.Equal(100 - 2 * waifu.GetItemsWithCost()[0].Cost, Player().TcCnt);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Confirming_Buys_AndDeclining_ChargesNothing(bool accept)
        {
            var (shop, waifu) = await PrepareAsync(characters: 5, staffRows: 0, tc: 9000);
            var (_, purchase) = await waifu.PrepareShopPurchaseAsync(ShopType.Normal, Users.Discord(PlayerId), shop, $"{TitleId}");
            Assert.True(purchase.NeedsConfirmation);

            var actions = new Sanakan.Services.Session.Models.AcceptShopPurchase(waifu, _harness.Config)
            {
                Message = Moq.Mock.Of<Discord.IUserMessage>(),
                User = Users.Discord(PlayerId),
                Purchase = purchase,
            };
            Assert.True(accept ? await actions.OnAccept(null) : await actions.OnDecline(null));

            var player = Player();
            Assert.Equal(accept ? 1000 : 9000, player.TcCnt);
            Assert.Equal(accept ? 1 : 0, TitlePacks(player).Count);
        }

        // a new player starts with packs of its own
        private static System.Collections.Generic.List<BoosterPack> TitlePacks(User player)
            => player.GameDeck.BoosterPacks.Where(x => x.Title == TitleId).ToList();

        private static ItemWithCost TitlePack()
            => new Waifu(null, null, null, new ListLogger(), null, null, null, new FixedTime(), null, null, new FakeConfig())
                .GetItemsWithCost().Single(x => x.Item.Type == ItemType.RandomTitleBoosterPackSingleE);

        private async Task<(int Shop, Waifu Waifu)> PrepareAsync(int characters, int staffRows, long tc)
        {
            using (var db = await _harness.CreateAsync())
            {
                var user = new User().Default(PlayerId, _harness.Time.Now());
                user.TcCnt = tc;
                db.Users.Add(user);
                await db.SaveChangesAsync();
            }

            _harness.TitleInfos[TitleId] = new JObject
            {
                ["title_id"] = TitleId.ToString(), ["type"] = "Anime", ["title"] = "Seria", ["anime"] = new JObject { ["anime_type"] = "TV" }, ["tags"] = new JArray(),
            };
            var rows = new JArray();
            for (int i = 1; i <= characters; i++)
                rows.Add(new JObject { ["many_id"] = i.ToString(), ["character_id"] = (500 + i).ToString(), ["first_name"] = $"Postać {i}", ["title"] = "Seria" });
            for (int i = 1; i <= staffRows; i++)
                rows.Add(new JObject { ["many_id"] = (100 + i).ToString(), ["character_id"] = null, ["staff_id"] = i.ToString(), ["title"] = "Seria" });
            _harness.TitleCharacters[TitleId] = rows;

            var waifu = new Waifu(null, null, null, new ListLogger(), null, null, null, _harness.Time, _harness.Shinden, _harness.Tags, _harness.Config);
            var shop = Array.FindIndex(waifu.GetItemsWithCost(), x => x.Item.Type == ItemType.RandomTitleBoosterPackSingleE) + 1;
            return (shop, waifu);
        }

        private User Player()
        {
            using var db = _harness.Open();
            return db.Users.AsNoTracking().Include(x => x.Stats).Include(x => x.GameDeck).ThenInclude(x => x.BoosterPacks).First(x => x.Id == PlayerId);
        }
    }
}
