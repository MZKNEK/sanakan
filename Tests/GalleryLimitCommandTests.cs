using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Session.Models;
using Xunit;

namespace Artifacts
{
    public class GalleryLimitCommandTests : IDisposable
    {
        private const ulong PlayerId = 99201;

        private readonly WaifuCommandHarness _harness = new WaifuCommandHarness();

        public void Dispose() => _harness.Dispose();

        private async Task SeedAsync(int slots, long tc)
        {
            using var db = await _harness.CreateAsync();
            var user = new User().Default(PlayerId, _harness.Time.Now());
            user.TcCnt = tc;
            user.GameDeck.CardsInGallery = slots;
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        private User Player()
        {
            using var db = _harness.Open();
            return db.Users.AsNoTracking().Include(x => x.GameDeck).First(x => x.Id == PlayerId);
        }

        private AcceptGalleryLimitIncrease Actions(int fromSlots, uint count) => new AcceptGalleryLimitIncrease(
            new Waifu(null, null, null, new ListLogger(), null, null, null, _harness.Time, _harness.Shinden, _harness.Tags, _harness.Config), _harness.Config)
        {
            Message = Moq.Mock.Of<Discord.IUserMessage>(),
            User = Users.Discord(PlayerId),
            FromSlots = fromSlots,
            Count = count,
        };

        private static long Pow3(int exponent)
        {
            long value = 1;
            for (int i = 0; i < exponent; i++) value *= 3;
            return value;
        }

        [Fact]
        public void Below1000_PriceIsUnchanged()
        {
            for (int slots = 10; slots < 1000; slots += 5)
                for (uint count = 1; slots + 5 * count <= 1000; count += 7)
                    Assert.Equal(100L * count, new GameDeck { CardsInGallery = slots }.CalculatePriceOfIncGallery(count));
        }

        [Fact]
        public void From1000_PriceTriplesEveryHundredSlots()
        {
            Assert.Equal(100, UserExtension.PriceOfGallerySlots(995));
            Assert.Equal(300, UserExtension.PriceOfGallerySlots(1000));
            Assert.Equal(300, UserExtension.PriceOfGallerySlots(1095));
            Assert.Equal(900, UserExtension.PriceOfGallerySlots(1100));
            Assert.Equal(2700, UserExtension.PriceOfGallerySlots(1200));
            Assert.Equal(100 * Pow3(11), UserExtension.PriceOfGallerySlots(2000));

            // 990 -> 1010: two purchases at 100, two at 300
            Assert.Equal(800, new GameDeck { CardsInGallery = 990 }.CalculatePriceOfIncGallery(4));
            // 1000 -> 1300
            Assert.Equal(20 * (300 + 900 + 2700), new GameDeck { CardsInGallery = 1000 }.CalculatePriceOfIncGallery(60));
        }

        [Fact]
        public void HugePrices_StopAtLongMaxValue()
        {
            Assert.Equal(long.MaxValue, UserExtension.PriceOfGallerySlots(100_000));
            Assert.Equal(long.MaxValue, new GameDeck { CardsInGallery = 10 }.CalculatePriceOfIncGallery(uint.MaxValue));
            // 100 * 3^35 still fits in long, 100 * 3^36 does not
            Assert.Equal(100 * Pow3(35), UserExtension.PriceOfGallerySlots(4400));
            Assert.Equal(long.MaxValue, UserExtension.PriceOfGallerySlots(4500));
        }

        [Fact]
        public async Task WithoutCount_ShowsTheLimitAndThePriceOfTheNextSlots()
        {
            await SeedAsync(1100, 0);

            var reply = await _harness.RunAsync(PlayerId, m => m.IncGalleryLimitAsync(0));

            Assert.Contains("obecny limit to: 1100. Kolejne 5 pozycji kosztuje 900 TC", reply);
        }

        [Fact]
        public async Task WithCount_AsksWithThePrice_AndChargesNothingYet()
        {
            await SeedAsync(990, 10_000);

            var reply = await _harness.RunAsync(PlayerId, m => m.IncGalleryLimitAsync(4));

            Assert.Contains("czy na pewno chcesz zwiększyć limit galerii z 990 do 1010 za **800 TC**", reply);
            var player = Player();
            Assert.Equal(10_000, player.TcCnt);
            Assert.Equal(990, player.GameDeck.CardsInGallery);
        }

        [Fact]
        public async Task WithoutEnoughTc_SaysThePriceWithoutAsking()
        {
            await SeedAsync(1000, 100);

            var reply = await _harness.RunAsync(PlayerId, m => m.IncGalleryLimitAsync(1));

            Assert.Contains("potrzebujesz 300 TC", reply);
            Assert.DoesNotContain("czy na pewno", reply);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Confirming_Raises_AndDeclining_ChargesNothing(bool accept)
        {
            await SeedAsync(995, 1000);

            var actions = Actions(995, 2);
            Assert.True(accept ? await actions.OnAccept(null) : await actions.OnDecline(null));

            var player = Player();
            Assert.Equal(accept ? 1000 - 100 - 300 : 1000, player.TcCnt);
            Assert.Equal(accept ? 1005 : 995, player.GameDeck.CardsInGallery);
        }

        [Fact]
        public async Task Confirming_AfterTheLimitChanged_ChargesNothing()
        {
            await SeedAsync(15, 1000);

            Assert.True(await Actions(10, 1).OnAccept(null));

            var player = Player();
            Assert.Equal(1000, player.TcCnt);
            Assert.Equal(15, player.GameDeck.CardsInGallery);
        }
    }
}
