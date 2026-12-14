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
    public class CardLimitCommandTests : IDisposable
    {
        private const ulong PlayerId = 99101;

        private readonly WaifuCommandHarness _harness = new WaifuCommandHarness();

        public void Dispose() => _harness.Dispose();

        private async Task SeedAsync(long limit, long tc)
        {
            using var db = await _harness.CreateAsync();
            var user = new User().Default(PlayerId, _harness.Time.Now());
            user.TcCnt = tc;
            user.GameDeck.MaxNumberOfCards = limit;
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        private User Player()
        {
            using var db = _harness.Open();
            return db.Users.AsNoTracking().Include(x => x.GameDeck).First(x => x.Id == PlayerId);
        }

        private Waifu NewWaifu() => new Waifu(null, null, null, new ListLogger(), null, null, null, _harness.Time, _harness.Shinden, _harness.Tags, _harness.Config);

        private AcceptCardLimitIncrease Actions(long fromLimit, uint count) => new AcceptCardLimitIncrease(NewWaifu(), _harness.Config)
        {
            Message = Moq.Mock.Of<Discord.IUserMessage>(),
            User = Users.Discord(PlayerId),
            FromLimit = fromLimit,
            Count = count,
        };

        [Fact]
        public async Task WithoutCount_ShowsTheLimitAndThePriceOfTheNextHundred()
        {
            await SeedAsync(7000, 0);

            var reply = await _harness.RunAsync(PlayerId, m => m.IncCardLimitAsync(0));

            Assert.Contains("obecny limit kart to: 7000", reply);
            Assert.Contains("Zwiększenie o 100 kosztuje 13776 TC", reply);
        }

        [Fact]
        public async Task WithCount_AsksWithThePrice_AndChargesNothingYet()
        {
            await SeedAsync(5000, 1_000_000);

            var reply = await _harness.RunAsync(PlayerId, m => m.IncCardLimitAsync(20));

            Assert.Contains("czy na pewno chcesz zwiększyć limit kart z 5000 do 7000 za **85200 TC**", reply);
            var player = Player();
            Assert.Equal(1_000_000, player.TcCnt);
            Assert.Equal(5000, player.GameDeck.MaxNumberOfCards);
        }

        [Fact]
        public async Task WithoutEnoughTc_SaysThePriceWithoutAsking()
        {
            await SeedAsync(10000, 1000);

            var reply = await _harness.RunAsync(PlayerId, m => m.IncCardLimitAsync(2));

            Assert.Contains("potrzebujesz 137376 TC", reply);
            Assert.DoesNotContain("czy na pewno", reply);
        }

        [Fact]
        public async Task MoreThanTwentyAtOnce_IsRefused()
        {
            await SeedAsync(1000, 1_000_000);

            var reply = await _harness.RunAsync(PlayerId, m => m.IncCardLimitAsync(21));

            Assert.Contains("tylko o 2000", reply);
            Assert.Equal(1000, Player().GameDeck.MaxNumberOfCards);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Confirming_Raises_AndDeclining_ChargesNothing(bool accept)
        {
            await SeedAsync(9900, 100_000);

            var actions = Actions(9900, 2);
            Assert.True(accept ? await actions.OnAccept(null) : await actions.OnDecline(null));

            var player = Player();
            Assert.Equal(accept ? 100_000 - 22896 - 45792 : 100_000, player.TcCnt);
            Assert.Equal(accept ? 10100 : 9900, player.GameDeck.MaxNumberOfCards);
        }

        [Fact]
        public async Task Confirming_AfterTheLimitChanged_ChargesNothing()
        {
            await SeedAsync(5100, 1_000_000);

            Assert.True(await Actions(5000, 1).OnAccept(null));

            var player = Player();
            Assert.Equal(1_000_000, player.TcCnt);
            Assert.Equal(5100, player.GameDeck.MaxNumberOfCards);
        }

        [Fact]
        public async Task Confirming_WithoutEnoughTcLeft_ChargesNothing()
        {
            await SeedAsync(1000, 100);

            Assert.True(await Actions(1000, 1).OnAccept(null));

            var player = Player();
            Assert.Equal(100, player.TcCnt);
            Assert.Equal(1000, player.GameDeck.MaxNumberOfCards);
        }
    }
}
